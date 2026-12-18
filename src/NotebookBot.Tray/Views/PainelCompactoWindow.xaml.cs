using System.Windows;
using System.Windows.Input;
using NotebookBot.Tray.Painel;
using NotebookBot.Tray.Painel.ViewModels;

namespace NotebookBot.Tray.Views;

/// <summary>
/// Painel compacto da bandeja (popup). Abre no canto inferior direito da área de trabalho, acima da barra de
/// tarefas, e se esconde quando perde o foco ou ao pressionar Escape.
/// </summary>
public partial class PainelCompactoWindow : Window
{
    public PainelCompactoWindow(PainelCompactoViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        Conteudo.DataContext = viewModel;
        IsVisibleChanged += (_, _) => viewModel.DefinirVisivel(IsVisible);
        SizeChanged += AoTamanhoAlterado;
        PreviewKeyDown += AoPressionarTecla;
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
        AplicarLimiteAltura();
        Show();
        UpdateLayout();
        ReposicionarNaBandeja();
        Activate();
    }

    public static Point CalcularPosicaoAncorada(
        Rect areaTrabalho,
        double largura,
        double altura,
        double margem = PosicionamentoPainelCompacto.MargemPadrao)
    {
        var (left, top, _) = PosicionamentoPainelCompacto.Calcular(
            areaTrabalho.Left,
            areaTrabalho.Top,
            areaTrabalho.Right,
            areaTrabalho.Bottom,
            largura,
            altura,
            margem);
        return new Point(left, top);
    }

    private void AoTamanhoAlterado(object sender, SizeChangedEventArgs e)
    {
        if (IsVisible)
        {
            ReposicionarNaBandeja();
        }
    }

    private void AoPressionarTecla(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Hide();
        }
    }

    private void AplicarLimiteAltura()
    {
        var area = SystemParameters.WorkArea;
        var (_, _, maxHeight) = PosicionamentoPainelCompacto.Calcular(
            area.Left,
            area.Top,
            area.Right,
            area.Bottom,
            ActualWidth > 0 ? ActualWidth : Width,
            ActualHeight);
        if (Math.Abs(MaxHeight - maxHeight) > 0.5)
        {
            MaxHeight = maxHeight;
        }
    }

    private void ReposicionarNaBandeja()
    {
        var area = SystemParameters.WorkArea;
        var largura = ActualWidth > 0 ? ActualWidth : Width;
        var (left, top, maxHeight) = PosicionamentoPainelCompacto.Calcular(
            area.Left,
            area.Top,
            area.Right,
            area.Bottom,
            largura,
            ActualHeight);
        if (Math.Abs(MaxHeight - maxHeight) > 0.5)
        {
            MaxHeight = maxHeight;
        }

        Left = left;
        Top = top;
    }
}
