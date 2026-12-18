using System.Windows;
using System.Windows.Threading;
using NotebookBot.Tray.Views;

namespace NotebookBot.Tray.Painel;

/// <summary>Temporizador do WPF. Existe só enquanto a chamador o mantém ativo; <see cref="Parar"/> o descarta.</summary>
public sealed class TemporizadorPainelWpf : ITemporizadorPainel
{
    private DispatcherTimer? _timer;

    public bool EmExecucao => _timer is not null;

    public void Iniciar(TimeSpan intervalo, Action acao)
    {
        ArgumentNullException.ThrowIfNull(acao);
        Parar();

        var timer = new DispatcherTimer { Interval = intervalo };
        timer.Tick += (_, _) => acao();
        _timer = timer;
        timer.Start();
    }

    public void Parar()
    {
        if (_timer is null)
        {
            return;
        }

        _timer.Stop();
        _timer = null;
    }
}

/// <summary>Diálogo local modal estilizado pelo tema ativo. Nenhuma ação de energia sai sem confirmação explícita.</summary>
public sealed class ConfirmadorLocalWpf : IConfirmadorLocal
{
    public bool Confirmar(string titulo, string mensagem)
    {
        var dialogo = new DialogoConfirmacaoWindow(titulo, mensagem);
        var proprietaria = ObterJanelaProprietaria();
        if (proprietaria is not null)
        {
            dialogo.Owner = proprietaria;
            dialogo.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialogo.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        return dialogo.ShowDialog() == true;
    }

    private static Window? ObterJanelaProprietaria()
    {
        var app = Application.Current;
        if (app is null)
        {
            return null;
        }

        Window? visivel = null;
        foreach (Window janela in app.Windows)
        {
            if (!janela.IsVisible)
            {
                continue;
            }

            if (janela.IsActive)
            {
                return janela;
            }

            visivel ??= janela;
        }

        return app.MainWindow is { IsVisible: true } principal ? principal : visivel;
    }
}
