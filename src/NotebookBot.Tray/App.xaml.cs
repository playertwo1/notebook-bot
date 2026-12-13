using System.Windows;
using Microsoft.Extensions.DependencyInjection;

namespace NotebookBot.Tray;

/// <summary>
/// Ponto de entrada WPF do aplicativo de bandeja Notebook Bot (D13, D19, D23).
/// </summary>
public partial class App : Application
{
    private ServiceProvider? _serviceProvider;
    private IconeBandeja? _iconeBandeja;
    private MainWindow? _janelaPrincipal;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _serviceProvider = ConfiguracaoBandejaNotebookBot.ConstruirProvedorServicos();
        _iconeBandeja = new IconeBandeja(ExibirPainel, EncerrarAplicacao);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _iconeBandeja?.Dispose();
        _serviceProvider?.Dispose();
        base.OnExit(e);
    }

    private void ExibirPainel()
    {
        if (_serviceProvider is null)
        {
            return;
        }

        _janelaPrincipal ??= _serviceProvider.GetRequiredService<MainWindow>();
        var viewModel = _serviceProvider.GetRequiredService<PainelBandejaViewModel>();
        viewModel.PainelVisivel = true;

        if (!_janelaPrincipal.IsVisible)
        {
            _janelaPrincipal.Show();
        }

        if (_janelaPrincipal.WindowState == WindowState.Minimized)
        {
            _janelaPrincipal.WindowState = WindowState.Normal;
        }

        _janelaPrincipal.Activate();
    }

    private void EncerrarAplicacao()
    {
        _janelaPrincipal?.PermitirFechamento();
        _janelaPrincipal?.Close();
        Shutdown();
    }
}
