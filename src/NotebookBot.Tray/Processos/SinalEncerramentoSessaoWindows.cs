using Microsoft.Win32;

namespace NotebookBot.Tray;

/// <summary>
/// Sinal de encerramento de sessão do Windows (logoff/desligamento/reinício) recebido pela bandeja via
/// SystemEvents.SessionEnding/SessionEnded. Saídas de processos observadas durante o encerramento nunca são quedas.
/// Se o logoff for cancelado, o sinal expira após a janela de validade.
/// </summary>
public sealed class SinalEncerramentoSessaoWindows : IDisposable
{
    public static readonly TimeSpan JanelaValidade = TimeSpan.FromMinutes(2);

    private readonly object _trava = new();
    private readonly SessionEndingEventHandler _aoEncerrarSessao;
    private readonly SessionEndedEventHandler _aoSessaoEncerrada;
    private DateTimeOffset? _registradoEmUtc;
    private bool _assinado;
    private bool _disposed;

    public SinalEncerramentoSessaoWindows()
    {
        _aoEncerrarSessao = (_, _) => Registrar(DateTimeOffset.UtcNow);
        _aoSessaoEncerrada = (_, _) => Registrar(DateTimeOffset.UtcNow);
    }

    public void Registrar(DateTimeOffset agoraUtc)
    {
        lock (_trava)
        {
            _registradoEmUtc = agoraUtc;
        }
    }

    public bool EmAndamento(DateTimeOffset agoraUtc)
    {
        lock (_trava)
        {
            return _registradoEmUtc is { } t && (agoraUtc - t) <= JanelaValidade;
        }
    }

    /// <summary>Assina os eventos reais do Windows (idempotente).</summary>
    public void IniciarAssinatura()
    {
        lock (_trava)
        {
            if (_assinado || _disposed)
            {
                return;
            }

            _assinado = true;
        }

        try
        {
            SystemEvents.SessionEnding += _aoEncerrarSessao;
            SystemEvents.SessionEnded += _aoSessaoEncerrada;
        }
        catch
        {
            // Sem assinatura, a classificação segue conservadora: apenas NTSTATUS de erro contam como queda.
        }
    }

    public void Dispose()
    {
        bool deveDesinscrever;
        lock (_trava)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            deveDesinscrever = _assinado;
            _assinado = false;
        }

        if (!deveDesinscrever)
        {
            return;
        }

        try
        {
            SystemEvents.SessionEnding -= _aoEncerrarSessao;
            SystemEvents.SessionEnded -= _aoSessaoEncerrada;
        }
        catch
        {
            // Ignora falhas ao desinscrever eventos do sistema durante o encerramento.
        }
    }
}
