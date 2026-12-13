using System.Security.Principal;
using System.Text.Json;
using NotebookBot.Core.Seguranca;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Persistência segura de offsets de long polling por BotId com ACL NTFS restrita (N2, D10, D21).
/// </summary>
public sealed class RepositorioOffsetsTelegram : IRepositorioOffsetsTelegram
{
    private static readonly JsonSerializerOptions OpcoesJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _caminhoDiretorio;
    private readonly string _caminhoArquivo;
    private readonly SecurityIdentifier? _sidCriador;
    private readonly SemaphoreSlim _semaforo = new(1, 1);
    private Dictionary<long, long>? _cacheOffsets;

    public RepositorioOffsetsTelegram(string caminhoDiretorio, SecurityIdentifier? sidCriador = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoDiretorio);

        _caminhoDiretorio = Path.GetFullPath(caminhoDiretorio);
        _caminhoArquivo = Path.Combine(_caminhoDiretorio, "telegram-offsets.json");
        _sidCriador = sidCriador;
    }

    public string CaminhoDiretorio => _caminhoDiretorio;
    public string CaminhoArquivo => _caminhoArquivo;

    public async Task<long> ObterProximoOffsetAsync(long botId, CancellationToken cancellationToken = default)
    {
        if (botId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(botId), "O identificador do bot deve ser positivo.");
        }

        await _semaforo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var mapa = await GarantirCarregadoAsync(cancellationToken).ConfigureAwait(false);
            return mapa.TryGetValue(botId, out var offset) && offset > 0 ? offset : 0;
        }
        finally
        {
            _semaforo.Release();
        }
    }

    public async Task SalvarProximoOffsetAsync(
        long botId,
        long proximoOffset,
        CancellationToken cancellationToken = default)
    {
        if (botId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(botId), "O identificador do bot deve ser positivo.");
        }

        if (proximoOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(proximoOffset), "O offset do Telegram não pode ser negativo.");
        }

        await _semaforo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var mapa = await GarantirCarregadoAsync(cancellationToken).ConfigureAwait(false);
            if (mapa.TryGetValue(botId, out var atual) && proximoOffset <= atual)
            {
                return;
            }

            var novoMapa = new Dictionary<long, long>(mapa)
            {
                [botId] = proximoOffset
            };

            FabricaAclArquivosWindows.GarantirDiretorioRestrito(_caminhoDiretorio, _sidCriador);
            var modelo = new EstadoOffsetsPersistidos
            {
                VersaoEsquema = 1,
                OffsetsPorBot = novoMapa
            };
            var json = JsonSerializer.Serialize(modelo, OpcoesJson);

            var caminhoTemporario = Path.Combine(_caminhoDiretorio, $".tmp-offsets-{Guid.NewGuid():N}.json");
            try
            {
                await File.WriteAllTextAsync(caminhoTemporario, json, cancellationToken).ConfigureAwait(false);
                FabricaAclArquivosWindows.AplicarAclArquivoRestrito(caminhoTemporario, _sidCriador);
                File.Move(caminhoTemporario, _caminhoArquivo, overwrite: true);
                FabricaAclArquivosWindows.AplicarAclArquivoRestrito(_caminhoArquivo, _sidCriador);
                _cacheOffsets = novoMapa;
            }
            finally
            {
                if (File.Exists(caminhoTemporario))
                {
                    File.Delete(caminhoTemporario);
                }
            }
        }
        finally
        {
            _semaforo.Release();
        }
    }

    private async Task<Dictionary<long, long>> GarantirCarregadoAsync(CancellationToken cancellationToken)
    {
        if (_cacheOffsets is not null)
        {
            return _cacheOffsets;
        }

        if (!File.Exists(_caminhoArquivo))
        {
            _cacheOffsets = [];
            return _cacheOffsets;
        }

        var json = await File.ReadAllTextAsync(_caminhoArquivo, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            _cacheOffsets = [];
            return _cacheOffsets;
        }

        var modelo = JsonSerializer.Deserialize<EstadoOffsetsPersistidos>(json, OpcoesJson);
        _cacheOffsets = modelo?.OffsetsPorBot is not null
            ? new Dictionary<long, long>(modelo.OffsetsPorBot.Where(kv => kv.Key > 0 && kv.Value >= 0))
            : [];
        return _cacheOffsets;
    }

    private sealed record EstadoOffsetsPersistidos
    {
        public int VersaoEsquema { get; init; } = 1;
        public Dictionary<long, long> OffsetsPorBot { get; init; } = [];
    }
}
