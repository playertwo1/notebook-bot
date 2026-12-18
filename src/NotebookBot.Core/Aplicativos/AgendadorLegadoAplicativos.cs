using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Aplicativos;

/// <summary>
/// Isola o agendador legado de aplicativos da N5 (desligado em tempo de execução pelo N6 após migração)
/// e os controles de estado de migração/interrupção.
/// </summary>
internal sealed class AgendadorLegadoAplicativos
{
    private readonly EstadoInternoAplicativosEAgentes _estado;
    private readonly IGerenciadorProcessos _processos;
    private readonly IRelogio _relogio;
    private readonly MonitorRecuperacaoAplicativos _monitor;
    private readonly ControladorProcessosEAgentes _controlador;
    private readonly Dictionary<Guid, string> _falhasTransitoriasAgendamento = [];

    public AgendadorLegadoAplicativos(
        EstadoInternoAplicativosEAgentes estado,
        IGerenciadorProcessos processos,
        IRelogio relogio,
        MonitorRecuperacaoAplicativos monitor,
        ControladorProcessosEAgentes controlador)
    {
        _estado = estado ?? throw new ArgumentNullException(nameof(estado));
        _processos = processos ?? throw new ArgumentNullException(nameof(processos));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
        _controlador = controlador ?? throw new ArgumentNullException(nameof(controlador));
    }

    public bool AgendadorLegadoAtivo { get; set; } = true;

    public IReadOnlyList<AgendamentoAplicativo> ListarAgendamentosLegadosPendentes()
        => _estado.ObterEstadoAtual().Agendamentos
            .Where(a => !a.Executado && !a.Cancelado && !a.Disparando && !a.Migrado)
            .ToArray();

