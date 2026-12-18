using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Ipc;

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
    bool? SuspensaoInibida = null,
    IReadOnlyList<ProcessoAutorizadoEmExecucao>? ProcessosAutorizados = null,
    IReadOnlyList<EvidenciaSaidaProcessoAutorizado>? SaidasObservadas = null,
    ResumoCotasOpenUsage? CotasOpenUsage = null,
    IReadOnlyList<AplicativoSessaoAutorizado>? AplicativosNaoVerificaveis = null,
    int? SegundosOcioso = null,
    int DownloadsParciaisRecentes = 0);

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

    ResultadoExecutorSessaoWindows AbrirAplicativoAutorizado(AplicativoSessaoAutorizado aplicativo, string? caminhoExecutavelLocal)
        => new(false, "Abertura de aplicativo autorizado não implementada neste executor.", Indisponivel: true);

    ResultadoExecutorSessaoWindows FecharAplicativoAutorizadoNormal(AplicativoSessaoAutorizado aplicativo)
        => new(false, "Fechamento normal de aplicativo autorizado não implementado neste executor.", Indisponivel: true);

    ResultadoExecutorSessaoWindows FecharAplicativoAutorizadoNormal(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoExecutavelLocal)
        => FecharAplicativoAutorizadoNormal(aplicativo);

    ResultadoExecutorSessaoWindows ReiniciarAplicativoAutorizado(AplicativoSessaoAutorizado aplicativo, string? caminhoExecutavelLocal)
        => new(false, "Reinício de aplicativo autorizado não implementado neste executor.", Indisponivel: true);

    Task<ResultadoExecutorSessaoWindows> ReiniciarAplicativoAutorizadoAsync(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoExecutavelLocal,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ReiniciarAplicativoAutorizado(aplicativo, caminhoExecutavelLocal));
    }

    ResultadoExecutorSessaoWindows ListarProcessosAutorizados()
        => new(false, "Listagem de processos autorizados na sessão não implementada neste executor.", Indisponivel: true);

    ResultadoExecutorSessaoWindows ListarProcessosAutorizados(
        IReadOnlyDictionary<AplicativoSessaoAutorizado, string?> caminhosExecutaveisLocais)
        => ListarProcessosAutorizados();

    ResultadoExecutorSessaoWindows ConsultarCotasOpenUsage()
        => new(false, "Consulta de cotas OpenUsage não implementada neste executor.", Indisponivel: true);

    Task<ResultadoExecutorSessaoWindows> ConsultarCotasOpenUsageAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ConsultarCotasOpenUsage());
    }

    /// <summary>
    /// Ociosidade (GetLastInputInfo) e contagem de downloads parciais na pasta Downloads.
    /// A resposta nunca inclui nomes de arquivo.
    /// </summary>
    ResultadoExecutorSessaoWindows ConsultarAtividadeSessao()
        => new(false, "Consulta de atividade da sessão não implementada neste executor.", Indisponivel: true);
}
