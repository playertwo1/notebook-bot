using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;

namespace NotebookBot.Core.Aplicativos;

/// <summary>
/// Fachada pública que orquestra o catálogo estrito de aplicativos autorizados, favoritos, grupos,
/// políticas de inicialização/restauração, recuperação pós-falha, agendamentos individuais,
/// monitoramento de agentes/OpenUsage e bloqueios de segurança de trabalho ativo (N5.1–N5.6, D5).
/// </summary>
public sealed class GerenciadorAplicativosEAgentes : IFonteAplicativosPainel, IControladorAplicativosAgendados
{
    public static readonly TimeSpan ValidadeConfirmacaoPadrao = AvaliadorExpiracaoComandos.LimiteExpiracaoPadrao;
    public const int MaximoTentativasRecuperacao = 3;
    public static readonly TimeSpan JanelaLimiteRecuperacao = TimeSpan.FromMinutes(10);

    /// <summary>Atraso máximo tolerado após ExecutarEmUtc para executar um agendamento de aplicativo.</summary>
    public static readonly TimeSpan ToleranciaAgendamentoAtrasado = TimeSpan.FromMinutes(5);

    /// <summary>Se o app for visto em execução de novo após este prazo do pedido de fechamento, a marca voluntária expira.</summary>
    public static readonly TimeSpan ExpiracaoMarcaFechamentoVoluntario = TimeSpan.FromMinutes(2);

    /// <summary>Tolerância na comparação do instante de boot persistido com o boot atual.</summary>
    public static readonly TimeSpan ToleranciaComparacaoBoot = TimeSpan.FromMinutes(2);

    private readonly EstadoInternoAplicativosEAgentes _estado;
    private readonly CatalogoEGruposAplicativos _catalogo;
    private readonly MonitorRecuperacaoAplicativos _monitor;
    private readonly ControladorProcessosEAgentes _controlador;
    private readonly RestauradorBootEAvisoPreDesligamento _restaurador;
    private readonly AgendadorLegadoAplicativos _agendadorLegado;

    public GerenciadorAplicativosEAgentes(
        IRepositorioEstadoAplicativos repositorio,
        IGerenciadorProcessos processos,
        IProvedorAgentes provedorAgentes,
        IProvedorCotasOpenUsage provedorCotas,
        IRelogio relogio,
        IProvedorInicioSistema? provedorInicioSistema = null,
        Action<string>? registrarLogSeguro = null)
    {
        ArgumentNullException.ThrowIfNull(repositorio);
        ArgumentNullException.ThrowIfNull(processos);
        ArgumentNullException.ThrowIfNull(provedorAgentes);
        ArgumentNullException.ThrowIfNull(provedorCotas);
        ArgumentNullException.ThrowIfNull(relogio);

        var inicioSistema = provedorInicioSistema ?? new ProvedorInicioSistemaPorTickCount();
        _estado = new EstadoInternoAplicativosEAgentes(
            repositorio,
            relogio,
            registrarLogSeguro,
            mensagem => LogSeguroEmitido?.Invoke(mensagem));
        _catalogo = new CatalogoEGruposAplicativos(_estado);
        _monitor = new MonitorRecuperacaoAplicativos(_estado, processos, provedorAgentes, relogio);
        _controlador = new ControladorProcessosEAgentes(_estado, processos, provedorAgentes, provedorCotas, _monitor);
        _restaurador = new RestauradorBootEAvisoPreDesligamento(_estado, processos, provedorAgentes, inicioSistema, _monitor);
        _agendadorLegado = new AgendadorLegadoAplicativos(_estado, processos, relogio, _monitor, _controlador);
    }

    /// <summary>Log de aviso estruturado e sanitizado (rejeições de allowlist etc.).</summary>
    public event Action<string>? LogSeguroEmitido;

    /// <summary>
    /// Laço legado de agendamentos de aplicativos da N5. O serviço o desliga (N6): os agendamentos pendentes são
    /// migrados para o agendador protegido. Permanece ligado por padrão apenas para a API isolada da N5.
    /// </summary>
    public bool AgendadorLegadoAtivo
    {
        get => _agendadorLegado.AgendadorLegadoAtivo;
        set => _agendadorLegado.AgendadorLegadoAtivo = value;
    }

