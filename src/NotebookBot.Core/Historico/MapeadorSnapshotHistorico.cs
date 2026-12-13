using NotebookBot.Core.Telemetria;

namespace NotebookBot.Core.Historico;

/// <summary>
/// Converte um snapshot de telemetria (N3) em amostras das 9 métricas do histórico, preservando a origem de cada leitura.
/// Campo sem leitura gera amostra com valor nulo e origem Indisponivel; nunca zero.
/// </summary>
public static class MapeadorSnapshotHistorico
{
    public static IReadOnlyList<AmostraHistorico> ParaAmostras(SnapshotSistema snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var instante = snapshot.ColetadoEmUtc.ToUniversalTime();
        var desempenho = snapshot.Desempenho;
        var bateria = snapshot.Bateria;
        var termico = snapshot.Termico;

        var temperaturas = new[]
        {
            termico.TemperaturaCpuCelsius,
            termico.TemperaturaGpuCelsius,
            termico.TemperaturaSsdCelsius,
            termico.TemperaturaMaximaZonaAcpiCelsius
        }.Where(t => t.Disponivel && t.Origem != OrigemLeituraSensor.Indisponivel).ToArray();

        var temperaturaMaxima = temperaturas.Length == 0
            ? CriarAmostra(instante, MetricaHistorico.TemperaturaMaximaCelsius, null, OrigemValor.Indisponivel)
            : CriarAmostra(
                instante,
                MetricaHistorico.TemperaturaMaximaCelsius,
                temperaturas.Max(t => t.Valor),
                temperaturas.Select(t => CatalogoHistorico.DeOrigemSensor(t.Origem)).Aggregate(CatalogoHistorico.Pior));

        var naTomada = bateria.CarregadorConectado.Disponivel && bateria.CarregadorConectado.Origem != OrigemLeituraSensor.Indisponivel
            ? CriarAmostra(
                instante,
                MetricaHistorico.NaTomada,
                bateria.CarregadorConectado.Valor ? 1d : 0d,
                CatalogoHistorico.DeOrigemSensor(bateria.CarregadorConectado.Origem))
            : CriarAmostra(instante, MetricaHistorico.NaTomada, null, OrigemValor.Indisponivel);

        return
        [
            Amostra(instante, MetricaHistorico.CpuPercentual, desempenho.UsoCpuPercentual),
            Amostra(instante, MetricaHistorico.GpuPercentual, desempenho.UsoGpuPercentual),
            Amostra(instante, MetricaHistorico.RamPercentual, desempenho.UsoRamPercentual),
            Amostra(instante, MetricaHistorico.SsdUsoPercentual, desempenho.UsoDiscoPercentual),
            temperaturaMaxima,
            Amostra(instante, MetricaHistorico.BateriaPercentual, bateria.NivelPercentual),
            Amostra(instante, MetricaHistorico.PotenciaWatts, bateria.ConsumoSistemaWatts),
            naTomada,
            // Não há fonte de "tela ligada" no snapshot (N3): registrada como Indisponivel até existir sensor.
            CriarAmostra(instante, MetricaHistorico.TelaLigada, null, OrigemValor.Indisponivel)
        ];
    }

    private static AmostraHistorico Amostra(DateTimeOffset instante, MetricaHistorico metrica, ValorTelemetria<double> valor)
    {
        if (!valor.Disponivel || valor.Origem == OrigemLeituraSensor.Indisponivel)
        {
            return CriarAmostra(instante, metrica, null, OrigemValor.Indisponivel);
        }

        return CriarAmostra(instante, metrica, valor.Valor, CatalogoHistorico.DeOrigemSensor(valor.Origem));
    }

    private static AmostraHistorico CriarAmostra(DateTimeOffset instante, MetricaHistorico metrica, double? valor, OrigemValor origem)
        => new(instante, metrica, valor, origem);
}
