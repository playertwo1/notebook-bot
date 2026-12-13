using System.Text.Json;
using System.Text.Json.Serialization;
using NotebookBot.Core.Seguranca;

namespace NotebookBot.Core.Automacoes;

/// <summary>
/// Persistência local atômica com ACL restrita dos agendamentos protegidos (N6.3), no mesmo padrão
/// do <c>RepositorioEstadoAplicativos</c>: arquivo temporário (com flush em disco) + ACL + substituição atômica.
/// Arquivo ilegível ou com entrada inválida NUNCA é sobrescrito: vai para quarentena
/// (<c>agendamentos-protegidos.corrompido-yyyyMMddHHmmss.json</c>), o estado segue vazio e um aviso é enfileirado uma vez.
/// </summary>
public sealed class RepositorioAgendamentosProtegidos : IRepositorioAgendamentosProtegidos
{
    public const string NomeArquivoPadrao = "agendamentos-protegidos.json";
    public const string AvisoArquivoCorrompido =
        "O arquivo de agendamentos protegidos estava ilegível ou inválido e foi movido para quarentena. " +
        "Os agendamentos anteriores NÃO estão ativos: recrie-os com /agendar ou /agendarapp.";

    private static readonly JsonSerializerOptions OpcoesJson = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _caminhoArquivo;
    private readonly IRelogio _relogio;
    private readonly object _trava = new();

    public RepositorioAgendamentosProtegidos(string diretorioDados, IRelogio? relogio = null)
    {
        if (string.IsNullOrWhiteSpace(diretorioDados))
        {
            throw new ArgumentException("O diretório de dados não pode ser vazio.", nameof(diretorioDados));
        }

        _caminhoArquivo = Path.Combine(diretorioDados, NomeArquivoPadrao);
        _relogio = relogio ?? new RelogioSistema();
    }

    public string CaminhoArquivo => _caminhoArquivo;

    public EstadoAgendamentosProtegidos CarregarOuCriarPadrao()
    {
        lock (_trava)
        {
            LimparTemporariosOrfaos();
            if (File.Exists(_caminhoArquivo))
            {
                var estado = TentarLer();
                if (estado is not null)
                {
                    return estado;
                }

                return CriarEstadoAposQuarentena();
            }

            var padrao = new EstadoAgendamentosProtegidos(1, [], _relogio.AgoraUtc.ToUniversalTime(), []);
            SalvarSemTrava(padrao);
            return padrao;
        }
    }

    public void Salvar(EstadoAgendamentosProtegidos estado)
    {
        ArgumentNullException.ThrowIfNull(estado);
        lock (_trava)
        {
            SalvarSemTrava(Normalizar(estado));
        }
    }

    private EstadoAgendamentosProtegidos? TentarLer()
    {
        try
        {
            var json = File.ReadAllText(_caminhoArquivo);
            var carregado = JsonSerializer.Deserialize<EstadoAgendamentosProtegidos>(json, OpcoesJson);
            if (carregado is null || carregado.Agendamentos is null || carregado.Agendamentos.Any(a => !EhValido(a)))
            {
                return null;
            }

            return Normalizar(carregado);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool EhValido(AgendamentoProtegido? a)
        => a is not null
           && a.Id != Guid.Empty
           && !string.IsNullOrWhiteSpace(a.IdCurto)
           && Enum.IsDefined(a.Acao)
           && Enum.IsDefined(a.Estado)
           && Enum.IsDefined(a.Gatilho)
           && Enum.IsDefined(a.Politica);

    private EstadoAgendamentosProtegidos CriarEstadoAposQuarentena()
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        var diretorio = Path.GetDirectoryName(_caminhoArquivo) ?? ".";
        var baseNome = $"agendamentos-protegidos.corrompido-{agora:yyyyMMddHHmmss}";
        var destino = Path.Combine(diretorio, $"{baseNome}.json");
        for (var i = 1; File.Exists(destino); i++)
        {
            destino = Path.Combine(diretorio, $"{baseNome}-{i}.json");
        }

        File.Move(_caminhoArquivo, destino);
        var aviso = new AvisoPendente(Guid.NewGuid(), AvisoArquivoCorrompido, agora, Enviado: false);
        var vazio = new EstadoAgendamentosProtegidos(1, [], agora, [aviso]);
        SalvarSemTrava(vazio);
        return vazio;
    }

    private void LimparTemporariosOrfaos()
    {
        var diretorio = Path.GetDirectoryName(_caminhoArquivo);
        if (string.IsNullOrWhiteSpace(diretorio) || !Directory.Exists(diretorio))
        {
            return;
        }

        foreach (var tmp in Directory.EnumerateFiles(diretorio, $"{NomeArquivoPadrao}.*.tmp"))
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

    private static EstadoAgendamentosProtegidos Normalizar(EstadoAgendamentosProtegidos estado)
        => estado with
        {
            Versao = 1,
            Agendamentos = (estado.Agendamentos ?? []).Select(a => a with { Historico = a.Historico ?? [] }).ToArray(),
            Avisos = estado.Avisos ?? []
        };

    private void SalvarSemTrava(EstadoAgendamentosProtegidos estado)
    {
        var diretorio = Path.GetDirectoryName(_caminhoArquivo);
        if (!string.IsNullOrWhiteSpace(diretorio))
        {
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
