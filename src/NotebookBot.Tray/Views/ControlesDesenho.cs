using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using NotebookBot.Tray.Painel;

namespace NotebookBot.Tray.Views;

/// <summary>
/// Gráfico de área com linha, desenhado em código (sem pacote). Valor nulo é lacuna: a área e a linha param ali,
/// nunca viram zero. Com <see cref="MostrarEixos"/>, desenha 3 marcas no eixo Y (mín, meio e máx, com unidade) e
/// 3 horários no eixo X (início, meio e fim, em hora local). Sem eixos, funciona como minigráfico de cartão.
/// </summary>
public sealed class ControleGrafico : FrameworkElement
{
    private const double MargemEsquerdaEixos = 46;
    private const double MargemDireitaEixos = 8;
    private const double MargemSuperiorEixos = 8;
    private const double MargemInferiorEixos = 22;
    private const double MargemMinigrafico = 2;
    private const double OpacidadeArea = 0.22;
    private const double TamanhoFonte = 11;

    private static readonly double[] PassosEscala = [1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10];

    private static readonly Typeface Fonte = new(
        new FontFamily("Segoe UI Variable, Segoe UI"),
        FontStyles.Normal,
        FontWeights.Normal,
        FontStretches.Normal);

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

    public static readonly DependencyProperty UnidadeProperty = DependencyProperty.Register(
        nameof(Unidade),
        typeof(string),
        typeof(ControleGrafico),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty InstantesProperty = DependencyProperty.Register(
        nameof(Instantes),
        typeof(IReadOnlyList<DateTimeOffset>),
        typeof(ControleGrafico),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MostrarEixosProperty = DependencyProperty.Register(
        nameof(MostrarEixos),
        typeof(bool),
        typeof(ControleGrafico),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CorTextoProperty = DependencyProperty.Register(
        nameof(CorTexto),
        typeof(Brush),
        typeof(ControleGrafico),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CorGradeProperty = DependencyProperty.Register(
        nameof(CorGrade),
        typeof(Brush),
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

    /// <summary>Unidade das marcas do eixo Y ("%", "W", "°C"...). Percentuais fecham a escala em 0 a 100.</summary>
    public string Unidade
    {
        get => (string)GetValue(UnidadeProperty);
        set => SetValue(UnidadeProperty, value);
    }

    /// <summary>Horário de cada valor (mesmo tamanho de Valores), usado nos rótulos do eixo X.</summary>
    public IReadOnlyList<DateTimeOffset>? Instantes
    {
        get => (IReadOnlyList<DateTimeOffset>?)GetValue(InstantesProperty);
        set => SetValue(InstantesProperty, value);
    }

    public bool MostrarEixos
    {
        get => (bool)GetValue(MostrarEixosProperty);
        set => SetValue(MostrarEixosProperty, value);
    }

    /// <summary>Cor dos rótulos dos eixos (token de texto secundário do tema).</summary>
    public Brush? CorTexto
    {
        get => (Brush?)GetValue(CorTextoProperty);
        set => SetValue(CorTextoProperty, value);
    }

    /// <summary>Cor das linhas de grade (token de borda do tema).</summary>
    public Brush? CorGrade
    {
        get => (Brush?)GetValue(CorGradeProperty);
        set => SetValue(CorGradeProperty, value);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ControleGraficoAutomationPeer(this);

    internal string ResumoAcessivel()
    {
        var valores = Valores;
        if (valores is null)
        {
            return "sem dados disponíveis";
        }

        var validos = valores.Where(v => v is not null).Select(v => v!.Value).ToList();
        if (validos.Count == 0)
        {
            return "sem dados disponíveis";
        }

        var ultimo = validos[^1];
        var minimo = validos.Min();
        var maximo = validos.Max();
        return $"atual {Rotulo(ultimo)}, mínimo {Rotulo(minimo)}, máximo {Rotulo(maximo)}";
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

        var (minimo, maximo) = Escala(validos);
        var eixos = MostrarEixos;
        var esquerda = eixos ? MargemEsquerdaEixos : MargemMinigrafico;
        var direita = largura - (eixos ? MargemDireitaEixos : MargemMinigrafico);
        var topo = eixos ? MargemSuperiorEixos : MargemMinigrafico;
        var fundo = altura - (eixos ? MargemInferiorEixos : MargemMinigrafico);
        if (direita <= esquerda || fundo <= topo)
        {
            return;
        }

        double X(int indice) => esquerda + indice * (direita - esquerda) / (valores.Count - 1);
        double Y(double valor) => fundo - (valor - minimo) / (maximo - minimo) * (fundo - topo);

        if (eixos)
        {
            DesenharEixos(dc, valores.Count, minimo, maximo, esquerda, direita, fundo, X, Y);
        }

        var area = new StreamGeometry();
        var linha = new StreamGeometry();
        using (var contextoArea = area.Open())
        using (var contextoLinha = linha.Open())
        {
            foreach (var trecho in Trechos(valores))
            {
                if (trecho.Count == 1)
                {
                    dc.DrawEllipse(cor, null, new Point(X(trecho[0].Indice), Y(trecho[0].Valor)), 2.5, 2.5);
                    continue;
                }

                var primeiro = trecho[0];
                var ultimo = trecho[^1];
                contextoArea.BeginFigure(new Point(X(primeiro.Indice), fundo), isFilled: true, isClosed: true);
                foreach (var ponto in trecho)
                {
                    contextoArea.LineTo(new Point(X(ponto.Indice), Y(ponto.Valor)), isStroked: false, isSmoothJoin: false);
                }

                contextoArea.LineTo(new Point(X(ultimo.Indice), fundo), isStroked: false, isSmoothJoin: false);

                contextoLinha.BeginFigure(new Point(X(primeiro.Indice), Y(primeiro.Valor)), isFilled: false, isClosed: false);
                foreach (var ponto in trecho.Skip(1))
                {
                    contextoLinha.LineTo(new Point(X(ponto.Indice), Y(ponto.Valor)), isStroked: true, isSmoothJoin: false);
                }
            }
        }

        area.Freeze();
        linha.Freeze();

        var preenchimento = cor.Clone();
        preenchimento.Opacity = OpacidadeArea;
        preenchimento.Freeze();
        dc.DrawGeometry(preenchimento, null, area);

        var caneta = new Pen(cor, 2)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        caneta.Freeze();
        dc.DrawGeometry(null, caneta, linha);
    }

    private void DesenharEixos(
        DrawingContext dc,
        int quantidade,
        double minimo,
        double maximo,
        double esquerda,
        double direita,
        double fundo,
        Func<int, double> x,
        Func<double, double> y)
    {
        var textoCor = CorTexto ?? Brushes.Gray;
        var grade = new Pen(CorGrade ?? Brushes.Gray, 1);
        grade.Freeze();

        foreach (var marca in new[] { minimo, (minimo + maximo) / 2, maximo })
        {
            var linhaY = Math.Round(y(marca)) + 0.5;
            dc.DrawLine(grade, new Point(esquerda, linhaY), new Point(direita, linhaY));
            var rotulo = CriarTexto(Rotulo(marca), textoCor);
            dc.DrawText(rotulo, new Point(esquerda - 8 - rotulo.Width, linhaY - rotulo.Height / 2));
        }

        var instantes = Instantes;
        if (instantes is null || instantes.Count != quantidade)
        {
            return;
        }

        var meio = quantidade / 2;
        var inicio = CriarTexto(Formatacao.Hora(instantes[0]), textoCor);
        dc.DrawText(inicio, new Point(esquerda, fundo + 5));

        var centro = CriarTexto(Formatacao.Hora(instantes[meio]), textoCor);
        dc.DrawText(centro, new Point(x(meio) - centro.Width / 2, fundo + 5));

        var fim = CriarTexto(Formatacao.Hora(instantes[^1]), textoCor);
        dc.DrawText(fim, new Point(direita - fim.Width, fundo + 5));
    }

    private FormattedText CriarTexto(string texto, Brush cor) => new(
        texto,
        Formatacao.Cultura,
        FlowDirection.LeftToRight,
        Fonte,
        TamanhoFonte,
        cor,
        VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private string Rotulo(double valor) => (Unidade ?? string.Empty) switch
    {
        "%" => Formatacao.Numero(valor, "0", "%"),
        "" => Formatacao.Numero(valor, "0.#"),
        var unidade => Formatacao.Numero(valor, "0.#", " " + unidade)
    };

    private (double Minimo, double Maximo) Escala(List<double> validos)
    {
        if (Maximo is { } teto)
        {
            return (0, teto > 0 ? teto : 1);
        }

        var menor = validos.Min();
        var maior = validos.Max();
        if (!MostrarEixos)
        {
            // Minigráfico sem eixos: escala própria, sem zero forçado, para a variação aparecer.
            var folga = maior > menor ? (maior - menor) * 0.1 : Math.Max(Math.Abs(maior) * 0.05, 1);
            return (menor - folga, maior + folga);
        }

        if (Unidade == "%" && menor >= 0 && maior <= 100)
        {
            return (0, 100);
        }

        var minimo = menor >= 0 ? 0 : menor;
        var alvo = maior > minimo ? maior : minimo + 1;
        return (minimo, minimo + TetoBonito((alvo - minimo) * 1.05));
    }

    /// <summary>Menor valor "redondo" (1, 1,2, 1,5, 2, 2,5, 3, 4, 5, 6, 8, 10 vezes uma potência de dez) que cobre o valor.</summary>
    private static double TetoBonito(double valor)
    {
        if (valor <= 0)
        {
            return 1;
        }

        var potencia = Math.Pow(10, Math.Floor(Math.Log10(valor)));
        var fracao = valor / potencia;
        var passo = PassosEscala.FirstOrDefault(p => p >= fracao - 1e-9, 10);
        return passo * potencia;
    }

    /// <summary>Trechos contínuos de valores válidos. Uma lacuna (nulo) separa dois trechos.</summary>
    private static List<List<(int Indice, double Valor)>> Trechos(IReadOnlyList<double?> valores)
    {
        var trechos = new List<List<(int Indice, double Valor)>>();
        List<(int Indice, double Valor)>? atual = null;
        for (var i = 0; i < valores.Count; i++)
        {
            if (valores[i] is { } valor)
            {
                if (atual is null)
                {
                    atual = [];
                    trechos.Add(atual);
                }

                atual.Add((i, valor));
            }
            else
            {
                atual = null;
            }
        }

        return trechos;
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

    protected override AutomationPeer OnCreateAutomationPeer() => new ControleBarraProgressoAutomationPeer(this);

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

/// <summary>Glifo decorativo (Segoe Fluent Icons / MDL2) oculto da árvore de controle do UI Automation.</summary>
public sealed class IconeDecorativo : TextBlock
{
    protected override AutomationPeer OnCreateAutomationPeer() => new IconeDecorativoAutomationPeer(this);
}

internal sealed class IconeDecorativoAutomationPeer : TextBlockAutomationPeer
{
    public IconeDecorativoAutomationPeer(IconeDecorativo owner)
        : base(owner)
    {
    }

    protected override bool IsControlElementCore() => false;

    protected override bool IsContentElementCore() => false;

    protected override string GetNameCore() => string.Empty;
}

internal sealed class ControleGraficoAutomationPeer : FrameworkElementAutomationPeer, IValueProvider
{
    public ControleGraficoAutomationPeer(ControleGrafico owner)
        : base(owner)
    {
    }

    private ControleGrafico Grafico => (ControleGrafico)Owner;

    public bool IsReadOnly => true;

    public string Value => Grafico.ResumoAcessivel();

    public void SetValue(string value) =>
        throw new InvalidOperationException("O gráfico de telemetria é somente leitura.");

    public override object? GetPattern(PatternInterface patternInterface) =>
        patternInterface == PatternInterface.Value ? this : base.GetPattern(patternInterface);

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;

    protected override string GetLocalizedControlTypeCore() => "gráfico";

    protected override string GetClassNameCore() => nameof(ControleGrafico);

    protected override bool IsControlElementCore() => true;

    protected override bool IsContentElementCore() => true;

    protected override string GetNameCore()
    {
        var titulo = base.GetNameCore();
        var resumo = Grafico.ResumoAcessivel();
        return string.IsNullOrWhiteSpace(titulo)
            ? $"Gráfico: {resumo}"
            : $"Gráfico {titulo}: {resumo}";
    }
}

internal sealed class ControleBarraProgressoAutomationPeer : FrameworkElementAutomationPeer, IRangeValueProvider
{
    public ControleBarraProgressoAutomationPeer(ControleBarraProgresso owner)
        : base(owner)
    {
    }

    private ControleBarraProgresso Barra => (ControleBarraProgresso)Owner;

    public bool IsReadOnly => true;

    public double Minimum => 0;

    public double Maximum => 100;

    public double SmallChange => 1;

    public double LargeChange => 10;

    public double Value => Math.Round(Math.Clamp(Barra.Fracao, 0, 1) * 100.0, 1);

    public void SetValue(double value) =>
        throw new InvalidOperationException("A barra de progresso é somente leitura.");

    public override object? GetPattern(PatternInterface patternInterface) =>
        patternInterface == PatternInterface.RangeValue ? this : base.GetPattern(patternInterface);

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ProgressBar;

    protected override string GetClassNameCore() => nameof(ControleBarraProgresso);

    protected override bool IsControlElementCore() => true;

    protected override bool IsContentElementCore() => true;

    protected override string GetNameCore()
    {
        var nome = base.GetNameCore();
        var percentual = Formatacao.Numero(Math.Round(Math.Clamp(Barra.Fracao, 0, 1) * 100.0), "0", "%");
        return string.IsNullOrWhiteSpace(nome)
            ? $"Progresso: {percentual}"
            : $"{nome}: {percentual}";
    }
}
