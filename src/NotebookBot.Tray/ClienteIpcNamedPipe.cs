using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using NotebookBot.Core;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;

namespace NotebookBot.Tray;

public sealed class VersaoProtocoloIncompativelIpcException : Exception
{
    public VersaoProtocoloIncompativelIpcException()
    {
    }

    public VersaoProtocoloIncompativelIpcException(string message)
        : base(message)
    {
    }

    public VersaoProtocoloIncompativelIpcException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Cliente Named Pipe local autenticado da bandeja WPF com verificação do SID do servidor contra impostores (N1.4, D13).
/// </summary>
public sealed class ClienteIpcNamedPipe : IAsyncDisposable
{
    private readonly OpcoesIpcCliente _opcoes;
    private readonly IRelogio _relogio;
    private readonly IResolvedorIdentidadePipe _resolvedorIdentidade;
    private readonly IDespachanteAcoesSessao _despachanteSessao;
    private readonly Guid _sessaoClienteId = Guid.NewGuid();
    private NamedPipeClientStream? _pipeClient;
    private CanalBidirecionalIpc? _canal;
    private byte[]? _chaveTransitoSessao;
    private Task? _tarefaLeitura;
    private long _sequenciaPing;
    private int _disposed;

    /// <summary>Disparado quando o serviço avisa que o painel mudou (PainelInvalidado, com debounce no serviço).</summary>
    public event Action? PainelInvalidado;

    public ClienteIpcNamedPipe(
        OpcoesIpcCliente opcoes,
        IRelogio relogio,
        IResolvedorIdentidadePipe resolvedorIdentidade,
        IDespachanteAcoesSessao despachanteSessao)
    {
        _opcoes = opcoes ?? throw new ArgumentNullException(nameof(opcoes));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _resolvedorIdentidade = resolvedorIdentidade ?? throw new ArgumentNullException(nameof(resolvedorIdentidade));
        _despachanteSessao = despachanteSessao ?? throw new ArgumentNullException(nameof(despachanteSessao));
    }

    public bool EstaConectado => Volatile.Read(ref _disposed) == 0 && _canal is { EstaAtivo: true };
    public int? VersaoNegociada { get; private set; }

    public async Task ConectarAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var (nomePipe, sidServidorEsperado) = _opcoes.Validar();

        var pipeClient = new NamedPipeClientStream(
            serverName: ProtocoloIpc.ServidorLocalObrigatorio,
            pipeName: nomePipe,
            desiredAccessRights: FabricaAclPipeWindows.DireitosMinimosCliente,
            options: PipeOptions.Asynchronous,
            impersonationLevel: TokenImpersonationLevel.Identification,
            inheritability: HandleInheritability.None);

