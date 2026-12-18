namespace NotebookBot.Core.Aplicativos;

/// <summary>
/// Interface estreita exposta ao agendador protegido (N6) para migração do agendador legado
/// e execução de abertura/fechamento de aplicativos autorizados.
/// </summary>
public interface IControladorAplicativosAgendados
{
    bool AgendadorLegadoAtivo { get; set; }

    IReadOnlyList<AgendamentoAplicativo> ListarAgendamentosLegadosPendentes();

    void MarcarAgendamentosLegadosMigrados(IEnumerable<Guid> ids);

    Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(
        string? identificadorApp,
        CancellationToken cancellationToken = default);

    Task<ResultadoOperacaoAplicativo> FecharAplicativoAsync(
        string? identificadorApp,
        bool confirmacaoRecenteValida,
        CancellationToken cancellationToken = default);
}
