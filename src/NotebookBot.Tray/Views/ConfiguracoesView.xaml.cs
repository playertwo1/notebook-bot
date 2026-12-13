using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Tray.Painel.ViewModels;

namespace NotebookBot.Tray.Views;

/// <summary>
/// Página Configurações: tema, cor de destaque, vínculo do Telegram e executáveis locais autorizados.
/// As ações de vínculo e de executável são as mesmas da bandeja anterior.
/// </summary>
public partial class ConfiguracoesView : UserControl
{
    public ConfiguracoesView()
    {
        InitializeComponent();
    }

    private PaginaConfiguracoesViewModel? Pagina => DataContext as PaginaConfiguracoesViewModel;

    private async void AoGerarDesafioVinculoClick(object sender, RoutedEventArgs e)
    {
        var gerenciador = Pagina?.Gerenciador;
        if (gerenciador is null)
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await gerenciador.GerarDesafioVinculoAsync(ehTrocaProprietario: false, cts.Token).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            // Estado exibido pelo ViewModel / indisponibilidade momentânea do serviço.
        }
    }

    private async void AoConfirmarVinculoClick(object sender, RoutedEventArgs e)
    {
        var pendente = Pagina?.Vinculo?.SolicitacaoPendente;
        var gerenciador = Pagina?.Gerenciador;
        if (pendente is null || gerenciador is null)
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await gerenciador.ConfirmarVinculoAsync(pendente.SolicitacaoId, pendente.UserId, cts.Token).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.IO.IOException)
        {
            // Indisponibilidade momentânea do serviço; token já foi limpo do campo visual.
        }
    }

    private async void AoRejeitarVinculoClick(object sender, RoutedEventArgs e)
    {
        var pendente = Pagina?.Vinculo?.SolicitacaoPendente;
        var gerenciador = Pagina?.Gerenciador;
        if (pendente is null || gerenciador is null)
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await gerenciador.RejeitarVinculoAsync(pendente.SolicitacaoId, cts.Token).ConfigureAwait(true);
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
        var gerenciador = Pagina?.Gerenciador;
        if (string.IsNullOrWhiteSpace(token) || gerenciador is null)
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await gerenciador.RotacionarTokenAsync(token, cts.Token).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.IO.IOException)
        {
            // Indisponibilidade momentânea do serviço; token já foi limpo do campo visual.
        }
    }

    private void AoProcurarExecutavelClick(object sender, RoutedEventArgs e)
    {
        var vinculo = Pagina?.Vinculo;
        if (vinculo is null)
        {
            return;
        }

        var nomeApp = CatalogoAplicativosAutorizados.ObterNomeExibicao(vinculo.AplicativoConfigSelecionado);
        var dialogo = new OpenFileDialog
        {
            Title = $"Selecionar executável .exe autorizado de {nomeApp}",
            Filter = "Executáveis Windows (*.exe)|*.exe",
            CheckFileExists = true,
            CheckPathExists = true,
            DereferenceLinks = false,
            Multiselect = false
        };

        if (dialogo.ShowDialog(Window.GetWindow(this)) == true)
        {
            vinculo.ConfigurarCaminhoExecutavelLocal(vinculo.AplicativoConfigSelecionado, dialogo.FileName);
        }
    }

    private void AoSalvarCaminhoExecutavelClick(object sender, RoutedEventArgs e)
    {
        var vinculo = Pagina?.Vinculo;
        if (vinculo is null)
        {
            return;
        }

        vinculo.ConfigurarCaminhoExecutavelLocal(vinculo.AplicativoConfigSelecionado, vinculo.CaminhoExecutavelConfigurado);
    }

    private void AoLimparCaminhoExecutavelClick(object sender, RoutedEventArgs e)
    {
        var vinculo = Pagina?.Vinculo;
        if (vinculo is null)
        {
            return;
        }

        vinculo.RemoverCaminhoExecutavelLocal(vinculo.AplicativoConfigSelecionado);
    }
}
