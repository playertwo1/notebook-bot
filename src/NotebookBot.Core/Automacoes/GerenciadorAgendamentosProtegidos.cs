using System.Globalization;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;

namespace NotebookBot.Core.Automacoes;

/// <summary>
/// Agendador protegido (N6.3, decisões N6.1 itens 1–10): ações de energia e de aplicativos só são executadas sem
/// intervenção quando o detector de atividade confirma ausência de trabalho; trabalho ativo ou desconhecido segue a
/// política escolhida (padrão: pedir autorização, com cancelamento automático em 15 min). Nunca substitui hibernação
/// indisponível por desligamento e nunca reexecuta uma ação que ficou em "Disparando" após reinício do serviço.
/// Toda transição de estado é condicional (compare-and-set sob a trava do repositório): se o estado mudou no meio
/// (ex.: cancelamento durante a espera do detector), a transição não ocorre e nada é executado.
/// </summary>
public sealed class GerenciadorAgendamentosProtegidos : IFonteAgendamentosConfirmados, IFonteAgendamentosPainel
{
    /// <summary>Atraso máximo (serviço parado/notebook suspenso) para ainda executar sem perguntar (item 8).</summary>
    public static readonly TimeSpan ToleranciaAtraso = TimeSpan.FromMinutes(5);
    /// <summary>Prazo para o dono autorizar antes do cancelamento automático (item 1); conta a partir do envio do pedido.</summary>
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
    public const int MaximoAvisosEnviadosRetidos = 20;
    public const string AvisoRetornoReinicio = "Windows voltou após reinício agendado";
    public const string AvisoRetornoDesligamento = "desligamento agendado executado; notebook ligado novamente";

    private static readonly EstadoAgendamentoProtegido[] EstadosDeEspera =
    [
        EstadoAgendamentoProtegido.Pendente,
        EstadoAgendamentoProtegido.AguardandoConclusao,
        EstadoAgendamentoProtegido.AguardandoPrazo,
        EstadoAgendamentoProtegido.AguardandoAutorizacao,
        EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao
    ];

    private readonly IRepositorioAgendamentosProtegidos _repositorio;
    private readonly IRelogio _relogio;
    private readonly IDetectorAtividade _detector;
    private readonly GerenciadorAcoesEnergia _acoesEnergia;
    private readonly IControleEnergia _controleEnergia;
    private readonly GerenciadorAplicativosEAgentes _aplicativos;
    private readonly IProvedorInicioSistema? _provedorBoot;
    private readonly Func<string> _obterPerfilAtivo;
    private readonly Func<bool> _obterModoAutonomoAtivo;
    private readonly Func<TimeZoneInfo> _obterFuso;
    private readonly object _trava = new();
    private readonly SemaphoreSlim _ciclo = new(1, 1);
    private readonly Dictionary<string, PropostaAgendamento> _propostas = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, ResultadoOperacaoEnergia> _resultadosContagem = [];
    private readonly ISinalPainel? _sinalPainel;

    public GerenciadorAgendamentosProtegidos(
        IRepositorioAgendamentosProtegidos repositorio,
        IRelogio relogio,
        IDetectorAtividade detector,
        GerenciadorAcoesEnergia acoesEnergia,
        IControleEnergia controleEnergia,
        GerenciadorAplicativosEAgentes aplicativos,
        Func<string>? obterPerfilAtivo = null,
        Func<bool>? obterModoAutonomoAtivo = null,
        TimeZoneInfo? fusoLocal = null,
        IProvedorInicioSistema? provedorBoot = null,
        Func<TimeZoneInfo>? obterFuso = null,
        ISinalPainel? sinalPainel = null)
    {
        _sinalPainel = sinalPainel;
        _repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _detector = detector ?? throw new ArgumentNullException(nameof(detector));
        _acoesEnergia = acoesEnergia ?? throw new ArgumentNullException(nameof(acoesEnergia));
        _controleEnergia = controleEnergia ?? throw new ArgumentNullException(nameof(controleEnergia));
        _aplicativos = aplicativos ?? throw new ArgumentNullException(nameof(aplicativos));
        _provedorBoot = provedorBoot;
        _obterPerfilAtivo = obterPerfilAtivo ?? (() => "equilibrado");
        _obterModoAutonomoAtivo = obterModoAutonomoAtivo ?? (() => false);
        _obterFuso = obterFuso ?? (fusoLocal is null ? FusoLocalAtual.Obter : () => fusoLocal);
        _acoesEnergia.ContagemConcluida += AoContagemConcluida;
    }

