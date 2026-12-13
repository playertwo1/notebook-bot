using System.Management;
using System.Runtime.InteropServices;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Tray;

/// <summary>
/// Implementação Windows de produção para controle da sessão interativa (monitor, brilho WMI, tempo de vídeo,
/// bloqueio explícito e PowerRequest de suspensão), sem execução livre de comandos e sem forçar fechamento (N4.3, D1, D6).
/// </summary>
public sealed class ExecutorSessaoWindows : IExecutorSessaoWindows, IDisposable
{
    private static readonly IntPtr HwndBroadcast = new(0xFFFF);
    private const uint WmSysCommand = 0x0112;
    private static readonly IntPtr ScMonitorPower = new(0xF170);
    private static readonly IntPtr MonitorOn = new(-1);
    private static readonly IntPtr MonitorOff = new(2);

    private const uint EsDisplayRequired = 0x00000002;
    private const uint InputMouse = 0;
    private const uint MouseEventMove = 0x0001;

    private const uint PowerRequestContextVersion = 0;
    private const uint PowerRequestContextSimpleString = 1;
    private const int PowerRequestSystemRequired = 1;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    private static readonly Guid GuidVideoSubgroup = new("7516b95f-f776-4464-8c53-06167f40cc99");
    private static readonly Guid GuidVideoPowerdownTimeout = new("3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e");

    private readonly object _trava = new();
    private readonly LeitorCotasOpenUsageSessaoWindows _leitorOpenUsage = new(new RelogioSistema());
    private IntPtr _handleRequisicaoEnergia = IntPtr.Zero;
    private bool _suspensaoInibida;
    private bool? _ultimoEstadoTelaApagada;
    private bool _ultimaSessaoBloqueada;

    public ResultadoExecutorSessaoWindows ApagarTelaSemBloquear()
    {
        if (!SendNotifyMessage(HwndBroadcast, WmSysCommand, ScMonitorPower, MonitorOff))
        {
            var erro = Marshal.GetLastWin32Error();
            return new ResultadoExecutorSessaoWindows(
                Sucesso: false,
                MensagemPtBr: $"Falha ao apagar a tela na sessão interativa (erro Win32 {erro}).");
        }

        lock (_trava)
        {
            _ultimoEstadoTelaApagada = true;
        }

        return new ResultadoExecutorSessaoWindows(
            Sucesso: true,
            MensagemPtBr: "Tela apagada sem bloquear a sessão (atenção: não substitui bloqueio contra acesso físico; use /bloquear se necessário).",
            TelaApagada: true,
            SessaoBloqueada: false);
    }

    public ResultadoExecutorSessaoWindows ReacenderTela()
    {
        var okMsg = SendNotifyMessage(HwndBroadcast, WmSysCommand, ScMonitorPower, MonitorOn);
        _ = SetThreadExecutionState(EsDisplayRequired);

        var entrada = new Input
        {
            Type = InputMouse,
            Mouse = new MouseInput
            {
                Dx = 0,
                Dy = 0,
                MouseData = 0,
                DwFlags = MouseEventMove,
                Time = 0,
                DwExtraInfo = IntPtr.Zero
            }
        };

        _ = SendInput(1, [entrada], Marshal.SizeOf<Input>());

        if (!okMsg)
        {
            var erro = Marshal.GetLastWin32Error();
            return new ResultadoExecutorSessaoWindows(
                Sucesso: false,
                MensagemPtBr: $"Falha ao reacender a tela na sessão interativa (erro Win32 {erro}).");
        }

        lock (_trava)
        {
            _ultimoEstadoTelaApagada = false;
        }

        return new ResultadoExecutorSessaoWindows(
            Sucesso: true,
            MensagemPtBr: "Tela reacendida na sessão interativa.",
            TelaApagada: false);
    }

    public ResultadoExecutorSessaoWindows BloquearSessao()
    {
        if (!LockWorkStation())
        {
            var erro = Marshal.GetLastWin32Error();
            return new ResultadoExecutorSessaoWindows(
                Sucesso: false,
                MensagemPtBr: $"Falha ao bloquear a sessão do Windows (erro Win32 {erro}).");
        }

        lock (_trava)
        {
            _ultimaSessaoBloqueada = true;
        }

        return new ResultadoExecutorSessaoWindows(
            Sucesso: true,
            MensagemPtBr: "Sessão do Windows bloqueada explicitamente.",
            SessaoBloqueada: true);
    }

