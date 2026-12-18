using NotebookBot.Core.Energia;

namespace NotebookBot.Core.Automacoes;

/// <summary>
/// Avalia a máquina de estados compare-and-set de cinco estados do agendador protegido (N6).
/// </summary>
internal sealed class AvaliadorCicloAgendamentos
{
    private static readonly EstadoAgendamentoProtegido[] EstadosDeEspera =
    [
        EstadoAgendamentoProtegido.Pendente,
        EstadoAgendamentoProtegido.AguardandoConclusao,
        EstadoAgendamentoProtegido.AguardandoPrazo,
        EstadoAgendamentoProtegido.AguardandoAutorizacao,
        EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao
    ];

    private readonly RepositorioEstadoAgendamentosInterno _estado;
    private readonly IDetectorAtividade _detector;
    private readonly IExecutorAcoesEnergiaAgendadas _acoesEnergia;
    private readonly ValidadorECriadorAgendamentos _validador;
    private readonly ExecutorAcoesAgendadas _executor;

    public AvaliadorCicloAgendamentos(
        RepositorioEstadoAgendamentosInterno estado,
        IDetectorAtividade detector,
        IExecutorAcoesEnergiaAgendadas acoesEnergia,
        ValidadorECriadorAgendamentos validador,
        ExecutorAcoesAgendadas executor)
    {
        _estado = estado ?? throw new ArgumentNullException(nameof(estado));
        _detector = detector ?? throw new ArgumentNullException(nameof(detector));
        _acoesEnergia = acoesEnergia ?? throw new ArgumentNullException(nameof(acoesEnergia));
        _validador = validador ?? throw new ArgumentNullException(nameof(validador));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    }

    public async Task<IReadOnlyList<string>> AvaliarCicloAsync(DateTimeOffset agoraUtc, CancellationToken cancellationToken = default)
    {
        await _estado.Ciclo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var agora = agoraUtc.ToUniversalTime();
            var avisos = new List<string>();
            var contexto = new ContextoCiclo(agora);

            foreach (var id in _estado.ListarAtivos().Select(a => a.Id).ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ag = _estado.ObterPorGuid(id);
                if (ag is null || ag.EhTerminal)
                {
                    continue;
                }

                try
                {
                    switch (ag.Estado)
                    {
                        case EstadoAgendamentoProtegido.Pendente:
                            await TratarPendenteAsync(ag, contexto, avisos, cancellationToken).ConfigureAwait(false);
                            break;
                        case EstadoAgendamentoProtegido.AguardandoConclusao:
                            await TratarAguardandoConclusaoAsync(ag, contexto, avisos, cancellationToken).ConfigureAwait(false);
                            break;
                        case EstadoAgendamentoProtegido.AguardandoPrazo:
                            await TratarAguardandoPrazoAsync(ag, contexto, avisos, cancellationToken).ConfigureAwait(false);
                            break;
                        case EstadoAgendamentoProtegido.AguardandoAutorizacao:
                        case EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao:
                            TratarAguardandoDecisao(ag, agora, avisos);
                            break;
                        case EstadoAgendamentoProtegido.Disparando:
                            TratarDisparando(ag, agora, avisos);
                            break;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var motivo = $"Falha inesperada ao avaliar o agendamento ({ex.GetType().Name}). Nada foi executado.";
                    var falhou = _estado.AtualizarSe(
                        ag.Id,
                        a => EstadosDeEspera.Contains(a.Estado),
                        a => RepositorioEstadoAgendamentosInterno.ComTransicao(
                            a with { UltimoAvisoPtBr = motivo },
                            EstadoAgendamentoProtegido.Falhou,
                            motivo,
                            agora));
                    if (falhou is not null)
                    {
                        _estado.Avisar(avisos, $"Agendamento {ag.IdCurto} FALHOU: {motivo}");
                    }
                }
            }

            return avisos;
        }
        finally
        {
            _estado.Ciclo.Release();
        }
    }

