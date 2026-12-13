using System.Text.Json;
using NotebookBot.Core.Seguranca;

namespace NotebookBot.Core.Historico;

/// <summary>Marcadores de ciclo de vida: último sinal de funcionamento e encerramento limpo (D4 itens 6 e 20).</summary>
public sealed record HeartbeatAvisos(DateTimeOffset? UltimoSinalUtc, DateTimeOffset? EncerramentoLimpoUtc)
{
    public static HeartbeatAvisos Vazio => new(null, null);
}

/// <summary>
/// Arquivo pequeno e próprio (<c>heartbeat-avisos.json</c>) com escrita atômica. Fica fora do estado completo dos
/// avisos: o heartbeat é gravado a cada 60 s e não deve reescrever outbox, cooldowns e relatórios.
/// Arquivo ilegível é tratado como ausente (sem sinal anterior): não há dado de usuário a preservar.
/// </summary>
public sealed class RepositorioHeartbeatAvisos
{
    public const string NomeArquivo = "heartbeat-avisos.json";

    private readonly string _caminhoArquivo;
    private readonly object _trava = new();

    public RepositorioHeartbeatAvisos(string diretorioDados)
    {
        if (string.IsNullOrWhiteSpace(diretorioDados))
        {
            throw new ArgumentException("O diretório de dados não pode ser vazio.", nameof(diretorioDados));
        }

        _caminhoArquivo = Path.Combine(diretorioDados, NomeArquivo);
    }

    public HeartbeatAvisos Carregar()
    {
        lock (_trava)
        {
            if (!File.Exists(_caminhoArquivo))
            {
                return HeartbeatAvisos.Vazio;
            }

            try
            {
                return JsonSerializer.Deserialize<HeartbeatAvisos>(File.ReadAllText(_caminhoArquivo)) ?? HeartbeatAvisos.Vazio;
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or IOException or UnauthorizedAccessException)
            {
                return HeartbeatAvisos.Vazio;
            }
        }
    }

    public void Gravar(HeartbeatAvisos heartbeat)
    {
        ArgumentNullException.ThrowIfNull(heartbeat);
        lock (_trava)
        {
            var diretorio = Path.GetDirectoryName(_caminhoArquivo);
            if (!string.IsNullOrWhiteSpace(diretorio))
            {
                Directory.CreateDirectory(diretorio);
                FabricaAclArquivosWindows.GarantirDiretorioRestrito(diretorio);
            }

            var temporario = $"{_caminhoArquivo}.{Guid.NewGuid():N}.tmp";
            var bytes = JsonSerializer.SerializeToUtf8Bytes(heartbeat);
            using (var fs = new FileStream(temporario, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            FabricaAclArquivosWindows.AplicarAclArquivoRestrito(temporario);
            File.Move(temporario, _caminhoArquivo, overwrite: true);
            FabricaAclArquivosWindows.AplicarAclArquivoRestrito(_caminhoArquivo);
        }
    }
}
