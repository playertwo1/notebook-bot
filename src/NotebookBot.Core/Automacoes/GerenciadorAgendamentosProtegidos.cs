using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Painel;

namespace NotebookBot.Core.Automacoes;

/// <summary>
/// Fachada pública do agendador protegido (N6.3, decisões N6.1 itens 1–10): ações de energia e de aplicativos só são
/// executadas sem intervenção quando o detector de atividade confirma ausência de trabalho; trabalho ativo ou desconhecido
/// segue a política escolhida (padrão: pedir autorização, com cancelamento automático em 15 min). Nunca substitui hibernação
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

    private readonly RepositorioEstadoAgendamentosInterno _estado;
    private readonly FormatadorAgendamentosProtegidos _formatador;
    private readonly ValidadorECriadorAgendamentos _validador;
    private readonly ExecutorAcoesAgendadas _executor;
    private readonly AvaliadorCicloAgendamentos _avaliador;

    public GerenciadorAgendamentosProtegidos(
        IRepositorioAgendamentosProtegidos repositorio,
        IRelogio relogio,
        IDetectorAtividade detector,
        IExecutorAcoesEnergiaAgendadas acoesEnergia,
        IControleEnergia controleEnergia,
        IControladorAplicativosAgendados aplicativos,
        Func<string>? obterPerfilAtivo = null,
        Func<bool>? obterModoAutonomoAtivo = null,
        TimeZoneInfo? fusoLocal = null,
        IProvedorInicioSistema? provedorBoot = null,
        Func<TimeZoneInfo>? obterFuso = null,
        ISinalPainel? sinalPainel = null)
    {
        ArgumentNullException.ThrowIfNull(repositorio);
        ArgumentNullException.ThrowIfNull(relogio);
        ArgumentNullException.ThrowIfNull(detector);
        ArgumentNullException.ThrowIfNull(acoesEnergia);
        ArgumentNullException.ThrowIfNull(controleEnergia);
        ArgumentNullException.ThrowIfNull(aplicativos);

        var provedorFuso = obterFuso ?? (fusoLocal is null ? FusoLocalAtual.Obter : () => fusoLocal);
        var perfil = obterPerfilAtivo ?? (() => "equilibrado");
        var modoAutonomo = obterModoAutonomoAtivo ?? (() => false);

        _estado = new RepositorioEstadoAgendamentosInterno(repositorio, relogio, provedorFuso, sinalPainel);
        _formatador = new FormatadorAgendamentosProtegidos(provedorFuso);
        _validador = new ValidadorECriadorAgendamentos(_estado, controleEnergia, aplicativos, _formatador);
        _executor = new ExecutorAcoesAgendadas(_estado, acoesEnergia, aplicativos, provedorBoot, perfil, modoAutonomo, _formatador);
        _avaliador = new AvaliadorCicloAgendamentos(_estado, detector, acoesEnergia, _validador, _executor);
    }

    /// <summary>Fuso local lido a cada uso (nunca fixado na construção).</summary>
    public TimeZoneInfo FusoLocal => _estado.FusoLocal;

    public DateTimeOffset AgoraUtc => _estado.AgoraUtc;

    public IReadOnlyList<AgendamentoProtegido> Listar() => _estado.Listar();

    public IReadOnlyList<AgendamentoProtegido> ListarAtivos() => _estado.ListarAtivos();

    public AgendamentoProtegido? ObterPorId(string? id) => _estado.ObterPorId(id);

    /// <summary>Agendamentos confirmados e ainda vivos, lidos do repositório (D20): nunca descartados por expiração de comandos.</summary>
    public IReadOnlyList<AgendamentoConfirmado> ObterAgendamentosConfirmados() => _estado.ObterAgendamentosConfirmados();

    /// <summary>Avisos ainda não enviados ao dono (persistidos). Pedidos de autorização obsoletos são descartados.</summary>
    public IReadOnlyList<AvisoPendente> ObterAvisosPendentes() => _estado.ObterAvisosPendentes();

    /// <summary>Marca o aviso como enviado. Para pedidos de autorização, o prazo de 15 min começa agora.</summary>
    public void MarcarAvisoEnviado(Guid avisoId) => _estado.MarcarAvisoEnviado(avisoId);

    /// <summary>Valida a solicitação sem persistir nada. Retorna a mensagem de erro em pt-BR ou null se válida.</summary>
    public Task<string?> ValidarSolicitacaoAsync(SolicitacaoAgendamento s, CancellationToken cancellationToken = default)
        => _validador.ValidarSolicitacaoAsync(s, cancellationToken);

    /// <summary>Registra a proposta em memória; só vira agendamento persistido na confirmação crítica de uso único.</summary>
    public PropostaAgendamento RegistrarProposta(long usuarioId, SolicitacaoAgendamento solicitacao)
        => _validador.RegistrarProposta(usuarioId, solicitacao);

    public Task<ResultadoAgendamentoProtegido> ConfirmarPropostaAsync(
        string idProposta,
        long usuarioId,
        CancellationToken cancellationToken = default)
        => _validador.ConfirmarPropostaAsync(idProposta, usuarioId, cancellationToken);

    /// <summary>Cria e persiste o agendamento (chamada após a confirmação crítica de 60 s). Revalida tudo.</summary>
    public Task<ResultadoAgendamentoProtegido> CriarAsync(
        SolicitacaoAgendamento solicitacao,
        long usuarioId,
        CancellationToken cancellationToken = default)
        => _validador.CriarAsync(solicitacao, usuarioId, cancellationToken);

    /// <summary>
    /// Migra os agendamentos de aplicativos pendentes do agendador legado da N5 para este agendador (abrir → AbrirAplicativo;
    /// fechar → FecharAplicativo, que sempre pede autorização), preservando horário e tolerância, e os marca como migrados
    /// no estado antigo. Idempotente. Retorna quantos foram migrados.
    /// </summary>
    public int MigrarAgendamentosLegados(long usuarioId) => _validador.MigrarAgendamentosLegados(usuarioId);

    /// <summary>
    /// Cancela um agendamento ativo. Não exige confirmação crítica (ação conservadora; segue sujeita ao D20 de 60 s).
    /// A transição é condicional e atômica: se o worker já disparou ou finalizou, o estado não é alterado.
    /// Não espera o ciclo (que pode estar aguardando o detector): a transição condicional impede a execução.
    /// </summary>
    public ResultadoAgendamentoProtegido Cancelar(string? id) => _executor.Cancelar(id);

    /// <summary>Verifica se o agendamento aguarda decisão do dono (usado para validar /autorizar antes da confirmação crítica).</summary>
    public ResultadoAgendamentoProtegido ValidarAutorizacao(string? id) => _executor.ValidarAutorizacao(id);

    /// <summary>Executa agora um agendamento aguardando decisão. Só chamar após a confirmação crítica de uso único (60 s).</summary>
    public Task<ResultadoAgendamentoProtegido> AutorizarAsync(
        string? id,
        long usuarioId,
        CancellationToken cancellationToken = default)
        => _executor.AutorizarAsync(id, usuarioId, cancellationToken);

    /// <summary>
    /// Item 9: agendamento em "Disparando" nunca é reexecutado. O instante em que "Disparando" foi gravado é comparado com o
    /// início do boot atual do Windows: com boot posterior, reiniciar e desligar viram Concluido (o notebook voltou);
    /// sem boot novo (só o serviço reiniciou) ou nas demais ações vira Interrompido com mensagem de incerteza.
    /// Zera os contadores de estabilidade (a evidência anterior não vale após a parada).
    /// </summary>
    public Task<IReadOnlyList<string>> RecuperarAposInicioAsync(CancellationToken cancellationToken = default)
        => _executor.RecuperarAposInicioAsync(cancellationToken);

    public Task<IReadOnlyList<string>> AvaliarCicloAsync(DateTimeOffset agoraUtc, CancellationToken cancellationToken = default)
        => _avaliador.AvaliarCicloAsync(agoraUtc, cancellationToken);

    public static string NomeAcao(AcaoAgendamento acao) => FormatadorAgendamentosProtegidos.NomeAcao(acao);

    public static string NomeEstado(EstadoAgendamentoProtegido estado) => FormatadorAgendamentosProtegidos.NomeEstado(estado);

    public string DescreverAcao(AgendamentoProtegido a, AcaoAgendamento? acaoEfetiva = null)
        => FormatadorAgendamentosProtegidos.DescreverAcao(a, acaoEfetiva);

    public string DescreverCurto(AgendamentoProtegido a) => _formatador.DescreverCurto(a);

    public string Resumir(SolicitacaoAgendamento s) => _formatador.Resumir(s);
}
