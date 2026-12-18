using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using NotebookBot.Core;
using NotebookBot.Core.Painel;
using NotebookBot.Tray.Painel;
using NotebookBot.Tray.Painel.ViewModels;
using NotebookBot.Tray.Temas;
using NotebookBot.Tray.Views;

namespace NotebookBot.Tray;

/// <summary>
/// Ponto de entrada WPF do aplicativo de bandeja Notebook Bot (D13, D19, D23, N1.4). Com
/// <c>--capturar-telas &lt;pasta&gt;</c> apenas gera as capturas de auditoria e encerra.
/// </summary>
public partial class App : Application
{
    private ServiceProvider? _serviceProvider;
    private IconeBandeja? _iconeBandeja;
    private MainWindow? _janelaPrincipal;
    private PainelCompactoWindow? _painelCompacto;
    private CancellationTokenSource? _ctsIpc;
    private Task? _tarefaLoopIpc;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (CapturaTelas.SolicitaCaptura(e.Args))
        {
            var pasta = CapturaTelas.ObterPasta(e.Args);
            Dispatcher.BeginInvoke(new Action(() => _ = ExecutarCapturaAsync(pasta)));
            return;
        }

        _serviceProvider = ConfiguracaoBandejaNotebookBot.ConstruirProvedorServicos();
        _serviceProvider.GetRequiredService<SinalEncerramentoSessaoWindows>().IniciarAssinatura();

        var temas = _serviceProvider.GetRequiredService<GerenciadorTemas>();
        GerenciadorTemas.Aplicar(Resources.MergedDictionaries, temas.Carregar());

        var viewModel = _serviceProvider.GetRequiredService<PainelBandejaViewModel>();
        var gerenciadorIpc = _serviceProvider.GetRequiredService<GerenciadorConexaoIpcBandeja>();
        var contexto = _serviceProvider.GetRequiredService<ContextoPainel>();

        _iconeBandeja = new IconeBandeja(() => AbrirJanelaCompleta(null), EncerrarAplicacao, AlternarPainelCompacto);

        contexto.EstadoIconeAlterado += estado =>
            Dispatcher.BeginInvoke(() => _iconeBandeja?.AtualizarEstado(estado));

        // CP8 item 1: o ícone reflete o serviço (Conectado, ModoAutonomo, Alerta) por evento, sem timer.
        var sincronizadorIcone = new SincronizadorIconeBandeja(contexto);

        gerenciadorIpc.EstadoAlterado += estado =>
        {
            if (estado == EstadoConexaoIpcBandeja.Conectado)
            {
                _ = sincronizadorIcone.AoConectarAsync();
            }

            Dispatcher.BeginInvoke(() =>
            {
                _iconeBandeja?.AtualizarEstadoConexao(viewModel.TextoEstadoConexao);
                if (estado != EstadoConexaoIpcBandeja.Conectado)
                {
                    _iconeBandeja?.AtualizarEstado(EstadoIconeBandeja.SemContato);
                }
            });
        };

        gerenciadorIpc.PainelInvalidado += () => _ = sincronizadorIcone.AoPainelInvalidadoAsync();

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

        _painelCompacto?.Close();
        _iconeBandeja?.Dispose();
        // GerenciadorConexaoIpcBandeja só implementa IAsyncDisposable: Dispose() síncrono lançaria no encerramento.
        _serviceProvider?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        base.OnExit(e);
    }

    private async Task ExecutarCapturaAsync(string? pasta)
    {
        var codigo = 0;
        try
        {
            if (string.IsNullOrWhiteSpace(pasta))
            {
                throw new ArgumentException("Informe a pasta de destino: NotebookBot.Tray.exe --capturar-telas <pasta>.");
            }

            await CapturaTelas.ExecutarAsync(pasta, new RelogioSistema());
        }
        catch (Exception)
        {
            codigo = 1;
        }
        finally
        {
            Shutdown(codigo);
        }
    }

    private void AbrirJanelaCompleta(string? paginaId)
    {
        if (_serviceProvider is null)
        {
            return;
        }

        _janelaPrincipal ??= _serviceProvider.GetRequiredService<MainWindow>();
        var viewModel = _serviceProvider.GetRequiredService<PainelBandejaViewModel>();
        viewModel.PainelVisivel = true;
        _serviceProvider.GetRequiredService<JanelaPrincipalViewModel>().SelecionarPagina(paginaId);
        _painelCompacto?.Hide();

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

    private void AlternarPainelCompacto()
    {
        if (_serviceProvider is null)
        {
            return;
        }

        if (_painelCompacto is null)
        {
            var viewModel = _serviceProvider.GetRequiredService<PainelCompactoViewModel>();
            _painelCompacto = new PainelCompactoWindow(viewModel);
            viewModel.AbrirPainelSolicitado += paginaId => AbrirJanelaCompleta(paginaId);
        }

        if (_painelCompacto.IsVisible)
        {
            _painelCompacto.Hide();
        }
        else
        {
            _painelCompacto.MostrarNaBandeja();
        }
    }

    private void EncerrarAplicacao()
    {
        _janelaPrincipal?.PermitirFechamento();
        _janelaPrincipal?.Close();
        Shutdown();
    }
}
