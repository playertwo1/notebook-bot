using System.Text.Json;
using System.Text.Json.Serialization;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Core.Historico;

/// <summary>
/// Aviso aceito pela central que ainda não foi confirmado pelo Telegram (outbox persistido). Entrega "pelo menos
/// uma vez": o item só sai da outbox depois do envio confirmado; uma falha após o envio, mas antes da remoção,
/// pode gerar um reenvio. <see cref="ProximaTentativaEmUtc"/> marca o backoff exponencial do item.
/// </summary>
public sealed record AvisoEnfileirado(
    Guid Id,
    TipoAviso Tipo,
    string Chave,
    string MensagemPtBr,
    SeveridadeAviso Severidade,
    DateTimeOffset OcorridoEmUtc,
    DateTimeOffset EnfileiradoEmUtc,
    int Tentativas,
    string? UltimoErroPtBr,
    DateTimeOffset? ProximaTentativaEmUtc = null);

public sealed record EmissaoAviso(string Chave, DateTimeOffset InstanteUtc);

public sealed record SaudeBateriaDia(DateOnly Dia, double Percentual, OrigemLeituraSensor Origem);

/// <summary>
/// Estado persistido dos avisos (N7.4): outbox, cooldown por (tipo, chave), tipos desativados pelo dono,
/// relatórios já enviados, amostras diárias de saúde da bateria, episódios já avisados (SSD, saúde e RAM) e o
/// aviso pendente de reinício por quarentena. Heartbeat e encerramento limpo ficam no arquivo próprio
/// (<see cref="RepositorioHeartbeatAvisos"/>), para não reescrever este estado a cada minuto.
/// </summary>
public sealed record EstadoAvisos(
    int Versao,
    AvisoEnfileirado[] Outbox,
    EmissaoAviso[] Emissoes,
    TipoAviso[] Desativados,
    string[] RelatoriosEnviados,
    SaudeBateriaDia[] SaudeBateria,
    DateTimeOffset? InicioSessaoUtc,
    DateTimeOffset? InicioSuspensaoUtc,
    string[] EpisodiosAvisados,
    bool ReinicioPorQuarentenaPendente,
    DateTimeOffset? PrimeiroInicioUtc)
{
    public static EstadoAvisos Vazio => new(RepositorioEstadoAvisos.VersaoAtual, [], [], [], [], [], null, null, [], false, null);
}

/// <summary>
/// Persistência atômica (arquivo temporário com flush, ACL restrita e substituição) do <see cref="EstadoAvisos"/>.
/// Arquivo ilegível ou de versão futura vai para quarentena (<c>avisos-estado.corrompido-*.json</c>, no máximo 5)
/// e o estado recomeça vazio com aviso pendente de reinício (aviso 23 no próximo início).
/// As leituras usam um cache em memória; cada mutação é gravada antes de ficar visível.
/// </summary>
public sealed class RepositorioEstadoAvisos
{
    public const string NomeArquivo = "avisos-estado.json";
    public const int VersaoAtual = 1;
    public const int MaximoQuarentenas = 5;

    private static readonly JsonSerializerOptions OpcoesJson = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _caminhoArquivo;
    private readonly object _trava = new();
    private readonly IRelogio _relogio;
    private readonly Action<string>? _registrarLog;
    private EstadoAvisos? _cache;
    private bool _limpou;

    public RepositorioEstadoAvisos(string diretorioDados, IRelogio? relogio = null, Action<string>? registrarLog = null)
    {
        if (string.IsNullOrWhiteSpace(diretorioDados))
        {
            throw new ArgumentException("O diretório de dados não pode ser vazio.", nameof(diretorioDados));
        }

        _caminhoArquivo = Path.Combine(diretorioDados, NomeArquivo);
        _relogio = relogio ?? new RelogioSistema();
        _registrarLog = registrarLog;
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

        var (estado, motivoQuarentena) = TentarLer();
        if (estado is not null)
        {
            _cache = estado;
            return _cache;
        }

        Quarentenar(motivoQuarentena ?? "ilegível");
        _cache = EstadoAvisos.Vazio with { ReinicioPorQuarentenaPendente = true };
        try
        {
            SalvarSemTrava(_cache);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _registrarLog?.Invoke($"Não foi possível gravar o estado de avisos reiniciado ({ex.GetType().Name}).");
        }

        return _cache;
    }

    private (EstadoAvisos? Estado, string? Motivo) TentarLer()
    {
        try
        {
            var json = File.ReadAllText(_caminhoArquivo);
            var carregado = JsonSerializer.Deserialize<EstadoAvisos>(json, OpcoesJson);
            if (carregado is null)
            {
                return (null, "vazio");
            }

            if (carregado.Versao > VersaoAtual)
            {
                return (null, $"versão futura {carregado.Versao}");
            }

            return (Normalizar(carregado), null);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return (null, $"leitura falhou ({ex.GetType().Name})");
        }
    }

    private void Quarentenar(string motivo)
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        var diretorio = Path.GetDirectoryName(_caminhoArquivo) ?? ".";
        var baseNome = $"avisos-estado.corrompido-{agora:yyyyMMddHHmmss}";
        var destino = Path.Combine(diretorio, $"{baseNome}.json");
        for (var i = 1; File.Exists(destino); i++)
        {
            destino = Path.Combine(diretorio, $"{baseNome}-{i}.json");
        }

        try
        {
            File.Move(_caminhoArquivo, destino);
            PodarQuarentenas(diretorio);
            _registrarLog?.Invoke($"Estado de avisos movido para quarentena ({motivo}). Outbox, cooldowns e tipos desativados foram reiniciados.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _registrarLog?.Invoke($"Falha ao mover o estado de avisos para quarentena ({ex.GetType().Name}); o estado será recriado.");
        }
    }

    private static void PodarQuarentenas(string diretorio)
    {
        var arquivos = Directory.EnumerateFiles(diretorio, "avisos-estado.corrompido-*.json")
            .Select(f => new FileInfo(f))
            .OrderByDescending(f => f.CreationTimeUtc)
            .ThenByDescending(f => f.Name, StringComparer.Ordinal)
            .Skip(MaximoQuarentenas);

        foreach (var antigo in arquivos)
        {
            try
            {
                antigo.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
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
        Versao = VersaoAtual,
        Outbox = e.Outbox ?? [],
        Emissoes = e.Emissoes ?? [],
        Desativados = e.Desativados ?? [],
        RelatoriosEnviados = e.RelatoriosEnviados ?? [],
        SaudeBateria = e.SaudeBateria ?? [],
        EpisodiosAvisados = e.EpisodiosAvisados ?? []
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
