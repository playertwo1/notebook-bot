using System.IO;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Aplicativos;

public sealed record ResultadoValidacaoExecutavel(
    bool Valido,
    string? CaminhoCanonico,
    string MensagemErroPtBr);

/// <summary>
/// Validação estrita de executáveis locais autorizados por ID do catálogo (D1, D5, N5.3).
/// Exige caminho local absoluto canônico .exe correspondente ao ID, rejeitando shell,
/// argumentos livres, caminhos UNC, rede, associação de extensão e links suspeitos.
/// </summary>
public static class ValidadorExecutavelAutorizado
{
    private static readonly char[] CaracteresProibidos = ['"', '\'', '*', '?', '<', '>', '|', ';', '&', '\r', '\n', '\t'];

    public static ResultadoValidacaoExecutavel ValidarParaConfiguracao(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoExecutavel,
        IProvedorSistemaArquivosExecutavel? sistemaArquivos = null)
        => ValidarInterno(aplicativo, caminhoExecutavel, exigirArquivoExistente: true, sistemaArquivos);

    public static ResultadoValidacaoExecutavel ValidarParaExecucao(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoExecutavel,
        IProvedorSistemaArquivosExecutavel? sistemaArquivos = null)
        => ValidarInterno(aplicativo, caminhoExecutavel, exigirArquivoExistente: true, sistemaArquivos);

    public static ResultadoValidacaoExecutavel ValidarCaminhoProcessoEmExecucao(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoProcesso,
        IProvedorSistemaArquivosExecutavel? sistemaArquivos = null)
        => ValidarInterno(aplicativo, caminhoProcesso, exigirArquivoExistente: false, sistemaArquivos);

    private static ResultadoValidacaoExecutavel ValidarInterno(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoExecutavel,
        bool exigirArquivoExistente,
        IProvedorSistemaArquivosExecutavel? sistemaArquivos)
    {
        var def = CatalogoAplicativosAutorizados.ObterDefinicao(aplicativo);
        if (def is null)
        {
            return new(false, null, "Aplicativo fora da lista previamente autorizada.");
        }

        if (string.IsNullOrWhiteSpace(caminhoExecutavel))
        {
            return new(false, null, $"Caminho local de '{def.NomeExibicao}' não configurado na interface local da bandeja.");
        }

        var sintatico = ValidarFormaCanonico(def, caminhoExecutavel, sistemaArquivos ?? ProvedorSistemaArquivosReal.Instancia);
        if (!sintatico.Valido || sintatico.CaminhoCanonico is null)
        {
            return sintatico;
        }

        if (!exigirArquivoExistente)
        {
            return sintatico;
        }

        var fs = sistemaArquivos ?? ProvedorSistemaArquivosReal.Instancia;
        var canonico = sintatico.CaminhoCanonico;

        if (!fs.ArquivoExiste(canonico))
        {
            return new(false, null, $"Executável local configurado para '{def.NomeExibicao}' não foi encontrado no disco.");
        }

        if (!fs.EhArquivoRegularLocal(canonico, out var destinoFinal))
        {
            return new(false, null, $"Destino configurado para '{def.NomeExibicao}' não é um arquivo executável local válido ou possui link sem destino verificável.");
        }

        if (!string.IsNullOrWhiteSpace(destinoFinal)
            && !string.Equals(destinoFinal, canonico, StringComparison.OrdinalIgnoreCase))
        {
            var revalidado = ValidarFormaCanonico(def, destinoFinal, fs);
            if (!revalidado.Valido || revalidado.CaminhoCanonico is null || !fs.ArquivoExiste(revalidado.CaminhoCanonico))
            {
                return new(false, null, $"O destino resolvido do link de '{def.NomeExibicao}' não corresponde a um executável .exe local autorizado.");
            }

            return revalidado;
        }

        return sintatico;
    }

