using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace NotebookBot.Service.Telemetria;

/// <summary>Resultado da consulta à conexão Wi-Fi atual (sem nomes legíveis em campos de exibição).</summary>
public enum StatusLeituraWlan
{
    Conectado = 0,
    SemConexao = 1,
    AcessoNegado = 2,
    Indisponivel = 3
}

/// <summary>
/// Leitura bruta da conexão Wi-Fi. <see cref="SsidBruto"/> existe só para o coletor derivar a identidade opaca
/// e é zerado logo depois; a propriedade do array é transferida ao coletor. Nunca deve ser logado ou persistido.
/// </summary>
public sealed record LeituraWlan(
    StatusLeituraWlan Status,
    byte[]? SsidBruto = null,
    int? SinalPercentual = null,
    string? Motivo = null)
{
    public static LeituraWlan Conectada(byte[] ssidBruto, int? sinalPercentual)
        => new(StatusLeituraWlan.Conectado, ssidBruto, sinalPercentual);

    public static LeituraWlan SemConexao() => new(StatusLeituraWlan.SemConexao, Motivo: "Wi-Fi sem conexão ativa");

    public static LeituraWlan AcessoNegado() => new(StatusLeituraWlan.AcessoNegado, Motivo: "Acesso negado pela WLAN API");

    public static LeituraWlan Indisponivel(string motivo) => new(StatusLeituraWlan.Indisponivel, Motivo: motivo);

    public override string ToString() => $"LeituraWlan {{ Status = {Status}, SinalPercentual = {SinalPercentual} }}";
}

/// <summary>Consulta síncrona local da conexão Wi-Fi atual. Pode bloquear e ignorar o token: o prazo é imposto pelo agregador.</summary>
public interface ILeitorWlan
{
    LeituraWlan Ler(CancellationToken cancellationToken);
}

/// <summary>Instantâneo da interface de rede ativa, sem identificadores (nome, GUID, MAC ou endereços).</summary>
public sealed record InterfaceRedeAtiva(
    NetworkInterfaceType Tipo,
    long VelocidadeBitsPorSegundo,
    long BytesRecebidos,
    long BytesEnviados,
    bool PossuiGateway);

public interface ILeitorInterfacesRede
{
    /// <summary>Retorna a interface ativa preferida ou <c>null</c> quando não há conexão.</summary>
    InterfaceRedeAtiva? ObterInterfaceAtiva(CancellationToken cancellationToken);
}

public sealed class LeitorInterfacesRedeWindows : ILeitorInterfacesRede
{
    public InterfaceRedeAtiva? ObterInterfaceAtiva(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var ativa = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up
                && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
            .OrderByDescending(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
                || n.NetworkInterfaceType == NetworkInterfaceType.Ethernet)
            .ThenByDescending(n => n.Speed)
            .FirstOrDefault();

        if (ativa is null)
        {
            return null;
        }

        var stats = ativa.GetIPv4Statistics();
        var possuiGateway = ativa.GetIPProperties().GatewayAddresses.Any(g => g.Address is not null);
        return new InterfaceRedeAtiva(
            ativa.NetworkInterfaceType,
            ativa.Speed,
            stats.BytesReceived,
            stats.BytesSent,
            possuiGateway);
    }
}

/// <summary>
/// Leitor Wi-Fi sobre a WLAN API do Windows (<c>wlanapi.dll</c>), somente leitura e local: abre um handle, consulta a
/// conexão atual da primeira interface conectada e fecha. Não faz varredura, não pede permissões, não usa rede externa
/// e não grava nada. Falhas viram status explícitos (acesso negado/indisponível), nunca exceções para o chamador.
/// </summary>
public sealed class LeitorWlanWindows : ILeitorWlan
{
    private const uint VersaoCliente = 2;
    private const uint ErroAcessoNegado = 5;
    private const int OpcodeConexaoAtual = 7; // wlan_intf_opcode_current_connection
    private const int EstadoInterfaceConectada = 1; // wlan_interface_state_connected

    // WLAN_INTERFACE_INFO_LIST: DWORD n; DWORD idx; WLAN_INTERFACE_INFO[n] (GUID 16 + WCHAR[256] + estado 4 = 532 bytes).
    private const int CabecalhoListaInterfaces = 8;
    private const int TamanhoInterfaceInfo = 532;
    private const int DeslocamentoEstadoInterface = 16 + 512;

