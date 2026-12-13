using System.Text.Json;
using NotebookBot.Core.Aplicativos;

namespace NotebookBot.Core.Ipc;

public enum TipoMensagemIpc
{
    Handshake = 1,
    RespostaHandshake = 2,
    Ping = 3,
    Pong = 4,
    SolicitarEstadoServico = 5,
    EstadoServico = 6,
    ComandoSessao = 7,
    EventoSessao = 8,
    ErroProtocolo = 9,
    SolicitarStatusVinculo = 10,
    StatusVinculo = 11,
    GerarDesafioVinculo = 12,
    DesafioVinculoGerado = 13,
    ConfirmarVinculo = 14,
    RejeitarVinculo = 15,
    RotacionarToken = 16,
    ResultadoOperacaoVinculo = 17,
    SolicitarPainel = 18,
    Painel = 19,
    SolicitarAcaoPainel = 20,
    ResultadoAcaoPainel = 21,
    PainelInvalidado = 22
}

public enum EstadoOperacionalServico
{
    Inicializando = 0,
    Ativo = 1,
    BloqueadoConfiguracao = 2,
    Encerrando = 3
}

/// <summary>
/// Ações de sessão estritamente tipadas suportadas na fase N1 (D1, D6, D13), sem execução livre.
/// </summary>
public enum TipoAcaoSessao
{
    ApagarTela = 1,
    ReacenderTela = 2,
    AbrirAplicativoAutorizado = 3,
    ConsultarEstadoSessao = 4,
    BloquearSessao = 5,
    AjustarBrilho = 6,
    DefinirTempoVideo = 7,
    InibirSuspensao = 8,
    PermitirSuspensao = 9,
    FecharAplicativoAutorizado = 10,
    ReiniciarAplicativoAutorizado = 11,
    ListarProcessosAutorizados = 12,
    ConsultarCotasOpenUsage = 13,
    ConsultarAtividadeSessao = 14
}

/// <summary>
/// Catálogo fechado de aplicativos autorizados da sessão interativa (D1, D5).
/// </summary>
public enum AplicativoSessaoAutorizado
{
    Nenhum = 0,
    T3Code = 1,
    OpenUsage = 2,
    Lumen = 3,
    Claude = 4,
    Codex = 5,
    Antigravity = 6,
    Orca = 7,
    HermesAgent = 8
}

public enum StatusExecucaoSessao
{
    SimuladoComSucesso = 1,
    Rejeitado = 2,
    SessaoIndisponivel = 3,
    FalhaValidacao = 4,
    ExecutadoComSucesso = 5,
    FalhaExecucao = 6
}

/// <summary>
/// Envelope versionado de transporte IPC local.
/// </summary>
public sealed record EnvelopeIpc(
    int VersaoProtocolo,
    TipoMensagemIpc Tipo,
    Guid CorrelacaoId,
    DateTimeOffset EnviadoEmUtc,
    JsonElement Payload)
{
    public override string ToString() =>
        $"EnvelopeIpc(Versao={VersaoProtocolo}, Tipo={Tipo}, CorrelacaoId={CorrelacaoId})";
}

public sealed record HandshakeIpc(
    int VersaoMinimaSuportada,
    int VersaoMaximaSuportada,
    string OrigemCliente,
    Guid SessaoClienteId,
    string? ChavePublicaEcdhBase64 = null);

public sealed record RespostaHandshakeIpc(
    bool Aceito,
    int VersaoNegociada,
    string CodigoResultado,
    string MensagemSegura,
    string? ChavePublicaEcdhBase64 = null);

public sealed record PingIpc(
    long Sequencia,
    DateTimeOffset EnviadoEmUtc);

public sealed record PongIpc(
    long Sequencia,
    DateTimeOffset RecebidoEmUtc);

public sealed record SolicitarEstadoServicoIpc(
    DateTimeOffset SolicitadoEmUtc);

public sealed record EstadoServicoIpc(
    EstadoOperacionalServico EstadoOperacional,
    DateTimeOffset IniciadoEmUtc,
    DateTimeOffset AtualizadoEmUtc,
    bool SessaoInterativaConectada,
    bool ModoSimulado,
    int VersaoProtocoloAtiva,
    string ResumoSeguro);

