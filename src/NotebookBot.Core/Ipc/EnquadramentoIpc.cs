using System.Buffers.Binary;
using System.Text.Json;

namespace NotebookBot.Core.Ipc;

/// <summary>
/// Serialização JSON e enquadramento binário com prefixo de tamanho para transporte IPC seguro (N1.1, N1.3).
/// </summary>
public static class EnquadramentoIpc
{
    public static readonly JsonSerializerOptions OpcoesJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        WriteIndented = false,
        MaxDepth = 16
    };

    public static EnvelopeIpc CriarEnvelope<TPayload>(
        TipoMensagemIpc tipo,
        TPayload payload,
        DateTimeOffset enviadoEmUtc,
        Guid? correlacaoId = null,
        int versaoProtocolo = ProtocoloIpc.VersaoAtual)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var elementoPayload = JsonSerializer.SerializeToElement(payload, OpcoesJson);
        return new EnvelopeIpc(
            VersaoProtocolo: versaoProtocolo,
            Tipo: tipo,
            CorrelacaoId: correlacaoId ?? Guid.NewGuid(),
            EnviadoEmUtc: enviadoEmUtc.ToUniversalTime(),
            Payload: elementoPayload);
    }

    public static TPayload DesserializarPayload<TPayload>(EnvelopeIpc envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        if (envelope.Payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            throw new InvalidDataException($"Payload IPC ausente ou inválido para {typeof(TPayload).Name}.");
        }

        try
        {
            var resultado = envelope.Payload.Deserialize<TPayload>(OpcoesJson);
            return resultado ?? throw new InvalidDataException($"Payload IPC ausente ou inválido para {typeof(TPayload).Name}.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Payload IPC malformado para {typeof(TPayload).Name}.", ex);
        }
    }

    public static byte[] SerializarEnvelope(EnvelopeIpc envelope, int tamanhoMaximoBytes)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ProtocoloIpc.ValidarTamanhoMaximoMensagem(tamanhoMaximoBytes);

        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, OpcoesJson);
        if (jsonBytes.Length == 0 || jsonBytes.Length > tamanhoMaximoBytes)
        {
            throw new InvalidDataException(
                $"Mensagem IPC excede o limite configurado ({jsonBytes.Length} > {tamanhoMaximoBytes} bytes).");
        }

        var quadro = new byte[sizeof(int) + jsonBytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(quadro.AsSpan(0, sizeof(int)), jsonBytes.Length);
        jsonBytes.CopyTo(quadro.AsSpan(sizeof(int)));
        return quadro;
    }

    public static async Task EscreverEnvelopeAsync(
        Stream stream,
        EnvelopeIpc envelope,
        int tamanhoMaximoBytes,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(envelope);

        var quadro = SerializarEnvelope(envelope, tamanhoMaximoBytes);
        using var cts = CriarTokenComTimeout(timeout, cancellationToken);

        try
        {
            await stream.WriteAsync(quadro, cts.Token).ConfigureAwait(false);
            await stream.FlushAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && cts.IsCancellationRequested)
        {
            throw new TimeoutException($"Tempo limite de escrita IPC excedido ({timeout.TotalMilliseconds:0} ms).");
        }
    }

    public static async Task<EnvelopeIpc?> LerEnvelopeAsync(
        Stream stream,
        int tamanhoMaximoBytes,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ProtocoloIpc.ValidarTamanhoMaximoMensagem(tamanhoMaximoBytes);

        var cabecalho = new byte[sizeof(int)];
        using var cts = CriarTokenComTimeout(timeout, cancellationToken);

        try
        {
            var lidosCabecalho = await LerCabecalhoOuEofAsync(stream, cabecalho, cts.Token).ConfigureAwait(false);
            if (lidosCabecalho == 0)
            {
                return null;
            }

            if (lidosCabecalho < cabecalho.Length)
            {
                throw new InvalidDataException("Cabeçalho IPC truncado antes do término do quadro.");
            }

            var tamanhoPayload = BinaryPrimitives.ReadInt32LittleEndian(cabecalho);
            if (tamanhoPayload <= 0 || tamanhoPayload > tamanhoMaximoBytes)
            {
                throw new InvalidDataException(
                    $"Tamanho de quadro IPC fora do limite permitido ({tamanhoPayload} bytes; máximo {tamanhoMaximoBytes} bytes).");
            }

            var bufferPayload = new byte[tamanhoPayload];
            await stream.ReadExactlyAsync(bufferPayload, cts.Token).ConfigureAwait(false);

            var envelope = JsonSerializer.Deserialize<EnvelopeIpc>(bufferPayload, OpcoesJson)
                ?? throw new InvalidDataException("Envelope IPC desserializado como nulo.");

            if (!Enum.IsDefined(envelope.Tipo))
            {
                throw new InvalidDataException("Tipo de mensagem IPC desconhecido.");
            }

            if (envelope.Payload.ValueKind == JsonValueKind.Undefined)
            {
                throw new InvalidDataException("Envelope IPC não contém payload.");
            }

            return envelope;
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Fluxo IPC encerrado inesperadamente durante leitura do quadro.", ex);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Quadro IPC contém JSON inválido.", ex);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && cts.IsCancellationRequested)
        {
            throw new TimeoutException($"Tempo limite de leitura IPC excedido ({timeout.TotalMilliseconds:0} ms).");
        }
    }

    private static async Task<int> LerCabecalhoOuEofAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var lidos = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken).ConfigureAwait(false);
            if (lidos == 0)
            {
                return total;
            }

            total += lidos;
        }

        return total;
    }

    private static CancellationTokenSource CriarTokenComTimeout(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
        {
            return CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        return cts;
    }
}
