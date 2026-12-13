using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotebookBot.Core;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;

namespace NotebookBot.Service;

/// <summary>
/// Worker em segundo plano responsável pelo long polling do Telegram e despacho ao GatewayTelegram,
/// operando de forma independente do servidor IPC, com espera de token, rotação em voo, backoff e offset persistido por bot.
/// Semântica de retomada:
/// - Controles mutáveis (inclusive callbacks) possuem proteção durável pré-efeito por (BotId, UpdateId) com falha fechada
///   e retomada sem reexecução em caso de resultado incerto (no máximo uma vez).
/// - Consultas de leitura/navegação, atualizações ignoradas e pareamento só avançam o offset após conclusão do
///   processamento, evitando perda silenciosa quando ocorre falha antes do avanço de offset.
/// </summary>
public sealed partial class TelegramPollingWorker : BackgroundService
{
    private readonly ILogger<TelegramPollingWorker> _logger;
    private readonly IRelogio _relogio;
    private readonly ICofreCredenciais _cofre;
    private readonly ITransporteTelegram _transporte;
    private readonly GerenciadorVinculoTelegram _gerenciadorVinculo;
    private readonly GatewayTelegram _gateway;
    private readonly IRepositorioOffsetsTelegram _repositorioOffsets;
    private readonly OpcoesPollingTelegram _opcoes;
    private readonly SemaphoreSlim _sinalAtualizacaoToken = new(0, int.MaxValue);
    private readonly object _travaCiclo = new();
    private CancellationTokenSource? _ctsCicloAtivo;
    private int _rotacaoSolicitada;

    public TelegramPollingWorker(
        ILogger<TelegramPollingWorker> logger,
        IRelogio relogio,
        ICofreCredenciais cofre,
        ITransporteTelegram transporte,
        GerenciadorVinculoTelegram gerenciadorVinculo,
        GatewayTelegram gateway,
        IRepositorioOffsetsTelegram repositorioOffsets,
        OpcoesPollingTelegram opcoes)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _cofre = cofre ?? throw new ArgumentNullException(nameof(cofre));
        _transporte = transporte ?? throw new ArgumentNullException(nameof(transporte));
        _gerenciadorVinculo = gerenciadorVinculo ?? throw new ArgumentNullException(nameof(gerenciadorVinculo));
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _repositorioOffsets = repositorioOffsets ?? throw new ArgumentNullException(nameof(repositorioOffsets));
        _opcoes = opcoes ?? throw new ArgumentNullException(nameof(opcoes));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _gerenciadorVinculo.TokenAtualizado += AoTokenAtualizado;
        var aguardandoTokenLogado = false;
        var tentativasErro = 0;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                DrenarSinaisTokenPendentes();
                Interlocked.Exchange(ref _rotacaoSolicitada, 0);

                CancellationTokenSource? ctsCiclo = null;
                try
                {
                    var token = await _cofre.ObterTokenAsync(stoppingToken).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(token))
                    {
                        tentativasErro = 0;
                        if (!aguardandoTokenLogado)
                        {
                            LogAguardandoToken(_logger, _relogio.AgoraUtc);
                            aguardandoTokenLogado = true;
                        }

                        await _sinalAtualizacaoToken
                            .WaitAsync(_opcoes.IntervaloEsperaSemToken, stoppingToken)
                            .ConfigureAwait(false);
                        continue;
                    }

                    aguardandoTokenLogado = false;

                    ctsCiclo = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    DefinirCtsCicloAtivo(ctsCiclo);

                    var status = await _gerenciadorVinculo.ObterStatusAsync(ctsCiclo.Token).ConfigureAwait(false);
                    var botId = status.BotId;
                    if (!botId.HasValue)
                    {
                        var identidade = await _transporte.ObterIdentidadeBotAsync(token, ctsCiclo.Token)
                            .ConfigureAwait(false);
                        botId = identidade.BotId;
                    }

                    var proximoOffset = await _repositorioOffsets
                        .ObterProximoOffsetAsync(botId.Value, ctsCiclo.Token)
                        .ConfigureAwait(false);

                    var atualizacoes = await _transporte.ReceberAtualizacoesAsync(
                        token,
                        proximoOffset,
                        _opcoes.TimeoutLongPolling,
                        ctsCiclo.Token).ConfigureAwait(false);

