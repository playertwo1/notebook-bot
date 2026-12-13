using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotebookBot.Core;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;

namespace NotebookBot.Service.Energia;

/// <summary>
/// Worker periódico leve que avalia eventos do modo /autonomo (expiração, carregador, tampa e bateria crítica)
/// e contagens regressivas vencidas de energia, notificando o proprietário via Telegram e restaurando configurações
/// anteriores sem ativar nada automaticamente na inicialização (N4.4, N4.6, D6, D11).
/// </summary>
public sealed partial class MonitorModosEnergiaWorker : BackgroundService
{
    private readonly ILogger<MonitorModosEnergiaWorker> _logger;
    private readonly IRelogio _relogio;
    private readonly GerenciadorModosEnergia _gerenciadorModos;
    private readonly GerenciadorAcoesEnergia _gerenciadorAcoes;
    private readonly ICofreCredenciais _cofre;
    private readonly ITransporteTelegram _transporte;
    private readonly GerenciadorVinculoTelegram _gerenciadorVinculo;
    private readonly OpcoesMonitoramentoEnergia _opcoes;

    public MonitorModosEnergiaWorker(
        ILogger<MonitorModosEnergiaWorker> logger,
        IRelogio relogio,
        GerenciadorModosEnergia gerenciadorModos,
        GerenciadorAcoesEnergia gerenciadorAcoes,
        ICofreCredenciais cofre,
        ITransporteTelegram transporte,
        GerenciadorVinculoTelegram gerenciadorVinculo,
        OpcoesMonitoramentoEnergia opcoes)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _gerenciadorModos = gerenciadorModos ?? throw new ArgumentNullException(nameof(gerenciadorModos));
        _gerenciadorAcoes = gerenciadorAcoes ?? throw new ArgumentNullException(nameof(gerenciadorAcoes));
        _cofre = cofre ?? throw new ArgumentNullException(nameof(cofre));
        _transporte = transporte ?? throw new ArgumentNullException(nameof(transporte));
        _gerenciadorVinculo = gerenciadorVinculo ?? throw new ArgumentNullException(nameof(gerenciadorVinculo));
        _opcoes = opcoes ?? throw new ArgumentNullException(nameof(opcoes));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogWorkerIniciado(_logger, _relogio.AgoraUtc, _opcoes.IntervaloAvaliacao.TotalSeconds);
        _gerenciadorAcoes.ContagemConcluida += AoContagemEnergiaConcluida;

        try
        {
            await ExecutarRecuperacaoInicialAsync(stoppingToken).ConfigureAwait(false);

            using var timer = new PeriodicTimer(_opcoes.IntervaloAvaliacao);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                    {
                        break;
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }

                await ExecutarCicloAvaliacaoAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _gerenciadorAcoes.ContagemConcluida -= AoContagemEnergiaConcluida;
        }
    }

    private async Task ExecutarRecuperacaoInicialAsync(CancellationToken cancellationToken)
    {
        if (!_gerenciadorModos.ObterEstadoAtual().RestauracaoAutonomoPendente)
        {
            return;
        }

        try
        {
            var resultado = await _gerenciadorModos.RecuperarAposReinicioAsync(cancellationToken).ConfigureAwait(false);
            LogRecuperacaoPosReinicio(
                _logger,
                _relogio.AgoraUtc,
                resultado.Sucesso,
                SanitizadorLogSeguro.SanitizarTexto(resultado.MensagemPtBr, 240));

            await TentarNotificarProprietarioAsync(resultado.MensagemPtBr, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogErroCiclo(_logger, _relogio.AgoraUtc, ex.GetType().Name, SanitizadorLogSeguro.SanitizarTexto(ex.Message, 200));
        }
    }

    public async Task ExecutarCicloAvaliacaoAsync(CancellationToken cancellationToken)
    {
        try
        {
            var alertas = await _gerenciadorModos.AvaliarEventosModoAutonomoAsync(cancellationToken).ConfigureAwait(false);
            foreach (var alerta in alertas)
            {
                LogAlertaAutonomo(_logger, _relogio.AgoraUtc, SanitizadorLogSeguro.SanitizarTexto(alerta, 240));
                await TentarNotificarProprietarioAsync(alerta, cancellationToken).ConfigureAwait(false);
            }

            await _gerenciadorAcoes.ProcessarContagemSeVencidaAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogErroCiclo(_logger, _relogio.AgoraUtc, ex.GetType().Name, SanitizadorLogSeguro.SanitizarTexto(ex.Message, 200));
        }
    }

    private async void AoContagemEnergiaConcluida(ContagemEnergiaPendente contagem, ResultadoOperacaoEnergia resultado)
    {
        try
        {
            var texto = resultado.Sucesso
                ? $"Ação de energia '{contagem.Acao}' executada após contagem de 30s: {resultado.MensagemPtBr}"
                : $"Falha ao executar ação de energia '{contagem.Acao}' após contagem de 30s: {resultado.MensagemPtBr}";

            LogResultadoContagem(_logger, _relogio.AgoraUtc, contagem.Acao.ToString(), resultado.Sucesso);
            await TentarNotificarProprietarioAsync(texto, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogErroCiclo(_logger, _relogio.AgoraUtc, ex.GetType().Name, SanitizadorLogSeguro.SanitizarTexto(ex.Message, 200));
        }
    }

    private async Task TentarNotificarProprietarioAsync(string mensagemPtBr, CancellationToken cancellationToken)
    {
        var token = await _cofre.ObterTokenAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        var status = await _gerenciadorVinculo.ObterStatusAsync(cancellationToken).ConfigureAwait(false);
        if (!status.PossuiProprietarioVinculado || !status.ProprietarioUserId.HasValue)
        {
            return;
        }

        await _transporte
            .EnviarMensagemAsync(token, status.ProprietarioUserId.Value, mensagemPtBr, cancellationToken)
            .ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Monitor de modos e ações de energia iniciado em {HorarioUtc:O} (intervalo {IntervaloSegundos:0.##}s).")]
    private static partial void LogWorkerIniciado(ILogger logger, DateTimeOffset horarioUtc, double intervaloSegundos);

    [LoggerMessage(Level = LogLevel.Information, Message = "Evento de modo autônomo em {HorarioUtc:O}: {ResumoSeguro}")]
    private static partial void LogAlertaAutonomo(ILogger logger, DateTimeOffset horarioUtc, string resumoSeguro);

    [LoggerMessage(Level = LogLevel.Information, Message = "Contagem regressiva de energia ({Acao}) concluída em {HorarioUtc:O} (sucesso={Sucesso}).")]
    private static partial void LogResultadoContagem(ILogger logger, DateTimeOffset horarioUtc, string acao, bool sucesso);

    [LoggerMessage(Level = LogLevel.Information, Message = "Recuperação pós-reinício de modos de energia em {HorarioUtc:O} (sucesso={Sucesso}): {ResumoSeguro}")]
    private static partial void LogRecuperacaoPosReinicio(ILogger logger, DateTimeOffset horarioUtc, bool sucesso, string resumoSeguro);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Erro isolado no monitor de energia em {HorarioUtc:O} ({TipoExcecao}): {DetalheSeguro}")]
    private static partial void LogErroCiclo(ILogger logger, DateTimeOffset horarioUtc, string tipoExcecao, string detalheSeguro);
}
