using System.Drawing;
using System.Drawing.Drawing2D;
using NotebookBot.Core.Painel;

namespace NotebookBot.Tray.Painel;

/// <summary>
/// Desenha em código o ícone da bandeja: símbolo de pulso sobre fundo escuro e um ponto colorido no canto
/// inferior direito conforme o estado (prancha 05).
/// </summary>
public static class IconeBandejaDesenhador
{
    private static readonly Color FundoIcone = Color.FromArgb(0x13, 0x1D, 0x20);
    private static readonly Color TracoIcone = Color.FromArgb(0xED, 0xF5, 0xF3);

    /// <summary>Cria o ícone do estado. Quem chama guarda a instância: o handle nativo fica vivo enquanto ela existir.</summary>
    public static Icon Criar(EstadoIconeBandeja estado)
    {
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using (var caminho = RetanguloArredondado(new RectangleF(1, 1, 30, 30), 8))
            using (var fundo = new SolidBrush(FundoIcone))
            {
                g.FillPath(fundo, caminho);
            }

            using (var caneta = new Pen(TracoIcone, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                g.DrawLines(caneta, new[]
                {
                    new PointF(5, 17), new PointF(10, 17), new PointF(13, 9),
                    new PointF(17, 23), new PointF(20, 17), new PointF(27, 17)
                });
            }

            var corPonto = ColorTranslator.FromHtml(ApresentacaoIconeBandeja.CorHex(estado));
            using (var pincelPonto = new SolidBrush(corPonto))
            using (var anelPonto = new Pen(FundoIcone, 1.5f))
            {
                g.FillEllipse(pincelPonto, 20, 20, 10, 10);
                g.DrawEllipse(anelPonto, 20, 20, 10, 10);
            }
        }

        return Icon.FromHandle(bitmap.GetHicon());
    }

    private static GraphicsPath RetanguloArredondado(RectangleF retangulo, float raio)
    {
        var caminho = new GraphicsPath();
        var diametro = raio * 2;
        caminho.AddArc(retangulo.X, retangulo.Y, diametro, diametro, 180, 90);
        caminho.AddArc(retangulo.Right - diametro, retangulo.Y, diametro, diametro, 270, 90);
        caminho.AddArc(retangulo.Right - diametro, retangulo.Bottom - diametro, diametro, diametro, 0, 90);
        caminho.AddArc(retangulo.X, retangulo.Bottom - diametro, diametro, diametro, 90, 90);
        caminho.CloseFigure();
        return caminho;
    }
}
