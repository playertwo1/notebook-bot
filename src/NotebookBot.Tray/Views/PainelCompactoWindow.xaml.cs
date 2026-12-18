using System.Windows;
using NotebookBot.Tray.Painel.ViewModels;

namespace NotebookBot.Tray.Views;

/// <summary>
/// Painel compacto da bandeja (popup). Abre no canto inferior direito da área de trabalho, acima da barra de
/// tarefas, e se esconde quando perde o foco.
/// </summary>
public partial class PainelCompactoWindow : Window
{
    private const double Margem = 12;

    public PainelCompactoWindow(PainelCompactoViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        Conteudo.DataContext = viewModel;
        IsVisibleChanged += (_, _) => viewModel.DefinirVisivel(IsVisible);
        SizeChanged += (_, _) =>
        {
            if (IsVisible)
            {
                ReposicionarNaAreaDeTrabalho();
            }
        };
        Deactivated += (_, _) =>
        {
            if (IsVisible)
            {
                Hide();
            }
        };
    }

    public void MostrarNaBandeja()
    {
        Show();
        UpdateLayout();
        ReposicionarNaAreaDeTrabalho();
        Activate();
    }

    public static Point CalcularPosicaoAncorada(Rect areaTrabalho, double largura, double altura, double margem = Margem)
    {
        var esquerdaMinima = areaTrabalho.Left + margem;
        var topoMinimo = areaTrabalho.Top + margem;
        var esquerdaMaxima = Math.Max(esquerdaMinima, areaTrabalho.Right - largura - margem);
        var topoMaximo = Math.Max(topoMinimo, areaTrabalho.Bottom - altura - margem);

        var esquerda = Math.Clamp(areaTrabalho.Right - largura - margem, esquerdaMinima, esquerdaMaxima);
        var topo = Math.Clamp(areaTrabalho.Bottom - altura - margem, topoMinimo, topoMaximo);
        return new Point(esquerda, topo);
    }

    private void ReposicionarNaAreaDeTrabalho()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var posicao = CalcularPosicaoAncorada(SystemParameters.WorkArea, ActualWidth, ActualHeight, Margem);
        Left = posicao.X;
        Top = posicao.Y;
    }
}
