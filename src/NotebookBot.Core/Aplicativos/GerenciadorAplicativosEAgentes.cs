using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;

namespace NotebookBot.Core.Aplicativos;

/// <summary>
/// Orquestra o catálogo estrito de aplicativos autorizados, favoritos, grupos,
/// políticas de inicialização/restauração, recuperação pós-falha, agendamentos individuais,
/// monitoramento de agentes/OpenUsage e bloqueios de segurança de trabalho ativo (N5.1–N5.6, D5).
/// </summary>
public sealed class GerenciadorAplicativosEAgentes : IFonteAplicativosPainel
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

    private readonly IRepositorioEstadoAplicativos _repositorio;
    private readonly IGerenciadorProcessos _processos;
    private readonly IProvedorAgentes _provedorAgentes;
    private readonly IProvedorCotasOpenUsage _provedorCotas;
    private readonly IRelogio _relogio;
    private readonly IProvedorInicioSistema _provedorInicioSistema;
    private readonly object _trava = new();
    private readonly SemaphoreSlim _travaRestauracao = new(1, 1);
    private readonly Action<string>? _registrarLogSeguro;
    private bool _sessaoIndisponivelAlertada;
    private readonly Dictionary<Guid, string> _falhasTransitoriasAgendamento = [];

    private readonly HashSet<AplicativoSessaoAutorizado> _observadosEmExecucao = [];
    private readonly HashSet<AplicativoSessaoAutorizado> _alertasSemRespostaEmitidos = [];
    private readonly HashSet<AplicativoSessaoAutorizado> _alertasIntervencaoEmitidos = [];

    public GerenciadorAplicativosEAgentes(
        IRepositorioEstadoAplicativos repositorio,
        IGerenciadorProcessos processos,
        IProvedorAgentes provedorAgentes,
        IProvedorCotasOpenUsage provedorCotas,
        IRelogio relogio,
        IProvedorInicioSistema? provedorInicioSistema = null,
        Action<string>? registrarLogSeguro = null)
    {
        _registrarLogSeguro = registrarLogSeguro;
        _repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        _processos = processos ?? throw new ArgumentNullException(nameof(processos));
        _provedorAgentes = provedorAgentes ?? throw new ArgumentNullException(nameof(provedorAgentes));
        _provedorCotas = provedorCotas ?? throw new ArgumentNullException(nameof(provedorCotas));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _provedorInicioSistema = provedorInicioSistema ?? new ProvedorInicioSistemaPorTickCount();
    }

    /// <summary>Log de aviso estruturado e sanitizado (rejeições de allowlist etc.).</summary>
    public event Action<string>? LogSeguroEmitido;

    /// <summary>
    /// Laço legado de agendamentos de aplicativos da N5. O serviço o desliga (N6): os agendamentos pendentes são
    /// migrados para o agendador protegido. Permanece ligado por padrão apenas para a API isolada da N5.
    /// </summary>
    public bool AgendadorLegadoAtivo { get; set; } = true;

    /// <summary>Agendamentos legados pendentes (não executados, cancelados, em disparo ou já migrados).</summary>
    public IReadOnlyList<AgendamentoAplicativo> ListarAgendamentosLegadosPendentes()
        => ObterEstadoAtual().Agendamentos
            .Where(a => !a.Executado && !a.Cancelado && !a.Disparando && !a.Migrado)
            .ToArray();

    /// <summary>Marca agendamentos legados como migrados (terminais no estado antigo; nunca mais processados por ele).</summary>
    public void MarcarAgendamentosLegadosMigrados(IEnumerable<Guid> ids)
    {
        var alvo = ids.ToHashSet();
        if (alvo.Count == 0)
        {
            return;
        }

        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            _repositorio.Salvar(estado with
            {
                Agendamentos = estado.Agendamentos
                    .Select(a => alvo.Contains(a.Id)
                        ? a with { Migrado = true, UltimoAvisoPtBr = "Migrado para o agendador protegido (N6)." }
                        : a)
                    .ToArray(),
                AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
            });
        }
    }

    public EstadoCatalogoAplicativos ObterEstadoAtual()
    {
        lock (_trava)
        {
            return _repositorio.CarregarOuCriarPadrao();
        }
    }

    public ResultadoOperacaoAplicativo ConfigurarCaminhoExecutavelLocal(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoExecutavel)
    {
        if (aplicativo == AplicativoSessaoAutorizado.Nenhum || !Enum.IsDefined(aplicativo))
        {
            RegistrarRejeicaoForaDaAllowlist("configurar_caminho", aplicativo.ToString());
            return ResultadoOperacaoAplicativo.Falha("Aplicativo fora da lista previamente autorizada.", bloqueadoPorSeguranca: true);
        }

        string? caminhoValidado = null;
        if (!string.IsNullOrWhiteSpace(caminhoExecutavel))
        {
            var validacao = ValidadorExecutavelAutorizado.ValidarParaConfiguracao(aplicativo, caminhoExecutavel);
            if (!validacao.Valido || validacao.CaminhoCanonico is null)
            {
                return ResultadoOperacaoAplicativo.Falha(validacao.MensagemErroPtBr, bloqueadoPorSeguranca: true);
            }

            caminhoValidado = validacao.CaminhoCanonico;
        }

        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var atualizados = estado.Aplicativos
                .Select(a => a.Aplicativo == aplicativo
                    ? a with { CaminhoExecutavelLocal = caminhoValidado }
                    : a)
                .ToArray();

            _repositorio.Salvar(estado with
            {
                Aplicativos = atualizados,
                AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
            });
        }

        return ResultadoOperacaoAplicativo.Ok(
            caminhoValidado is null
                ? $"Caminho local removido para '{CatalogoAplicativosAutorizados.ObterNomeExibicao(aplicativo)}'."
                : $"Caminho local atualizado para '{CatalogoAplicativosAutorizados.ObterNomeExibicao(aplicativo)}'.",
            [aplicativo]);
    }

    public ResultadoOperacaoAplicativo EditarFavorito(string? identificadorApp, bool favorito)
    {
        if (!CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(identificadorApp, out var app))
        {
            RegistrarRejeicaoForaDaAllowlist("editar_favorito", identificadorApp);
            return ResultadoOperacaoAplicativo.Falha(
                "Aplicativo não autorizado ou não reconhecido. Somente os aplicativos previamente autorizados podem ser editados.",
                bloqueadoPorSeguranca: true);
        }

        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var atualizados = estado.Aplicativos
                .Select(a => a.Aplicativo == app ? a with { Favorito = favorito } : a)
                .ToArray();

            _repositorio.Salvar(estado with
            {
                Aplicativos = atualizados,
                AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
            });
        }

        var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(app);
        return ResultadoOperacaoAplicativo.Ok(
            favorito
                ? $"'{nome}' adicionado aos favoritos."
                : $"'{nome}' removido dos favoritos.",
            [app]);
    }

    public ResultadoOperacaoAplicativo DefinirPoliticaAplicativo(
        string? identificadorApp,
        bool? iniciarComWindows = null,
        bool? monitorarRecuperacao = null,
        bool? exigirConfirmacaoFechamento = null,
        bool? restaurarAposReinicio = null)
    {
        if (!CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(identificadorApp, out var app))
        {
            RegistrarRejeicaoForaDaAllowlist("definir_politica", identificadorApp);
            return ResultadoOperacaoAplicativo.Falha(
                "Aplicativo não autorizado ou não reconhecido.",
                bloqueadoPorSeguranca: true);
        }

        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var atualizados = estado.Aplicativos
                .Select(a => a.Aplicativo == app
                    ? a with
                    {
                        IniciarComWindows = iniciarComWindows ?? a.IniciarComWindows,
                        MonitorarRecuperacao = monitorarRecuperacao ?? a.MonitorarRecuperacao,
                        ExigirConfirmacaoFechamento = exigirConfirmacaoFechamento ?? a.ExigirConfirmacaoFechamento,
                        RestaurarAposReinicio = restaurarAposReinicio ?? a.RestaurarAposReinicio
                    }
                    : a)
                .ToArray();

            _repositorio.Salvar(estado with
            {
                Aplicativos = atualizados,
                AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
            });
        }

        return ResultadoOperacaoAplicativo.Ok(
            $"Política atualizada para '{CatalogoAplicativosAutorizados.ObterNomeExibicao(app)}'.",
            [app]);
    }

    public ResultadoOperacaoAplicativo CriarOuAtualizarGrupo(
        string? nomeGrupo,
        IEnumerable<string> identificadoresApps,
        bool restaurarAposReinicio = false)
    {
        if (!TentarNormalizarNomeGrupo(nomeGrupo, out var grupoNormalizado))
        {
            return ResultadoOperacaoAplicativo.Falha(
                "Nome de grupo inválido. Use apenas letras, números, '-' ou '_' (máximo 18 caracteres).",
                bloqueadoPorSeguranca: true);
        }

        var resolvidos = new List<AplicativoSessaoAutorizado>();
        foreach (var item in identificadoresApps ?? [])
        {
            if (!CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(item, out var app))
            {
                RegistrarRejeicaoForaDaAllowlist("criar_grupo", item);
                return ResultadoOperacaoAplicativo.Falha(
                    $"Aplicativo '{item}' não pertence à lista previamente autorizada.",
                    bloqueadoPorSeguranca: true);
            }

            if (!resolvidos.Contains(app))
            {
                resolvidos.Add(app);
            }
        }

        if (resolvidos.Count == 0)
        {
            return ResultadoOperacaoAplicativo.Falha("Informe ao menos um aplicativo autorizado para o grupo.");
        }

        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var grupos = estado.Grupos
                .Where(g => !string.Equals(g.Nome, grupoNormalizado, StringComparison.OrdinalIgnoreCase))
                .Append(new GrupoAplicativos(grupoNormalizado, resolvidos, restaurarAposReinicio))
                .ToArray();

            var grupoRestauracao = restaurarAposReinicio
                ? grupoNormalizado
                : estado.GrupoRestauracaoPosReinicio;

            _repositorio.Salvar(estado with
            {
                Grupos = grupos,
                GrupoRestauracaoPosReinicio = grupoRestauracao,
                RestauracaoPosReinicioPendente = restaurarAposReinicio || estado.RestauracaoPosReinicioPendente,
                AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
            });
        }

        var nomes = string.Join(", ", resolvidos.Select(CatalogoAplicativosAutorizados.ObterNomeExibicao));
        return ResultadoOperacaoAplicativo.Ok(
            $"Grupo '{grupoNormalizado}' salvo com: {nomes}.",
            resolvidos);
    }

    public ResultadoOperacaoAplicativo RemoverGrupo(string? nomeGrupo)
    {
        if (!TentarNormalizarNomeGrupo(nomeGrupo, out var grupoNormalizado))
        {
            return ResultadoOperacaoAplicativo.Falha("Nome de grupo inválido.");
        }

        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var restantes = estado.Grupos
                .Where(g => !string.Equals(g.Nome, grupoNormalizado, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            if (restantes.Length == estado.Grupos.Count)
            {
                return ResultadoOperacaoAplicativo.Falha($"Grupo '{grupoNormalizado}' não encontrado.");
            }

            var grupoRestauracao = string.Equals(estado.GrupoRestauracaoPosReinicio, grupoNormalizado, StringComparison.OrdinalIgnoreCase)
                ? null
                : estado.GrupoRestauracaoPosReinicio;

            _repositorio.Salvar(estado with
            {
                Grupos = restantes,
                GrupoRestauracaoPosReinicio = grupoRestauracao,
                AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
            });
        }

        return ResultadoOperacaoAplicativo.Ok($"Grupo '{grupoNormalizado}' removido.");
    }

    public ResultadoOperacaoAplicativo DefinirGrupoRestauracaoPosReinicio(string? nomeGrupo)
    {
        if (string.IsNullOrWhiteSpace(nomeGrupo))
        {
            lock (_trava)
            {
                var estado = _repositorio.CarregarOuCriarPadrao();
                _repositorio.Salvar(estado with
                {
                    GrupoRestauracaoPosReinicio = null,
                    RestauracaoPosReinicioPendente = false,
                    AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
                });
            }

            return ResultadoOperacaoAplicativo.Ok("Restauração automática de grupo pós-reinício desativada.");
        }

        if (!TentarNormalizarNomeGrupo(nomeGrupo, out var grupoNormalizado))
        {
            return ResultadoOperacaoAplicativo.Falha("Nome de grupo inválido.");
        }

        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var grupo = estado.Grupos.FirstOrDefault(g => string.Equals(g.Nome, grupoNormalizado, StringComparison.OrdinalIgnoreCase));
            if (grupo is null)
            {
                return ResultadoOperacaoAplicativo.Falha($"Grupo '{grupoNormalizado}' não encontrado.");
            }

            var gruposAtualizados = estado.Grupos
                .Select(g => string.Equals(g.Nome, grupoNormalizado, StringComparison.OrdinalIgnoreCase)
                    ? g with { RestaurarAposReinicio = true }
                    : g with { RestaurarAposReinicio = false })
                .ToArray();

            _repositorio.Salvar(estado with
            {
                Grupos = gruposAtualizados,
                GrupoRestauracaoPosReinicio = grupoNormalizado,
                RestauracaoPosReinicioPendente = true,
                AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
            });
        }

        return ResultadoOperacaoAplicativo.Ok(
            $"Grupo '{grupoNormalizado}' configurado para restauração após reiniciar o Windows.");
    }

    public Task<IReadOnlyList<ProcessoAutorizadoEmExecucao>> ListarProgramasAbertosAsync(
        CancellationToken cancellationToken = default)
        => _processos.ListarProcessosAutorizadosAsync(cancellationToken);

    /// <summary>Consulta (sem consumir saídas) com os aplicativos cujo estado não pôde ser verificado.</summary>
    public Task<SnapshotProcessosSessao> ConsultarProgramasAsync(CancellationToken cancellationToken = default)
        => _processos.ConsultarProcessosAutorizadosAsync(cancellationToken);

    public Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(
        CancellationToken cancellationToken = default)
        => _provedorAgentes.ConsultarAgentesAsync(cancellationToken);

    /// <summary>
    /// Consulta processos autorizados uma única vez (sem consumir saídas) e projeta diagnósticos de agentes desse mesmo snapshot.
    /// </summary>
    public async Task<SnapshotAplicativosEAgentesPainel> ConsultarProgramasEAgentesAsync(
        CancellationToken cancellationToken = default)
    {
        var snapshot = await _processos.ConsultarProcessosAutorizadosAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<DiagnosticoAgente>? agentes = null;
        try
        {
            agentes = await _provedorAgentes.ConsultarAgentesAsync(snapshot, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Isola falha do provedor de agentes para preservar o estado real dos aplicativos.
        }

        return new SnapshotAplicativosEAgentesPainel(snapshot, agentes);
    }

    public Task<ResumoCotasOpenUsage> ConsultarCotasOpenUsageAsync(
        CancellationToken cancellationToken = default)
        => _provedorCotas.ConsultarCotasAsync(cancellationToken);

    public async Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(
        string? identificadorApp,
        CancellationToken cancellationToken = default)
    {
        if (!CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(identificadorApp, out var app))
        {
            RegistrarRejeicaoForaDaAllowlist("abrir", identificadorApp);
            return ResultadoOperacaoAplicativo.Falha(
                "Tentativa rejeitada: aplicativo fora da lista previamente autorizada.",
                bloqueadoPorSeguranca: true);
        }

        RemoverFechamentoVoluntario(app);
        ResetarTentativasRecuperacao(app);
        return await _processos.AbrirAplicativoAsync(app, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ResultadoOperacaoAplicativo> FecharAplicativoAsync(
        string? identificadorApp,
        bool confirmacaoRecenteValida,
        CancellationToken cancellationToken = default)
    {
        if (!CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(identificadorApp, out var app))
        {
            RegistrarRejeicaoForaDaAllowlist("fechar", identificadorApp);
            return ResultadoOperacaoAplicativo.Falha(
                "Tentativa rejeitada: aplicativo fora da lista previamente autorizada.",
                bloqueadoPorSeguranca: true);
        }

        return await FecharAplicativoTipadoAsync(app, confirmacaoRecenteValida, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ResultadoOperacaoAplicativo> ReiniciarAplicativoAsync(
        string? identificadorApp,
        bool confirmacaoRecenteValida,
        CancellationToken cancellationToken = default)
    {
        if (!CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(identificadorApp, out var app))
        {
            RegistrarRejeicaoForaDaAllowlist("reiniciar", identificadorApp);
            return ResultadoOperacaoAplicativo.Falha(
                "Tentativa rejeitada: aplicativo fora da lista previamente autorizada.",
                bloqueadoPorSeguranca: true);
        }

        var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(app);
        var config = ObterConfiguracao(app);
        if ((config?.ExigirConfirmacaoFechamento ?? true) && !confirmacaoRecenteValida)
        {
            var slug = CatalogoAplicativosAutorizados.ObterDefinicao(app)!.Slug;
            return ResultadoOperacaoAplicativo.Falha(
                $"Confirmação recente necessária para reiniciar '{nome}'. O aplicativo foi mantido aberto.",
                requerConfirmacao: true,
                acaoConfirmacao: $"reiniciar_app_{slug}");
        }

        var bloqueio = await VerificarBloqueioTrabalhoAtivoAsync(app, false, cancellationToken).ConfigureAwait(false);
        if (bloqueio is not null)
        {
            return bloqueio;
        }

        RemoverFechamentoVoluntario(app);
        ResetarTentativasRecuperacao(app);
        return await _processos.ReiniciarAplicativoAsync(app, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ResultadoOperacaoAplicativo> AbrirFavoritosAsync(CancellationToken cancellationToken = default)
    {
        var favoritos = ObterEstadoAtual().Aplicativos
            .Where(a => a.Favorito)
            .Select(a => a.Aplicativo)
            .ToArray();

        if (favoritos.Length == 0)
        {
            return ResultadoOperacaoAplicativo.Falha("Nenhum aplicativo favorito configurado.");
        }

        return await AbrirListaAplicativosAsync(favoritos, "favoritos", cancellationToken).ConfigureAwait(false);
    }

    public async Task<ResultadoOperacaoAplicativo> FecharFavoritosAsync(
        bool confirmacaoRecenteValida,
        CancellationToken cancellationToken = default)
    {
        var favoritos = ObterEstadoAtual().Aplicativos
            .Where(a => a.Favorito)
            .Select(a => a.Aplicativo)
            .ToArray();

        if (favoritos.Length == 0)
        {
            return ResultadoOperacaoAplicativo.Falha("Nenhum aplicativo favorito configurado.");
        }

        if (!confirmacaoRecenteValida)
        {
            return ResultadoOperacaoAplicativo.Falha(
                "Confirmação recente necessária para fechar todos os favoritos. Os aplicativos foram mantidos abertos.",
                requerConfirmacao: true,
                acaoConfirmacao: "fechar_favoritos");
        }

        return await FecharListaAplicativosAsync(favoritos, "favoritos", cancellationToken).ConfigureAwait(false);
    }

    public async Task<ResultadoOperacaoAplicativo> AbrirGrupoAsync(
        string? nomeGrupo,
        CancellationToken cancellationToken = default)
    {
        if (!TentarNormalizarNomeGrupo(nomeGrupo, out var grupoNormalizado))
        {
            return ResultadoOperacaoAplicativo.Falha("Nome de grupo inválido.");
        }

        var grupo = ObterEstadoAtual().Grupos
            .FirstOrDefault(g => string.Equals(g.Nome, grupoNormalizado, StringComparison.OrdinalIgnoreCase));

        if (grupo is null)
        {
            return ResultadoOperacaoAplicativo.Falha($"Grupo '{grupoNormalizado}' não encontrado.");
        }

        return await AbrirListaAplicativosAsync(grupo.Aplicativos, $"grupo '{grupoNormalizado}'", cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<ResultadoOperacaoAplicativo> FecharGrupoAsync(
        string? nomeGrupo,
        bool confirmacaoRecenteValida,
        CancellationToken cancellationToken = default)
    {
        if (!TentarNormalizarNomeGrupo(nomeGrupo, out var grupoNormalizado))
        {
            return ResultadoOperacaoAplicativo.Falha("Nome de grupo inválido.");
        }

        var grupo = ObterEstadoAtual().Grupos
            .FirstOrDefault(g => string.Equals(g.Nome, grupoNormalizado, StringComparison.OrdinalIgnoreCase));

        if (grupo is null)
        {
            return ResultadoOperacaoAplicativo.Falha($"Grupo '{grupoNormalizado}' não encontrado.");
        }

        if (!confirmacaoRecenteValida)
        {
            return ResultadoOperacaoAplicativo.Falha(
                $"Confirmação recente necessária para fechar o grupo '{grupoNormalizado}'. Os aplicativos foram mantidos abertos.",
                requerConfirmacao: true,
                acaoConfirmacao: $"fechar_grupo_{grupoNormalizado}");
        }

        return await FecharListaAplicativosAsync(grupo.Aplicativos, $"grupo '{grupoNormalizado}'", cancellationToken)
            .ConfigureAwait(false);
    }

    public (ResultadoOperacaoAplicativo Resultado, AgendamentoAplicativo? Agendamento) AgendarAplicativo(
        string? identificadorApp,
        TipoAcaoAgendamentoAplicativo tipoAcao,
        DateTimeOffset executarEmUtc)
    {
        if (!CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(identificadorApp, out var app))
        {
            RegistrarRejeicaoForaDaAllowlist("agendar", identificadorApp);
            return (ResultadoOperacaoAplicativo.Falha(
                "Aplicativo não autorizado para agendamento.",
                bloqueadoPorSeguranca: true), null);
        }

        var agora = _relogio.AgoraUtc.ToUniversalTime();
        var alvoUtc = executarEmUtc.ToUniversalTime();
        if (alvoUtc <= agora)
        {
            return (ResultadoOperacaoAplicativo.Falha("O horário agendado deve estar no futuro."), null);
        }

        var agendamento = new AgendamentoAplicativo(
            Id: Guid.NewGuid(),
            Aplicativo: app,
            TipoAcao: tipoAcao,
            ExecutarEmUtc: alvoUtc,
            ExigeConfirmacaoRecente: tipoAcao == TipoAcaoAgendamentoAplicativo.Fechar,
            ConfirmadoEmUtc: null,
            Executado: false,
            Cancelado: false);

        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var lista = estado.Agendamentos.Append(agendamento).ToArray();
            _repositorio.Salvar(estado with
            {
                Agendamentos = lista,
                AtualizadoEmUtc = agora
            });
        }

        var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(app);
        var acaoTexto = tipoAcao == TipoAcaoAgendamentoAplicativo.Abrir ? "abertura" : "fechamento";
        return (ResultadoOperacaoAplicativo.Ok(
            $"Agendamento de {acaoTexto} para '{nome}' criado ({alvoUtc:HH:mm:ss} UTC, id {agendamento.Id.ToString("N")[..8]}).",
            [app]), agendamento);
    }

    /// <summary>Agenda usando o relógio injetado do gerenciador (nunca o relógio do sistema diretamente).</summary>
    public (ResultadoOperacaoAplicativo Resultado, AgendamentoAplicativo? Agendamento) AgendarAplicativoEm(
        string? identificadorApp,
        TipoAcaoAgendamentoAplicativo tipoAcao,
        TimeSpan aposAgora)
        => AgendarAplicativo(identificadorApp, tipoAcao, _relogio.AgoraUtc.ToUniversalTime().Add(aposAgora));

    public ResultadoOperacaoAplicativo ConfirmarAgendamentoRecente(Guid agendamentoId)
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var alvo = estado.Agendamentos.FirstOrDefault(a => a.Id == agendamentoId && !a.Cancelado && !a.Executado);
            if (alvo is null)
            {
                return ResultadoOperacaoAplicativo.Falha("Agendamento pendente não encontrado.");
            }

            var atualizados = estado.Agendamentos
                .Select(a => a.Id == agendamentoId ? a with { ConfirmadoEmUtc = agora } : a)
                .ToArray();

            _repositorio.Salvar(estado with
            {
                Agendamentos = atualizados,
                AtualizadoEmUtc = agora
            });

            return ResultadoOperacaoAplicativo.Ok(
                $"Confirmação recente registrada para o agendamento de '{CatalogoAplicativosAutorizados.ObterNomeExibicao(alvo.Aplicativo)}' (válida por {ValidadeConfirmacaoPadrao.TotalSeconds:0}s).",
                [alvo.Aplicativo]);
        }
    }

    public ResultadoOperacaoAplicativo CancelarAgendamento(Guid agendamentoId)
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var alvo = estado.Agendamentos.FirstOrDefault(a => a.Id == agendamentoId && !a.Cancelado && !a.Executado);
            if (alvo is null)
            {
                return ResultadoOperacaoAplicativo.Falha("Agendamento pendente não encontrado.");
            }

            var atualizados = estado.Agendamentos
                .Select(a => a.Id == agendamentoId ? a with { Cancelado = true } : a)
                .ToArray();

            _repositorio.Salvar(estado with
            {
                Agendamentos = atualizados,
                AtualizadoEmUtc = agora
            });

            return ResultadoOperacaoAplicativo.Ok("Agendamento de aplicativo cancelado.");
        }
    }

    public async Task<IReadOnlyList<AlertaMonitoramentoAplicativo>> ExecutarCicloMonitoramentoERecuperacaoAsync(
        CancellationToken cancellationToken = default)
    {
        var alertas = new List<AlertaMonitoramentoAplicativo>();
        var agora = _relogio.AgoraUtc.ToUniversalTime();

        // Somente este ciclo consome as saídas (evidência de queda); consultas usam ConsultarProcessosAutorizadosAsync.
        SnapshotProcessosSessao? snapshotProcessos = null;
        try
        {
            snapshotProcessos = await _processos.InspecionarProcessosAutorizadosAsync(cancellationToken).ConfigureAwait(false);
            lock (_trava)
            {
                _sessaoIndisponivelAlertada = false;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Um aviso por transição disponível -> indisponível; reseta quando a sessão volta.
            bool emitirSessaoIndisponivel;
            lock (_trava)
            {
                emitirSessaoIndisponivel = !_sessaoIndisponivelAlertada;
                _sessaoIndisponivelAlertada = true;
            }

            if (emitirSessaoIndisponivel)
            {
                alertas.Add(new AlertaMonitoramentoAplicativo(
                    AplicativoSessaoAutorizado.Nenhum,
                    "sessao_indisponivel",
                    $"Não foi possível inspecionar processos da sessão interativa: {ex.Message}",
                    agora));
            }
        }

        if (snapshotProcessos is not null)
        {
            var emExecucao = snapshotProcessos.EmExecucao;
            var saidasPorApp = snapshotProcessos.SaidasObservadas
                .GroupBy(s => s.Aplicativo)
                .ToDictionary(g => g.Key, g => g.ToArray());

            var appsAbertos = emExecucao.Select(p => p.Aplicativo).ToHashSet();

            // 1. Detectar aplicativos travados/sem resposta e atualizar observação de execução.
            foreach (var processo in emExecucao)
            {
                var temQuedaAtual = saidasPorApp.TryGetValue(processo.Aplicativo, out var saidasAtuais)
                    && saidasAtuais.Any(s => s.Causa == CausaSaidaProcessoAutorizado.QuedaInesperada);
                AtualizarObservacaoDeProcessoEmExecucao(processo.Aplicativo, temQuedaAtual, agora);

                if (!processo.Respondendo)
                {
                    bool emitir;
                    lock (_trava)
                    {
                        emitir = _alertasSemRespostaEmitidos.Add(processo.Aplicativo);
                    }

                    if (emitir)
                    {
                        var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(processo.Aplicativo);
                        alertas.Add(new AlertaMonitoramentoAplicativo(
                            processo.Aplicativo,
                            "app_sem_resposta",
                            $"Aplicativo '{nome}' está sem resposta na sessão do usuário.",
                            agora));
                    }
                }
                else
                {
                    lock (_trava)
                    {
                        _alertasSemRespostaEmitidos.Remove(processo.Aplicativo);
                    }
                }
            }

            // 2. Recuperação automática pós-queda inesperada:
            // NUNCA reabrir em falha de IPC, fechamento voluntário remoto/local ou causa desconhecida.
            // Exige evidência positiva de queda (QuedaInesperada) e limita tentativas consecutivas (persistidas).
            var estado = ObterEstadoAtual();
            foreach (var config in estado.Aplicativos.Where(a => a.MonitorarRecuperacao))
            {
                if (appsAbertos.Contains(config.Aplicativo))
                {
                    continue;
                }

                saidasPorApp.TryGetValue(config.Aplicativo, out var saidasApp);
                var temEvidenciaQueda = saidasApp is not null
                    && saidasApp.Any(s => s.Causa == CausaSaidaProcessoAutorizado.QuedaInesperada);

                bool estavaObservado;
                lock (_trava)
                {
                    estavaObservado = _observadosEmExecucao.Contains(config.Aplicativo);
                }

                if (!estavaObservado && !temEvidenciaQueda)
                {
                    continue;
                }

                if (estado.FechamentosVoluntariosRecentes.Contains(config.Aplicativo))
                {
                    lock (_trava)
                    {
                        _observadosEmExecucao.Remove(config.Aplicativo);
                    }
                    continue;
                }

                if (!temEvidenciaQueda)
                {
                    // Desaparecimento por fechamento local normal ou causa desconhecida: não reabrir.
                    lock (_trava)
                    {
                        _observadosEmExecucao.Remove(config.Aplicativo);
                    }
                    continue;
                }

                bool limiteExcedido = false;
                bool emitirAlertaLimite = false;
                int tentativaAtual = 0;

                lock (_trava)
                {
                    var estadoPersistido = _repositorio.CarregarOuCriarPadrao();
                    var recAtual = (estadoPersistido.RegistrosRecuperacao ?? [])
                            .FirstOrDefault(r => r.Aplicativo == config.Aplicativo)
                        ?? new RegistroRecuperacaoAplicativo(config.Aplicativo, 0, agora, false);

                    if ((agora - recAtual.UltimaTentativaUtc) >= JanelaLimiteRecuperacao)
                    {
                        recAtual = new RegistroRecuperacaoAplicativo(config.Aplicativo, 0, agora, false);
                    }

                    if (recAtual.Tentativas >= MaximoTentativasRecuperacao)
                    {
                        limiteExcedido = true;
                        _observadosEmExecucao.Remove(config.Aplicativo);
                        if (!recAtual.LimiteAlertado)
                        {
                            emitirAlertaLimite = true;
                            SalvarRegistroRecuperacao(estadoPersistido, recAtual with { LimiteAlertado = true }, agora);
                        }
                    }
                    else
                    {
                        tentativaAtual = recAtual.Tentativas + 1;
                        SalvarRegistroRecuperacao(
                            estadoPersistido,
                            new RegistroRecuperacaoAplicativo(config.Aplicativo, tentativaAtual, agora, false),
                            agora);
                    }
                }

                var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(config.Aplicativo);
                if (limiteExcedido)
                {
                    if (emitirAlertaLimite)
                    {
                        alertas.Add(new AlertaMonitoramentoAplicativo(
                            config.Aplicativo,
                            "app_recuperacao_limite_atingido",
                            $"Aplicativo monitorado '{nome}' atingiu o limite de {MaximoTentativasRecuperacao} tentativas de recuperação automática e não será reaberto automaticamente.",
                            agora));
                    }

                    continue;
                }

                var resultadoReabertura = await _processos.AbrirAplicativoAsync(config.Aplicativo, cancellationToken).ConfigureAwait(false);
                if (resultadoReabertura.Sucesso)
                {
                    alertas.Add(new AlertaMonitoramentoAplicativo(
                        config.Aplicativo,
                        "app_recuperado",
                        $"Aplicativo monitorado '{nome}' encerrou por falha inesperada e foi reaberto (tentativa {tentativaAtual}/{MaximoTentativasRecuperacao}).",
                        agora));
                }
                else
                {
                    lock (_trava)
                    {
                        _observadosEmExecucao.Remove(config.Aplicativo);
                    }

                    alertas.Add(new AlertaMonitoramentoAplicativo(
                        config.Aplicativo,
                        "app_recuperacao_falhou",
                        $"Aplicativo monitorado '{nome}' caiu inesperadamente, mas a reabertura falhou (tentativa {tentativaAtual}/{MaximoTentativasRecuperacao}): {resultadoReabertura.MensagemPtBr}",
                        agora));
                }
            }
        }

        // 3. Monitoramento de agentes (aguardando intervenção, sem resposta ou erro).
        IReadOnlyList<DiagnosticoAgente> agentes;
        try
        {
            agentes = await _provedorAgentes.ConsultarAgentesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            agentes = [];
            alertas.Add(new AlertaMonitoramentoAplicativo(
                AplicativoSessaoAutorizado.Nenhum,
                "agentes_indisponivel",
                $"Integração de agentes indisponível no momento: {ex.Message}",
                agora));
        }

        foreach (var agente in agentes)
        {
            if (agente.EstadoTarefa is EstadoTarefaAgente.AguardandoIntervencao or EstadoTarefaAgente.SemResposta or EstadoTarefaAgente.Erro)
            {
                bool emitir;
                lock (_trava)
                {
                    emitir = _alertasIntervencaoEmitidos.Add(agente.Aplicativo);
                }

                if (emitir)
                {
                    var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(agente.Aplicativo);
                    alertas.Add(new AlertaMonitoramentoAplicativo(
                        agente.Aplicativo,
                        $"agente_{agente.EstadoTarefa.ToString().ToLowerInvariant()}",
                        $"Atenção no agente '{nome}' ({agente.EstadoTarefa}): {agente.DetalhesPtBr}",
                        agora));
                }
            }
            else
            {
                lock (_trava)
                {
                    _alertasIntervencaoEmitidos.Remove(agente.Aplicativo);
                }
            }
        }

        // 4. Avaliação de agendamentos individuais vencidos.
        await ProcessarAgendamentosVencidosAsync(alertas, agora, cancellationToken).ConfigureAwait(false);

        return alertas;
    }

    private async Task ProcessarAgendamentosVencidosAsync(
        List<AlertaMonitoramentoAplicativo> alertas,
        DateTimeOffset agora,
        CancellationToken cancellationToken)
    {
        if (!AgendadorLegadoAtivo)
        {
            return; // N6: o agendador protegido é o único agendador de aplicativos ativo.
        }

        var agendamentosVencidos = ObterEstadoAtual().Agendamentos
            .Where(a => !a.Executado && !a.Cancelado && !a.Disparando && !a.Migrado && a.ExecutarEmUtc <= agora)
            .ToArray();

        foreach (var agendamento in agendamentosVencidos)
        {
            var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(agendamento.Aplicativo);
            var tipoTexto = agendamento.TipoAcao == TipoAcaoAgendamentoAplicativo.Abrir ? "abertura" : "fechamento";
            var atraso = agora - agendamento.ExecutarEmUtc;

            // Fora da tolerância: nunca executa (nem em bloco após longa indisponibilidade); avisa uma única vez.
            if (atraso > ToleranciaAgendamentoAtrasado)
            {
                string? ultimaFalha;
                lock (_trava)
                {
                    _falhasTransitoriasAgendamento.Remove(agendamento.Id, out ultimaFalha);
                }

                var sufixoFalha = string.IsNullOrWhiteSpace(ultimaFalha) ? string.Empty : $" Última falha: {ultimaFalha}";
                var avisoAtraso =
                    $"Agendamento de {tipoTexto} de '{nome}' NÃO executado por atraso ({atraso.TotalMinutes:0} min; tolerância de {ToleranciaAgendamentoAtrasado.TotalMinutes:0} min). O aplicativo foi mantido como estava.{sufixoFalha}";
                MarcarAgendamentoProcessado(agendamento.Id, avisoAtraso, naoExecutadoPorAtraso: true);
                alertas.Add(new AlertaMonitoramentoAplicativo(
                    agendamento.Aplicativo,
                    "agendamento_nao_executado_atrasado",
                    avisoAtraso,
                    agora));
                continue;
            }

            if (agendamento.TipoAcao == TipoAcaoAgendamentoAplicativo.Abrir)
            {
                RemoverFechamentoVoluntario(agendamento.Aplicativo);
                ResetarTentativasRecuperacao(agendamento.Aplicativo);
                // Persiste "Disparando" ANTES da ação: se o serviço cair no meio, o agendamento não é reexecutado.
                DefinirAgendamentoDisparando(agendamento.Id, true);
                var resAbrir = await _processos.AbrirAplicativoAsync(agendamento.Aplicativo, cancellationToken).ConfigureAwait(false);
                if (!resAbrir.Sucesso && resAbrir.SessaoIndisponivel)
                {
                    // Falha transitória: mantém pendente para nova tentativa dentro da tolerância.
                    DefinirAgendamentoDisparando(agendamento.Id, false);
                    RegistrarFalhaTransitoriaAgendamento(agendamento.Id, resAbrir.MensagemPtBr);
                    continue;
                }

                LimparFalhaTransitoriaAgendamento(agendamento.Id);
                MarcarAgendamentoProcessado(agendamento.Id, resAbrir.MensagemPtBr);
                alertas.Add(new AlertaMonitoramentoAplicativo(
                    agendamento.Aplicativo,
                    resAbrir.Sucesso ? "agendamento_aberto" : "agendamento_abertura_falhou",
                    $"Agendamento de abertura '{nome}': {resAbrir.MensagemPtBr}",
                    agora));
                continue;
            }

            // Regra N5.1 / D5: fechamento agendado sem confirmação recente, com tarefa ativa ou estado desconhecido
            // mantém o aplicativo aberto e avisa explicitamente. (Integração com o agendador protegido: N6.)
            var confirmacaoRecente = agendamento.ConfirmadoEmUtc.HasValue
                && (agora - agendamento.ConfirmadoEmUtc.Value) <= ValidadeConfirmacaoPadrao;

            if (!confirmacaoRecente)
            {
                const string avisoSemConfirmacao =
                    "Fechamento agendado mantido em espera: confirmação recente pendente/expirada. Aplicativo mantido aberto.";
                LimparFalhaTransitoriaAgendamento(agendamento.Id);
                MarcarAgendamentoProcessado(agendamento.Id, avisoSemConfirmacao);
                alertas.Add(new AlertaMonitoramentoAplicativo(
                    agendamento.Aplicativo,
                    "agendamento_fechamento_sem_confirmacao",
                    $"'{nome}': {avisoSemConfirmacao}",
                    agora));
                continue;
            }

            DefinirAgendamentoDisparando(agendamento.Id, true);
            var resFechar = await FecharAplicativoTipadoAsync(
                agendamento.Aplicativo,
                confirmacaoRecenteValida: true,
                cancellationToken,
                automatico: true).ConfigureAwait(false);
            if (!resFechar.Sucesso && resFechar.SessaoIndisponivel)
            {
                DefinirAgendamentoDisparando(agendamento.Id, false);
                RegistrarFalhaTransitoriaAgendamento(agendamento.Id, resFechar.MensagemPtBr);
                continue;
            }

            LimparFalhaTransitoriaAgendamento(agendamento.Id);
            MarcarAgendamentoProcessado(agendamento.Id, resFechar.MensagemPtBr);
            alertas.Add(new AlertaMonitoramentoAplicativo(
                agendamento.Aplicativo,
                resFechar.Sucesso ? "agendamento_fechado" : "agendamento_fechamento_bloqueado",
                $"Agendamento de fechamento '{nome}': {resFechar.MensagemPtBr}",
                agora));
        }
    }

    private void DefinirAgendamentoDisparando(Guid id, bool disparando)
    {
        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            _repositorio.Salvar(estado with
            {
                Agendamentos = estado.Agendamentos
                    .Select(a => a.Id == id ? a with { Disparando = disparando } : a)
                    .ToArray(),
                AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
            });
        }
    }

    /// <summary>
    /// Ao subir o serviço: agendamento deixado em "Disparando" (queda no meio da ação) não é reexecutado;
    /// vira "Interrompido" (terminal) e o dono é avisado.
    /// </summary>
    public IReadOnlyList<AlertaMonitoramentoAplicativo> MarcarAgendamentosInterrompidos()
    {
        var alertas = new List<AlertaMonitoramentoAplicativo>();
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var interrompidos = estado.Agendamentos.Where(a => a.Disparando && !a.Executado && !a.Cancelado).ToArray();
            if (interrompidos.Length == 0)
            {
                return alertas;
            }

            var ids = interrompidos.Select(a => a.Id).ToHashSet();
            _repositorio.Salvar(estado with
            {
                Agendamentos = estado.Agendamentos
                    .Select(a => ids.Contains(a.Id)
                        ? a with
                        {
                            Disparando = false,
                            Executado = true,
                            Interrompido = true,
                            UltimoAvisoPtBr = "Interrompido: o serviço reiniciou durante a execução; não será reexecutado."
                        }
                        : a)
                    .ToArray(),
                AtualizadoEmUtc = agora
            });

            foreach (var a in interrompidos)
            {
                var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(a.Aplicativo);
                var tipo = a.TipoAcao == TipoAcaoAgendamentoAplicativo.Abrir ? "abertura" : "fechamento";
                alertas.Add(new AlertaMonitoramentoAplicativo(
                    a.Aplicativo,
                    "agendamento_interrompido",
                    $"Agendamento de {tipo} de '{nome}' INTERROMPIDO: o serviço reiniciou durante a execução e o resultado é incerto. Não será reexecutado; verifique o aplicativo.",
                    agora));
            }
        }

        return alertas;
    }

    private void RegistrarFalhaTransitoriaAgendamento(Guid id, string mensagem)
    {
        lock (_trava)
        {
            _falhasTransitoriasAgendamento[id] = mensagem;
        }
    }

    private void LimparFalhaTransitoriaAgendamento(Guid id)
    {
        lock (_trava)
        {
            _falhasTransitoriasAgendamento.Remove(id);
        }
    }

    /// <summary>
    /// Restaura (IniciarComWindows, RestaurarAposReinicio e grupo de restauração) somente se o boot atual do Windows ainda
    /// não foi processado. Reinício apenas do serviço (mesmo boot) não restaura nada nem altera fechamentos voluntários.
    /// Sem sessão/bandeja conectada, a restauração continua pendente e deve ser tentada de novo a cada ciclo.
    /// </summary>
    public async Task<ResultadoRestauracaoBoot> RestaurarNoBootAtualAsync(CancellationToken cancellationToken = default)
    {
        await _travaRestauracao.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var bootAtual = ProvedorInicioSistemaPorTickCount.ArredondarSegundos(
                _provedorInicioSistema.ObterInicioSistemaUtc().ToUniversalTime());
            var estado = ObterEstadoAtual();

            if (estado.UltimoBootRestauradoUtc is { } ultimoBoot
                && (ultimoBoot - bootAtual).Duration() <= ToleranciaComparacaoBoot)
            {
                return new ResultadoRestauracaoBoot(EstadoRestauracaoBoot.JaProcessadoNesteBoot, null, bootAtual);
            }

            var alvos = new List<AplicativoSessaoAutorizado>();
            foreach (var app in estado.Aplicativos.Where(a => a.IniciarComWindows || a.RestaurarAposReinicio))
            {
                alvos.Add(app.Aplicativo);
            }

            if (!string.IsNullOrWhiteSpace(estado.GrupoRestauracaoPosReinicio))
            {
                var grupo = estado.Grupos.FirstOrDefault(g =>
                    string.Equals(g.Nome, estado.GrupoRestauracaoPosReinicio, StringComparison.OrdinalIgnoreCase));
                if (grupo is not null)
                {
                    foreach (var app in grupo.Aplicativos.Where(a => !alvos.Contains(a)))
                    {
                        alvos.Add(app);
                    }
                }
            }

            if (alvos.Count == 0)
            {
                MarcarBootProcessado(bootAtual);
                return new ResultadoRestauracaoBoot(
                    EstadoRestauracaoBoot.SemPolitica,
                    ResultadoOperacaoAplicativo.Ok("Nenhum aplicativo ou grupo configurado para inicialização/restauração pós-reinício."),
                    bootAtual);
            }

            IReadOnlyList<ProcessoAutorizadoEmExecucao> emExecucao;
            try
            {
                // Consulta que não consome saídas; falha aqui = sessão/bandeja indisponível -> continua pendente.
                emExecucao = await _processos.ListarProcessosAutorizadosAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new ResultadoRestauracaoBoot(
                    EstadoRestauracaoBoot.AguardandoSessao,
                    ResultadoOperacaoAplicativo.Falha(
                        $"Restauração pós-reinício pendente: sessão interativa indisponível ({ex.Message}).",
                        sessaoIndisponivel: true),
                    bootAtual);
            }

            var jaAbertos = emExecucao.Select(p => p.Aplicativo).ToHashSet();
            LimparFechamentosVoluntariosAnterioresAoBoot(bootAtual);
            var estadoAposLimpeza = ObterEstadoAtual();

            var abertos = new List<AplicativoSessaoAutorizado>();
            var falhas = new List<string>();

            foreach (var app in alvos)
            {
                if (jaAbertos.Contains(app))
                {
                    continue;
                }

                // Fechamento voluntário do boot atual nunca é desfeito pela restauração.
                if (estadoAposLimpeza.FechamentosVoluntariosRecentes.Contains(app))
                {
                    continue;
                }

                ResetarTentativasRecuperacao(app);
                var res = await _processos.AbrirAplicativoAsync(app, cancellationToken).ConfigureAwait(false);
                if (res.Sucesso)
                {
                    abertos.Add(app);
                }
                else
                {
                    falhas.Add($"{CatalogoAplicativosAutorizados.ObterNomeExibicao(app)}: {res.MensagemPtBr}");
                }
            }

            MarcarBootProcessado(bootAtual);

            ResultadoOperacaoAplicativo resultado;
            if (falhas.Count > 0)
            {
                resultado = ResultadoOperacaoAplicativo.Falha(
                    $"Restauração pós-reinício parcial ({abertos.Count} aberto(s)): {string.Join(" | ", falhas)}");
            }
            else
            {
                resultado = ResultadoOperacaoAplicativo.Ok(
                    abertos.Count > 0
                        ? $"Restauração pós-reinício concluída: {string.Join(", ", abertos.Select(CatalogoAplicativosAutorizados.ObterNomeExibicao))}."
                        : "Aplicativos de inicialização/restauração já estavam abertos.",
                    abertos);
            }

            return new ResultadoRestauracaoBoot(EstadoRestauracaoBoot.Concluida, resultado, bootAtual);
        }
        finally
        {
            _travaRestauracao.Release();
        }
    }

    /// <summary>Compatibilidade: restauração pós-reinício ciente do boot (idempotente dentro do mesmo boot).</summary>
    public async Task<ResultadoOperacaoAplicativo> RestaurarAposReinicioAsync(CancellationToken cancellationToken = default)
    {
        var resultado = await RestaurarNoBootAtualAsync(cancellationToken).ConfigureAwait(false);
        return resultado.Estado switch
        {
            EstadoRestauracaoBoot.JaProcessadoNesteBoot => ResultadoOperacaoAplicativo.Ok(
                "Restauração pós-reinício já processada neste boot do Windows; nada a fazer."),
            _ => resultado.Resultado ?? ResultadoOperacaoAplicativo.Ok("Nada a restaurar.")
        };
    }

    private void MarcarBootProcessado(DateTimeOffset bootAtual)
    {
        lock (_trava)
        {
            var atual = _repositorio.CarregarOuCriarPadrao();
            _repositorio.Salvar(atual with
            {
                UltimoBootRestauradoUtc = bootAtual,
                RestauracaoPosReinicioPendente = false,
                AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
            });
        }
    }

    private void LimparFechamentosVoluntariosAnterioresAoBoot(DateTimeOffset bootAtual)
    {
        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var marcas = estado.MarcasFechamentoVoluntario ?? [];
            var manter = estado.FechamentosVoluntariosRecentes
                .Where(app =>
                {
                    var marca = marcas.FirstOrDefault(m => m.Aplicativo == app);
                    return marca is not null && marca.SolicitadoEmUtc >= bootAtual;
                })
                .ToArray();

            if (manter.Length == estado.FechamentosVoluntariosRecentes.Count)
            {
                return;
            }

            _repositorio.Salvar(estado with
            {
                FechamentosVoluntariosRecentes = manter,
                MarcasFechamentoVoluntario = marcas.Where(m => manter.Contains(m.Aplicativo)).ToArray(),
                AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
            });
        }
    }

    public async Task<string> GerarAlertaPreDesligamentoAsync(CancellationToken cancellationToken = default)
    {
        var avisos = new List<string>();

        IReadOnlyList<ProcessoAutorizadoEmExecucao> abertos = [];
        IReadOnlyList<AplicativoSessaoAutorizado> naoVerificaveis = [];
        SnapshotProcessosSessao? snapshot = null;
        try
        {
            snapshot = await _processos.ConsultarProcessosAutorizadosAsync(cancellationToken).ConfigureAwait(false);
            abertos = snapshot.EmExecucao;
            naoVerificaveis = snapshot.AplicativosNaoVerificaveis ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            avisos.Add($"Não foi possível verificar aplicativos abertos na sessão ({ex.Message}).");
        }

        IReadOnlyList<DiagnosticoAgente> agentes = [];
        if (snapshot is not null)
        {
            try
            {
                agentes = await _provedorAgentes.ConsultarAgentesAsync(snapshot, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                avisos.Add($"Não foi possível consultar estado dos agentes ({ex.Message}).");
            }
        }

        var appsAbertosSet = abertos.Select(p => p.Aplicativo).ToHashSet();
        var comTrabalhoAtivo = agentes
            .Where(a => a.EstadoTarefa is EstadoTarefaAgente.EmExecucao or EstadoTarefaAgente.AguardandoIntervencao)
            .Select(a => $"{CatalogoAplicativosAutorizados.ObterNomeExibicao(a.Aplicativo)} ({a.EstadoTarefa})")
            .ToArray();

        if (comTrabalhoAtivo.Length > 0)
        {
            avisos.Add($"ATENÇÃO: trabalhos em andamento/intervenção: {string.Join(", ", comTrabalhoAtivo)}.");
        }

        var estadoDesconhecido = agentes
            .Where(a => appsAbertosSet.Contains(a.Aplicativo)
                        && (!a.IntegracaoDisponivel || a.EstadoTarefa == EstadoTarefaAgente.Desconhecido))
            .Select(a => CatalogoAplicativosAutorizados.ObterNomeExibicao(a.Aplicativo))
            .ToArray();

        if (estadoDesconhecido.Length > 0)
        {
            avisos.Add($"Estado de tarefa desconhecido (integração indisponível) para apps abertos: {string.Join(", ", estadoDesconhecido)}.");
        }

        if (naoVerificaveis.Count > 0)
        {
            var nomes = string.Join(", ", naoVerificaveis.Distinct().Select(CatalogoAplicativosAutorizados.ObterNomeExibicao));
            avisos.Add($"Não foi possível verificar se estão abertos (executável não configurado na bandeja): {nomes}.");
        }

        if (abertos.Count > 0)
        {
            var nomesAbertos = string.Join(", ", abertos.Select(p => CatalogoAplicativosAutorizados.ObterNomeExibicao(p.Aplicativo)).Distinct());
            avisos.Add($"Aplicativos autorizados abertos: {nomesAbertos}.");
        }

        return avisos.Count == 0
            ? "Nenhum aplicativo autorizado aberto ou tarefa ativa detectada."
            : string.Join(" ", avisos);
    }

    private void AtualizarObservacaoDeProcessoEmExecucao(
        AplicativoSessaoAutorizado app,
        bool temEvidenciaQuedaAtual,
        DateTimeOffset agora)
    {
        lock (_trava)
        {
            _observadosEmExecucao.Add(app);
            var estado = _repositorio.CarregarOuCriarPadrao();
            var alterado = estado;

            var registro = (estado.RegistrosRecuperacao ?? []).FirstOrDefault(r => r.Aplicativo == app);
            if (registro is not null
                && !temEvidenciaQuedaAtual
                && (agora - registro.UltimaTentativaUtc) >= JanelaLimiteRecuperacao)
            {
                alterado = alterado with
                {
                    RegistrosRecuperacao = (alterado.RegistrosRecuperacao ?? []).Where(r => r.Aplicativo != app).ToArray()
                };
            }

            // O app foi visto em execução de novo bem depois do pedido de fechamento voluntário (o usuário
            // cancelou o diálogo de salvar): a marca expira para não mascarar uma queda futura.
            if (estado.FechamentosVoluntariosRecentes.Contains(app))
            {
                var marca = (estado.MarcasFechamentoVoluntario ?? []).FirstOrDefault(m => m.Aplicativo == app);
                if (marca is null || (agora - marca.SolicitadoEmUtc) >= ExpiracaoMarcaFechamentoVoluntario)
                {
                    alterado = SemMarcaFechamento(alterado, app);
                }
            }

            if (!ReferenceEquals(alterado, estado))
            {
                _repositorio.Salvar(alterado with { AtualizadoEmUtc = agora });
            }
        }
    }

    private static EstadoCatalogoAplicativos SemMarcaFechamento(EstadoCatalogoAplicativos estado, AplicativoSessaoAutorizado app)
        => estado with
        {
            FechamentosVoluntariosRecentes = estado.FechamentosVoluntariosRecentes.Where(a => a != app).ToArray(),
            MarcasFechamentoVoluntario = (estado.MarcasFechamentoVoluntario ?? []).Where(m => m.Aplicativo != app).ToArray()
        };

    private void SalvarRegistroRecuperacao(
        EstadoCatalogoAplicativos estado,
        RegistroRecuperacaoAplicativo registro,
        DateTimeOffset agora)
    {
        var lista = (estado.RegistrosRecuperacao ?? [])
            .Where(r => r.Aplicativo != registro.Aplicativo)
            .Append(registro)
            .ToArray();
        _repositorio.Salvar(estado with { RegistrosRecuperacao = lista, AtualizadoEmUtc = agora });
    }

    private async Task<ResultadoOperacaoAplicativo> FecharAplicativoTipadoAsync(
        AplicativoSessaoAutorizado app,
        bool confirmacaoRecenteValida,
        CancellationToken cancellationToken,
        bool automatico = false)
    {
        var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(app);
        var config = ObterConfiguracao(app);
        if ((config?.ExigirConfirmacaoFechamento ?? true) && !confirmacaoRecenteValida)
        {
            var slug = CatalogoAplicativosAutorizados.ObterDefinicao(app)!.Slug;
            return ResultadoOperacaoAplicativo.Falha(
                $"Confirmação recente necessária para fechar '{nome}'. O aplicativo foi mantido aberto.",
                requerConfirmacao: true,
                acaoConfirmacao: $"fechar_app_{slug}");
        }

        var bloqueio = await VerificarBloqueioTrabalhoAtivoAsync(app, automatico, cancellationToken).ConfigureAwait(false);
        if (bloqueio is not null)
        {
            return bloqueio;
        }

        var resultado = await _processos.FecharAplicativoNormalAsync(app, cancellationToken).ConfigureAwait(false);
        if (resultado.Sucesso)
        {
            RegistrarFechamentoVoluntario(app);
        }

        return resultado;
    }

    /// <summary>
    /// Fail-closed: consulta que falha, sessão indisponível ou estado desconhecido BLOQUEIAM fechar/reiniciar.
    /// SemResposta bloqueia fechamento automático/agendado (o manual com confirmação explícita continua permitido).
    /// </summary>
    private async Task<ResultadoOperacaoAplicativo?> VerificarBloqueioTrabalhoAtivoAsync(
        AplicativoSessaoAutorizado app,
        bool automatico,
        CancellationToken cancellationToken)
    {
        var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(app);
        DiagnosticoAgente diagnostico;
        try
        {
            diagnostico = await _provedorAgentes.ConsultarAgenteAsync(app, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ResultadoOperacaoAplicativo.Falha(
                $"'{nome}' mantido aberto por segurança: falha ao consultar estado de tarefas ({ex.Message}).",
                bloqueadoPorSeguranca: true,
                sessaoIndisponivel: true);
        }

        if (diagnostico.EstadoTarefa is EstadoTarefaAgente.EmExecucao or EstadoTarefaAgente.AguardandoIntervencao)
        {
            return ResultadoOperacaoAplicativo.Falha(
                $"'{nome}' mantido aberto por segurança: há tarefa em estado '{diagnostico.EstadoTarefa}' ({diagnostico.DetalhesPtBr}).",
                bloqueadoPorSeguranca: true);
        }

        if (automatico && diagnostico.EstadoTarefa is EstadoTarefaAgente.SemResposta or EstadoTarefaAgente.Erro)
        {
            return ResultadoOperacaoAplicativo.Falha(
                $"'{nome}' mantido aberto por segurança: estado '{diagnostico.EstadoTarefa}' impede fechamento automático/agendado ({diagnostico.DetalhesPtBr}). Use confirmação manual explícita.",
                bloqueadoPorSeguranca: true);
        }

        if (diagnostico.EstadoTarefa == EstadoTarefaAgente.Desconhecido && !diagnostico.EmExecucao)
        {
            // Consulta sem resposta confiável (sessão indisponível/app não verificável): trata como desconhecido e bloqueia.
            return ResultadoOperacaoAplicativo.Falha(
                $"'{nome}' mantido aberto por segurança: estado desconhecido, sessão indisponível ou aplicativo não verificável ({diagnostico.DetalhesPtBr}).",
                bloqueadoPorSeguranca: true,
                sessaoIndisponivel: true);
        }

        if (CatalogoAplicativosAutorizados.EhAgente(app)
            && diagnostico.EmExecucao
            && (!diagnostico.IntegracaoDisponivel || diagnostico.EstadoTarefa == EstadoTarefaAgente.Desconhecido))
        {
            return ResultadoOperacaoAplicativo.Falha(
                $"'{nome}' mantido aberto por segurança: estado da tarefa desconhecido ou integração indisponível ({diagnostico.DetalhesPtBr}).",
                bloqueadoPorSeguranca: true);
        }

        return null;
    }

    private async Task<ResultadoOperacaoAplicativo> AbrirListaAplicativosAsync(
        IReadOnlyList<AplicativoSessaoAutorizado> apps,
        string rotulo,
        CancellationToken cancellationToken)
    {
        var abertos = new List<AplicativoSessaoAutorizado>();
        var falhas = new List<string>();

        foreach (var app in apps)
        {
            RemoverFechamentoVoluntario(app);
            ResetarTentativasRecuperacao(app);
            var res = await _processos.AbrirAplicativoAsync(app, cancellationToken).ConfigureAwait(false);
            if (res.Sucesso)
            {
                abertos.Add(app);
            }
            else
            {
                falhas.Add($"{CatalogoAplicativosAutorizados.ObterNomeExibicao(app)}: {res.MensagemPtBr}");
            }
        }

        if (falhas.Count > 0 && abertos.Count == 0)
        {
            return ResultadoOperacaoAplicativo.Falha($"Falha ao abrir {rotulo}: {string.Join(" | ", falhas)}");
        }

        if (falhas.Count > 0)
        {
            return ResultadoOperacaoAplicativo.Ok(
                $"Abertura parcial de {rotulo} ({abertos.Count} aberto(s)); falhas: {string.Join(" | ", falhas)}.",
                abertos);
        }

        return ResultadoOperacaoAplicativo.Ok(
            $"Abertos em {rotulo}: {string.Join(", ", abertos.Select(CatalogoAplicativosAutorizados.ObterNomeExibicao))}.",
            abertos);
    }

    private async Task<ResultadoOperacaoAplicativo> FecharListaAplicativosAsync(
        IReadOnlyList<AplicativoSessaoAutorizado> apps,
        string rotulo,
        CancellationToken cancellationToken)
    {
        var fechados = new List<AplicativoSessaoAutorizado>();
        var mantidos = new List<string>();

        foreach (var app in apps)
        {
            var res = await FecharAplicativoTipadoAsync(app, confirmacaoRecenteValida: true, cancellationToken).ConfigureAwait(false);
            if (res.Sucesso)
            {
                fechados.Add(app);
            }
            else
            {
                mantidos.Add($"{CatalogoAplicativosAutorizados.ObterNomeExibicao(app)}: {res.MensagemPtBr}");
            }
        }

        if (mantidos.Count > 0 && fechados.Count == 0)
        {
            return ResultadoOperacaoAplicativo.Falha(
                $"Nenhum aplicativo de {rotulo} foi fechado: {string.Join(" | ", mantidos)}",
                bloqueadoPorSeguranca: true);
        }

        if (mantidos.Count > 0)
        {
            return ResultadoOperacaoAplicativo.Ok(
                $"Fechados em {rotulo}: {string.Join(", ", fechados.Select(CatalogoAplicativosAutorizados.ObterNomeExibicao))}. Mantidos abertos: {string.Join(" | ", mantidos)}.",
                fechados);
        }

        return ResultadoOperacaoAplicativo.Ok(
            $"Fechados em {rotulo}: {string.Join(", ", fechados.Select(CatalogoAplicativosAutorizados.ObterNomeExibicao))}.",
            fechados);
    }

    private ConfiguracaoAplicativoAutorizado? ObterConfiguracao(AplicativoSessaoAutorizado app)
        => ObterEstadoAtual().Aplicativos.FirstOrDefault(a => a.Aplicativo == app);

    private void RegistrarFechamentoVoluntario(AplicativoSessaoAutorizado app)
    {
        lock (_trava)
        {
            _observadosEmExecucao.Remove(app);
            var estado = _repositorio.CarregarOuCriarPadrao();
            var agora = _relogio.AgoraUtc.ToUniversalTime();
            var fechamentos = estado.FechamentosVoluntariosRecentes.Contains(app)
                ? estado.FechamentosVoluntariosRecentes
                : [.. estado.FechamentosVoluntariosRecentes, app];
            var marcas = (estado.MarcasFechamentoVoluntario ?? [])
                .Where(m => m.Aplicativo != app)
                .Append(new MarcaFechamentoVoluntario(app, agora))
                .ToArray();
            _repositorio.Salvar(estado with
            {
                FechamentosVoluntariosRecentes = fechamentos,
                MarcasFechamentoVoluntario = marcas,
                AtualizadoEmUtc = agora
            });
        }
    }

    private void RemoverFechamentoVoluntario(AplicativoSessaoAutorizado app)
    {
        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            if (estado.FechamentosVoluntariosRecentes.Contains(app))
            {
                _repositorio.Salvar(SemMarcaFechamento(estado, app) with
                {
                    AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
                });
            }
        }
    }

    private void ResetarTentativasRecuperacao(AplicativoSessaoAutorizado app)
    {
        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            if ((estado.RegistrosRecuperacao ?? []).Any(r => r.Aplicativo == app))
            {
                _repositorio.Salvar(estado with
                {
                    RegistrosRecuperacao = estado.RegistrosRecuperacao!.Where(r => r.Aplicativo != app).ToArray(),
                    AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
                });
            }
        }
    }

    private void MarcarAgendamentoProcessado(Guid agendamentoId, string? ultimoAviso, bool naoExecutadoPorAtraso = false)
    {
        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var atualizados = estado.Agendamentos
                .Select(a => a.Id == agendamentoId
                    ? a with
                    {
                        Executado = true,
                        Disparando = false,
                        NaoExecutadoPorAtraso = naoExecutadoPorAtraso,
                        UltimoAvisoPtBr = ultimoAviso
                    }
                    : a)
                .ToArray();

            _repositorio.Salvar(estado with
            {
                Agendamentos = atualizados,
                AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
            });
        }
    }

    private void RegistrarRejeicaoForaDaAllowlist(string operacao, string? identificador)
    {
        var id = SanitizadorLogSeguro.SanitizarTexto(identificador ?? string.Empty, 24);
        var mensagem = SanitizadorLogSeguro.SanitizarTexto(
            $"Tentativa rejeitada por allowlist: operação '{operacao}' com aplicativo fora da lista autorizada (identificador='{id}').");
        _registrarLogSeguro?.Invoke(mensagem);
        LogSeguroEmitido?.Invoke(mensagem);
    }

    public static bool TentarNormalizarNomeGrupo(string? nomeGrupo, out string normalizado)
    {
        normalizado = string.Empty;
        if (string.IsNullOrWhiteSpace(nomeGrupo))
        {
            return false;
        }

        var candidato = nomeGrupo.Trim().ToLowerInvariant();
        if (candidato.Length > 18)
        {
            return false;
        }

        foreach (var ch in candidato)
        {
            if (!(char.IsLetterOrDigit(ch) || ch is '-' or '_'))
            {
                return false;
            }
        }

        normalizado = candidato;
        return true;
    }
}
