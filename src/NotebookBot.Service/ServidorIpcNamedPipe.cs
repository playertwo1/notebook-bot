using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Principal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NotebookBot.Core;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;
using NotebookBot.Core.Telegram;
using NotebookBot.Service.Ipc;
using NotebookBot.Service.Painel;

namespace NotebookBot.Service;

/// <summary>
/// Servidor Named Pipe local autenticado e bidirecional do NotebookBot.Service (N1.3, N1.5, N2.3, D13).
/// Responsável apenas por segurança do pipe, ciclo de vida de conexões, handshake e enquadramento.
/// </summary>
public sealed partial class ServidorIpcNamedPipe
{
    private readonly OpcoesIpcServidor _opcoes;
    private readonly IRelogio _relogio;
    private readonly ILogger<ServidorIpcNamedPipe> _logger;
    private readonly IEnviadorComandosSessaoIpc _enviadorSessao;
    private readonly IRegistroCanalSessaoIpc _registroCanal;
    private readonly IDespachanteRequisicoesPainel _despachantePainel;
    private readonly AutenticadorHandshakeIpc _autenticadorHandshake;
    private readonly ConcurrentDictionary<long, Task> _clientesAtivos = new();
    private TaskCompletionSource<bool> _servidorProntoTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _sequenciaConexao;
    private long _totalConexoesRejeitadas;
    private DateTimeOffset _iniciadoEmUtc;
    private EstadoOperacionalServico _estadoOperacional = EstadoOperacionalServico.Inicializando;

    [ActivatorUtilitiesConstructor]
    public ServidorIpcNamedPipe(
        OpcoesIpcServidor opcoes,
        IRelogio relogio,
        IResolvedorIdentidadePipe resolvedorIdentidade,
        ILogger<ServidorIpcNamedPipe> logger,
        IEnviadorComandosSessaoIpc enviadorSessao,
        IRegistroCanalSessaoIpc registroCanal,
        IDespachanteRequisicoesPainel despachantePainel)
    {
        _opcoes = opcoes ?? throw new ArgumentNullException(nameof(opcoes));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        ArgumentNullException.ThrowIfNull(resolvedorIdentidade);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _enviadorSessao = enviadorSessao ?? throw new ArgumentNullException(nameof(enviadorSessao));
        _registroCanal = registroCanal ?? throw new ArgumentNullException(nameof(registroCanal));
        _despachantePainel = despachantePainel ?? throw new ArgumentNullException(nameof(despachantePainel));
        _autenticadorHandshake = new AutenticadorHandshakeIpc(_opcoes, _relogio, resolvedorIdentidade, RejeitarCliente);
    }

    public ServidorIpcNamedPipe(
        OpcoesIpcServidor opcoes,
        IRelogio relogio,
        IResolvedorIdentidadePipe resolvedorIdentidade,
        ILogger<ServidorIpcNamedPipe> logger,
        GerenciadorVinculoTelegram? gerenciadorVinculo = null,
        MontadorPainelServico? montadorPainel = null,
        ProcessadorAcoesPainel? processadorPainel = null,
        ISinalPainel? sinalPainel = null)
        : this(
            opcoes,
            relogio,
            resolvedorIdentidade,
            logger,
            CriarBarramentoLocal(opcoes, relogio, out var barramento),
            barramento,
            new DespachanteRequisicoesPainel(
                relogio,
                barramento,
                NullLogger<DespachanteRequisicoesPainel>.Instance,
                gerenciadorVinculo,
                montadorPainel,
                processadorPainel,
                sinalPainel))
    {
    }

    private static IEnviadorComandosSessaoIpc CriarBarramentoLocal(
        OpcoesIpcServidor opcoes,
        IRelogio relogio,
        out BarramentoComandosSessaoIpc barramento)
    {
        barramento = new BarramentoComandosSessaoIpc(opcoes, relogio);
        return barramento;
    }

    public EstadoOperacionalServico EstadoOperacional => _estadoOperacional;
    public bool SessaoInterativaConectada => _enviadorSessao.SessaoInterativaConectada;
    public long TotalConexoesRejeitadas => Interlocked.Read(ref _totalConexoesRejeitadas);
    public EventoSessaoIpc? UltimoEventoSessao => _enviadorSessao.UltimoEventoSessao;

    public Task AguardarServidorProntoAsync(CancellationToken cancellationToken) =>
        _servidorProntoTcs.Task.WaitAsync(cancellationToken);

    public Task AguardarSessaoConectadaAsync(CancellationToken cancellationToken) =>
        _enviadorSessao.AguardarSessaoConectadaAsync(cancellationToken);

    public Task<EventoSessaoIpc> EnviarComandoSessaoAsync(ComandoSessaoIpc comando, CancellationToken cancellationToken) =>
        _enviadorSessao.EnviarComandoSessaoAsync(comando, cancellationToken);

