using System.Text.Json;
using System.Text.Json.Serialization;

namespace NotebookBot.Core.Telegram.Painel;

/// <summary>
/// Guarda, por chat do dono, o message_id do painel fixado e a tela (menu) que está aberta nele, em
/// <c>painel-telegram.json</c>. Arquivos antigos sem o campo de menus leem Início como padrão. A escrita é atômica:
/// grava em arquivo temporário, dá flush no disco e troca o arquivo final.
/// </summary>
public sealed class RepositorioPainelTelegram
{
    public const string NomeArquivo = "painel-telegram.json";
    private static readonly JsonSerializerOptions OpcoesJson = new() { WriteIndented = true };

    private readonly string _caminhoDiretorio;
    private readonly string _caminhoArquivo;
    private readonly SemaphoreSlim _semaforo = new(1, 1);
    private EstadoCache? _cache;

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
            var estado = await CarregarAsync(cancellationToken).ConfigureAwait(false);
            return estado.Mensagens.TryGetValue(chatId, out var mensagemId) ? mensagemId : null;
        }
        finally
        {
            _semaforo.Release();
        }
    }

    /// <summary>Tela aberta no painel fixado do chat. Sem registro (ou arquivo antigo), vale Início.</summary>
    public async Task<MenuPainelTelegram> ObterMenuAsync(long chatId, CancellationToken cancellationToken = default)
    {
        await _semaforo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var estado = await CarregarAsync(cancellationToken).ConfigureAwait(false);
            if (estado.Menus.TryGetValue(chatId, out var nome)
                && Enum.TryParse<MenuPainelTelegram>(nome, out var menu)
                && menu != MenuPainelTelegram.Abrir)
            {
                return menu;
            }

            return MenuPainelTelegram.Inicio;
        }
        finally
        {
            _semaforo.Release();
        }
    }

    public Task DefinirMensagemIdAsync(long chatId, long mensagemId, CancellationToken cancellationToken = default)
    {
        if (chatId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chatId), "O chat do dono deve ser positivo.");
        }

        if (mensagemId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(mensagemId), "O identificador da mensagem deve ser positivo.");
        }

        return GravarAsync(chatId, mensagemId, null, cancellationToken);
    }

    /// <summary>Registra a tela que está aberta no painel fixado do chat (o próximo sinal reedita esta tela).</summary>
    public Task DefinirMenuAsync(long chatId, MenuPainelTelegram menu, CancellationToken cancellationToken = default)
    {
        if (chatId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chatId), "O chat do dono deve ser positivo.");
        }

        return GravarAsync(chatId, null, menu == MenuPainelTelegram.Abrir ? MenuPainelTelegram.Inicio : menu, cancellationToken);
    }

    private async Task GravarAsync(long chatId, long? mensagemId, MenuPainelTelegram? menu, CancellationToken cancellationToken)
    {
        await _semaforo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var atual = await CarregarAsync(cancellationToken).ConfigureAwait(false);
            var mensagens = new Dictionary<long, long>(atual.Mensagens);
            var menus = new Dictionary<long, string>(atual.Menus);
            if (mensagemId is { } id)
            {
                mensagens[chatId] = id;
            }

            if (menu is { } tela)
            {
                menus[chatId] = tela.ToString();
            }

            Directory.CreateDirectory(_caminhoDiretorio);
            var persistido = new EstadoPainelPersistido { VersaoEsquema = 2, MensagensPorChat = mensagens, MenusPorChat = menus };
            var json = JsonSerializer.Serialize(persistido, OpcoesJson);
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
                _cache = new EstadoCache(mensagens, menus);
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

    private async Task<EstadoCache> CarregarAsync(CancellationToken cancellationToken)
    {
        if (_cache is not null)
        {
            return _cache;
        }

        if (!File.Exists(_caminhoArquivo))
        {
            _cache = new EstadoCache(new Dictionary<long, long>(), new Dictionary<long, string>());
            return _cache;
        }

        try
        {
            var json = await File.ReadAllTextAsync(_caminhoArquivo, cancellationToken).ConfigureAwait(false);
            var estado = JsonSerializer.Deserialize<EstadoPainelPersistido>(json);
            _cache = new EstadoCache(
                estado?.MensagensPorChat is null ? new Dictionary<long, long>() : new Dictionary<long, long>(estado.MensagensPorChat),
                estado?.MenusPorChat is null ? new Dictionary<long, string>() : new Dictionary<long, string>(estado.MenusPorChat));
        }
        catch (JsonException)
        {
            // Arquivo corrompido não derruba o serviço: o próximo /painel envia e fixa um painel novo.
            _cache = new EstadoCache(new Dictionary<long, long>(), new Dictionary<long, string>());
        }

        return _cache;
    }

    private sealed record EstadoCache(Dictionary<long, long> Mensagens, Dictionary<long, string> Menus);

    private sealed class EstadoPainelPersistido
    {
        [JsonPropertyName("VersaoEsquema")]
        public int VersaoEsquema { get; init; } = 2;

        [JsonPropertyName("MensagensPorChat")]
        public Dictionary<long, long> MensagensPorChat { get; init; } = [];

        // Campo novo (versão 2): arquivos antigos não o têm e leem Início como padrão.
        [JsonPropertyName("MenusPorChat")]
        public Dictionary<long, string> MenusPorChat { get; init; } = [];
    }
}