    /// <summary>Fuso local lido a cada uso (nunca fixado na construção).</summary>
    public TimeZoneInfo FusoLocal => _obterFuso();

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

    // ------------------------------------------------------------------ outbox de avisos

    /// <summary>Avisos ainda não enviados ao dono (persistidos). Pedidos de autorização obsoletos são descartados.</summary>
    public IReadOnlyList<AvisoPendente> ObterAvisosPendentes()
    {
        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var avisos = estado.Avisos ?? [];
            var obsoletos = avisos
                .Where(a => !a.Enviado && a.Tipo == TipoAvisoAgendamento.PedidoAutorizacao && !PedidoAindaValido(estado, a))
                .Select(a => a.Id)
                .ToHashSet();
            if (obsoletos.Count > 0)
            {
                var agora = AgoraUtc;
                avisos = avisos.Select(a => obsoletos.Contains(a.Id) ? a with { Enviado = true, EnviadoEmUtc = agora } : a).ToArray();
                _repositorio.Salvar(estado with { Avisos = avisos });
            }

            return avisos.Where(a => !a.Enviado).OrderBy(a => a.CriadoEmUtc).ToArray();
        }
    }

    private static bool PedidoAindaValido(EstadoAgendamentosProtegidos estado, AvisoPendente aviso)
        => aviso.AgendamentoId is { } id
           && estado.Agendamentos.Any(a => a.Id == id
               && (a.Estado is EstadoAgendamentoProtegido.AguardandoAutorizacao or EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao));

    /// <summary>Marca o aviso como enviado. Para pedidos de autorização, o prazo de 15 min começa agora.</summary>
    public void MarcarAvisoEnviado(Guid avisoId)
    {
        var agora = AgoraUtc;
        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var avisos = estado.Avisos ?? [];
            var alvo = avisos.FirstOrDefault(a => a.Id == avisoId);
            if (alvo is null || alvo.Enviado)
            {
                return;
            }

            var atualizados = avisos.Select(a => a.Id == avisoId ? a with { Enviado = true, EnviadoEmUtc = agora } : a).ToList();
            var antigos = atualizados.Where(a => a.Enviado).OrderByDescending(a => a.EnviadoEmUtc).Skip(MaximoAvisosEnviadosRetidos)
                .Select(a => a.Id).ToHashSet();
            atualizados.RemoveAll(a => antigos.Contains(a.Id));

            var agendamentos = estado.Agendamentos;
            if (alvo.Tipo == TipoAvisoAgendamento.PedidoAutorizacao && alvo.AgendamentoId is { } agId)
            {
                agendamentos = agendamentos.Select(a =>
                    a.Id == agId
                    && (a.Estado is EstadoAgendamentoProtegido.AguardandoAutorizacao or EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao)
                    && a.AutorizacaoSolicitadaEmUtc is null
                        ? a with { AutorizacaoSolicitadaEmUtc = agora }
                        : a).ToArray();
            }

            _repositorio.Salvar(estado with { Agendamentos = agendamentos, Avisos = atualizados, AtualizadoEmUtc = agora });
        }
    }

    private void Enfileirar(string texto, Guid? agendamentoId = null, TipoAvisoAgendamento tipo = TipoAvisoAgendamento.Geral)
    {
        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var aviso = new AvisoPendente(Guid.NewGuid(), texto, AgoraUtc, false, null, agendamentoId, tipo);
            _repositorio.Salvar(estado with { Avisos = [.. estado.Avisos ?? [], aviso] });
        }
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
            criado = NovoAgendamento(estado, s, usuarioId, agora, agora, "Criado e confirmado pelo dono (confirmação crítica).");
            _repositorio.Salvar(estado with
            {
                Agendamentos = [.. estado.Agendamentos, criado],
                AtualizadoEmUtc = agora
            });
        }

        _sinalPainel?.Sinalizar($"Agendamento {criado.IdCurto} criado.");
        return ResultadoAgendamentoProtegido.Ok(
            $"Agendamento {criado.IdCurto} criado: {Resumir(s)} Cancele com /cancelaragendamento {criado.IdCurto}.",
            criado);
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

    // ------------------------------------------------------------------ migração do agendador legado da N5

    /// <summary>
    /// Migra os agendamentos de aplicativos pendentes do agendador legado da N5 para este agendador (abrir → AbrirAplicativo;
    /// fechar → FecharAplicativo, que sempre pede autorização), preservando horário e tolerância, e os marca como migrados
    /// no estado antigo. Idempotente. Retorna quantos foram migrados.
    /// </summary>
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

        var agora = AgoraUtc;
        var migrados = new List<Guid>();
        var criados = new List<string>();
        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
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
                criados.Add($"{novo.IdCurto}: {DescreverAcao(novo)}");
            }

            _repositorio.Salvar(estado with { Agendamentos = lista, AtualizadoEmUtc = agora });
        }

        _aplicativos.MarcarAgendamentosLegadosMigrados(migrados);
        if (criados.Count > 0)
        {
            Enfileirar($"Agendamentos de aplicativos do agendador antigo migrados para o agendador protegido: {string.Join("; ", criados)}. Fechamentos sempre pedem autorização no horário.");
        }

        return migrados.Count;
    }

    // ------------------------------------------------------------------ cancelamento e autorização

    /// <summary>
    /// Cancela um agendamento ativo. Não exige confirmação crítica (ação conservadora; segue sujeita ao D20 de 60 s).
    /// A transição é condicional e atômica: se o worker já disparou ou finalizou, o estado não é alterado.
    /// Não espera o ciclo (que pode estar aguardando o detector): a transição condicional impede a execução.
    /// </summary>
    public ResultadoAgendamentoProtegido Cancelar(string? id)
    {
        var alvo = ObterPorId(id);
        if (alvo is null || alvo.EhTerminal)
        {
            return ResultadoAgendamentoProtegido.Falha("Agendamento ativo não encontrado.");
        }

        var agora = AgoraUtc;
        AgendamentoProtegido? atualizado;
        if (alvo.Estado == EstadoAgendamentoProtegido.Disparando)
        {
            var pendente = _acoesEnergia.ObterContagemPendente();
            if (alvo.ContagemEnergiaId is { } contagemId
                && pendente is { Cancelado: false, Executado: false }
                && pendente.Id == contagemId
                && _acoesEnergia.CancelarContagem(contagemId).Sucesso)
            {
                atualizado = AtualizarSe(
                    alvo.Id,
                    a => a.Estado == EstadoAgendamentoProtegido.Disparando,
                    a => ComTransicao(a, EstadoAgendamentoProtegido.Cancelado, "Cancelado pelo dono durante a contagem de 30 s.", agora));
            }
            else
            {
                return ResultadoAgendamentoProtegido.Falha("O agendamento já está em execução e não pode mais ser cancelado.");
            }
        }
        else
        {
            atualizado = AtualizarSe(
                alvo.Id,
                a => a.Estado != EstadoAgendamentoProtegido.Disparando,
                a => ComTransicao(a, EstadoAgendamentoProtegido.Cancelado, "Cancelado pelo dono.", agora));
        }

        if (atualizado is not null)
        {
            _sinalPainel?.Sinalizar($"Agendamento {alvo.IdCurto} cancelado.");
        }

        return atualizado is null
            ? ResultadoAgendamentoProtegido.Falha("O agendamento já está em execução ou foi finalizado; nada foi alterado.")
            : ResultadoAgendamentoProtegido.Ok($"Agendamento {alvo.IdCurto} cancelado.", atualizado);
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
                    "O agendamento mudou de estado ou já existe outra ação de energia em andamento; nada foi executado.");
            }

            var atual = ObterPorId(alvo.IdCurto);
            var sucesso = atual is not null
                && (atual.Estado is EstadoAgendamentoProtegido.Concluido or EstadoAgendamentoProtegido.Disparando);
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
    /// Item 9: agendamento em "Disparando" nunca é reexecutado. O instante em que "Disparando" foi gravado é comparado com o
    /// início do boot atual do Windows: com boot posterior, reiniciar e desligar viram Concluido (o notebook voltou);
    /// sem boot novo (só o serviço reiniciou) ou nas demais ações vira Interrompido com mensagem de incerteza.
    /// Zera os contadores de estabilidade (a evidência anterior não vale após a parada).
    /// </summary>
    public async Task<IReadOnlyList<string>> RecuperarAposInicioAsync(CancellationToken cancellationToken = default)
    {
        await _ciclo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var avisos = new List<string>();
            var agora = AgoraUtc;
            DateTimeOffset? inicioBoot = null;
            try
            {
                inicioBoot = _provedorBoot?.ObterInicioSistemaUtc();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                inicioBoot = null;
            }

            foreach (var ag in ListarAtivos())
            {
                if (ag.Estado != EstadoAgendamentoProtegido.Disparando)
                {
                    if (ag.CiclosOciososConsecutivos != 0)
                    {
                        var estadoAtual = ag.Estado;
                        AtualizarSe(ag.Id, a => a.Estado == estadoAtual, a => a with { CiclosOciososConsecutivos = 0 });
                    }

                    continue;
                }

                var disparadoEm = ag.DisparadoEmUtc
                    ?? ag.Historico.LastOrDefault(h => h.Estado == EstadoAgendamentoProtegido.Disparando)?.EmUtc
                    ?? ag.ConfirmadoEmUtc;
                var bootNovo = inicioBoot is { } boot && boot > disparadoEm;

                if (bootNovo && ag.Acao == AcaoAgendamento.Reiniciar)
                {
                    Concluir(ag, agora, AvisoRetornoReinicio, avisos, $"{AvisoRetornoReinicio} (agendamento {ag.IdCurto}). Nada será reexecutado.");
                }
                else if (bootNovo && ag.Acao == AcaoAgendamento.Desligar)
                {
                    Concluir(ag, agora, AvisoRetornoDesligamento, avisos, $"Agendamento {ag.IdCurto}: {AvisoRetornoDesligamento}. Nada será reexecutado.");
                }
                else
                {
                    var motivo = bootNovo
                        ? "O Windows foi religado/reiniciado depois do disparo, mas esta ação não deixa evidência de conclusão; o resultado é incerto e a ação NÃO será reexecutada."
                        : "Somente o serviço reiniciou durante a execução (o Windows não reiniciou desde o disparo); o resultado é incerto e a ação NÃO será reexecutada.";
                    var atualizado = AtualizarSe(
                        ag.Id,
                        a => a.Estado == EstadoAgendamentoProtegido.Disparando,
                        a => ComTransicao(a with { UltimoAvisoPtBr = motivo }, EstadoAgendamentoProtegido.Interrompido, motivo, agora));
                    if (atualizado is not null)
                    {
                        Avisar(avisos, $"Agendamento {ag.IdCurto} ({DescreverAcao(ag)}) INTERROMPIDO: {motivo} Verifique o estado do notebook.");
                    }
                }
            }

            return avisos;
        }
        finally
        {
            _ciclo.Release();
        }
    }

    private void Concluir(AgendamentoProtegido ag, DateTimeOffset agora, string motivo, List<string> avisos, string aviso)
    {
        var atualizado = AtualizarSe(
            ag.Id,
            a => a.Estado == EstadoAgendamentoProtegido.Disparando,
            a => ComTransicao(a with { UltimoAvisoPtBr = motivo }, EstadoAgendamentoProtegido.Concluido, motivo, agora));
        if (atualizado is not null)
        {
            Avisar(avisos, aviso);
        }
    }

    private void Avisar(List<string> avisos, string texto, Guid? agendamentoId = null, TipoAvisoAgendamento tipo = TipoAvisoAgendamento.Geral)
    {
        avisos.Add(texto);
        Enfileirar(texto, agendamentoId, tipo);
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
                    var falhou = AtualizarSe(
                        ag.Id,
                        a => EstadosDeEspera.Contains(a.Estado),
                        a => ComTransicao(a with { UltimoAvisoPtBr = motivo }, EstadoAgendamentoProtegido.Falhou, motivo, agora));
                    if (falhou is not null)
                    {
                        Avisar(avisos, $"Agendamento {ag.IdCurto} FALHOU: {motivo}");
                    }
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
                if (Transicionar(ag, EstadoAgendamentoProtegido.Cancelado, m, agora) is not null)
                {
                    Avisar(avisos, $"Agendamento {ag.IdCurto} cancelado: {m}");
                }

                return;
            }

            relatorio = await ctx.ObterRelatorioAsync(_detector, ct).ConfigureAwait(false);
            if (relatorio.AgentesConfirmadamenteEncerrados == true)
            {
                var ciclos = ag.CiclosOciososConsecutivos + 1;
                var atualizado = AtualizarSe(ag.Id, a => a.Estado == EstadoAgendamentoProtegido.Pendente,
                    a => a with { CiclosOciososConsecutivos = ciclos >= CiclosEstabilidade ? 0 : ciclos });
                if (atualizado is null || ciclos < CiclosEstabilidade)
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
                    var atualizado = AtualizarSe(ag.Id, a => a.Estado == EstadoAgendamentoProtegido.Pendente, a => a with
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
                    Avisar(
                        avisos,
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
                ColocarEmAtraso(ag, agora, m, avisos);
                return;
            }
        }

        await AoDisparoAsync(ag, ctx, relatorio, avisos, ct).ConfigureAwait(false);
    }

    private void ColocarEmAtraso(AgendamentoProtegido ag, DateTimeOffset agora, string motivo, List<string> avisos)
    {
        var atualizado = AtualizarSe(
            ag.Id,
            a => EstadosDeEspera.Contains(a.Estado) && a.Estado != EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao,
            a => ComTransicao(
                a with { AutorizacaoSolicitadaEmUtc = null, UltimoAvisoPtBr = motivo },
                EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao,
                motivo,
                agora));
        if (atualizado is null)
        {
            return;
        }

        Avisar(
            avisos,
            $"Agendamento {ag.IdCurto} ({DescreverAcao(ag)}) ATRASADO: {motivo} " +
            $"Para executar agora envie /autorizar {ag.IdCurto} (exige confirmação de {AvaliadorExpiracaoComandos.LimiteExpiracaoPadrao.TotalSeconds:0} s); " +
            $"para descartar envie /cancelaragendamento {ag.IdCurto}. Sem resposta em {PrazoAutorizacao.TotalMinutes:0} min após este aviso será cancelado.",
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
                if (Transicionar(ag, EstadoAgendamentoProtegido.Cancelado, m, agora) is not null)
                {
                    Avisar(avisos, $"Agendamento {ag.IdCurto} ({DescreverAcao(ag)}) cancelado. {m}");
                }

                break;
            }

            case PoliticaAgendamento.AguardarConclusao:
            {
                var m = $"{descricao} Aguardando a conclusão (executa após {CiclosEstabilidade} ciclos sem trabalho; limite de {LimiteEspera.TotalHours:0} h).";
                var estadoAntes = ag.Estado;
                var atualizado = AtualizarSe(
                    ag.Id,
                    a => a.Estado == estadoAntes,
                    a => ComTransicao(
                        a with { InicioEsperaUtc = agora, CiclosOciososConsecutivos = 0, UltimoAvisoPtBr = m },
                        EstadoAgendamentoProtegido.AguardandoConclusao,
                        m,
                        agora));
                if (atualizado is not null)
                {
                    Avisar(avisos, $"Agendamento {ag.IdCurto} ({DescreverAcao(ag)}): {m} Cancele com /cancelaragendamento {ag.IdCurto}.");
                }

                break;
            }

            case PoliticaAgendamento.AguardarPrazoEHibernar:
            {
                var prazo = ag.PrazoHibernacao ?? PrazoHibernacaoPadrao;
                var m = $"{descricao} Aguardando até {prazo.TotalMinutes:0} min; se o trabalho não terminar, o notebook será HIBERNADO (nunca desligado).";
                var estadoAntes = ag.Estado;
                var atualizado = AtualizarSe(
                    ag.Id,
                    a => a.Estado == estadoAntes,
                    a => ComTransicao(
                        a with { InicioEsperaUtc = agora, PrazoExpiraEmUtc = agora.Add(prazo), CiclosOciososConsecutivos = 0, UltimoAvisoPtBr = m },
                        EstadoAgendamentoProtegido.AguardandoPrazo,
                        m,
                        agora));
                if (atualizado is not null)
                {
                    Avisar(avisos, $"Agendamento {ag.IdCurto} ({DescreverAcao(ag)}): {m} Cancele com /cancelaragendamento {ag.IdCurto}.");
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
        var atualizado = AtualizarSe(
            ag.Id,
            a => EstadosDeEspera.Contains(a.Estado)
                && a.Estado is not (EstadoAgendamentoProtegido.AguardandoAutorizacao or EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao),
            a => ComTransicao(
                a with { AutorizacaoSolicitadaEmUtc = null, UltimoAvisoPtBr = motivo },
                EstadoAgendamentoProtegido.AguardandoAutorizacao,
                motivo,
                agora));
        if (atualizado is null)
        {
            return;
        }

        // D20: sem botão de execução de longa validade. Só orienta comandos; /autorizar passa pela confirmação crítica de 60 s.
        Avisar(
            avisos,
            $"Agendamento {ag.IdCurto} ({DescreverAcao(ag)}) aguarda sua autorização: {motivo} " +
            $"Para executar agora envie /autorizar {ag.IdCurto} (exige confirmação de {AvaliadorExpiracaoComandos.LimiteExpiracaoPadrao.TotalSeconds:0} s); " +
            $"para cancelar envie /cancelaragendamento {ag.IdCurto}. Sem resposta em {PrazoAutorizacao.TotalMinutes:0} min após este aviso será cancelado e nada será executado.",
            ag.Id,
            TipoAvisoAgendamento.PedidoAutorizacao);
    }

    private async Task TratarAguardandoConclusaoAsync(AgendamentoProtegido ag, ContextoCiclo ctx, List<string> avisos, CancellationToken ct)
    {
        var agora = ctx.Agora;
        if (agora - (ag.InicioEsperaUtc ?? ag.ConfirmadoEmUtc) >= LimiteEspera)
        {
            var m = $"Limite de espera de {LimiteEspera.TotalHours:0} h atingido com trabalho ativo ou desconhecido; cancelado e nada foi executado.";
            if (Transicionar(ag, EstadoAgendamentoProtegido.Cancelado, m, agora) is not null)
            {
                Avisar(avisos, $"Agendamento {ag.IdCurto} ({DescreverAcao(ag)}) cancelado: {m}");
            }

            return;
        }

        var relatorio = await ctx.ObterRelatorioAsync(_detector, ct).ConfigureAwait(false);
        var ciclos = relatorio.Estado == EstadoAtividade.Ociosa ? ag.CiclosOciososConsecutivos + 1 : 0; // desconhecido não conta
        var atualizado = AtualizarSe(ag.Id, a => a.Estado == EstadoAgendamentoProtegido.AguardandoConclusao, a => a with { CiclosOciososConsecutivos = ciclos });
        if (atualizado is not null && ciclos >= CiclosEstabilidade)
        {
            AdicionarSePreenchido(
                avisos,
                await ExecutarAsync(atualizado, agora, $"Trabalho concluído ({ciclos} ciclos consecutivos sem atividade).", ctx, ct).ConfigureAwait(false));
        }
    }

    private async Task TratarAguardandoPrazoAsync(AgendamentoProtegido ag, ContextoCiclo ctx, List<string> avisos, CancellationToken ct)
    {
        var agora = ctx.Agora;

        // A7: prazo vencido durante parada/suspensão segue a mesma tolerância de 5 min; acima disso pede decisão.
        if (ag.PrazoExpiraEmUtc is { } expira && agora - expira > ToleranciaAtraso)
        {
            var m = $"O prazo de espera venceu há {Math.Floor((agora - expira).TotalMinutes):0} min (tolerância de {ToleranciaAtraso.TotalMinutes:0} min) enquanto o serviço estava parado ou o notebook suspenso. Nada foi executado.";
            ColocarEmAtraso(ag, agora, m, avisos);
            return;
        }

        var relatorio = await ctx.ObterRelatorioAsync(_detector, ct).ConfigureAwait(false);
        var ciclos = relatorio.Estado == EstadoAtividade.Ociosa ? ag.CiclosOciososConsecutivos + 1 : 0;
        var atualizado = AtualizarSe(ag.Id, a => a.Estado == EstadoAgendamentoProtegido.AguardandoPrazo, a => a with { CiclosOciososConsecutivos = ciclos });
        if (atualizado is null)
        {
            return;
        }

        ag = atualizado;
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
            if (Transicionar(ag, EstadoAgendamentoProtegido.Cancelado, m, agora) is not null)
            {
                Avisar(avisos, $"Agendamento {ag.IdCurto} cancelado: {m}");
            }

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
        // O prazo só conta a partir do envio bem-sucedido do pedido (AutorizacaoSolicitadaEmUtc é preenchido então).
        if (ag.AutorizacaoSolicitadaEmUtc is not { } inicio || agora - inicio < PrazoAutorizacao)
        {
            return;
        }

        var m = $"Sem resposta em {PrazoAutorizacao.TotalMinutes:0} min: agendamento cancelado e nada foi executado.";
        if (Transicionar(ag, EstadoAgendamentoProtegido.Cancelado, m, agora) is not null)
        {
            Avisar(avisos, $"Agendamento {ag.IdCurto} ({DescreverAcao(ag)}): {m}");
        }
    }

    private void TratarDisparando(AgendamentoProtegido ag, DateTimeOffset agora, List<string> avisos)
    {
        if (ag.ContagemEnergiaId is not { } contagemId)
        {
            return;
        }

        var falha = AplicarResultadoContagem(contagemId);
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

        bool temResultado;
        lock (_trava)
        {
            temResultado = _resultadosContagem.ContainsKey(contagemId);
        }

        if (!temResultado)
        {
            Cancelada(); // substituída sem ter sido executada: só ocorre após cancelamento
        }

        // Com resultado de sucesso, o sistema está desligando/reiniciando: segue Disparando até RecuperarAposInicioAsync.

        void Cancelada()
        {
            const string m = "A contagem regressiva de 30 s foi cancelada; nada foi executado.";
            var cancelado = AtualizarSe(
                ag.Id,
                a => a.Estado == EstadoAgendamentoProtegido.Disparando,
                a => ComTransicao(a with { UltimoAvisoPtBr = m }, EstadoAgendamentoProtegido.Cancelado, m, agora));
            if (cancelado is not null)
            {
                Avisar(avisos, $"Agendamento {ag.IdCurto} ({DescreverAcao(ag)}): {m}");
            }
        }
    }

    /// <summary>Resultado real da contagem de 30 s (desligar/reiniciar), por ID.</summary>
    private void AoContagemConcluida(ContagemEnergiaPendente contagem, ResultadoOperacaoEnergia resultado)
    {
        try
        {
            lock (_trava)
            {
                _resultadosContagem[contagem.Id] = resultado;
            }

            AplicarResultadoContagem(contagem.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Nunca propaga para a tarefa da contagem; o ciclo reaplica o resultado.
        }
    }

    /// <summary>Se a contagem terminou com falha, grava Falhou (com aviso enfileirado) e devolve o aviso; senão null.</summary>
    private string? AplicarResultadoContagem(Guid contagemId)
    {
        ResultadoOperacaoEnergia? resultado;
        lock (_trava)
        {
            if (!_resultadosContagem.TryGetValue(contagemId, out resultado) || resultado.Sucesso)
            {
                return null;
            }
        }

        var ag = ListarAtivos().FirstOrDefault(a => a.ContagemEnergiaId == contagemId && a.Estado == EstadoAgendamentoProtegido.Disparando);
        if (ag is null)
        {
            return null;
        }

        var m = $"A contagem de 30 s terminou, mas a ação falhou: {resultado.MensagemPtBr}";
        var atualizado = AtualizarSe(
            ag.Id,
            a => a.Estado == EstadoAgendamentoProtegido.Disparando && a.ContagemEnergiaId == contagemId,
            a => ComTransicao(a with { UltimoAvisoPtBr = m }, EstadoAgendamentoProtegido.Falhou, m, AgoraUtc));
        if (atualizado is null)
        {
            return null;
        }

        var texto = $"Agendamento {ag.IdCurto} ({DescreverAcao(ag)}) FALHOU: {m}";
        Enfileirar(texto);
        return texto;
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
    /// Grava "Disparando" (compare-and-set atômico + persistência) ANTES de chamar a ação e devolve o aviso em pt-BR
    /// (vazio se adiado ou se o estado mudou no meio, ex.: cancelamento). Desligar/reiniciar usam a contagem
    /// cancelável de 30 s; hibernar/suspender executam direto.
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
        }

        var estadoEsperado = ag.Estado;
        var disparado = AtualizarSe(
            ag.Id,
            a => a.Estado == estadoEsperado,
            a => ComTransicao(a with { DisparadoEmUtc = agora }, EstadoAgendamentoProtegido.Disparando, motivo, agora));
        if (disparado is null)
        {
            return string.Empty; // cancelado ou alterado durante a espera: nada é executado
        }

        if (ehEnergia)
        {
            ctx?.MarcarEnergiaDisparada();
        }

        ag = disparado;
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
                        AtualizarSe(
                            ag.Id,
                            a => a.Estado == EstadoAgendamentoProtegido.Disparando,
                            a => ComTransicao(a, EstadoAgendamentoProtegido.Pendente, "Sessão indisponível; nova tentativa no próximo ciclo (dentro da tolerância).", agora));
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
                    // O resultado só chega quando a chamada retorna (após a retomada); registra Concluido/Falhou aqui.
                    var tipo = acao == AcaoAgendamento.Hibernar ? TipoAcaoEnergiaCritica.Hibernar : TipoAcaoEnergiaCritica.Suspender;
                    var res = await _acoesEnergia.ExecutarAcaoImediataAsync(tipo, ct).ConfigureAwait(false);
                    return Finalizar(ag, AgoraUtc, res.Sucesso, res.MensagemPtBr, rotulo);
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

                    // Mantém "Disparando" (o Windows pode reiniciar/desligar); o resultado real da contagem é aplicado por ID.
                    AtualizarSe(
                        ag.Id,
                        a => a.Estado == EstadoAgendamentoProtegido.Disparando,
                        a => a with { ContagemEnergiaId = contagem.Id, UltimoAvisoPtBr = res.MensagemPtBr });
                    var falhaImediata = AplicarResultadoContagem(contagem.Id); // contagem que já terminou antes de gravarmos o ID
                    return falhaImediata ?? $"{rotulo}: {res.MensagemPtBr}";
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var m = $"Falha inesperada ao executar ({ex.GetType().Name}); o resultado é incerto e a ação não será repetida.";
            AtualizarSe(
                ag.Id,
                a => a.Estado == EstadoAgendamentoProtegido.Disparando,
                a => ComTransicao(a with { UltimoAvisoPtBr = m }, EstadoAgendamentoProtegido.Falhou, m, agora));
            return $"{rotulo} FALHOU: {m}";
        }
    }

    private string Finalizar(AgendamentoProtegido ag, DateTimeOffset agora, bool sucesso, string mensagem, string rotulo)
    {
        AtualizarSe(
            ag.Id,
            a => a.Estado == EstadoAgendamentoProtegido.Disparando,
            a => ComTransicao(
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

    /// <summary>
    /// Compare-and-set: só aplica a mutação se o agendamento existir, não for terminal e a condição valer (tudo sob a
    /// trava do repositório). Retorna null — sem alterar nada — caso contrário.
    /// </summary>
    private AgendamentoProtegido? AtualizarSe(
        Guid id,
        Func<AgendamentoProtegido, bool> condicao,
        Func<AgendamentoProtegido, AgendamentoProtegido> mutacao)
    {
        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var atual = estado.Agendamentos.FirstOrDefault(a => a.Id == id);
            if (atual is null || atual.EhTerminal || !condicao(atual))
            {
                return null;
            }

            var novo = mutacao(atual);
            _repositorio.Salvar(estado with
            {
                Agendamentos = estado.Agendamentos.Select(a => a.Id == id ? novo : a).ToArray(),
                AtualizadoEmUtc = AgoraUtc
            });
            return novo;
        }
    }

    private AgendamentoProtegido? Transicionar(AgendamentoProtegido ag, EstadoAgendamentoProtegido novo, string motivo, DateTimeOffset agora)
    {
        var esperado = ag.Estado;
        return AtualizarSe(
            ag.Id,
            a => a.Estado == esperado,
            a => ComTransicao(a with { UltimoAvisoPtBr = motivo }, novo, motivo, agora));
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
        var texto = $"{acao} {DescreverGatilho(s.Gatilho, s.ExecutarEmUtc)}; {politica}.";
        return string.IsNullOrWhiteSpace(s.AvisoPtBr) ? texto : $"{texto} {s.AvisoPtBr}";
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
