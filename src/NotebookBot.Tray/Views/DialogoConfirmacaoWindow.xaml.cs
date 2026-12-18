using System.Windows;
using System.Windows.Input;

namespace NotebookBot.Tray.Views;

/// <summary>
/// Diálogo modal estilizado pelo tema ativo (Claro, Escuro ou AMOLED) para confirmações locais de ações destrutivas.
/// Mantém foco inicial no botão seguro Cancelar e Escape mapeado para cancelar.
/// </summary>
public partial class DialogoConfirmacaoWindow : Window
{
    public DialogoConfirmacaoWindow(string titulo, string mensagem)
    {
        InitializeComponent();
        Title = titulo;
        TextoTitulo.Text = titulo;
        TextoMensagem.Text = mensagem;
        ContentRendered += (_, _) => BotaoCancelar.Focus();
    }

    private void AoCancelar(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void AoConfirmar(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void AoArrastarJanela(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }
}
