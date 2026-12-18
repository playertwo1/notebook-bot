using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Automacoes;

/// <summary>
/// Valida solicitações, gerencia propostas de confirmação crítica, cria agendamentos protegidos
/// e migra agendamentos legados da N5.
/// </summary>
internal sealed class ValidadorECriadorAgendamentos
{
    private readonly RepositorioEstadoAgendamentosInterno _estado;
    private readonly IControleEnergia _controleEnergia;
    private readonly IControladorAplicativosAgendados _aplicativos;
    private readonly FormatadorAgendamentosProtegidos _formatador;
    private readonly Dictionary<string, PropostaAgendamento> _propostas = new(StringComparer.OrdinalIgnoreCase);

    public ValidadorECriadorAgendamentos(
        RepositorioEstadoAgendamentosInterno estado,
        IControleEnergia controleEnergia,
        IControladorAplicativosAgendados aplicativos,
        FormatadorAgendamentosProtegidos formatador)
    {
        _estado = estado ?? throw new ArgumentNullException(nameof(estado));
        _controleEnergia = controleEnergia ?? throw new ArgumentNullException(nameof(controleEnergia));
        _aplicativos = aplicativos ?? throw new ArgumentNullException(nameof(aplicativos));
        _formatador = formatador ?? throw new ArgumentNullException(nameof(formatador));
    }

    public async Task<string?> ValidarSolicitacaoAsync(SolicitacaoAgendamento s, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(s);
        var agora = _estado.AgoraUtc;

        if (!Enum.IsDefined(s.Acao) || !Enum.IsDefined(s.Gatilho) || !Enum.IsDefined(s.Politica))
        {
            return "Ação, gatilho ou política de agendamento inválidos.";
        }

        var ehApp = s.Acao is AcaoAgendamento.AbrirAplicativo or AcaoAgendamento.FecharAplicativo;
        if (ehApp)
        {
            if (s.Aplicativo is null || s.Aplicativo == AplicativoSessaoAutorizado.Nenhum
                || CatalogoAplicativosAutorizados.ObterDefinicao(s.Aplicativo.Value) is null)
            {
                return "Aplicativo não autorizado para agendamento.";
            }

            if (s.Gatilho == GatilhoAgendamento.QuandoAgentesTerminarem)
            {
                return "Agendamentos de aplicativos aceitam apenas horário (HH:mm) ou intervalo (em 30m).";
            }
        }
        else if (s.Aplicativo is not null)
        {
            return "Ações de energia não aceitam aplicativo.";
        }

        if (s.Gatilho == GatilhoAgendamento.QuandoAgentesTerminarem)
        {
            if (s.ExecutarEmUtc is not null)
            {
                return "O gatilho 'quando-agentes-terminarem' não tem horário.";
            }
        }
        else
        {
            if (s.ExecutarEmUtc is null || s.ExecutarEmUtc.Value.ToUniversalTime() <= agora)
            {
                return "O horário agendado deve estar no futuro.";
            }

            if (s.ExecutarEmUtc.Value.ToUniversalTime() - agora > GerenciadorAgendamentosProtegidos.HorizonteMaximo)
            {
                return $"O horário agendado deve estar dentro de {GerenciadorAgendamentosProtegidos.HorizonteMaximo.TotalDays:0} dias.";
            }
        }

        if (s.Politica == PoliticaAgendamento.AguardarPrazoEHibernar && !ehApp)
        {
            var prazo = s.PrazoHibernacao ?? GerenciadorAgendamentosProtegidos.PrazoHibernacaoPadrao;
            if (prazo < GerenciadorAgendamentosProtegidos.PrazoHibernacaoMinimo
                || prazo > GerenciadorAgendamentosProtegidos.PrazoHibernacaoMaximo)
            {
                return $"O prazo deve ficar entre {GerenciadorAgendamentosProtegidos.PrazoHibernacaoMinimo.TotalMinutes:0} min e {GerenciadorAgendamentosProtegidos.PrazoHibernacaoMaximo.TotalHours:0} h.";
            }

            if (!await HibernacaoDisponivelAsync(cancellationToken).ConfigureAwait(false))
            {
                return "Hibernação indisponível no Windows agora: a política 'prazo' foi recusada (o bot nunca troca hibernação por desligamento).";
            }
        }

        if (_estado.ListarAtivos().Count >= GerenciadorAgendamentosProtegidos.MaximoAgendamentosAtivos)
        {
            return $"Limite de {GerenciadorAgendamentosProtegidos.MaximoAgendamentosAtivos} agendamentos ativos atingido. Cancele algum antes de criar outro.";
        }

        return null;
    }

    public async Task<bool> HibernacaoDisponivelAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _controleEnergia.ConsultarDisponibilidadeHibernacaoAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    public PropostaAgendamento RegistrarProposta(long usuarioId, SolicitacaoAgendamento solicitacao)
    {
        ArgumentNullException.ThrowIfNull(solicitacao);
        var agora = _estado.AgoraUtc;
        var normalizada = Normalizar(solicitacao);
        PropostaAgendamento proposta;
        lock (_estado.Trava)
        {
            foreach (var vencida in _propostas
                .Where(p => agora - p.Value.CriadaEmUtc > GerenciadorAgendamentosProtegidos.ValidadeProposta)
                .Select(p => p.Key)
                .ToArray())
            {
                _propostas.Remove(vencida);
            }

            string id;
            do
            {
                id = Guid.NewGuid().ToString("N")[..6];
            }
            while (_propostas.ContainsKey(id));

            proposta = new PropostaAgendamento(id, usuarioId, normalizada, agora, _formatador.Resumir(normalizada));
            _propostas[id] = proposta;
        }

        return proposta;
    }

    public async Task<ResultadoAgendamentoProtegido> ConfirmarPropostaAsync(
        string idProposta,
        long usuarioId,
        CancellationToken cancellationToken = default)
    {
        PropostaAgendamento? proposta;
        lock (_estado.Trava)
        {
            if (string.IsNullOrWhiteSpace(idProposta) || !_propostas.Remove(idProposta.Trim(), out proposta))
            {
                return ResultadoAgendamentoProtegido.Falha("Proposta de agendamento não encontrada ou já utilizada. Envie o comando novamente.");
            }
        }

        if (proposta.UsuarioId != usuarioId)
        {
            return ResultadoAgendamentoProtegido.Falha("Proposta de agendamento pertence a outro usuário e foi descartada.");
        }

        if (_estado.AgoraUtc - proposta.CriadaEmUtc > GerenciadorAgendamentosProtegidos.ValidadeProposta)
        {
            return ResultadoAgendamentoProtegido.Falha("Proposta de agendamento expirada. Envie o comando novamente.");
        }

        return await CriarAsync(proposta.Solicitacao, usuarioId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ResultadoAgendamentoProtegido> CriarAsync(
        SolicitacaoAgendamento solicitacao,
        long usuarioId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(solicitacao);
        if (usuarioId <= 0)
        {
            return ResultadoAgendamentoProtegido.Falha("Usuário inválido para o agendamento.");
        }

        var s = Normalizar(solicitacao);
        var erro = await ValidarSolicitacaoAsync(s, cancellationToken).ConfigureAwait(false);
        if (erro is not null)
        {
            return ResultadoAgendamentoProtegido.Falha(erro);
        }

        var agora = _estado.AgoraUtc;
        AgendamentoProtegido criado;
        lock (_estado.Trava)
        {
            var estado = _estado.CarregarOuCriarPadraoSobTrava();
            criado = NovoAgendamento(estado, s, usuarioId, agora, agora, "Criado e confirmado pelo dono (confirmação crítica).");
            _estado.SalvarSobTrava(estado with
            {
                Agendamentos = [.. estado.Agendamentos, criado],
                AtualizadoEmUtc = agora
            });
        }

        _estado.SinalizarPainel($"Agendamento {criado.IdCurto} criado.");
        return ResultadoAgendamentoProtegido.Ok(
            $"Agendamento {criado.IdCurto} criado: {_formatador.Resumir(s)} Cancele com /cancelaragendamento {criado.IdCurto}.",
            criado);
    }

    public int MigrarAgendamentosLegados(long usuarioId)
    {
        _aplicativos.AgendadorLegadoAtivo = false; // N6: este agendador passa a ser o único em funcionamento
        if (usuarioId <= 0)
        {
            return 0;
        }

        var legados = _aplicativos.ListarAgendamentosLegadosPendentes();
        if (legados.Count == 0)
        {
            return 0;
        }

        var agora = _estado.AgoraUtc;
        var migrados = new List<Guid>();
        var criados = new List<string>();
        lock (_estado.Trava)
        {
            var estado = _estado.CarregarOuCriarPadraoSobTrava();
            var lista = estado.Agendamentos.ToList();
            foreach (var legado in legados)
            {
                var marca = $"Migrado do agendador legado da N5 (id {legado.Id.ToString("N")[..8]}).";
                migrados.Add(legado.Id);
                if (lista.Any(a => a.Historico.Any(h => h.MotivoPtBr == marca)))
                {
                    continue; // já migrado (queda entre gravar o novo e marcar o antigo)
                }

                var acao = legado.TipoAcao == TipoAcaoAgendamentoAplicativo.Abrir
                    ? AcaoAgendamento.AbrirAplicativo
                    : AcaoAgendamento.FecharAplicativo;
                var solicitacao = new SolicitacaoAgendamento(
                    acao, legado.Aplicativo, GatilhoAgendamento.HorarioFixo, legado.ExecutarEmUtc,
                    PoliticaAgendamento.SolicitarAutorizacao, null);
                var novo = NovoAgendamento(
                    new EstadoAgendamentosProtegidos(1, lista, agora), solicitacao, usuarioId, agora, legado.ConfirmadoEmUtc ?? agora, marca);
                lista.Add(novo);
                criados.Add($"{novo.IdCurto}: {FormatadorAgendamentosProtegidos.DescreverAcao(novo)}");
            }

            _estado.SalvarSobTrava(estado with { Agendamentos = lista, AtualizadoEmUtc = agora });
        }

        _aplicativos.MarcarAgendamentosLegadosMigrados(migrados);
        if (criados.Count > 0)
        {
            _estado.Enfileirar($"Agendamentos de aplicativos do agendador antigo migrados para o agendador protegido: {string.Join("; ", criados)}. Fechamentos sempre pedem autorização no horário.");
        }

        return migrados.Count;
    }

    private static AgendamentoProtegido NovoAgendamento(
        EstadoAgendamentosProtegidos estado,
        SolicitacaoAgendamento s,
        long usuarioId,
        DateTimeOffset criadoEm,
        DateTimeOffset confirmadoEm,
        string motivo)
    {
        string idCurto;
        do
        {
            idCurto = Guid.NewGuid().ToString("N")[..6];
        }
        while (estado.Agendamentos.Any(a => string.Equals(a.IdCurto, idCurto, StringComparison.OrdinalIgnoreCase)));

        return new AgendamentoProtegido(
            Id: Guid.NewGuid(),
            IdCurto: idCurto,
            Acao: s.Acao,
            Aplicativo: s.Aplicativo,
            Gatilho: s.Gatilho,
            ExecutarEmUtc: s.ExecutarEmUtc?.ToUniversalTime(),
            Politica: s.Politica,
            PrazoHibernacao: s.PrazoHibernacao,
            Estado: EstadoAgendamentoProtegido.Pendente,
            CriadoEmUtc: criadoEm,
            ConfirmadoEmUtc: confirmadoEm,
            UsuarioId: usuarioId,
            Historico: [new TransicaoAgendamento(criadoEm, EstadoAgendamentoProtegido.Pendente, motivo)]);
    }

    private static SolicitacaoAgendamento Normalizar(SolicitacaoAgendamento s)
    {
        var ehApp = s.Acao is AcaoAgendamento.AbrirAplicativo or AcaoAgendamento.FecharAplicativo;
        return s with
        {
            ExecutarEmUtc = s.ExecutarEmUtc?.ToUniversalTime(),
            PrazoHibernacao = s.Politica == PoliticaAgendamento.AguardarPrazoEHibernar && !ehApp
                ? s.PrazoHibernacao ?? GerenciadorAgendamentosProtegidos.PrazoHibernacaoPadrao
                : null
        };
    }
}
