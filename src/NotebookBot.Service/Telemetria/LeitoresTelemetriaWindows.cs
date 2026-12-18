using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Service.Telemetria;

/// <summary>
/// Abstração de um contador PDH persistente para permitir reuso entre ciclos e testes determinísticos.
/// </summary>
public interface IContadorDesempenho : IDisposable
{
    string NomeInstancia { get; }
    float ProximoValor();
}

/// <summary>
/// Fábrica de contadores PDH (CPU, GPU Engine e Thermal Zone Information).
/// </summary>
public interface IFabricaContadoresPdh
{
    IContadorDesempenho? CriarContadorCpu();
    IReadOnlyList<string> ObterInstanciasCategoria(string categoria);
    IContadorDesempenho CriarContador(string categoria, string contador, string instancia);
}

internal sealed class ContadorDesempenhoWindows(PerformanceCounter contador, string nomeInstancia) : IContadorDesempenho
{
    public string NomeInstancia { get; } = nomeInstancia;

    public float ProximoValor() => contador.NextValue();

    public void Dispose() => contador.Dispose();
}

public sealed class FabricaContadoresPdhWindows : IFabricaContadoresPdh
{
    public IContadorDesempenho? CriarContadorCpu()
    {
        try
        {
            return new ContadorDesempenhoWindows(
                new PerformanceCounter("Processor Information", "% Processor Utility", "_Total", readOnly: true),
                "_Total");
        }
        catch
        {
            try
            {
                return new ContadorDesempenhoWindows(
                    new PerformanceCounter("Processor", "% Processor Time", "_Total", readOnly: true),
                    "_Total");
            }
            catch
            {
                return null;
            }
        }
    }

    public IReadOnlyList<string> ObterInstanciasCategoria(string categoria)
    {
        var cat = new PerformanceCounterCategory(categoria);
        return cat.GetInstanceNames();
    }

    public IContadorDesempenho CriarContador(string categoria, string contador, string instancia)
    {
        return new ContadorDesempenhoWindows(
            new PerformanceCounter(categoria, contador, instancia, readOnly: true),
            instancia);
    }
}

/// <summary>
/// Leituras de sistema operacional, WMI e processos utilizadas pelo <see cref="ColetorDesempenhoWindows"/>.
/// </summary>
public interface ILeitorDesempenhoSistema
{
    (ValorTelemetria<double> UsadaGb, ValorTelemetria<double> TotalGb, ValorTelemetria<double> UsoPct) LerMemoria();
    (ValorTelemetria<double> LivreGb, ValorTelemetria<double> TotalGb, ValorTelemetria<double> UsoPct) LerEspacoDisco();
    ValorTelemetria<string> LerSaudeSsd(CancellationToken cancellationToken);
    ValorTelemetria<string> LerNomeGpu(CancellationToken cancellationToken);
    (IReadOnlyList<ConsumidorRam> Top, ValorTelemetria<int> TotalProcessos) LerTopConsumidoresRam(int quantidade, CancellationToken cancellationToken);
}

