using NotebookBot.Core.Energia;

namespace NotebookBot.Service.Energia;

/// <summary>
/// Controle de energia e tampa no serviço delegando estritamente ao adaptador Windows injetado (D6, D11, D17).
/// Nunca executa comandos livres, nunca força fechamento e nunca simula sucesso em produção.
/// </summary>
public sealed class ControleEnergiaServico : IControleEnergia
{
    private readonly IAdaptadorEnergiaWindows _adaptador;

    public ControleEnergiaServico(IAdaptadorEnergiaWindows adaptador)
    {
        _adaptador = adaptador ?? throw new ArgumentNullException(nameof(adaptador));
    }

    public Task<EstadoEnergiaSistema> ConsultarEstadoEnergiaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_adaptador.ConsultarEstadoEnergia());
    }

    public Task<bool> ConsultarDisponibilidadeHibernacaoAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_adaptador.ConsultarDisponibilidadeHibernacao());
    }

    public Task<ResultadoOperacaoEnergia> DefinirAcaoTampaAsync(
        TipoAlimentacao alimentacao,
        AcaoTampa acao,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_adaptador.DefinirAcaoTampa(alimentacao, acao));
    }

    public Task<ResultadoOperacaoEnergia> AplicarPlanoEnergiaAsync(
        PlanoEnergiaBase plano,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_adaptador.AplicarPlanoEnergia(plano));
    }

    public Task<ResultadoOperacaoEnergia> SuspenderAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_adaptador.Suspender());
    }

    public Task<ResultadoOperacaoEnergia> HibernarAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_adaptador.Hibernar());
    }

    public Task<ResultadoOperacaoEnergia> ReiniciarAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_adaptador.Reiniciar());
    }

    public Task<ResultadoOperacaoEnergia> DesligarAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_adaptador.Desligar());
    }
}
