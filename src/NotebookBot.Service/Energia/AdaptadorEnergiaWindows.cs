using System.Management;
using System.Runtime.InteropServices;
using NotebookBot.Core.Energia;

namespace NotebookBot.Service.Energia;

/// <summary>
/// Abstração das chamadas nativas Win32/WMI usadas por <see cref="AdaptadorEnergiaWindows"/>,
/// permitindo validar falhas parciais de escrita e ativação de esquema com fakes sem tocar o host.
/// </summary>
public interface IBackendEnergiaWindows
{
    (bool NaTomada, int? NivelBateria) LerAlimentacaoEBateria();

    bool ConsultarDisponibilidadeHibernacao();

    uint ObterEsquemaAtivo(out Guid esquema);

    uint LerIndiceTampa(TipoAlimentacao alimentacao, Guid esquema, out uint valor);

    uint GravarIndiceTampa(TipoAlimentacao alimentacao, Guid esquema, uint valor);

    uint AtivarEsquema(Guid esquema);

    IReadOnlySet<Guid> EnumerarEsquemasInstalados();

    bool TryObterOverlayEfetivo(out Guid overlay);

    bool TryAtivarOverlay(Guid overlay, out uint status);

    ResultadoOperacaoEnergia Suspender();

    ResultadoOperacaoEnergia Hibernar();

    ResultadoOperacaoEnergia Reiniciar();

    ResultadoOperacaoEnergia Desligar();
}

/// <summary>
/// Adaptador Windows de produção para energia, tampa, planos e ações de desligamento/suspensão (N4.4–N4.6).
/// Opera estritamente por APIs nativas tipadas (powrprof.dll, user32.dll, kernel32.dll, advapi32.dll),
/// sem comandos livres, sem forçar fechamento e sem alterar configurações durante a inicialização.
/// </summary>
public sealed class AdaptadorEnergiaWindows : IAdaptadorEnergiaWindows
{
    private static readonly Guid GuidSystemButtonSubgroup = new("4f971e89-eebd-4455-a8de-9e59040e7347");
    private static readonly Guid GuidLidCloseAction = new("5ca83367-6e45-459f-a27b-476b1d01c936");

    private static readonly Guid GuidPlanoEconomico = new("a1841308-3541-4fab-bc81-f71556f20b4a");
    private static readonly Guid GuidPlanoEquilibrado = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid GuidPlanoDesempenho = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

    private static readonly Guid GuidOverlayEconomico = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
    private static readonly Guid GuidOverlayEquilibrado = Guid.Empty;
    private static readonly Guid GuidOverlayDesempenho = new("ded574b5-45a0-4f42-8737-46345c09c238");

    private const uint AccessScheme = 16;
    private const uint ErrorNoMoreItems = 259;

    private const uint EwxShutdown = 0x00000001;
    private const uint EwxReboot = 0x00000002;
    private const uint EwxPowerOff = 0x00000008;
    private const uint ShtdnReasonMajorApplication = 0x00040000;
    private const uint ShtdnReasonMinorMaintenance = 0x00000001;
    private const uint ShtdnReasonFlagPlanned = 0x80000000;

    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;
    private const int ErrorNotAllAssigned = 1300;

    private readonly IBackendEnergiaWindows _backend;

    public AdaptadorEnergiaWindows()
        : this(new BackendEnergiaNativoWindows())
    {
    }

