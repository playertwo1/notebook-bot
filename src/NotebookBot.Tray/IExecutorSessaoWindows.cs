namespace NotebookBot.Tray;

public sealed record ResultadoExecutorSessaoWindows(
    bool Sucesso,
    string MensagemPtBr,
    bool Indisponivel = false,
    bool? TelaApagada = null,
    bool? SessaoBloqueada = null,
    int? BrilhoPercentual = null,
    int? TempoVideoAcSegundos = null,
    int? TempoVideoDcSegundos = null,
    bool? SuspensaoInibida = null);

public sealed record EstadoSessaoWindowsAtual(
    bool? TelaApagada,
    bool SessaoBloqueada,
    int? BrilhoPercentual,
    int? TempoVideoAcSegundos,
    int? TempoVideoDcSegundos,
    bool SuspensaoInibida);

/// <summary>
/// Abstração para isolar chamadas reais de sessão interativa do Windows (WMI, User32, PowrProf, PowerRequest)
/// permitindo substituição por fakes em testes automatizados sem alterar o host (N4.3, D1, D6, D13).
/// </summary>
public interface IExecutorSessaoWindows
{
    ResultadoExecutorSessaoWindows ApagarTelaSemBloquear();

    ResultadoExecutorSessaoWindows ReacenderTela();

    ResultadoExecutorSessaoWindows BloquearSessao();

    ResultadoExecutorSessaoWindows AjustarBrilho(int percentual);

    ResultadoExecutorSessaoWindows DefinirTempoDesligamentoVideo(int segundosTomada, int segundosBateria);

    ResultadoExecutorSessaoWindows DefinirInibicaoSuspensao(bool inibir, string? motivo);

    EstadoSessaoWindowsAtual ConsultarEstadoSessao();
}
