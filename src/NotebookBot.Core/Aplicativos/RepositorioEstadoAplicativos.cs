using System.Text.Json;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;

namespace NotebookBot.Core.Aplicativos;

/// <summary>
/// Persistência local atômica com ACL restrita para catálogo de aplicativos autorizados,
/// favoritos, grupos, política de inicialização/restauração e agendamentos individuais (N5.2, D5).
/// </summary>
public sealed class RepositorioEstadoAplicativos : IRepositorioEstadoAplicativos
{
    public const string NomeArquivoPadrao = "estado-aplicativos.json";

    private static readonly JsonSerializerOptions OpcoesJson = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _caminhoArquivo;
    private readonly IRelogio _relogio;
    private readonly object _trava = new();

    public RepositorioEstadoAplicativos(string diretorioDados, IRelogio? relogio = null)
    {
        if (string.IsNullOrWhiteSpace(diretorioDados))
        {
            throw new ArgumentException("O diretório de dados não pode ser vazio.", nameof(diretorioDados));
        }

        _caminhoArquivo = Path.Combine(diretorioDados, NomeArquivoPadrao);
        _relogio = relogio ?? new RelogioSistema();
    }

    public string CaminhoArquivo => _caminhoArquivo;

    public EstadoCatalogoAplicativos? CarregarSeExistir()
    {
        lock (_trava)
        {
            if (!File.Exists(_caminhoArquivo))
            {
                return null;
            }

            var json = File.ReadAllText(_caminhoArquivo);
            var carregado = JsonSerializer.Deserialize<EstadoCatalogoAplicativos>(json, OpcoesJson);
            return carregado is null ? null : Normalizar(carregado);
        }
    }

    public EstadoCatalogoAplicativos CarregarOuCriarPadrao()
    {
        lock (_trava)
        {
            if (File.Exists(_caminhoArquivo))
            {
                var json = File.ReadAllText(_caminhoArquivo);
                var carregado = JsonSerializer.Deserialize<EstadoCatalogoAplicativos>(json, OpcoesJson);
                if (carregado is not null)
                {
                    return Normalizar(carregado);
                }
            }

            var padrao = CriarPadrao();
            SalvarSemTrava(padrao);
            return padrao;
        }
    }

    public void Salvar(EstadoCatalogoAplicativos estado)
    {
        ArgumentNullException.ThrowIfNull(estado);
        lock (_trava)
        {
            SalvarSemTrava(Normalizar(estado));
        }
    }

    private EstadoCatalogoAplicativos CriarPadrao()
    {
        var apps = CatalogoAplicativosAutorizados.Todos
            .Select(d => new ConfiguracaoAplicativoAutorizado(
                Aplicativo: d.Id,
                CaminhoExecutavelLocal: null,
                Favorito: false,
                IniciarComWindows: false,
                MonitorarRecuperacao: false,
                ExigirConfirmacaoFechamento: true,
                RestaurarAposReinicio: false))
            .ToArray();

        return new EstadoCatalogoAplicativos(
            Versao: 1,
            Aplicativos: apps,
            Grupos: [],
            GrupoRestauracaoPosReinicio: null,
            Agendamentos: [],
            RestauracaoPosReinicioPendente: false,
            FechamentosVoluntariosRecentes: [],
            AtualizadoEmUtc: _relogio.AgoraUtc.ToUniversalTime(),
            UltimoBootRestauradoUtc: null,
            MarcasFechamentoVoluntario: [],
            RegistrosRecuperacao: []);
    }

    private EstadoCatalogoAplicativos Normalizar(EstadoCatalogoAplicativos estado)
    {
        var mapaApps = new Dictionary<AplicativoSessaoAutorizado, ConfiguracaoAplicativoAutorizado>();
        foreach (var item in estado.Aplicativos ?? [])
        {
            if (item.Aplicativo != AplicativoSessaoAutorizado.Nenhum && Enum.IsDefined(item.Aplicativo))
            {
                mapaApps[item.Aplicativo] = item;
            }
        }

        foreach (var def in CatalogoAplicativosAutorizados.Todos)
        {
            if (!mapaApps.ContainsKey(def.Id))
            {
                mapaApps[def.Id] = new ConfiguracaoAplicativoAutorizado(def.Id);
            }
        }

        var appsOrdenados = CatalogoAplicativosAutorizados.Todos
            .Select(d => mapaApps[d.Id])
            .ToArray();

        var grupos = (estado.Grupos ?? [])
            .Where(g => !string.IsNullOrWhiteSpace(g.Nome))
            .Select(g => g with
            {
                Nome = g.Nome.Trim().ToLowerInvariant(),
                Aplicativos = (g.Aplicativos ?? [])
                    .Where(a => a != AplicativoSessaoAutorizado.Nenhum && Enum.IsDefined(a))
                    .Distinct()
                    .ToArray()
            })
            .ToArray();

        var agendamentos = (estado.Agendamentos ?? [])
            .Where(a => a.Id != Guid.Empty && a.Aplicativo != AplicativoSessaoAutorizado.Nenhum && Enum.IsDefined(a.Aplicativo))
            .ToArray();

        var fechamentos = (estado.FechamentosVoluntariosRecentes ?? [])
            .Where(a => a != AplicativoSessaoAutorizado.Nenhum && Enum.IsDefined(a))
            .Distinct()
            .ToArray();

        var marcas = (estado.MarcasFechamentoVoluntario ?? [])
            .Where(m => m is not null && fechamentos.Contains(m.Aplicativo))
            .GroupBy(m => m.Aplicativo)
            .Select(g => g.OrderByDescending(m => m.SolicitadoEmUtc).First())
            .ToArray();

        var recuperacoes = (estado.RegistrosRecuperacao ?? [])
            .Where(r => r is not null && r.Aplicativo != AplicativoSessaoAutorizado.Nenhum && Enum.IsDefined(r.Aplicativo))
            .GroupBy(r => r.Aplicativo)
            .Select(g => g.OrderByDescending(r => r.UltimaTentativaUtc).First())
            .ToArray();

        return estado with
        {
            Versao = 1,
            MarcasFechamentoVoluntario = marcas,
            RegistrosRecuperacao = recuperacoes,
            Aplicativos = appsOrdenados,
            Grupos = grupos,
            GrupoRestauracaoPosReinicio = string.IsNullOrWhiteSpace(estado.GrupoRestauracaoPosReinicio)
                ? null
                : estado.GrupoRestauracaoPosReinicio.Trim().ToLowerInvariant(),
            Agendamentos = agendamentos,
            FechamentosVoluntariosRecentes = fechamentos
        };
    }

    private void SalvarSemTrava(EstadoCatalogoAplicativos estado)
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
