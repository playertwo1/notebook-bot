using System.Text.Json;
using System.Text.Json.Serialization;
using NotebookBot.Core.Seguranca;

namespace NotebookBot.Core.Automacoes;

/// <summary>
/// Persistência local atômica com ACL restrita dos agendamentos protegidos (N6.3), no mesmo padrão
/// do <c>RepositorioEstadoAplicativos</c>: arquivo temporário + ACL + substituição atômica.
/// </summary>
public sealed class RepositorioAgendamentosProtegidos : IRepositorioAgendamentosProtegidos
{
    public const string NomeArquivoPadrao = "agendamentos-protegidos.json";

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
            if (File.Exists(_caminhoArquivo))
            {
                var json = File.ReadAllText(_caminhoArquivo);
                var carregado = JsonSerializer.Deserialize<EstadoAgendamentosProtegidos>(json, OpcoesJson);
                if (carregado is not null)
                {
                    return Normalizar(carregado);
                }
            }

            var padrao = new EstadoAgendamentosProtegidos(1, [], _relogio.AgoraUtc.ToUniversalTime());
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

    private static EstadoAgendamentosProtegidos Normalizar(EstadoAgendamentosProtegidos estado)
    {
        var validos = (estado.Agendamentos ?? [])
            .Where(a => a is not null
                && a.Id != Guid.Empty
                && !string.IsNullOrWhiteSpace(a.IdCurto)
                && Enum.IsDefined(a.Acao)
                && Enum.IsDefined(a.Estado))
            .Select(a => a with { Historico = a.Historico ?? [] })
            .ToArray();
        return estado with { Versao = 1, Agendamentos = validos };
    }

    private void SalvarSemTrava(EstadoAgendamentosProtegidos estado)
    {
        var diretorio = Path.GetDirectoryName(_caminhoArquivo);
        if (!string.IsNullOrWhiteSpace(diretorio))
        {
            FabricaAclArquivosWindows.GarantirDiretorioRestrito(diretorio);
        }

        var arquivoTemporario = $"{_caminhoArquivo}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(estado, OpcoesJson);
        File.WriteAllText(arquivoTemporario, json);
        FabricaAclArquivosWindows.AplicarAclArquivoRestrito(arquivoTemporario);
        File.Move(arquivoTemporario, _caminhoArquivo, overwrite: true);
        FabricaAclArquivosWindows.AplicarAclArquivoRestrito(_caminhoArquivo);
    }
}
