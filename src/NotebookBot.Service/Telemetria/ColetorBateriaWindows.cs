using System.Management;
using System.Runtime.InteropServices;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Service.Telemetria;

/// <summary>
/// Coletor Windows de bateria e energia via root\wmi, Win32_Battery e GetSystemPowerStatus (N3.3).
/// </summary>
public sealed class ColetorBateriaWindows : IColetorBateria
{
    public Task<BateriaSistema> ColetarAsync(CancellationToken cancellationToken)
    {
        return Task.Run(() => ColetarInterno(cancellationToken), cancellationToken);
    }

    private static BateriaSistema ColetarInterno(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var nivel = ValorTelemetria<double>.Indisponivel("Nível de bateria indisponível", "%");
        var carregadorConectado = ValorTelemetria<bool>.Indisponivel("Estado AC indisponível");
        var carregando = ValorTelemetria<bool>.Indisponivel("Estado de carga indisponível");
        var ciclos = ValorTelemetria<int>.Indisponivel("Ciclos indisponíveis");
        var capOriginal = ValorTelemetria<double>.Indisponivel("BatteryStaticData indisponível", "mWh");
        var capAtual = ValorTelemetria<double>.Indisponivel("BatteryFullChargedCapacity indisponível", "mWh");
        var capRestante = ValorTelemetria<double>.Indisponivel("RemainingCapacity indisponível", "mWh");

        double? taxaMw = null;
        bool? flagCarregando = null;
        bool? flagDescarregando = null;
        int? minutosRestantesWindows = null;

        if (GetSystemPowerStatus(out var sps))
        {
            if (sps.BatteryLifePercent <= 100)
            {
                nivel = ValorTelemetria<double>.Medido(sps.BatteryLifePercent, "%", "GetSystemPowerStatus");
            }

            if (sps.ACLineStatus is 0 or 1)
            {
                carregadorConectado = ValorTelemetria<bool>.Medido(sps.ACLineStatus == 1, string.Empty, "GetSystemPowerStatus");
            }

            var isCharging = (sps.BatteryFlag & 8) != 0;
            carregando = ValorTelemetria<bool>.Medido(isCharging, string.Empty, "GetSystemPowerStatus");
            flagCarregando = isCharging;
            if (sps.BatteryLifeTime != uint.MaxValue && sps.BatteryLifeTime > 0)
            {
                minutosRestantesWindows = (int)Math.Round(sps.BatteryLifeTime / 60.0);
            }
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var bs = new ManagementObjectSearcher(
                @"root\wmi",
                "SELECT PowerOnline, Charging, Discharging, ChargeRate, DischargeRate, RemainingCapacity FROM BatteryStatus");
            foreach (ManagementBaseObject obj in bs.Get())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var powerOnline = Convert.ToBoolean(obj["PowerOnline"]);
                var charging = Convert.ToBoolean(obj["Charging"]);
                var discharging = Convert.ToBoolean(obj["Discharging"]);
                carregadorConectado = ValorTelemetria<bool>.Medido(powerOnline, string.Empty, "WMI BatteryStatus");
                carregando = ValorTelemetria<bool>.Medido(charging, string.Empty, "WMI BatteryStatus");
                flagCarregando = charging;
                flagDescarregando = discharging;

                var remaining = Convert.ToDouble(obj["RemainingCapacity"]);
                if (remaining > 0)
                {
                    capRestante = ValorTelemetria<double>.Medido(remaining, "mWh", "WMI BatteryStatus");
                }

                var chargeRate = Convert.ToDouble(obj["ChargeRate"]);
                var dischargeRate = Convert.ToDouble(obj["DischargeRate"]);
                if (charging && chargeRate > 0)
                {
                    taxaMw = chargeRate;
                }
                else if (discharging && dischargeRate > 0)
                {
                    taxaMw = dischargeRate;
                }
                else if (chargeRate == 0 && dischargeRate == 0)
                {
                    taxaMw = 0;
                }

                break;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Degrada sem falha.
        }

        capAtual = LerUnicoValorWmi(@"root\wmi", "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity", "FullChargedCapacity", "mWh", "WMI BatteryFullChargedCapacity", cancellationToken);
        capOriginal = LerUnicoValorWmi(@"root\wmi", "SELECT DesignedCapacity FROM BatteryStaticData", "DesignedCapacity", "mWh", "WMI BatteryStaticData", cancellationToken);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var cc = new ManagementObjectSearcher(@"root\wmi", "SELECT CycleCount FROM BatteryCycleCount");
            foreach (ManagementBaseObject obj in cc.Get())
            {
                var c = Convert.ToInt32(obj["CycleCount"]);
                ciclos = ValorTelemetria<int>.Medido(c, "ciclos", "WMI BatteryCycleCount");
                break;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Degrada sem falha.
        }

        var desgaste = CalculadoraTelemetria.CalcularDesgastePercentual(capOriginal, capAtual);
        var taxaWatts = CalculadoraTelemetria.CalcularTaxaCargaDescargaWatts(taxaMw, flagCarregando, flagDescarregando);
        var consumoSistemaWatts = flagDescarregando == true && taxaWatts.Disponivel
            ? ValorTelemetria<double>.Estimado(Math.Abs(taxaWatts.Valor), "W", "DischargeRate")
            : ValorTelemetria<double>.Indisponivel("Medidor de watts do sistema indisponível na tomada", "W");

        var tempoRestante = CalculadoraTelemetria.CalcularTempoRestante(
            minutosRestantesWindows,
            capRestante.Disponivel ? capRestante.Valor : null,
            taxaWatts.Disponivel ? taxaWatts.Valor : null,
            carregadorConectado.Disponivel ? carregadorConectado.Valor : null);

        var estado = !nivel.Disponivel || !capOriginal.Disponivel ? EstadoColetor.Degradado : EstadoColetor.Ok;

        return new BateriaSistema(
            nivel,
            carregadorConectado,
            carregando,
            ciclos,
            capOriginal,
            capAtual,
            capRestante,
            desgaste,
            taxaWatts,
            consumoSistemaWatts,
            tempoRestante,
            estado);
    }

    private static ValorTelemetria<double> LerUnicoValorWmi(
        string ns,
        string query,
        string propriedade,
        string unidade,
        string fonte,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var searcher = new ManagementObjectSearcher(ns, query);
            foreach (ManagementBaseObject obj in searcher.Get())
            {
                var val = Convert.ToDouble(obj[propriedade]);
                if (val > 0)
                {
                    return ValorTelemetria<double>.Medido(val, unidade, fonte);
                }
            }

            return ValorTelemetria<double>.Indisponivel($"{propriedade} indisponível", unidade);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return ValorTelemetria<double>.Indisponivel($"{propriedade} indisponível", unidade);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);
}