    /// <summary>Agendamentos legados pendentes (não executados, cancelados, em disparo ou já migrados).</summary>
    public IReadOnlyList<AgendamentoAplicativo> ListarAgendamentosLegadosPendentes()
        => _agendadorLegado.ListarAgendamentosLegadosPendentes();

    /// <summary>Marca agendamentos legados como migrados (terminais no estado antigo; nunca mais processados por ele).</summary>
    public void MarcarAgendamentosLegadosMigrados(IEnumerable<Guid> ids)
        => _agendadorLegado.MarcarAgendamentosLegadosMigrados(ids);

    public EstadoCatalogoAplicativos ObterEstadoAtual()
        => _estado.ObterEstadoAtual();

    public ResultadoOperacaoAplicativo ConfigurarCaminhoExecutavelLocal(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoExecutavel)
        => _catalogo.ConfigurarCaminhoExecutavelLocal(aplicativo, caminhoExecutavel);

    public ResultadoOperacaoAplicativo EditarFavorito(string? identificadorApp, bool favorito)
        => _catalogo.EditarFavorito(identificadorApp, favorito);

    public ResultadoOperacaoAplicativo DefinirPoliticaAplicativo(
        string? identificadorApp,
        bool? iniciarComWindows = null,
        bool? monitorarRecuperacao = null,
        bool? exigirConfirmacaoFechamento = null,
        bool? restaurarAposReinicio = null)
        => _catalogo.DefinirPoliticaAplicativo(
            identificadorApp,
            iniciarComWindows,
            monitorarRecuperacao,
            exigirConfirmacaoFechamento,
            restaurarAposReinicio);

    public ResultadoOperacaoAplicativo CriarOuAtualizarGrupo(
        string? nomeGrupo,
        IEnumerable<string> identificadoresApps,
        bool restaurarAposReinicio = false)
        => _catalogo.CriarOuAtualizarGrupo(nomeGrupo, identificadoresApps, restaurarAposReinicio);

    public ResultadoOperacaoAplicativo RemoverGrupo(string? nomeGrupo)
        => _catalogo.RemoverGrupo(nomeGrupo);

    public ResultadoOperacaoAplicativo DefinirGrupoRestauracaoPosReinicio(string? nomeGrupo)
        => _catalogo.DefinirGrupoRestauracaoPosReinicio(nomeGrupo);

    public Task<IReadOnlyList<ProcessoAutorizadoEmExecucao>> ListarProgramasAbertosAsync(
        CancellationToken cancellationToken = default)
        => _controlador.ListarProgramasAbertosAsync(cancellationToken);

    /// <summary>Consulta (sem consumir saídas) com os aplicativos cujo estado não pôde ser verificado.</summary>
    public Task<SnapshotProcessosSessao> ConsultarProgramasAsync(CancellationToken cancellationToken = default)
        => _controlador.ConsultarProgramasAsync(cancellationToken);

    public Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(
        CancellationToken cancellationToken = default)
        => _controlador.ConsultarAgentesAsync(cancellationToken);

    /// <summary>
    /// Consulta processos autorizados uma única vez (sem consumir saídas) e projeta diagnósticos de agentes desse mesmo snapshot.
    /// </summary>
    public Task<SnapshotAplicativosEAgentesPainel> ConsultarProgramasEAgentesAsync(
        CancellationToken cancellationToken = default)
        => _controlador.ConsultarProgramasEAgentesAsync(cancellationToken);

    public Task<ResumoCotasOpenUsage> ConsultarCotasOpenUsageAsync(
        CancellationToken cancellationToken = default)
        => _controlador.ConsultarCotasOpenUsageAsync(cancellationToken);

    public Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(
        string? identificadorApp,
        CancellationToken cancellationToken = default)
        => _controlador.AbrirAplicativoAsync(identificadorApp, cancellationToken);

    public Task<ResultadoOperacaoAplicativo> FecharAplicativoAsync(
        string? identificadorApp,
        bool confirmacaoRecenteValida,
        CancellationToken cancellationToken = default)
        => _controlador.FecharAplicativoAsync(identificadorApp, confirmacaoRecenteValida, cancellationToken);

    public Task<ResultadoOperacaoAplicativo> ReiniciarAplicativoAsync(
        string? identificadorApp,
        bool confirmacaoRecenteValida,
        CancellationToken cancellationToken = default)
        => _controlador.ReiniciarAplicativoAsync(identificadorApp, confirmacaoRecenteValida, cancellationToken);

