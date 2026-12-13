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
    {
        var localMeiaNoite = new DateTime(dia.Year, dia.Month, dia.Day, 0, 0, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localMeiaNoite, fusoLocal), TimeSpan.Zero);
    }

    private static int Gravidade(OrigemValor origem) => origem switch
    {
        OrigemValor.Medido => 0,
        OrigemValor.Estimado => 1,
        _ => 2
    };
}
