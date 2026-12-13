namespace NotebookBot.Core.Energia;

/// <summary>
/// Abstração para controle de tampa, planos e ações de energia sem despertar remoto/WoL (D6, D11, D17).
/// </summary>
public interface IControleEnergia
{
    Task<EstadoEnergiaSistema> ConsultarEstadoEnergiaAsync(CancellationToken cancellationToken = default);

    Task<bool> ConsultarDisponibilidadeHibernacaoAsync(CancellationToken cancellationToken = default);

    Task<ResultadoOperacaoEnergia> DefinirAcaoTampaAsync(
        TipoAlimentacao alimentacao,
        AcaoTampa acao,
        CancellationToken cancellationToken = default);

    Task<ResultadoOperacaoEnergia> AplicarPlanoEnergiaAsync(
        PlanoEnergiaBase plano,
        CancellationToken cancellationToken = default);

    Task<ResultadoOperacaoEnergia> SuspenderAsync(CancellationToken cancellationToken = default);

    Task<ResultadoOperacaoEnergia> HibernarAsync(CancellationToken cancellationToken = default);

    Task<ResultadoOperacaoEnergia> ReiniciarAsync(CancellationToken cancellationToken = default);

    Task<ResultadoOperacaoEnergia> DesligarAsync(CancellationToken cancellationToken = default);
}
