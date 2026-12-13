using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotebookBot.Core;
using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;

namespace NotebookBot.Service.Automacoes;

/// <summary>
/// Worker de automações (N6.3–N6.6): a cada 30 s avalia o ciclo do agendador protegido e as regras do /inteligente;
/// no início recupera agendamentos deixados em "Disparando" (nunca reexecuta). Avisos vão só ao dono vinculado.
/// </summary>
public sealed class MonitorAutomacoesWorker : BackgroundService
{
    public static readonly TimeSpan IntervaloPadrao = TimeSpan.FromSeconds(30);

    private readonly ILogger<MonitorAutomacoesWorker> _logger;
    private readonly IRelogio _relogio;
    private readonly GerenciadorAgendamentosProtegidos _agendador;
    private readonly ControladorInteligente _inteligente;
    private readonly ICofreCredenciais _cofre;
    private readonly ITransporteTelegram _transporte;
    private readonly GerenciadorVinculoTelegram _gerenciadorVinculo;

    public MonitorAutomacoesWorker(
        ILogger<MonitorAutomacoesWorker> logger,
        IRelogio relogio,
        GerenciadorAgendamentosProtegidos agendador,
        ControladorInteligente inteligente,
        ICofreCredenciais cofre,
        ITransporteTelegram transporte,
        GerenciadorVinculoTelegram gerenciadorVinculo)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _agendador = agendador ?? throw new ArgumentNullException(nameof(agendador));
        _inteligente = inteligente ?? throw new ArgumentNullException(nameof(inteligente));
        _cofre = cofre ?? throw new ArgumentNullException(nameof(cofre));
        _transporte = transporte ?? throw new ArgumentNullException(nameof(transporte));
        _gerenciadorVinculo = gerenciadorVinculo ?? throw new ArgumentNullException(nameof(gerenciadorVinculo));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await ExecutarRecuperacaoInicialAsync(stoppingToken).ConfigureAwait(false);

        using var timer = new PeriodicTimer(IntervaloPadrao);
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

            await ExecutarCicloAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>Agendamentos em "Disparando" nunca são reexecutados: reiniciar vira concluído; os demais, interrompidos.</summary>
    public async Task ExecutarRecuperacaoInicialAsync(CancellationToken cancellationToken)
    {
        try
        {
            foreach (var aviso in await _agendador.RecuperarAposInicioAsync(cancellationToken).ConfigureAwait(false))
            {
                await NotificarProprietarioAsync(aviso, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha ao recuperar agendamentos protegidos após o início em {InstanteUtc}.", _relogio.AgoraUtc);
        }
    }

    public async Task ExecutarCicloAsync(CancellationToken cancellationToken)
    {
        try
        {
            var avisos = await _agendador.AvaliarCicloAsync(_relogio.AgoraUtc, cancellationToken).ConfigureAwait(false);
            foreach (var aviso in avisos)
            {
                await NotificarProprietarioAsync(aviso, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha no ciclo do agendador protegido em {InstanteUtc}.", _relogio.AgoraUtc);
        }

        try
        {
            var relatorio = await _inteligente.ExecutarCicloAsync(cancellationToken).ConfigureAwait(false);
            if (relatorio.Resultado == ResultadoCicloInteligente.Aplicado)
            {
                await NotificarProprietarioAsync($"/inteligente: {relatorio.MensagemPtBr}", cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha no ciclo do /inteligente em {InstanteUtc}.", _relogio.AgoraUtc);
        }
    }

    private async Task NotificarProprietarioAsync(string mensagem, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mensagem))
        {
            return;
        }

        var token = await _cofre.ObterTokenAsync(cancellationToken).ConfigureAwait(false);
        var status = await _gerenciadorVinculo.ObterStatusAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token) || !status.PossuiProprietarioVinculado || !status.ProprietarioUserId.HasValue)
        {
            return;
        }

        await _transporte.EnviarMensagemAsync(token, status.ProprietarioUserId.Value, mensagem, cancellationToken)
            .ConfigureAwait(false);
    }
}