    public ResultadoExecutorSessaoWindows AjustarBrilho(int percentual)
    {
        if (percentual is < 0 or > 100)
        {
            return new ResultadoExecutorSessaoWindows(false, "O brilho deve estar entre 0% e 100%.");
        }

        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM WmiMonitorBrightnessMethods");
            using var resultados = searcher.Get();
            var encontrou = false;

            foreach (ManagementObject obj in resultados)
            {
                using (obj)
                {
                    encontrou = true;
                    using var inParams = obj.GetMethodParameters("WmiSetBrightness");
                    inParams["Timeout"] = (uint)0;
                    inParams["Brightness"] = (byte)percentual;
                    obj.InvokeMethod("WmiSetBrightness", inParams, null);
                }
            }

            if (!encontrou)
            {
                return new ResultadoExecutorSessaoWindows(
                    Sucesso: false,
                    MensagemPtBr: "Controle de brilho WMI (WmiMonitorBrightnessMethods) indisponível neste monitor.",
                    Indisponivel: true);
            }

            return new ResultadoExecutorSessaoWindows(
                Sucesso: true,
                MensagemPtBr: $"Brilho ajustado para {percentual}%.",
                BrilhoPercentual: percentual);
        }
        catch (ManagementException ex)
        {
            return new ResultadoExecutorSessaoWindows(
                Sucesso: false,
                MensagemPtBr: $"Falha WMI ao ajustar brilho: {ex.Message}",
                Indisponivel: true);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new ResultadoExecutorSessaoWindows(
                Sucesso: false,
                MensagemPtBr: $"Permissão insuficiente para ajustar o brilho via WMI: {ex.Message}");
        }
    }

    public ResultadoExecutorSessaoWindows DefinirTempoDesligamentoVideo(int segundosTomada, int segundosBateria)
    {
        if (segundosTomada < 0 || segundosBateria < 0)
        {
            return new ResultadoExecutorSessaoWindows(false, "O tempo de desligamento do vídeo não pode ser negativo.");
        }

        var statusGet = PowerGetActiveScheme(IntPtr.Zero, out var esquemaPtr);
        if (statusGet != 0 || esquemaPtr == IntPtr.Zero)
        {
            return new ResultadoExecutorSessaoWindows(
                Sucesso: false,
                MensagemPtBr: $"Não foi possível consultar o esquema de energia ativo (código {statusGet}).");
        }

        try
        {
            var esquema = Marshal.PtrToStructure<Guid>(esquemaPtr);
            var videoSubgroup = GuidVideoSubgroup;
            var videoTimeout = GuidVideoPowerdownTimeout;

            var statusAc = PowerWriteACValueIndex(
                IntPtr.Zero,
                ref esquema,
                ref videoSubgroup,
                ref videoTimeout,
                (uint)segundosTomada);
            if (statusAc != 0)
            {
                return new ResultadoExecutorSessaoWindows(
                    Sucesso: false,
                    MensagemPtBr: $"Falha ao definir tempo de vídeo na tomada (código {statusAc}).");
            }

            var statusDc = PowerWriteDCValueIndex(
                IntPtr.Zero,
                ref esquema,
                ref videoSubgroup,
                ref videoTimeout,
                (uint)segundosBateria);
            if (statusDc != 0)
            {
                return new ResultadoExecutorSessaoWindows(
                    Sucesso: false,
                    MensagemPtBr: $"Falha ao definir tempo de vídeo na bateria (código {statusDc}).");
            }

            var statusAtivar = PowerSetActiveScheme(IntPtr.Zero, ref esquema);
            if (statusAtivar != 0)
            {
                return new ResultadoExecutorSessaoWindows(
                    Sucesso: false,
                    MensagemPtBr: $"Falha ao aplicar esquema após alterar tempo de vídeo (código {statusAtivar}).");
            }

            return new ResultadoExecutorSessaoWindows(
                Sucesso: true,
                MensagemPtBr: $"Tempo de desligamento do vídeo atualizado: {segundosTomada}s na tomada e {segundosBateria}s na bateria.",
                TempoVideoAcSegundos: segundosTomada,
                TempoVideoDcSegundos: segundosBateria);
        }
        finally
        {
            LocalFree(esquemaPtr);
        }
    }

    public ResultadoExecutorSessaoWindows DefinirInibicaoSuspensao(bool inibir, string? motivo)
    {
        lock (_trava)
        {
            if (inibir)
            {
                if (_handleRequisicaoEnergia != IntPtr.Zero)
                {
                    _suspensaoInibida = true;
                    return new ResultadoExecutorSessaoWindows(
                        Sucesso: true,
                        MensagemPtBr: "Suspensão automática inibida durante tarefas.",
                        SuspensaoInibida: true);
                }

                var textoMotivo = string.IsNullOrWhiteSpace(motivo)
                    ? "Notebook Bot mantendo sessão ativa durante tarefa"
                    : motivo.Trim();
                var motivoPtr = Marshal.StringToHGlobalUni(textoMotivo);
                try
                {
                    var contexto = new ReasonContext
                    {
                        Version = PowerRequestContextVersion,
                        Flags = PowerRequestContextSimpleString,
                        SimpleReasonString = motivoPtr
                    };

                    var handle = PowerCreateRequest(ref contexto);
                    if (handle == IntPtr.Zero || handle == InvalidHandleValue)
                    {
                        var erroCriar = Marshal.GetLastWin32Error();
                        return new ResultadoExecutorSessaoWindows(
                            Sucesso: false,
                            MensagemPtBr: $"Falha ao criar solicitação de energia no Windows (erro Win32 {erroCriar}).");
                    }

                    if (!PowerSetRequest(handle, PowerRequestSystemRequired))
                    {
                        var erroSet = Marshal.GetLastWin32Error();
                        CloseHandle(handle);
                        return new ResultadoExecutorSessaoWindows(
                            Sucesso: false,
                            MensagemPtBr: $"Falha ao ativar inibição de suspensão no Windows (erro Win32 {erroSet}).");
                    }

                    _handleRequisicaoEnergia = handle;
                    _suspensaoInibida = true;
                }
                finally
                {
                    Marshal.FreeHGlobal(motivoPtr);
                }

                return new ResultadoExecutorSessaoWindows(
                    Sucesso: true,
                    MensagemPtBr: "Suspensão automática inibida durante tarefas.",
                    SuspensaoInibida: true);
            }

            if (_handleRequisicaoEnergia != IntPtr.Zero)
            {
                var okClear = PowerClearRequest(_handleRequisicaoEnergia, PowerRequestSystemRequired);
                var erroClear = okClear ? 0 : Marshal.GetLastWin32Error();
                CloseHandle(_handleRequisicaoEnergia);
                _handleRequisicaoEnergia = IntPtr.Zero;
                _suspensaoInibida = false;

                if (!okClear)
                {
                    return new ResultadoExecutorSessaoWindows(
                        Sucesso: false,
                        MensagemPtBr: $"Falha ao remover solicitação de energia no Windows (erro Win32 {erroClear}).");
                }
            }
            else
            {
                _suspensaoInibida = false;
            }

            return new ResultadoExecutorSessaoWindows(
                Sucesso: true,
                MensagemPtBr: "Inibição de suspensão automática removida.",
                SuspensaoInibida: false);
        }
    }

    public EstadoSessaoWindowsAtual ConsultarEstadoSessao()
    {
        var brilho = LerBrilhoAtualWmi();
        var (videoAc, videoDc) = LerTempoVideoAtual();

        lock (_trava)
        {
            return new EstadoSessaoWindowsAtual(
                TelaApagada: _ultimoEstadoTelaApagada,
                SessaoBloqueada: _ultimaSessaoBloqueada,
                BrilhoPercentual: brilho,
                TempoVideoAcSegundos: videoAc,
                TempoVideoDcSegundos: videoDc,
                SuspensaoInibida: _suspensaoInibida);
        }
    }

    private static int? LerBrilhoAtualWmi()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\wmi",
                "SELECT Active, CurrentBrightness FROM WmiMonitorBrightness");
            using var resultados = searcher.Get();
            foreach (ManagementBaseObject obj in resultados)
            {
                using (obj)
                {
                    if (obj["CurrentBrightness"] is not null)
                    {
                        return Convert.ToInt32(obj["CurrentBrightness"]);
                    }
                }
            }
        }
        catch
        {
            // Degrada para null quando WMI de brilho não está disponível.
        }

        return null;
    }

    private static (int? AcSegundos, int? DcSegundos) LerTempoVideoAtual()
    {
        var statusGet = PowerGetActiveScheme(IntPtr.Zero, out var esquemaPtr);
        if (statusGet != 0 || esquemaPtr == IntPtr.Zero)
        {
            return (null, null);
        }

        try
        {
            var esquema = Marshal.PtrToStructure<Guid>(esquemaPtr);
            var videoSubgroup = GuidVideoSubgroup;
            var videoTimeout = GuidVideoPowerdownTimeout;

            int? ac = PowerReadACValueIndex(IntPtr.Zero, ref esquema, ref videoSubgroup, ref videoTimeout, out var acVal) == 0
                ? (int)acVal
                : null;
            int? dc = PowerReadDCValueIndex(IntPtr.Zero, ref esquema, ref videoSubgroup, ref videoTimeout, out var dcVal) == 0
                ? (int)dcVal
                : null;

            return (ac, dc);
        }
        finally
        {
            LocalFree(esquemaPtr);
        }
    }

    public void Dispose()
    {
        lock (_trava)
        {
            if (_handleRequisicaoEnergia != IntPtr.Zero)
            {
                PowerClearRequest(_handleRequisicaoEnergia, PowerRequestSystemRequired);
                CloseHandle(_handleRequisicaoEnergia);
                _handleRequisicaoEnergia = IntPtr.Zero;
                _suspensaoInibida = false;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        public IntPtr SimpleReasonString;
        private IntPtr _reserved1;
        private IntPtr _reserved2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint DwFlags;
        public uint Time;
        public IntPtr DwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SendNotifyMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, [In] Input[] pInputs, int cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockWorkStation();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint esFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(IntPtr powerRequest, int requestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(IntPtr powerRequest, int requestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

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

    public ResultadoExecutorSessaoWindows AbrirAplicativoAutorizado(AplicativoSessaoAutorizado aplicativo, string? caminhoExecutavelLocal)
        => ExecutorProcessosAutorizadosWindows.AbrirAplicativoAutorizado(aplicativo, caminhoExecutavelLocal);

    public ResultadoExecutorSessaoWindows FecharAplicativoAutorizadoNormal(AplicativoSessaoAutorizado aplicativo)
        => ExecutorProcessosAutorizadosWindows.FecharAplicativoAutorizadoNormal(aplicativo);

    public ResultadoExecutorSessaoWindows FecharAplicativoAutorizadoNormal(AplicativoSessaoAutorizado aplicativo, string? caminhoExecutavelLocal)
        => ExecutorProcessosAutorizadosWindows.FecharAplicativoAutorizadoNormal(aplicativo, caminhoExecutavelLocal);

    public ResultadoExecutorSessaoWindows ReiniciarAplicativoAutorizado(AplicativoSessaoAutorizado aplicativo, string? caminhoExecutavelLocal)
        => ExecutorProcessosAutorizadosWindows.ReiniciarAplicativoAutorizado(aplicativo, caminhoExecutavelLocal);

    public ResultadoExecutorSessaoWindows ListarProcessosAutorizados()
        => ExecutorProcessosAutorizadosWindows.ListarProcessosAutorizados();

    public ResultadoExecutorSessaoWindows ListarProcessosAutorizados(
        IReadOnlyDictionary<AplicativoSessaoAutorizado, string?> caminhosExecutaveisLocais)
        => ExecutorProcessosAutorizadosWindows.ListarProcessosAutorizados(caminhosExecutaveisLocais);

    public ResultadoExecutorSessaoWindows ConsultarCotasOpenUsage()
        => _leitorOpenUsage.ConsultarCotasOpenUsage();

    public ResultadoExecutorSessaoWindows ConsultarAtividadeSessao()
        => SondaAtividadeSessaoWindows.Consultar();
}
