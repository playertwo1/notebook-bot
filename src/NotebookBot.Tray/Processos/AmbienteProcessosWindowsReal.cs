using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;

namespace NotebookBot.Tray;

internal sealed class AmbienteProcessosWindowsReal : IAmbienteProcessosWindows
{
    private readonly SinalEncerramentoSessaoWindows _sinalEncerramentoSessao;

    public AmbienteProcessosWindowsReal(SinalEncerramentoSessaoWindows sinalEncerramentoSessao)
    {
        ArgumentNullException.ThrowIfNull(sinalEncerramentoSessao);
        _sinalEncerramentoSessao = sinalEncerramentoSessao;
    }

    public DateTimeOffset AgoraUtc => DateTimeOffset.UtcNow;

    public string? ObterSidProprietarioAtual()
    {
        try
        {
            using var identidade = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            return identidade.User?.Value;
        }
        catch
        {
            return null;
        }
    }

    public int ObterSessaoAtualId()
    {
        try
        {
            using var atual = Process.GetCurrentProcess();
            return atual.SessionId;
        }
        catch
        {
            return -1;
        }
    }

    public bool ReinicioOuDesligamentoEmAndamento()
    {
        _sinalEncerramentoSessao.IniciarAssinatura();
        return _sinalEncerramentoSessao.EmAndamento(AgoraUtc);
    }

    public void AguardarIntervalo(TimeSpan intervalo)
    {
        if (intervalo > TimeSpan.Zero)
        {
            Thread.Sleep(intervalo);
        }
    }

    public Task AguardarIntervaloAsync(TimeSpan intervalo, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return intervalo > TimeSpan.Zero
            ? Task.Delay(intervalo, cancellationToken)
            : Task.CompletedTask;
    }

    public IReadOnlyList<IProcessoSistemaInspecionado> ListarProcessosSistema()
    {
        var processos = Process.GetProcesses();
        var lista = new List<IProcessoSistemaInspecionado>(processos.Length);
        foreach (var proc in processos)
        {
            lista.Add(new ProcessoSistemaReal(proc));
        }

        return lista;
    }

    public bool IniciarProcessoSemShell(string caminhoExeCanonico, string diretorioTrabalho, out int processId, out string? erro)
    {
        processId = 0;
        erro = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = caminhoExeCanonico,
                Arguments = string.Empty,
                WorkingDirectory = diretorioTrabalho,
                UseShellExecute = false,
                CreateNoWindow = false
            };

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                erro = "O sistema operacional não retornou identificador de processo.";
                return false;
            }

            processId = proc.Id;
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            erro = ex.Message;
            return false;
        }
    }
}