    private static ResultadoValidacaoExecutavel ValidarFormaCanonico(
        DefinicaoAplicativoAutorizado def,
        string caminhoBruto,
        IProvedorSistemaArquivosExecutavel fs)
    {
        var candidato = caminhoBruto.Trim();
        if (candidato.Length == 0)
        {
            return new(false, null, $"Caminho local de '{def.NomeExibicao}' vazio.");
        }

        if (candidato.Any(char.IsControl) || candidato.IndexOfAny(CaracteresProibidos) >= 0)
        {
            return new(false, null, $"Caminho de '{def.NomeExibicao}' contém caracteres ou argumentos não permitidos.");
        }

        if (candidato.StartsWith(@"\\", StringComparison.Ordinal)
            || candidato.StartsWith("//", StringComparison.Ordinal)
            || candidato.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return new(false, null, $"Caminhos UNC ou de dispositivo não são permitidos para '{def.NomeExibicao}'.");
        }

        if (Uri.TryCreate(candidato, UriKind.Absolute, out var uri) && uri.IsUnc)
        {
            return new(false, null, $"Caminhos UNC não são permitidos para '{def.NomeExibicao}'.");
        }

        // Rejeita fluxos de dados alternativos (ADS) ou múltiplos ':' como argumentos embutidos.
        if (candidato.IndexOf(':', 2) >= 0)
        {
            return new(false, null, $"Caminho inválido para '{def.NomeExibicao}' (fluxo/sintaxe não permitida).");
        }

        if (candidato.Contains('/', StringComparison.Ordinal))
        {
            return new(false, null, $"Use apenas separadores Windows locais ('\\') para '{def.NomeExibicao}'.");
        }

        var segmentos = candidato.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segmentos.Any(s => s is "." or ".."))
        {
            return new(false, null, $"Caminho relativo ou com '..' não é permitido para '{def.NomeExibicao}'.");
        }

        if (!Path.IsPathFullyQualified(candidato))
        {
            return new(false, null, $"O caminho de '{def.NomeExibicao}' deve ser absoluto completo (ex.: C:\\Pasta\\App.exe).");
        }

        string canonico;
        try
        {
            canonico = Path.GetFullPath(candidato);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new(false, null, $"Caminho inválido para '{def.NomeExibicao}': {ex.Message}");
        }

        if (canonico.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return new(false, null, $"Caminho canônico UNC não é permitido para '{def.NomeExibicao}'.");
        }

        var raiz = Path.GetPathRoot(canonico);
        if (string.IsNullOrWhiteSpace(raiz) || !fs.EhDriveLocal(raiz))
        {
            return new(false, null, $"O executável de '{def.NomeExibicao}' deve residir em unidade local (drive de rede recusado).");
        }

        if (!string.Equals(Path.GetExtension(canonico), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            return new(false, null, $"Somente executáveis locais .exe são permitidos para '{def.NomeExibicao}' (associações/scripts recusados).");
        }

        var nomeSemExtensao = Path.GetFileNameWithoutExtension(canonico);
        var correspondeId = def.NomesProcessoConhecidos.Any(n =>
            string.Equals(n, nomeSemExtensao, StringComparison.OrdinalIgnoreCase));

        if (!correspondeId)
        {
            return new(false, null,
                $"O executável '{Path.GetFileName(canonico)}' não corresponde ao aplicativo autorizado '{def.NomeExibicao}'.");
        }

        return new(true, canonico, string.Empty);
    }
}

public interface IProvedorSistemaArquivosExecutavel
{
    bool ArquivoExiste(string caminhoCanonico);
    bool EhArquivoRegularLocal(string caminhoCanonico, out string? destinoResolvido);
    bool EhDriveLocal(string raizDrive);
}

internal sealed class ProvedorSistemaArquivosReal : IProvedorSistemaArquivosExecutavel
{
    public static readonly ProvedorSistemaArquivosReal Instancia = new();

    public bool ArquivoExiste(string caminhoCanonico) => File.Exists(caminhoCanonico);