    private async Task TratarPendenteAsync(AgendamentoProtegido ag, ContextoCiclo ctx, List<string> avisos, CancellationToken ct)
    {
        var agora = ctx.Agora;
        RelatorioAtividade? relatorio = null;

        if (ag.Gatilho == GatilhoAgendamento.QuandoAgentesTerminarem)
        {
            if (agora - ag.ConfirmadoEmUtc >= GerenciadorAgendamentosProtegidos.LimiteEspera)
            {
                var m = $"Limite de espera de {GerenciadorAgendamentosProtegidos.LimiteEspera.TotalHours:0} h atingido sem confirmar o término dos agentes; cancelado e nada foi executado.";
                if (_estado.Transicionar(ag, EstadoAgendamentoProtegido.Cancelado, m, agora) is not null)
                {
                    _estado.Avisar(avisos, $"Agendamento {ag.IdCurto} cancelado: {m}");
                }

                return;
            }

            relatorio = await ctx.ObterRelatorioAsync(_detector, ct).ConfigureAwait(false);
            if (relatorio.AgentesConfirmadamenteEncerrados == true)
            {
                var ciclos = ag.CiclosOciososConsecutivos + 1;
                var atualizado = _estado.AtualizarSe(
                    ag.Id,
                    a => a.Estado == EstadoAgendamentoProtegido.Pendente,
                    a => a with { CiclosOciososConsecutivos = ciclos >= GerenciadorAgendamentosProtegidos.CiclosEstabilidade ? 0 : ciclos });
                if (atualizado is null || ciclos < GerenciadorAgendamentosProtegidos.CiclosEstabilidade)
                {
                    return;
                }

                ag = atualizado;
            }
            else
            {
                var avisarDesconhecido = relatorio.AgentesConfirmadamenteEncerrados is null && !ag.AvisoDesconhecidoEnviado;
                if (ag.CiclosOciososConsecutivos != 0 || avisarDesconhecido)
                {
                    var atualizado = _estado.AtualizarSe(ag.Id, a => a.Estado == EstadoAgendamentoProtegido.Pendente, a => a with
                    {
                        CiclosOciososConsecutivos = 0,
                        AvisoDesconhecidoEnviado = a.AvisoDesconhecidoEnviado || avisarDesconhecido
                    });
                    if (atualizado is null)
                    {
                        return;
                    }
                }

                if (avisarDesconhecido)
                {
                    _estado.Avisar(
                        avisos,
                        $"Agendamento {ag.IdCurto}: não foi possível confirmar o término dos agentes ({FormatadorAgendamentosProtegidos.JuntarFontes(relatorio)}). " +
                        $"O estado desconhecido NÃO conta como concluído: nada será executado até haver confirmação. Cancele com /cancelaragendamento {ag.IdCurto}.");
                }

                return;
            }
        }
        else
        {
            if (ag.ExecutarEmUtc is null || agora < ag.ExecutarEmUtc.Value)
            {
                return;
            }

            var atraso = agora - ag.ExecutarEmUtc.Value;
            if (atraso > GerenciadorAgendamentosProtegidos.ToleranciaAtraso)
            {
                var m = $"O horário passou há {Math.Floor(atraso.TotalMinutes):0} min (tolerância de {GerenciadorAgendamentosProtegidos.ToleranciaAtraso.TotalMinutes:0} min). Nada foi executado.";
                ColocarEmAtraso(ag, agora, m, avisos);
                return;
            }
        }

        await AoDisparoAsync(ag, ctx, relatorio, avisos, ct).ConfigureAwait(false);
    }

