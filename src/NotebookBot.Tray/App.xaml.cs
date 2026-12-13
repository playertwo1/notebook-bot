using System.Windows;
using Microsoft.Extensions.DependencyInjection;

namespace NotebookBot.Tray;

/// <summary>
/// Ponto de entrada WPF do aplicativo de bandeja Notebook Bot (D13, D19, D23, N1.4).
/// </summary>
public partial class App : Application
{
    private ServiceProvider? _serviceProvider;
    private IconeBandeja? _iconeBandeja;
    private MainWindow? _janelaPrincipal;
    private CancellationTokenSource? _ctsIpc;
    private Task? _tarefaLoopIpc;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        SinalEncerramentoSessaoWindows.Instancia.IniciarAssinatura();

        _serviceProvider = ConfiguracaoBandejaNotebookBot.ConstruirProvedorServicos();
        _iconeBandeja = new IconeBandeja(ExibirPainel, EncerrarAplicacao);

        var viewModel = _serviceProvider.GetRequiredService<PainelBandejaViewModel>();
        var gerenciadorIpc = _serviceProvider.GetRequiredService<GerenciadorConexaoIpcBandeja>();
        gerenciadorIpc.EstadoAlterado += _ =>
        {
            Dispatcher.BeginInvoke(() => _iconeBandeja?.AtualizarEstadoConexao(viewModel.TextoEstadoConexao));
        };

        _ctsIpc = new CancellationTokenSource();
        _tarefaLoopIpc = Task.Run(() => gerenciadorIpc.ExecutarLoopAsync(_ctsIpc.Token));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ctsIpc is not null)
        {
            _ctsIpc.Cancel();
            try
            {
                _tarefaLoopIpc?.Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
                // Encerramento normal do loop IPC.
            }

            _ctsIpc.Dispose();
        }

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