    public bool EhArquivoRegularLocal(string caminhoCanonico, out string? destinoResolvido)
    {
        destinoResolvido = null;
        try
        {
            var attrs = File.GetAttributes(caminhoCanonico);
            if ((attrs & FileAttributes.Directory) != 0)
            {
                return false;
            }

            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                var target = File.ResolveLinkTarget(caminhoCanonico, returnFinalTarget: true);
                if (target is null)
                {
                    return false;
                }

                destinoResolvido = target.FullName;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool EhDriveLocal(string raizDrive)
    {
        try
        {
            var info = new DriveInfo(raizDrive);
            return info.DriveType is DriveType.Fixed or DriveType.Removable;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Configurador exclusivamente local de caminhos .exe autorizados por aplicativo (isolado de IPC e Telegram).
/// </summary>
public sealed class ConfiguradorCaminhosExecutaveisLocais
{
    private readonly IRepositorioEstadoAplicativos _repositorio;
    private readonly IRelogio _relogio;
    private readonly IProvedorSistemaArquivosExecutavel? _sistemaArquivos;
    private readonly object _trava = new();

    public ConfiguradorCaminhosExecutaveisLocais(
        IRepositorioEstadoAplicativos repositorio,
        IRelogio relogio,
        IProvedorSistemaArquivosExecutavel? sistemaArquivos = null)
    {
        _repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _sistemaArquivos = sistemaArquivos;
    }

    public string? ObterCaminhoConfigurado(AplicativoSessaoAutorizado aplicativo)
    {
        lock (_trava)
        {
            var estado = _repositorio.CarregarSeExistir();
            return estado?.Aplicativos.FirstOrDefault(a => a.Aplicativo == aplicativo)?.CaminhoExecutavelLocal;
        }
    }

    public IReadOnlyDictionary<AplicativoSessaoAutorizado, string?> ObterMapaCaminhosConfigurados()
    {
        lock (_trava)
        {
            var estado = _repositorio.CarregarSeExistir();
            if (estado is null)
            {
                return new Dictionary<AplicativoSessaoAutorizado, string?>();
            }

            return estado.Aplicativos.ToDictionary(a => a.Aplicativo, a => a.CaminhoExecutavelLocal);
        }
    }

    public ResultadoOperacaoAplicativo ConfigurarCaminhoExecutavelLocal(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoExecutavel)
    {
        if (aplicativo == AplicativoSessaoAutorizado.Nenhum || !Enum.IsDefined(aplicativo))
        {
            return ResultadoOperacaoAplicativo.Falha("Aplicativo fora da lista previamente autorizada.", bloqueadoPorSeguranca: true);
        }

        string? caminhoFinal = null;
        if (!string.IsNullOrWhiteSpace(caminhoExecutavel))
        {
            var validacao = ValidadorExecutavelAutorizado.ValidarParaConfiguracao(
                aplicativo,
                caminhoExecutavel,
                _sistemaArquivos);
            if (!validacao.Valido || validacao.CaminhoCanonico is null)
            {
                return ResultadoOperacaoAplicativo.Falha(validacao.MensagemErroPtBr, bloqueadoPorSeguranca: true);
            }

            caminhoFinal = validacao.CaminhoCanonico;
        }

        lock (_trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var atualizados = estado.Aplicativos
                .Select(a => a.Aplicativo == aplicativo
                    ? a with { CaminhoExecutavelLocal = caminhoFinal }
                    : a)
                .ToArray();

            _repositorio.Salvar(estado with
            {
                Aplicativos = atualizados,
                AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
            });
        }

        var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(aplicativo);
        return ResultadoOperacaoAplicativo.Ok(
            caminhoFinal is null
                ? $"Caminho local removido para '{nome}'."
                : $"Caminho local .exe autorizado salvo para '{nome}': {caminhoFinal}",
            [aplicativo]);
    }
}