    public AdaptadorEnergiaWindows(IBackendEnergiaWindows backend)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
    }

    public EstadoEnergiaSistema ConsultarEstadoEnergia()
    {
        var (naTomada, nivelBateria) = _backend.LerAlimentacaoEBateria();
        var hibernacaoDisponivel = ConsultarDisponibilidadeHibernacao();
        var (esquemaId, tampaAc, tampaDc, motivoAc, motivoDc) = LerAcoesTampaAtuais(hibernacaoDisponivel);
        var planoAtivo = LerPlanoEnergiaAtivo();

        return new EstadoEnergiaSistema(
            AcaoTampaTomada: tampaAc,
            AcaoTampaBateria: tampaDc,
            EstadoTampa: EstadoTampa.Indisponivel,
            PlanoEnergiaAtivo: planoAtivo,
            HibernacaoDisponivel: hibernacaoDisponivel,
            NaTomada: naTomada,
            NivelBateriaPercentual: nivelBateria,
            ModoSimulado: false,
            MotivoTampaTomadaIndisponivel: motivoAc,
            MotivoTampaBateriaIndisponivel: motivoDc,
            EsquemaEnergiaAtivoId: esquemaId);
    }

    public bool ConsultarDisponibilidadeHibernacao() =>
        _backend.ConsultarDisponibilidadeHibernacao();

    public ResultadoOperacaoEnergia DefinirAcaoTampa(TipoAlimentacao alimentacao, AcaoTampa acao)
    {
        if (acao == AcaoTampa.Hibernar && !ConsultarDisponibilidadeHibernacao())
        {
            return ResultadoOperacaoEnergia.Falha(
                "Hibernação indisponível no Windows (GetPwrCapabilities). A ação da tampa não foi alterada e não foi substituída por desligamento.",
                modoSimulado: false,
                avisoIndisponibilidade: true);
        }

        uint valorAcao;
        switch (acao)
        {
            case AcaoTampa.ContinuarFuncionando:
                valorAcao = 0;
                break;
            case AcaoTampa.Suspender:
                valorAcao = 1;
                break;
            case AcaoTampa.Hibernar:
                valorAcao = 2;
                break;
            default:
                return ResultadoOperacaoEnergia.Falha("Ação de tampa inválida.", modoSimulado: false);
        }

        var statusGet = _backend.ObterEsquemaAtivo(out var esquema);
        if (statusGet != 0)
        {
            return ResultadoOperacaoEnergia.Falha(
                $"Não foi possível obter o esquema de energia ativo (código {statusGet}).",
                modoSimulado: false);
        }

        var statusReadAnterior = _backend.LerIndiceTampa(alimentacao, esquema, out var valorAnterior);
        var leuAnterior = statusReadAnterior == 0;

        var statusWrite = _backend.GravarIndiceTampa(alimentacao, esquema, valorAcao);
        if (statusWrite != 0)
        {
            return ResultadoOperacaoEnergia.Falha(
                $"Falha ao gravar ação da tampa na {alimentacao} (código {statusWrite}).",
                modoSimulado: false);
        }

        var statusAtivar = _backend.AtivarEsquema(esquema);
        if (statusAtivar != 0)
        {
            if (leuAnterior)
            {
                var statusReverter = _backend.GravarIndiceTampa(alimentacao, esquema, valorAnterior);
                if (statusReverter == 0)
                {
                    return ResultadoOperacaoEnergia.Falha(
                        $"Falha ao aplicar esquema de energia após atualizar tampa (código {statusAtivar}); índice na {alimentacao} revertido ao valor anterior.",
                        modoSimulado: false);
                }

                return ResultadoOperacaoEnergia.Falha(
                    $"Falha ao aplicar esquema de energia após atualizar tampa (código {statusAtivar}) e falha ao reverter gravação parcial na {alimentacao} (código {statusReverter}); a política da tampa permaneceu alterada.",
                    modoSimulado: false);
            }

            return ResultadoOperacaoEnergia.Falha(
                $"Falha ao aplicar esquema de energia após atualizar tampa (código {statusAtivar}) após gravação parcial na {alimentacao}; não foi possível ler o índice anterior para reversão.",
                modoSimulado: false);
        }

        return ResultadoOperacaoEnergia.Ok(
            $"Ação da tampa na {alimentacao} definida para {acao} no Windows.",
            modoSimulado: false);
    }

    public ResultadoOperacaoEnergia AplicarPlanoEnergia(PlanoEnergiaBase plano)
    {
        if (!Enum.IsDefined(plano))
        {
            return ResultadoOperacaoEnergia.Falha("Plano de energia inválido.", modoSimulado: false);
        }

        var guidClassico = plano switch
        {
            PlanoEnergiaBase.Economico => GuidPlanoEconomico,
            PlanoEnergiaBase.Equilibrado => GuidPlanoEquilibrado,
            PlanoEnergiaBase.Desempenho => GuidPlanoDesempenho,
            _ => Guid.Empty
        };

        var esquemasInstalados = _backend.EnumerarEsquemasInstalados();
        if (guidClassico != Guid.Empty && esquemasInstalados.Contains(guidClassico))
        {
            var statusClassico = _backend.AtivarEsquema(guidClassico);
            if (statusClassico == 0)
            {
                return ResultadoOperacaoEnergia.Ok(
                    $"Plano de energia '{plano}' aplicado no Windows.",
                    modoSimulado: false);
            }

            return ResultadoOperacaoEnergia.Falha(
                $"Falha ao ativar plano de energia '{plano}' (código {statusClassico}).",
                modoSimulado: false);
        }

        // Em sistemas Modern Standby (S0), planos clássicos podem não existir; aplica modo de energia efetivo (overlay).
        var guidOverlay = plano switch
        {
            PlanoEnergiaBase.Economico => GuidOverlayEconomico,
            PlanoEnergiaBase.Equilibrado => GuidOverlayEquilibrado,
            PlanoEnergiaBase.Desempenho => GuidOverlayDesempenho,
            _ => GuidOverlayEquilibrado
        };

        if (!_backend.TryAtivarOverlay(guidOverlay, out var statusOverlay))
        {
            return ResultadoOperacaoEnergia.Falha(
                $"Plano de energia clássico '{plano}' ausente e PowerSetActiveOverlayScheme indisponível nesta versão do Windows.",
                modoSimulado: false,
                avisoIndisponibilidade: true);
        }

        if (statusOverlay == 0)
        {
            return ResultadoOperacaoEnergia.Ok(
                $"Modo de energia '{plano}' aplicado no Windows (overlay S0).",
                modoSimulado: false);
        }

        return ResultadoOperacaoEnergia.Falha(
            $"Não foi possível aplicar o plano/modo de energia '{plano}' (código {statusOverlay}).",
            modoSimulado: false,
            avisoIndisponibilidade: true);
    }

    public ResultadoOperacaoEnergia Suspender() => _backend.Suspender();

    public ResultadoOperacaoEnergia Hibernar()
    {
        if (!ConsultarDisponibilidadeHibernacao())
        {
            return ResultadoOperacaoEnergia.Falha(
                "Hibernação indisponível no sistema. Nenhuma ação executada (sem substituir por desligamento).",
                modoSimulado: false,
                avisoIndisponibilidade: true);
        }

        return _backend.Hibernar();
    }

    public ResultadoOperacaoEnergia Reiniciar() => _backend.Reiniciar();

    public ResultadoOperacaoEnergia Desligar() => _backend.Desligar();

    private (string? EsquemaId, AcaoTampa? Tomada, AcaoTampa? Bateria, string? MotivoTomadaIndisponivel, string? MotivoBateriaIndisponivel)
        LerAcoesTampaAtuais(bool hibernacaoDisponivel)
    {
        var statusGet = _backend.ObterEsquemaAtivo(out var esquema);
        if (statusGet != 0)
        {
            var erroEsquema = $"falha ao consultar esquema de energia ativo (código {statusGet})";
            return (null, null, null, erroEsquema, erroEsquema);
        }

        var statusAc = _backend.LerIndiceTampa(TipoAlimentacao.Tomada, esquema, out var ac);
        var (tomada, motivoTomada) = statusAc == 0
            ? InterpretarIndiceTampa(ac, hibernacaoDisponivel)
            : (null, $"falha ao ler política da tampa na tomada (código {statusAc})");

        var statusDc = _backend.LerIndiceTampa(TipoAlimentacao.Bateria, esquema, out var dc);
        var (bateria, motivoBateria) = statusDc == 0
            ? InterpretarIndiceTampa(dc, hibernacaoDisponivel)
            : (null, $"falha ao ler política da tampa na bateria (código {statusDc})");

        return (esquema.ToString("D"), tomada, bateria, motivoTomada, motivoBateria);
    }

    public static (AcaoTampa? Acao, string? MotivoIndisponibilidade) InterpretarIndiceTampa(
        uint indice,
        bool hibernacaoDisponivel = true) =>
        indice switch
        {
            0 => (AcaoTampa.ContinuarFuncionando, null),
            1 => (AcaoTampa.Suspender, null),
            2 when hibernacaoDisponivel => (AcaoTampa.Hibernar, null),
            2 => (AcaoTampa.Hibernar, "política atual da tampa é 'hibernar' (índice 2), mas a hibernação está indisponível para restauração no Windows"),
            3 => (null, "política atual da tampa no Windows é 'desligar' (índice 3), que não é suportada nem restaurável como opção de tampa"),
            _ => (null, $"índice de política da tampa desconhecido ({indice})")
        };

    private PlanoEnergiaBase? LerPlanoEnergiaAtivo()
    {
        if (_backend.TryObterOverlayEfetivo(out var overlay))
        {
            if (overlay == GuidOverlayEconomico) return PlanoEnergiaBase.Economico;
            if (overlay == GuidOverlayDesempenho) return PlanoEnergiaBase.Desempenho;
        }

        if (_backend.ObterEsquemaAtivo(out var esquema) != 0)
        {
            return null;
        }

        if (esquema == GuidPlanoEconomico) return PlanoEnergiaBase.Economico;
        if (esquema == GuidPlanoEquilibrado) return PlanoEnergiaBase.Equilibrado;
        if (esquema == GuidPlanoDesempenho) return PlanoEnergiaBase.Desempenho;
        return null;
    }

    private sealed class BackendEnergiaNativoWindows : IBackendEnergiaWindows
    {
        public (bool NaTomada, int? NivelBateria) LerAlimentacaoEBateria()
        {
            var naTomada = false;
            int? nivel = null;

            if (GetSystemPowerStatus(out var sps))
            {
                if (sps.ACLineStatus is 0 or 1)
                {
                    naTomada = sps.ACLineStatus == 1;
                }

                if (sps.BatteryLifePercent <= 100)
                {
                    nivel = sps.BatteryLifePercent;
                }

                if (sps.ACLineStatus is 0 or 1)
                {
                    return (naTomada, nivel);
                }
            }

            try
            {
                using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT PowerOnline FROM BatteryStatus");
                foreach (ManagementBaseObject obj in searcher.Get())
                {
                    using (obj)
                    {
                        naTomada = Convert.ToBoolean(obj["PowerOnline"]);
                        break;
                    }
                }
            }
            catch
            {
                // Mantém leitura básica de GetSystemPowerStatus quando WMI estiver indisponível.
            }

            return (naTomada, nivel);
        }

        public bool ConsultarDisponibilidadeHibernacao()
        {
            if (!GetPwrCapabilities(out var capabilities))
            {
                return false;
            }

            return capabilities.SystemS4 != 0 && capabilities.HiberFilePresent != 0;
        }

        public uint ObterEsquemaAtivo(out Guid esquema)
        {
            esquema = Guid.Empty;
            var statusGet = PowerGetActiveScheme(IntPtr.Zero, out var esquemaPtr);
            if (statusGet != 0)
            {
                return statusGet;
            }

            if (esquemaPtr == IntPtr.Zero)
            {
                return 1;
            }

            try
            {
                esquema = Marshal.PtrToStructure<Guid>(esquemaPtr);
                return 0;
            }
            finally
            {
                LocalFree(esquemaPtr);
            }
        }

        public uint LerIndiceTampa(TipoAlimentacao alimentacao, Guid esquema, out uint valor)
        {
            var subgrupo = GuidSystemButtonSubgroup;
            var setting = GuidLidCloseAction;
            return alimentacao == TipoAlimentacao.Tomada
                ? PowerReadACValueIndex(IntPtr.Zero, ref esquema, ref subgrupo, ref setting, out valor)
                : PowerReadDCValueIndex(IntPtr.Zero, ref esquema, ref subgrupo, ref setting, out valor);
        }

        public uint GravarIndiceTampa(TipoAlimentacao alimentacao, Guid esquema, uint valor)
        {
            var subgrupo = GuidSystemButtonSubgroup;
            var setting = GuidLidCloseAction;
            return alimentacao == TipoAlimentacao.Tomada
                ? PowerWriteACValueIndex(IntPtr.Zero, ref esquema, ref subgrupo, ref setting, valor)
                : PowerWriteDCValueIndex(IntPtr.Zero, ref esquema, ref subgrupo, ref setting, valor);
        }

        public uint AtivarEsquema(Guid esquema) =>
            PowerSetActiveScheme(IntPtr.Zero, ref esquema);

        public IReadOnlySet<Guid> EnumerarEsquemasInstalados()
        {
            var encontrados = new HashSet<Guid>();
            uint indice = 0;

            while (true)
            {
                uint tamanho = (uint)Marshal.SizeOf<Guid>();
                var buffer = Marshal.AllocHGlobal((int)tamanho);
                try
                {
                    var status = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, AccessScheme, indice, buffer, ref tamanho);
                    if (status == ErrorNoMoreItems || status != 0)
                    {
                        break;
                    }

                    encontrados.Add(Marshal.PtrToStructure<Guid>(buffer));
                    indice++;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            return encontrados;
        }

        public bool TryObterOverlayEfetivo(out Guid overlay)
        {
            overlay = Guid.Empty;
            try
            {
                return PowerGetEffectiveOverlayScheme(out overlay) == 0;
            }
            catch (EntryPointNotFoundException)
            {
                return false;
            }
        }

        public bool TryAtivarOverlay(Guid overlay, out uint status)
        {
            status = 0;
            try
            {
                status = PowerSetActiveOverlayScheme(ref overlay);
                return true;
            }
            catch (EntryPointNotFoundException)
            {
                return false;
            }
        }

        public ResultadoOperacaoEnergia Suspender()
        {
            if (!SetSuspendState(hibernate: false, forceCritical: false, disableWakeEvent: false))
            {
                var erro = Marshal.GetLastWin32Error();
                return ResultadoOperacaoEnergia.Falha(
                    $"Falha ao solicitar suspensão do Windows (erro Win32 {erro}).",
                    modoSimulado: false);
            }

            return ResultadoOperacaoEnergia.Ok("Suspensão do Windows acionada.", modoSimulado: false);
        }

        public ResultadoOperacaoEnergia Hibernar()
        {
            if (!SetSuspendState(hibernate: true, forceCritical: false, disableWakeEvent: false))
            {
                var erro = Marshal.GetLastWin32Error();
                return ResultadoOperacaoEnergia.Falha(
                    $"Falha ao solicitar hibernação do Windows (erro Win32 {erro}).",
                    modoSimulado: false);
            }

            return ResultadoOperacaoEnergia.Ok("Hibernação do Windows acionada.", modoSimulado: false);
        }

        public ResultadoOperacaoEnergia Reiniciar()
        {
            if (!TentarHabilitarPrivilegioShutdown(out var erroPrivilegio))
            {
                return ResultadoOperacaoEnergia.Falha(
                    $"Privilégio SeShutdownPrivilege indisponível para reiniciar o Windows ({erroPrivilegio}).",
                    modoSimulado: false);
            }

            var motivo = ShtdnReasonMajorApplication | ShtdnReasonMinorMaintenance | ShtdnReasonFlagPlanned;
            if (!ExitWindowsEx(EwxReboot, motivo))
            {
                var erro = Marshal.GetLastWin32Error();
                return ResultadoOperacaoEnergia.Falha(
                    $"Falha ao solicitar reinicialização ordenada do Windows (erro Win32 {erro}).",
                    modoSimulado: false);
            }

            return ResultadoOperacaoEnergia.Ok("Reinicialização ordenada do Windows iniciada (sem forçar fechamento).", modoSimulado: false);
        }

        public ResultadoOperacaoEnergia Desligar()
        {
            if (!TentarHabilitarPrivilegioShutdown(out var erroPrivilegio))
            {
                return ResultadoOperacaoEnergia.Falha(
                    $"Privilégio SeShutdownPrivilege indisponível para desligar o Windows ({erroPrivilegio}).",
                    modoSimulado: false);
            }

            var motivo = ShtdnReasonMajorApplication | ShtdnReasonMinorMaintenance | ShtdnReasonFlagPlanned;
            if (!ExitWindowsEx(EwxShutdown | EwxPowerOff, motivo))
            {
                var erro = Marshal.GetLastWin32Error();
                return ResultadoOperacaoEnergia.Falha(
                    $"Falha ao solicitar desligamento ordenado do Windows (erro Win32 {erro}).",
                    modoSimulado: false);
            }

            return ResultadoOperacaoEnergia.Ok("Desligamento ordenado do Windows iniciado (sem forçar fechamento).", modoSimulado: false);
        }

        private static bool TentarHabilitarPrivilegioShutdown(out string erro)
        {
            erro = string.Empty;
            if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var tokenHandle))
            {
                erro = $"OpenProcessToken erro Win32 {Marshal.GetLastWin32Error()}";
                return false;
            }

            try
            {
                if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out var luid))
                {
                    erro = $"LookupPrivilegeValue erro Win32 {Marshal.GetLastWin32Error()}";
                    return false;
                }

                var privilegio = new TokenPrivileges
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = SePrivilegeEnabled
                };

                if (!AdjustTokenPrivileges(tokenHandle, false, ref privilegio, 0, IntPtr.Zero, IntPtr.Zero))
                {
                    erro = $"AdjustTokenPrivileges erro Win32 {Marshal.GetLastWin32Error()}";
                    return false;
                }

                var lastErr = Marshal.GetLastWin32Error();
                if (lastErr == ErrorNotAllAssigned)
                {
                    erro = "token atual não possui SeShutdownPrivilege atribuído";
                    return false;
                }

                return true;
            }
            finally
            {
                CloseHandle(tokenHandle);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BatteryReportingScale
    {
        public uint Granularity;
        public uint Capacity;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerCapabilities
    {
        public byte PowerButtonPresent;
        public byte SleepButtonPresent;
        public byte LidPresent;
        public byte SystemS1;
        public byte SystemS2;
        public byte SystemS3;
        public byte SystemS4;
        public byte SystemS5;
        public byte HiberFilePresent;
        public byte FullWake;
        public byte VideoDimPresent;
        public byte ApmPresent;
        public byte UpsPresent;
        public byte ThermalControl;
        public byte ProcessorThrottle;
        public byte ProcessorMinThrottle;
        public byte ProcessorMaxThrottle;
        public byte FastSystemS4;
        public byte Hiberboot;
        public byte WakeAlarmPresent;
        public byte AoAc;
        public byte DiskSpinDown;
        public byte HiberFileType;
        public byte AoAcConnectivitySupported;
        public byte Spare3_0;
        public byte Spare3_1;
        public byte Spare3_2;
        public byte Spare3_3;
        public byte Spare3_4;
        public byte Spare3_5;
        public byte SystemBatteriesPresent;
        public byte BatteriesAreShortTerm;
        public BatteryReportingScale BatteryScale0;
        public BatteryReportingScale BatteryScale1;
        public BatteryReportingScale BatteryScale2;
        public int AcOnLineWake;
        public int SoftLidWake;
        public int RtcWake;
        public int MinDeviceWakeState;
        public int DefaultLowLatencyWake;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public Luid Luid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus lpSystemPowerStatus);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPwrCapabilities(out SystemPowerCapabilities lpSystemPowerCapabilities);

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetSuspendState(
        [MarshalAs(UnmanagedType.Bool)] bool hibernate,
        [MarshalAs(UnmanagedType.Bool)] bool forceCritical,
        [MarshalAs(UnmanagedType.Bool)] bool disableWakeEvent);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSetActiveOverlayScheme(ref Guid overlayPolicyGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerGetEffectiveOverlayScheme(out Guid effectiveOverlayGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerEnumerate(
        IntPtr rootPowerKey,
        IntPtr schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid,
        uint accessFlags,
        uint index,
        IntPtr buffer,
        ref uint bufferSize);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerReadACValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid,
        out uint acValueIndex);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerReadDCValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid,
        out uint dcValueIndex);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerWriteACValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid,
        uint acValueIndex);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerWriteDCValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid,
        uint dcValueIndex);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ExitWindowsEx(uint uFlags, uint dwReason);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValue(string? lpSystemName, string lpName, out Luid lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr tokenHandle,
        [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
        ref TokenPrivileges newState,
        uint bufferLength,
        IntPtr previousState,
        IntPtr returnLength);
}
