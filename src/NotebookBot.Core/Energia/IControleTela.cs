namespace NotebookBot.Core.Energia;

/// <summary>
/// Abstração para controle de tela, brilho, bloqueio explícito e inibição de suspensão (D1, D6).
/// Apagar a tela sem bloquear não substitui bloqueio de sessão contra acesso físico.
/// </summary>
public interface IControleTela
{
    Task<EstadoTela> ConsultarEstadoTelaAsync(CancellationToken cancellationToken = default);

    Task<ResultadoOperacaoEnergia> ApagarTelaSemBloquearAsync(CancellationToken cancellationToken = default);

    Task<ResultadoOperacaoEnergia> ReacenderTelaAsync(CancellationToken cancellationToken = default);

    Task<ResultadoOperacaoEnergia> BloquearSessaoAsync(CancellationToken cancellationToken = default);

    Task<ResultadoOperacaoEnergia> AjustarBrilhoAsync(int percentual, CancellationToken cancellationToken = default);

    Task<ResultadoOperacaoEnergia> DefinirTempoDesligamentoVideoAsync(
        int segundosTomada,
        int segundosBateria,
        CancellationToken cancellationToken = default);

    Task<ResultadoOperacaoEnergia> DefinirInibicaoSuspensaoAsync(
        bool inibir,
        string? motivo = null,
        CancellationToken cancellationToken = default);
}
