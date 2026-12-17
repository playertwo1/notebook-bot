using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;

namespace NotebookBot.Tray.Temas;

/// <summary>Temas visuais do painel (decisões N8.1, tabela de tokens).</summary>
public enum TemaAplicativo
{
    Escuro = 1,
    Claro = 2,
    Amoled = 3
}

/// <summary>Cor de destaque escolhida numa lista fechada (decisões N8.1).</summary>
public enum AcentoDestaque
{
    Verde = 1,
    Azul = 2,
    Roxo = 3,
    Ambar = 4
}

public sealed record PreferenciasTema(TemaAplicativo Tema, AcentoDestaque Acento)
{
    public static PreferenciasTema Padrao { get; } = new(TemaAplicativo.Escuro, AcentoDestaque.Verde);
}

/// <summary>
/// Aplica os dicionários de tema (Escuro, Claro, AMOLED) e a cor de destaque, e persiste a escolha em
/// bandeja.json. Não lê nem grava arquivos do serviço. O caminho e o destino são injetáveis para testes.
/// </summary>
public sealed class GerenciadorTemas
{
    public const string MarcadorTema = "MarcadorTemaNotebookBot";
    private const string NomeArquivo = "bandeja.json";

    private static readonly Dictionary<(TemaAplicativo, AcentoDestaque), (string Destaque, string DestaqueTexto, string FundoDestaque)> Acentos = new()
    {
        [(TemaAplicativo.Escuro, AcentoDestaque.Verde)] = ("#3EE4A8", "#3EE4A8", "#113328"),
        [(TemaAplicativo.Escuro, AcentoDestaque.Azul)] = ("#58A6FF", "#58A6FF", "#0F2A47"),
        [(TemaAplicativo.Escuro, AcentoDestaque.Roxo)] = ("#9B8AFF", "#9B8AFF", "#221E49"),
        [(TemaAplicativo.Escuro, AcentoDestaque.Ambar)] = ("#F5B851", "#F5B851", "#3A2B12"),
        [(TemaAplicativo.Claro, AcentoDestaque.Verde)] = ("#12A36F", "#0B7A52", "#DCF4EA"),
        [(TemaAplicativo.Claro, AcentoDestaque.Azul)] = ("#2B74DA", "#1D5BB8", "#DCE8FA"),
        [(TemaAplicativo.Claro, AcentoDestaque.Roxo)] = ("#6D5AE6", "#543FD1", "#E7E3FC"),
        [(TemaAplicativo.Claro, AcentoDestaque.Ambar)] = ("#C97A12", "#8F5C0C", "#FBEBD3"),
        [(TemaAplicativo.Amoled, AcentoDestaque.Verde)] = ("#45EBA9", "#45EBA9", "#0E2D23"),
        [(TemaAplicativo.Amoled, AcentoDestaque.Azul)] = ("#64B0FF", "#64B0FF", "#0B2034"),
        [(TemaAplicativo.Amoled, AcentoDestaque.Roxo)] = ("#A796FF", "#A796FF", "#1A1636"),
        [(TemaAplicativo.Amoled, AcentoDestaque.Ambar)] = ("#F7BE59", "#F7BE59", "#32250F"),
    };

    private readonly string _caminhoArquivo;
    private readonly IList<ResourceDictionary>? _destinoPadrao;

    public GerenciadorTemas(string caminhoArquivo, IList<ResourceDictionary>? destinoPadrao = null)
    {
        _caminhoArquivo = string.IsNullOrWhiteSpace(caminhoArquivo)
            ? throw new ArgumentException("Caminho do bandeja.json não pode ser vazio.", nameof(caminhoArquivo))
            : caminhoArquivo;
        _destinoPadrao = destinoPadrao;
    }

    public string CaminhoArquivo => _caminhoArquivo;