public sealed record ComandoSessaoIpc(
    Guid ComandoId,
    TipoAcaoSessao Acao,
    AplicativoSessaoAutorizado AplicativoAlvo,
    DateTimeOffset SolicitadoEmUtc,
    int? ParametroNumerico = null,
    int? ParametroSecundario = null)
{
    public bool Validar(out string? mensagemErro)
    {
        if (ComandoId == Guid.Empty)
        {
            mensagemErro = "O identificador do comando de sessão não pode ser vazio.";
            return false;
        }

        if (!Enum.IsDefined(Acao))
        {
            mensagemErro = "A ação de sessão informada não é reconhecida.";
            return false;
        }

        if (!Enum.IsDefined(AplicativoAlvo))
        {
            mensagemErro = "O aplicativo alvo informado não pertence ao catálogo autorizado.";
            return false;
        }

        var acaoComAplicativo = Acao is TipoAcaoSessao.AbrirAplicativoAutorizado
            or TipoAcaoSessao.FecharAplicativoAutorizado
            or TipoAcaoSessao.ReiniciarAplicativoAutorizado;

        if (acaoComAplicativo && AplicativoAlvo == AplicativoSessaoAutorizado.Nenhum)
        {
            mensagemErro = "A ação de aplicativo exige um aplicativo autorizado do catálogo.";
            return false;
        }

        if (!acaoComAplicativo && AplicativoAlvo != AplicativoSessaoAutorizado.Nenhum)
        {
            mensagemErro = "Somente ações de aplicativo podem informar um aplicativo alvo.";
            return false;
        }

        if (Acao == TipoAcaoSessao.AjustarBrilho && ParametroNumerico is not (>= 0 and <= 100))
        {
            mensagemErro = "O brilho da tela deve estar entre 0% e 100%.";
            return false;
        }

        if (Acao == TipoAcaoSessao.DefinirTempoVideo
            && (ParametroNumerico is null or < 0 || ParametroSecundario is < 0))
        {
            mensagemErro = "O tempo de desligamento do vídeo deve ser não negativo.";
            return false;
        }

        mensagemErro = null;
        return true;
    }
}

public sealed record EventoSessaoIpc(
    Guid EventoId,
    Guid? ComandoIdCorrelacionado,
    TipoAcaoSessao Acao,
    AplicativoSessaoAutorizado AplicativoAlvo,
    StatusExecucaoSessao Status,
    bool ModoSimulado,
    string ResumoSeguro,
    DateTimeOffset OcorridoEmUtc,
    bool? TelaApagada = null,
    bool? SessaoBloqueada = null,
    int? BrilhoPercentual = null,
    int? TempoVideoAcSegundos = null,
    int? TempoVideoDcSegundos = null,
    bool? SuspensaoInibida = null,
    IReadOnlyList<ProcessoAutorizadoEmExecucao>? ProcessosAutorizados = null,
    IReadOnlyList<EvidenciaSaidaProcessoAutorizado>? SaidasObservadas = null,
    ResumoCotasOpenUsage? CotasOpenUsage = null,
    IReadOnlyList<AplicativoSessaoAutorizado>? AplicativosNaoVerificaveis = null,
    int? SegundosOcioso = null,
    int DownloadsParciaisRecentes = 0);

public sealed record ErroProtocoloIpc(
    string Codigo,
    string MensagemSegura);

/// <summary>
/// Despachante desacoplado de ações dependentes da sessão interativa (D13).
/// </summary>
public interface IDespachanteAcoesSessao
{
    Task<EventoSessaoIpc> DespacharAsync(ComandoSessaoIpc comando, CancellationToken cancellationToken);
}

/// <summary>
/// Permite à bandeja observar eventos de execução emitidos pelo despachante local.
/// </summary>
public interface IObservadorEventosSessaoIpc
{
    event Action<EventoSessaoIpc>? EventoGerado;
}

public sealed record SolicitarStatusVinculoIpc(
    DateTimeOffset SolicitadoEmUtc);

public sealed record StatusVinculoIpc(
    bool PossuiTokenConfigurado,
    long? BotId,
    string? BotUsername,
    bool PossuiProprietarioVinculado,
    long? ProprietarioUserId,
    string? ProprietarioUsername,
    long VersaoSessao,
    bool PossuiDesafioAtivo,
    DateTimeOffset? DesafioExpiraEmUtc,
    NotebookBot.Core.Telegram.SolicitacaoVinculoPendente? SolicitacaoPendente);

public sealed record GerarDesafioVinculoIpc(
    bool EhTrocaProprietario,
    DateTimeOffset SolicitadoEmUtc);

public sealed record DesafioVinculoGeradoIpc(
    string CodigoTemporario,
    DateTimeOffset CriadoEmUtc,
    DateTimeOffset ExpiraEmUtc,
    bool EhTrocaProprietario)
{
    public override string ToString() =>
        $"DesafioVinculoGeradoIpc(ExpiraEmUtc={ExpiraEmUtc:O}, EhTrocaProprietario={EhTrocaProprietario})";
}

public sealed record ConfirmarVinculoIpc(
    Guid SolicitacaoId,
    long UserIdEsperado);

public sealed record RejeitarVinculoIpc(
    Guid SolicitacaoId);

public sealed record RotacionarTokenIpc(
    string NonceBase64,
    string TokenCifradoBase64,
    string TagAutenticacaoBase64)
{
    public override string ToString() => "RotacionarTokenIpc([protegido])";
}

public sealed record ResultadoOperacaoVinculoIpc(
    bool Sucesso,
    string MensagemSeguraPtBr,
    StatusVinculoIpc? StatusAtualizado);

/// <summary>Pedido de fotografia do painel. A resposta é <c>PainelServicoIpc</c> (tipo Painel).</summary>
public sealed record SolicitarPainelIpc(DateTimeOffset SolicitadoEmUtc);

/// <summary>Aviso do serviço de que o painel mudou. Enviado sem resposta, com debounce de 2 s.</summary>
public sealed record PainelInvalidadoIpc(string MotivoPtBr, DateTimeOffset OcorridoEmUtc);
