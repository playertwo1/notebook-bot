using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using NotebookBot.Core.Energia;

namespace NotebookBot.Tray;

internal sealed partial class ProcessoSistemaReal : IProcessoSistemaInspecionado
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x00100000;
    private const uint TokenQuery = 0x0008;
    private const uint WaitObject0 = 0x00000000;

    private readonly Process _processo;
    private SafeProcessHandle? _handle;
    private bool _disposed;

    public ProcessoSistemaReal(Process processo)
    {
        _processo = processo;
        ProcessId = processo.Id;
        NomeProcesso = SafeLerNome(processo);
        _handle = OpenProcess(ProcessQueryLimitedInformation | Synchronize, false, (uint)ProcessId);
        if (_handle.IsInvalid)
        {
            _handle.Dispose();
            _handle = null;
        }
    }

    public int ProcessId { get; }
    public string NomeProcesso { get; }

    public bool Respondendo
    {
        get
        {
            try { return _processo.Responding; }
            catch { return false; }
        }
    }

    public double? RamMb
    {
        get
        {
            try { return Math.Round(_processo.WorkingSet64 / (1024.0 * 1024.0), 1); }
            catch { return null; }
        }
    }

    public bool PossuiJanelaPrincipal
    {
        get
        {
            try { return _processo.MainWindowHandle != IntPtr.Zero; }
            catch { return false; }
        }
    }

    public bool HasExited
    {
        get
        {
            if (_handle is not null && !_handle.IsInvalid && !_handle.IsClosed)
            {
                return WaitForSingleObject(_handle, 0) == WaitObject0;
            }

            return _processo.HasExited;
        }
    }

    public bool TryObterCaminhoCompleto(out string? caminhoCompleto)
    {
        caminhoCompleto = null;
        if (_handle is null || _handle.IsInvalid || _handle.IsClosed)
        {
            return false;
        }

        var buffer = new char[1024];
        var size = (uint)buffer.Length;
        if (!QueryFullProcessImageNameW(_handle, 0, buffer, ref size) || size == 0)
        {
            return false;
        }

        caminhoCompleto = new string(buffer, 0, (int)size);
        return true;
    }

    public bool TryObterSidProprietario(out string? sidProprietario)
    {
        sidProprietario = null;
        if (_handle is null || _handle.IsInvalid || _handle.IsClosed)
        {
            return false;
        }

        if (!NativosEnergiaWindows.OpenProcessToken(_handle, TokenQuery, out var tokenHandle))
        {
            return false;
        }

        using (tokenHandle)
        {
            _ = GetTokenInformation(tokenHandle, 1 /* TokenUser */, IntPtr.Zero, 0, out var tamanho);
            if (tamanho == 0)
            {
                return false;
            }

            var buffer = Marshal.AllocHGlobal((int)tamanho);
            try
            {
                if (!GetTokenInformation(tokenHandle, 1, buffer, tamanho, out _))
                {
                    return false;
                }

                var sidPtr = Marshal.ReadIntPtr(buffer);
                if (sidPtr == IntPtr.Zero)
                {
                    return false;
                }

                sidProprietario = new SecurityIdentifier(sidPtr).Value;
                return !string.IsNullOrWhiteSpace(sidProprietario);
            }
            catch
            {
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    public bool TryObterSessaoId(out int sessaoId)
    {
        sessaoId = -1;
        if (!ProcessIdToSessionId((uint)ProcessId, out var sid))
        {
            return false;
        }

        sessaoId = unchecked((int)sid);
        return true;
    }

    public bool TryObterInicioUtc(out DateTimeOffset inicioUtc)
    {
        inicioUtc = default;
        if (_handle is null || _handle.IsInvalid || _handle.IsClosed)
        {
            return false;
        }

        if (!GetProcessTimes(_handle, out var creation, out _, out _, out _))
        {
            return false;
        }

        var fileTime = ((long)creation.dwHighDateTime << 32) | (uint)creation.dwLowDateTime;
        inicioUtc = DateTimeOffset.FromFileTime(fileTime).ToUniversalTime();
        return true;
    }

    public bool TryObterCodigoSaida(out int codigoSaida)
    {
        codigoSaida = 0;
        if (_handle is null || _handle.IsInvalid || _handle.IsClosed)
        {
            return false;
        }

        if (!GetExitCodeProcess(_handle, out var raw))
        {
            return false;
        }

        codigoSaida = unchecked((int)raw);
        return true;
    }

    public bool SolicitarFechamentoNormal()
    {
        try
        {
            return _processo.MainWindowHandle != IntPtr.Zero && _processo.CloseMainWindow();
        }
        catch
        {
            return false;
        }
    }

    public IProcessoSistemaInspecionado? ReterInstanciaParaMonitoramento()
    {
        if (_handle is null || _handle.IsInvalid || _handle.IsClosed)
        {
            return null;
        }

        try
        {
            var procCopia = Process.GetProcessById(ProcessId);
            var retido = new ProcessoSistemaReal(procCopia);
            if (retido._handle is null
                || !TryObterInicioUtc(out var inicioOrig)
                || !retido.TryObterInicioUtc(out var inicioNovo)
                || inicioOrig != inicioNovo)
            {
                retido.Dispose();
                return null;
            }

            return retido;
        }
        catch
        {
            return null;
        }
    }

    private static string SafeLerNome(Process proc)
    {
        try { return proc.ProcessName; }
        catch { return string.Empty; }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _handle?.Dispose();
        _handle = null;
        _processo.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SafeProcessHandle OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryFullProcessImageNameW(SafeProcessHandle hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(
        SafeProcessHandle hProcess,
        out FileTime lpCreationTime,
        out FileTime lpExitTime,
        out FileTime lpKernelTime,
        out FileTime lpUserTime);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(SafeProcessHandle hProcess, out uint lpExitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint WaitForSingleObject(SafeProcessHandle hHandle, uint dwMilliseconds);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(
        SafeAccessTokenHandle tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);
}