        try
        {
            using (var ctsConexao = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                ctsConexao.CancelAfter(_opcoes.PoliticaTimeout.TimeoutConexao);
                try
                {
                    await pipeClient.ConnectAsync(ctsConexao.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && ctsConexao.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"Tempo limite de conexão ao Named Pipe '{nomePipe}' excedido ({_opcoes.PoliticaTimeout.TimeoutConexao.TotalMilliseconds:0} ms).");
                }
            }

            var identidadeServidor = _resolvedorIdentidade.ObterIdentidadeServidor(pipeClient);
            if (identidadeServidor.EhAcessoRemoto)
            {
                throw new UnauthorizedAccessException("Servidor IPC remoto rejeitado pelo cliente.");
            }

            if (!FabricaAclPipeWindows.SidsIguais(identidadeServidor.SidUsuario, sidServidorEsperado.Value))
            {
                throw new UnauthorizedAccessException(
                    $"Servidor IPC impostor rejeitado: SID '{SanitizadorLogSeguro.MascararSid(identidadeServidor.SidUsuario)}' não corresponde ao esperado.");
            }

            using var ecdhCliente = CriptografiaTransitoIpc.CriarParChavesEfemero();
            var chavePublicaCliente = CriptografiaTransitoIpc.ExportarChavePublicaBase64(ecdhCliente);

            var handshake = EnquadramentoIpc.CriarEnvelope(
                TipoMensagemIpc.Handshake,
                new HandshakeIpc(
                    VersaoMinimaSuportada: ProtocoloIpc.VersaoMinimaSuportada,
                    VersaoMaximaSuportada: ProtocoloIpc.VersaoAtual,
                    OrigemCliente: SanitizadorLogSeguro.SanitizarTexto(_opcoes.OrigemCliente, 64),
                    SessaoClienteId: _sessaoClienteId,
                    ChavePublicaEcdhBase64: chavePublicaCliente),
                _relogio.AgoraUtc);

            await EnquadramentoIpc.EscreverEnvelopeAsync(
                pipeClient,
                handshake,
                _opcoes.TamanhoMaximoMensagemBytes,
                _opcoes.PoliticaTimeout.TimeoutHandshake,
                cancellationToken).ConfigureAwait(false);

            var respostaEnvelope = await EnquadramentoIpc.LerEnvelopeAsync(
                pipeClient,
                _opcoes.TamanhoMaximoMensagemBytes,
                _opcoes.PoliticaTimeout.TimeoutHandshake,
                cancellationToken).ConfigureAwait(false)
                ?? throw new IOException("Servidor encerrou o canal durante o handshake.");

            if (respostaEnvelope.Tipo == TipoMensagemIpc.ErroProtocolo)
            {
                var erro = EnquadramentoIpc.DesserializarPayload<ErroProtocoloIpc>(respostaEnvelope);
                if (string.Equals(erro.Codigo, "versao_incompativel", StringComparison.Ordinal))
                {
                    throw new VersaoProtocoloIncompativelIpcException(
                        SanitizadorLogSeguro.SanitizarTexto(erro.MensagemSegura));
                }

                throw new InvalidDataException(
                    $"Erro de protocolo IPC ({SanitizadorLogSeguro.SanitizarTexto(erro.Codigo)}): {SanitizadorLogSeguro.SanitizarTexto(erro.MensagemSegura)}");
            }

            if (respostaEnvelope.Tipo != TipoMensagemIpc.RespostaHandshake)
            {
                throw new InvalidDataException("Resposta inicial inesperada durante o handshake IPC.");
            }

            var respostaHandshake = EnquadramentoIpc.DesserializarPayload<RespostaHandshakeIpc>(respostaEnvelope);
            if (!respostaHandshake.Aceito)
            {
                if (string.Equals(respostaHandshake.CodigoResultado, "versao_incompativel", StringComparison.Ordinal))
                {
                    throw new VersaoProtocoloIncompativelIpcException(
                        SanitizadorLogSeguro.SanitizarTexto(respostaHandshake.MensagemSegura));
                }

                throw new UnauthorizedAccessException(
                    SanitizadorLogSeguro.SanitizarTexto(respostaHandshake.MensagemSegura));
            }

            if (!ProtocoloIpc.EhVersaoCompativel(respostaHandshake.VersaoNegociada))
            {
                throw new VersaoProtocoloIncompativelIpcException(
                    $"Versão negociada pelo servidor ({respostaHandshake.VersaoNegociada}) não é compatível.");
            }

            byte[]? chaveTransito = null;
            if (!string.IsNullOrWhiteSpace(respostaHandshake.ChavePublicaEcdhBase64))
            {
                chaveTransito = CriptografiaTransitoIpc.DerivarChaveSessao(
                    ecdhCliente,
                    respostaHandshake.ChavePublicaEcdhBase64,
                    _sessaoClienteId);
            }

            VersaoNegociada = respostaHandshake.VersaoNegociada;
            _chaveTransitoSessao = chaveTransito;
            _pipeClient = pipeClient;
            _canal = new CanalBidirecionalIpc(
                pipeClient,
                _opcoes.TamanhoMaximoMensagemBytes,
                _opcoes.PoliticaTimeout,
                TratarMensagemDoServidorAsync);
            _tarefaLeitura = _canal.IniciarLeituraAsync(cancellationToken);
        }
        catch
        {
            CriptografiaTransitoIpc.ZerarChave(ref _chaveTransitoSessao);
            var canal = Interlocked.Exchange(ref _canal, null);
            Interlocked.Exchange(ref _pipeClient, null);
            _tarefaLeitura = null;

            try
            {
                if (canal is not null)
                {
                    await canal.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await pipeClient.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    public Task AguardarDesconexaoAsync(CancellationToken cancellationToken)
    {
        if (_tarefaLeitura is null)
        {
            return Task.CompletedTask;
        }

        return _tarefaLeitura.WaitAsync(cancellationToken);
    }

    public async Task<PongIpc> EnviarPingAsync(CancellationToken cancellationToken)
    {
        var canal = ObterCanalAtivo();
        var seq = Interlocked.Increment(ref _sequenciaPing);
        var requisicao = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.Ping,
            new PingIpc(seq, _relogio.AgoraUtc),
            _relogio.AgoraUtc);

        var resposta = await canal.EnviarEReceberAsync(
            requisicao,
            _opcoes.PoliticaTimeout.TimeoutLeituraEscrita,
            cancellationToken).ConfigureAwait(false);

        if (resposta.Tipo != TipoMensagemIpc.Pong)
        {
            throw new InvalidDataException("Resposta inesperada para Ping IPC.");
        }

        return EnquadramentoIpc.DesserializarPayload<PongIpc>(resposta);
    }

    public async Task<EstadoServicoIpc> SolicitarEstadoServicoAsync(CancellationToken cancellationToken)
    {
        var canal = ObterCanalAtivo();
        var requisicao = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.SolicitarEstadoServico,
            new SolicitarEstadoServicoIpc(_relogio.AgoraUtc),
            _relogio.AgoraUtc);

        var resposta = await canal.EnviarEReceberAsync(
            requisicao,
            _opcoes.PoliticaTimeout.TimeoutLeituraEscrita,
            cancellationToken).ConfigureAwait(false);

        if (resposta.Tipo != TipoMensagemIpc.EstadoServico)
        {
            throw new InvalidDataException("Resposta inesperada para solicitação de estado do serviço.");
        }

        return EnquadramentoIpc.DesserializarPayload<EstadoServicoIpc>(resposta);
    }

    public Task<PainelServicoIpc> ObterPainelAsync(CancellationToken cancellationToken)
    {
        return EnviarRequisicaoTipadaAsync<SolicitarPainelIpc, PainelServicoIpc>(
            TipoMensagemIpc.SolicitarPainel,
            new SolicitarPainelIpc(_relogio.AgoraUtc),
            TipoMensagemIpc.Painel,
            cancellationToken);
    }

    public Task<ResultadoAcaoPainelIpc> ExecutarAcaoPainelAsync(
        SolicitacaoAcaoPainelIpc solicitacao,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solicitacao);
        return EnviarRequisicaoTipadaAsync<SolicitacaoAcaoPainelIpc, ResultadoAcaoPainelIpc>(
            TipoMensagemIpc.SolicitarAcaoPainel,
            solicitacao,
            TipoMensagemIpc.ResultadoAcaoPainel,
            cancellationToken);
    }

