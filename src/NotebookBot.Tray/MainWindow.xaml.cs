using System.ComponentModel;
using System.Windows;
using NotebookBot.Tray.Painel.ViewModels;

namespace NotebookBot.Tray;

/// <summary>
/// Janela completa Notebook Bot (WPF). Fecha para a bandeja e pausa a atualização quando oculta ou minimizada.
/// </summary>
public partial class MainWindow : Window
{
    private readonly PainelBandejaViewModel _viewModel;
    private readonly JanelaPrincipalViewModel _janela;
    private bool _encerrando;

    public MainWindow(
        PainelBandejaViewModel viewModel,
        JanelaPrincipalViewModel janela)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _janela = janela ?? throw new ArgumentNullException(nameof(janela));
        InitializeComponent();
        DataContext = _viewModel;
        Conteudo.DataContext = _janela;
        _viewModel.CarregarCaminhoExecutavelSelecionado();

        _janela.OcultarSolicitado += OcultarParaBandeja;
        IsVisibleChanged += (_, _) => AtualizarVisibilidade();
        StateChanged += (_, _) => AtualizarVisibilidade();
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
            OcultarParaBandeja();
            return;
        }

        _janela.OcultarSolicitado -= OcultarParaBandeja;
        base.OnClosing(e);
    }

    private void OcultarParaBandeja()
    {
        _viewModel.PainelVisivel = false;
        Hide();
    }

    private void AtualizarVisibilidade() =>
        _janela.DefinirJanelaVisivel(IsVisible && WindowState != WindowState.Minimized);
}
