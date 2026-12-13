using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotebookBot.Core;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Service.Historico;

/// <summary>
/// Grava a cada intervalo (60 s) as 9 métricas do histórico a partir do snapshot de telemetria (N7.2)
/// e executa a manutenção (consolidação e expurgo) uma vez por dia local.
/// </summary>
public sealed partial class AmostradorHistoricoWorker : BackgroundService
{
    private readonly ILogger<AmostradorHistoricoWorker> _logger;
    private readonly IRelogio _relogio;
    private readonly IAgregadorTelemetria _agregador;
    private readonly IRepositorioHistorico _repositorio;
    private readonly OpcoesHistorico _opcoes;
    private readonly Func<TimeZoneInfo> _fusoLocal;

    public AmostradorHistoricoWorker(
        ILogger<AmostradorHistoricoWorker> logger,
        IRelogio relogio,
        IAgregadorTelemetria agregador,
        IRepositorioHistorico repositorio,
        OpcoesHistorico opcoes,
        Func<TimeZoneInfo>? fusoLocal = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _agregador = agregador ?? throw new ArgumentNullException(nameof(agregador));
        _repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        _opcoes = opcoes ?? throw new ArgumentNullException(nameof(opcoes));
        _fusoLocal = fusoLocal ?? (() => TimeZoneInfo.Local);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogIniciado(_logger, _relogio.AgoraUtc, _opcoes.IntervaloAmostragem.TotalSeconds);

        using var timer = new PeriodicTimer(_opcoes.IntervaloAmostragem);
        DateTimeOffset? ultimoInstanteGravado = null;
        DateOnly? diaUltimaManutencao = null;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var snapshot = await _agregador.ObterUltimoSnapshotOuColetarAsync(stoppingToken).ConfigureAwait(false);

                // Snapshot em cache pode repetir o mesmo instante: não grava duplicata.
                if (ultimoInstanteGravado != snapshot.ColetadoEmUtc)
                {
                    await _repositorio.RegistrarAmostrasAsync(MapeadorSnapshotHistorico.ParaAmostras(snapshot), stoppingToken).ConfigureAwait(false);
                    ultimoInstanteGravado = snapshot.ColetadoEmUtc;
                }

                var hoje = CatalogoHistorico.DiaLocal(_relogio.AgoraUtc, _fusoLocal());
                if (diaUltimaManutencao != hoje)
                {
                    var resultado = await _repositorio.ConsolidarEExpurgarAsync(_relogio.AgoraUtc, stoppingToken).ConfigureAwait(false);
                    diaUltimaManutencao = hoje;
                    LogManutencao(_logger, resultado.DiasConsolidados, resultado.AmostrasRemovidas, resultado.EventosRemovidos);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogErroCiclo(_logger, _relogio.AgoraUtc, ex.GetType().Name);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Amostrador do histórico iniciado em {HorarioUtc:O} (intervalo {IntervaloSegundos:0}s).")]
    private static partial void LogIniciado(ILogger logger, DateTimeOffset horarioUtc, double intervaloSegundos);

    [LoggerMessage(Level = LogLevel.Information, Message = "Manutenção do histórico: {DiasConsolidados} dia(s) consolidado(s), {AmostrasRemovidas} amostra(s) e {EventosRemovidos} evento(s) expurgados.")]
    private static partial void LogManutencao(ILogger logger, int diasConsolidados, int amostrasRemovidas, int eventosRemovidos);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Erro isolado no ciclo do histórico em {HorarioUtc:O}: {TipoExcecao}.")]
    private static partial void LogErroCiclo(ILogger logger, DateTimeOffset horarioUtc, string tipoExcecao);
}
