using System.Text.Json;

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
    ErroProtocolo = 9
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
    ConsultarEstadoSessao = 4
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
    FalhaValidacao = 4
}

/// <summary>
/// Envelope versionado de transporte IPC local.
/// </summary>
public sealed record EnvelopeIpc(
    int VersaoProtocolo,
    TipoMensagemIpc Tipo,
    Guid CorrelacaoId,
    DateTimeOffset EnviadoEmUtc,
    JsonElement Payload);

public sealed record HandshakeIpc(
    int VersaoMinimaSuportada,
    int VersaoMaximaSuportada,
    string OrigemCliente,
    Guid SessaoClienteId);

public sealed record RespostaHandshakeIpc(
    bool Aceito,
    int VersaoNegociada,
    string CodigoResultado,
    string MensagemSegura);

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
    DateTimeOffset SolicitadoEmUtc)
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

        if (Acao == TipoAcaoSessao.AbrirAplicativoAutorizado && AplicativoAlvo == AplicativoSessaoAutorizado.Nenhum)
        {
            mensagemErro = "A ação de abertura exige um aplicativo autorizado do catálogo.";
            return false;
        }

        if (Acao != TipoAcaoSessao.AbrirAplicativoAutorizado && AplicativoAlvo != AplicativoSessaoAutorizado.Nenhum)
        {
            mensagemErro = "Somente a ação de abertura pode informar um aplicativo alvo.";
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
    DateTimeOffset OcorridoEmUtc);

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