    // WLAN_CONNECTION_ATTRIBUTES: estado 4 + modo 4 + perfil WCHAR[256] (512) = 520; depois WLAN_ASSOCIATION_ATTRIBUTES.
    private const int DeslocamentoTamanhoSsid = 520;
    private const int DeslocamentoSsid = 524;
    private const int TamanhoMaximoSsid = 32;
    private const int DeslocamentoQualidadeSinal = 576;
    private const int TamanhoMinimoConexaoAtual = 588;

    public LeituraWlan Ler(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return LerInterno(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException)
        {
            return LeituraWlan.Indisponivel("WLAN API ausente neste sistema");
        }
        catch (Exception)
        {
            return LeituraWlan.Indisponivel("Falha ao consultar a WLAN API");
        }
    }

    private static LeituraWlan LerInterno(CancellationToken cancellationToken)
    {
        var codigo = WlanOpenHandle(VersaoCliente, IntPtr.Zero, out _, out var cliente);
        if (codigo != 0)
        {
            return MapearErro(codigo);
        }

        try
        {
            codigo = WlanEnumInterfaces(cliente, IntPtr.Zero, out var lista);
            if (codigo != 0)
            {
                return MapearErro(codigo);
            }

            Guid? interfaceConectada = null;
            try
            {
                var quantidade = Marshal.ReadInt32(lista, 0);
                for (var i = 0; i < quantidade && interfaceConectada is null; i++)
                {
                    var inicio = CabecalhoListaInterfaces + (i * TamanhoInterfaceInfo);
                    if (Marshal.ReadInt32(lista, inicio + DeslocamentoEstadoInterface) != EstadoInterfaceConectada)
                    {
                        continue;
                    }

                    var bytesGuid = new byte[16];
                    Marshal.Copy(IntPtr.Add(lista, inicio), bytesGuid, 0, bytesGuid.Length);
                    interfaceConectada = new Guid(bytesGuid);
                }
            }
            finally
            {
                WlanFreeMemory(lista);
            }

            if (interfaceConectada is not { } guid)
            {
                return LeituraWlan.SemConexao();
            }

            cancellationToken.ThrowIfCancellationRequested();

            codigo = WlanQueryInterface(cliente, ref guid, OpcodeConexaoAtual, IntPtr.Zero, out var tamanho, out var dados, out _);
            if (codigo != 0)
            {
                return MapearErro(codigo);
            }

            try
            {
                if (tamanho < TamanhoMinimoConexaoAtual)
                {
                    return LeituraWlan.Indisponivel("Resposta da WLAN API em formato inesperado");
                }

                var tamanhoSsid = Marshal.ReadInt32(dados, DeslocamentoTamanhoSsid);
                if (tamanhoSsid is <= 0 or > TamanhoMaximoSsid)
                {
                    return LeituraWlan.Indisponivel("Identidade de rede Wi-Fi não reportada");
                }

                var ssid = new byte[tamanhoSsid];
                Marshal.Copy(IntPtr.Add(dados, DeslocamentoSsid), ssid, 0, tamanhoSsid);

                var qualidade = Marshal.ReadInt32(dados, DeslocamentoQualidadeSinal);
                int? sinal = qualidade is >= 0 and <= 100 ? qualidade : null;
                return LeituraWlan.Conectada(ssid, sinal);
            }
            finally
            {
                WlanFreeMemory(dados);
            }
        }
        finally
        {
            _ = WlanCloseHandle(cliente, IntPtr.Zero);
        }
    }

    private static LeituraWlan MapearErro(uint codigo) => codigo == ErroAcessoNegado
        ? LeituraWlan.AcessoNegado()
        : LeituraWlan.Indisponivel($"WLAN API indisponível (código {codigo})");

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WlanOpenHandle(
        uint dwClientVersion,
        IntPtr pReserved,
        out uint pdwNegotiatedVersion,
        out IntPtr phClientHandle);

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WlanEnumInterfaces(IntPtr hClientHandle, IntPtr pReserved, out IntPtr ppInterfaceList);

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WlanQueryInterface(
        IntPtr hClientHandle,
        ref Guid pInterfaceGuid,
        int opCode,
        IntPtr pReserved,
        out uint pdwDataSize,
        out IntPtr ppData,
        out int pWlanOpcodeValueType);

    [DllImport("wlanapi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void WlanFreeMemory(IntPtr pMemory);
}
