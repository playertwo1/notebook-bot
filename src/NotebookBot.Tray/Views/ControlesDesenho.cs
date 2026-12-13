using System.Windows;
using System.Windows.Media;

namespace NotebookBot.Tray.Views;

/// <summary>
/// Gráfico de linha leve, desenhado com Path/StreamGeometry (sem pacote). Valor nulo é lacuna na linha,
/// nunca zero.
/// </summary>
public sealed class ControleGrafico : FrameworkElement
{
    public static readonly DependencyProperty ValoresProperty = DependencyProperty.Register(
        nameof(Valores),
        typeof(IReadOnlyList<double?>),
        typeof(ControleGrafico),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CorProperty = DependencyProperty.Register(
        nameof(Cor),
        typeof(Brush),
        typeof(ControleGrafico),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximoProperty = DependencyProperty.Register(
        nameof(Maximo),
        typeof(double?),
        typeof(ControleGrafico),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<double?>? Valores
    {
        get => (IReadOnlyList<double?>?)GetValue(ValoresProperty);
        set => SetValue(ValoresProperty, value);
    }

    public Brush? Cor
    {
        get => (Brush?)GetValue(CorProperty);
        set => SetValue(CorProperty, value);
    }

    /// <summary>Teto fixo da escala (ex.: 100 para percentuais). Sem valor, a escala acompanha os dados.</summary>
    public double? Maximo
    {
        get => (double?)GetValue(MaximoProperty);
        set => SetValue(MaximoProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var valores = Valores;
        var cor = Cor;
        var largura = ActualWidth;
        var altura = ActualHeight;
        if (valores is null || valores.Count < 2 || cor is null || largura <= 0 || altura <= 0)
        {
            return;
        }

        var validos = valores.Where(v => v is not null).Select(v => v!.Value).ToList();
        if (validos.Count == 0)
        {
            return;
        }

        var minimo = Maximo is null ? validos.Min() : 0;
        var maximo = Maximo ?? validos.Max();
        if (maximo <= minimo)
        {
            maximo = minimo + 1;
        }

        var passo = largura / (valores.Count - 1);
        var geometria = new StreamGeometry();
        using (var contexto = geometria.Open())
        {
            var iniciado = false;
            for (var i = 0; i < valores.Count; i++)
            {
                var valor = valores[i];
                if (valor is null)
                {
                    iniciado = false;
                    continue;
                }

                var y = altura - ((valor.Value - minimo) / (maximo - minimo)) * altura;
                var ponto = new Point(i * passo, y);
                if (iniciado)
                {
                    contexto.LineTo(ponto, isStroked: true, isSmoothJoin: false);
                }
                else
                {
                    contexto.BeginFigure(ponto, isFilled: false, isClosed: false);
                    iniciado = true;
                }
            }
        }

        geometria.Freeze();
        var caneta = new Pen(cor, 2)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        caneta.Freeze();
        dc.DrawGeometry(null, caneta, geometria);
    }
}

/// <summary>Barra de progresso com cantos arredondados, usada no painel compacto.</summary>
public sealed class ControleBarraProgresso : FrameworkElement
{
    public static readonly DependencyProperty FracaoProperty = DependencyProperty.Register(
        nameof(Fracao),
        typeof(double),
        typeof(ControleBarraProgresso),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CorProperty = DependencyProperty.Register(
        nameof(Cor),
        typeof(Brush),
        typeof(ControleBarraProgresso),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrilhaProperty = DependencyProperty.Register(
        nameof(Trilha),
        typeof(Brush),
        typeof(ControleBarraProgresso),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Fracao
    {
        get => (double)GetValue(FracaoProperty);
        set => SetValue(FracaoProperty, value);
    }

    public Brush? Cor
    {
        get => (Brush?)GetValue(CorProperty);
        set => SetValue(CorProperty, value);
    }

    public Brush? Trilha
    {
        get => (Brush?)GetValue(TrilhaProperty);
        set => SetValue(TrilhaProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var largura = ActualWidth;
        var altura = ActualHeight;
        if (largura <= 0 || altura <= 0)
        {
            return;
        }

        var raio = altura / 2;
        if (Trilha is { } trilha)
        {
            dc.DrawRoundedRectangle(trilha, null, new Rect(0, 0, largura, altura), raio, raio);
        }

        var fracao = Math.Clamp(Fracao, 0, 1);
        if (fracao > 0 && Cor is { } cor)
        {
            dc.DrawRoundedRectangle(cor, null, new Rect(0, 0, largura * fracao, altura), raio, raio);
        }
    }
}