    public async Task ExecutarAsync(CancellationToken stoppingToken)
    {
        string nomePipe;
        SecurityIdentifier sidProprietario;
        SecurityIdentifier sidCriador;
        _despachantePainel.DefinirTokenExecucao(stoppingToken);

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
            await AceitarConexoesLoopAsync(nomePipe, acl, sidProprietario, semaforoInstancias, stoppingToken).ConfigureAwait(false);
        }
        finally
        {
            await EncerrarServidorAsync().ConfigureAwait(false);
        }
    }

    private async Task AceitarConexoesLoopAsync(
        string nomePipe,
        PipeSecurity acl,
        SecurityIdentifier sidProprietario,
        SemaphoreSlim semaforoInstancias,
        CancellationToken stoppingToken)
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
                if (!transferenciaPropriedade) semaforoInstancias.Release();
                break;
            }
            catch
            {
                if (!transferenciaPropriedade) semaforoInstancias.Release();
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

    private async Task EncerrarServidorAsync()
    {
        _estadoOperacional = EstadoOperacionalServico.Encerrando;
        try
        {
            await _registroCanal.EncerrarSessaoAtivaAsync().ConfigureAwait(false);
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

    private async Task AtenderClienteAsync(
        NamedPipeServerStream pipeServer,
        SecurityIdentifier sidProprietario,
        CancellationToken stoppingToken)
    {
        CanalBidirecionalIpc? canal = null;
        byte[]? chaveTransitoSessao = null;

        try
        {
            var resultadoHandshake = await _autenticadorHandshake.ExecutarHandshakeAutenticadoAsync(pipeServer, sidProprietario, stoppingToken).ConfigureAwait(false);
            if (resultadoHandshake is null)
            {
                return;
            }

            (var identidade, var handshake, chaveTransitoSessao) = resultadoHandshake.Value;
            var chaveSessaoCapturada = chaveTransitoSessao;
            canal = new CanalBidirecionalIpc(
                pipeServer,
                _opcoes.TamanhoMaximoMensagemBytes,
                _opcoes.PoliticaTimeout,
                (envelope, ct) => TratarMensagemClienteAsync(canal!, envelope, chaveSessaoCapturada, ct));

            await _registroCanal.AtivarSessaoAsync(canal).ConfigureAwait(false);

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
                    _registroCanal.DesativarSessaoSeAtual(canal);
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

        if (_despachantePainel.PodeTratar(envelope.Tipo))
        {
            var respostaPainel = await _despachantePainel.DespacharAsync(envelope, chaveTransitoSessao, cancellationToken).ConfigureAwait(false);
            if (respostaPainel is not null)
            {
                await canal.EnviarAsync(respostaPainel, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        switch (envelope.Tipo)
        {
            case TipoMensagemIpc.Ping:
            {
                var ping = EnquadramentoIpc.DesserializarPayload<PingIpc>(envelope);
                var pong = EnquadramentoIpc.CriarEnvelope(TipoMensagemIpc.Pong, new PongIpc(ping.Sequencia, _relogio.AgoraUtc), _relogio.AgoraUtc, correlacaoId: envelope.CorrelacaoId);
                await canal.EnviarAsync(pong, cancellationToken).ConfigureAwait(false);
                break;
            }
            case TipoMensagemIpc.SolicitarEstadoServico:
            {
                var estado = new EstadoServicoIpc(_estadoOperacional, _iniciadoEmUtc, _relogio.AgoraUtc, SessaoInterativaConectada, _opcoes.ModoSimulado, ProtocoloIpc.VersaoAtual, "Serviço Notebook Bot ativo com IPC local autenticado.");
                var resposta = EnquadramentoIpc.CriarEnvelope(TipoMensagemIpc.EstadoServico, estado, _relogio.AgoraUtc, correlacaoId: envelope.CorrelacaoId);
                await canal.EnviarAsync(resposta, cancellationToken).ConfigureAwait(false);
                break;
            }
            case TipoMensagemIpc.EventoSessao:
            {
                _registroCanal.RegistrarUltimoEvento(EnquadramentoIpc.DesserializarPayload<EventoSessaoIpc>(envelope));
                break;
            }
            default:
            {
                var erro = EnquadramentoIpc.CriarEnvelope(TipoMensagemIpc.ErroProtocolo, new ErroProtocoloIpc("tipo_nao_suportado", "Tipo de mensagem não suportado pelo servidor IPC."), _relogio.AgoraUtc, correlacaoId: envelope.CorrelacaoId);
                await canal.EnviarAsync(erro, cancellationToken).ConfigureAwait(false);
                break;
            }
        }
    }

    private void RejeitarCliente(string motivo, string detalheSeguro)
    {
        Interlocked.Increment(ref _totalConexoesRejeitadas);
        LogClienteRejeitado(_logger, motivo, detalheSeguro);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Servidor IPC bloqueado por configuração ausente ou inválida (falha fechada): {Motivo}.")]
    private static partial void LogServidorBloqueadoConfiguracao(ILogger logger, string motivo);

    [LoggerMessage(Level = LogLevel.Information, Message = "Servidor IPC Named Pipe '{NomePipe}' ativo para {SidMascarado} (handshake {TimeoutHandshakeMs:0} ms, limite {TamanhoMaximoBytes} bytes).")]
    private static partial void LogServidorIniciado(ILogger logger, string nomePipe, string sidMascarado, double timeoutHandshakeMs, int tamanhoMaximoBytes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Conexão IPC rejeitada ({Motivo}): {DetalheSeguro}.")]
    private static partial void LogClienteRejeitado(ILogger logger, string motivo, string detalheSeguro);

    [LoggerMessage(Level = LogLevel.Information, Message = "Cliente IPC autenticado via identidade do SO ({SidMascarado}, origem '{Origem}').")]
    private static partial void LogClienteAutenticado(ILogger logger, string sidMascarado, string origem);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sessão IPC encerrada após erro de transporte: {DetalheSeguro}.")]
    private static partial void LogErroSessao(ILogger logger, string detalheSeguro);

    [LoggerMessage(Level = LogLevel.Information, Message = "Servidor IPC Named Pipe encerrado.")]
    private static partial void LogServidorEncerrado(ILogger logger);
}
