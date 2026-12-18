using NotebookBot.Core;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Service.Telemetria;

/// <summary>
/// Coletor Windows de temperaturas (PDH Thermal Zone Information persistente com fallback WMI MSAcpi_ThermalZoneTemperature) (N3.3).
/// </summary>
public sealed class ColetorTermicoWindows : IColetorTermico, IDisposable
{
    private readonly OpcoesColetaTelemetria _opcoes;
    private readonly IRelogio _relogio;
    private readonly IFabricaContadoresPdh _fabricaPdh;
    private readonly ILeitorTermicoWmi _leitorWmi;
    private readonly object _travaPdh = new();

    private readonly List<IContadorDesempenho> _contadoresZonas = [];
    private bool _pdhInicializado;
    private bool _precisaReenumerarPdh;
    private DateTimeOffset? _ultimaEnumeracaoPdhUtc;
    private bool _descartado;

    public ColetorTermicoWindows(
        OpcoesColetaTelemetria? opcoes = null,
        IRelogio? relogio = null,
        IFabricaContadoresPdh? fabricaPdh = null,
        ILeitorTermicoWmi? leitorWmi = null)
    {
        _opcoes = opcoes ?? OpcoesColetaTelemetria.Padrao;
        _relogio = relogio ?? new RelogioSistema();
        _fabricaPdh = fabricaPdh ?? new FabricaContadoresPdhWindows();
        _leitorWmi = leitorWmi ?? new LeitorTermicoWmiWindows();
    }

    public Task<TermicoSistema> ColetarAsync(CancellationToken cancellationToken)
    {
        return Task.Run(() => ColetarInterno(cancellationToken), cancellationToken);
    }

    private TermicoSistema ColetarInterno(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var cpuTemp = ValorTelemetria<double>.Indisponivel("Sensor térmico dedicado de CPU indisponível sem driver ring0", "°C");
        var gpuTemp = ValorTelemetria<double>.Indisponivel("Sensor térmico dedicado de GPU indisponível via WMI/PDH padrão", "°C");
        var ssdTemp = ValorTelemetria<double>.Indisponivel("Temperatura SMART/StorageReliability indisponível sem elevação", "°C");

        var zonas = LerZonasPdhComCache(cancellationToken);

        if (zonas.Count == 0)
        {
            zonas = _leitorWmi.LerZonasAcpiWmi(cancellationToken);
        }

        var maxAcpi = zonas.Count > 0
            ? ValorTelemetria<double>.Medido(
                zonas.Max(z => z.TemperaturaCelsius.Valor),
                "°C",
                zonas[0].TemperaturaCelsius.Fonte)
            : ValorTelemetria<double>.Indisponivel("Zonas térmicas ACPI indisponíveis", "°C");

        var estado = zonas.Count > 0 ? EstadoColetor.Degradado : EstadoColetor.Falha;
        return new TermicoSistema(cpuTemp, gpuTemp, ssdTemp, maxAcpi, zonas, estado);
    }

    private IReadOnlyList<LeituraZonaTermica> LerZonasPdhComCache(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_travaPdh)
        {
            if (_descartado)
            {
                return [];
            }

            var reenumerouNesteCiclo = false;
            try
            {
                var agoraUtc = _relogio.AgoraUtc;
                var ttlExpirado = !_ultimaEnumeracaoPdhUtc.HasValue
                    || (agoraUtc - _ultimaEnumeracaoPdhUtc.Value) >= _opcoes.IntervaloReenumeracaoContadoresPdh;

                if (!_pdhInicializado || _precisaReenumerarPdh || ttlExpirado)
                {
                    ReenumerarContadoresSemTrava(agoraUtc, cancellationToken);
                    reenumerouNesteCiclo = true;
                }

                if (TentarLerZonasSemTrava(cancellationToken, out var zonas))
                {
                    return zonas;
                }

                if (!reenumerouNesteCiclo)
                {
                    ReenumerarContadoresSemTrava(_relogio.AgoraUtc, cancellationToken);
                    if (TentarLerZonasSemTrava(cancellationToken, out zonas))
                    {
                        return zonas;
                    }
                }

                DescartarContadoresSemTrava();
                _precisaReenumerarPdh = true;
                return [];
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                DescartarContadoresSemTrava();
                _precisaReenumerarPdh = true;
                return [];
            }
        }
    }

    private void ReenumerarContadoresSemTrava(DateTimeOffset agoraUtc, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DescartarContadoresSemTrava();

        var instancias = _fabricaPdh.ObterInstanciasCategoria("Thermal Zone Information");
        var novos = new List<IContadorDesempenho>();
        try
        {
            foreach (var instancia in instancias)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    novos.Add(_fabricaPdh.CriarContador("Thermal Zone Information", "Temperature", instancia));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Ignora instância térmica inacessível.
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

        _contadoresZonas.AddRange(novos);
        _pdhInicializado = true;
        _precisaReenumerarPdh = false;
        _ultimaEnumeracaoPdhUtc = agoraUtc;
    }

    private bool TentarLerZonasSemTrava(
        CancellationToken cancellationToken,
        out List<LeituraZonaTermica> zonas)
    {
        zonas = new List<LeituraZonaTermica>(_contadoresZonas.Count);
        var houveExcecaoLeitura = false;

        foreach (var contador in _contadoresZonas)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var kelvin = contador.ProximoValor();
                if (kelvin > 200 && kelvin < 500)
                {
                    var celsius = Math.Round(kelvin - 273.15, 1);
                    zonas.Add(new LeituraZonaTermica(
                        contador.NomeInstancia,
                        ValorTelemetria<double>.Medido(celsius, "°C", "PDH Thermal Zone")));
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                houveExcecaoLeitura = true;
            }
        }

        return !houveExcecaoLeitura;
    }

    private void DescartarContadoresSemTrava()
    {
        foreach (var contador in _contadoresZonas)
        {
            contador.Dispose();
        }

        _contadoresZonas.Clear();
    }

    public void Dispose()
    {
        lock (_travaPdh)
        {
            _descartado = true;
            DescartarContadoresSemTrava();
        }
    }
}
