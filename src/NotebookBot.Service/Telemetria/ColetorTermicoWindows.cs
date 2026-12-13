using System.Diagnostics;
using System.Management;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Service.Telemetria;

/// <summary>
/// Coletor Windows de temperaturas (PDH Thermal Zone Information com fallback WMI MSAcpi_ThermalZoneTemperature) (N3.3).
/// </summary>
public sealed class ColetorTermicoWindows : IColetorTermico
{
    public Task<TermicoSistema> ColetarAsync(CancellationToken cancellationToken)
    {
        return Task.Run(() => ColetarInterno(cancellationToken), cancellationToken);
    }

    private static TermicoSistema ColetarInterno(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var zonas = new List<LeituraZonaTermica>();
        var cpuTemp = ValorTelemetria<double>.Indisponivel("Sensor térmico dedicado de CPU indisponível sem driver ring0", "°C");
        var gpuTemp = ValorTelemetria<double>.Indisponivel("Sensor térmico dedicado de GPU indisponível via WMI/PDH padrão", "°C");
        var ssdTemp = ValorTelemetria<double>.Indisponivel("Temperatura SMART/StorageReliability indisponível sem elevação", "°C");

        try
        {
            var categoria = new PerformanceCounterCategory("Thermal Zone Information");
            foreach (var instancia in categoria.GetInstanceNames())
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var counter = new PerformanceCounter("Thermal Zone Information", "Temperature", instancia, readOnly: true);
                    var kelvin = counter.NextValue();
                    if (kelvin > 200 && kelvin < 500)
                    {
                        var celsius = Math.Round(kelvin - 273.15, 1);
                        zonas.Add(new LeituraZonaTermica(
                            instancia,
                            ValorTelemetria<double>.Medido(celsius, "°C", "PDH Thermal Zone")));
                    }
                }
                catch
                {
                    // Ignora instância térmica inacessível.
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Fallback WMI abaixo.
        }

        if (zonas.Count == 0)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var searcher = new ManagementObjectSearcher(
                    @"root\wmi",
                    "SELECT InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
                foreach (ManagementBaseObject obj in searcher.Get())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var decimosKelvin = Convert.ToDouble(obj["CurrentTemperature"]);
                    if (decimosKelvin > 2000 && decimosKelvin < 5000)
                    {
                        var celsius = Math.Round((decimosKelvin - 2732.0) / 10.0, 1);
                        var nome = obj["InstanceName"]?.ToString() ?? $"Zona_{zonas.Count}";
                        zonas.Add(new LeituraZonaTermica(
                            nome,
                            ValorTelemetria<double>.Medido(celsius, "°C", "WMI MSAcpi_ThermalZoneTemperature")));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Mantém degradação controlada.
            }
        }

        var maxAcpi = zonas.Count > 0
            ? ValorTelemetria<double>.Medido(
                zonas.Max(z => z.TemperaturaCelsius.Valor),
                "°C",
                zonas[0].TemperaturaCelsius.Fonte)
            : ValorTelemetria<double>.Indisponivel("Zonas térmicas ACPI indisponíveis", "°C");

        var estado = zonas.Count > 0 ? EstadoColetor.Degradado : EstadoColetor.Falha;
        return new TermicoSistema(cpuTemp, gpuTemp, ssdTemp, maxAcpi, zonas, estado);
    }
}
