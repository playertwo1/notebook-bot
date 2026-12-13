namespace NotebookBot.Core.Telemetria;

/// <summary>
/// Contadores observáveis de um coletor isolado (diagnóstico de acúmulo e de conclusões tardias).
/// </summary>
public sealed record EstatisticaColetorTelemetria(
    string NomeColetor,
    bool EmVoo,
    int ChamadasIniciadas,
    int ChamadasNaoIniciadasPorChamadaEmVoo,
    int ConclusoesTardiasObservadas);

internal enum DesfechoExecucaoColetor
{
    Concluida = 0,
    Timeout = 1,
    Falha = 2,
    NaoIniciada = 3
}

internal readonly record struct ResultadoExecucaoColetor<T>(
    DesfechoExecucaoColetor Desfecho,
    T? Valor,
    string? TipoExcecao = null)
    where T : class;

/// <summary>
/// Executa um coletor com prazo real e no máximo uma chamada em voo (N3.3).
/// <list type="bullet">
/// <item>A chamada roda fora da thread chamadora (<see cref="Task.Run(Func{Task})"/>), então um coletor que ignora o
/// token ou bloqueia de forma síncrona (ex.: WMI <c>Get()</c>) não segura quem pediu a coleta além do prazo.</item>
/// <item>No prazo, o token do coletor é cancelado (cooperação) e a chamada fica <em>abandonada</em>: o chamador recebe
/// <see cref="DesfechoExecucaoColetor.Timeout"/> na hora.</item>
/// <item>Enquanto uma chamada abandonada não concluir, nenhuma nova é iniciada (sem acúmulo de threads); quando ela
/// concluir, o coletor volta a ser chamado normalmente.</item>
/// <item>Toda conclusão tardia (resultado ou falha) é observada, evitando exceções não observadas.</item>
/// </list>
/// </summary>
internal sealed class ExecutorColetorIsolado<T>(string nomeColetor)
    where T : class
{
    private sealed class Corrida(Task<T> tarefa, CancellationTokenSource cts)
    {
        public Task<T> Tarefa { get; } = tarefa;

        public CancellationTokenSource Cts { get; } = cts;

        public volatile bool Abandonada;

        public TaskCompletionSource<bool> SinalAbandono { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly object _trava = new();
    private Corrida? _emVoo;
    private int _iniciadas;
    private int _naoIniciadas;
    private int _tardias;

    public EstatisticaColetorTelemetria ObterEstatisticas()
    {
        lock (_trava)
        {
            return new EstatisticaColetorTelemetria(
                nomeColetor,
                _emVoo is not null,
                _iniciadas,
                _naoIniciadas,
                Volatile.Read(ref _tardias));
        }
    }

    public async Task<ResultadoExecucaoColetor<T>> ExecutarAsync(
        Func<CancellationToken, Task<T>> executar,
        TimeSpan prazo,
        CancellationToken cancelamentoExterno)
    {
        cancelamentoExterno.ThrowIfCancellationRequested();

        var (corrida, iniciadaPorEsteChamador) = ObterOuIniciar(executar);
        if (corrida is null)
        {
            return new ResultadoExecucaoColetor<T>(DesfechoExecucaoColetor.NaoIniciada, null);
        }

        using var ctsEspera = CancellationTokenSource.CreateLinkedTokenSource(cancelamentoExterno);
        ctsEspera.CancelAfter(prazo);
        var espera = Task.Delay(Timeout.Infinite, ctsEspera.Token);

        var primeira = await Task.WhenAny(corrida.Tarefa, corrida.SinalAbandono.Task, espera).ConfigureAwait(false);
        if (ReferenceEquals(primeira, corrida.Tarefa))
        {
            ctsEspera.Cancel();
            return Interpretar(corrida.Tarefa);
        }

        if (cancelamentoExterno.IsCancellationRequested)
        {
            // Cancelamento externo é preservado. Só interrompe a chamada em voo quem a iniciou.
            if (iniciadaPorEsteChamador)
            {
                Abandonar(corrida);
            }

            throw new OperationCanceledException(cancelamentoExterno);
        }

        Abandonar(corrida);
        return new ResultadoExecucaoColetor<T>(DesfechoExecucaoColetor.Timeout, null);
    }

    private (Corrida? Corrida, bool IniciadaPorEsteChamador) ObterOuIniciar(Func<CancellationToken, Task<T>> executar)
    {
        lock (_trava)
        {
            if (_emVoo is { } existente)
            {
                if (existente.Abandonada)
                {
                    _naoIniciadas++;
                    return (null, false);
                }

                return (existente, false);
            }

            var cts = new CancellationTokenSource();
            var token = cts.Token;
            var tarefa = Task.Run(() => executar(token), CancellationToken.None);
            var corrida = new Corrida(tarefa, cts);
            _emVoo = corrida;
            _iniciadas++;

            _ = tarefa.ContinueWith(
                OnConcluida,
                corrida,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            return (corrida, true);
        }
    }

    private void OnConcluida(Task<T> tarefa, object? estado)
    {
        var corrida = (Corrida)estado!;

        lock (_trava)
        {
            if (ReferenceEquals(_emVoo, corrida))
            {
                _emVoo = null;
            }
        }

        if (tarefa.IsFaulted)
        {
            _ = tarefa.Exception; // observa a falha tardia
        }

        if (corrida.Abandonada)
        {
            Interlocked.Increment(ref _tardias);
        }
    }

    private static void Abandonar(Corrida corrida)
    {
        corrida.Abandonada = true;
        corrida.SinalAbandono.TrySetResult(true);

        try
        {
            corrida.Cts.Cancel();
        }
        catch (Exception)
        {
            // Callbacks de cancelamento do coletor nunca devem derrubar o agregador.
        }
    }

    private static ResultadoExecucaoColetor<T> Interpretar(Task<T> tarefa)
    {
        if (tarefa.IsCanceled)
        {
            return new ResultadoExecucaoColetor<T>(DesfechoExecucaoColetor.Timeout, null);
        }

        if (tarefa.IsFaulted)
        {
            var excecao = tarefa.Exception!.InnerException ?? tarefa.Exception;
            return excecao is OperationCanceledException
                ? new ResultadoExecucaoColetor<T>(DesfechoExecucaoColetor.Timeout, null)
                : new ResultadoExecucaoColetor<T>(DesfechoExecucaoColetor.Falha, null, excecao.GetType().Name);
        }

        return tarefa.Result is { } valor
            ? new ResultadoExecucaoColetor<T>(DesfechoExecucaoColetor.Concluida, valor)
            : new ResultadoExecucaoColetor<T>(DesfechoExecucaoColetor.Falha, null, "ResultadoNulo");
    }
}
