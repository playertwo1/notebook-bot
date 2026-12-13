using System.Globalization;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Automacoes;

/// <summary>
/// Agendador protegido (N6.3, decisões N6.1 itens 1–10): ações de energia e de aplicativos só são executadas sem
/// intervenção quando o detector de atividade confirma ausência de trabalho; trabalho ativo ou desconhecido segue a
/// política escolhida (padrão: pedir autorização, com cancelamento automático em 15 min). Nunca substitui hibernação
/// indisponível por desligamento e nunca reexecuta uma ação que ficou em "Disparando" após reinício do serviço.
/// </summary>
public sealed class GerenciadorAgendamentosProtegidos : IFonteAgendamentosConfirmados
{
    /// <summary>Atraso máximo (serviço parado/notebook suspenso) para ainda executar sem perguntar (item 8).</summary>
    public static readonly TimeSpan ToleranciaAtraso = TimeSpan.FromMinutes(5);
    /// <summary>Prazo para o dono autorizar antes do cancelamento automático (item 1).</summary>
    public static readonly TimeSpan PrazoAutorizacao = TimeSpan.FromMinutes(15);
    /// <summary>Limite de espera da política AguardarConclusao e do gatilho "quando agentes terminarem" (item 3).</summary>
    public static readonly TimeSpan LimiteEspera = TimeSpan.FromHours(24);
    public static readonly TimeSpan PrazoHibernacaoPadrao = TimeSpan.FromMinutes(60);
    public static readonly TimeSpan PrazoHibernacaoMinimo = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan PrazoHibernacaoMaximo = TimeSpan.FromHours(24);
    public static readonly TimeSpan ValidadeProposta = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan HorizonteMaximo = TimeSpan.FromDays(30);
    /// <summary>Ciclos consecutivos de ausência de trabalho exigidos antes de executar (itens 3 e 7).</summary>
    public const int CiclosEstabilidade = 2;
    public const int MaximoAgendamentosAtivos = 20;
    public const string AvisoRetornoReinicio = "Windows voltou após reinício agendado";

    private readonly IRepositorioAgendamentosProtegidos _repositorio;
    private readonly IRelogio _relogio;
    private readonly IDetectorAtividade _detector;
    private readonly GerenciadorAcoesEnergia _acoesEnergia;
    private readonly IControleEnergia _controleEnergia;
    private readonly GerenciadorAplicativosEAgentes _aplicativos;
    private readonly Func<string> _obterPerfilAtivo;
    private readonly Func<bool> _obterModoAutonomoAtivo;
    private readonly object _trava = new();
    private readonly SemaphoreSlim _ciclo = new(1, 1);
    private readonly Dictionary<string, PropostaAgendamento> _propostas = new(StringComparer.OrdinalIgnoreCase);

    public GerenciadorAgendamentosProtegidos(
        IRepositorioAgendamentosProtegidos repositorio,
        IRelogio relogio,
        IDetectorAtividade detector,
        GerenciadorAcoesEnergia acoesEnergia,
        IControleEnergia controleEnergia,
        GerenciadorAplicativosEAgentes aplicativos,
        Func<string>? obterPerfilAtivo = null,
        Func<bool>? obterModoAutonomoAtivo = null,
        TimeZoneInfo? fusoLocal = null)
    {
        _repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _detector = detector ?? throw new ArgumentNullException(nameof(detector));
        _acoesEnergia = acoesEnergia ?? throw new ArgumentNullException(nameof(acoesEnergia));
        _controleEnergia = controleEnergia ?? throw new ArgumentNullException(nameof(controleEnergia));
        _aplicativos = aplicativos ?? throw new ArgumentNullException(nameof(aplicativos));
        _obterPerfilAtivo = obterPerfilAtivo ?? (() => "equilibrado");
        _obterModoAutonomoAtivo = obterModoAutonomoAtivo ?? (() => false);
        FusoLocal = fusoLocal ?? TimeZoneInfo.Local;
    }

    public TimeZoneInfo FusoLocal { get; }

    public DateTimeOffset AgoraUtc => _relogio.AgoraUtc.ToUniversalTime();

    // ------------------------------------------------------------------ consulta

    public IReadOnlyList<AgendamentoProtegido> Listar()
    {
        lock (_trava)
        {
            return _repositorio.CarregarOuCriarPadrao().Agendamentos
                .OrderBy(a => a.EhTerminal)
                .ThenBy(a => a.ExecutarEmUtc ?? a.ConfirmadoEmUtc)
                .ToArray();
        }
    }

    public IReadOnlyList<AgendamentoProtegido> ListarAtivos() => Listar().Where(a => !a.EhTerminal).ToArray();

    public AgendamentoProtegido? ObterPorId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var chave = id.Trim().ToLowerInvariant();
        var todos = Listar();
        var exato = todos.FirstOrDefault(a => string.Equals(a.IdCurto, chave, StringComparison.OrdinalIgnoreCase));
        if (exato is not null)
        {
            return exato;
        }

        if (chave.Length < 4)
        {
            return null;
        }

