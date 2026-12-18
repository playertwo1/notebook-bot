using PdfSharp.Fonts;

namespace NotebookBot.Core.Historico;

/// <summary>
/// Resolvedor de fontes do PDFsharp para o PDF do relatório (N7.6). Usa Arial da pasta de fontes do Windows; se faltar,
/// cai para Segoe UI e depois para qualquer .ttf disponível nessa pasta. Sem pacote adicional e sem rede.
/// Sem nenhuma fonte, lança <see cref="FontesPdfIndisponiveisException"/> com mensagem clara.
/// </summary>
public sealed class ResolvedorFontesPdf : IFontResolver
{
    private const string FaceRegular = "arial-regular";
    private const string FaceNegrito = "arial-bold";

    private static readonly string[] CandidatasRegular = ["arial.ttf", "segoeui.ttf", "DejaVuSans.ttf", "LiberationSans-Regular.ttf", "FreeSans.ttf"];
    private static readonly string[] CandidatasNegrito = ["arialbd.ttf", "segoeuib.ttf", "segoeui.ttf", "DejaVuSans-Bold.ttf", "LiberationSans-Bold.ttf", "FreeSansBold.ttf"];
    private static readonly string[] PastasFontesUnix = ["/usr/share/fonts", "/usr/local/share/fonts", "/System/Library/Fonts", "/Library/Fonts"];
    private static readonly object TravaGlobal = new();

    /// <summary>Registra o resolvedor global uma única vez, mesmo com exportações simultâneas.</summary>
    public static void Garantir()
    {
        lock (TravaGlobal)
        {
            if (GlobalFontSettings.FontResolver is null)
            {
                GlobalFontSettings.FontResolver = new ResolvedorFontesPdf();
            }
        }
    }

    /// <summary>
    /// Escolhe o arquivo de fonte em <paramref name="pastaFontes"/>: Arial (ou Segoe UI como fallback) e, por último,
    /// o primeiro .ttf da pasta em ordem alfabética. Devolve null quando a pasta não tem nenhuma fonte.
    /// </summary>
    public static string? EscolherArquivo(string pastaFontes, bool negrito)
    {
        if (string.IsNullOrWhiteSpace(pastaFontes) || !Directory.Exists(pastaFontes))
        {
            return null;
        }

        foreach (var nome in negrito ? CandidatasNegrito : CandidatasRegular)
        {
            var caminho = Path.Combine(pastaFontes, nome);
            if (File.Exists(caminho))
            {
                return caminho;
            }
        }

        return Directory.EnumerateFiles(pastaFontes, "*.ttf", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    internal static string? EscolherArquivoSistema(bool negrito)
    {
        var pastaSistema = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        var caminho = EscolherArquivo(pastaSistema, negrito);
        if (caminho is not null || OperatingSystem.IsWindows())
        {
            return caminho;
        }

        var candidatas = negrito ? CandidatasNegrito : CandidatasRegular;
        foreach (var pastaUnix in PastasFontesUnix)
        {
            if (!Directory.Exists(pastaUnix))
            {
                continue;
            }

            var arquivos = Directory.EnumerateFiles(pastaUnix, "*.ttf", SearchOption.AllDirectories)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (arquivos.Length == 0)
            {
                continue;
            }

            foreach (var nome in candidatas)
            {
                var correspondencia = arquivos.FirstOrDefault(
                    f => string.Equals(Path.GetFileName(f), nome, StringComparison.OrdinalIgnoreCase));
                if (correspondencia is not null)
                {
                    return correspondencia;
                }
            }

            return arquivos[0];
        }

        return null;
    }

    public FontResolverInfo? ResolveTypeface(string familyName, bool isBold, bool isItalic)
    {
        return new FontResolverInfo(isBold ? FaceNegrito : FaceRegular);
    }

    public byte[]? GetFont(string faceName)
    {
        var caminho = EscolherArquivoSistema(faceName == FaceNegrito);
        if (caminho is null)
        {
            throw new FontesPdfIndisponiveisException();
        }

        return File.ReadAllBytes(caminho);
    }
}

/// <summary>Nenhuma fonte TrueType disponível na pasta de fontes: o PDF não pode ser gerado.</summary>
public sealed class FontesPdfIndisponiveisException : InvalidOperationException
{
    public const string MensagemPtBr = "Não foi possível gerar o PDF: nenhuma fonte TrueType foi encontrada na pasta de fontes do Windows. Use /exportar csv.";

    public FontesPdfIndisponiveisException()
        : base(MensagemPtBr)
    {
    }
}
