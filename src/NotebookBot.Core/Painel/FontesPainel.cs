using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Automacoes;

namespace NotebookBot.Core.Painel;

/// <summary>
/// Operações de agendamentos protegidos usadas pelo painel. Os pontos de entrada reais (Telegram e painel) passam
/// pelo mesmo gerenciador; a interface só existe para permitir testes com fakes.
/// </summary>
public interface IFonteAgendamentosPainel
{
    IReadOnlyList<AgendamentoProtegido> ListarAtivos();

    string DescreverCurto(AgendamentoProtegido agendamento);

    ResultadoAgendamentoProtegido Cancelar(string? id);
}

/// <summary>
/// Operações de aplicativos e agentes usadas pelo painel, sempre pelo catálogo autorizado do gerenciador real.
/// </summary>
public interface IFonteAplicativosPainel
{
    EstadoCatalogoAplicativos ObterEstadoAtual();

    /// <summary>Estado real dos processos autorizados (em execução, não verificáveis). Usado pela fotografia do painel.</summary>
    Task<SnapshotProcessosSessao> ConsultarProgramasAsync(CancellationToken cancellationToken = default);

    Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(string? identificadorApp, CancellationToken cancellationToken = default);

    Task<ResultadoOperacaoAplicativo> FecharAplicativoAsync(
        string? identificadorApp,
        bool confirmacaoRecenteValida,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(CancellationToken cancellationToken = default);
}