public sealed partial class LeitorDesempenhoSistemaWindows : ILeitorDesempenhoSistema
{
    public (ValorTelemetria<double> UsadaGb, ValorTelemetria<double> TotalGb, ValorTelemetria<double> UsoPct) LerMemoria()
    {
        try
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (!GlobalMemoryStatusEx(ref status) || status.ullTotalPhys == 0)
            {
                return (
                    ValorTelemetria<double>.Indisponivel("GlobalMemoryStatusEx falhou", "GB"),
                    ValorTelemetria<double>.Indisponivel("GlobalMemoryStatusEx falhou", "GB"),
                    ValorTelemetria<double>.Indisponivel("GlobalMemoryStatusEx falhou", "%"));
            }

            const double bytesPorGb = 1024d * 1024d * 1024d;
            var totalGb = Math.Round(status.ullTotalPhys / bytesPorGb, 2);
            var disponivelGb = status.ullAvailPhys / bytesPorGb;
            var usadaGb = Math.Round(Math.Max(0, totalGb - disponivelGb), 2);
            var pct = Math.Round((usadaGb / totalGb) * 100.0, 1);

            return (
                ValorTelemetria<double>.Medido(usadaGb, "GB", "GlobalMemoryStatusEx"),
                ValorTelemetria<double>.Medido(totalGb, "GB", "GlobalMemoryStatusEx"),
                ValorTelemetria<double>.Medido(pct, "%", "GlobalMemoryStatusEx"));
        }
        catch
        {
            return (
                ValorTelemetria<double>.Indisponivel("Falha ao consultar memória", "GB"),
                ValorTelemetria<double>.Indisponivel("Falha ao consultar memória", "GB"),
                ValorTelemetria<double>.Indisponivel("Falha ao consultar memória", "%"));
        }
    }

    public (ValorTelemetria<double> LivreGb, ValorTelemetria<double> TotalGb, ValorTelemetria<double> UsoPct) LerEspacoDisco()
    {
        try
        {
            var raizSistema = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            var drive = new DriveInfo(raizSistema);
            if (!drive.IsReady || drive.TotalSize <= 0)
            {
                return (
                    ValorTelemetria<double>.Indisponivel("Unidade não pronta", "GB"),
                    ValorTelemetria<double>.Indisponivel("Unidade não pronta", "GB"),
                    ValorTelemetria<double>.Indisponivel("Unidade não pronta", "%"));
            }

            const double bytesPorGb = 1024d * 1024d * 1024d;
            var totalGb = Math.Round(drive.TotalSize / bytesPorGb, 1);
            var livreGb = Math.Round(drive.AvailableFreeSpace / bytesPorGb, 1);
            var pctUso = Math.Round(((drive.TotalSize - drive.AvailableFreeSpace) / (double)drive.TotalSize) * 100.0, 1);

            return (
                ValorTelemetria<double>.Medido(livreGb, "GB", "DriveInfo"),
                ValorTelemetria<double>.Medido(totalGb, "GB", "DriveInfo"),
                ValorTelemetria<double>.Medido(pctUso, "%", "DriveInfo"));
        }
        catch
        {
            return (
                ValorTelemetria<double>.Indisponivel("Falha ao consultar disco", "GB"),
                ValorTelemetria<double>.Indisponivel("Falha ao consultar disco", "GB"),
                ValorTelemetria<double>.Indisponivel("Falha ao consultar disco", "%"));
        }
    }

    public ValorTelemetria<string> LerSaudeSsd(CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var searcher = new ManagementObjectSearcher(
                @"root\Microsoft\Windows\Storage",
                "SELECT HealthStatus FROM MSFT_PhysicalDisk");
            using var colecao = searcher.Get();
            foreach (ManagementBaseObject item in colecao)
            {
                using (item)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var status = Convert.ToInt32(item["HealthStatus"]);
                    var texto = status switch
                    {
                        0 => "Saudável",
                        1 => "Alerta",
                        2 => "Crítico",
                        _ => "Desconhecido"
                    };
                    return ValorTelemetria<string>.Medido(texto, string.Empty, "MSFT_PhysicalDisk");
                }
            }

            return ValorTelemetria<string>.Indisponivel("Disco físico não reportado");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return ValorTelemetria<string>.Indisponivel("Saúde SSD indisponível");
        }
    }

    public ValorTelemetria<string> LerNomeGpu(CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var searcher = new ManagementObjectSearcher("root\\cimv2", "SELECT Name FROM Win32_VideoController");
            using var colecao = searcher.Get();
            foreach (ManagementBaseObject item in colecao)
            {
                using (item)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var nome = item["Name"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(nome)
                        && !nome.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
                    {
                        return ValorTelemetria<string>.Medido(nome.Trim(), string.Empty, "Win32_VideoController");
                    }
                }
            }

            return ValorTelemetria<string>.Indisponivel("GPU não identificada");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return ValorTelemetria<string>.Indisponivel("Falha ao consultar GPU");
        }
    }

    public (IReadOnlyList<ConsumidorRam> Top, ValorTelemetria<int> TotalProcessos) LerTopConsumidoresRam(
        int quantidade,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var processos = Process.GetProcesses();
            var lista = new List<ConsumidorRam>(processos.Length);
            var total = processos.Length;
            try
            {
                foreach (var p in processos)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var mb = Math.Round(p.WorkingSet64 / (1024d * 1024d), 1);
                        lista.Add(new ConsumidorRam(p.ProcessName, mb, OrigemLeituraSensor.Medido));
                    }
                    catch
                    {
                        // Processo protegido ou encerrado durante leitura.
                    }
                }
            }
            finally
            {
                foreach (var p in processos)
                {
                    p.Dispose();
                }
            }

            var top = lista
                .OrderByDescending(x => x.MemoriaMb)
                .Take(Math.Max(1, quantidade))
                .ToArray();

            return (top, ValorTelemetria<int>.Medido(total, "processos", "Process"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return ([], ValorTelemetria<int>.Indisponivel("Inventário de processos indisponível"));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}

public sealed record LeituraEnergiaSistema(
    byte AcLineStatus,
    byte BatteryFlag,
    byte BatteryLifePercent,
    uint BatteryLifeTime);

public sealed record LeituraStatusBateriaWmi(
    bool PowerOnline,
    bool Charging,
    bool Discharging,
    double ChargeRate,
    double DischargeRate,
    double RemainingCapacity);

/// <summary>
/// Leituras Win32 e WMI utilizadas pelo <see cref="ColetorBateriaWindows"/>.
/// </summary>
public interface ILeitorBateriaSistema
{
    LeituraEnergiaSistema? LerSystemPowerStatus();
    LeituraStatusBateriaWmi? LerStatusBateriaWmi(CancellationToken cancellationToken);
    ValorTelemetria<double> LerCapacidadeAtualWmi(CancellationToken cancellationToken);
    ValorTelemetria<double> LerCapacidadeOriginalWmi(CancellationToken cancellationToken);
    ValorTelemetria<int> LerCiclosWmi(CancellationToken cancellationToken);
}

public sealed class LeitorBateriaSistemaWindows : ILeitorBateriaSistema
{
    public LeituraEnergiaSistema? LerSystemPowerStatus()
    {
        if (!NativosEnergiaWindows.GetSystemPowerStatus(out var sps))
        {
            return null;
        }

        return new LeituraEnergiaSistema(
            sps.ACLineStatus,
            sps.BatteryFlag,
            sps.BatteryLifePercent,
            sps.BatteryLifeTime);
    }

    public LeituraStatusBateriaWmi? LerStatusBateriaWmi(CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var bs = new ManagementObjectSearcher(
                @"root\wmi",
                "SELECT PowerOnline, Charging, Discharging, ChargeRate, DischargeRate, RemainingCapacity FROM BatteryStatus");
            using var colecao = bs.Get();
            foreach (ManagementBaseObject obj in colecao)
            {
                using (obj)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return new LeituraStatusBateriaWmi(
                        Convert.ToBoolean(obj["PowerOnline"]),
                        Convert.ToBoolean(obj["Charging"]),
                        Convert.ToBoolean(obj["Discharging"]),
                        Convert.ToDouble(obj["ChargeRate"]),
                        Convert.ToDouble(obj["DischargeRate"]),
                        Convert.ToDouble(obj["RemainingCapacity"]));
                }
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public ValorTelemetria<double> LerCapacidadeAtualWmi(CancellationToken cancellationToken)
    {
        return LerUnicoValorWmi(
            @"root\wmi",
            "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity",
            "FullChargedCapacity",
            "mWh",
            "WMI BatteryFullChargedCapacity",
            cancellationToken);
    }

    public ValorTelemetria<double> LerCapacidadeOriginalWmi(CancellationToken cancellationToken)
    {
        return LerUnicoValorWmi(
            @"root\wmi",
            "SELECT DesignedCapacity FROM BatteryStaticData",
            "DesignedCapacity",
            "mWh",
            "WMI BatteryStaticData",
            cancellationToken);
    }

    public ValorTelemetria<int> LerCiclosWmi(CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var cc = new ManagementObjectSearcher(@"root\wmi", "SELECT CycleCount FROM BatteryCycleCount");
            using var colecao = cc.Get();
            foreach (ManagementBaseObject obj in colecao)
            {
                using (obj)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var c = Convert.ToInt32(obj["CycleCount"]);
                    return ValorTelemetria<int>.Medido(c, "ciclos", "WMI BatteryCycleCount");
                }
            }

            return ValorTelemetria<int>.Indisponivel("Ciclos indisponíveis");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return ValorTelemetria<int>.Indisponivel("Ciclos indisponíveis");
        }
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
            using var colecao = searcher.Get();
            foreach (ManagementBaseObject obj in colecao)
            {
                using (obj)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var val = Convert.ToDouble(obj[propriedade]);
                    if (val > 0)
                    {
                        return ValorTelemetria<double>.Medido(val, unidade, fonte);
                    }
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
}

/// <summary>
/// Fallback WMI de zonas térmicas ACPI utilizado pelo <see cref="ColetorTermicoWindows"/>.
/// </summary>
public interface ILeitorTermicoWmi
{
    IReadOnlyList<LeituraZonaTermica> LerZonasAcpiWmi(CancellationToken cancellationToken);
}

public sealed class LeitorTermicoWmiWindows : ILeitorTermicoWmi
{
    public IReadOnlyList<LeituraZonaTermica> LerZonasAcpiWmi(CancellationToken cancellationToken)
    {
        var zonas = new List<LeituraZonaTermica>();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var searcher = new ManagementObjectSearcher(
                @"root\wmi",
                "SELECT InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            using var colecao = searcher.Get();
            foreach (ManagementBaseObject obj in colecao)
            {
                using (obj)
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
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Mantém degradação controlada.
        }

        return zonas;
    }
}

/// <summary>
/// Sondagem WMI de <c>root\Samsung</c> <c>BiosManager</c> utilizada pelo <see cref="ColetorSamsungWindows"/>.
/// </summary>
public interface ILeitorSamsungWmi
{
    SamsungSistema SondarBiosManager(CancellationToken cancellationToken);
}

public sealed class LeitorSamsungWmiWindows : ILeitorSamsungWmi
{
    public SamsungSistema SondarBiosManager(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\Samsung", "SELECT Active FROM BiosManager");
            using var colecao = searcher.Get();
            var possuiInstancia = false;
            foreach (ManagementBaseObject item in colecao)
            {
                using (item)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    possuiInstancia = true;
                    break;
                }
            }

            var motivo = possuiInstancia
                ? "Propriedades de proteção de bateria Samsung Settings requerem interface específica"
                : "BiosManager em root\\Samsung sem instâncias acessíveis sem privilégio/serviço Samsung";

            return SamsungSistema.Indisponivel(EstadoColetor.Degradado, motivo);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return SamsungSistema.Indisponivel(
                EstadoColetor.Degradado,
                "Namespace root\\Samsung indisponível ou acesso negado");
        }
    }
}
