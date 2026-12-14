using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using NotebookBot.Core;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;
using NotebookBot.Core.Telegram;
using NotebookBot.Service.Painel;

namespace NotebookBot.Service;

/// <summary>
/// Servidor Named Pipe local autenticado e bidirecional do NotebookBot.Service (N1.3, N1.5, N2.3, D13).
/// </summary>
public sealed partial class ServidorIpcNamedPipe
{
    private readonly OpcoesIpcServidor _opcoes;
    private readonly IRelogio _relogio;
    private readonly IResolvedorIdentidadePipe _resolvedorIdentidade;
    private readonly ILogger<ServidorIpcNamedPipe> _logger;
    private readonly GerenciadorVinculoTelegram? _gerenciadorVinculo;
    private readonly MontadorPainelServico? _montadorPainel;
    private readonly ProcessadorAcoesPainel? _processadorPainel;
    private readonly object _travaSessao = new();
    private readonly object _travaPainel = new();
    private static readonly TimeSpan IntervaloDebounceInvalidacaoPainel = TimeSpan.FromSeconds(2);
    private bool _invalidacaoPainelAgendada;
    private string _motivoInvalidacaoPainel = string.Empty;
    /// <summary>Token de parada guardado em referência, para leitura volátil entre threads.</summary>
    private sealed record TokenExecucaoIpc(CancellationToken Token);

    private TokenExecucaoIpc _tokenExecucao = new(CancellationToken.None);
    private readonly ConcurrentDictionary<long, Task> _clientesAtivos = new();
    private TaskCompletionSource<bool> _servidorProntoTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<bool> _sessaoConectadaTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CanalBidirecionalIpc? _canalAtivo;
    private long _sequenciaConexao;
    private long _totalConexoesRejeitadas;
    private DateTimeOffset _iniciadoEmUtc;
    private EstadoOperacionalServico _estadoOperacional = EstadoOperacionalServico.Inicializando;
    private EventoSessaoIpc? _ultimoEventoSessao;

    public ServidorIpcNamedPipe(
        OpcoesIpcServidor opcoes,
        IRelogio relogio,
        IResolvedorIdentidadePipe resolvedorIdentidade,
        ILogger<ServidorIpcNamedPipe> logger,
        GerenciadorVinculoTelegram? gerenciadorVinculo = null,
        MontadorPainelServico? montadorPainel = null,
        ProcessadorAcoesPainel? processadorPainel = null,
        ISinalPainel? sinalPainel = null)
    {
        _opcoes = opcoes ?? throw new ArgumentNullException(nameof(opcoes));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _resolvedorIdentidade = resolvedorIdentidade ?? throw new ArgumentNullException(nameof(resolvedorIdentidade));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _gerenciadorVinculo = gerenciadorVinculo;
        _montadorPainel = montadorPainel;
        _processadorPainel = processadorPainel;
        if (sinalPainel is not null)
        {
            sinalPainel.Sinalizado += AoSinalizarPainel;
        }
    }

    public EstadoOperacionalServico EstadoOperacional => _estadoOperacional;
    public bool SessaoInterativaConectada
    {
        get
        {
            lock (_travaSessao)
            {
                return _canalAtivo is { EstaAtivo: true };
            }
        }
    }

    public long TotalConexoesRejeitadas => Interlocked.Read(ref _totalConexoesRejeitadas);
    public EventoSessaoIpc? UltimoEventoSessao
    {
        get
        {
            lock (_travaSessao)
            {
                return _ultimoEventoSessao;
            }
        }
    }

    public Task AguardarServidorProntoAsync(CancellationToken cancellationToken)
    {
        return _servidorProntoTcs.Task.WaitAsync(cancellationToken);
    }

    public Task AguardarSessaoConectadaAsync(CancellationToken cancellationToken)
    {
        return _sessaoConectadaTcs.Task.WaitAsync(cancellationToken);
    }

