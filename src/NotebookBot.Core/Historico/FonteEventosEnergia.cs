using System.Threading.Channels;

namespace NotebookBot.Core.Historico;

/// <summary>
/// Eventos de energia do sistema que alimentam os avisos 4 e 5 (D4). A implementação Windows fica no serviço
/// (subclasse do lifetime do serviço, que recebe o PBT do SCM). Aqui só existe o contrato, testável sem Windows.
/// </summary>
public interface IFonteEventosEnergiaSistema
{
    /// <summary>Suspensão ou hibernação prestes a acontecer.</summary>
    event Action? Suspendendo;

    /// <summary>Retomada do sistema. Pode chegar duplicada (automática e por usuário): o assinante deduplica.</summary>
    event Action? Retomado;
}

/// <summary>Fonte sem eventos: usada fora do serviço Windows (console, testes), onde nenhum aviso 4/5 é gerado.</summary>
public sealed class FonteEventosEnergiaNula : IFonteEventosEnergiaSistema
{
    public event Action? Suspendendo { add { } remove { } }

    public event Action? Retomado { add { } remove { } }
}

/// <summary>
/// Liga a fonte de energia ao ciclo de vida: cada suspensão gera o aviso 4 e cada retomada, o aviso 5, uma única vez por
/// suspensão (retomadas duplicadas são ignoradas). Os eventos são enfileirados e processados em ordem, fora do
/// callback do SCM.
/// </summary>
public sealed class AssinanteEventosEnergiaAvisos
{
    private readonly IFonteEventosEnergiaSistema _fonte;
    private readonly CicloVidaAvisos _cicloVida;
    private readonly Action<string>? _registrarLog;
    private readonly object _trava = new();
    private bool _suspenso;

    public AssinanteEventosEnergiaAvisos(IFonteEventosEnergiaSistema fonte, CicloVidaAvisos cicloVida, Action<string>? registrarLog = null)
    {
        _fonte = fonte ?? throw new ArgumentNullException(nameof(fonte));
        _cicloVida = cicloVida ?? throw new ArgumentNullException(nameof(cicloVida));
        _registrarLog = registrarLog;
    }

    /// <summary>Assina a fonte e processa os eventos até o cancelamento. Desfaz a assinatura ao sair.</summary>
    public async Task ExecutarAsync(CancellationToken cancellationToken)
    {
        var canal = Channel.CreateUnbounded<bool>(new UnboundedChannelOptions { SingleReader = true });

        void AoSuspender()
        {
            lock (_trava)
            {
                if (_suspenso)
                {
                    return;
                }

                _suspenso = true;
            }

            canal.Writer.TryWrite(true);
        }

        void AoRetomar()
        {
            lock (_trava)
            {
                if (!_suspenso)
                {
                    return;
                }

                _suspenso = false;
            }

            canal.Writer.TryWrite(false);
        }

        _fonte.Suspendendo += AoSuspender;
        _fonte.Retomado += AoRetomar;
        try
        {
            while (await canal.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (canal.Reader.TryRead(out var suspensao))
                {
                    try
                    {
                        if (suspensao)
                        {
                            await _cicloVida.NotificarSuspensaoAsync(cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            await _cicloVida.NotificarRetornoAsync(cancellationToken).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _registrarLog?.Invoke($"Falha ao registrar evento de energia ({ex.GetType().Name}).");
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            _fonte.Suspendendo -= AoSuspender;
            _fonte.Retomado -= AoRetomar;
            canal.Writer.TryComplete();
        }
    }
}
