using Microsoft.Extensions.Logging;
using NotebookBot.Core;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;
using NotebookBot.Core.Telegram;
using NotebookBot.Service.Painel;

namespace NotebookBot.Service.Ipc;

/// <summary>
/// Processa requisições de painel, ações de painel e vínculo Telegram recebidas via IPC,
/// além de emitir invalidações de painel com debounce pelo barramento de sessão.
/// </summary>
public sealed partial class DespachanteRequisicoesPainel : IDespachanteRequisicoesPainel
{
    private static readonly TimeSpan IntervaloDebounceInvalidacaoPainel = TimeSpan.FromSeconds(2);

    private sealed record TokenExecucaoIpc(CancellationToken Token);

    private readonly IRelogio _relogio;
    private readonly IEnviadorComandosSessaoIpc _enviadorSessao;
    private readonly ILogger<DespachanteRequisicoesPainel> _logger;
    private readonly GerenciadorVinculoTelegram? _gerenciadorVinculo;
    private readonly MontadorPainelServico? _montadorPainel;
    private readonly ProcessadorAcoesPainel? _processadorPainel;
    private readonly object _travaPainel = new();
    private bool _invalidacaoPainelAgendada;
    private string _motivoInvalidacaoPainel = string.Empty;
    private TokenExecucaoIpc _tokenExecucao = new(CancellationToken.None);

