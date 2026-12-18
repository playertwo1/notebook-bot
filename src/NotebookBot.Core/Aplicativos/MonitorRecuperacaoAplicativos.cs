using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Aplicativos;

/// <summary>
/// Executa o ciclo de monitoramento de processos/agentes, recuperação pós-queda inesperada
/// e rastreamento de fechamentos voluntários e tentativas de recuperação.
/// </summary>
internal sealed class MonitorRecuperacaoAplicativos
{
    private readonly EstadoInternoAplicativosEAgentes _estado;
    private readonly IGerenciadorProcessos _processos;
    private readonly IProvedorAgentes _provedorAgentes;
    private readonly IRelogio _relogio;

    public MonitorRecuperacaoAplicativos(
        EstadoInternoAplicativosEAgentes estado,
        IGerenciadorProcessos processos,
        IProvedorAgentes provedorAgentes,
        IRelogio relogio)
    {
        _estado = estado ?? throw new ArgumentNullException(nameof(estado));
        _processos = processos ?? throw new ArgumentNullException(nameof(processos));
        _provedorAgentes = provedorAgentes ?? throw new ArgumentNullException(nameof(provedorAgentes));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
    }

    public async Task<IReadOnlyList<AlertaMonitoramentoAplicativo>> ExecutarCicloMonitoramentoERecuperacaoAsync(
        Func<List<AlertaMonitoramentoAplicativo>, DateTimeOffset, CancellationToken, Task>? processarAgendamentosVencidosAsync = null,
        CancellationToken cancellationToken = default)
    {
        var alertas = new List<AlertaMonitoramentoAplicativo>();
        var agora = _relogio.AgoraUtc.ToUniversalTime();

        // Somente este ciclo consome as saídas (evidência de queda); consultas usam ConsultarProcessosAutorizadosAsync.
        SnapshotProcessosSessao? snapshotProcessos = null;
        try
        {
            snapshotProcessos = await _processos.InspecionarProcessosAutorizadosAsync(cancellationToken).ConfigureAwait(false);
            lock (_estado.Trava)
            {
                _estado.SessaoIndisponivelAlertada = false;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Um aviso por transição disponível -> indisponível; reseta quando a sessão volta.
            bool emitirSessaoIndisponivel;
            lock (_estado.Trava)
            {
                emitirSessaoIndisponivel = !_estado.SessaoIndisponivelAlertada;
                _estado.SessaoIndisponivelAlertada = true;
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
                    lock (_estado.Trava)
                    {
                        emitir = _estado.AlertasSemRespostaEmitidos.Add(processo.Aplicativo);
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
                    lock (_estado.Trava)
                    {
                        _estado.AlertasSemRespostaEmitidos.Remove(processo.Aplicativo);
                    }
                }
            }

            // 2. Recuperação automática pós-queda inesperada:
            // NUNCA reabrir em falha de IPC, fechamento voluntário remoto/local ou causa desconhecida.
            // Exige evidência positiva de queda (QuedaInesperada) e limita tentativas consecutivas (persistidas).
            var estado = _estado.ObterEstadoAtual();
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
                lock (_estado.Trava)
                {
                    estavaObservado = _estado.ObservadosEmExecucao.Contains(config.Aplicativo);
                }

                if (!estavaObservado && !temEvidenciaQueda)
                {
                    continue;
                }

                if (estado.FechamentosVoluntariosRecentes.Contains(config.Aplicativo))
                {
                    lock (_estado.Trava)
                    {
                        _estado.ObservadosEmExecucao.Remove(config.Aplicativo);
                    }
                    continue;
                }

                if (!temEvidenciaQueda)
                {
                    // Desaparecimento por fechamento local normal ou causa desconhecida: não reabrir.
                    lock (_estado.Trava)
                    {
                        _estado.ObservadosEmExecucao.Remove(config.Aplicativo);
                    }
                    continue;
                }

                bool limiteExcedido = false;
                bool emitirAlertaLimite = false;
                int tentativaAtual = 0;

                lock (_estado.Trava)
                {
                    var estadoPersistido = _estado.Repositorio.CarregarOuCriarPadrao();
                    var recAtual = (estadoPersistido.RegistrosRecuperacao ?? [])
                            .FirstOrDefault(r => r.Aplicativo == config.Aplicativo)
                        ?? new RegistroRecuperacaoAplicativo(config.Aplicativo, 0, agora, false);

                    if ((agora - recAtual.UltimaTentativaUtc) >= GerenciadorAplicativosEAgentes.JanelaLimiteRecuperacao)
                    {
                        recAtual = new RegistroRecuperacaoAplicativo(config.Aplicativo, 0, agora, false);
                    }

                    if (recAtual.Tentativas >= GerenciadorAplicativosEAgentes.MaximoTentativasRecuperacao)
                    {
                        limiteExcedido = true;
                        _estado.ObservadosEmExecucao.Remove(config.Aplicativo);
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
                            $"Aplicativo monitorado '{nome}' atingiu o limite de {GerenciadorAplicativosEAgentes.MaximoTentativasRecuperacao} tentativas de recuperação automática e não será reaberto automaticamente.",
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
                        $"Aplicativo monitorado '{nome}' encerrou por falha inesperada e foi reaberto (tentativa {tentativaAtual}/{GerenciadorAplicativosEAgentes.MaximoTentativasRecuperacao}).",
                        agora));
                }
                else
                {
                    lock (_estado.Trava)
                    {
                        _estado.ObservadosEmExecucao.Remove(config.Aplicativo);
                    }

                    alertas.Add(new AlertaMonitoramentoAplicativo(
                        config.Aplicativo,
                        "app_recuperacao_falhou",
                        $"Aplicativo monitorado '{nome}' caiu inesperadamente, mas a reabertura falhou (tentativa {tentativaAtual}/{GerenciadorAplicativosEAgentes.MaximoTentativasRecuperacao}): {resultadoReabertura.MensagemPtBr}",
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
                lock (_estado.Trava)
                {
                    emitir = _estado.AlertasIntervencaoEmitidos.Add(agente.Aplicativo);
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
                lock (_estado.Trava)
                {
                    _estado.AlertasIntervencaoEmitidos.Remove(agente.Aplicativo);
                }
            }
        }

        // 4. Avaliação de agendamentos individuais vencidos.
        if (processarAgendamentosVencidosAsync is not null)
        {
            await processarAgendamentosVencidosAsync(alertas, agora, cancellationToken).ConfigureAwait(false);
        }

        return alertas;
    }

    public void RegistrarFechamentoVoluntario(AplicativoSessaoAutorizado app)
    {
        lock (_estado.Trava)
        {
            _estado.ObservadosEmExecucao.Remove(app);
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
            var agora = _relogio.AgoraUtc.ToUniversalTime();
            var fechamentos = estado.FechamentosVoluntariosRecentes.Contains(app)
                ? estado.FechamentosVoluntariosRecentes
                : [.. estado.FechamentosVoluntariosRecentes, app];
            var marcas = (estado.MarcasFechamentoVoluntario ?? [])
                .Where(m => m.Aplicativo != app)
                .Append(new MarcaFechamentoVoluntario(app, agora))
                .ToArray();
            _estado.Repositorio.Salvar(estado with
            {
                FechamentosVoluntariosRecentes = fechamentos,
                MarcasFechamentoVoluntario = marcas,
                AtualizadoEmUtc = agora
            });
        }
    }

    public void RemoverFechamentoVoluntario(AplicativoSessaoAutorizado app)
    {
        lock (_estado.Trava)
        {
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
            if (estado.FechamentosVoluntariosRecentes.Contains(app))
            {
                _estado.Repositorio.Salvar(SemMarcaFechamento(estado, app) with
                {
                    AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
                });
            }
        }
    }

    public void ResetarTentativasRecuperacao(AplicativoSessaoAutorizado app)
    {
        lock (_estado.Trava)
        {
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
            if ((estado.RegistrosRecuperacao ?? []).Any(r => r.Aplicativo == app))
            {
                _estado.Repositorio.Salvar(estado with
                {
                    RegistrosRecuperacao = estado.RegistrosRecuperacao!.Where(r => r.Aplicativo != app).ToArray(),
                    AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
                });
            }
        }
    }

    private void AtualizarObservacaoDeProcessoEmExecucao(
        AplicativoSessaoAutorizado app,
        bool temEvidenciaQuedaAtual,
        DateTimeOffset agora)
    {
        lock (_estado.Trava)
        {
            _estado.ObservadosEmExecucao.Add(app);
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
            var alterado = estado;

            var registro = (estado.RegistrosRecuperacao ?? []).FirstOrDefault(r => r.Aplicativo == app);
            if (registro is not null
                && !temEvidenciaQuedaAtual
                && (agora - registro.UltimaTentativaUtc) >= GerenciadorAplicativosEAgentes.JanelaLimiteRecuperacao)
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
                if (marca is null || (agora - marca.SolicitadoEmUtc) >= GerenciadorAplicativosEAgentes.ExpiracaoMarcaFechamentoVoluntario)
                {
                    alterado = SemMarcaFechamento(alterado, app);
                }
            }

            if (!ReferenceEquals(alterado, estado))
            {
                _estado.Repositorio.Salvar(alterado with { AtualizadoEmUtc = agora });
            }
        }
    }

    internal static EstadoCatalogoAplicativos SemMarcaFechamento(EstadoCatalogoAplicativos estado, AplicativoSessaoAutorizado app)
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
        _estado.Repositorio.Salvar(estado with { RegistrosRecuperacao = lista, AtualizadoEmUtc = agora });
    }
}
