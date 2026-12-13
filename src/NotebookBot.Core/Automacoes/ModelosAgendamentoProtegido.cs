using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Automacoes;

public enum AcaoAgendamento
{
    Desligar = 1,
    Reiniciar = 2,
    Hibernar = 3,
    Suspender = 4,
    AbrirAplicativo = 5,
    FecharAplicativo = 6
}

public enum GatilhoAgendamento
{
    HorarioFixo = 1,
    AposIntervalo = 2,
    QuandoAgentesTerminarem = 3
}

public enum PoliticaAgendamento
{
    AguardarConclusao = 1,
    AguardarPrazoEHibernar = 2,
    SolicitarAutorizacao = 3,
    Cancelar = 4
}

public enum EstadoAgendamentoProtegido
{
    Pendente = 1,
    AguardandoConclusao = 2,
    AguardandoPrazo = 3,
    AguardandoAutorizacao = 4,
    AtrasadoAguardandoDecisao = 5,
    Disparando = 6,
    Concluido = 7,
    Cancelado = 8,
    Interrompido = 9,
    Falhou = 10
}

public sealed record TransicaoAgendamento(
    DateTimeOffset EmUtc,
    EstadoAgendamentoProtegido Estado,
    string MotivoPtBr);

/// <summary>
/// Agendamento protegido (N6.3). Só existe no repositório depois da confirmação crítica de uso único (D20):
/// <see cref="ConfirmadoEmUtc"/> é sempre preenchido. Os campos de controle (contadores, prazos) são persistidos
/// para que o serviço retome corretamente após reinício.
/// </summary>
public sealed record AgendamentoProtegido(
    Guid Id,
    string IdCurto,
    AcaoAgendamento Acao,
    AplicativoSessaoAutorizado? Aplicativo,
    GatilhoAgendamento Gatilho,
    DateTimeOffset? ExecutarEmUtc,
    PoliticaAgendamento Politica,
    TimeSpan? PrazoHibernacao,
    EstadoAgendamentoProtegido Estado,
    DateTimeOffset CriadoEmUtc,
    DateTimeOffset ConfirmadoEmUtc,
    long UsuarioId,
    IReadOnlyList<TransicaoAgendamento> Historico,
    DateTimeOffset? InicioEsperaUtc = null,
    DateTimeOffset? PrazoExpiraEmUtc = null,
    DateTimeOffset? AutorizacaoSolicitadaEmUtc = null,
    int CiclosOciososConsecutivos = 0,
    bool AvisoDesconhecidoEnviado = false,
    Guid? ContagemEnergiaId = null,
    string? UltimoAvisoPtBr = null,
    DateTimeOffset? DisparadoEmUtc = null)
{
    public bool EhTerminal => Estado is EstadoAgendamentoProtegido.Concluido
        or EstadoAgendamentoProtegido.Cancelado
        or EstadoAgendamentoProtegido.Interrompido
        or EstadoAgendamentoProtegido.Falhou;

    public bool EhAcaoEnergia => Acao is AcaoAgendamento.Desligar or AcaoAgendamento.Reiniciar
        or AcaoAgendamento.Hibernar or AcaoAgendamento.Suspender;
}

/// <summary>Pedido ainda não confirmado de criação de agendamento (memória apenas; nunca persistido antes da confirmação).</summary>
public sealed record SolicitacaoAgendamento(
    AcaoAgendamento Acao,
    AplicativoSessaoAutorizado? Aplicativo,
    GatilhoAgendamento Gatilho,
    DateTimeOffset? ExecutarEmUtc,
    PoliticaAgendamento Politica,
    TimeSpan? PrazoHibernacao,
    string? AvisoPtBr = null);

public sealed record ResultadoAgendamentoProtegido(
    bool Sucesso,
    string MensagemPtBr,
    AgendamentoProtegido? Agendamento = null)
{
    public static ResultadoAgendamentoProtegido Ok(string mensagem, AgendamentoProtegido? agendamento = null) =>
        new(true, mensagem, agendamento);

    public static ResultadoAgendamentoProtegido Falha(string mensagem) => new(false, mensagem, null);
}

/// <summary>Proposta registrada em memória aguardando a confirmação crítica de 60 s.</summary>
public sealed record PropostaAgendamento(
    string IdProposta,
    long UsuarioId,
    SolicitacaoAgendamento Solicitacao,
    DateTimeOffset CriadaEmUtc,
    string ResumoPtBr);

public enum TipoAvisoAgendamento
{
    Geral = 0,
    /// <summary>Pedido de autorização: o prazo de 15 min só começa a contar quando ele for enviado com sucesso.</summary>
    PedidoAutorizacao = 1
}

/// <summary>Aviso pt-BR persistido (outbox): reenviado a cada ciclo até o envio ao dono ter sucesso.</summary>
public sealed record AvisoPendente(
    Guid Id,
    string TextoPtBr,
    DateTimeOffset CriadoEmUtc,
    bool Enviado,
    DateTimeOffset? EnviadoEmUtc = null,
    Guid? AgendamentoId = null,
    TipoAvisoAgendamento Tipo = TipoAvisoAgendamento.Geral);

public sealed record EstadoAgendamentosProtegidos(
    int Versao,
    IReadOnlyList<AgendamentoProtegido> Agendamentos,
    DateTimeOffset AtualizadoEmUtc,
    IReadOnlyList<AvisoPendente>? Avisos = null);

/// <summary>Fonte dos agendamentos já confirmados lida pelo gateway (D20), no lugar da lista em memória.</summary>
public interface IFonteAgendamentosConfirmados
{
    IReadOnlyList<AgendamentoConfirmado> ObterAgendamentosConfirmados();
}

public interface IRepositorioAgendamentosProtegidos
{
    EstadoAgendamentosProtegidos CarregarOuCriarPadrao();
    void Salvar(EstadoAgendamentosProtegidos estado);
}

/// <summary>
/// Detector fail-closed usado quando nenhuma implementação real de <see cref="IDetectorAtividade"/> está registrada:
/// sempre informa estado desconhecido (nunca "ocioso").
/// </summary>
public sealed class DetectorAtividadeIndisponivel : IDetectorAtividade
{
    private readonly IRelogio _relogio;

    public DetectorAtividadeIndisponivel(IRelogio relogio)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
    }

    public Task<RelatorioAtividade> AvaliarAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new RelatorioAtividade(
            EstadoAtividade.Desconhecida,
            [],
            ["detector de atividade não configurado"],
            ["arquivos não salvos"],
            AgentesEmExecucao: false,
            AgentesConfirmadamenteEncerrados: null,
            SegundosOciosoSessao: null,
            AvaliadoEmUtc: _relogio.AgoraUtc.ToUniversalTime()));
}