    public DespachanteRequisicoesPainel(
        IRelogio relogio,
        IEnviadorComandosSessaoIpc enviadorSessao,
        ILogger<DespachanteRequisicoesPainel> logger,
        GerenciadorVinculoTelegram? gerenciadorVinculo = null,
        MontadorPainelServico? montadorPainel = null,
        ProcessadorAcoesPainel? processadorPainel = null,
        ISinalPainel? sinalPainel = null)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _enviadorSessao = enviadorSessao ?? throw new ArgumentNullException(nameof(enviadorSessao));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _gerenciadorVinculo = gerenciadorVinculo;
        _montadorPainel = montadorPainel;
        _processadorPainel = processadorPainel;
        if (sinalPainel is not null)
        {
            sinalPainel.Sinalizado += AoSinalizarPainel;
        }
    }

    public void DefinirTokenExecucao(CancellationToken tokenExecucao)
    {
        Volatile.Write(ref _tokenExecucao, new TokenExecucaoIpc(tokenExecucao));
    }

    public bool PodeTratar(TipoMensagemIpc tipo)
    {
        return tipo is TipoMensagemIpc.SolicitarStatusVinculo
            or TipoMensagemIpc.GerarDesafioVinculo
            or TipoMensagemIpc.ConfirmarVinculo
            or TipoMensagemIpc.RejeitarVinculo
            or TipoMensagemIpc.RotacionarToken
            or TipoMensagemIpc.SolicitarPainel
            or TipoMensagemIpc.SolicitarAcaoPainel;
    }

    public Task<EnvelopeIpc?> DespacharAsync(
        EnvelopeIpc envelope,
        byte[]? chaveTransitoSessao,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        return envelope.Tipo switch
        {
            TipoMensagemIpc.SolicitarStatusVinculo => TratarSolicitarStatusVinculoAsync(envelope.CorrelacaoId, cancellationToken),
            TipoMensagemIpc.GerarDesafioVinculo => Task.FromResult<EnvelopeIpc?>(TratarGerarDesafioVinculo(envelope)),
            TipoMensagemIpc.ConfirmarVinculo => TratarConfirmarVinculoAsync(envelope, cancellationToken),
            TipoMensagemIpc.RejeitarVinculo => TratarRejeitarVinculoAsync(envelope, cancellationToken),
            TipoMensagemIpc.RotacionarToken => TratarRotacionarTokenAsync(envelope, chaveTransitoSessao, cancellationToken),
            TipoMensagemIpc.SolicitarPainel => TratarSolicitarPainelAsync(envelope.CorrelacaoId, cancellationToken),
            TipoMensagemIpc.SolicitarAcaoPainel => TratarSolicitarAcaoPainelAsync(envelope, cancellationToken),
            _ => Task.FromResult<EnvelopeIpc?>(null)
        };
    }

    private async Task<EnvelopeIpc?> TratarSolicitarStatusVinculoAsync(Guid correlacaoId, CancellationToken cancellationToken)
    {
        if (_gerenciadorVinculo is null)
        {
            return CriarErroVinculoIndisponivel(correlacaoId);
        }

        var status = await _gerenciadorVinculo.ObterStatusAsync(cancellationToken).ConfigureAwait(false);
        return EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.StatusVinculo,
            MapearStatusVinculoIpc(status),
            _relogio.AgoraUtc,
            correlacaoId: correlacaoId);
    }

    private EnvelopeIpc TratarGerarDesafioVinculo(EnvelopeIpc envelope)
    {
        if (_gerenciadorVinculo is null)
        {
            return CriarErroVinculoIndisponivel(envelope.CorrelacaoId);
        }

        var pedido = EnquadramentoIpc.DesserializarPayload<GerarDesafioVinculoIpc>(envelope);
        var desafio = _gerenciadorVinculo.GerarDesafioLocal(pedido.EhTrocaProprietario);
        return EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.DesafioVinculoGerado,
            new DesafioVinculoGeradoIpc(
                desafio.CodigoTemporario,
                desafio.CriadoEmUtc,
                desafio.ExpiraEmUtc,
                desafio.EhTrocaProprietario),
            _relogio.AgoraUtc,
            correlacaoId: envelope.CorrelacaoId);
    }

    private async Task<EnvelopeIpc?> TratarConfirmarVinculoAsync(EnvelopeIpc envelope, CancellationToken cancellationToken)
    {
        if (_gerenciadorVinculo is null)
        {
            return CriarErroVinculoIndisponivel(envelope.CorrelacaoId);
        }

        var pedido = EnquadramentoIpc.DesserializarPayload<ConfirmarVinculoIpc>(envelope);
        var (sucesso, mensagem, _) = await _gerenciadorVinculo
            .ConfirmarVinculoLocalAsync(pedido.SolicitacaoId, pedido.UserIdEsperado, cancellationToken)
            .ConfigureAwait(false);
        var statusAtual = await _gerenciadorVinculo.ObterStatusAsync(cancellationToken).ConfigureAwait(false);
        return EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.ResultadoOperacaoVinculo,
            new ResultadoOperacaoVinculoIpc(sucesso, SanitizadorLogSeguro.SanitizarTexto(mensagem), MapearStatusVinculoIpc(statusAtual)),
            _relogio.AgoraUtc,
            correlacaoId: envelope.CorrelacaoId);
    }

    private async Task<EnvelopeIpc?> TratarRejeitarVinculoAsync(EnvelopeIpc envelope, CancellationToken cancellationToken)
    {
        if (_gerenciadorVinculo is null)
        {
            return CriarErroVinculoIndisponivel(envelope.CorrelacaoId);
        }

        var pedido = EnquadramentoIpc.DesserializarPayload<RejeitarVinculoIpc>(envelope);
        var (sucesso, mensagem) = _gerenciadorVinculo.RejeitarVinculoLocal(pedido.SolicitacaoId);
        var statusAtual = await _gerenciadorVinculo.ObterStatusAsync(cancellationToken).ConfigureAwait(false);
        return EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.ResultadoOperacaoVinculo,
            new ResultadoOperacaoVinculoIpc(sucesso, SanitizadorLogSeguro.SanitizarTexto(mensagem), MapearStatusVinculoIpc(statusAtual)),
            _relogio.AgoraUtc,
            correlacaoId: envelope.CorrelacaoId);
    }

    private async Task<EnvelopeIpc?> TratarRotacionarTokenAsync(
        EnvelopeIpc envelope,
        byte[]? chaveTransitoSessao,
        CancellationToken cancellationToken)
    {
        if (_gerenciadorVinculo is null)
        {
            return CriarErroVinculoIndisponivel(envelope.CorrelacaoId);
        }

        if (chaveTransitoSessao is null)
        {
            return EnquadramentoIpc.CriarEnvelope(
                TipoMensagemIpc.ErroProtocolo,
                new ErroProtocoloIpc(
                    "chave_transporte_ausente",
                    "Rotação de token exige proteção criptográfica efêmera em trânsito."),
                _relogio.AgoraUtc,
                correlacaoId: envelope.CorrelacaoId);
        }

        var pedido = EnquadramentoIpc.DesserializarPayload<RotacionarTokenIpc>(envelope);
        string tokenDecifrado;
        try
        {
            tokenDecifrado = CriptografiaTransitoIpc.DecifrarSegredo(
                chaveTransitoSessao,
                pedido.NonceBase64,
                pedido.TokenCifradoBase64,
                pedido.TagAutenticacaoBase64,
                envelope.CorrelacaoId);
        }
        catch (InvalidDataException ex)
        {
            return EnquadramentoIpc.CriarEnvelope(
                TipoMensagemIpc.ErroProtocolo,
                new ErroProtocoloIpc(
                    "segredo_transito_invalido",
                    SanitizadorLogSeguro.SanitizarTexto(ex.Message)),
                _relogio.AgoraUtc,
                correlacaoId: envelope.CorrelacaoId);
        }

        var resultado = await _gerenciadorVinculo
            .RotacionarTokenLocalAsync(tokenDecifrado, cancellationToken)
            .ConfigureAwait(false);
        var statusAtual = await _gerenciadorVinculo.ObterStatusAsync(cancellationToken).ConfigureAwait(false);
        return EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.ResultadoOperacaoVinculo,
            new ResultadoOperacaoVinculoIpc(
                resultado.Sucesso,
                SanitizadorLogSeguro.SanitizarTexto(resultado.MensagemSeguraPtBr),
                MapearStatusVinculoIpc(statusAtual)),
            _relogio.AgoraUtc,
            correlacaoId: envelope.CorrelacaoId);
    }

    private async Task<EnvelopeIpc?> TratarSolicitarPainelAsync(Guid correlacaoId, CancellationToken cancellationToken)
    {
        if (_montadorPainel is null)
        {
            return EnquadramentoIpc.CriarEnvelope(
                TipoMensagemIpc.ErroProtocolo,
                new ErroProtocoloIpc("painel_indisponivel", "Painel do serviço não configurado neste servidor."),
                _relogio.AgoraUtc,
                correlacaoId: correlacaoId);
        }

        var painel = await _montadorPainel.MontarAsync(cancellationToken).ConfigureAwait(false);
        return EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.Painel,
            painel,
            _relogio.AgoraUtc,
            correlacaoId: correlacaoId);
    }

    private async Task<EnvelopeIpc?> TratarSolicitarAcaoPainelAsync(EnvelopeIpc envelope, CancellationToken cancellationToken)
    {
        var solicitacao = EnquadramentoIpc.DesserializarPayload<SolicitacaoAcaoPainelIpc>(envelope);
        var resultado = _processadorPainel is null
            ? new ResultadoAcaoPainelIpc(solicitacao.IdSolicitacao, false, "Controle do painel indisponível neste serviço.")
            : await _processadorPainel.ProcessarAsync(solicitacao, cancellationToken).ConfigureAwait(false);
        if (solicitacao.Acao is AcaoPainel.AbrirAplicativo or AcaoPainel.FecharAplicativo)
        {
            _montadorPainel?.InvalidarCacheAplicativos();
        }

        return EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.ResultadoAcaoPainel,
            resultado,
            _relogio.AgoraUtc,
            correlacaoId: envelope.CorrelacaoId);
    }

    private EnvelopeIpc CriarErroVinculoIndisponivel(Guid correlacaoId)
    {
        return EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.ErroProtocolo,
            new ErroProtocoloIpc("vinculo_indisponivel", "Gerenciador de vínculo Telegram não configurado neste servidor."),
            _relogio.AgoraUtc,
            correlacaoId: correlacaoId);
    }

    private static StatusVinculoIpc MapearStatusVinculoIpc(StatusVinculoTelegram status)
    {
        return new StatusVinculoIpc(
            PossuiTokenConfigurado: status.PossuiTokenConfigurado,
            BotId: status.BotId,
            BotUsername: status.BotUsername,
            PossuiProprietarioVinculado: status.PossuiProprietarioVinculado,
            ProprietarioUserId: status.ProprietarioUserId,
            ProprietarioUsername: status.ProprietarioUsername,
            VersaoSessao: status.VersaoSessao,
            PossuiDesafioAtivo: status.PossuiDesafioAtivo,
            DesafioExpiraEmUtc: status.DesafioExpiraEmUtc,
            SolicitacaoPendente: status.SolicitacaoPendente);
    }

    /// <summary>
    /// Rajada de sinais dentro da janela de debounce vira um único PainelInvalidado, enviado ao fim da janela.
    /// Nunca dispara por timer: só quando um produtor sinaliza mudança.
    /// </summary>
    private void AoSinalizarPainel(string motivoPtBr)
    {
        lock (_travaPainel)
        {
            _motivoInvalidacaoPainel = motivoPtBr;
            if (_invalidacaoPainelAgendada)
            {
                return;
            }

            _invalidacaoPainelAgendada = true;
        }

        _ = EnviarPainelInvalidadoAposDebounceAsync(Volatile.Read(ref _tokenExecucao).Token);
    }

    private async Task EnviarPainelInvalidadoAposDebounceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await EnviarPainelInvalidadoAposDebounceCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Encerramento do serviço: nada a fazer.
        }
        catch (Exception ex)
        {
            LogFalhaEnvioPainelInvalidado(_logger, ex.GetType().Name);
        }
    }

    private async Task EnviarPainelInvalidadoAposDebounceCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(IntervaloDebounceInvalidacaoPainel, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_travaPainel)
            {
                _invalidacaoPainelAgendada = false;
            }

            return;
        }

        string motivo;
        lock (_travaPainel)
        {
            _invalidacaoPainelAgendada = false;
            motivo = _motivoInvalidacaoPainel;
        }

        var envelope = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.PainelInvalidado,
            new PainelInvalidadoIpc(SanitizadorLogSeguro.SanitizarTexto(motivo, 200), _relogio.AgoraUtc),
            _relogio.AgoraUtc);

        await _enviadorSessao.TentarEnviarEnvelopeAtivoAsync(envelope, cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Envio de aviso de painel ao cliente falhou ({TipoExcecao}); o cliente busca o painel ao reconectar.")]
    private static partial void LogFalhaEnvioPainelInvalidado(ILogger logger, string tipoExcecao);
}
