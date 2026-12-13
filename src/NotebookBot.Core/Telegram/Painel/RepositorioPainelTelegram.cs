using System.Text.Json;
using System.Text.Json.Serialization;

namespace NotebookBot.Core.Telegram.Painel;

/// <summary>
/// Guarda o message_id do painel fixado por chat do dono em <c>painel-telegram.json</c>. A escrita é atômica:
/// grava em arquivo temporário, dá flush no disco e troca o arquivo final.
/// </summary>
public sealed class RepositorioPainelTelegram
{
    public const string NomeArquivo = "painel-telegram.json";
    private static readonly JsonSerializerOptions OpcoesJson = new() { WriteIndented = true };

    private readonly string _caminhoDiretorio;
    private readonly string _caminhoArquivo;
    private readonly SemaphoreSlim _semaforo = new(1, 1);
    private Dictionary<long, long>? _cache;

    public RepositorioPainelTelegram(string caminhoDiretorio)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoDiretorio);
        _caminhoDiretorio = caminhoDiretorio;
        _caminhoArquivo = Path.Combine(caminhoDiretorio, NomeArquivo);
    }

    public string CaminhoArquivo => _caminhoArquivo;

    public async Task<long?> ObterMensagemIdAsync(long chatId, CancellationToken cancellationToken = default)
    {
        await _semaforo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var mapa = await CarregarAsync(cancellationToken).ConfigureAwait(false);
            return mapa.TryGetValue(chatId, out var mensagemId) ? mensagemId : null;
        }
        finally
        {
            _semaforo.Release();
        }
    }

    public async Task DefinirMensagemIdAsync(long chatId, long mensagemId, CancellationToken cancellationToken = default)
    {
        if (chatId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chatId), "O chat do dono deve ser positivo.");
        }

        if (mensagemId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(mensagemId), "O identificador da mensagem deve ser positivo.");
        }

        await _semaforo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var mapa = new Dictionary<long, long>(await CarregarAsync(cancellationToken).ConfigureAwait(false))
            {
                [chatId] = mensagemId
            };

            Directory.CreateDirectory(_caminhoDiretorio);
            var json = JsonSerializer.Serialize(new EstadoPainelPersistido { VersaoEsquema = 1, MensagensPorChat = mapa }, OpcoesJson);
            var temporario = Path.Combine(_caminhoDiretorio, $".tmp-painel-{Guid.NewGuid():N}.json");
            try
            {
                await using (var fluxo = new FileStream(temporario, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                    await fluxo.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                    await fluxo.FlushAsync(cancellationToken).ConfigureAwait(false);
                    fluxo.Flush(flushToDisk: true);
                }

                File.Move(temporario, _caminhoArquivo, overwrite: true);
                _cache = mapa;
            }
            finally
            {
                if (File.Exists(temporario))
                {
                    File.Delete(temporario);
                }
            }
        }
        finally
        {
            _semaforo.Release();
        }
    }

    private async Task<Dictionary<long, long>> CarregarAsync(CancellationToken cancellationToken)
    {
        if (_cache is not null)
        {
            return _cache;
        }

        if (!File.Exists(_caminhoArquivo))
        {
            _cache = new Dictionary<long, long>();
            return _cache;
        }

        try
        {
            var json = await File.ReadAllTextAsync(_caminhoArquivo, cancellationToken).ConfigureAwait(false);
            var estado = JsonSerializer.Deserialize<EstadoPainelPersistido>(json);
            _cache = estado?.MensagensPorChat is null
                ? new Dictionary<long, long>()
                : new Dictionary<long, long>(estado.MensagensPorChat);
        }
        catch (JsonException)
        {
            // Arquivo corrompido não derruba o serviço: o próximo /painel envia e fixa um painel novo.
            _cache = new Dictionary<long, long>();
        }

        return _cache;
    }

    private sealed class EstadoPainelPersistido
    {
        [JsonPropertyName("VersaoEsquema")]
        public int VersaoEsquema { get; init; } = 1;

        [JsonPropertyName("MensagensPorChat")]
        public Dictionary<long, long> MensagensPorChat { get; init; } = [];
    }
}
