namespace NotebookBot.Tray;

public interface IAmbienteProcessosWindows
{
    string? ObterSidProprietarioAtual();
    int ObterSessaoAtualId();
    bool ReinicioOuDesligamentoEmAndamento();
    DateTimeOffset AgoraUtc { get; }
    void AguardarIntervalo(TimeSpan intervalo);
    IReadOnlyList<IProcessoSistemaInspecionado> ListarProcessosSistema();
    bool IniciarProcessoSemShell(string caminhoExeCanonico, string diretorioTrabalho, out int processId, out string? erro);
}
