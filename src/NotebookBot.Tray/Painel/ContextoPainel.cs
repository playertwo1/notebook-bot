using NotebookBot.Core;
using NotebookBot.Core.Painel;

namespace NotebookBot.Tray.Painel;

/// <summary>Confirmação local explícita (diálogo na janela) para ações de energia e fechamento de aplicativo.</summary>
public interface IConfirmadorLocal
{
    bool Confirmar(string titulo, string mensagem);
}

/// <summary>Temporizador da interface. Só existe enquanto a janela está visível (D3, D19).</summary>
public interface ITemporizadorPainel
{
    bool EmExecucao { get; }

    void Iniciar(TimeSpan intervalo, Action acao);

    void Parar();
}

/// <summary>
/// Ponto único de acesso ao <see cref="IClientePainelBandeja"/>. Toda chamada tem tempo limite, nenhuma exceção
/// sai daqui e falhas viram estado <see cref="EstadoIconeBandeja.SemContato"/>.
/// </summary>
public sealed class ContextoPainel
{
    public static readonly TimeSpan TimeoutPadrao = TimeSpan.FromSeconds(5);

    public ContextoPainel(
        IClientePainelBandeja cliente,
        IRelogio relogio,
        IConfirmadorLocal confirmador,
        TimeSpan? timeout = null,
        Action<Action>? despacharUi = null)
    {
        Cliente = cliente ?? throw new ArgumentNullException(nameof(cliente));
        Relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        Confirmador = confirmador ?? throw new ArgumentNullException(nameof(confirmador));
        Timeout = timeout ?? TimeoutPadrao;
        if (Timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "O tempo limite deve ser positivo.");
        }

        DespacharUi = despacharUi ?? (acao => acao());
    }

    public IClientePainelBandeja Cliente { get; }

    public IRelogio Relogio { get; }

    public IConfirmadorLocal Confirmador { get; }

    public TimeSpan Timeout { get; }

    /// <summary>Executa um callback na thread da interface (usado por eventos vindos do IPC).</summary>
    public Action<Action> DespacharUi { get; }

    public EstadoIconeBandeja EstadoIcone { get; private set; } = EstadoIconeBandeja.SemContato;

    public DateTimeOffset? UltimoSucessoUtc { get; private set; }

    public string UltimaMensagem { get; private set; } = string.Empty;

    public event Action<EstadoIconeBandeja>? EstadoIconeAlterado;

    public event Action<string>? MensagemAlterada;

    public event Action? AcaoConcluida;

    public async Task<PainelServicoIpc?> ObterPainelAsync(CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var painel = await AguardarComTempoLimiteAsync(Cliente.ObterPainelAsync(cts.Token), cts);
            if (painel is null)
            {
                DefinirEstadoIcone(EstadoIconeBandeja.SemContato);
                return null;
            }

            UltimoSucessoUtc = Relogio.AgoraUtc;
            DefinirEstadoIcone(painel.EstadoIcone);
            return painel;
        }
        catch (Exception)
        {
            DefinirEstadoIcone(EstadoIconeBandeja.SemContato);
            return null;
        }
    }

    public async Task<ResultadoAcaoPainelIpc> ExecutarAsync(
        AcaoPainel acao,
        string? argumento = null,
        bool confirmadoLocalmente = false,
        CancellationToken cancellationToken = default)
    {
        var solicitacao = new SolicitacaoAcaoPainelIpc(Guid.NewGuid(), acao, argumento, confirmadoLocalmente, Relogio.AgoraUtc);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ResultadoAcaoPainelIpc resultado;
        try
        {
            // Sem resposta a tempo, o serviço pode ter executado a ação: o resultado é desconhecido, nunca "nada foi confirmado".
            resultado = await AguardarComTempoLimiteAsync(Cliente.ExecutarAcaoAsync(solicitacao, cts.Token), cts)
                ?? new ResultadoAcaoPainelIpc(
                    solicitacao.IdSolicitacao,
                    false,
                    "O serviço não respondeu a tempo. O resultado é desconhecido: confira o painel antes de repetir.");
        }
        catch (PainelIndisponivelException ex)
        {
            resultado = new ResultadoAcaoPainelIpc(solicitacao.IdSolicitacao, false, ex.Message);
        }
        catch (Exception)
        {
            resultado = new ResultadoAcaoPainelIpc(solicitacao.IdSolicitacao, false, "Serviço indisponível no momento. Nada foi executado.");
        }

        Informar(resultado.MensagemPtBr);
        AcaoConcluida?.Invoke();
        return resultado;
    }

    /// <summary>Pede confirmação local; sem ela, não há chamada ao IPC.</summary>
    public async Task<ResultadoAcaoPainelIpc?> ExecutarComConfirmacaoAsync(
        AcaoPainel acao,
        string? argumento,
        string titulo,
        string mensagem)
    {
        if (!Confirmador.Confirmar(titulo, mensagem))
        {
            Informar("Ação cancelada: a confirmação local não foi concedida.");
            return null;
        }

        return await ExecutarAsync(acao, argumento, confirmadoLocalmente: true);
    }

    public void Informar(string mensagemPtBr)
    {
        UltimaMensagem = mensagemPtBr;
        MensagemAlterada?.Invoke(mensagemPtBr);
    }

    private async Task<T?> AguardarComTempoLimiteAsync<T>(Task<T> tarefa, CancellationTokenSource cts) where T : class
    {
        var atraso = Task.Delay(Timeout);
        var concluida = await Task.WhenAny(tarefa, atraso);
        if (concluida != tarefa)
        {
            cts.Cancel();
            // Se a tarefa abandonada falhar depois, a falha é observada aqui e não vira exceção não tratada.
            _ = tarefa.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return null;
        }

        return await tarefa;
    }

    private void DefinirEstadoIcone(EstadoIconeBandeja estado)
    {
        if (EstadoIcone == estado)
        {
            return;
        }

        EstadoIcone = estado;
        EstadoIconeAlterado?.Invoke(estado);
    }
}
