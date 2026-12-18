using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;

namespace NotebookBot.Core.Aplicativos;

/// <summary>
/// Controla abertura, fechamento, reinicialização, consultas de processos/agentes/OpenUsage
/// e verificações fail-closed de trabalho ativo.
/// </summary>
internal sealed class ControladorProcessosEAgentes
{
    private readonly EstadoInternoAplicativosEAgentes _estado;
    private readonly IGerenciadorProcessos _processos;
    private readonly IProvedorAgentes _provedorAgentes;
    private readonly IProvedorCotasOpenUsage _provedorCotas;
    private readonly MonitorRecuperacaoAplicativos _monitor;

    public ControladorProcessosEAgentes(
        EstadoInternoAplicativosEAgentes estado,
        IGerenciadorProcessos processos,
        IProvedorAgentes provedorAgentes,
        IProvedorCotasOpenUsage provedorCotas,
        MonitorRecuperacaoAplicativos monitor)
    {
        _estado = estado ?? throw new ArgumentNullException(nameof(estado));
        _processos = processos ?? throw new ArgumentNullException(nameof(processos));
        _provedorAgentes = provedorAgentes ?? throw new ArgumentNullException(nameof(provedorAgentes));
        _provedorCotas = provedorCotas ?? throw new ArgumentNullException(nameof(provedorCotas));
        _monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
    }

    public Task<IReadOnlyList<ProcessoAutorizadoEmExecucao>> ListarProgramasAbertosAsync(
        CancellationToken cancellationToken = default)
        => _processos.ListarProcessosAutorizadosAsync(cancellationToken);

    public Task<SnapshotProcessosSessao> ConsultarProgramasAsync(CancellationToken cancellationToken = default)
        => _processos.ConsultarProcessosAutorizadosAsync(cancellationToken);

    public Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(
        CancellationToken cancellationToken = default)
        => _provedorAgentes.ConsultarAgentesAsync(cancellationToken);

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
            _estado.RegistrarRejeicaoForaDaAllowlist("abrir", identificadorApp);
            return ResultadoOperacaoAplicativo.Falha(
                "Tentativa rejeitada: aplicativo fora da lista previamente autorizada.",
                bloqueadoPorSeguranca: true);
        }

        _monitor.RemoverFechamentoVoluntario(app);
        _monitor.ResetarTentativasRecuperacao(app);
        return await _processos.AbrirAplicativoAsync(app, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ResultadoOperacaoAplicativo> FecharAplicativoAsync(
        string? identificadorApp,
        bool confirmacaoRecenteValida,
        CancellationToken cancellationToken = default)
    {
        if (!CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(identificadorApp, out var app))
        {
            _estado.RegistrarRejeicaoForaDaAllowlist("fechar", identificadorApp);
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
            _estado.RegistrarRejeicaoForaDaAllowlist("reiniciar", identificadorApp);
            return ResultadoOperacaoAplicativo.Falha(
                "Tentativa rejeitada: aplicativo fora da lista previamente autorizada.",
                bloqueadoPorSeguranca: true);
        }

        var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(app);
        var config = _estado.ObterConfiguracao(app);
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

        _monitor.RemoverFechamentoVoluntario(app);
        _monitor.ResetarTentativasRecuperacao(app);
        return await _processos.ReiniciarAplicativoAsync(app, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ResultadoOperacaoAplicativo> AbrirFavoritosAsync(CancellationToken cancellationToken = default)
    {
        var favoritos = _estado.ObterEstadoAtual().Aplicativos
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
        var favoritos = _estado.ObterEstadoAtual().Aplicativos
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
        if (!CatalogoEGruposAplicativos.TentarNormalizarNomeGrupo(nomeGrupo, out var grupoNormalizado))
        {
            return ResultadoOperacaoAplicativo.Falha("Nome de grupo inválido.");
        }

        var grupo = _estado.ObterEstadoAtual().Grupos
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
        if (!CatalogoEGruposAplicativos.TentarNormalizarNomeGrupo(nomeGrupo, out var grupoNormalizado))
        {
            return ResultadoOperacaoAplicativo.Falha("Nome de grupo inválido.");
        }

        var grupo = _estado.ObterEstadoAtual().Grupos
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

    internal async Task<ResultadoOperacaoAplicativo> FecharAplicativoTipadoAsync(
        AplicativoSessaoAutorizado app,
        bool confirmacaoRecenteValida,
        CancellationToken cancellationToken,
        bool automatico = false)
    {
        var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(app);
        var config = _estado.ObterConfiguracao(app);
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
            _monitor.RegistrarFechamentoVoluntario(app);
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
            _monitor.RemoverFechamentoVoluntario(app);
            _monitor.ResetarTentativasRecuperacao(app);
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
}
