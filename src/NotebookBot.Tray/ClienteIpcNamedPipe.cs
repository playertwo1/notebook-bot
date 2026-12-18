using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Runtime.ExceptionServices;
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
    internal const int LimiteConcorrenciaConsultasPadrao = 4;

    private readonly OpcoesIpcCliente _opcoes;
    private readonly IRelogio _relogio;
    private readonly IResolvedorIdentidadePipe _resolvedorIdentidade;
    private readonly IDespachanteAcoesSessao _despachanteSessao;
    private readonly Guid _sessaoClienteId = Guid.NewGuid();
    private readonly SemaphoreSlim _semaforoConsultas;
    private readonly object _travaFilas = new();
    private readonly Dictionary<ChaveFilaComando, Task> _caudasPorFila = new();
    private readonly ConcurrentDictionary<long, Task> _tarefasComandosEmVoo = new();
    private NamedPipeClientStream? _pipeClient;
    private CanalBidirecionalIpc? _canal;
    private CancellationTokenSource? _ctsSessao;
    private Exception? _falhaDespacho;
    private byte[]? _chaveTransitoSessao;
    private Task? _tarefaLeitura;
    private long _sequenciaPing;
    private long _sequenciaComandoEmVoo;
    private int _disposed;

    private readonly record struct ChaveFilaComando(bool EhFilaGlobal, AplicativoSessaoAutorizado Aplicativo);

    /// <summary>Disparado quando o serviço avisa que o painel mudou (PainelInvalidado, com debounce no serviço).</summary>
    public event Action? PainelInvalidado;

    public ClienteIpcNamedPipe(
        OpcoesIpcCliente opcoes,
        IRelogio relogio,
        IResolvedorIdentidadePipe resolvedorIdentidade,
        IDespachanteAcoesSessao despachanteSessao)
        : this(opcoes, relogio, resolvedorIdentidade, despachanteSessao, LimiteConcorrenciaConsultasPadrao)
    {
    }

    internal ClienteIpcNamedPipe(
        OpcoesIpcCliente opcoes,
        IRelogio relogio,
        IResolvedorIdentidadePipe resolvedorIdentidade,
        IDespachanteAcoesSessao despachanteSessao,
        int limiteConcorrenciaConsultas)
    {
        _opcoes = opcoes ?? throw new ArgumentNullException(nameof(opcoes));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _resolvedorIdentidade = resolvedorIdentidade ?? throw new ArgumentNullException(nameof(resolvedorIdentidade));
        _despachanteSessao = despachanteSessao ?? throw new ArgumentNullException(nameof(despachanteSessao));
        if (limiteConcorrenciaConsultas <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limiteConcorrenciaConsultas), "O limite de concorrência deve ser positivo.");
        }

        _semaforoConsultas = new SemaphoreSlim(limiteConcorrenciaConsultas, limiteConcorrenciaConsultas);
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
            IniciarCanalEmStream(pipeClient, cancellationToken);
        }
        catch
        {
            CriptografiaTransitoIpc.ZerarChave(ref _chaveTransitoSessao);
            var ctsSessao = Interlocked.Exchange(ref _ctsSessao, null);
            var canal = Interlocked.Exchange(ref _canal, null);
            Interlocked.Exchange(ref _pipeClient, null);
            _tarefaLeitura = null;

            try
            {
                if (ctsSessao is not null)
                {
                    await ctsSessao.CancelAsync().ConfigureAwait(false);
                }

                if (canal is not null)
                {
                    await canal.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                ctsSessao?.Dispose();
                await pipeClient.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    internal void ConectarEmStreamParaTestes(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        VersaoNegociada = ProtocoloIpc.VersaoAtual;
        IniciarCanalEmStream(stream, cancellationToken);
    }

    private void IniciarCanalEmStream(Stream stream, CancellationToken cancellationToken)
    {
        var ctsSessao = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var canal = new CanalBidirecionalIpc(
            stream,
            _opcoes.TamanhoMaximoMensagemBytes,
            _opcoes.PoliticaTimeout,
            TratarMensagemDoServidorAsync);

        _ctsSessao = ctsSessao;
        _canal = canal;
        var tarefaLeituraCanal = canal.IniciarLeituraAsync(ctsSessao.Token);
        _tarefaLeitura = MonitorarCicloSessaoAsync(tarefaLeituraCanal, ctsSessao);
    }

    private async Task MonitorarCicloSessaoAsync(Task tarefaLeituraCanal, CancellationTokenSource ctsSessao)
    {
        Exception? falhaCanal = null;
        try
        {
            await tarefaLeituraCanal.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ctsSessao.IsCancellationRequested)
        {
            // Encerramento normal ou desencadeado por falha de despacho.
        }
        catch (Exception ex)
        {
            falhaCanal = ex;
        }
        finally
        {
            try
            {
                await ctsSessao.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Sessão já descartada.
            }

            await AguardarTarefasEmVooAsync().ConfigureAwait(false);
        }

        var falhaDespacho = Volatile.Read(ref _falhaDespacho);
        if (falhaDespacho is not null and not (IOException or ObjectDisposedException))
        {
            ExceptionDispatchInfo.Capture(falhaDespacho).Throw();
        }

        if (falhaCanal is not null)
        {
            ExceptionDispatchInfo.Capture(falhaCanal).Throw();
        }
    }

    private async Task AguardarTarefasEmVooAsync()
    {
        while (true)
        {
            var pendentes = _tarefasComandosEmVoo.Values.ToArray();
            if (pendentes.Length == 0)
            {
                return;
            }

            try
            {
                await Task.WhenAll(pendentes).ConfigureAwait(false);
            }
            catch
            {
                // Exceções individuais já foram tratadas e registradas pelo executor em voo.
            }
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
            var ctsSessao = _ctsSessao;
            if (ctsSessao is null || ctsSessao.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            AgendarComandoSessaoParticionado(canal, envelope.CorrelacaoId, comando, ctsSessao);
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

    private void AgendarComandoSessaoParticionado(
        CanalBidirecionalIpc canal,
        Guid correlacaoId,
        ComandoSessaoIpc comando,
        CancellationTokenSource ctsSessao)
    {
        var tokenSessao = ctsSessao.Token;
        var idTarefa = Interlocked.Increment(ref _sequenciaComandoEmVoo);
        Task tarefaExecutada;

        if (EhConsultaSomenteLeitura(comando.Acao))
        {
            tarefaExecutada = Task.Run(
                () => ExecutarConsultaConcorrenteAsync(canal, correlacaoId, comando, ctsSessao, tokenSessao),
                CancellationToken.None);
        }
        else
        {
            var chaveFila = ObterChaveFilaMutacao(comando);
            lock (_travaFilas)
            {
                var anterior = _caudasPorFila.TryGetValue(chaveFila, out var existente)
                    ? existente
                    : Task.CompletedTask;

                tarefaExecutada = Task.Run(
                    () => ExecutarMutacaoSerialAsync(anterior, canal, correlacaoId, comando, ctsSessao, tokenSessao),
                    CancellationToken.None);

                _caudasPorFila[chaveFila] = tarefaExecutada;
            }
        }

        _tarefasComandosEmVoo[idTarefa] = tarefaExecutada;
        _ = tarefaExecutada.ContinueWith(
            t => _tarefasComandosEmVoo.TryRemove(new KeyValuePair<long, Task>(idTarefa, t)),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task ExecutarConsultaConcorrenteAsync(
        CanalBidirecionalIpc canal,
        Guid correlacaoId,
        ComandoSessaoIpc comando,
        CancellationTokenSource ctsSessao,
        CancellationToken tokenSessao)
    {
        var adquiriu = false;
        try
        {
            await _semaforoConsultas.WaitAsync(tokenSessao).ConfigureAwait(false);
            adquiriu = true;
            await ExecutarComandoEEnviarRespostaAsync(canal, correlacaoId, comando, tokenSessao).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (tokenSessao.IsCancellationRequested)
        {
            // Cancelado por desconexão ou descarte.
        }
        catch (Exception ex)
        {
            await RegistrarFalhaDespachoAsync(ex, ctsSessao).ConfigureAwait(false);
        }
        finally
        {
            if (adquiriu)
            {
                _semaforoConsultas.Release();
            }
        }
    }

    private async Task ExecutarMutacaoSerialAsync(
        Task tarefaAnterior,
        CanalBidirecionalIpc canal,
        Guid correlacaoId,
        ComandoSessaoIpc comando,
        CancellationTokenSource ctsSessao,
        CancellationToken tokenSessao)
    {
        try
        {
            try
            {
                await tarefaAnterior.ConfigureAwait(false);
            }
            catch
            {
                // Falha da tarefa anterior já foi registrada pelo fluxo de despacho.
            }

            tokenSessao.ThrowIfCancellationRequested();
            await ExecutarComandoEEnviarRespostaAsync(canal, correlacaoId, comando, tokenSessao).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (tokenSessao.IsCancellationRequested)
        {
            // Cancelado por desconexão ou descarte.
        }
        catch (Exception ex)
        {
            await RegistrarFalhaDespachoAsync(ex, ctsSessao).ConfigureAwait(false);
        }
    }

    private async Task ExecutarComandoEEnviarRespostaAsync(
        CanalBidirecionalIpc canal,
        Guid correlacaoId,
        ComandoSessaoIpc comando,
        CancellationToken cancellationToken)
    {
        var evento = await _despachanteSessao.DespacharAsync(comando, cancellationToken).ConfigureAwait(false);
        var resposta = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.EventoSessao,
            evento,
            _relogio.AgoraUtc,
            correlacaoId: correlacaoId);
        await canal.EnviarAsync(resposta, cancellationToken).ConfigureAwait(false);
    }

    private async Task RegistrarFalhaDespachoAsync(Exception ex, CancellationTokenSource ctsSessao)
    {
        Interlocked.CompareExchange(ref _falhaDespacho, ex, null);
        try
        {
            await ctsSessao.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Sessão já descartada.
        }
    }

    private static bool EhConsultaSomenteLeitura(TipoAcaoSessao acao)
        => acao is TipoAcaoSessao.ConsultarEstadoSessao
            or TipoAcaoSessao.ListarProcessosAutorizados
            or TipoAcaoSessao.ConsultarCotasOpenUsage
            or TipoAcaoSessao.ConsultarAtividadeSessao;

    private static ChaveFilaComando ObterChaveFilaMutacao(ComandoSessaoIpc comando)
        => comando.Acao is TipoAcaoSessao.AbrirAplicativoAutorizado
            or TipoAcaoSessao.FecharAplicativoAutorizado
            or TipoAcaoSessao.ReiniciarAplicativoAutorizado
            ? new ChaveFilaComando(EhFilaGlobal: false, Aplicativo: comando.AplicativoAlvo)
            : new ChaveFilaComando(EhFilaGlobal: true, Aplicativo: AplicativoSessaoAutorizado.Nenhum);

    private static bool EhErroEsperadoEncerramento(Exception ex)
        => ex is OperationCanceledException
            or IOException
            or InvalidDataException
            or TimeoutException
            or ObjectDisposedException;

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
        var ctsSessao = Interlocked.Exchange(ref _ctsSessao, null);
        var canal = Interlocked.Exchange(ref _canal, null);
        var pipeClient = Interlocked.Exchange(ref _pipeClient, null);
        var tarefaLeitura = Interlocked.Exchange(ref _tarefaLeitura, null);

        try
        {
            if (ctsSessao is not null)
            {
                await ctsSessao.CancelAsync().ConfigureAwait(false);
            }

            if (canal is not null)
            {
                await canal.DisposeAsync().ConfigureAwait(false);
            }

            if (tarefaLeitura is not null)
            {
                try
                {
                    await tarefaLeitura.ConfigureAwait(false);
                }
                catch (Exception ex) when (EhErroEsperadoEncerramento(ex) || ReferenceEquals(ex, Volatile.Read(ref _falhaDespacho)))
                {
                    // Erros esperados de transporte, protocolo, cancelamento ou falha de despacho já observados pelo ciclo do canal.
                }
            }
            else
            {
                await AguardarTarefasEmVooAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            if (pipeClient is not null)
            {
                await pipeClient.DisposeAsync().ConfigureAwait(false);
            }

            ctsSessao?.Dispose();
            _semaforoConsultas.Dispose();
        }
    }
}
