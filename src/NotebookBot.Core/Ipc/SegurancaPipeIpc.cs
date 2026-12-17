using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace NotebookBot.Core.Ipc;

/// <summary>
/// Identidade verificada diretamente pelo sistema operacional para um peer conectado via Named Pipe (N1.3).
/// </summary>
public sealed record IdentidadePeerPipe(
    string SidUsuario,
    bool EhAcessoRemoto,
    uint? ProcessoId,
    string OrigemVerificacao);

/// <summary>
/// Abstração para resolução da identidade do SO no canal Named Pipe, permitindo verificação real e testes com identidades sintéticas.
/// </summary>
public interface IResolvedorIdentidadePipe
{
    IdentidadePeerPipe ObterIdentidadeCliente(NamedPipeServerStream servidor);
    IdentidadePeerPipe ObterIdentidadeServidor(NamedPipeClientStream cliente);
}

/// <summary>
/// Implementação real Windows que obtém SID e localidade diretamente do token e do descritor de segurança do kernel.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ResolvedorIdentidadePipeWindows : IResolvedorIdentidadePipe
{
    private static readonly SecurityIdentifier NetworkSid = new(WellKnownSidType.NetworkSid, null);

    public IdentidadePeerPipe ObterIdentidadeCliente(NamedPipeServerStream servidor)
    {
        ArgumentNullException.ThrowIfNull(servidor);

        var temPidLocal = NativeMethods.GetNamedPipeClientProcessId(servidor.SafePipeHandle, out var clientePid) && clientePid != 0;
        var ehComputadorRemoto = VerificarComputadorClienteRemoto(servidor.SafePipeHandle);

        string? sidCliente = null;
        var possuiNetworkSid = false;

        servidor.RunAsClient(() =>
        {
            using var identidade = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            if (identidade.IsAnonymous)
            {
                throw new UnauthorizedAccessException("Conexão IPC com nível de representação anônimo não é permitida.");
            }

            sidCliente = identidade.User?.Value;
            possuiNetworkSid = identidade.Groups?.Any(g => g.Equals(NetworkSid)) == true;
        });

        if (string.IsNullOrWhiteSpace(sidCliente))
        {
            throw new UnauthorizedAccessException("Não foi possível obter o SID real do cliente no sistema operacional.");
        }

        var ehRemoto = possuiNetworkSid || ehComputadorRemoto || !temPidLocal;
        return new IdentidadePeerPipe(
            SidUsuario: sidCliente,
            EhAcessoRemoto: ehRemoto,
            ProcessoId: temPidLocal ? clientePid : null,
            OrigemVerificacao: "WindowsIdentity+GetNamedPipeClientProcessId");
    }

    public IdentidadePeerPipe ObterIdentidadeServidor(NamedPipeClientStream cliente)
    {
        ArgumentNullException.ThrowIfNull(cliente);

        var seguranca = cliente.GetAccessControl();
        var proprietarioPipe = seguranca.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (proprietarioPipe is null)
        {
            throw new UnauthorizedAccessException("Não foi possível obter o SID proprietário do Named Pipe do servidor.");
        }

        var temPidServidorLocal = NativeMethods.GetNamedPipeServerProcessId(cliente.SafePipeHandle, out var servidorPid) && servidorPid != 0;

        return new IdentidadePeerPipe(
            SidUsuario: proprietarioPipe.Value,
            EhAcessoRemoto: !temPidServidorLocal,
            ProcessoId: temPidServidorLocal ? servidorPid : null,
            OrigemVerificacao: "PipeSecurityOwner+GetNamedPipeServerProcessId");
    }

    private static bool VerificarComputadorClienteRemoto(SafePipeHandle pipeHandle)
    {
        var buffer = new char[256];
        if (!NativeMethods.GetNamedPipeClientComputerNameW(pipeHandle, buffer, (uint)buffer.Length))
        {
            return false;
        }

        var tamanho = Array.IndexOf(buffer, '\0');
        var nomeComputador = tamanho >= 0 ? new string(buffer, 0, tamanho) : new string(buffer);
        if (string.IsNullOrWhiteSpace(nomeComputador))
        {
            return false;
        }

        return !string.Equals(nomeComputador, ProtocoloIpc.ServidorLocalObrigatorio, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(nomeComputador, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetNamedPipeClientComputerNameW(
            SafePipeHandle pipe,
            [Out] char[] clientComputerName,
            uint clientComputerNameLength);
    }
}

/// <summary>
/// Fábrica de ACL mínima do Named Pipe (LocalSystem + proprietário autorizado, negando acesso de rede).
/// </summary>
[SupportedOSPlatform("windows")]
public static class FabricaAclPipeWindows
{
    public const PipeAccessRights DireitosMinimosCliente =
        PipeAccessRights.ReadData
        | PipeAccessRights.WriteData
        | PipeAccessRights.ReadAttributes
        | PipeAccessRights.ReadPermissions
        | PipeAccessRights.Synchronize;

    public static SecurityIdentifier ObterSidLocalSystem() => new(WellKnownSidType.LocalSystemSid, null);

    public static SecurityIdentifier ObterSidUsuarioAtual()
    {
        using var identidade = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        return identidade.User
            ?? throw new InvalidOperationException("Não foi possível determinar o SID do usuário atual do Windows.");
    }

    public static SecurityIdentifier ValidarSid(string? sid, string nomeParametro)
    {
        if (string.IsNullOrWhiteSpace(sid))
        {
            throw new InvalidOperationException($"A configuração obrigatória '{nomeParametro}' (SID) está ausente.");
        }

        try
        {
            return new SecurityIdentifier(sid.Trim());
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException($"O valor informado para '{nomeParametro}' não é um SID válido do Windows.", ex);
        }
    }

    public static bool SidsIguais(string? sidA, string? sidB)
    {
        if (string.IsNullOrWhiteSpace(sidA) || string.IsNullOrWhiteSpace(sidB))
        {
            return false;
        }

        try
        {
            var idA = new SecurityIdentifier(sidA.Trim());
            var idB = new SecurityIdentifier(sidB.Trim());
            return idA.Equals(idB);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static PipeSecurity CriarAclServidor(
        SecurityIdentifier sidProprietarioAutorizado,
        SecurityIdentifier? sidCriadorServidor = null)
    {
        ArgumentNullException.ThrowIfNull(sidProprietarioAutorizado);

        var seguranca = new PipeSecurity();
        seguranca.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        var networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        seguranca.AddAccessRule(new PipeAccessRule(networkSid, PipeAccessRights.FullControl, AccessControlType.Deny));

        var systemSid = ObterSidLocalSystem();
        seguranca.AddAccessRule(new PipeAccessRule(systemSid, PipeAccessRights.FullControl, AccessControlType.Allow));

        if (sidCriadorServidor is not null && !sidCriadorServidor.Equals(systemSid))
        {
            seguranca.AddAccessRule(new PipeAccessRule(sidCriadorServidor, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        if (!sidProprietarioAutorizado.Equals(systemSid)
            && (sidCriadorServidor is null || !sidProprietarioAutorizado.Equals(sidCriadorServidor)))
        {
            seguranca.AddAccessRule(new PipeAccessRule(sidProprietarioAutorizado, DireitosMinimosCliente, AccessControlType.Allow));
        }

        return seguranca;
    }
}