    public void MarcarAgendamentosLegadosMigrados(IEnumerable<Guid> ids)
    {
        var alvo = ids.ToHashSet();
        if (alvo.Count == 0)
        {
            return;
        }

        lock (_estado.Trava)
        {
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
            _estado.Repositorio.Salvar(estado with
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

    public (ResultadoOperacaoAplicativo Resultado, AgendamentoAplicativo? Agendamento) AgendarAplicativo(
        string? identificadorApp,
        TipoAcaoAgendamentoAplicativo tipoAcao,
        DateTimeOffset executarEmUtc)
    {
        if (!CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(identificadorApp, out var app))
        {
            _estado.RegistrarRejeicaoForaDaAllowlist("agendar", identificadorApp);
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

        lock (_estado.Trava)
        {
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
            var lista = estado.Agendamentos.Append(agendamento).ToArray();
            _estado.Repositorio.Salvar(estado with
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

    public (ResultadoOperacaoAplicativo Resultado, AgendamentoAplicativo? Agendamento) AgendarAplicativoEm(
        string? identificadorApp,
        TipoAcaoAgendamentoAplicativo tipoAcao,
        TimeSpan aposAgora)
        => AgendarAplicativo(identificadorApp, tipoAcao, _relogio.AgoraUtc.ToUniversalTime().Add(aposAgora));

    public ResultadoOperacaoAplicativo ConfirmarAgendamentoRecente(Guid agendamentoId)
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        lock (_estado.Trava)
        {
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
            var alvo = estado.Agendamentos.FirstOrDefault(a => a.Id == agendamentoId && !a.Cancelado && !a.Executado);
            if (alvo is null)
            {
                return ResultadoOperacaoAplicativo.Falha("Agendamento pendente não encontrado.");
            }

            var atualizados = estado.Agendamentos
                .Select(a => a.Id == agendamentoId ? a with { ConfirmadoEmUtc = agora } : a)
                .ToArray();

            _estado.Repositorio.Salvar(estado with
            {
                Agendamentos = atualizados,
                AtualizadoEmUtc = agora
            });

            return ResultadoOperacaoAplicativo.Ok(
                $"Confirmação recente registrada para o agendamento de '{CatalogoAplicativosAutorizados.ObterNomeExibicao(alvo.Aplicativo)}' (válida por {GerenciadorAplicativosEAgentes.ValidadeConfirmacaoPadrao.TotalSeconds:0}s).",
                [alvo.Aplicativo]);
        }
    }

    public ResultadoOperacaoAplicativo CancelarAgendamento(Guid agendamentoId)
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        lock (_estado.Trava)
        {
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
            var alvo = estado.Agendamentos.FirstOrDefault(a => a.Id == agendamentoId && !a.Cancelado && !a.Executado);
            if (alvo is null)
            {
                return ResultadoOperacaoAplicativo.Falha("Agendamento pendente não encontrado.");
            }

            var atualizados = estado.Agendamentos
                .Select(a => a.Id == agendamentoId ? a with { Cancelado = true } : a)
                .ToArray();

            _estado.Repositorio.Salvar(estado with
            {
                Agendamentos = atualizados,
                AtualizadoEmUtc = agora
            });

            return ResultadoOperacaoAplicativo.Ok("Agendamento de aplicativo cancelado.");
        }
    }

    public async Task ProcessarAgendamentosVencidosAsync(
        List<AlertaMonitoramentoAplicativo> alertas,
        DateTimeOffset agora,
        CancellationToken cancellationToken)
    {
        if (!AgendadorLegadoAtivo)
        {
            return; // N6: o agendador protegido é o único agendador de aplicativos ativo.
        }

        var agendamentosVencidos = _estado.ObterEstadoAtual().Agendamentos
            .Where(a => !a.Executado && !a.Cancelado && !a.Disparando && !a.Migrado && a.ExecutarEmUtc <= agora)
            .ToArray();

        foreach (var agendamento in agendamentosVencidos)
        {
            var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(agendamento.Aplicativo);
            var tipoTexto = agendamento.TipoAcao == TipoAcaoAgendamentoAplicativo.Abrir ? "abertura" : "fechamento";
            var atraso = agora - agendamento.ExecutarEmUtc;

            // Fora da tolerância: nunca executa (nem em bloco após longa indisponibilidade); avisa uma única vez.
            if (atraso > GerenciadorAplicativosEAgentes.ToleranciaAgendamentoAtrasado)
            {
                string? ultimaFalha;
                lock (_estado.Trava)
                {
                    _falhasTransitoriasAgendamento.Remove(agendamento.Id, out ultimaFalha);
                }

                var sufixoFalha = string.IsNullOrWhiteSpace(ultimaFalha) ? string.Empty : $" Última falha: {ultimaFalha}";
                var avisoAtraso =
                    $"Agendamento de {tipoTexto} de '{nome}' NÃO executado por atraso ({atraso.TotalMinutes:0} min; tolerância de {GerenciadorAplicativosEAgentes.ToleranciaAgendamentoAtrasado.TotalMinutes:0} min). O aplicativo foi mantido como estava.{sufixoFalha}";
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
                _monitor.RemoverFechamentoVoluntario(agendamento.Aplicativo);
                _monitor.ResetarTentativasRecuperacao(agendamento.Aplicativo);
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
                && (agora - agendamento.ConfirmadoEmUtc.Value) <= GerenciadorAplicativosEAgentes.ValidadeConfirmacaoPadrao;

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
            var resFechar = await _controlador.FecharAplicativoTipadoAsync(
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

    public IReadOnlyList<AlertaMonitoramentoAplicativo> MarcarAgendamentosInterrompidos()
    {
        var alertas = new List<AlertaMonitoramentoAplicativo>();
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        lock (_estado.Trava)
        {
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
            var interrompidos = estado.Agendamentos.Where(a => a.Disparando && !a.Executado && !a.Cancelado).ToArray();
            if (interrompidos.Length == 0)
            {
                return alertas;
            }

            var ids = interrompidos.Select(a => a.Id).ToHashSet();
            _estado.Repositorio.Salvar(estado with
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

    private void DefinirAgendamentoDisparando(Guid id, bool disparando)
    {
        lock (_estado.Trava)
        {
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
            _estado.Repositorio.Salvar(estado with
            {
                Agendamentos = estado.Agendamentos
                    .Select(a => a.Id == id ? a with { Disparando = disparando } : a)
                    .ToArray(),
                AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
            });
        }
    }

    private void RegistrarFalhaTransitoriaAgendamento(Guid id, string mensagem)
    {
        lock (_estado.Trava)
        {
            _falhasTransitoriasAgendamento[id] = mensagem;
        }
    }

    private void LimparFalhaTransitoriaAgendamento(Guid id)
    {
        lock (_estado.Trava)
        {
            _falhasTransitoriasAgendamento.Remove(id);
        }
    }

    private void MarcarAgendamentoProcessado(Guid agendamentoId, string? ultimoAviso, bool naoExecutadoPorAtraso = false)
    {
        lock (_estado.Trava)
        {
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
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

            _estado.Repositorio.Salvar(estado with
            {
                Agendamentos = atualizados,
                AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
            });
        }
    }
}