    private void ColocarEmAtraso(AgendamentoProtegido ag, DateTimeOffset agora, string motivo, List<string> avisos)
    {
        var atualizado = _estado.AtualizarSe(
            ag.Id,
            a => EstadosDeEspera.Contains(a.Estado) && a.Estado != EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao,
            a => RepositorioEstadoAgendamentosInterno.ComTransicao(
                a with { AutorizacaoSolicitadaEmUtc = null, UltimoAvisoPtBr = motivo },
                EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao,
                motivo,
                agora));
        if (atualizado is null)
        {
            return;
        }

        _estado.Avisar(
            avisos,
            $"Agendamento {ag.IdCurto} ({FormatadorAgendamentosProtegidos.DescreverAcao(ag)}) ATRASADO: {motivo} " +
            $"Para executar agora envie /autorizar {ag.IdCurto} (exige confirmação de {AvaliadorExpiracaoComandos.LimiteExpiracaoPadrao.TotalSeconds:0} s); " +
            $"para descartar envie /cancelaragendamento {ag.IdCurto}. Sem resposta em {GerenciadorAgendamentosProtegidos.PrazoAutorizacao.TotalMinutes:0} min após este aviso será cancelado.",
            ag.Id,
            TipoAvisoAgendamento.PedidoAutorizacao);
    }

    private async Task AoDisparoAsync(
        AgendamentoProtegido ag,
        ContextoCiclo ctx,
        RelatorioAtividade? relatorio,
        List<string> avisos,
        CancellationToken ct)
    {
        var agora = ctx.Agora;

        if (ag.Acao == AcaoAgendamento.AbrirAplicativo)
        {
            AdicionarSePreenchido(avisos, await _executor.ExecutarAsync(ag, agora, "Horário chegou.", ctx, ct).ConfigureAwait(false));
            return;
        }

        if (ag.Acao == AcaoAgendamento.FecharAplicativo)
        {
            // D5 19: fechamento agendado sempre pede autorização no horário, qualquer que seja a política.
            SolicitarAutorizacao(ag, agora, "Fechamento de aplicativo sempre exige autorização no horário (D5).", avisos);
            return;
        }

        relatorio ??= await ctx.ObterRelatorioAsync(_detector, ct).ConfigureAwait(false);
        if (relatorio.Estado == EstadoAtividade.Ociosa)
        {
            AdicionarSePreenchido(avisos, await _executor.ExecutarAsync(ag, agora, "Nenhum trabalho ativo detectado.", ctx, ct).ConfigureAwait(false));
            return;
        }

        var descricao = FormatadorAgendamentosProtegidos.DescreverAtividade(relatorio);
        switch (ag.Politica)
        {
            case PoliticaAgendamento.Cancelar:
            {
                var m = $"{descricao} Política 'cancelar': a ação foi cancelada e nada foi executado.";
                if (_estado.Transicionar(ag, EstadoAgendamentoProtegido.Cancelado, m, agora) is not null)
                {
                    _estado.Avisar(avisos, $"Agendamento {ag.IdCurto} ({FormatadorAgendamentosProtegidos.DescreverAcao(ag)}) cancelado. {m}");
                }

                break;
            }

            case PoliticaAgendamento.AguardarConclusao:
            {
                var m = $"{descricao} Aguardando a conclusão (executa após {GerenciadorAgendamentosProtegidos.CiclosEstabilidade} ciclos sem trabalho; limite de {GerenciadorAgendamentosProtegidos.LimiteEspera.TotalHours:0} h).";
                var estadoAntes = ag.Estado;
                var atualizado = _estado.AtualizarSe(
                    ag.Id,
                    a => a.Estado == estadoAntes,
                    a => RepositorioEstadoAgendamentosInterno.ComTransicao(
                        a with { InicioEsperaUtc = agora, CiclosOciososConsecutivos = 0, UltimoAvisoPtBr = m },
                        EstadoAgendamentoProtegido.AguardandoConclusao,
                        m,
                        agora));
                if (atualizado is not null)
                {
                    _estado.Avisar(avisos, $"Agendamento {ag.IdCurto} ({FormatadorAgendamentosProtegidos.DescreverAcao(ag)}): {m} Cancele com /cancelaragendamento {ag.IdCurto}.");
                }

                break;
            }

            case PoliticaAgendamento.AguardarPrazoEHibernar:
            {
                var prazo = ag.PrazoHibernacao ?? GerenciadorAgendamentosProtegidos.PrazoHibernacaoPadrao;
                var m = $"{descricao} Aguardando até {prazo.TotalMinutes:0} min; se o trabalho não terminar, o notebook será HIBERNADO (nunca desligado).";
                var estadoAntes = ag.Estado;
                var atualizado = _estado.AtualizarSe(
                    ag.Id,
                    a => a.Estado == estadoAntes,
                    a => RepositorioEstadoAgendamentosInterno.ComTransicao(
                        a with { InicioEsperaUtc = agora, PrazoExpiraEmUtc = agora.Add(prazo), CiclosOciososConsecutivos = 0, UltimoAvisoPtBr = m },
                        EstadoAgendamentoProtegido.AguardandoPrazo,
                        m,
                        agora));
                if (atualizado is not null)
                {
                    _estado.Avisar(avisos, $"Agendamento {ag.IdCurto} ({FormatadorAgendamentosProtegidos.DescreverAcao(ag)}): {m} Cancele com /cancelaragendamento {ag.IdCurto}.");
                }

                break;
            }

            default:
                SolicitarAutorizacao(ag, agora, descricao, avisos);
                break;
        }
    }

