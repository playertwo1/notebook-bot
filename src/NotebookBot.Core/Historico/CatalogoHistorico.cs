using NotebookBot.Core.Telemetria;

namespace NotebookBot.Core.Historico;

/// <summary>
/// Nomes, unidades, origens e datas locais usados pelo histórico (N7.1, D8, D9).
/// </summary>
public static class CatalogoHistorico
{
    /// <summary>Categoria de evento gravado pela central de avisos (N7.4); a chave é o nome de <see cref="TipoAviso"/>.</summary>
    public const string CategoriaEventoAviso = "aviso";

    public static string NomePtBr(MetricaHistorico metrica) => metrica switch
    {
        MetricaHistorico.CpuPercentual => "CPU",
        MetricaHistorico.GpuPercentual => "GPU",
        MetricaHistorico.RamPercentual => "RAM",
        MetricaHistorico.SsdUsoPercentual => "SSD (uso)",
        MetricaHistorico.TemperaturaMaximaCelsius => "Temperatura máxima",
        MetricaHistorico.BateriaPercentual => "Bateria",
        MetricaHistorico.PotenciaWatts => "Potência",
        MetricaHistorico.NaTomada => "Na tomada",
        MetricaHistorico.TelaLigada => "Tela ligada",
        _ => metrica.ToString()
    };

    public static string Unidade(MetricaHistorico metrica) => metrica switch
    {
        MetricaHistorico.CpuPercentual or MetricaHistorico.GpuPercentual or MetricaHistorico.RamPercentual
            or MetricaHistorico.SsdUsoPercentual or MetricaHistorico.BateriaPercentual => "%",
        MetricaHistorico.TemperaturaMaximaCelsius => "°C",
        MetricaHistorico.PotenciaWatts => "W",
        _ => "1/0"
    };

    /// <summary>Pior origem entre duas: Indisponivel &gt; Estimado &gt; Medido.</summary>
    public static OrigemValor Pior(OrigemValor a, OrigemValor b) => Gravidade(a) >= Gravidade(b) ? a : b;

    public static OrigemValor DeOrigemSensor(OrigemLeituraSensor origem) => origem switch
    {
        OrigemLeituraSensor.Medido => OrigemValor.Medido,
        OrigemLeituraSensor.Estimado => OrigemValor.Estimado,
        _ => OrigemValor.Indisponivel
    };

    public static DateOnly DiaLocal(DateTimeOffset instanteUtc, TimeZoneInfo fusoLocal)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instanteUtc, fusoLocal).DateTime);

    /// <summary>Início (meia-noite local) do dia informado, em UTC.</summary>
    public static DateTimeOffset InicioDoDiaUtc(DateOnly dia, TimeZoneInfo fusoLocal)
        => InstanteLocalParaUtc(dia.ToDateTime(TimeOnly.MinValue), fusoLocal);

    /// <summary>
    /// Converte um horário local (sem offset) para UTC. Se o horário não existe (ex.: início de horário de verão à
    /// meia-noite), usa o primeiro instante válido depois dele, sem lançar exceção.
    /// </summary>
    public static DateTimeOffset InstanteLocalParaUtc(DateTime localNaoUtc, TimeZoneInfo fusoLocal)
    {
        var local = DateTime.SpecifyKind(localNaoUtc, DateTimeKind.Unspecified);
        // Limite de 1 dia em passos de 1 min: cobre qualquer lacuna real de fuso.
        for (var i = 0; i < 24 * 60 && fusoLocal.IsInvalidTime(local); i++)
        {
            local = local.AddMinutes(1);
        }

        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, fusoLocal), TimeSpan.Zero);
    }

    private static int Gravidade(OrigemValor origem) => origem switch
    {
        OrigemValor.Medido => 0,
        OrigemValor.Estimado => 1,
        _ => 2
    };
}
