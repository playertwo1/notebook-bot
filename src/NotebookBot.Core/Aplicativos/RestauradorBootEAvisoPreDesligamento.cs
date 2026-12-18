using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Aplicativos;

/// <summary>
/// Executa restauração de aplicativos/grupos no boot atual e gera o alerta pré-desligamento.
/// </summary>
internal sealed class RestauradorBootEAvisoPreDesligamento
{
    private readonly EstadoInternoAplicativosEAgentes _estado;
    private readonly IGerenciadorProcessos _processos;
    private readonly IProvedorAgentes _provedorAgentes;
    private readonly IProvedorInicioSistema _provedorInicioSistema;
    private readonly MonitorRecuperacaoAplicativos _monitor;

    public RestauradorBootEAvisoPreDesligamento(
        EstadoInternoAplicativosEAgentes estado,
        IGerenciadorProcessos processos,
        IProvedorAgentes provedorAgentes,
        IProvedorInicioSistema provedorInicioSistema,
        MonitorRecuperacaoAplicativos monitor)
    {
        _estado = estado ?? throw new ArgumentNullException(nameof(estado));
        _processos = processos ?? throw new ArgumentNullException(nameof(processos));
        _provedorAgentes = provedorAgentes ?? throw new ArgumentNullException(nameof(provedorAgentes));
        _provedorInicioSistema = provedorInicioSistema ?? throw new ArgumentNullException(nameof(provedorInicioSistema));
        _monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
    }

    /// <summary>
    /// Restaura (IniciarComWindows, RestaurarAposReinicio e grupo de restauração) somente se o boot atual do Windows ainda
    /// não foi processado. Reinício apenas do serviço (mesmo boot) não restaura nada nem altera fechamentos voluntários.
    /// Sem sessão/bandeja conectada, a restauração continua pendente e deve ser tentada de novo a cada ciclo.
    /// </summary>
    public async Task<ResultadoRestauracaoBoot> RestaurarNoBootAtualAsync(CancellationToken cancellationToken = default)
    {
        await _estado.TravaRestauracao.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var bootAtual = ProvedorInicioSistemaPorTickCount.ArredondarSegundos(
                _provedorInicioSistema.ObterInicioSistemaUtc().ToUniversalTime());
            var estado = _estado.ObterEstadoAtual();

            if (estado.UltimoBootRestauradoUtc is { } ultimoBoot
                && (ultimoBoot - bootAtual).Duration() <= GerenciadorAplicativosEAgentes.ToleranciaComparacaoBoot)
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
            var estadoAposLimpeza = _estado.ObterEstadoAtual();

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
            _estado.TravaRestauracao.Release();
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

    private void MarcarBootProcessado(DateTimeOffset bootAtual)
    {
        lock (_estado.Trava)
        {
            var atual = _estado.Repositorio.CarregarOuCriarPadrao();
            _estado.Repositorio.Salvar(atual with
            {
                UltimoBootRestauradoUtc = bootAtual,
                RestauracaoPosReinicioPendente = false,
                AtualizadoEmUtc = _estado.Relogio.AgoraUtc.ToUniversalTime()
            });
        }
    }

    private void LimparFechamentosVoluntariosAnterioresAoBoot(DateTimeOffset bootAtual)
    {
        lock (_estado.Trava)
        {
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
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

            _estado.Repositorio.Salvar(estado with
            {
                FechamentosVoluntariosRecentes = manter,
                MarcasFechamentoVoluntario = marcas.Where(m => manter.Contains(m.Aplicativo)).ToArray(),
                AtualizadoEmUtc = _estado.Relogio.AgoraUtc.ToUniversalTime()
            });
        }
    }
}