    private void SolicitarAutorizacao(AgendamentoProtegido ag, DateTimeOffset agora, string motivo, List<string> avisos)
    {
        // O prazo de 15 min só começa a contar quando o pedido for enviado com sucesso (MarcarAvisoEnviado).
        var atualizado = _estado.AtualizarSe(
            ag.Id,
            a => EstadosDeEspera.Contains(a.Estado)
                && a.Estado is not (EstadoAgendamentoProtegido.AguardandoAutorizacao or EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao),
            a => RepositorioEstadoAgendamentosInterno.ComTransicao(
                a with { AutorizacaoSolicitadaEmUtc = null, UltimoAvisoPtBr = motivo },
                EstadoAgendamentoProtegido.AguardandoAutorizacao,
                motivo,
                agora));
        if (atualizado is null)
        {
            return;
        }

        // D20: sem botão de execução de longa validade. Só orienta comandos; /autorizar passa pela confirmação crítica de 60 s.
        _estado.Avisar(
            avisos,
            $"Agendamento {ag.IdCurto} ({FormatadorAgendamentosProtegidos.DescreverAcao(ag)}) aguarda sua autorização: {motivo} " +
            $"Para executar agora envie /autorizar {ag.IdCurto} (exige confirmação de {AvaliadorExpiracaoComandos.LimiteExpiracaoPadrao.TotalSeconds:0} s); " +
            $"para cancelar envie /cancelaragendamento {ag.IdCurto}. Sem resposta em {GerenciadorAgendamentosProtegidos.PrazoAutorizacao.TotalMinutes:0} min após este aviso será cancelado e nada será executado.",
            ag.Id,
            TipoAvisoAgendamento.PedidoAutorizacao);
    }