    /// <summary>%LOCALAPPDATA%\NotebookBot\bandeja.json.</summary>
    public static string CaminhoPadrao => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NotebookBot",
        NomeArquivo);

    public static IReadOnlyList<AcentoDestaque> AcentosDisponiveis { get; } =
        [AcentoDestaque.Verde, AcentoDestaque.Azul, AcentoDestaque.Roxo, AcentoDestaque.Ambar];

    public PreferenciasTema Carregar()
    {
        if (!File.Exists(_caminhoArquivo))
        {
            return PreferenciasTema.Padrao;
        }

        try
        {
            var dados = JsonSerializer.Deserialize<DadosBandeja>(File.ReadAllText(_caminhoArquivo));
            if (dados is null
                || !Enum.TryParse<TemaAplicativo>(dados.Tema, ignoreCase: true, out var tema)
                || !Enum.TryParse<AcentoDestaque>(dados.Destaque, ignoreCase: true, out var acento))
            {
                return PreferenciasTema.Padrao;
            }

            return new PreferenciasTema(tema, acento);
        }
        catch (JsonException)
        {
            return PreferenciasTema.Padrao;
        }
        catch (IOException)
        {
            return PreferenciasTema.Padrao;
        }
    }

    public void Salvar(PreferenciasTema preferencias)
    {
        ArgumentNullException.ThrowIfNull(preferencias);
        var pasta = Path.GetDirectoryName(_caminhoArquivo);
        if (!string.IsNullOrEmpty(pasta))
        {
            Directory.CreateDirectory(pasta);
        }

        var dados = new DadosBandeja(preferencias.Tema.ToString(), preferencias.Acento.ToString());
        File.WriteAllText(_caminhoArquivo, JsonSerializer.Serialize(dados));
    }

    /// <summary>Salva a escolha e aplica no destino padrão (Application.Resources no aplicativo), quando configurado.</summary>
    public void DefinirPreferencias(PreferenciasTema preferencias)
    {
        Salvar(preferencias);
        if (_destinoPadrao is not null)
        {
            Aplicar(_destinoPadrao, preferencias);
        }
    }

    /// <summary>
    /// Substitui o tema anterior no destino pelo novo (dicionário do tema e sobreposição do destaque).
    /// Não grava nada em disco.
    /// </summary>
    public static void Aplicar(IList<ResourceDictionary> destino, PreferenciasTema preferencias)
    {
        ArgumentNullException.ThrowIfNull(destino);
        ArgumentNullException.ThrowIfNull(preferencias);

        for (var i = destino.Count - 1; i >= 0; i--)
        {
            if (destino[i].Contains(MarcadorTema))
            {
                destino.RemoveAt(i);
            }
        }

        destino.Add(CriarDicionario(preferencias.Tema));
        destino.Add(CriarDicionarioDestaque(preferencias.Tema, preferencias.Acento));
    }

    public static Uri UriDicionario(TemaAplicativo tema) =>
        new($"pack://application:,,,/NotebookBot.Tray;component/Themes/{tema}.xaml", UriKind.Absolute);

    public static ResourceDictionary CriarDicionario(TemaAplicativo tema) =>
        new() { Source = UriDicionario(tema) };

    public static ResourceDictionary CriarDicionarioDestaque(TemaAplicativo tema, AcentoDestaque acento)
    {
        var cores = Acentos[(tema, acento)];
        return new ResourceDictionary
        {
            [MarcadorTema] = tema.ToString(),
            ["PincelDestaque"] = Pincel(cores.Destaque),
            ["PincelDestaqueTexto"] = Pincel(cores.DestaqueTexto),
            ["PincelFundoDestaque"] = Pincel(cores.FundoDestaque),
        };
    }

    /// <summary>Cor de destaque para (tema, acento), em hexadecimal, para testes de contraste.</summary>
    public static (string Destaque, string DestaqueTexto, string FundoDestaque) CoresDestaque(TemaAplicativo tema, AcentoDestaque acento) =>
        Acentos[(tema, acento)];

    private static SolidColorBrush Pincel(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    internal sealed record DadosBandeja(string? Tema, string? Destaque);
}
