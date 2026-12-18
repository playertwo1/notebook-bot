using System.Diagnostics;

namespace NotebookBot.Core.Telemetria;

/// <summary>
/// Agregador de telemetria com execução paralela, timeout por coletor, captura resiliente de falhas
/// e detecção de transições sem duplicação de eventos (N3.3, N3.4, N3.5).
/// </summary>
public sealed class AgregadorTelemetria : IAgregadorTelemetria
{
    private const int MaximoHistoricoEventos = 100;

    private readonly IRelogio _relogio;
    private readonly IColetorDesempenho _coletorDesempenho;
    private readonly IColetorBateria _coletorBateria;
    private readonly IColetorTermico _coletorTermico;
    private readonly IColetorRede _coletorRede;
    private readonly IColetorSamsung _coletorSamsung;
    private readonly TimeSpan _timeoutPorColetor;
    private readonly DetectorTransicoesTelemetria _detectorTransicoes;
    private readonly ExecutorColetorIsolado<DesempenhoSistema> _executorDesempenho = new("Desempenho");
    private readonly ExecutorColetorIsolado<BateriaSistema> _executorBateria = new("Bateria");
    private readonly ExecutorColetorIsolado<TermicoSistema> _executorTermico = new("Térmico");
    private readonly ExecutorColetorIsolado<RedeSistema> _executorRede = new("Rede");
    private readonly ExecutorColetorIsolado<SamsungSistema> _executorSamsung = new("Samsung");
    private readonly object _travaEstado = new();
    private readonly Queue<EventoTransicaoTelemetria> _historicoEventos = new();
    private SnapshotSistema? _ultimoSnapshot;

