using System.Windows.Input;

namespace NotebookBot.Tray.Painel.ViewModels;

/// <summary>
/// Base compartilhada para view models do painel que exibem notificações de ação com descarte manual
/// e limpeza automática para mensagens de sucesso.
/// </summary>
public abstract class PainelComNotificacaoViewModelBase : ObservableObject, IDisposable
{
    public static readonly TimeSpan DuracaoAutoLimpezaSucesso = TimeSpan.FromSeconds(5);

    private readonly TimeSpan _duracaoAutoLimpezaSucesso;
    private readonly RelayCommand _descartarMensagemCommand;
    private NotificacaoStatusPainel? _notificacaoAcao;
    private CancellationTokenSource? _ctsAutoLimpeza;
    private volatile bool _disposed;

    protected PainelComNotificacaoViewModelBase(
        ContextoPainel contexto,
        TimeSpan? duracaoAutoLimpezaSucesso = null)
    {
        Contexto = contexto ?? throw new ArgumentNullException(nameof(contexto));
        _duracaoAutoLimpezaSucesso = duracaoAutoLimpezaSucesso ?? DuracaoAutoLimpezaSucesso;
        _descartarMensagemCommand = new RelayCommand(_ =>
        {
            DescartarMensagem();
            return Task.CompletedTask;
        });
        DescartarMensagemCommand = _descartarMensagemCommand;

        Contexto.MensagemAlterada += AoMensagemAlterada;
    }

    protected ContextoPainel Contexto { get; }

    protected bool EstaDescartado => _disposed;

    public NotificacaoStatusPainel? NotificacaoAcao
    {
        get => _notificacaoAcao;
        private set
        {
            if (Definir(ref _notificacaoAcao, value))
            {
                Notificar(nameof(MensagemAcao));
                Notificar(nameof(TomMensagemAcao));
                Notificar(nameof(MostrarMensagemAcao));
            }
        }
    }

    public string MensagemAcao => _notificacaoAcao?.MensagemPtBr ?? string.Empty;

    public string TomMensagemAcao => _notificacaoAcao?.TomEstilo ?? Tons.Neutro;

    public bool MostrarMensagemAcao => _notificacaoAcao is not null && !string.IsNullOrWhiteSpace(_notificacaoAcao.MensagemPtBr);

    public ICommand DescartarMensagemCommand { get; }

    public void DescartarMensagem()
    {
        CancelarAutoLimpeza();
        var atual = _notificacaoAcao;
        NotificacaoAcao = null;
        if (atual?.Descartar is not null)
        {
            atual.Descartar();
        }
        else
        {
            Contexto.LimparMensagem();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelarAutoLimpeza();
        Contexto.MensagemAlterada -= AoMensagemAlterada;
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
    }

    private void AoMensagemAlterada(NotificacaoStatusPainel? notificacao) => Contexto.DespacharUi(() =>
    {
        if (_disposed)
        {
            return;
        }

        CancelarAutoLimpeza();
        NotificacaoAcao = notificacao;

        if (notificacao is { Tom: TomNotificacaoPainel.Sucesso } && !_disposed && _duracaoAutoLimpezaSucesso > TimeSpan.Zero)
        {
            var cts = new CancellationTokenSource();
            _ctsAutoLimpeza = cts;
            _ = AutoLimparSucessoAsync(notificacao, cts.Token);
        }
    });

    private async Task AutoLimparSucessoAsync(NotificacaoStatusPainel notificacao, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(_duracaoAutoLimpezaSucesso, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested || _disposed)
            {
                return;
            }

            Contexto.DespacharUi(() =>
            {
                if (!_disposed && ReferenceEquals(_notificacaoAcao, notificacao))
                {
                    DescartarMensagem();
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Substituída ou descartada manualmente.
        }
    }

    private void CancelarAutoLimpeza()
    {
        var anterior = Interlocked.Exchange(ref _ctsAutoLimpeza, null);
        if (anterior is not null)
        {
            anterior.Cancel();
            anterior.Dispose();
        }
    }
}
