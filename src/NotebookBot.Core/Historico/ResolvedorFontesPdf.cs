using PdfSharp.Fonts;

namespace NotebookBot.Core.Historico;

/// <summary>
/// Resolvedor de fontes do PDFsharp para o PDF do relatório (N7.6): usa Arial da pasta de fontes do Windows,
/// sem pacote adicional e sem rede. Falha de fonte gera exceção tratada pelo comando, sem vazar detalhes ao chat.
/// </summary>
internal sealed class ResolvedorFontesPdf : IFontResolver
{
    private const string FaceRegular = "arial-regular";
    private const string FaceNegrito = "arial-bold";

    public static void Garantir()
    {
        if (GlobalFontSettings.FontResolver is null)
        {
            GlobalFontSettings.FontResolver = new ResolvedorFontesPdf();
        }
    }

    public FontResolverInfo? ResolveTypeface(string familyName, bool isBold, bool isItalic)
    {
        return new FontResolverInfo(isBold ? FaceNegrito : FaceRegular);
    }

    public byte[]? GetFont(string faceName)
    {
        var nomeArquivo = faceName == FaceNegrito ? "arialbd.ttf" : "arial.ttf";
        var caminho = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), nomeArquivo);
        return File.Exists(caminho) ? File.ReadAllBytes(caminho) : null;
    }
}
