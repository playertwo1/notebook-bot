using System.Collections.Concurrent;

namespace NotebookBot.Core.Ipc;

/// <summary>
/// Canal bidirecional assíncrono sobre fluxo IPC já autenticado, com correlação, timeout e cancelamento.
/// </summary>
public sealed class CanalBidirecionalIpc : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly int _tamanhoMaximoMensagemBytes;
    private readonly PoliticaTimeoutIpc _politicaTimeout;
    private readonly Func<EnvelopeIpc, CancellationToken, Task> _aoReceberMensagemNaoCorrelacionada;
    private readonly SemaphoreSlim _semaforoEscrita = new(1, 1);
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<EnvelopeIpc>> _requisicoesPendentes = new();
    private readonly CancellationTokenSource _ctsInterno = new();
    private Task? _tarefaLeitura;
    private int _disposed;

    public CanalBidirecionalIpc(
        Stream stream,
        int tamanhoMaximoMensagemBytes,
        PoliticaTimeoutIpc politicaTimeout,
        Func<EnvelopeIpc, CancellationToken, Task> aoReceberMensagemNaoCorrelacionada)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _tamanhoMaximoMensagemBytes = ProtocoloIpc.ValidarTamanhoMaximoMensagem(tamanhoMaximoMensagemBytes);
        _politicaTimeout = politicaTimeout ?? throw new ArgumentNullException(nameof(politicaTimeout));
        _aoReceberMensagemNaoCorrelacionada = aoReceberMensagemNaoCorrelacionada
            ?? throw new ArgumentNullException(nameof(aoReceberMensagemNaoCorrelacionada));
    }

    public bool EstaAtivo => Volatile.Read(ref _disposed) == 0 && (_tarefaLeitura is null || !_tarefaLeitura.IsCompleted);

    public Task IniciarLeituraAsync(CancellationToken cancellationToken)
    {
        if (_tarefaLeitura is not null)
        {
            throw new InvalidOperationException("A leitura bidirecional do canal IPC já foi iniciada.");
        }

        _tarefaLeitura = ExecutarLoopLeituraAsync(cancellationToken);
        return _tarefaLeitura;
    }

    public async Task EnviarAsync(EnvelopeIpc envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ctsInterno.Token);
        await _semaforoEscrita.WaitAsync(cts.Token).ConfigureAwait(false);
        try
        {
            await EnquadramentoIpc.EscreverEnvelopeAsync(
                _stream,
                envelope,
                _tamanhoMaximoMensagemBytes,
                _politicaTimeout.TimeoutLeituraEscrita,
                cts.Token).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                _semaforoEscrita.Release();
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
            {
                // Canal já descartado durante envio em andamento.
            }
        }
    }

    public async Task<EnvelopeIpc> EnviarEReceberAsync(
        EnvelopeIpc requisicao,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requisicao);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var tcs = new TaskCompletionSource<EnvelopeIpc>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_requisicoesPendentes.TryAdd(requisicao.CorrelacaoId, tcs))
        {
            throw new InvalidOperationException("Já existe uma requisição IPC pendente com o mesmo identificador de correlação.");
        }

        var limite = timeout ?? _politicaTimeout.TimeoutLeituraEscrita;
        using var ctsTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ctsInterno.Token);
        ctsTimeout.CancelAfter(limite);

        using var registroCancelamento = ctsTimeout.Token.Register(() =>
        {
            if (_requisicoesPendentes.TryRemove(requisicao.CorrelacaoId, out var pendente))
            {
                if (cancellationToken.IsCancellationRequested || _ctsInterno.IsCancellationRequested)
                {
                    pendente.TrySetCanceled(ctsTimeout.Token);
                }
                else
                {
                    pendente.TrySetException(new TimeoutException(
                        $"Tempo limite aguardando resposta IPC ({limite.TotalMilliseconds:0} ms)."));
                }
            }
        });

        try
        {
            await EnviarAsync(requisicao, ctsTimeout.Token).ConfigureAwait(false);
            return await tcs.Task.ConfigureAwait(false);
        }
        catch
        {
            _requisicoesPendentes.TryRemove(requisicao.CorrelacaoId, out _);
            throw;
        }
    }

    private async Task ExecutarLoopLeituraAsync(CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ctsInterno.Token);

        try
        {
            while (!cts.IsCancellationRequested)
            {
                var envelope = await EnquadramentoIpc.LerEnvelopeAsync(
                    _stream,
                    _tamanhoMaximoMensagemBytes,
                    Timeout.InfiniteTimeSpan,
                    cts.Token).ConfigureAwait(false);

                if (envelope is null)
                {
                    break;
                }

                if (_requisicoesPendentes.TryRemove(envelope.CorrelacaoId, out var pendente))
                {
                    pendente.TrySetResult(envelope);
                    continue;
                }

                await _aoReceberMensagemNaoCorrelacionada(envelope, cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Encerramento normal por cancelamento.
        }
        catch (ObjectDisposedException) when (cts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
            // Canal encerrado durante descarte.
        }
        catch (IOException)
        {
            // Pipe encerrado pelo outro lado.
        }
        finally
        {
            CancelarPendenciasPorEncerramento();
        }
    }

    private void CancelarPendenciasPorEncerramento()
    {
        foreach (var chave in _requisicoesPendentes.Keys.ToArray())
        {
            if (_requisicoesPendentes.TryRemove(chave, out var pendente))
            {
                pendente.TrySetException(new IOException("O canal IPC foi encerrado antes da conclusão da requisição."));
            }
        }
    }

    private static bool EhErroEsperadoEncerramento(Exception ex)
    {
        return ex is OperationCanceledException
            or IOException
            or InvalidDataException
            or TimeoutException
            or ObjectDisposedException;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await _ctsInterno.CancelAsync().ConfigureAwait(false);
            CancelarPendenciasPorEncerramento();

            if (_tarefaLeitura is not null)
            {
                try
                {
                    await _tarefaLeitura.ConfigureAwait(false);
                }
                catch (Exception ex) when (EhErroEsperadoEncerramento(ex))
                {
                    // Erros esperados de transporte, protocolo ou cancelamento já tratados/observados pelo ciclo do canal.
                }
            }
        }
        finally
        {
            _ctsInterno.Dispose();
            _semaforoEscrita.Dispose();
        }
    }
}
