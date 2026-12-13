using System.Windows;
using System.Windows.Threading;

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

/// <summary>Diálogo local Sim/Não. Nenhuma ação de energia sai sem este "Sim".</summary>
public sealed class ConfirmadorLocalWpf : IConfirmadorLocal
{
    public bool Confirmar(string titulo, string mensagem) =>
        MessageBox.Show(mensagem, titulo, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
        == MessageBoxResult.Yes;
}
