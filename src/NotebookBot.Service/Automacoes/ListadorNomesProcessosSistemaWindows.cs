using System.Diagnostics;

namespace NotebookBot.Service.Automacoes;

/// <summary>
/// Nomes de processo do sistema, para a lista fechada de compilação. A produção só lê <see cref="Process.ProcessName"/>.
/// </summary>
public interface IListadorNomesProcessosSistema
{
    IReadOnlyList<string> ListarNomes();
}

public sealed class ListadorNomesProcessosSistemaWindows : IListadorNomesProcessosSistema
{
    public IReadOnlyList<string> ListarNomes()
    {
        var processos = Process.GetProcesses();
        try
        {
            var nomes = new List<string>(processos.Length);
            foreach (var processo in processos)
            {
                try
                {
                    nomes.Add(processo.ProcessName);
                }
                catch (InvalidOperationException)
                {
                    // Encerrou depois do snapshot. Não é um compilador em execução.
                }
            }

            return nomes;
        }
        finally
        {
            foreach (var processo in processos)
            {
                processo.Dispose();
            }
        }
    }
}
