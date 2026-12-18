namespace NotebookBot.Tray;

public interface IProcessoSistemaInspecionado : IDisposable
{
    int ProcessId { get; }
    string NomeProcesso { get; }
    bool Respondendo { get; }
    double? RamMb { get; }
    bool PossuiJanelaPrincipal { get; }
    bool HasExited { get; }
    bool TryObterCaminhoCompleto(out string? caminhoCompleto);
    bool TryObterSidProprietario(out string? sidProprietario);
    bool TryObterSessaoId(out int sessaoId);
    bool TryObterInicioUtc(out DateTimeOffset inicioUtc);
    bool TryObterCodigoSaida(out int codigoSaida);
    bool SolicitarFechamentoNormal();
    IProcessoSistemaInspecionado? ReterInstanciaParaMonitoramento();
}