    private async Task TratarAguardandoConclusaoAsync(AgendamentoProtegido ag, ContextoCiclo ctx, List<string> avisos, CancellationToken ct)
    {
        var agora = ctx.Agora;
        if (agora - (ag.InicioEsperaUtc ?? ag.ConfirmadoEmUtc) >= GerenciadorAgendamentosProtegidos.LimiteEspera)
        {
            var m = $"Limite de espera de {GerenciadorAgendamentosProtegidos.LimiteEspera.TotalHours:0} h atingido com trabalho ativo ou desconhecido; cancelado e nada foi executado.";
            if (_estado.Transicionar(ag, EstadoAgendamentoProtegido.Cancelado, m, agora) is not null)
            {
                _estado.Avisar(avisos, $"Agendamento {ag.IdCurto} ({FormatadorAgendamentosProtegidos.DescreverAcao(ag)}) cancelado: {m}");
            }

            return;
        }

        var relatorio = await ctx.ObterRelatorioAsync(_detector, ct).ConfigureAwait(false);
        var ciclos = relatorio.Estado == EstadoAtividade.Ociosa ? ag.CiclosOciososConsecutivos + 1 : 0; // desconhecido não conta
        var atualizado = _estado.AtualizarSe(ag.Id, a => a.Estado == EstadoAgendamentoProtegido.AguardandoConclusao, a => a with { CiclosOciososConsecutivos = ciclos });
        if (atualizado is not null && ciclos >= GerenciadorAgendamentosProtegidos.CiclosEstabilidade)
        {
            AdicionarSePreenchido(
                avisos,
                await _executor.ExecutarAsync(atualizado, agora, $"Trabalho concluído ({ciclos} ciclos consecutivos sem atividade).", ctx, ct).ConfigureAwait(false));
        }
    }

    private async Task TratarAguardandoPrazoAsync(AgendamentoProtegido ag, ContextoCiclo ctx, List<string> avisos, CancellationToken ct)
    {
        var agora = ctx.Agora;

        // A7: prazo vencido durante parada/suspensão segue a mesma tolerância de 5 min; acima disso pede decisão.
        if (ag.PrazoExpiraEmUtc is { } expira && agora - expira > GerenciadorAgendamentosProtegidos.ToleranciaAtraso)
        {
            var m = $"O prazo de espera venceu há {Math.Floor((agora - expira).TotalMinutes):0} min (tolerância de {GerenciadorAgendamentosProtegidos.ToleranciaAtraso.TotalMinutes:0} min) enquanto o serviço estava parado ou o notebook suspenso. Nada foi executado.";
            ColocarEmAtraso(ag, agora, m, avisos);
            return;
        }

        var relatorio = await ctx.ObterRelatorioAsync(_detector, ct).ConfigureAwait(false);
        var ciclos = relatorio.Estado == EstadoAtividade.Ociosa ? ag.CiclosOciososConsecutivos + 1 : 0;
        var atualizado = _estado.AtualizarSe(ag.Id, a => a.Estado == EstadoAgendamentoProtegido.AguardandoPrazo, a => a with { CiclosOciososConsecutivos = ciclos });
        if (atualizado is null)
        {
            return;
        }

        ag = atualizado;
        if (ciclos >= GerenciadorAgendamentosProtegidos.CiclosEstabilidade)
        {
            AdicionarSePreenchido(
                avisos,
                await _executor.ExecutarAsync(ag, agora, $"Trabalho concluído dentro do prazo ({ciclos} ciclos sem atividade).", ctx, ct).ConfigureAwait(false));
            return;
        }

        if (ag.PrazoExpiraEmUtc is null || agora < ag.PrazoExpiraEmUtc.Value)
        {
            return;
        }

        if (!await _validador.HibernacaoDisponivelAsync(ct).ConfigureAwait(false))
        {
            const string m = "Prazo esgotado, mas a hibernação está indisponível no Windows: ação cancelada. O notebook NÃO foi desligado (hibernação nunca vira desligamento).";
            if (_estado.Transicionar(ag, EstadoAgendamentoProtegido.Cancelado, m, agora) is not null)
            {
                _estado.Avisar(avisos, $"Agendamento {ag.IdCurto} cancelado: {m}");
            }

            return;
        }

        AdicionarSePreenchido(
            avisos,
            await _executor.ExecutarAsync(
                ag, agora, "Prazo esgotado com trabalho ativo ou desconhecido: hibernando.", ctx, ct,
                acaoEfetiva: AcaoAgendamento.Hibernar).ConfigureAwait(false));
    }