                    tentativasErro = 0;

                    if (atualizacoes.Count == 0)
                    {
                        continue;
                    }

                    foreach (var atualizacao in atualizacoes.OrderBy(u => u.AtualizacaoId))
                    {
                        stoppingToken.ThrowIfCancellationRequested();

                        if (atualizacao.AtualizacaoId < proximoOffset)
                        {
                            continue;
                        }

                        var resultado = await _gateway
                            .ProcessarAtualizacaoAsync(atualizacao, botId.Value, stoppingToken)
                            .ConfigureAwait(false);

                        if (resultado.RetomadoSemReexecutar)
                        {
                            LogControleRetomadoSemReexecutar(
                                _logger,
                                botId.Value,
                                atualizacao.AtualizacaoId,
                                resultado.ResultadoIncerto);
                        }

                        proximoOffset = atualizacao.AtualizacaoId + 1;
                        await _repositorioOffsets
                            .SalvarProximoOffsetAsync(botId.Value, proximoOffset, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (OperationCanceledException) when (Volatile.Read(ref _rotacaoSolicitada) != 0)
                {
                    tentativasErro = 0;
                    LogCicloReiniciadoPorRotacao(_logger, _relogio.AgoraUtc);
                }
                catch (Exception ex)
                {
                    tentativasErro++;
                    var atraso = _opcoes.PoliticaBackoff.CalcularAtraso(tentativasErro);
                    LogErroPolling(
                        _logger,
                        tentativasErro,
                        atraso.TotalMilliseconds,
                        SanitizadorLogSeguro.SanitizarTexto(ex.Message, 200));

                    await _sinalAtualizacaoToken.WaitAsync(atraso, stoppingToken).ConfigureAwait(false);
                }
                finally
                {
                    LimparCtsCicloAtivo(ctsCiclo);
                    ctsCiclo?.Dispose();
                }
            }
        }
        finally
        {
            _gerenciadorVinculo.TokenAtualizado -= AoTokenAtualizado;
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // Cancela a reedição agendada do painel fixado antes de parar o polling (N8).
        _gateway.EncerrarPainel();
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    public override void Dispose()
    {
        _sinalAtualizacaoToken.Dispose();
        base.Dispose();
    }

    private void AoTokenAtualizado()
    {
        Interlocked.Exchange(ref _rotacaoSolicitada, 1);

        lock (_travaCiclo)
        {
            try
            {
                _ctsCicloAtivo?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ciclo já encerrado.
            }
        }

        try
        {
            _sinalAtualizacaoToken.Release();
        }
        catch (ObjectDisposedException)
        {
            // Worker já descartado.
        }
    }

    private void DefinirCtsCicloAtivo(CancellationTokenSource cts)
    {
        lock (_travaCiclo)
        {
            _ctsCicloAtivo = cts;
        }
    }

    private void LimparCtsCicloAtivo(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        lock (_travaCiclo)
        {
            if (ReferenceEquals(_ctsCicloAtivo, cts))
            {
                _ctsCicloAtivo = null;
            }
        }
    }

    private void DrenarSinaisTokenPendentes()
    {
        while (_sinalAtualizacaoToken.CurrentCount > 0)
        {
            if (!_sinalAtualizacaoToken.Wait(0))
            {
                break;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Polling Telegram aguardando configuração de token no cofre local em {HorarioUtc:O}.")]
    private static partial void LogAguardandoToken(ILogger logger, DateTimeOffset horarioUtc);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ciclo de polling Telegram reiniciado após atualização de token em {HorarioUtc:O}.")]
    private static partial void LogCicloReiniciadoPorRotacao(ILogger logger, DateTimeOffset horarioUtc);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Erro transitório no polling Telegram (tentativa {Tentativa}, backoff {AtrasoMs:0} ms): {DetalheSeguro}.")]
    private static partial void LogErroPolling(ILogger logger, int tentativa, double atrasoMs, string detalheSeguro);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Atualização de controle retomada sem reexecução (BotId={BotId}, UpdateId={UpdateId}, ResultadoIncerto={ResultadoIncerto}); avançando offset.")]
    private static partial void LogControleRetomadoSemReexecutar(ILogger logger, long botId, long updateId, bool resultadoIncerto);
}