    public AgregadorTelemetria(
        IRelogio relogio,
        IColetorDesempenho coletorDesempenho,
        IColetorBateria coletorBateria,
        IColetorTermico coletorTermico,
        IColetorRede coletorRede,
        IColetorSamsung coletorSamsung,
        TimeSpan? timeoutPorColetor = null,
        LimiaresAlertaTelemetria? limiares = null)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _coletorDesempenho = coletorDesempenho ?? throw new ArgumentNullException(nameof(coletorDesempenho));
        _coletorBateria = coletorBateria ?? throw new ArgumentNullException(nameof(coletorBateria));
        _coletorTermico = coletorTermico ?? throw new ArgumentNullException(nameof(coletorTermico));
        _coletorRede = coletorRede ?? throw new ArgumentNullException(nameof(coletorRede));
        _coletorSamsung = coletorSamsung ?? throw new ArgumentNullException(nameof(coletorSamsung));
        _timeoutPorColetor = timeoutPorColetor is { TotalMilliseconds: > 0 }
            ? timeoutPorColetor.Value
            : TimeSpan.FromSeconds(2);
        _detectorTransicoes = new DetectorTransicoesTelemetria(limiares);
    }

    public SnapshotSistema? UltimoSnapshot
    {
        get
        {
            lock (_travaEstado)
            {
                return _ultimoSnapshot;
            }
        }
    }

    public IReadOnlyList<EventoTransicaoTelemetria> HistoricoEventosRecentes
    {
        get
        {
            lock (_travaEstado)
            {
                return [.. _historicoEventos];
            }
        }
    }

    /// <summary>
    /// Contadores por coletor: chamada em voo, chamadas iniciadas, chamadas não iniciadas por já haver uma em voo
    /// e conclusões tardias (após o prazo) observadas.
    /// </summary>
    public IReadOnlyList<EstatisticaColetorTelemetria> ObterEstatisticasColetores() =>
    [
        _executorDesempenho.ObterEstatisticas(),
        _executorBateria.ObterEstatisticas(),
        _executorTermico.ObterEstatisticas(),
        _executorRede.ObterEstatisticas(),
        _executorSamsung.ObterEstatisticas()
    ];

    public async Task<SnapshotSistema> ObterUltimoSnapshotOuColetarAsync(CancellationToken cancellationToken = default)
    {
        var existente = UltimoSnapshot;
        if (existente is not null)
        {
            return existente;
        }

        return await ColetarAgoraAsync(ModoColetaTelemetria.Resumido, cancellationToken).ConfigureAwait(false);
    }

    public Task<SnapshotSistema> ColetarAgoraAsync(CancellationToken cancellationToken = default)
        => ColetarAgoraAsync(ModoColetaTelemetria.Resumido, cancellationToken);

    public async Task<SnapshotSistema> ColetarAgoraAsync(ModoColetaTelemetria modo, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var tarefaDesempenho = ExecutarComIsolamentoAsync(
            "Desempenho",
            _executorDesempenho,
            ct => _coletorDesempenho.ColetarAsync(modo, ct),
            (estado, motivo) => DesempenhoSistema.Indisponivel(estado, motivo),
            static item => item.EstadoColetor,
            cancellationToken);

        var tarefaBateria = ExecutarComIsolamentoAsync(
            "Bateria",
            _executorBateria,
            _coletorBateria.ColetarAsync,
            (estado, motivo) => BateriaSistema.Indisponivel(estado, motivo),
            static item => item.EstadoColetor,
            cancellationToken);

        var tarefaTermico = ExecutarComIsolamentoAsync(
            "Térmico",
            _executorTermico,
            _coletorTermico.ColetarAsync,
            (estado, motivo) => TermicoSistema.Indisponivel(estado, motivo),
            static item => item.EstadoColetor,
            cancellationToken);

        var tarefaRede = ExecutarComIsolamentoAsync(
            "Rede",
            _executorRede,
            _coletorRede.ColetarAsync,
            (estado, motivo) => RedeSistema.Indisponivel(estado, motivo),
            static item => item.EstadoColetor,
            cancellationToken);

        var tarefaSamsung = ExecutarComIsolamentoAsync(
            "Samsung",
            _executorSamsung,
            _coletorSamsung.ColetarAsync,
            (estado, motivo) => SamsungSistema.Indisponivel(estado, motivo),
            static item => item.EstadoColetor,
            cancellationToken);

        await Task.WhenAll(
            tarefaDesempenho,
            tarefaBateria,
            tarefaTermico,
            tarefaRede,
            tarefaSamsung).ConfigureAwait(false);

        var desempenho = await tarefaDesempenho.ConfigureAwait(false);
        var coletaBateria = await tarefaBateria.ConfigureAwait(false);
        var bateria = EnriquecerBateria(coletaBateria.Resultado);
        var termico = await tarefaTermico.ConfigureAwait(false);
        var rede = await tarefaRede.ConfigureAwait(false);
        var samsung = await tarefaSamsung.ConfigureAwait(false);

        var snapshot = new SnapshotSistema(
            _relogio.AgoraUtc,
            desempenho.Resultado,
            bateria,
            termico.Resultado,
            rede.Resultado,
            samsung.Resultado,
            [
                desempenho.Diagnostico,
                coletaBateria.Diagnostico,
                termico.Diagnostico,
                rede.Diagnostico,
                samsung.Diagnostico
            ]);

        lock (_travaEstado)
        {
            var novosEventos = _detectorTransicoes.Avaliar(snapshot);
            foreach (var evento in novosEventos)
            {
                if (_historicoEventos.Count >= MaximoHistoricoEventos)
                {
                    _historicoEventos.Dequeue();
                }

                _historicoEventos.Enqueue(evento);
            }

            _ultimoSnapshot = snapshot;
        }

        return snapshot;
    }

    private static BateriaSistema EnriquecerBateria(BateriaSistema b)
    {
        if (!b.DesgastePercentual.Disponivel
            && b.CapacidadeOriginalMwh.Disponivel
            && b.CapacidadeAtualMwh.Disponivel)
        {
            var desgaste = CalculadoraTelemetria.CalcularDesgastePercentual(
                b.CapacidadeOriginalMwh,
                b.CapacidadeAtualMwh);
            b = b with { DesgastePercentual = desgaste };
        }

        return b;
    }

    private async Task<(T Resultado, DiagnosticoColetor Diagnostico)> ExecutarComIsolamentoAsync<T>(
        string nomeColetor,
        ExecutorColetorIsolado<T> executor,
        Func<CancellationToken, Task<T>> executar,
        Func<EstadoColetor, string, T> criarFallback,
        Func<T, EstadoColetor> obterEstado,
        CancellationToken cancellationToken)
        where T : class
    {
        var cronometro = Stopwatch.StartNew();
        var execucao = await executor
            .ExecutarAsync(executar, _timeoutPorColetor, cancellationToken)
            .ConfigureAwait(false);
        cronometro.Stop();

        switch (execucao.Desfecho)
        {
            case DesfechoExecucaoColetor.Concluida:
            {
                var resultado = execucao.Valor!;
                return (resultado, new DiagnosticoColetor(nomeColetor, obterEstado(resultado), cronometro.Elapsed));
            }

            case DesfechoExecucaoColetor.NaoIniciada:
            {
                const string motivo = "Coleta anterior excedeu o prazo e ainda não concluiu; nova chamada não iniciada";
                return (criarFallback(EstadoColetor.Timeout, motivo),
                    new DiagnosticoColetor(nomeColetor, EstadoColetor.Timeout, cronometro.Elapsed, motivo));
            }

            case DesfechoExecucaoColetor.Timeout:
            {
                var motivo = $"Timeout após {_timeoutPorColetor.TotalMilliseconds:0}ms";
                return (criarFallback(EstadoColetor.Timeout, motivo),
                    new DiagnosticoColetor(nomeColetor, EstadoColetor.Timeout, cronometro.Elapsed, motivo));
            }

            default:
            {
                var motivo = $"Falha isolada ({execucao.TipoExcecao})";
                return (criarFallback(EstadoColetor.Falha, motivo),
                    new DiagnosticoColetor(nomeColetor, EstadoColetor.Falha, cronometro.Elapsed, motivo));
            }
        }
    }
}
