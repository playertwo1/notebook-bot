using PdfSharp;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace NotebookBot.Core.Historico;

/// <summary>
/// PDF local do relatório (N7.6, D8): título, período, indicadores com origem, gráficos PNG e eventos.
/// Gerado só com PDFsharp; nenhum serviço externo.
/// </summary>
public sealed class ExportadorPdf
{
    private const double Margem = 40;
    private const double AlturaGraficoPontos = 240;
    private const double LarguraGraficoPontos = 480;
    private const double EspacoLinha = 14;

    private static XFont FonteTitulo => new("Arial", 16, XFontStyleEx.Bold);
    private static XFont FonteSecao => new("Arial", 12, XFontStyleEx.Bold);
    private static XFont FonteTexto => new("Arial", 9, XFontStyleEx.Regular);

    public byte[] Exportar(RelatorioPeriodo relatorio, TimeZoneInfo fusoLocal, RenderizadorGraficos renderizador)
    {
        ArgumentNullException.ThrowIfNull(relatorio);
        ArgumentNullException.ThrowIfNull(fusoLocal);
        ArgumentNullException.ThrowIfNull(renderizador);
        // Falha clara antes de montar o documento se o sistema não tiver nenhuma fonte TrueType.
        if (ResolvedorFontesPdf.EscolherArquivo(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), negrito: false) is null)
        {
            throw new FontesPdfIndisponiveisException();
        }

        ResolvedorFontesPdf.Garantir();

        using var documento = new PdfDocument();
        documento.Info.Title = relatorio.TituloPtBr;
        documento.Info.Creator = "Notebook Bot";

        using var cursor = new CursorPagina(documento);

        cursor.EscreverLinha(relatorio.TituloPtBr, FonteTitulo, 22);
        cursor.EscreverLinha(
            $"Período: {FormatarLocal(relatorio.InicioUtc, fusoLocal)} a {FormatarLocal(relatorio.FimUtc, fusoLocal)} (horário local)",
            FonteTexto,
            EspacoLinha * 1.5);

        cursor.EscreverLinha("Indicadores", FonteSecao, 18);
        foreach (var indicador in relatorio.Indicadores)
        {
            cursor.EscreverLinha(TextoIndicador(indicador), FonteTexto, EspacoLinha);
        }

        cursor.EscreverLinha("Gráficos", FonteSecao, 22);
        var graficosEscritos = 0;
        foreach (var serie in relatorio.Series.Where(s => s.Pontos.Any(p => p.Valor.HasValue && p.Origem != OrigemValor.Indisponivel)))
        {
            var png = renderizador.RenderizarPng(serie, fusoLocal);
            cursor.EscreverImagem(png, LarguraGraficoPontos, AlturaGraficoPontos);
            graficosEscritos++;
        }

        if (graficosEscritos == 0)
        {
            cursor.EscreverLinha("Sem dados suficientes no período para gerar gráficos.", FonteTexto, EspacoLinha);
        }

        cursor.EscreverLinha($"Eventos ({relatorio.Eventos.Count})", FonteSecao, 22);
        if (relatorio.Eventos.Count == 0)
        {
            cursor.EscreverLinha("Nenhum evento registrado no período.", FonteTexto, EspacoLinha);
        }

        foreach (var evento in relatorio.Eventos)
        {
            cursor.EscreverLinha(
                $"{FormatarLocal(evento.InstanteUtc, fusoLocal)} - {evento.Categoria}: {evento.DescricaoPtBr}",
                FonteTexto,
                EspacoLinha);
        }

        // Fecha o XGraphics da última página antes de salvar, para o conteúdo ser gravado no PDF.
        cursor.Dispose();
        using var memoria = new MemoryStream();
        documento.Save(memoria, closeStream: false);
        return memoria.ToArray();
    }

    internal static string TextoIndicador(IndicadorHistorico indicador)
    {
        if (!indicador.Valor.HasValue)
        {
            var observacao = string.IsNullOrWhiteSpace(indicador.ObservacaoPtBr)
                ? "sem dado no período"
                : indicador.ObservacaoPtBr;
            return $"{indicador.NomePtBr}: indisponível ({observacao})";
        }

        var valor = RenderizadorGraficos.FormatarNumero(indicador.Valor.Value);
        return $"{indicador.NomePtBr}: {valor} {indicador.Unidade} [{RenderizadorGraficos.RotuloOrigem(indicador.Origem)}]";
    }

    private static string FormatarLocal(DateTimeOffset instanteUtc, TimeZoneInfo fusoLocal)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(instanteUtc.UtcDateTime, fusoLocal);
        return local.ToString("dd/MM/yyyy HH:mm", System.Globalization.CultureInfo.GetCultureInfo("pt-BR"));
    }

    /// <summary>Controla a posição vertical e cria páginas A4 novas quando o conteúdo não cabe.</summary>
    private sealed class CursorPagina : IDisposable
    {
        private readonly PdfDocument _documento;
        private PdfPage _pagina;
        private XGraphics _gfx;
        private double _y;

        public CursorPagina(PdfDocument documento)
        {
            _documento = documento;
            _pagina = NovaPagina();
            _gfx = XGraphics.FromPdfPage(_pagina);
            _y = Margem;
        }

        public void EscreverLinha(string texto, XFont fonte, double avanco)
        {
            GarantirEspaco(avanco);
            var largura = _pagina.Width.Point - (2 * Margem);
            var trecho = texto.Length > 140 ? texto[..137] + "..." : texto;
            _gfx.DrawString(trecho, fonte, XBrushes.Black, new XRect(Margem, _y, largura, avanco), XStringFormats.TopLeft);
            _y += avanco;
        }

        public void EscreverImagem(byte[] png, double largura, double altura)
        {
            GarantirEspaco(altura + 12);
            using var fluxo = new MemoryStream(png);
            using var imagem = XImage.FromStream(fluxo);
            _gfx.DrawImage(imagem, Margem, _y, largura, altura);
            _y += altura + 12;
        }

        public void Dispose() => _gfx.Dispose();

        private void GarantirEspaco(double necessario)
        {
            if (_y + necessario <= _pagina.Height.Point - Margem)
            {
                return;
            }

            _gfx.Dispose();
            _pagina = NovaPagina();
            _gfx = XGraphics.FromPdfPage(_pagina);
            _y = Margem;
        }

        private PdfPage NovaPagina()
        {
            var pagina = _documento.AddPage();
            pagina.Size = PageSize.A4;
            return pagina;
        }
    }
}
