using System.ComponentModel;
using System.Windows;

namespace NotebookBot.Tray;

/// <summary>
/// Janela mínima do painel da bandeja do Notebook Bot em pt-BR (D19, D23).
/// </summary>
public partial class MainWindow : Window
{
    private readonly PainelBandejaViewModel _viewModel;
    private bool _encerrando;

    public MainWindow(PainelBandejaViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = _viewModel;
    }

    internal void PermitirFechamento()
    {
        _encerrando = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_encerrando)
        {
            e.Cancel = true;
            _viewModel.PainelVisivel = false;
            Hide();
            return;
        }

        base.OnClosing(e);
    }

    private void AoOcultarParaBandejaClick(object sender, RoutedEventArgs e)
    {
        _viewModel.PainelVisivel = false;
        Hide();
    }
}