    public Task<ResultadoOperacaoAplicativo> AbrirFavoritosAsync(CancellationToken cancellationToken = default)
        => _controlador.AbrirFavoritosAsync(cancellationToken);

    public Task<ResultadoOperacaoAplicativo> FecharFavoritosAsync(
        bool confirmacaoRecenteValida,
        CancellationToken cancellationToken = default)
        => _controlador.FecharFavoritosAsync(confirmacaoRecenteValida, cancellationToken);

    public Task<ResultadoOperacaoAplicativo> AbrirGrupoAsync(
        string? nomeGrupo,
        CancellationToken cancellationToken = default)
        => _controlador.AbrirGrupoAsync(nomeGrupo, cancellationToken);

    public Task<ResultadoOperacaoAplicativo> FecharGrupoAsync(
        string? nomeGrupo,
        bool confirmacaoRecenteValida,
        CancellationToken cancellationToken = default)
        => _controlador.FecharGrupoAsync(nomeGrupo, confirmacaoRecenteValida, cancellationToken);

    public (ResultadoOperacaoAplicativo Resultado, AgendamentoAplicativo? Agendamento) AgendarAplicativo(
        string? identificadorApp,
        TipoAcaoAgendamentoAplicativo tipoAcao,
        DateTimeOffset executarEmUtc)
        => _agendadorLegado.AgendarAplicativo(identificadorApp, tipoAcao, executarEmUtc);

    /// <summary>Agenda usando o relógio injetado do gerenciador (nunca o relógio do sistema diretamente).</summary>
    public (ResultadoOperacaoAplicativo Resultado, AgendamentoAplicativo? Agendamento) AgendarAplicativoEm(
        string? identificadorApp,
        TipoAcaoAgendamentoAplicativo tipoAcao,
        TimeSpan aposAgora)
        => _agendadorLegado.AgendarAplicativoEm(identificadorApp, tipoAcao, aposAgora);

    public ResultadoOperacaoAplicativo ConfirmarAgendamentoRecente(Guid agendamentoId)
        => _agendadorLegado.ConfirmarAgendamentoRecente(agendamentoId);

    public ResultadoOperacaoAplicativo CancelarAgendamento(Guid agendamentoId)
        => _agendadorLegado.CancelarAgendamento(agendamentoId);

    public Task<IReadOnlyList<AlertaMonitoramentoAplicativo>> ExecutarCicloMonitoramentoERecuperacaoAsync(
        CancellationToken cancellationToken = default)
        => _monitor.ExecutarCicloMonitoramentoERecuperacaoAsync(
            _agendadorLegado.ProcessarAgendamentosVencidosAsync,
            cancellationToken);

    /// <summary>
    /// Ao subir o serviço: agendamento deixado em "Disparando" (queda no meio da ação) não é reexecutado;
    /// vira "Interrompido" (terminal) e o dono é avisado.
    /// </summary>
    public IReadOnlyList<AlertaMonitoramentoAplicativo> MarcarAgendamentosInterrompidos()
        => _agendadorLegado.MarcarAgendamentosInterrompidos();

    /// <summary>
    /// Restaura (IniciarComWindows, RestaurarAposReinicio e grupo de restauração) somente se o boot atual do Windows ainda
    /// não foi processado. Reinício apenas do serviço (mesmo boot) não restaura nada nem altera fechamentos voluntários.
    /// Sem sessão/bandeja conectada, a restauração continua pendente e deve ser tentada de novo a cada ciclo.
    /// </summary>
    public Task<ResultadoRestauracaoBoot> RestaurarNoBootAtualAsync(CancellationToken cancellationToken = default)
        => _restaurador.RestaurarNoBootAtualAsync(cancellationToken);

    public Task<string> GerarAlertaPreDesligamentoAsync(CancellationToken cancellationToken = default)
        => _restaurador.GerarAlertaPreDesligamentoAsync(cancellationToken);

    public static bool TentarNormalizarNomeGrupo(string? nomeGrupo, out string normalizado)
        => CatalogoEGruposAplicativos.TentarNormalizarNomeGrupo(nomeGrupo, out normalizado);
}
