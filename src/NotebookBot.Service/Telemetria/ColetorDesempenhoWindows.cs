using NotebookBot.Core;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Service.Telemetria;

/// <summary>
/// Coletor Windows de CPU, GPU, RAM, espaço/saúde SSD, tempo ligado e top consumidores de RAM (N3.3).
/// Faz cache de metadados estáticos (nome da GPU), atualiza saúde SSD por TTL, reutiliza contadores PDH
/// persistentes (CPU e GPU Engine) e executa varredura de processos somente em coleta completa.
/// </summary>
public sealed class ColetorDesempenhoWindows : IColetorDesempenho, IDisposable
{
    private const int MaximoContadoresGpu = 32;

    private readonly OpcoesColetaTelemetria _opcoes;
    private readonly IRelogio _relogio;
    private readonly ILeitorDesempenhoSistema _leitorSistema;
    private readonly IFabricaContadoresPdh _fabricaPdh;

    private readonly object _travaCpu = new();
    private readonly object _travaGpuPdh = new();
    private readonly object _travaCacheWmi = new();

    private IContadorDesempenho? _contadorCpu;
    private bool _tentouInicializarCpu;

    private readonly List<IContadorDesempenho> _contadoresGpu = [];
    private bool _gpuPdhInicializado;
    private bool _precisaReenumerarGpuPdh;
    private DateTimeOffset? _ultimaEnumeracaoGpuPdhUtc;

    private bool _nomeGpuCarregado;
    private ValorTelemetria<string> _nomeGpuCache = ValorTelemetria<string>.Indisponivel("GPU não identificada");

    private ValorTelemetria<string>? _saudeSsdCache;
    private DateTimeOffset? _ultimaAtualizacaoSaudeSsdUtc;

    private bool _descartado;

    public ColetorDesempenhoWindows(
        OpcoesColetaTelemetria? opcoes = null,
        IRelogio? relogio = null,
        ILeitorDesempenhoSistema? leitorSistema = null,
        IFabricaContadoresPdh? fabricaPdh = null)
    {
        _opcoes = opcoes ?? OpcoesColetaTelemetria.Padrao;
        _relogio = relogio ?? new RelogioSistema();
        _leitorSistema = leitorSistema ?? new LeitorDesempenhoSistemaWindows();
        _fabricaPdh = fabricaPdh ?? new FabricaContadoresPdhWindows();
    }

    public Task<DesempenhoSistema> ColetarAsync(CancellationToken cancellationToken)
        => ColetarAsync(ModoColetaTelemetria.Resumido, cancellationToken);

    public Task<DesempenhoSistema> ColetarAsync(ModoColetaTelemetria modo, CancellationToken cancellationToken)
    {
        return Task.Run(() => ColetarInterno(modo, cancellationToken), cancellationToken);
    }

    private DesempenhoSistema ColetarInterno(ModoColetaTelemetria modo, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var cpu = ColetarUsoCpu(cancellationToken);
        var (ramUsada, ramTotal, ramPct) = _leitorSistema.LerMemoria();
        var (discoLivre, discoTotal, discoPct) = _leitorSistema.LerEspacoDisco();
        var saudeSsd = ObterSaudeSsdComCache(cancellationToken);
        var nomeGpu = ObterNomeGpuComCache(cancellationToken);
        var usoGpu = ColetarUsoGpu(cancellationToken);
        var tempoLigado = ValorTelemetria<TimeSpan>.Medido(
            TimeSpan.FromMilliseconds(Environment.TickCount64),
            string.Empty,
            "TickCount64");

        var (topRam, totalProcessos) = modo == ModoColetaTelemetria.Completo
            ? _leitorSistema.LerTopConsumidoresRam(_opcoes.QuantidadeTopConsumidoresRam, cancellationToken)
            : ((IReadOnlyList<ConsumidorRam>)[], ValorTelemetria<int>.Indisponivel("Coleta de processos sob demanda (/statuscompleto)"));

        var algumIndisponivel = !cpu.Disponivel || !ramPct.Disponivel || !discoPct.Disponivel;
        var estado = algumIndisponivel ? EstadoColetor.Degradado : EstadoColetor.Ok;

        return new DesempenhoSistema(
            cpu,
            usoGpu,
            nomeGpu,
            ramUsada,
            ramTotal,
            ramPct,
            discoLivre,
            discoTotal,
            discoPct,
            saudeSsd,
            tempoLigado,
            topRam,
            totalProcessos,
            estado);
    }

