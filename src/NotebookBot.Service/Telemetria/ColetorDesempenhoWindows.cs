using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Service.Telemetria;

/// <summary>
/// Coletor Windows de CPU, GPU, RAM, espaço/saúde SSD, tempo ligado e top consumidores de RAM (N3.3).
/// </summary>
public sealed partial class ColetorDesempenhoWindows : IColetorDesempenho, IDisposable
{
    private readonly OpcoesColetaTelemetria _opcoes;
    private readonly object _travaCpu = new();
    private PerformanceCounter? _contadorCpu;
    private bool _tentouInicializarCpu;

    public ColetorDesempenhoWindows(OpcoesColetaTelemetria? opcoes = null)
    {
        _opcoes = opcoes ?? OpcoesColetaTelemetria.Padrao;
    }

    public Task<DesempenhoSistema> ColetarAsync(CancellationToken cancellationToken)
    {
        return Task.Run(() => ColetarInterno(cancellationToken), cancellationToken);
    }

    private DesempenhoSistema ColetarInterno(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var cpu = ColetarUsoCpu();
        var (ramUsada, ramTotal, ramPct) = ColetarMemoria();
        var (discoLivre, discoTotal, discoPct) = ColetarEspacoDisco();
        var saudeSsd = ColetarSaudeSsd(cancellationToken);
        var (nomeGpu, usoGpu) = ColetarGpu(cancellationToken);
        var tempoLigado = ValorTelemetria<TimeSpan>.Medido(
            TimeSpan.FromMilliseconds(Environment.TickCount64),
            string.Empty,
            "TickCount64");
        var (topRam, totalProcessos) = ColetarTopConsumidoresRam(_opcoes.QuantidadeTopConsumidoresRam, cancellationToken);

        var algumIndisponivel = !cpu.Disponivel || !ramPct.Disponivel || !discoPct.Disponivel;
        var estado = algumIndisponivel ? EstadoColetor.Degradado : EstadoColetor.Ok;

        return new DesempenhoSistema(
            cpu,
            usoGpu,
            nomeGpu,
            ramUsada,
            ramTotal,
            ramPct,
            discoLivre,
            discoTotal,
            discoPct,
            saudeSsd,
            tempoLigado,
            topRam,
            totalProcessos,
            estado);
    }

    private ValorTelemetria<double> ColetarUsoCpu()
    {
        lock (_travaCpu)
        {
            try
            {
                if (!_tentouInicializarCpu)
                {
                    _tentouInicializarCpu = true;
                    _contadorCpu = CriarContadorCpu();
                    _ = _contadorCpu?.NextValue();
                }

                if (_contadorCpu is null)
                {
                    return ValorTelemetria<double>.Indisponivel("Contador PDH de CPU indisponível", "%");
                }

                var valor = Math.Clamp(Math.Round(_contadorCpu.NextValue(), 1), 0.0, 100.0);
                return ValorTelemetria<double>.Medido(valor, "%", "PDH Processor");
            }
            catch
            {
                return ValorTelemetria<double>.Indisponivel("Falha ao ler contador PDH de CPU", "%");
            }
        }
    }

    private static PerformanceCounter? CriarContadorCpu()
    {
        try
        {
            return new PerformanceCounter("Processor Information", "% Processor Utility", "_Total", readOnly: true);
        }
        catch
        {
            try
            {
                return new PerformanceCounter("Processor", "% Processor Time", "_Total", readOnly: true);
            }
            catch
            {
                return null;
            }
        }
    }

    private static (ValorTelemetria<double> UsadaGb, ValorTelemetria<double> TotalGb, ValorTelemetria<double> UsoPct) ColetarMemoria()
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

    private static (ValorTelemetria<double> LivreGb, ValorTelemetria<double> TotalGb, ValorTelemetria<double> UsoPct) ColetarEspacoDisco()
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

    private static ValorTelemetria<string> ColetarSaudeSsd(CancellationToken cancellationToken)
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

    private static (ValorTelemetria<string> NomeGpu, ValorTelemetria<double> UsoGpu) ColetarGpu(CancellationToken cancellationToken)
    {
        ValorTelemetria<string> nomeGpu = ValorTelemetria<string>.Indisponivel("GPU não identificada");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var searcher = new ManagementObjectSearcher("root\\cimv2", "SELECT Name, AdapterRAM FROM Win32_VideoController");
            using var colecao = searcher.Get();
            foreach (ManagementBaseObject item in colecao)
            {
                var nome = item["Name"]?.ToString();
                if (!string.IsNullOrWhiteSpace(nome)
                    && !nome.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
                {
                    nomeGpu = ValorTelemetria<string>.Medido(nome.Trim(), string.Empty, "Win32_VideoController");
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            nomeGpu = ValorTelemetria<string>.Indisponivel("Falha ao consultar GPU");
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var categoria = new PerformanceCounterCategory("GPU Engine");
            var instancias = categoria.GetInstanceNames();
            double soma = 0;
            var amostras = 0;
            foreach (var instancia in instancias.Take(32))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!instancia.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase)
                    && !instancia.Contains("engtype_Compute", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                using var counter = new PerformanceCounter("GPU Engine", "Utilization Percentage", instancia, readOnly: true);
                soma += counter.NextValue();
                amostras++;
            }

            if (amostras > 0)
            {
                var uso = Math.Clamp(Math.Round(soma, 1), 0.0, 100.0);
                return (nomeGpu, ValorTelemetria<double>.Medido(uso, "%", "PDH GPU Engine"));
            }

            return (nomeGpu, ValorTelemetria<double>.Indisponivel("Sem instâncias 3D/Compute ativas", "%"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return (nomeGpu, ValorTelemetria<double>.Indisponivel("Contador GPU Engine indisponível", "%"));
        }
    }

    private static (IReadOnlyList<ConsumidorRam> Top, ValorTelemetria<int> TotalProcessos) ColetarTopConsumidoresRam(
        int quantidade,
        CancellationToken cancellationToken)
    {
        try
        {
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

    public void Dispose()
    {
        lock (_travaCpu)
        {
            _contadorCpu?.Dispose();
            _contadorCpu = null;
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