        var porPrefixo = todos.Where(a => a.IdCurto.StartsWith(chave, StringComparison.OrdinalIgnoreCase)).ToArray();
        return porPrefixo.Length == 1 ? porPrefixo[0] : null;
    }

    /// <summary>Agendamentos confirmados e ainda vivos, lidos do repositório (D20): nunca descartados por expiração de comandos.</summary>
    public IReadOnlyList<AgendamentoConfirmado> ObterAgendamentosConfirmados()
    {
        var lista = new List<AgendamentoConfirmado>();
        foreach (var a in ListarAtivos())
        {
            if (a.UsuarioId <= 0)
            {
                continue;
            }

            lista.Add(new AgendamentoConfirmado(
                a.IdCurto,
                $"/agendar {NomeAcao(a.Acao)}",
                a.UsuarioId,
                a.ConfirmadoEmUtc,
                a.ExecutarEmUtc ?? a.ConfirmadoEmUtc));
        }

        return lista;
    }

    // ------------------------------------------------------------------ criação (proposta + confirmação crítica)

    /// <summary>Valida a solicitação sem persistir nada. Retorna a mensagem de erro em pt-BR ou null se válida.</summary>
    public async Task<string?> ValidarSolicitacaoAsync(SolicitacaoAgendamento s, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(s);
        var agora = AgoraUtc;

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

            if (s.ExecutarEmUtc.Value.ToUniversalTime() - agora > HorizonteMaximo)
            {
                return $"O horário agendado deve estar dentro de {HorizonteMaximo.TotalDays:0} dias.";
            }
        }

        if (s.Politica == PoliticaAgendamento.AguardarPrazoEHibernar && !ehApp)
        {
            var prazo = s.PrazoHibernacao ?? PrazoHibernacaoPadrao;
            if (prazo < PrazoHibernacaoMinimo || prazo > PrazoHibernacaoMaximo)
            {
                return $"O prazo deve ficar entre {PrazoHibernacaoMinimo.TotalMinutes:0} min e {PrazoHibernacaoMaximo.TotalHours:0} h.";
            }

            if (!await HibernacaoDisponivelAsync(cancellationToken).ConfigureAwait(false))
            {
                return "Hibernação indisponível no Windows agora: a política 'prazo' foi recusada (o bot nunca troca hibernação por desligamento).";
            }
        }

        if (ListarAtivos().Count >= MaximoAgendamentosAtivos)
        {
            return $"Limite de {MaximoAgendamentosAtivos} agendamentos ativos atingido. Cancele algum antes de criar outro.";
        }

        return null;
    }

    private async Task<bool> HibernacaoDisponivelAsync(CancellationToken cancellationToken)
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

    /// <summary>Registra a proposta em memória; só vira agendamento persistido na confirmação crítica de uso único.</summary>
    public PropostaAgendamento RegistrarProposta(long usuarioId, SolicitacaoAgendamento solicitacao)
    {
        ArgumentNullException.ThrowIfNull(solicitacao);
        var agora = AgoraUtc;
        var normalizada = Normalizar(solicitacao);
        PropostaAgendamento proposta;
        lock (_trava)
        {
            foreach (var vencida in _propostas.Where(p => agora - p.Value.CriadaEmUtc > ValidadeProposta).Select(p => p.Key).ToArray())
            {
                _propostas.Remove(vencida);
            }

            string id;
            do
            {
                id = Guid.NewGuid().ToString("N")[..6];
            }
            while (_propostas.ContainsKey(id));

            proposta = new PropostaAgendamento(id, usuarioId, normalizada, agora, Resumir(normalizada));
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
        lock (_trava)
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

        if (AgoraUtc - proposta.CriadaEmUtc > ValidadeProposta)
        {
            return ResultadoAgendamentoProtegido.Falha("Proposta de agendamento expirada. Envie o comando novamente.");
        }

        return await CriarAsync(proposta.Solicitacao, usuarioId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Cria e persiste o agendamento (chamada após a confirmação crítica de 60 s). Revalida tudo.</summary>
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

        var agora = AgoraUtc;
        AgendamentoProtegido criado;
        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            string idCurto;
            do
            {
                idCurto = Guid.NewGuid().ToString("N")[..6];
            }
            while (estado.Agendamentos.Any(a => string.Equals(a.IdCurto, idCurto, StringComparison.OrdinalIgnoreCase)));

            criado = new AgendamentoProtegido(
                Id: Guid.NewGuid(),
                IdCurto: idCurto,
                Acao: s.Acao,
                Aplicativo: s.Aplicativo,
                Gatilho: s.Gatilho,
                ExecutarEmUtc: s.ExecutarEmUtc?.ToUniversalTime(),
                Politica: s.Politica,
                PrazoHibernacao: s.PrazoHibernacao,
                Estado: EstadoAgendamentoProtegido.Pendente,
                CriadoEmUtc: agora,
                ConfirmadoEmUtc: agora,
                UsuarioId: usuarioId,
                Historico: [new TransicaoAgendamento(agora, EstadoAgendamentoProtegido.Pendente, "Criado e confirmado pelo dono (confirmação crítica).")]);

            _repositorio.Salvar(estado with
            {
                Agendamentos = [.. estado.Agendamentos, criado],
                AtualizadoEmUtc = agora
            });
        }

        return ResultadoAgendamentoProtegido.Ok(
            $"Agendamento {criado.IdCurto} criado: {Resumir(s)} Cancele com /cancelaragendamento {criado.IdCurto}.",
            criado);
    }

    // ------------------------------------------------------------------ cancelamento e autorização

    /// <summary>Cancela um agendamento ativo. Não exige confirmação crítica (ação conservadora; segue sujeita ao D20 de 60 s).</summary>
    public ResultadoAgendamentoProtegido Cancelar(string? id)
    {
        var alvo = ObterPorId(id);
        if (alvo is null || alvo.EhTerminal)
        {
            return ResultadoAgendamentoProtegido.Falha("Agendamento ativo não encontrado.");
        }

        if (alvo.Estado == EstadoAgendamentoProtegido.Disparando)
        {
            var pendente = _acoesEnergia.ObterContagemPendente();
            if (alvo.ContagemEnergiaId is { } contagemId
                && pendente is { Cancelado: false, Executado: false }
                && pendente.Id == contagemId)
            {
                _acoesEnergia.CancelarContagem(contagemId);
            }
            else
            {
                return ResultadoAgendamentoProtegido.Falha("O agendamento já está em execução e não pode mais ser cancelado.");
            }
        }

        var atualizado = Atualizar(alvo.Id, a => ComTransicao(a, EstadoAgendamentoProtegido.Cancelado, "Cancelado pelo dono.", AgoraUtc));
        return ResultadoAgendamentoProtegido.Ok($"Agendamento {alvo.IdCurto} cancelado.", atualizado);
    }

    /// <summary>Verifica se o agendamento aguarda decisão do dono (usado para validar /autorizar antes da confirmação crítica).</summary>
    public ResultadoAgendamentoProtegido ValidarAutorizacao(string? id)
    {
        var alvo = ObterPorId(id);
        if (alvo is null || alvo.EhTerminal)
        {
            return ResultadoAgendamentoProtegido.Falha("Agendamento ativo não encontrado.");
        }

        if (alvo.Estado is not (EstadoAgendamentoProtegido.AguardandoAutorizacao or EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao))
        {
            return ResultadoAgendamentoProtegido.Falha(
                $"O agendamento {alvo.IdCurto} não está aguardando autorização (estado: {NomeEstado(alvo.Estado)}).");
        }

        return ResultadoAgendamentoProtegido.Ok($"{DescreverCurto(alvo)}.", alvo);
    }

    /// <summary>Executa agora um agendamento aguardando decisão. Só chamar após a confirmação crítica de uso único (60 s).</summary>
    public async Task<ResultadoAgendamentoProtegido> AutorizarAsync(
        string? id,
        long usuarioId,
        CancellationToken cancellationToken = default)
    {
        await _ciclo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var validacao = ValidarAutorizacao(id);
            if (!validacao.Sucesso)
            {
                return validacao;
            }

            var alvo = validacao.Agendamento!;
            if (alvo.UsuarioId != usuarioId)
            {
                return ResultadoAgendamentoProtegido.Falha("Somente o dono que criou o agendamento pode autorizá-lo.");
            }

            var aviso = await ExecutarAsync(alvo, AgoraUtc, "Autorizado explicitamente pelo dono.", null, cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrEmpty(aviso))
            {
                return ResultadoAgendamentoProtegido.Falha(
                    "Já existe outra ação de energia em andamento. Aguarde terminar ou cancele-a e autorize novamente.");
            }

            var atual = ObterPorId(alvo.IdCurto);
            var sucesso = atual is not null
                && atual.Estado is EstadoAgendamentoProtegido.Concluido or EstadoAgendamentoProtegido.Disparando;
            return sucesso
                ? ResultadoAgendamentoProtegido.Ok(aviso, atual)
                : ResultadoAgendamentoProtegido.Falha(aviso);
        }
        finally
        {
            _ciclo.Release();
        }
    }

    // ------------------------------------------------------------------ recuperação após reinício do serviço

    /// <summary>
    /// Item 9: agendamento em "Disparando" nunca é reexecutado. Reiniciar vira Concluido com aviso de retorno;
    /// as demais ações viram Interrompido com aviso.
    /// </summary>
    public async Task<IReadOnlyList<string>> RecuperarAposInicioAsync(CancellationToken cancellationToken = default)
    {
        await _ciclo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var avisos = new List<string>();
            var agora = AgoraUtc;
            foreach (var ag in ListarAtivos().Where(a => a.Estado == EstadoAgendamentoProtegido.Disparando))
            {
                if (ag.Acao == AcaoAgendamento.Reiniciar)
                {
                    Atualizar(ag.Id, a => ComTransicao(
                        a with { UltimoAvisoPtBr = AvisoRetornoReinicio },
                        EstadoAgendamentoProtegido.Concluido,
                        AvisoRetornoReinicio,
                        agora));
                    avisos.Add($"{AvisoRetornoReinicio} (agendamento {ag.IdCurto}). Nada será reexecutado.");
                }
                else
                {
                    const string motivo = "O serviço reiniciou durante a execução; o resultado é incerto e a ação NÃO será reexecutada.";
                    Atualizar(ag.Id, a => ComTransicao(a with { UltimoAvisoPtBr = motivo }, EstadoAgendamentoProtegido.Interrompido, motivo, agora));
                    avisos.Add($"Agendamento {ag.IdCurto} ({DescreverAcao(ag)}) INTERROMPIDO: {motivo} Verifique o estado do notebook.");
                }
            }

            return avisos;
        }
        finally
        {
            _ciclo.Release();
        }
    }

    // ------------------------------------------------------------------ ciclo

    public async Task<IReadOnlyList<string>> AvaliarCicloAsync(DateTimeOffset agoraUtc, CancellationToken cancellationToken = default)
    {
        await _ciclo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var agora = agoraUtc.ToUniversalTime();
            var avisos = new List<string>();
            var contexto = new ContextoCiclo(agora);

            foreach (var id in ListarAtivos().Select(a => a.Id).ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ag = ObterPorGuid(id);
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
                    Atualizar(ag.Id, a => ComTransicao(a with { UltimoAvisoPtBr = motivo }, EstadoAgendamentoProtegido.Falhou, motivo, agora));
                    avisos.Add($"Agendamento {ag.IdCurto} FALHOU: {motivo}");
                }
            }

            return avisos;
        }
        finally
        {
            _ciclo.Release();
        }
    }

    private async Task TratarPendenteAsync(AgendamentoProtegido ag, ContextoCiclo ctx, List<string> avisos, CancellationToken ct)
    {
        var agora = ctx.Agora;
        RelatorioAtividade? relatorio = null;

        if (ag.Gatilho == GatilhoAgendamento.QuandoAgentesTerminarem)
        {
            if (agora - ag.ConfirmadoEmUtc >= LimiteEspera)
            {
                var m = $"Limite de espera de {LimiteEspera.TotalHours:0} h atingido sem confirmar o término dos agentes; cancelado e nada foi executado.";
                Atualizar(ag.Id, a => ComTransicao(a with { UltimoAvisoPtBr = m }, EstadoAgendamentoProtegido.Cancelado, m, agora));
                avisos.Add($"Agendamento {ag.IdCurto} cancelado: {m}");
                return;
            }

            relatorio = await ctx.ObterRelatorioAsync(_detector, ct).ConfigureAwait(false);
            if (relatorio.AgentesConfirmadamenteEncerrados == true)
            {
                var ciclos = ag.CiclosOciososConsecutivos + 1;
                ag = Atualizar(ag.Id, a => a with { CiclosOciososConsecutivos = ciclos });
                if (ciclos < CiclosEstabilidade)
                {
                    return;
                }

                ag = Atualizar(ag.Id, a => a with { CiclosOciososConsecutivos = 0 });
            }
            else
            {
                var avisarDesconhecido = relatorio.AgentesConfirmadamenteEncerrados is null && !ag.AvisoDesconhecidoEnviado;
                if (ag.CiclosOciososConsecutivos != 0 || avisarDesconhecido)
                {
                    Atualizar(ag.Id, a => a with
                    {
                        CiclosOciososConsecutivos = 0,
                        AvisoDesconhecidoEnviado = a.AvisoDesconhecidoEnviado || avisarDesconhecido
                    });
                }

                if (avisarDesconhecido)
                {
                    avisos.Add(
                        $"Agendamento {ag.IdCurto}: não foi possível confirmar o término dos agentes ({JuntarFontes(relatorio)}). " +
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
            if (atraso > ToleranciaAtraso)
            {
                var m = $"O horário passou há {Math.Floor(atraso.TotalMinutes):0} min (tolerância de {ToleranciaAtraso.TotalMinutes:0} min). Nada foi executado.";
                Atualizar(ag.Id, a => ComTransicao(
                    a with { AutorizacaoSolicitadaEmUtc = agora, UltimoAvisoPtBr = m },
                    EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao,
                    m,
                    agora));
                avisos.Add(
                    $"Agendamento {ag.IdCurto} ({DescreverAcao(ag)}) ATRASADO: {m} " +
                    $"Para executar agora envie /autorizar {ag.IdCurto} (exige confirmação de {AvaliadorExpiracaoComandos.LimiteExpiracaoPadrao.TotalSeconds:0} s); " +
                    $"para descartar envie /cancelaragendamento {ag.IdCurto}. Sem resposta em {PrazoAutorizacao.TotalMinutes:0} min será cancelado.");
                return;
            }
        }

        await AoDisparoAsync(ag, ctx, relatorio, avisos, ct).ConfigureAwait(false);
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
            AdicionarSePreenchido(avisos, await ExecutarAsync(ag, agora, "Horário chegou.", ctx, ct).ConfigureAwait(false));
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
            AdicionarSePreenchido(avisos, await ExecutarAsync(ag, agora, "Nenhum trabalho ativo detectado.", ctx, ct).ConfigureAwait(false));
            return;
        }

        var descricao = DescreverAtividade(relatorio);
        switch (ag.Politica)
        {
            case PoliticaAgendamento.Cancelar:
            {
                var m = $"{descricao} Política 'cancelar': a ação foi cancelada e nada foi executado.";
                Atualizar(ag.Id, a => ComTransicao(a with { UltimoAvisoPtBr = m }, EstadoAgendamentoProtegido.Cancelado, m, agora));
                avisos.Add($"Agendamento {ag.IdCurto} ({DescreverAcao(ag)}) cancelado. {m}");
                break;
            }

            case PoliticaAgendamento.AguardarConclusao:
            {
                var m = $"{descricao} Aguardando a conclusão (executa após {CiclosEstabilidade} ciclos sem trabalho; limite de {LimiteEspera.TotalHours:0} h).";
                Atualizar(ag.Id, a => ComTransicao(
                    a with { InicioEsperaUtc = agora, CiclosOciososConsecutivos = 0, UltimoAvisoPtBr = m },
                    EstadoAgendamentoProtegido.AguardandoConclusao,
                    m,
                    agora));
                avisos.Add($"Agendamento {ag.IdCurto} ({DescreverAcao(ag)}): {m} Cancele com /cancelaragendamento {ag.IdCurto}.");
                break;
            }

            case PoliticaAgendamento.AguardarPrazoEHibernar:
            {
                var prazo = ag.PrazoHibernacao ?? PrazoHibernacaoPadrao;
                var m = $"{descricao} Aguardando até {prazo.TotalMinutes:0} min; se o trabalho não terminar, o notebook será HIBERNADO (nunca desligado).";
                Atualizar(ag.Id, a => ComTransicao(
                    a with { InicioEsperaUtc = agora, PrazoExpiraEmUtc = agora.Add(prazo), CiclosOciososConsecutivos = 0, UltimoAvisoPtBr = m },
                    EstadoAgendamentoProtegido.AguardandoPrazo,
                    m,
                    agora));
                avisos.Add($"Agendamento {ag.IdCurto} ({DescreverAcao(ag)}): {m} Cancele com /cancelaragendamento {ag.IdCurto}.");
                break;
            }

            default:
                SolicitarAutorizacao(ag, agora, descricao, avisos);
                break;
        }
    }

    private void SolicitarAutorizacao(AgendamentoProtegido ag, DateTimeOffset agora, string motivo, List<string> avisos)
    {
        Atualizar(ag.Id, a => ComTransicao(
            a with { AutorizacaoSolicitadaEmUtc = agora, UltimoAvisoPtBr = motivo },
            EstadoAgendamentoProtegido.AguardandoAutorizacao,
            motivo,
            agora));

        // D20: sem botão de execução de longa validade. Só orienta comandos; /autorizar passa pela confirmação crítica de 60 s.
        avisos.Add(
            $"Agendamento {ag.IdCurto} ({DescreverAcao(ag)}) aguarda sua autorização: {motivo} " +
            $"Para executar agora envie /autorizar {ag.IdCurto} (exige confirmação de {AvaliadorExpiracaoComandos.LimiteExpiracaoPadrao.TotalSeconds:0} s); " +
            $"para cancelar envie /cancelaragendamento {ag.IdCurto}. Sem resposta em {PrazoAutorizacao.TotalMinutes:0} min será cancelado e nada será executado.");
    }

    private async Task TratarAguardandoConclusaoAsync(AgendamentoProtegido ag, ContextoCiclo ctx, List<string> avisos, CancellationToken ct)
    {
        var agora = ctx.Agora;
        if (agora - (ag.InicioEsperaUtc ?? ag.ConfirmadoEmUtc) >= LimiteEspera)
        {
            var m = $"Limite de espera de {LimiteEspera.TotalHours:0} h atingido com trabalho ativo ou desconhecido; cancelado e nada foi executado.";
            Atualizar(ag.Id, a => ComTransicao(a with { UltimoAvisoPtBr = m }, EstadoAgendamentoProtegido.Cancelado, m, agora));
            avisos.Add($"Agendamento {ag.IdCurto} ({DescreverAcao(ag)}) cancelado: {m}");
            return;
        }

        var relatorio = await ctx.ObterRelatorioAsync(_detector, ct).ConfigureAwait(false);
        var ciclos = relatorio.Estado == EstadoAtividade.Ociosa ? ag.CiclosOciososConsecutivos + 1 : 0; // desconhecido não conta
        ag = Atualizar(ag.Id, a => a with { CiclosOciososConsecutivos = ciclos });
        if (ciclos >= CiclosEstabilidade)
        {
            AdicionarSePreenchido(
                avisos,
                await ExecutarAsync(ag, agora, $"Trabalho concluído ({ciclos} ciclos consecutivos sem atividade).", ctx, ct).ConfigureAwait(false));
        }
    }

    private async Task TratarAguardandoPrazoAsync(AgendamentoProtegido ag, ContextoCiclo ctx, List<string> avisos, CancellationToken ct)
    {
        var agora = ctx.Agora;
        var relatorio = await ctx.ObterRelatorioAsync(_detector, ct).ConfigureAwait(false);
        var ciclos = relatorio.Estado == EstadoAtividade.Ociosa ? ag.CiclosOciososConsecutivos + 1 : 0;
        ag = Atualizar(ag.Id, a => a with { CiclosOciososConsecutivos = ciclos });

        if (ciclos >= CiclosEstabilidade)
        {
            AdicionarSePreenchido(
                avisos,
                await ExecutarAsync(ag, agora, $"Trabalho concluído dentro do prazo ({ciclos} ciclos sem atividade).", ctx, ct).ConfigureAwait(false));
            return;
        }

        if (ag.PrazoExpiraEmUtc is null || agora < ag.PrazoExpiraEmUtc.Value)
        {
            return;
        }

        if (!await HibernacaoDisponivelAsync(ct).ConfigureAwait(false))
        {
            const string m = "Prazo esgotado, mas a hibernação está indisponível no Windows: ação cancelada. O notebook NÃO foi desligado (hibernação nunca vira desligamento).";
            Atualizar(ag.Id, a => ComTransicao(a with { UltimoAvisoPtBr = m }, EstadoAgendamentoProtegido.Cancelado, m, agora));
            avisos.Add($"Agendamento {ag.IdCurto} cancelado: {m}");
            return;
        }

        AdicionarSePreenchido(
            avisos,
            await ExecutarAsync(
                ag, agora, "Prazo esgotado com trabalho ativo ou desconhecido: hibernando.", ctx, ct,
                acaoEfetiva: AcaoAgendamento.Hibernar).ConfigureAwait(false));
    }

    private void TratarAguardandoDecisao(AgendamentoProtegido ag, DateTimeOffset agora, List<string> avisos)
    {
        var inicio = ag.AutorizacaoSolicitadaEmUtc ?? agora;
        if (agora - inicio < PrazoAutorizacao)
        {
            return;
        }

        var m = $"Sem resposta em {PrazoAutorizacao.TotalMinutes:0} min: agendamento cancelado e nada foi executado.";
        Atualizar(ag.Id, a => ComTransicao(a with { UltimoAvisoPtBr = m }, EstadoAgendamentoProtegido.Cancelado, m, agora));
        avisos.Add($"Agendamento {ag.IdCurto} ({DescreverAcao(ag)}): {m}");
    }

    private void TratarDisparando(AgendamentoProtegido ag, DateTimeOffset agora, List<string> avisos)
    {
        if (ag.ContagemEnergiaId is not { } contagemId)
        {
            return;
        }

        var pendente = _acoesEnergia.ObterContagemPendente();
        if (pendente is { Executado: true } && pendente.Id == contagemId)
        {
            return; // sistema desligando/reiniciando: o estado "Disparando" é resolvido por RecuperarAposInicioAsync.
        }

        if (pendente is null || pendente.Id != contagemId || pendente.Cancelado)
        {
            const string m = "A contagem regressiva de 30 s foi cancelada; nada foi executado.";
            Atualizar(ag.Id, a => ComTransicao(a with { UltimoAvisoPtBr = m }, EstadoAgendamentoProtegido.Cancelado, m, agora));
            avisos.Add($"Agendamento {ag.IdCurto} ({DescreverAcao(ag)}): {m}");
        }
    }

    private static void AdicionarSePreenchido(List<string> avisos, string aviso)
    {
        if (!string.IsNullOrEmpty(aviso))
        {
            avisos.Add(aviso);
        }
    }

    // ------------------------------------------------------------------ execução

    /// <summary>
    /// Grava "Disparando" (persistência atômica) ANTES de chamar a ação e devolve o aviso em pt-BR (vazio se adiado).
    /// Desligar/reiniciar usam a contagem cancelável de 30 s; hibernar/suspender executam direto.
    /// </summary>
    private async Task<string> ExecutarAsync(
        AgendamentoProtegido ag,
        DateTimeOffset agora,
        string motivo,
        ContextoCiclo? ctx,
        CancellationToken ct,
        AcaoAgendamento? acaoEfetiva = null)
    {
        var acao = acaoEfetiva ?? ag.Acao;
        var ehEnergia = acao is AcaoAgendamento.Desligar or AcaoAgendamento.Reiniciar
            or AcaoAgendamento.Hibernar or AcaoAgendamento.Suspender;

        if (ehEnergia)
        {
            // Um único disparo de energia por ciclo; nunca em bloco ao voltar de uma suspensão (item 8).
            var contagemAtiva = _acoesEnergia.ObterContagemPendente() is { Cancelado: false, Executado: false };
            if ((ctx is not null && ctx.EnergiaDisparada) || contagemAtiva)
            {
                return string.Empty; // permanece no estado atual e tenta no próximo ciclo
            }

            ctx?.MarcarEnergiaDisparada();
        }

        ag = Atualizar(ag.Id, a => ComTransicao(a, EstadoAgendamentoProtegido.Disparando, motivo, agora));
        var rotulo = $"Agendamento {ag.IdCurto} ({DescreverAcao(ag, acao)})";

        try
        {
            switch (acao)
            {
                case AcaoAgendamento.AbrirAplicativo:
                {
                    var slug = CatalogoAplicativosAutorizados.ObterDefinicao(ag.Aplicativo!.Value)!.Slug;
                    var res = await _aplicativos.AbrirAplicativoAsync(slug, ct).ConfigureAwait(false);
                    if (!res.Sucesso && res.SessaoIndisponivel && ag.ExecutarEmUtc is { } alvo && agora - alvo <= ToleranciaAtraso)
                    {
                        Atualizar(ag.Id, a => ComTransicao(a, EstadoAgendamentoProtegido.Pendente, "Sessão indisponível; nova tentativa no próximo ciclo (dentro da tolerância).", agora));
                        return string.Empty;
                    }

                    return Finalizar(ag, agora, res.Sucesso, res.MensagemPtBr, rotulo);
                }

                case AcaoAgendamento.FecharAplicativo:
                {
                    var slug = CatalogoAplicativosAutorizados.ObterDefinicao(ag.Aplicativo!.Value)!.Slug;
                    var res = await _aplicativos.FecharAplicativoAsync(slug, confirmacaoRecenteValida: true, ct).ConfigureAwait(false);
                    return Finalizar(ag, agora, res.Sucesso, res.MensagemPtBr, rotulo);
                }

                case AcaoAgendamento.Hibernar:
                case AcaoAgendamento.Suspender:
                {
                    var tipo = acao == AcaoAgendamento.Hibernar ? TipoAcaoEnergiaCritica.Hibernar : TipoAcaoEnergiaCritica.Suspender;
                    var res = await _acoesEnergia.ExecutarAcaoImediataAsync(tipo, ct).ConfigureAwait(false);
                    return Finalizar(ag, agora, res.Sucesso, res.MensagemPtBr, rotulo);
                }

                default:
                {
                    var tipo = acao == AcaoAgendamento.Desligar ? TipoAcaoEnergiaCritica.Desligar : TipoAcaoEnergiaCritica.Reiniciar;
                    var (res, contagem) = await _acoesEnergia.IniciarContagemRegressivaAsync(
                        tipo, _obterPerfilAtivo(), _obterModoAutonomoAtivo(), ct).ConfigureAwait(false);
                    if (!res.Sucesso || contagem is null)
                    {
                        return Finalizar(ag, agora, false, res.MensagemPtBr, rotulo);
                    }

                    // Mantém "Disparando" (o Windows pode reiniciar/desligar); resolvido por contagem cancelada ou RecuperarAposInicioAsync.
                    Atualizar(ag.Id, a => a with { ContagemEnergiaId = contagem.Id, UltimoAvisoPtBr = res.MensagemPtBr });
                    return $"{rotulo}: {res.MensagemPtBr}";
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var m = $"Falha inesperada ao executar ({ex.GetType().Name}); o resultado é incerto e a ação não será repetida.";
            Atualizar(ag.Id, a => ComTransicao(a with { UltimoAvisoPtBr = m }, EstadoAgendamentoProtegido.Falhou, m, agora));
            return $"{rotulo} FALHOU: {m}";
        }
    }

    private string Finalizar(AgendamentoProtegido ag, DateTimeOffset agora, bool sucesso, string mensagem, string rotulo)
    {
        Atualizar(ag.Id, a => ComTransicao(
            a with { UltimoAvisoPtBr = mensagem },
            sucesso ? EstadoAgendamentoProtegido.Concluido : EstadoAgendamentoProtegido.Falhou,
            mensagem,
            agora));
        return sucesso ? $"{rotulo} concluído: {mensagem}" : $"{rotulo} FALHOU: {mensagem}";
    }

    // ------------------------------------------------------------------ persistência e texto

    private AgendamentoProtegido? ObterPorGuid(Guid id)
    {
        lock (_trava)
        {
            return _repositorio.CarregarOuCriarPadrao().Agendamentos.FirstOrDefault(a => a.Id == id);
        }
    }

    private AgendamentoProtegido Atualizar(Guid id, Func<AgendamentoProtegido, AgendamentoProtegido> mutacao)
    {
        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            AgendamentoProtegido? resultado = null;
            var lista = estado.Agendamentos.Select(a =>
            {
                if (a.Id != id)
                {
                    return a;
                }

                resultado = mutacao(a);
                return resultado;
            }).ToArray();

            if (resultado is null)
            {
                throw new InvalidOperationException("Agendamento não encontrado no repositório.");
            }

            _repositorio.Salvar(estado with { Agendamentos = lista, AtualizadoEmUtc = AgoraUtc });
            return resultado;
        }
    }

    private static AgendamentoProtegido ComTransicao(AgendamentoProtegido a, EstadoAgendamentoProtegido estado, string motivo, DateTimeOffset agora)
    {
        var historico = a.Historico.Append(new TransicaoAgendamento(agora, estado, motivo)).TakeLast(12).ToArray();
        return a with { Estado = estado, Historico = historico };
    }

    private static SolicitacaoAgendamento Normalizar(SolicitacaoAgendamento s)
    {
        var ehApp = s.Acao is AcaoAgendamento.AbrirAplicativo or AcaoAgendamento.FecharAplicativo;
        return s with
        {
            ExecutarEmUtc = s.ExecutarEmUtc?.ToUniversalTime(),
            PrazoHibernacao = s.Politica == PoliticaAgendamento.AguardarPrazoEHibernar && !ehApp
                ? s.PrazoHibernacao ?? PrazoHibernacaoPadrao
                : null
        };
    }

    public static string NomeAcao(AcaoAgendamento acao) => acao switch
    {
        AcaoAgendamento.Desligar => "desligar",
        AcaoAgendamento.Reiniciar => "reiniciar",
        AcaoAgendamento.Hibernar => "hibernar",
        AcaoAgendamento.Suspender => "suspender",
        AcaoAgendamento.AbrirAplicativo => "abrir app",
        AcaoAgendamento.FecharAplicativo => "fechar app",
        _ => acao.ToString()
    };

    public static string NomeEstado(EstadoAgendamentoProtegido estado) => estado switch
    {
        EstadoAgendamentoProtegido.Pendente => "pendente",
        EstadoAgendamentoProtegido.AguardandoConclusao => "aguardando conclusão",
        EstadoAgendamentoProtegido.AguardandoPrazo => "aguardando prazo",
        EstadoAgendamentoProtegido.AguardandoAutorizacao => "aguardando autorização",
        EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao => "atrasado, aguardando decisão",
        EstadoAgendamentoProtegido.Disparando => "executando",
        EstadoAgendamentoProtegido.Concluido => "concluído",
        EstadoAgendamentoProtegido.Cancelado => "cancelado",
        EstadoAgendamentoProtegido.Interrompido => "interrompido",
        EstadoAgendamentoProtegido.Falhou => "falhou",
        _ => estado.ToString()
    };

    public string DescreverAcao(AgendamentoProtegido a, AcaoAgendamento? acaoEfetiva = null)
    {
        var acao = acaoEfetiva ?? a.Acao;
        return a.Aplicativo is { } app && acao is AcaoAgendamento.AbrirAplicativo or AcaoAgendamento.FecharAplicativo
            ? $"{NomeAcao(acao)} {CatalogoAplicativosAutorizados.ObterNomeExibicao(app)}"
            : NomeAcao(acao);
    }

    public string DescreverCurto(AgendamentoProtegido a)
        => $"{a.IdCurto}: {DescreverAcao(a)} — {DescreverGatilho(a.Gatilho, a.ExecutarEmUtc)} — {NomeEstado(a.Estado)}";

    private string DescreverGatilho(GatilhoAgendamento gatilho, DateTimeOffset? executarEmUtc)
    {
        if (gatilho == GatilhoAgendamento.QuandoAgentesTerminarem || executarEmUtc is null)
        {
            return "quando todos os agentes terminarem";
        }

        var local = TimeZoneInfo.ConvertTime(executarEmUtc.Value, FusoLocal);
        return $"em {local.ToString("dd/MM HH:mm", CultureInfo.GetCultureInfo("pt-BR"))} (horário local)";
    }

    public string Resumir(SolicitacaoAgendamento s)
    {
        var acao = s.Aplicativo is { } app
            ? $"{NomeAcao(s.Acao)} {CatalogoAplicativosAutorizados.ObterNomeExibicao(app)}"
            : NomeAcao(s.Acao);
        var politica = s.Acao switch
        {
            AcaoAgendamento.AbrirAplicativo => "executa direto no horário",
            AcaoAgendamento.FecharAplicativo => "sempre pede autorização no horário",
            _ => s.Politica switch
            {
                PoliticaAgendamento.AguardarConclusao => "com trabalho ativo, aguarda a conclusão (limite de 24 h)",
                PoliticaAgendamento.AguardarPrazoEHibernar =>
                    $"com trabalho ativo, aguarda até {(s.PrazoHibernacao ?? PrazoHibernacaoPadrao).TotalMinutes:0} min e então hiberna",
                PoliticaAgendamento.Cancelar => "com trabalho ativo, cancela",
                _ => "com trabalho ativo, pede autorização (cancela em 15 min sem resposta)"
            }
        };
        return $"{acao} {DescreverGatilho(s.Gatilho, s.ExecutarEmUtc)}; {politica}.";
    }

    private static string DescreverAtividade(RelatorioAtividade r)
    {
        var partes = new List<string>();
        if (r.Itens.Count > 0)
        {
            partes.Add($"Trabalho ativo detectado: {string.Join("; ", r.Itens.Select(i => i.DescricaoPtBr))}.");
        }

        if (r.Estado == EstadoAtividade.Desconhecida || r.FontesIndisponiveisPtBr.Count > 0)
        {
            partes.Add($"Não foi possível confirmar o término do trabalho ({JuntarFontes(r)}); tratado como trabalho ativo.");
        }

        if (r.NaoVerificaveisPtBr.Count > 0)
        {
            partes.Add($"Não verificável: {string.Join(", ", r.NaoVerificaveisPtBr)}.");
        }

        return string.Join(" ", partes);
    }

    private static string JuntarFontes(RelatorioAtividade r)
        => r.FontesIndisponiveisPtBr.Count > 0 ? string.Join("; ", r.FontesIndisponiveisPtBr) : "estado desconhecido";

    private sealed class ContextoCiclo(DateTimeOffset agora)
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
