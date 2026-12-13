using System.ComponentModel;
using System.Windows;
using Microsoft.Win32;
using NotebookBot.Core.Aplicativos;

namespace NotebookBot.Tray;

/// <summary>
/// Janela do painel da bandeja do Notebook Bot em pt-BR com confirmação local explícita de vínculo Telegram (D19, D23, N2.3).
/// </summary>
public partial class MainWindow : Window
{
    private readonly PainelBandejaViewModel _viewModel;
    private readonly GerenciadorConexaoIpcBandeja _gerenciadorIpc;
    private bool _encerrando;

    public MainWindow(
        PainelBandejaViewModel viewModel,
        GerenciadorConexaoIpcBandeja gerenciadorIpc)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _gerenciadorIpc = gerenciadorIpc ?? throw new ArgumentNullException(nameof(gerenciadorIpc));
        InitializeComponent();
        DataContext = _viewModel;
        _viewModel.CarregarCaminhoExecutavelSelecionado();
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

    private async void AoGerarDesafioVinculoClick(object sender, RoutedEventArgs e)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _gerenciadorIpc.GerarDesafioVinculoAsync(ehTrocaProprietario: false, cts.Token).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            // Estado exibido pelo ViewModel / indisponibilidade momentânea do serviço.
        }
    }

    private async void AoConfirmarVinculoClick(object sender, RoutedEventArgs e)
    {
        var pendente = _viewModel.SolicitacaoPendente;
        if (pendente is null)
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _gerenciadorIpc.ConfirmarVinculoAsync(pendente.SolicitacaoId, pendente.UserId, cts.Token).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.IO.IOException)
        {
            // Indisponibilidade momentânea do serviço; token já foi limpo do campo visual.
        }
    }

    private async void AoRejeitarVinculoClick(object sender, RoutedEventArgs e)
    {
        var pendente = _viewModel.SolicitacaoPendente;
        if (pendente is null)
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _gerenciadorIpc.RejeitarVinculoAsync(pendente.SolicitacaoId, cts.Token).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.IO.IOException)
        {
            // Indisponibilidade momentânea do serviço; token já foi limpo do campo visual.
        }
    }

    private async void AoRotacionarTokenClick(object sender, RoutedEventArgs e)
    {
        var token = CaixaTokenBot.Password;
        CaixaTokenBot.Clear();
        if (string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _gerenciadorIpc.RotacionarTokenAsync(token, cts.Token).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.IO.IOException)
        {
            // Indisponibilidade momentânea do serviço; token já foi limpo do campo visual.
        }
    }

    private void AoProcurarExecutavelClick(object sender, RoutedEventArgs e)
    {
        var nomeApp = CatalogoAplicativosAutorizados.ObterNomeExibicao(_viewModel.AplicativoConfigSelecionado);
        var dialogo = new OpenFileDialog
        {
            Title = $"Selecionar executável .exe autorizado de {nomeApp}",
            Filter = "Executáveis Windows (*.exe)|*.exe",
            CheckFileExists = true,
            CheckPathExists = true,
            DereferenceLinks = false,
            Multiselect = false
        };

        if (dialogo.ShowDialog(this) == true)
        {
            _viewModel.ConfigurarCaminhoExecutavelLocal(_viewModel.AplicativoConfigSelecionado, dialogo.FileName);
        }
    }

    private void AoSalvarCaminhoExecutavelClick(object sender, RoutedEventArgs e)
    {
        _viewModel.ConfigurarCaminhoExecutavelLocal(
            _viewModel.AplicativoConfigSelecionado,
            _viewModel.CaminhoExecutavelConfigurado);
    }

    private void AoLimparCaminhoExecutavelClick(object sender, RoutedEventArgs e)
    {
        _viewModel.RemoverCaminhoExecutavelLocal(_viewModel.AplicativoConfigSelecionado);
    }
}
