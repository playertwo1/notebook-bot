namespace NotebookBot.Core.Energia;

/// <summary>
/// Interface estreita exposta ao agendador protegido (N6) para disparar e acompanhar
/// ações imediatas ou contagens regressivas de energia.
/// </summary>
public interface IExecutorAcoesEnergiaAgendadas
{
    event Action<ContagemEnergiaPendente, ResultadoOperacaoEnergia>? ContagemConcluida;

    ContagemEnergiaPendente? ObterContagemPendente();

    ResultadoOperacaoEnergia CancelarContagem(Guid? id = null);

    Task<ResultadoOperacaoEnergia> ExecutarAcaoImediataAsync(
        TipoAcaoEnergiaCritica acao,
        CancellationToken cancellationToken = default);

    Task<(ResultadoOperacaoEnergia Resultado, ContagemEnergiaPendente? Contagem)> IniciarContagemRegressivaAsync(
        TipoAcaoEnergiaCritica acao,
        string perfilAtivo,
        bool modoAutonomoAtivo,
        CancellationToken cancellationToken = default);
}
