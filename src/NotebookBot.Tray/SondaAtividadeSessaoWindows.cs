using System.IO;
using System.Runtime.InteropServices;

namespace NotebookBot.Tray;

/// <summary>
/// Mede ociosidade da sessão (GetLastInputInfo) e conta downloads parciais recentes na pasta Downloads
/// (SHGetKnownFolderPath). Não envia nomes de arquivo. Sem recursão.
/// </summary>
public static class SondaAtividadeSessaoWindows
{
    public static readonly TimeSpan JanelaDownloadParcial = TimeSpan.FromMinutes(2);

    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    private static readonly HashSet<string> ExtensoesParciais = new(StringComparer.OrdinalIgnoreCase)
    {
        ".crdownload",
        ".part",
        ".partial",
        ".download"
    };

    public static ResultadoExecutorSessaoWindows Consultar()
    {
        try
        {
            if (!TentarLerSegundosOcioso(out var segundos, out var motivoOciosidade))
            {
                return Falha(motivoOciosidade);
            }

            if (!TentarContarDownloadsParciais(out var downloads, out var motivoDownloads))
            {
                return Falha(motivoDownloads);
            }

            return new ResultadoExecutorSessaoWindows(
                Sucesso: true,
                MensagemPtBr: "Atividade da sessão consultada.",
                SegundosOcioso: segundos,
                DownloadsParciaisRecentes: downloads);
        }
        catch (Exception)
        {
            return Falha("Não foi possível consultar a atividade da sessão.");
        }
    }

    /// <summary>
    /// Conta arquivos parciais no topo de <paramref name="pasta"/> alterados nos últimos 2 minutos.
    /// Não recursa e não devolve nomes.
    /// </summary>
    public static int ContarDownloadsParciais(string pasta, DateTimeOffset agoraUtc)
    {
        if (string.IsNullOrWhiteSpace(pasta) || !Directory.Exists(pasta))
        {
            return 0;
        }

        var limite = agoraUtc.UtcDateTime - JanelaDownloadParcial;
        var quantidade = 0;
        foreach (var caminho in Directory.EnumerateFiles(pasta))
        {
            if (!ExtensoesParciais.Contains(Path.GetExtension(caminho)))
            {
                continue;
            }

            if (File.GetLastWriteTimeUtc(caminho) >= limite)
            {
                quantidade++;
            }
        }

        return quantidade;
    }

    private static ResultadoExecutorSessaoWindows Falha(string motivo)
        => new(Sucesso: false, MensagemPtBr: motivo, Indisponivel: true);

    private static bool TentarLerSegundosOcioso(out int segundos, out string motivo)
    {
        segundos = 0;
        var info = new LastInputInfo { CbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info))
        {
            var erro = Marshal.GetLastWin32Error();
            motivo = $"Não foi possível ler a ociosidade da sessão (erro Win32 {erro}).";
            return false;
        }

        var ociosoMs = unchecked((uint)Environment.TickCount - info.DwTime);
        segundos = (int)Math.Min(ociosoMs / 1000u, int.MaxValue);
        motivo = string.Empty;
        return true;
    }

    private static bool TentarContarDownloadsParciais(out int quantidade, out string motivo)
    {
        quantidade = 0;
        if (!TentarObterPastaDownloads(out var pasta))
        {
            motivo = "Não foi possível localizar a pasta Downloads.";
            return false;
        }

        try
        {
            quantidade = ContarDownloadsParciais(pasta, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            motivo = "Não foi possível confirmar downloads parciais na pasta Downloads.";
            quantidade = 0;
            return false;
        }

        motivo = string.Empty;
        return true;
    }

    private static bool TentarObterPastaDownloads(out string pasta)
    {
        pasta = string.Empty;
        var id = FolderIdDownloads;
        var hr = SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var ponteiro);
        if (hr != 0 || ponteiro == IntPtr.Zero)
        {
            if (ponteiro != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(ponteiro);
            }

            return false;
        }

        try
        {
            pasta = Marshal.PtrToStringUni(ponteiro) ?? string.Empty;
        }
        finally
        {
            Marshal.FreeCoTaskMem(ponteiro);
        }

        return !string.IsNullOrWhiteSpace(pasta);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint CbSize;
        public uint DwTime;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo plii);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);
}
