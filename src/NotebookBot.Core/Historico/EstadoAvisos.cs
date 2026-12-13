using System.Text.Json;
using System.Text.Json.Serialization;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Core.Historico;

/// <summary>Aviso aceito pela central que ainda não foi confirmado pelo Telegram (outbox persistido).</summary>
public sealed record AvisoEnfileirado(
    Guid Id,
    TipoAviso Tipo,
    string Chave,
    string MensagemPtBr,
    SeveridadeAviso Severidade,
    DateTimeOffset OcorridoEmUtc,
    DateTimeOffset EnfileiradoEmUtc,
    int Tentativas,
    string? UltimoErroPtBr);

public sealed record EmissaoAviso(string Chave, DateTimeOffset InstanteUtc);

public sealed record SaudeBateriaDia(DateOnly Dia, double Percentual, OrigemLeituraSensor Origem);

/// <summary>
/// Estado persistido dos avisos (N7.4): outbox, cooldown por (tipo, chave), tipos desativados pelo dono,
/// relatórios já enviados (não duplica após reinício), amostras diárias de saúde da bateria (D4 item 12) e
/// marcadores de ciclo de vida do serviço (heartbeat e encerramento limpo, D4 itens 1–6).
/// </summary>
public sealed record EstadoAvisos(
    int Versao,
    AvisoEnfileirado[] Outbox,
    EmissaoAviso[] Emissoes,
    TipoAviso[] Desativados,
    string[] RelatoriosEnviados,
    SaudeBateriaDia[] SaudeBateria,
    DateTimeOffset? InicioSessaoUtc,
    DateTimeOffset? UltimoHeartbeatUtc,
    DateTimeOffset? EncerramentoLimpoUtc,
    DateTimeOffset? InicioSuspensaoUtc)
{
    public static EstadoAvisos Vazio => new(1, [], [], [], [], [], null, null, null, null);
}

/// <summary>
/// Persistência atômica (arquivo temporário com flush, ACL restrita e substituição) do <see cref="EstadoAvisos"/>.
/// Arquivo ilegível vai para quarentena (<c>avisos-estado.corrompido-*.json</c>) e o estado recomeça vazio.
/// As leituras usam um cache em memória; cada mutação é gravada antes de ficar visível.
/// </summary>
public sealed class RepositorioEstadoAvisos
{
    public const string NomeArquivo = "avisos-estado.json";

    private static readonly JsonSerializerOptions OpcoesJson = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _caminhoArquivo;
    private readonly object _trava = new();
    private readonly IRelogio _relogio;
    private EstadoAvisos? _cache;
    private bool _limpou;

    public RepositorioEstadoAvisos(string diretorioDados, IRelogio? relogio = null)
    {
        if (string.IsNullOrWhiteSpace(diretorioDados))
        {
            throw new ArgumentException("O diretório de dados não pode ser vazio.", nameof(diretorioDados));
        }

        _caminhoArquivo = Path.Combine(diretorioDados, NomeArquivo);
        _relogio = relogio ?? new RelogioSistema();
    }

    public string CaminhoArquivo => _caminhoArquivo;

    public EstadoAvisos Carregar()
    {
        lock (_trava)
        {
            return CarregarSemTrava();
        }
    }

    /// <summary>Leitura-modificação-escrita atômica: a mutação só fica visível se a gravação em disco for bem-sucedida.</summary>
    public EstadoAvisos Atualizar(Func<EstadoAvisos, EstadoAvisos> mutacao)
    {
        ArgumentNullException.ThrowIfNull(mutacao);
        lock (_trava)
        {
            var novo = Normalizar(mutacao(CarregarSemTrava()));
            SalvarSemTrava(novo);
            _cache = novo;
            return novo;
        }
    }

    private EstadoAvisos CarregarSemTrava()
    {
        if (_cache is not null)
        {
            return _cache;
        }

        if (!_limpou)
        {
            LimparTemporariosOrfaos();
            _limpou = true;
        }

        if (!File.Exists(_caminhoArquivo))
        {
            _cache = EstadoAvisos.Vazio;
            return _cache;
        }

        var lido = TentarLer();
        if (lido is null)
        {
            Quarentenar();
            _cache = EstadoAvisos.Vazio;
            SalvarSemTrava(_cache);
            return _cache;
        }

        _cache = lido;
        return _cache;
    }

    private EstadoAvisos? TentarLer()
    {
        try
        {
            var json = File.ReadAllText(_caminhoArquivo);
            var carregado = JsonSerializer.Deserialize<EstadoAvisos>(json, OpcoesJson);
            return carregado is null ? null : Normalizar(carregado);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    private void Quarentenar()
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        var diretorio = Path.GetDirectoryName(_caminhoArquivo) ?? ".";
        var baseNome = $"avisos-estado.corrompido-{agora:yyyyMMddHHmmss}";
        var destino = Path.Combine(diretorio, $"{baseNome}.json");
        for (var i = 1; File.Exists(destino); i++)
        {
            destino = Path.Combine(diretorio, $"{baseNome}-{i}.json");
        }

        File.Move(_caminhoArquivo, destino);
    }

    private void LimparTemporariosOrfaos()
    {
        var diretorio = Path.GetDirectoryName(_caminhoArquivo);
        if (string.IsNullOrWhiteSpace(diretorio) || !Directory.Exists(diretorio))
        {
            return;
        }

        foreach (var tmp in Directory.EnumerateFiles(diretorio, $"{NomeArquivo}.*.tmp"))
        {
            try
            {
                File.Delete(tmp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static EstadoAvisos Normalizar(EstadoAvisos e) => e with
    {
        Versao = 1,
        Outbox = e.Outbox ?? [],
        Emissoes = e.Emissoes ?? [],
        Desativados = e.Desativados ?? [],
        RelatoriosEnviados = e.RelatoriosEnviados ?? [],
        SaudeBateria = e.SaudeBateria ?? []
    };

    private void SalvarSemTrava(EstadoAvisos estado)
    {
        var diretorio = Path.GetDirectoryName(_caminhoArquivo);
        if (!string.IsNullOrWhiteSpace(diretorio))
        {
            Directory.CreateDirectory(diretorio);
            FabricaAclArquivosWindows.GarantirDiretorioRestrito(diretorio);
        }

        var arquivoTemporario = $"{_caminhoArquivo}.{Guid.NewGuid():N}.tmp";
        var bytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(estado, OpcoesJson));
        using (var fs = new FileStream(arquivoTemporario, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
        }

        FabricaAclArquivosWindows.AplicarAclArquivoRestrito(arquivoTemporario);
        File.Move(arquivoTemporario, _caminhoArquivo, overwrite: true);
        FabricaAclArquivosWindows.AplicarAclArquivoRestrito(_caminhoArquivo);
    }
}
