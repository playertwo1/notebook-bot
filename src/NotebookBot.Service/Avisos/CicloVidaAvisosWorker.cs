using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotebookBot.Core;
using NotebookBot.Core.Historico;

namespace NotebookBot.Service.Avisos;

/// <summary>
/// Worker de avisos do serviço (N7.4): no início registra o ciclo de vida (D4 itens 1, 6 e 20); a cada 60 s grava
/// o heartbeat, envia os relatórios periódicos devidos (24 e 25) e reenvia a outbox da central. Ao parar de forma
/// limpa grava o marcador de encerramento, que é o que permite inferir desligamento inesperado no próximo início.
/// </summary>
public sealed class CicloVidaAvisosWorker : BackgroundService
{
    public static readonly TimeSpan IntervaloHeartbeat = TimeSpan.FromSeconds(60);

    private readonly ILogger<CicloVidaAvisosWorker> _logger;
    private readonly IRelogio _relogio;
    private readonly CicloVidaAvisos _cicloVida;
    private readonly RelatoriosAvisos _relatorios;
    private readonly CentralAvisos _central;

    public CicloVidaAvisosWorker(
        ILogger<CicloVidaAvisosWorker> logger,
        IRelogio relogio,
        CicloVidaAvisos cicloVida,
        RelatoriosAvisos relatorios,
        CentralAvisos central)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _cicloVida = cicloVida ?? throw new ArgumentNullException(nameof(cicloVida));
        _relatorios = relatorios ?? throw new ArgumentNullException(nameof(relatorios));
        _central = central ?? throw new ArgumentNullException(nameof(central));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _cicloVida.IniciarAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha ao registrar o ciclo de vida dos avisos em {InstanteUtc}.", _relogio.AgoraUtc);
        }

        await CicloAsync(stoppingToken).ConfigureAwait(false);

        using var timer = new PeriodicTimer(IntervaloHeartbeat);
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

            await CicloAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // Marca antes de base.StopAsync: a parada pedida pelo host é encerramento limpo, não falha (D4 item 6).
        try
        {
            _cicloVida.MarcarEncerramentoLimpo();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha ao registrar o encerramento limpo em {InstanteUtc}.", _relogio.AgoraUtc);
        }

        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task CicloAsync(CancellationToken cancellationToken)
    {
        try
        {
            _cicloVida.RegistrarHeartbeat();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha ao gravar o heartbeat em {InstanteUtc}.", _relogio.AgoraUtc);
        }

        try
        {
            await _relatorios.AvaliarAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha ao avaliar relatórios periódicos em {InstanteUtc}.", _relogio.AgoraUtc);
        }

        try
        {
            await _central.DrenarAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha ao reenviar a outbox de avisos em {InstanteUtc}.", _relogio.AgoraUtc);
        }
    }
}