    private void TratarAguardandoDecisao(AgendamentoProtegido ag, DateTimeOffset agora, List<string> avisos)
    {
        // O prazo só conta a partir do envio bem-sucedido do pedido (AutorizacaoSolicitadaEmUtc é preenchido então).
        if (ag.AutorizacaoSolicitadaEmUtc is not { } inicio || agora - inicio < GerenciadorAgendamentosProtegidos.PrazoAutorizacao)
        {
            return;
        }

        var m = $"Sem resposta em {GerenciadorAgendamentosProtegidos.PrazoAutorizacao.TotalMinutes:0} min: agendamento cancelado e nada foi executado.";
        if (_estado.Transicionar(ag, EstadoAgendamentoProtegido.Cancelado, m, agora) is not null)
        {
            _estado.Avisar(avisos, $"Agendamento {ag.IdCurto} ({FormatadorAgendamentosProtegidos.DescreverAcao(ag)}): {m}");
        }
    }

    private void TratarDisparando(AgendamentoProtegido ag, DateTimeOffset agora, List<string> avisos)
    {
        if (ag.ContagemEnergiaId is not { } contagemId)
        {
            return;
        }

        var falha = _executor.AplicarResultadoContagem(contagemId);
        if (falha is not null)
        {
            avisos.Add(falha); // já enfileirado por AplicarResultadoContagem
            return;
        }

        var pendente = _acoesEnergia.ObterContagemPendente();
        var mesma = pendente is not null && pendente.Id == contagemId;
        if (mesma && pendente!.Cancelado)
        {
            Cancelada();
            return;
        }

        if (mesma)
        {
            return; // em contagem ou executando (resultado ainda não conhecido)
        }

        if (!_executor.TemResultadoContagem(contagemId))
        {
            Cancelada(); // substituída sem ter sido executada: só ocorre após cancelamento
        }

        // Com resultado de sucesso, o sistema está desligando/reiniciando: segue Disparando até RecuperarAposInicioAsync.

        void Cancelada()
        {
            const string m = "A contagem regressiva de 30 s foi cancelada; nada foi executado.";
            var cancelado = _estado.AtualizarSe(
                ag.Id,
                a => a.Estado == EstadoAgendamentoProtegido.Disparando,
                a => RepositorioEstadoAgendamentosInterno.ComTransicao(
                    a with { UltimoAvisoPtBr = m },
                    EstadoAgendamentoProtegido.Cancelado,
                    m,
                    agora));
            if (cancelado is not null)
            {
                _estado.Avisar(avisos, $"Agendamento {ag.IdCurto} ({FormatadorAgendamentosProtegidos.DescreverAcao(ag)}): {m}");
            }
        }
    }

    private static void AdicionarSePreenchido(List<string> avisos, string aviso)
    {
        if (!string.IsNullOrEmpty(aviso))
        {
            avisos.Add(aviso);
        }
    }

    internal sealed class ContextoCiclo(DateTimeOffset agora)
    {
        private RelatorioAtividade? _relatorio;
        public DateTimeOffset Agora { get; } = agora;
        public bool EnergiaDisparada { get; private set; }

        public void MarcarEnergiaDisparada() => EnergiaDisparada = true;

        public async Task<RelatorioAtividade> ObterRelatorioAsync(IDetectorAtividade detector, CancellationToken ct)
        {
            if (_relatorio is not null)
            {
                return _relatorio;
            }

            try
            {
                _relatorio = await detector.AvaliarAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _relatorio = new RelatorioAtividade(
                    EstadoAtividade.Desconhecida,
                    [],
                    ["falha ao consultar o detector de atividade"],
                    ["arquivos não salvos"],
                    AgentesEmExecucao: false,
                    AgentesConfirmadamenteEncerrados: null,
                    SegundosOciosoSessao: null,
                    AvaliadoEmUtc: Agora);
            }

            return _relatorio;
        }
    }
}