    public async Task ExecutarAsync(CancellationToken stoppingToken)
    {
        string nomePipe;
        SecurityIdentifier sidProprietario;
        SecurityIdentifier sidCriador;
        Volatile.Write(ref _tokenExecucao, new TokenExecucaoIpc(stoppingToken));

        try
        {
            (nomePipe, sidProprietario, sidCriador) = _opcoes.Validar();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
        {
            _estadoOperacional = EstadoOperacionalServico.BloqueadoConfiguracao;
            LogServidorBloqueadoConfiguracao(_logger, SanitizadorLogSeguro.SanitizarTexto(ex.Message));
            throw;
        }

        _iniciadoEmUtc = _relogio.AgoraUtc;
        _estadoOperacional = EstadoOperacionalServico.Ativo;

        var acl = FabricaAclPipeWindows.CriarAclServidor(sidProprietario, sidCriador);
        using var semaforoInstancias = new SemaphoreSlim(_opcoes.NumeroMaximoInstanciasPipe, _opcoes.NumeroMaximoInstanciasPipe);

        LogServidorIniciado(
            _logger,
            SanitizadorLogSeguro.SanitizarTexto(nomePipe),
            SanitizadorLogSeguro.MascararSid(sidProprietario.Value),
            _opcoes.PoliticaTimeout.TimeoutHandshake.TotalMilliseconds,
            _opcoes.TamanhoMaximoMensagemBytes);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await semaforoInstancias.WaitAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }

                NamedPipeServerStream? pipeServer = null;
                var transferenciaPropriedade = false;
                try
                {
                    pipeServer = NamedPipeServerStreamAcl.Create(
                        pipeName: nomePipe,
                        direction: PipeDirection.InOut,
                        maxNumberOfServerInstances: _opcoes.NumeroMaximoInstanciasPipe,
                        transmissionMode: PipeTransmissionMode.Byte,
                        options: PipeOptions.Asynchronous,
                        inBufferSize: 0,
                        outBufferSize: 0,
                        pipeSecurity: acl,
                        inheritability: HandleInheritability.None,
                        additionalAccessRights: 0);

                    _servidorProntoTcs.TrySetResult(true);

                    await pipeServer.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);

                    var idConexao = Interlocked.Increment(ref _sequenciaConexao);
                    var pipeCapturado = pipeServer;
                    transferenciaPropriedade = true;

                    var tarefaCliente = Task.Run(async () =>
                    {
                        try
                        {
                            await AtenderClienteAsync(pipeCapturado, sidProprietario, stoppingToken).ConfigureAwait(false);
                        }
                        finally
                        {
                            _clientesAtivos.TryRemove(idConexao, out _);
                            semaforoInstancias.Release();
                        }
                    }, CancellationToken.None);

                    _clientesAtivos.TryAdd(idConexao, tarefaCliente);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    if (!transferenciaPropriedade)
                    {
                        semaforoInstancias.Release();
                    }

                    break;
                }
                catch
                {
                    if (!transferenciaPropriedade)
                    {
                        semaforoInstancias.Release();
                    }

                    throw;
                }
                finally
                {
                    if (!transferenciaPropriedade && pipeServer is not null)
                    {
                        await pipeServer.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            _estadoOperacional = EstadoOperacionalServico.Encerrando;
            try
            {
                await EncerrarSessaoAtivaAsync().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    var tarefasPendentes = _clientesAtivos.Values.ToArray();
                    if (tarefasPendentes.Length > 0)
                    {
                        try
                        {
                            await Task.WhenAll(tarefasPendentes).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            // Encerramento normal do servidor.
                        }
                    }
                }
                finally
                {
                    _servidorProntoTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    LogServidorEncerrado(_logger);
                }
            }
        }
    }

    public async Task<EventoSessaoIpc> EnviarComandoSessaoAsync(
        ComandoSessaoIpc comando,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(comando);

        if (!comando.Validar(out var erroValidacao))
        {
            return new EventoSessaoIpc(
                EventoId: Guid.NewGuid(),
                ComandoIdCorrelacionado: comando.ComandoId == Guid.Empty ? null : comando.ComandoId,
                Acao: comando.Acao,
                AplicativoAlvo: comando.AplicativoAlvo,
                Status: StatusExecucaoSessao.FalhaValidacao,
                ModoSimulado: _opcoes.ModoSimulado,
                ResumoSeguro: SanitizadorLogSeguro.SanitizarTexto(erroValidacao ?? "Comando de sessão inválido."),
                OcorridoEmUtc: _relogio.AgoraUtc);
        }

        CanalBidirecionalIpc? canal;
        lock (_travaSessao)
        {
            canal = _canalAtivo;
        }

        if (canal is null || !canal.EstaAtivo)
        {
            return new EventoSessaoIpc(
                EventoId: Guid.NewGuid(),
                ComandoIdCorrelacionado: comando.ComandoId,
                Acao: comando.Acao,
                AplicativoAlvo: comando.AplicativoAlvo,
                Status: StatusExecucaoSessao.SessaoIndisponivel,
                ModoSimulado: _opcoes.ModoSimulado,
                ResumoSeguro: "Nenhuma bandeja interativa autenticada está conectada no momento.",
                OcorridoEmUtc: _relogio.AgoraUtc);
        }

        var envelope = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.ComandoSessao,
            comando,
            _relogio.AgoraUtc,
            correlacaoId: comando.ComandoId);

        try
        {
            var resposta = await canal.EnviarEReceberAsync(
                envelope,
                _opcoes.PoliticaTimeout.TimeoutLeituraEscrita,
                cancellationToken).ConfigureAwait(false);

            if (resposta.Tipo != TipoMensagemIpc.EventoSessao)
            {
                return new EventoSessaoIpc(
                    EventoId: Guid.NewGuid(),
                    ComandoIdCorrelacionado: comando.ComandoId,
                    Acao: comando.Acao,
                    AplicativoAlvo: comando.AplicativoAlvo,
                    Status: StatusExecucaoSessao.Rejeitado,
                    ModoSimulado: _opcoes.ModoSimulado,
                    ResumoSeguro: "Resposta inesperada recebida da sessão para o comando enviado.",
                    OcorridoEmUtc: _relogio.AgoraUtc);
            }

            var evento = EnquadramentoIpc.DesserializarPayload<EventoSessaoIpc>(resposta);
            RegistrarUltimoEvento(evento);
            return evento;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidDataException or ObjectDisposedException)
        {
            return new EventoSessaoIpc(
                EventoId: Guid.NewGuid(),
                ComandoIdCorrelacionado: comando.ComandoId,
                Acao: comando.Acao,
                AplicativoAlvo: comando.AplicativoAlvo,
                Status: StatusExecucaoSessao.SessaoIndisponivel,
                ModoSimulado: _opcoes.ModoSimulado,
                ResumoSeguro: SanitizadorLogSeguro.SanitizarTexto($"Falha na comunicação com a sessão: {ex.Message}"),
                OcorridoEmUtc: _relogio.AgoraUtc);
        }
    }

    private async Task AtenderClienteAsync(
        NamedPipeServerStream pipeServer,
        SecurityIdentifier sidProprietario,
        CancellationToken stoppingToken)
    {
        CanalBidirecionalIpc? canal = null;
        byte[]? chaveTransitoSessao = null;

        try
        {
            EnvelopeIpc? envelopeHandshake;
            try
            {
                envelopeHandshake = await EnquadramentoIpc.LerEnvelopeAsync(
                    pipeServer,
                    _opcoes.TamanhoMaximoMensagemBytes,
                    _opcoes.PoliticaTimeout.TimeoutHandshake,
                    stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidDataException or TimeoutException or IOException)
            {
                Interlocked.Increment(ref _totalConexoesRejeitadas);
                LogClienteRejeitado(_logger, "handshake_invalido_ou_expirado", SanitizadorLogSeguro.SanitizarTexto(ex.Message));
                return;
            }

            // A verificação da identidade real do SO ocorre após a leitura do primeiro quadro (exigência do npfs.sys
            // para impersonação determinística) e antes de confiar em qualquer campo do payload.
            IdentidadePeerPipe identidade;
            try
            {
                identidade = _resolvedorIdentidade.ObterIdentidadeCliente(pipeServer);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or InvalidOperationException)
            {
                Interlocked.Increment(ref _totalConexoesRejeitadas);
                LogClienteRejeitado(_logger, "falha_verificacao_so", SanitizadorLogSeguro.SanitizarTexto(ex.Message));
                return;
            }

            if (identidade.EhAcessoRemoto)
            {
                Interlocked.Increment(ref _totalConexoesRejeitadas);
                LogClienteRejeitado(_logger, "acesso_remoto_bloqueado", SanitizadorLogSeguro.MascararSid(identidade.SidUsuario));
                return;
            }

            if (!ClienteAutorizado(identidade.SidUsuario, sidProprietario))
            {
                Interlocked.Increment(ref _totalConexoesRejeitadas);
                LogClienteRejeitado(_logger, "sid_nao_autorizado", SanitizadorLogSeguro.MascararSid(identidade.SidUsuario));
                return;
            }

            if (envelopeHandshake is null || envelopeHandshake.Tipo != TipoMensagemIpc.Handshake)
            {
                Interlocked.Increment(ref _totalConexoesRejeitadas);
                LogClienteRejeitado(_logger, "mensagem_inicial_nao_handshake", "Handshake obrigatório.");
                await TentarEnviarErroAsync(
                    pipeServer,
                    envelopeHandshake?.CorrelacaoId ?? Guid.NewGuid(),
                    "handshake_obrigatorio",
                    "O primeiro quadro deve ser um handshake versionado.",
                    stoppingToken).ConfigureAwait(false);
                return;
            }

            HandshakeIpc handshake;
            try
            {
                handshake = EnquadramentoIpc.DesserializarPayload<HandshakeIpc>(envelopeHandshake);
            }
            catch (InvalidDataException ex)
            {
                Interlocked.Increment(ref _totalConexoesRejeitadas);
                LogClienteRejeitado(_logger, "payload_handshake_invalido", SanitizadorLogSeguro.SanitizarTexto(ex.Message));
                return;
            }

            if (!ProtocoloIpc.EhVersaoCompativel(envelopeHandshake.VersaoProtocolo)
                || handshake.VersaoMinimaSuportada > ProtocoloIpc.VersaoAtual
                || handshake.VersaoMaximaSuportada < ProtocoloIpc.VersaoMinimaSuportada)
            {
                Interlocked.Increment(ref _totalConexoesRejeitadas);
                LogClienteRejeitado(
                    _logger,
                    "versao_incompativel",
                    $"Versão recebida={envelopeHandshake.VersaoProtocolo} faixa=[{handshake.VersaoMinimaSuportada}..{handshake.VersaoMaximaSuportada}]");

                var recusa = EnquadramentoIpc.CriarEnvelope(
                    TipoMensagemIpc.RespostaHandshake,
                    new RespostaHandshakeIpc(
                        Aceito: false,
                        VersaoNegociada: 0,
                        CodigoResultado: "versao_incompativel",
                        MensagemSegura: $"Versão de protocolo incompatível. Suportada: {ProtocoloIpc.VersaoAtual}."),
                    _relogio.AgoraUtc,
                    correlacaoId: envelopeHandshake.CorrelacaoId);

                await TentarEscreverSeguroAsync(pipeServer, recusa, stoppingToken).ConfigureAwait(false);
                return;
            }

            string? chavePublicaServidorBase64 = null;
            if (!string.IsNullOrWhiteSpace(handshake.ChavePublicaEcdhBase64))
            {
                try
                {
                    using var ecdhServidor = CriptografiaTransitoIpc.CriarParChavesEfemero();
                    chaveTransitoSessao = CriptografiaTransitoIpc.DerivarChaveSessao(
                        ecdhServidor,
                        handshake.ChavePublicaEcdhBase64,
                        handshake.SessaoClienteId);
                    chavePublicaServidorBase64 = CriptografiaTransitoIpc.ExportarChavePublicaBase64(ecdhServidor);
                }
                catch (InvalidDataException ex)
                {
                    Interlocked.Increment(ref _totalConexoesRejeitadas);
                    LogClienteRejeitado(_logger, "chave_transito_invalida", SanitizadorLogSeguro.SanitizarTexto(ex.Message));
                    return;
                }
            }

            var respostaAceite = EnquadramentoIpc.CriarEnvelope(
                TipoMensagemIpc.RespostaHandshake,
                new RespostaHandshakeIpc(
                    Aceito: true,
                    VersaoNegociada: ProtocoloIpc.VersaoAtual,
                    CodigoResultado: "ok",
                    MensagemSegura: "Sessão local autenticada.",
                    ChavePublicaEcdhBase64: chavePublicaServidorBase64),
                _relogio.AgoraUtc,
                correlacaoId: envelopeHandshake.CorrelacaoId);

            await EnquadramentoIpc.EscreverEnvelopeAsync(
                pipeServer,
                respostaAceite,
                _opcoes.TamanhoMaximoMensagemBytes,
                _opcoes.PoliticaTimeout.TimeoutHandshake,
                stoppingToken).ConfigureAwait(false);

            var chaveSessaoCapturada = chaveTransitoSessao;
            canal = new CanalBidirecionalIpc(
                pipeServer,
                _opcoes.TamanhoMaximoMensagemBytes,
                _opcoes.PoliticaTimeout,
                (envelope, ct) => TratarMensagemClienteAsync(canal!, envelope, chaveSessaoCapturada, ct));

            await AtivarSessaoAsync(canal).ConfigureAwait(false);

            LogClienteAutenticado(
                _logger,
                SanitizadorLogSeguro.MascararSid(identidade.SidUsuario),
                SanitizadorLogSeguro.SanitizarTexto(handshake.OrigemCliente, 64));

            await canal.IniciarLeituraAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Encerramento normal do serviço.
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException)
        {
            LogErroSessao(_logger, SanitizadorLogSeguro.SanitizarTexto(ex.Message));
        }
        finally
        {
            CriptografiaTransitoIpc.ZerarChave(ref chaveTransitoSessao);
            try
            {
                if (canal is not null)
                {
                    DesativarSessaoSeAtual(canal);
                    await canal.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await pipeServer.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task TratarMensagemClienteAsync(
        CanalBidirecionalIpc canal,
        EnvelopeIpc envelope,
        byte[]? chaveTransitoSessao,
        CancellationToken cancellationToken)
    {
        if (!ProtocoloIpc.EhVersaoCompativel(envelope.VersaoProtocolo))
        {
            var erro = EnquadramentoIpc.CriarEnvelope(
                TipoMensagemIpc.ErroProtocolo,
                new ErroProtocoloIpc("versao_incompativel", "Versão de protocolo incompatível."),
                _relogio.AgoraUtc,
                correlacaoId: envelope.CorrelacaoId);
            await canal.EnviarAsync(erro, cancellationToken).ConfigureAwait(false);
            return;
        }

        switch (envelope.Tipo)
        {
            case TipoMensagemIpc.Ping:
            {
                var ping = EnquadramentoIpc.DesserializarPayload<PingIpc>(envelope);
                var pong = EnquadramentoIpc.CriarEnvelope(
                    TipoMensagemIpc.Pong,
                    new PongIpc(ping.Sequencia, _relogio.AgoraUtc),
                    _relogio.AgoraUtc,
                    correlacaoId: envelope.CorrelacaoId);
                await canal.EnviarAsync(pong, cancellationToken).ConfigureAwait(false);
                break;
            }

            case TipoMensagemIpc.SolicitarEstadoServico:
            {
                var estado = new EstadoServicoIpc(
                    EstadoOperacional: _estadoOperacional,
                    IniciadoEmUtc: _iniciadoEmUtc,
                    AtualizadoEmUtc: _relogio.AgoraUtc,
                    SessaoInterativaConectada: SessaoInterativaConectada,
                    ModoSimulado: _opcoes.ModoSimulado,
                    VersaoProtocoloAtiva: ProtocoloIpc.VersaoAtual,
                    ResumoSeguro: "Serviço Notebook Bot ativo com IPC local autenticado.");
                var resposta = EnquadramentoIpc.CriarEnvelope(
                    TipoMensagemIpc.EstadoServico,
                    estado,
                    _relogio.AgoraUtc,
                    correlacaoId: envelope.CorrelacaoId);
                await canal.EnviarAsync(resposta, cancellationToken).ConfigureAwait(false);
                break;
            }

            case TipoMensagemIpc.EventoSessao:
            {
                var evento = EnquadramentoIpc.DesserializarPayload<EventoSessaoIpc>(envelope);
                RegistrarUltimoEvento(evento);
                break;
            }

            case TipoMensagemIpc.SolicitarStatusVinculo:
            {
                if (_gerenciadorVinculo is null)
                {
                    await EnviarErroVinculoIndisponivelAsync(canal, envelope.CorrelacaoId, cancellationToken).ConfigureAwait(false);
                    break;
                }

                var status = await _gerenciadorVinculo.ObterStatusAsync(cancellationToken).ConfigureAwait(false);
                var resposta = EnquadramentoIpc.CriarEnvelope(
                    TipoMensagemIpc.StatusVinculo,
                    MapearStatusVinculoIpc(status),
                    _relogio.AgoraUtc,
                    correlacaoId: envelope.CorrelacaoId);
                await canal.EnviarAsync(resposta, cancellationToken).ConfigureAwait(false);
                break;
            }

            case TipoMensagemIpc.GerarDesafioVinculo:
            {
                if (_gerenciadorVinculo is null)
                {
                    await EnviarErroVinculoIndisponivelAsync(canal, envelope.CorrelacaoId, cancellationToken).ConfigureAwait(false);
                    break;
                }

                var pedido = EnquadramentoIpc.DesserializarPayload<GerarDesafioVinculoIpc>(envelope);
                var desafio = _gerenciadorVinculo.GerarDesafioLocal(pedido.EhTrocaProprietario);
                var resposta = EnquadramentoIpc.CriarEnvelope(
                    TipoMensagemIpc.DesafioVinculoGerado,
                    new DesafioVinculoGeradoIpc(
                        desafio.CodigoTemporario,
                        desafio.CriadoEmUtc,
                        desafio.ExpiraEmUtc,
                        desafio.EhTrocaProprietario),
                    _relogio.AgoraUtc,
                    correlacaoId: envelope.CorrelacaoId);
                await canal.EnviarAsync(resposta, cancellationToken).ConfigureAwait(false);
                break;
            }

            case TipoMensagemIpc.ConfirmarVinculo:
            {
                if (_gerenciadorVinculo is null)
                {
                    await EnviarErroVinculoIndisponivelAsync(canal, envelope.CorrelacaoId, cancellationToken).ConfigureAwait(false);
                    break;
                }

                var pedido = EnquadramentoIpc.DesserializarPayload<ConfirmarVinculoIpc>(envelope);
                var (sucesso, mensagem, _) = await _gerenciadorVinculo
                    .ConfirmarVinculoLocalAsync(pedido.SolicitacaoId, pedido.UserIdEsperado, cancellationToken)
                    .ConfigureAwait(false);
                var statusAtual = await _gerenciadorVinculo.ObterStatusAsync(cancellationToken).ConfigureAwait(false);
                var resposta = EnquadramentoIpc.CriarEnvelope(
                    TipoMensagemIpc.ResultadoOperacaoVinculo,
                    new ResultadoOperacaoVinculoIpc(sucesso, SanitizadorLogSeguro.SanitizarTexto(mensagem), MapearStatusVinculoIpc(statusAtual)),
                    _relogio.AgoraUtc,
                    correlacaoId: envelope.CorrelacaoId);
                await canal.EnviarAsync(resposta, cancellationToken).ConfigureAwait(false);
                break;
            }

            case TipoMensagemIpc.RejeitarVinculo:
            {
                if (_gerenciadorVinculo is null)
                {
                    await EnviarErroVinculoIndisponivelAsync(canal, envelope.CorrelacaoId, cancellationToken).ConfigureAwait(false);
                    break;
                }

                var pedido = EnquadramentoIpc.DesserializarPayload<RejeitarVinculoIpc>(envelope);
                var (sucesso, mensagem) = _gerenciadorVinculo.RejeitarVinculoLocal(pedido.SolicitacaoId);
                var statusAtual = await _gerenciadorVinculo.ObterStatusAsync(cancellationToken).ConfigureAwait(false);
                var resposta = EnquadramentoIpc.CriarEnvelope(
                    TipoMensagemIpc.ResultadoOperacaoVinculo,
                    new ResultadoOperacaoVinculoIpc(sucesso, SanitizadorLogSeguro.SanitizarTexto(mensagem), MapearStatusVinculoIpc(statusAtual)),
                    _relogio.AgoraUtc,
                    correlacaoId: envelope.CorrelacaoId);
                await canal.EnviarAsync(resposta, cancellationToken).ConfigureAwait(false);
                break;
            }

            case TipoMensagemIpc.RotacionarToken:
            {
                if (_gerenciadorVinculo is null)
                {
                    await EnviarErroVinculoIndisponivelAsync(canal, envelope.CorrelacaoId, cancellationToken).ConfigureAwait(false);
                    break;
                }

                if (chaveTransitoSessao is null)
                {
                    var erroChave = EnquadramentoIpc.CriarEnvelope(
                        TipoMensagemIpc.ErroProtocolo,
                        new ErroProtocoloIpc(
                            "chave_transporte_ausente",
                            "Rotação de token exige proteção criptográfica efêmera em trânsito."),
                        _relogio.AgoraUtc,
                        correlacaoId: envelope.CorrelacaoId);
                    await canal.EnviarAsync(erroChave, cancellationToken).ConfigureAwait(false);
                    break;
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
                    var erroCripto = EnquadramentoIpc.CriarEnvelope(
                        TipoMensagemIpc.ErroProtocolo,
                        new ErroProtocoloIpc(
                            "segredo_transito_invalido",
                            SanitizadorLogSeguro.SanitizarTexto(ex.Message)),
                        _relogio.AgoraUtc,
                        correlacaoId: envelope.CorrelacaoId);
                    await canal.EnviarAsync(erroCripto, cancellationToken).ConfigureAwait(false);
                    break;
                }

                var resultado = await _gerenciadorVinculo
                    .RotacionarTokenLocalAsync(tokenDecifrado, cancellationToken)
                    .ConfigureAwait(false);
                var statusAtual = await _gerenciadorVinculo.ObterStatusAsync(cancellationToken).ConfigureAwait(false);
                var resposta = EnquadramentoIpc.CriarEnvelope(
                    TipoMensagemIpc.ResultadoOperacaoVinculo,
                    new ResultadoOperacaoVinculoIpc(
                        resultado.Sucesso,
                        SanitizadorLogSeguro.SanitizarTexto(resultado.MensagemSeguraPtBr),
                        MapearStatusVinculoIpc(statusAtual)),
                    _relogio.AgoraUtc,
                    correlacaoId: envelope.CorrelacaoId);
                await canal.EnviarAsync(resposta, cancellationToken).ConfigureAwait(false);
                break;
            }

            case TipoMensagemIpc.SolicitarPainel:
            {
                if (_montadorPainel is null)
                {
                    await EnviarErroPainelIndisponivelAsync(canal, envelope.CorrelacaoId, cancellationToken).ConfigureAwait(false);
                    break;
                }

                var painel = await _montadorPainel.MontarAsync(cancellationToken).ConfigureAwait(false);
                var resposta = EnquadramentoIpc.CriarEnvelope(
                    TipoMensagemIpc.Painel,
                    painel,
                    _relogio.AgoraUtc,
                    correlacaoId: envelope.CorrelacaoId);
                await canal.EnviarAsync(resposta, cancellationToken).ConfigureAwait(false);
                break;
            }

            case TipoMensagemIpc.SolicitarAcaoPainel:
            {
                var solicitacao = EnquadramentoIpc.DesserializarPayload<SolicitacaoAcaoPainelIpc>(envelope);
                var resultado = _processadorPainel is null
                    ? new ResultadoAcaoPainelIpc(solicitacao.IdSolicitacao, false, "Controle do painel indisponível neste serviço.")
                    : await _processadorPainel.ProcessarAsync(solicitacao, cancellationToken).ConfigureAwait(false);
                var resposta = EnquadramentoIpc.CriarEnvelope(
                    TipoMensagemIpc.ResultadoAcaoPainel,
                    resultado,
                    _relogio.AgoraUtc,
                    correlacaoId: envelope.CorrelacaoId);
                await canal.EnviarAsync(resposta, cancellationToken).ConfigureAwait(false);
                break;
            }

            default:
            {
                var erro = EnquadramentoIpc.CriarEnvelope(
                    TipoMensagemIpc.ErroProtocolo,
                    new ErroProtocoloIpc("tipo_nao_suportado", "Tipo de mensagem não suportado pelo servidor IPC."),
                    _relogio.AgoraUtc,
                    correlacaoId: envelope.CorrelacaoId);
                await canal.EnviarAsync(erro, cancellationToken).ConfigureAwait(false);
                break;
            }
        }
    }

    private async Task EnviarErroPainelIndisponivelAsync(
        CanalBidirecionalIpc canal,
        Guid correlacaoId,
        CancellationToken cancellationToken)
    {
        var erro = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.ErroProtocolo,
            new ErroProtocoloIpc("painel_indisponivel", "Painel do serviço não configurado neste servidor."),
            _relogio.AgoraUtc,
            correlacaoId: correlacaoId);
        await canal.EnviarAsync(erro, cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// Tarefa disparada sem await: observa todas as exceções (log sem conteúdo sensível), para nunca virar falha não observada.
    /// </summary>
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

        CanalBidirecionalIpc? canal;
        lock (_travaSessao)
        {
            canal = _canalAtivo;
        }

        if (canal is not { EstaAtivo: true })
        {
            return;
        }

        var envelope = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.PainelInvalidado,
            new PainelInvalidadoIpc(SanitizadorLogSeguro.SanitizarTexto(motivo, 200), _relogio.AgoraUtc),
            _relogio.AgoraUtc);

        try
        {
            await canal.EnviarAsync(envelope, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Cliente caiu no meio do envio: ele busca o painel ao reconectar.
        }
    }

    private async Task EnviarErroVinculoIndisponivelAsync(
        CanalBidirecionalIpc canal,
        Guid correlacaoId,
        CancellationToken cancellationToken)
    {
        var erro = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.ErroProtocolo,
            new ErroProtocoloIpc("vinculo_indisponivel", "Gerenciador de vínculo Telegram não configurado neste servidor."),
            _relogio.AgoraUtc,
            correlacaoId: correlacaoId);
        await canal.EnviarAsync(erro, cancellationToken).ConfigureAwait(false);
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

    private bool ClienteAutorizado(string sidCliente, SecurityIdentifier sidProprietario)
    {
        if (FabricaAclPipeWindows.SidsIguais(sidCliente, sidProprietario.Value))
        {
            return true;
        }

        return _opcoes.PermitirLocalSystemComoCliente
            && FabricaAclPipeWindows.SidsIguais(sidCliente, FabricaAclPipeWindows.ObterSidLocalSystem().Value);
    }

    private async Task AtivarSessaoAsync(CanalBidirecionalIpc novoCanal)
    {
        CanalBidirecionalIpc? canalAnterior;
        lock (_travaSessao)
        {
            canalAnterior = _canalAtivo;
            _canalAtivo = novoCanal;
            _sessaoConectadaTcs.TrySetResult(true);
        }

        if (canalAnterior is not null && !ReferenceEquals(canalAnterior, novoCanal))
        {
            await canalAnterior.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void DesativarSessaoSeAtual(CanalBidirecionalIpc canal)
    {
        lock (_travaSessao)
        {
            if (ReferenceEquals(_canalAtivo, canal))
            {
                _canalAtivo = null;
                if (_sessaoConectadaTcs.Task.IsCompleted)
                {
                    _sessaoConectadaTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
        }
    }

    private async Task EncerrarSessaoAtivaAsync()
    {
        CanalBidirecionalIpc? canal;
        lock (_travaSessao)
        {
            canal = _canalAtivo;
            _canalAtivo = null;
        }

        if (canal is not null)
        {
            await canal.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void RegistrarUltimoEvento(EventoSessaoIpc evento)
    {
        lock (_travaSessao)
        {
            _ultimoEventoSessao = evento;
        }
    }

    private async Task TentarEnviarErroAsync(
        Stream stream,
        Guid correlacaoId,
        string codigo,
        string mensagemSegura,
        CancellationToken cancellationToken)
    {
        var envelope = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.ErroProtocolo,
            new ErroProtocoloIpc(codigo, SanitizadorLogSeguro.SanitizarTexto(mensagemSegura)),
            _relogio.AgoraUtc,
            correlacaoId: correlacaoId);

        await TentarEscreverSeguroAsync(stream, envelope, cancellationToken).ConfigureAwait(false);
    }

    private async Task TentarEscreverSeguroAsync(Stream stream, EnvelopeIpc envelope, CancellationToken cancellationToken)
    {
        try
        {
            await EnquadramentoIpc.EscreverEnvelopeAsync(
                stream,
                envelope,
                _opcoes.TamanhoMaximoMensagemBytes,
                _opcoes.PoliticaTimeout.TimeoutHandshake,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidDataException or OperationCanceledException)
        {
            // Ignorado durante rejeição/encerramento de cliente.
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Servidor IPC bloqueado por configuração ausente ou inválida (falha fechada): {Motivo}.")]
    private static partial void LogServidorBloqueadoConfiguracao(ILogger logger, string motivo);

    [LoggerMessage(Level = LogLevel.Information, Message = "Servidor IPC Named Pipe '{NomePipe}' ativo para {SidMascarado} (handshake {TimeoutHandshakeMs:0} ms, limite {TamanhoMaximoBytes} bytes).")]
    private static partial void LogServidorIniciado(
        ILogger logger,
        string nomePipe,
        string sidMascarado,
        double timeoutHandshakeMs,
        int tamanhoMaximoBytes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Conexão IPC rejeitada ({Motivo}): {DetalheSeguro}.")]
    private static partial void LogClienteRejeitado(ILogger logger, string motivo, string detalheSeguro);

    [LoggerMessage(Level = LogLevel.Information, Message = "Cliente IPC autenticado via identidade do SO ({SidMascarado}, origem '{Origem}').")]
    private static partial void LogClienteAutenticado(ILogger logger, string sidMascarado, string origem);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sessão IPC encerrada após erro de transporte: {DetalheSeguro}.")]
    private static partial void LogErroSessao(ILogger logger, string detalheSeguro);

    [LoggerMessage(Level = LogLevel.Information, Message = "Servidor IPC Named Pipe encerrado.")]
    private static partial void LogServidorEncerrado(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Envio de aviso de painel ao cliente falhou ({TipoExcecao}); o cliente busca o painel ao reconectar.")]
    private static partial void LogFalhaEnvioPainelInvalidado(ILogger logger, string tipoExcecao);
}
