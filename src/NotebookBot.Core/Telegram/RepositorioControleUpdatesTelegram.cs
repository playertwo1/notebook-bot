using System.Globalization;
using System.Security.Principal;
using System.Text.Json;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Journal durável por (BotId, UpdateId) em arquivo JSON com ACL NTFS restrita.
/// Garante semântica no-máximo-uma-vez para controles mutáveis (inclusive callbacks):
/// registra estado EmAndamento antes do efeito, falha fechado se a persistência falhar e
/// bloqueia reexecução na retomada quando houver estado EmAndamento (resultado incerto) ou Concluido.
/// </summary>
public sealed class RepositorioControleUpdatesTelegram : IRepositorioControleUpdatesTelegram
{
    private const int LimiteRegistrosRetidos = 512;

    private static readonly JsonSerializerOptions OpcoesJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _caminhoDiretorio;
    private readonly string _caminhoArquivo;
    private readonly SecurityIdentifier? _sidCriador;
    private readonly SemaphoreSlim _semaforo = new(1, 1);
    private Dictionary<string, RegistroControleUpdateTelegram>? _cacheRegistros;

    public RepositorioControleUpdatesTelegram(string caminhoDiretorio, SecurityIdentifier? sidCriador = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoDiretorio);

        _caminhoDiretorio = Path.GetFullPath(caminhoDiretorio);
        _caminhoArquivo = Path.Combine(_caminhoDiretorio, "telegram-controles-updates.json");
        _sidCriador = sidCriador;
    }

    public string CaminhoDiretorio => _caminhoDiretorio;
    public string CaminhoArquivo => _caminhoArquivo;

    public async Task<DecisaoInicioControleUpdate> TentarIniciarControleAsync(
        long botId,
        long updateId,
        string tipoControleSeguro,
        DateTimeOffset agoraUtc,
        CancellationToken cancellationToken = default)
    {
        ValidarIdentificadores(botId, updateId);

        var tipoSeguro = string.IsNullOrWhiteSpace(tipoControleSeguro)
            ? "controle"
            : SanitizadorLogSeguro.SanitizarTexto(tipoControleSeguro, 64);

        var chave = CriarChave(botId, updateId);
        var utc = agoraUtc.ToUniversalTime();

        await _semaforo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var mapa = await GarantirCarregadoAsync(cancellationToken).ConfigureAwait(false);
            if (mapa.TryGetValue(chave, out var existente))
            {
                if (existente.Status == StatusExecucaoControleUpdate.Concluido)
                {
                    return DecisaoInicioControleUpdate.BloquearJaConcluido;
                }

                if (existente.Status == StatusExecucaoControleUpdate.EmAndamento)
                {
                    var novoMapaIncerto = new Dictionary<string, RegistroControleUpdateTelegram>(mapa, StringComparer.Ordinal)
                    {
                        [chave] = existente with
                        {
                            Status = StatusExecucaoControleUpdate.ResultadoIncertoSemReexecucao,
                            AtualizadoEmUtc = utc
                        }
                    };

                    await PersistirAtomicamenteAsync(novoMapaIncerto, cancellationToken).ConfigureAwait(false);
                    _cacheRegistros = novoMapaIncerto;
                }

                return DecisaoInicioControleUpdate.BloquearResultadoIncerto;
            }

            var novoMapa = new Dictionary<string, RegistroControleUpdateTelegram>(mapa, StringComparer.Ordinal)
            {
                [chave] = new RegistroControleUpdateTelegram(
                    BotId: botId,
                    UpdateId: updateId,
                    TipoControleSeguro: tipoSeguro,
                    Status: StatusExecucaoControleUpdate.EmAndamento,
                    IniciadoEmUtc: utc,
                    AtualizadoEmUtc: utc)
            };

            PodarRegistrosConcluidosSeNecessario(novoMapa);
            await PersistirAtomicamenteAsync(novoMapa, cancellationToken).ConfigureAwait(false);
            _cacheRegistros = novoMapa;

            return DecisaoInicioControleUpdate.PermitirExecucao;
        }
        finally
        {
            _semaforo.Release();
        }
    }

    public async Task MarcarControleConcluidoAsync(
        long botId,
        long updateId,
        DateTimeOffset agoraUtc,
        CancellationToken cancellationToken = default)
    {
        ValidarIdentificadores(botId, updateId);
        var chave = CriarChave(botId, updateId);
        var utc = agoraUtc.ToUniversalTime();

        await _semaforo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var mapa = await GarantirCarregadoAsync(cancellationToken).ConfigureAwait(false);
            if (!mapa.TryGetValue(chave, out var existente))
            {
                return;
            }

            if (existente.Status == StatusExecucaoControleUpdate.Concluido)
            {
                return;
            }

            var novoMapa = new Dictionary<string, RegistroControleUpdateTelegram>(mapa, StringComparer.Ordinal)
            {
                [chave] = existente with
                {
                    Status = StatusExecucaoControleUpdate.Concluido,
                    AtualizadoEmUtc = utc
                }
            };

            await PersistirAtomicamenteAsync(novoMapa, cancellationToken).ConfigureAwait(false);
            _cacheRegistros = novoMapa;
        }
        finally
        {
            _semaforo.Release();
        }
    }

    public async Task<RegistroControleUpdateTelegram?> ObterRegistroAsync(
        long botId,
        long updateId,
        CancellationToken cancellationToken = default)
    {
        ValidarIdentificadores(botId, updateId);
        var chave = CriarChave(botId, updateId);

        await _semaforo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var mapa = await GarantirCarregadoAsync(cancellationToken).ConfigureAwait(false);
            return mapa.TryGetValue(chave, out var registro) ? registro : null;
        }
        finally
        {
            _semaforo.Release();
        }
    }

    private async Task<Dictionary<string, RegistroControleUpdateTelegram>> GarantirCarregadoAsync(
        CancellationToken cancellationToken)
    {
        if (_cacheRegistros is not null)
        {
            return _cacheRegistros;
        }

        if (!File.Exists(_caminhoArquivo))
        {
            _cacheRegistros = new Dictionary<string, RegistroControleUpdateTelegram>(StringComparer.Ordinal);
            return _cacheRegistros;
        }

        var json = await File.ReadAllTextAsync(_caminhoArquivo, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            _cacheRegistros = new Dictionary<string, RegistroControleUpdateTelegram>(StringComparer.Ordinal);
            return _cacheRegistros;
        }

        var modelo = JsonSerializer.Deserialize<EstadoControlesPersistidos>(json, OpcoesJson);
        var mapa = new Dictionary<string, RegistroControleUpdateTelegram>(StringComparer.Ordinal);
        if (modelo?.Registros is not null)
        {
            foreach (var reg in modelo.Registros)
            {
                if (reg.BotId > 0 && reg.UpdateId >= 0)
                {
                    mapa[CriarChave(reg.BotId, reg.UpdateId)] = reg;
                }
            }
        }

        _cacheRegistros = mapa;
        return _cacheRegistros;
    }

    private async Task PersistirAtomicamenteAsync(
        Dictionary<string, RegistroControleUpdateTelegram> mapa,
        CancellationToken cancellationToken)
    {
        FabricaAclArquivosWindows.GarantirDiretorioRestrito(_caminhoDiretorio, _sidCriador);

        var modelo = new EstadoControlesPersistidos
        {
            VersaoEsquema = 1,
            Registros = mapa.Values
                .OrderBy(r => r.BotId)
                .ThenBy(r => r.UpdateId)
                .ToArray()
        };
        var json = JsonSerializer.Serialize(modelo, OpcoesJson);

        var caminhoTemporario = Path.Combine(_caminhoDiretorio, $".tmp-controles-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(caminhoTemporario, json, cancellationToken).ConfigureAwait(false);
            FabricaAclArquivosWindows.AplicarAclArquivoRestrito(caminhoTemporario, _sidCriador);
            File.Move(caminhoTemporario, _caminhoArquivo, overwrite: true);
            FabricaAclArquivosWindows.AplicarAclArquivoRestrito(_caminhoArquivo, _sidCriador);
        }
        finally
        {
            if (File.Exists(caminhoTemporario))
            {
                File.Delete(caminhoTemporario);
            }
        }
    }

    private static void PodarRegistrosConcluidosSeNecessario(
        Dictionary<string, RegistroControleUpdateTelegram> mapa)
    {
        if (mapa.Count <= LimiteRegistrosRetidos)
        {
            return;
        }

        var excedente = mapa.Count - LimiteRegistrosRetidos;
        var candidatos = mapa
            .Where(kv => kv.Value.Status != StatusExecucaoControleUpdate.EmAndamento)
            .OrderBy(kv => kv.Value.AtualizadoEmUtc)
            .ThenBy(kv => kv.Value.UpdateId)
            .Take(excedente)
            .Select(kv => kv.Key)
            .ToArray();

        foreach (var chave in candidatos)
        {
            mapa.Remove(chave);
        }
    }

    private static string CriarChave(long botId, long updateId) =>
        $"{botId.ToString(CultureInfo.InvariantCulture)}:{updateId.ToString(CultureInfo.InvariantCulture)}";

    private static void ValidarIdentificadores(long botId, long updateId)
    {
        if (botId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(botId), "O identificador do bot deve ser positivo.");
        }

        if (updateId < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(updateId), "O identificador da atualização Telegram não pode ser negativo.");
        }
    }

    private sealed record EstadoControlesPersistidos
    {
        public int VersaoEsquema { get; init; } = 1;
        public IReadOnlyList<RegistroControleUpdateTelegram> Registros { get; init; } = [];
    }
}
