using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace NotebookBot.Tray.Painel.ViewModels;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Definir<T>(ref T campo, T valor, [CallerMemberName] string? nome = null)
    {
        if (EqualityComparer<T>.Default.Equals(campo, valor))
        {
            return false;
        }

        campo = valor;
        Notificar(nome);
        return true;
    }

    protected void Notificar([CallerMemberName] string? nome = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nome));
}

/// <summary>Comando assíncrono sem exceções: quem executa cuida do próprio erro.</summary>
public sealed class RelayCommand : ICommand
{
    private Func<object?, Task> _executar;
    private readonly Func<bool>? _podeExecutar;

    public RelayCommand(Func<object?, Task> executar, Func<bool>? podeExecutar = null)
    {
        _executar = executar ?? throw new ArgumentNullException(nameof(executar));
        _podeExecutar = podeExecutar;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => _podeExecutar?.Invoke() ?? true;

    public void Execute(object? parameter)
    {
        if (!CanExecute(parameter))
        {
            return;
        }

        _ = _executar(parameter);
    }

    public void AtualizarPodeExecutar() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);

    internal void AtualizarExecutar(Func<object?, Task> executar) =>
        _executar = executar ?? throw new ArgumentNullException(nameof(executar));
}
