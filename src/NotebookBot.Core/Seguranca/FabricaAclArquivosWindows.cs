using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Seguranca;

/// <summary>
/// Aplica ACLs NTFS restritas (LocalSystem + criador/proprietário) em diretórios e arquivos sensíveis (N2.2, D10, D21).
/// </summary>
public static class FabricaAclArquivosWindows
{
    [SupportedOSPlatform("windows")]
    public static DirectorySecurity CriarAclDiretorioRestrito(SecurityIdentifier? sidCriador = null)
    {
        var seguranca = new DirectorySecurity();
        seguranca.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        var systemSid = FabricaAclPipeWindows.ObterSidLocalSystem();
        seguranca.AddAccessRule(new FileSystemAccessRule(
            systemSid,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));

        var criador = sidCriador ?? FabricaAclPipeWindows.ObterSidUsuarioAtual();
        if (!criador.Equals(systemSid))
        {
            seguranca.AddAccessRule(new FileSystemAccessRule(
                criador,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        return seguranca;
    }

    [SupportedOSPlatform("windows")]
    public static FileSecurity CriarAclArquivoRestrito(SecurityIdentifier? sidCriador = null)
    {
        var seguranca = new FileSecurity();
        seguranca.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        var systemSid = FabricaAclPipeWindows.ObterSidLocalSystem();
        seguranca.AddAccessRule(new FileSystemAccessRule(
            systemSid,
            FileSystemRights.FullControl,
            AccessControlType.Allow));

        var criador = sidCriador ?? FabricaAclPipeWindows.ObterSidUsuarioAtual();
        if (!criador.Equals(systemSid))
        {
            seguranca.AddAccessRule(new FileSystemAccessRule(
                criador,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
        }

        return seguranca;
    }

    public static void GarantirDiretorioRestrito(string caminhoDiretorio, SecurityIdentifier? sidCriador = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoDiretorio);

        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(caminhoDiretorio);
            return;
        }

        var acl = CriarAclDiretorioRestrito(sidCriador);
        var info = new DirectoryInfo(caminhoDiretorio);
        if (!info.Exists)
        {
            info.Create(acl);
            return;
        }

        info.SetAccessControl(acl);
    }

    public static void AplicarAclArquivoRestrito(string caminhoArquivo, SecurityIdentifier? sidCriador = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoArquivo);

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var acl = CriarAclArquivoRestrito(sidCriador);
        var info = new FileInfo(caminhoArquivo);
        info.SetAccessControl(acl);
    }
}