    public async Task<StatusVinculoIpc> SolicitarStatusVinculoAsync(CancellationToken cancellationToken)
    {
        return await EnviarRequisicaoTipadaAsync<SolicitarStatusVinculoIpc, StatusVinculoIpc>(
            TipoMensagemIpc.SolicitarStatusVinculo,
            new SolicitarStatusVinculoIpc(_relogio.AgoraUtc),
            TipoMensagemIpc.StatusVinculo,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<DesafioVinculoGeradoIpc> GerarDesafioVinculoAsync(
        bool ehTrocaProprietario,
        CancellationToken cancellationToken)
    {
        return await EnviarRequisicaoTipadaAsync<GerarDesafioVinculoIpc, DesafioVinculoGeradoIpc>(
            TipoMensagemIpc.GerarDesafioVinculo,
            new GerarDesafioVinculoIpc(ehTrocaProprietario, _relogio.AgoraUtc),
            TipoMensagemIpc.DesafioVinculoGerado,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ResultadoOperacaoVinculoIpc> ConfirmarVinculoAsync(
        Guid solicitacaoId,
        long userIdEsperado,
        CancellationToken cancellationToken)
    {
        return await EnviarRequisicaoTipadaAsync<ConfirmarVinculoIpc, ResultadoOperacaoVinculoIpc>(
            TipoMensagemIpc.ConfirmarVinculo,
            new ConfirmarVinculoIpc(solicitacaoId, userIdEsperado),
            TipoMensagemIpc.ResultadoOperacaoVinculo,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ResultadoOperacaoVinculoIpc> RejeitarVinculoAsync(
        Guid solicitacaoId,
        CancellationToken cancellationToken)
    {
        return await EnviarRequisicaoTipadaAsync<RejeitarVinculoIpc, ResultadoOperacaoVinculoIpc>(
            TipoMensagemIpc.RejeitarVinculo,
            new RejeitarVinculoIpc(solicitacaoId),
            TipoMensagemIpc.ResultadoOperacaoVinculo,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ResultadoOperacaoVinculoIpc> RotacionarTokenAsync(
        string novoTokenBot,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(novoTokenBot))
        {
            throw new ArgumentException("O token do bot Telegram não pode estar vazio.", nameof(novoTokenBot));
        }

        var canal = ObterCanalAtivo();
        var chaveTransito = _chaveTransitoSessao;
        if (chaveTransito is null)
        {
            throw new InvalidOperationException("Canal IPC não negociou chave efêmera de proteção em trânsito.");
        }

        var correlacaoId = Guid.NewGuid();
        var (nonceBase64, tokenCifradoBase64, tagBase64) = CriptografiaTransitoIpc.CifrarSegredo(
            chaveTransito,
            novoTokenBot.Trim(),
            correlacaoId);

        var requisicao = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.RotacionarToken,
            new RotacionarTokenIpc(nonceBase64, tokenCifradoBase64, tagBase64),
            _relogio.AgoraUtc,
            correlacaoId: correlacaoId);

        var resposta = await canal.EnviarEReceberAsync(
            requisicao,
            _opcoes.PoliticaTimeout.TimeoutLeituraEscrita,
            cancellationToken).ConfigureAwait(false);

        if (resposta.Tipo == TipoMensagemIpc.ErroProtocolo)
        {
            var erro = EnquadramentoIpc.DesserializarPayload<ErroProtocoloIpc>(resposta);
            throw new InvalidOperationException(SanitizadorLogSeguro.SanitizarTexto(erro.MensagemSegura));
        }

        if (resposta.Tipo != TipoMensagemIpc.ResultadoOperacaoVinculo)
        {
            throw new InvalidDataException($"Resposta inesperada para operação IPC {TipoMensagemIpc.RotacionarToken}.");
        }

        return EnquadramentoIpc.DesserializarPayload<ResultadoOperacaoVinculoIpc>(resposta);
    }

    private async Task<TResposta> EnviarRequisicaoTipadaAsync<TRequisicao, TResposta>(
        TipoMensagemIpc tipoRequisicao,
        TRequisicao payload,
        TipoMensagemIpc tipoRespostaEsperado,
        CancellationToken cancellationToken)
    {
        var canal = ObterCanalAtivo();
        var requisicao = EnquadramentoIpc.CriarEnvelope(tipoRequisicao, payload, _relogio.AgoraUtc);
        var resposta = await canal.EnviarEReceberAsync(
            requisicao,
            _opcoes.PoliticaTimeout.TimeoutLeituraEscrita,
            cancellationToken).ConfigureAwait(false);

        if (resposta.Tipo == TipoMensagemIpc.ErroProtocolo)
        {
            var erro = EnquadramentoIpc.DesserializarPayload<ErroProtocoloIpc>(resposta);
            throw new InvalidOperationException(SanitizadorLogSeguro.SanitizarTexto(erro.MensagemSegura));
        }

        if (resposta.Tipo != tipoRespostaEsperado)
        {
            throw new InvalidDataException($"Resposta inesperada para operação IPC {tipoRequisicao}.");
        }

        return EnquadramentoIpc.DesserializarPayload<TResposta>(resposta);
    }

    public async Task EnviarEventoSessaoAsync(EventoSessaoIpc evento, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(evento);
        var canal = ObterCanalAtivo();
        var envelope = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.EventoSessao,
            evento,
            _relogio.AgoraUtc,
            correlacaoId: evento.ComandoIdCorrelacionado);

        await canal.EnviarAsync(envelope, cancellationToken).ConfigureAwait(false);
    }

    private async Task TratarMensagemDoServidorAsync(EnvelopeIpc envelope, CancellationToken cancellationToken)
    {
        var canal = _canal;
        if (canal is null)
        {
            return;
        }

        if (envelope.Tipo == TipoMensagemIpc.ComandoSessao)
        {
            var comando = EnquadramentoIpc.DesserializarPayload<ComandoSessaoIpc>(envelope);
            var evento = await _despachanteSessao.DespacharAsync(comando, cancellationToken).ConfigureAwait(false);
            var resposta = EnquadramentoIpc.CriarEnvelope(
                TipoMensagemIpc.EventoSessao,
                evento,
                _relogio.AgoraUtc,
                correlacaoId: envelope.CorrelacaoId);
            await canal.EnviarAsync(resposta, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (envelope.Tipo == TipoMensagemIpc.PainelInvalidado)
        {
            PainelInvalidado?.Invoke();
            return;
        }

        if (envelope.Tipo == TipoMensagemIpc.Ping)
        {
            var ping = EnquadramentoIpc.DesserializarPayload<PingIpc>(envelope);
            var pong = EnquadramentoIpc.CriarEnvelope(
                TipoMensagemIpc.Pong,
                new PongIpc(ping.Sequencia, _relogio.AgoraUtc),
                _relogio.AgoraUtc,
                correlacaoId: envelope.CorrelacaoId);
            await canal.EnviarAsync(pong, cancellationToken).ConfigureAwait(false);
        }
    }

    private CanalBidirecionalIpc ObterCanalAtivo()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_canal is null || !_canal.EstaAtivo)
        {
            throw new IOException("O cliente IPC não está conectado ao serviço.");
        }

        return _canal;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CriptografiaTransitoIpc.ZerarChave(ref _chaveTransitoSessao);
        var canal = Interlocked.Exchange(ref _canal, null);
        var pipeClient = Interlocked.Exchange(ref _pipeClient, null);
        _tarefaLeitura = null;

        try
        {
            if (canal is not null)
            {
                await canal.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            if (pipeClient is not null)
            {
                await pipeClient.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
