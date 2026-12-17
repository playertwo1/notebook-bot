using NotebookBot.Core.Historico;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Tests;

internal static class AuxiliaresAvisosTeste
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    internal static SnapshotSistema Snap(
        DateTimeOffset t,
        double cpu = 20,
        double ram = 50,
        double temp = 60,
        double livreGb = 200,
        double nivel = 80,
        bool carregador = true,
        double? watts = null,
        double? capAtual = null,
        double? capOrig = null,
        bool internet = true,
        string? wifi = null)
    {
        var desempenho = new DesempenhoSistema(
            ValorTelemetria<double>.Medido(cpu, "%"),
            ValorTelemetria<double>.Indisponivel(null, "%"),
            ValorTelemetria<string>.Indisponivel(null),
            ValorTelemetria<double>.Indisponivel(null, "GB"),
            ValorTelemetria<double>.Indisponivel(null, "GB"),
            ValorTelemetria<double>.Medido(ram, "%"),
            ValorTelemetria<double>.Medido(livreGb, "GB"),
            ValorTelemetria<double>.Indisponivel(null, "GB"),
            ValorTelemetria<double>.Medido(60, "%"),
            ValorTelemetria<string>.Indisponivel(null),
            ValorTelemetria<TimeSpan>.Indisponivel(null),
            [],
            ValorTelemetria<int>.Indisponivel(null));

        var bateria = new BateriaSistema(
            ValorTelemetria<double>.Medido(nivel, "%"),
            ValorTelemetria<bool>.Medido(carregador),
            ValorTelemetria<bool>.Indisponivel(null),
            ValorTelemetria<int>.Indisponivel(null),
            capOrig is null ? ValorTelemetria<double>.Indisponivel(null, "mWh") : ValorTelemetria<double>.Medido(capOrig.Value, "mWh"),
            capAtual is null ? ValorTelemetria<double>.Indisponivel(null, "mWh") : ValorTelemetria<double>.Medido(capAtual.Value, "mWh"),
            ValorTelemetria<double>.Indisponivel(null, "mWh"),
            ValorTelemetria<double>.Indisponivel(null, "%"),
            watts is null ? ValorTelemetria<double>.Indisponivel(null, "W") : ValorTelemetria<double>.Medido(watts.Value, "W"),
            ValorTelemetria<double>.Indisponivel(null, "W"),
            ValorTelemetria<TimeSpan>.Indisponivel(null));

        var termico = new TermicoSistema(
            ValorTelemetria<double>.Medido(temp, "°C"),
            ValorTelemetria<double>.Indisponivel(null, "°C"),
            ValorTelemetria<double>.Indisponivel(null, "°C"),
            ValorTelemetria<double>.Indisponivel(null, "°C"),
            []);

        var rede = new RedeSistema(
            ValorTelemetria<bool>.Medido(internet),
            ValorTelemetria<bool>.Medido(wifi is not null),
            wifi is null ? ValorTelemetria<string>.Indisponivel(null) : ValorTelemetria<string>.Medido(wifi),
            ValorTelemetria<string>.Indisponivel(null),
            ValorTelemetria<double>.Indisponivel(null, "Mbps"),
            ValorTelemetria<double>.Indisponivel(null, "kbps"),
            ValorTelemetria<double>.Indisponivel(null, "kbps"),
            ValorTelemetria<int>.Indisponivel(null, "%"));

        var samsung = new SamsungSistema(
            ValorTelemetria<bool>.Indisponivel(null),
            ValorTelemetria<int>.Indisponivel(null, "%"),
            ValorTelemetria<string>.Indisponivel(null),
            ValorTelemetria<bool>.Indisponivel(null));

        return new SnapshotSistema(t, desempenho, bateria, termico, rede, samsung, []);
    }

    internal sealed class DestinoFalso : IDestinoAvisosDono
    {
        public DestinoAvisoDono? Destino { get; set; } = new("token-sintetico", 42);

        public Task<DestinoAvisoDono?> ObterAsync(CancellationToken cancellationToken = default) => Task.FromResult(Destino);
    }

    internal sealed class HistoricoFalso : IRepositorioHistorico
    {
        public List<EventoHistorico> Eventos { get; } = [];
        public PontoSerie[] SerieBaseline { get; set; } = [];

        public Task RegistrarAmostrasAsync(IReadOnlyList<AmostraHistorico> amostras, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RegistrarEventoAsync(EventoHistorico evento, CancellationToken cancellationToken = default)
        {
            Eventos.Add(evento);
            return Task.CompletedTask;
        }

        public Task<SerieHistorico> ObterSerieAsync(MetricaHistorico metrica, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(new SerieHistorico(metrica, metrica.ToString(), "W", metrica == MetricaHistorico.PotenciaWatts ? SerieBaseline : []));

        public Task<IReadOnlyList<EventoHistorico>> ObterEventosAsync(DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<EventoHistorico>>(Eventos.ToArray());

        public Task<IReadOnlyList<ResumoDiario>> ObterResumosDiariosAsync(DateOnly inicio, DateOnly fim, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ResumoDiario>>([]);

        public Task<IReadOnlyList<ResumoMensal>> ObterResumosMensaisAsync(int anoInicio, int mesInicio, int anoFim, int mesFim, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ResumoMensal>>([]);

        public Task<ResultadoManutencaoHistorico> ConsolidarEExpurgarAsync(DateTimeOffset agoraUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(new ResultadoManutencaoHistorico(0, 0, 0));
    }

    internal sealed class AnaliticoFalso : IAnaliticoHistorico
    {
        public Task<RelatorioPeriodo> GerarRelatorioAsync(PeriodoRelatorio periodo, CancellationToken cancellationToken = default)
            => Task.FromResult(new RelatorioPeriodo(
                periodo,
                BaseUtc.AddDays(-1),
                BaseUtc,
                periodo.ToString(),
                [new IndicadorHistorico("consumo", "Consumo", 1.2, "kWh", OrigemValor.Estimado, null)],
                [],
                []));
    }
}
