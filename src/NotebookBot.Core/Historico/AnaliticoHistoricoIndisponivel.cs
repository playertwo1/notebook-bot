namespace NotebookBot.Core.Historico;

/// <summary>
/// Registro padrão de IAnaliticoHistorico enquanto o histórico real não estiver integrado (DI com TryAddSingleton).
/// Devolve todos os indicadores como Indisponivel, sem série nem evento: nunca zero.
/// </summary>
public sealed class AnaliticoHistoricoIndisponivel : IAnaliticoHistorico
{
    private const string Observacao = "Histórico local ainda não disponível neste serviço.";

    private readonly IRelogio _relogio;

    public AnaliticoHistoricoIndisponivel(IRelogio relogio)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
    }

    public Task<RelatorioPeriodo> GerarRelatorioAsync(PeriodoRelatorio periodo, CancellationToken cancellationToken = default)
    {
        var agora = _relogio.AgoraUtc;
        var indicadores = new[]
        {
            ("consumo_kwh", "Consumo estimado", "kWh"),
            ("custo_reais", "Custo estimado", "R$"),
            ("potencia_media_w", "Potência média", "W"),
            ("autonomia_estimada", "Autonomia estimada", "min"),
            ("temperatura_maxima", "Temperatura máxima", "°C"),
            ("cpu_media", "CPU média", "%"),
            ("ram_media", "RAM média", "%"),
        }
        .Select(i => new IndicadorHistorico(i.Item1, i.Item2, null, i.Item3, OrigemValor.Indisponivel, Observacao))
        .ToArray();

        return Task.FromResult(new RelatorioPeriodo(
            periodo,
            agora,
            agora,
            TituloPeriodo(periodo),
            indicadores,
            [],
            []));
    }

    private static string TituloPeriodo(PeriodoRelatorio periodo) => periodo switch
    {
        PeriodoRelatorio.Hoje => "Relatório de hoje",
        PeriodoRelatorio.Ontem => "Relatório de ontem",
        PeriodoRelatorio.Ultimos7Dias => "Relatório dos últimos 7 dias",
        _ => "Relatório do mês atual"
    };
}
