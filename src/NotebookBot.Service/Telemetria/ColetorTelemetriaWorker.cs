using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotebookBot.Core;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Service.Telemetria;

/// <summary>
/// Worker periódico leve em segundo plano que consolida snapshots de telemetria e avalia transições (N3.4, N3.5).
/// </summary>
public sealed partial class ColetorTelemetriaWorker : BackgroundService
{
    private readonly ILogger<ColetorTelemetriaWorker> _logger;
    private readonly IRelogio _relogio;
    private readonly IAgregadorTelemetria _agregador;
    private readonly OpcoesColetaTelemetria _opcoes;
    private readonly MotorAvisosTelemetria _motorAvisos;

    public ColetorTelemetriaWorker(
        ILogger<ColetorTelemetriaWorker> logger,
        IRelogio relogio,
        IAgregadorTelemetria agregador,
        OpcoesColetaTelemetria opcoes,
        MotorAvisosTelemetria motorAvisos)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _agregador = agregador ?? throw new ArgumentNullException(nameof(agregador));
        _opcoes = opcoes ?? throw new ArgumentNullException(nameof(opcoes));
        _motorAvisos = motorAvisos ?? throw new ArgumentNullException(nameof(motorAvisos));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogWorkerIniciado(_logger, _relogio.AgoraUtc, _opcoes.IntervaloColetaPeriodica.TotalSeconds);

        using var timer = new PeriodicTimer(_opcoes.IntervaloColetaPeriodica);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var snapshot = await _agregador
                    .ColetarAgoraAsync(ModoColetaTelemetria.Resumido, stoppingToken)
                    .ConfigureAwait(false);
                var falhas = snapshot.DiagnosticosColetores.Count(d => d.Estado is EstadoColetor.Falha or EstadoColetor.Timeout);
                LogColetaConcluida(_logger, snapshot.ColetadoEmUtc, falhas);

                try
                {
                    await _motorAvisos.AvaliarSnapshotAsync(snapshot, stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogErroAvaliacaoAvisos(_logger, _relogio.AgoraUtc, ex.GetType().Name);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogErroCicloColeta(_logger, _relogio.AgoraUtc, ex.GetType().Name);
            }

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
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Coletor periódico de telemetria iniciado em {HorarioUtc:O} (intervalo {IntervaloSegundos:0}s).")]
    private static partial void LogWorkerIniciado(ILogger logger, DateTimeOffset horarioUtc, double intervaloSegundos);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Snapshot de telemetria consolidado em {HorarioUtc:O} (coletores em falha/timeout: {Falhas}).")]
    private static partial void LogColetaConcluida(ILogger logger, DateTimeOffset horarioUtc, int falhas);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Erro isolado no ciclo periódico de telemetria em {HorarioUtc:O}: {TipoExcecao}.")]
    private static partial void LogErroCicloColeta(ILogger logger, DateTimeOffset horarioUtc, string tipoExcecao);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Erro isolado na avaliação de avisos de telemetria em {HorarioUtc:O}: {TipoExcecao}.")]
    private static partial void LogErroAvaliacaoAvisos(ILogger logger, DateTimeOffset horarioUtc, string tipoExcecao);
}
