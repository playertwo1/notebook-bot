using System.IO.Pipes;
using System.Security;
using System.Security.Principal;
using NotebookBot.Core;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Service.Ipc;

/// <summary>
/// Executa a validação de identidade do SO, versão de protocolo e negociação ECDH do handshake IPC.
/// </summary>
internal sealed class AutenticadorHandshakeIpc
{
    private readonly OpcoesIpcServidor _opcoes;
    private readonly IRelogio _relogio;
    private readonly IResolvedorIdentidadePipe _resolvedorIdentidade;
    private readonly Action<string, string> _registrarRejeicao;

    public AutenticadorHandshakeIpc(
        OpcoesIpcServidor opcoes,
        IRelogio relogio,
        IResolvedorIdentidadePipe resolvedorIdentidade,
        Action<string, string> registrarRejeicao)
    {
        _opcoes = opcoes;
        _relogio = relogio;
        _resolvedorIdentidade = resolvedorIdentidade;
        _registrarRejeicao = registrarRejeicao;
    }

    public async Task<(IdentidadePeerPipe Identidade, HandshakeIpc Handshake, byte[]? ChaveTransito)?> ExecutarHandshakeAutenticadoAsync(
        NamedPipeServerStream pipeServer,
        SecurityIdentifier sidProprietario,
        CancellationToken stoppingToken)
    {
        EnvelopeIpc? envelopeHandshake;
        try
        {
            envelopeHandshake = await EnquadramentoIpc.LerEnvelopeAsync(
                pipeServer, _opcoes.TamanhoMaximoMensagemBytes, _opcoes.PoliticaTimeout.TimeoutHandshake, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or TimeoutException or IOException)
        {
            _registrarRejeicao("handshake_invalido_ou_expirado", SanitizadorLogSeguro.SanitizarTexto(ex.Message));
            return null;
        }

        IdentidadePeerPipe identidade;
        try
        {
            identidade = _resolvedorIdentidade.ObterIdentidadeCliente(pipeServer);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or InvalidOperationException)
        {
            _registrarRejeicao("falha_verificacao_so", SanitizadorLogSeguro.SanitizarTexto(ex.Message));
            return null;
        }

        if (identidade.EhAcessoRemoto)
        {
            _registrarRejeicao("acesso_remoto_bloqueado", SanitizadorLogSeguro.MascararSid(identidade.SidUsuario));
            return null;
        }

        if (!ClienteAutorizado(identidade.SidUsuario, sidProprietario))
        {
            _registrarRejeicao("sid_nao_autorizado", SanitizadorLogSeguro.MascararSid(identidade.SidUsuario));
            return null;
        }

        if (envelopeHandshake is null || envelopeHandshake.Tipo != TipoMensagemIpc.Handshake)
        {
            _registrarRejeicao("mensagem_inicial_nao_handshake", "Handshake obrigatório.");
            await TentarEnviarErroAsync(pipeServer, envelopeHandshake?.CorrelacaoId ?? Guid.NewGuid(), "handshake_obrigatorio", "O primeiro quadro deve ser um handshake versionado.", stoppingToken).ConfigureAwait(false);
            return null;
        }

        HandshakeIpc handshake;
        try
        {
            handshake = EnquadramentoIpc.DesserializarPayload<HandshakeIpc>(envelopeHandshake);
        }
        catch (InvalidDataException ex)
        {
            _registrarRejeicao("payload_handshake_invalido", SanitizadorLogSeguro.SanitizarTexto(ex.Message));
            return null;
        }

        if (!ProtocoloIpc.EhVersaoCompativel(envelopeHandshake.VersaoProtocolo)
            || handshake.VersaoMinimaSuportada > ProtocoloIpc.VersaoAtual
            || handshake.VersaoMaximaSuportada < ProtocoloIpc.VersaoMinimaSuportada)
        {
            _registrarRejeicao("versao_incompativel", $"Versão recebida={envelopeHandshake.VersaoProtocolo} faixa=[{handshake.VersaoMinimaSuportada}..{handshake.VersaoMaximaSuportada}]");
            var recusa = EnquadramentoIpc.CriarEnvelope(
                TipoMensagemIpc.RespostaHandshake,
                new RespostaHandshakeIpc(false, 0, "versao_incompativel", $"Versão de protocolo incompatível. Suportada: {ProtocoloIpc.VersaoAtual}."),
                _relogio.AgoraUtc,
                correlacaoId: envelopeHandshake.CorrelacaoId);
            await TentarEscreverSeguroAsync(pipeServer, recusa, stoppingToken).ConfigureAwait(false);
            return null;
        }

        byte[]? chaveTransitoSessao = null;
        string? chavePublicaServidorBase64 = null;
        if (!string.IsNullOrWhiteSpace(handshake.ChavePublicaEcdhBase64))
        {
            try
            {
                using var ecdhServidor = CriptografiaTransitoIpc.CriarParChavesEfemero();
                chaveTransitoSessao = CriptografiaTransitoIpc.DerivarChaveSessao(ecdhServidor, handshake.ChavePublicaEcdhBase64, handshake.SessaoClienteId);
                chavePublicaServidorBase64 = CriptografiaTransitoIpc.ExportarChavePublicaBase64(ecdhServidor);
            }
            catch (InvalidDataException ex)
            {
                _registrarRejeicao("chave_transito_invalida", SanitizadorLogSeguro.SanitizarTexto(ex.Message));
                return null;
            }
        }

        var respostaAceite = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.RespostaHandshake,
            new RespostaHandshakeIpc(true, ProtocoloIpc.VersaoAtual, "ok", "Sessão local autenticada.", chavePublicaServidorBase64),
            _relogio.AgoraUtc,
            correlacaoId: envelopeHandshake.CorrelacaoId);

        await EnquadramentoIpc.EscreverEnvelopeAsync(
            pipeServer, respostaAceite, _opcoes.TamanhoMaximoMensagemBytes, _opcoes.PoliticaTimeout.TimeoutHandshake, stoppingToken).ConfigureAwait(false);

        return (identidade, handshake, chaveTransitoSessao);
    }

    private bool ClienteAutorizado(string sidCliente, SecurityIdentifier sidProprietario) =>
        FabricaAclPipeWindows.SidsIguais(sidCliente, sidProprietario.Value)
        || (_opcoes.PermitirLocalSystemComoCliente && FabricaAclPipeWindows.SidsIguais(sidCliente, FabricaAclPipeWindows.ObterSidLocalSystem().Value));

    private async Task TentarEnviarErroAsync(Stream stream, Guid correlacaoId, string codigo, string mensagemSegura, CancellationToken cancellationToken)
    {
        var envelope = EnquadramentoIpc.CriarEnvelope(TipoMensagemIpc.ErroProtocolo, new ErroProtocoloIpc(codigo, SanitizadorLogSeguro.SanitizarTexto(mensagemSegura)), _relogio.AgoraUtc, correlacaoId: correlacaoId);
        await TentarEscreverSeguroAsync(stream, envelope, cancellationToken).ConfigureAwait(false);
    }

    private async Task TentarEscreverSeguroAsync(Stream stream, EnvelopeIpc envelope, CancellationToken cancellationToken)
    {
        try
        {
            await EnquadramentoIpc.EscreverEnvelopeAsync(stream, envelope, _opcoes.TamanhoMaximoMensagemBytes, _opcoes.PoliticaTimeout.TimeoutHandshake, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidDataException or OperationCanceledException)
        {
            // Ignorado durante rejeição/encerramento de cliente.
        }
    }
}
