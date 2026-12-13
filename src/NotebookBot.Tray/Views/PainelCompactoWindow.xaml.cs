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
        var area = SystemParameters.WorkArea;
        Left = area.Right - ActualWidth - Margem;
        Top = area.Bottom - ActualHeight - Margem;
        Activate();
    }
}