    private ValorTelemetria<double> ColetarUsoCpu(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_travaCpu)
        {
            if (_descartado)
            {
                return ValorTelemetria<double>.Indisponivel("Coletor descartado", "%");
            }

            try
            {
                if (!_tentouInicializarCpu)
                {
                    _tentouInicializarCpu = true;
                    _contadorCpu = _fabricaPdh.CriarContadorCpu();
                    _ = _contadorCpu?.ProximoValor();
                }

                if (_contadorCpu is null)
                {
                    return ValorTelemetria<double>.Indisponivel("Contador PDH de CPU indisponível", "%");
                }

                var valor = Math.Clamp(Math.Round(_contadorCpu.ProximoValor(), 1), 0.0, 100.0);
                return ValorTelemetria<double>.Medido(valor, "%", "PDH Processor");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return ValorTelemetria<double>.Indisponivel("Falha ao ler contador PDH de CPU", "%");
            }
        }
    }

    private ValorTelemetria<string> ObterSaudeSsdComCache(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_travaCacheWmi)
        {
            var agoraUtc = _relogio.AgoraUtc;
            if (_saudeSsdCache is not null
                && _ultimaAtualizacaoSaudeSsdUtc.HasValue
                && (agoraUtc - _ultimaAtualizacaoSaudeSsdUtc.Value) < _opcoes.IntervaloAtualizacaoSaudeSsd)
            {
                return _saudeSsdCache;
            }

            var leitura = _leitorSistema.LerSaudeSsd(cancellationToken);
            _saudeSsdCache = leitura;
            _ultimaAtualizacaoSaudeSsdUtc = agoraUtc;
            return leitura;
        }
    }

    private ValorTelemetria<string> ObterNomeGpuComCache(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_travaCacheWmi)
        {
            if (_nomeGpuCarregado)
            {
                return _nomeGpuCache;
            }

            var leitura = _leitorSistema.LerNomeGpu(cancellationToken);
            _nomeGpuCache = leitura;
            _nomeGpuCarregado = true;
            return leitura;
        }
    }

    private ValorTelemetria<double> ColetarUsoGpu(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_travaGpuPdh)
        {
            if (_descartado)
            {
                return ValorTelemetria<double>.Indisponivel("Coletor descartado", "%");
            }

            var reenumerouNesteCiclo = false;
            try
            {
                var agoraUtc = _relogio.AgoraUtc;
                var ttlExpirado = !_ultimaEnumeracaoGpuPdhUtc.HasValue
                    || (agoraUtc - _ultimaEnumeracaoGpuPdhUtc.Value) >= _opcoes.IntervaloReenumeracaoContadoresPdh;

                if (!_gpuPdhInicializado || _precisaReenumerarGpuPdh || ttlExpirado)
                {
                    ReenumerarContadoresGpuSemTrava(agoraUtc, cancellationToken);
                    reenumerouNesteCiclo = true;
                }

                if (TentarLerContadoresGpuSemTrava(cancellationToken, out var resultado))
                {
                    return resultado;
                }

                // Se algum contador falhou (ex.: processo GPU encerrou), reenumera imediatamente uma vez.
                if (!reenumerouNesteCiclo)
                {
                    ReenumerarContadoresGpuSemTrava(_relogio.AgoraUtc, cancellationToken);
                    if (TentarLerContadoresGpuSemTrava(cancellationToken, out resultado))
                    {
                        return resultado;
                    }
                }

                DescartarContadoresGpuSemTrava();
                _precisaReenumerarGpuPdh = true;
                return ValorTelemetria<double>.Indisponivel("Contador GPU Engine indisponível", "%");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                DescartarContadoresGpuSemTrava();
                _precisaReenumerarGpuPdh = true;
                return ValorTelemetria<double>.Indisponivel("Contador GPU Engine indisponível", "%");
            }
        }
    }

    private void ReenumerarContadoresGpuSemTrava(DateTimeOffset agoraUtc, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DescartarContadoresGpuSemTrava();

        var instancias = _fabricaPdh.ObterInstanciasCategoria("GPU Engine");
        var novos = new List<IContadorDesempenho>();
        try
        {
            foreach (var instancia in instancias)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!instancia.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase)
                    && !instancia.Contains("engtype_Compute", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    novos.Add(_fabricaPdh.CriarContador("GPU Engine", "Utilization Percentage", instancia));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Ignora instância encerrada durante a enumeração.
                }

                if (novos.Count >= MaximoContadoresGpu)
                {
                    break;
                }
            }
        }
        catch
        {
            foreach (var contador in novos)
            {
                contador.Dispose();
            }

            throw;
        }

        _contadoresGpu.AddRange(novos);
        _gpuPdhInicializado = true;
        _precisaReenumerarGpuPdh = false;
        _ultimaEnumeracaoGpuPdhUtc = agoraUtc;
    }

    private bool TentarLerContadoresGpuSemTrava(
        CancellationToken cancellationToken,
        out ValorTelemetria<double> resultado)
    {
        if (_contadoresGpu.Count == 0)
        {
            resultado = ValorTelemetria<double>.Indisponivel("Sem instâncias 3D/Compute ativas", "%");
            return true;
        }

        double soma = 0;
        var amostras = 0;
        foreach (var contador in _contadoresGpu)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                soma += contador.ProximoValor();
                amostras++;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                resultado = ValorTelemetria<double>.Indisponivel("Contador GPU Engine indisponível", "%");
                return false;
            }
        }

        if (amostras > 0)
        {
            var uso = Math.Clamp(Math.Round(soma, 1), 0.0, 100.0);
            resultado = ValorTelemetria<double>.Medido(uso, "%", "PDH GPU Engine");
            return true;
        }

        resultado = ValorTelemetria<double>.Indisponivel("Sem instâncias 3D/Compute ativas", "%");
        return true;
    }

    private void DescartarContadoresGpuSemTrava()
    {
        foreach (var contador in _contadoresGpu)
        {
            contador.Dispose();
        }

        _contadoresGpu.Clear();
    }

    public void Dispose()
    {
        lock (_travaCpu)
        {
            _descartado = true;
            _contadorCpu?.Dispose();
            _contadorCpu = null;
        }

        lock (_travaGpuPdh)
        {
            _descartado = true;
            DescartarContadoresGpuSemTrava();
        }
    }
}
