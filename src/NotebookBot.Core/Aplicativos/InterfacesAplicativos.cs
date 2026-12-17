using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Aplicativos;

/// <summary>
/// Abstração de ciclo de vida de processos na sessão interativa (N5.3, N5.7).
/// Nunca executa comandos livres ou fecha processos fora da allowlist.
/// </summary>
public interface IGerenciadorProcessos
{
    Task<IReadOnlyList<ProcessoAutorizadoEmExecucao>> ListarProcessosAutorizadosAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Inspeção usada SOMENTE pelo ciclo de monitoramento: consome as saídas (evidência de queda) acumuladas.
    /// Consultas (/apps, bloqueios, pré-desligamento, restauração) nunca devem consumir saídas.
    /// </summary>
    async Task<SnapshotProcessosSessao> InspecionarProcessosAutorizadosAsync(CancellationToken cancellationToken = default)
        => new(await ListarProcessosAutorizadosAsync(cancellationToken).ConfigureAwait(false), []);

    /// <summary>Consulta sem consumir saídas; informa também aplicativos cujo estado não pôde ser verificado.</summary>
    async Task<SnapshotProcessosSessao> ConsultarProcessosAutorizadosAsync(CancellationToken cancellationToken = default)
        => new(await ListarProcessosAutorizadosAsync(cancellationToken).ConfigureAwait(false), []);

    Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default);
    Task<ResultadoOperacaoAplicativo> FecharAplicativoNormalAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default);
    Task<ResultadoOperacaoAplicativo> ReiniciarAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default);
}

/// <summary>
/// Provedor local de estado de agentes e tarefas (N5.5, N5.7).
/// Deve degradar explicitamente para EstadoTarefaAgente.Desconhecido quando uma integração estiver indisponível.
/// </summary>
public interface IProvedorAgentes
{
    Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(CancellationToken cancellationToken = default);
    Task<DiagnosticoAgente> ConsultarAgenteAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default);

    /// <summary>
    /// Monta diagnósticos de agentes a partir de um snapshot de processos já coletado, evitando nova ida IPC.
    /// A implementação padrão delega para <see cref="ConsultarAgentesAsync(CancellationToken)"/> para manter compatibilidade com fakes.
    /// </summary>
    Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(
        SnapshotProcessosSessao snapshot,
        CancellationToken cancellationToken = default)
        => ConsultarAgentesAsync(cancellationToken);
}

/// <summary>
/// Provedor local de cotas via OpenUsage (N5.5).
/// </summary>
public interface IProvedorCotasOpenUsage
{
    Task<ResumoCotasOpenUsage> ConsultarCotasAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Persistência durável local do catálogo de aplicativos autorizados, favoritos, grupos e agendamentos (N5.2).
/// </summary>
public interface IRepositorioEstadoAplicativos
{
    EstadoCatalogoAplicativos? CarregarSeExistir() => CarregarOuCriarPadrao();
    EstadoCatalogoAplicativos CarregarOuCriarPadrao();
    void Salvar(EstadoCatalogoAplicativos estado);
}

/// <summary>
/// Instante de início do boot atual do Windows (restauração pós-reinício acontece uma única vez por boot).
/// </summary>
public interface IProvedorInicioSistema
{
    DateTimeOffset ObterInicioSistemaUtc();
}

/// <summary>Implementação baseada em Environment.TickCount64 (arredondada a segundos).</summary>
public sealed class ProvedorInicioSistemaPorTickCount : IProvedorInicioSistema
{
    public DateTimeOffset ObterInicioSistemaUtc()
        => ArredondarSegundos(DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64));

    public static DateTimeOffset ArredondarSegundos(DateTimeOffset valor)
        => new(valor.UtcTicks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero);
}
