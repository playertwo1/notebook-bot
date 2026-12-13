namespace NotebookBot.Core.Telemetria;

/// <summary>
/// Cálculos puros de telemetria preservando distinção Medido vs Estimado vs Indisponível (D8, N3.6).
/// </summary>
public static class CalculadoraTelemetria
{
    public static ValorTelemetria<double> CalcularDesgastePercentual(
        ValorTelemetria<double> capacidadeOriginalMwh,
        ValorTelemetria<double> capacidadeAtualMwh)
    {
        if (!capacidadeOriginalMwh.Disponivel
            || !capacidadeAtualMwh.Disponivel
            || capacidadeOriginalMwh.Origem == OrigemLeituraSensor.Indisponivel
            || capacidadeAtualMwh.Origem == OrigemLeituraSensor.Indisponivel
            || capacidadeOriginalMwh.Valor <= 0)
        {
            return ValorTelemetria<double>.Indisponivel(
                "Capacidade original ou atual indisponível",
                "%");
        }

        var desgaste = Math.Clamp(
            (1.0 - (capacidadeAtualMwh.Valor / capacidadeOriginalMwh.Valor)) * 100.0,
            0.0,
            100.0);
        var arredondado = Math.Round(desgaste, 1);

        var origem = capacidadeOriginalMwh.Origem == OrigemLeituraSensor.Medido
            && capacidadeAtualMwh.Origem == OrigemLeituraSensor.Medido
            ? OrigemLeituraSensor.Medido
            : OrigemLeituraSensor.Estimado;

        return new ValorTelemetria<double>(
            true,
            arredondado,
            origem,
            "%",
            "CapacidadeOriginal/Atual");
    }

    public static ValorTelemetria<double> CalcularTaxaCargaDescargaWatts(
        double? taxaDiretaMw,
        bool? carregando,
        bool? descarregando,
        double? deltaCapacidadeMwh = null,
        TimeSpan? intervalo = null)
    {
        if (taxaDiretaMw.HasValue && taxaDiretaMw.Value >= 0)
        {
            var watts = Math.Round(taxaDiretaMw.Value / 1000.0, 2);
            if (descarregando == true && watts > 0)
            {
                watts = -watts;
            }

            return ValorTelemetria<double>.Medido(watts, "W", "BatteryStatus");
        }

        if (deltaCapacidadeMwh.HasValue && intervalo.HasValue && intervalo.Value > TimeSpan.Zero)
        {
            var wattsEstimados = Math.Round((deltaCapacidadeMwh.Value / 1000.0) / intervalo.Value.TotalHours, 2);
            if (carregando == true && wattsEstimados < 0)
            {
                wattsEstimados = Math.Abs(wattsEstimados);
            }
            else if (descarregando == true && wattsEstimados > 0)
            {
                wattsEstimados = -wattsEstimados;
            }

            return ValorTelemetria<double>.Estimado(wattsEstimados, "W", "VariaçãoCapacidade");
        }

        return ValorTelemetria<double>.Indisponivel("Taxa de carga/descarga não reportada", "W");
    }

    public static ValorTelemetria<TimeSpan> CalcularTempoRestante(
        int? minutosReportadosWindows,
        double? capacidadeRestanteMwh,
        double? taxaDescargaWatts,
        bool? carregadorConectado)
    {
        if (carregadorConectado == true && (!minutosReportadosWindows.HasValue || minutosReportadosWindows.Value <= 0 || minutosReportadosWindows.Value > 100_000))
        {
            return ValorTelemetria<TimeSpan>.Indisponivel("Conectado à tomada", string.Empty);
        }

        if (minutosReportadosWindows.HasValue && minutosReportadosWindows.Value > 0 && minutosReportadosWindows.Value < 100_000)
        {
            return ValorTelemetria<TimeSpan>.Estimado(
                TimeSpan.FromMinutes(minutosReportadosWindows.Value),
                string.Empty,
                "WindowsBattery");
        }

        if (capacidadeRestanteMwh.HasValue
            && capacidadeRestanteMwh.Value > 0
            && taxaDescargaWatts.HasValue
            && taxaDescargaWatts.Value < -0.5)
        {
            var horas = (capacidadeRestanteMwh.Value / 1000.0) / Math.Abs(taxaDescargaWatts.Value);
            return ValorTelemetria<TimeSpan>.Estimado(
                TimeSpan.FromHours(horas),
                string.Empty,
                "Capacidade/Taxa");
        }

        return ValorTelemetria<TimeSpan>.Indisponivel("Autonomia indisponível", string.Empty);
    }
}
