using NotebookBot.Core;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Service.Telemetria;

/// <summary>
/// Coletor Windows de bateria e energia via root\wmi, Win32_Battery e GetSystemPowerStatus (N3.3).
/// Faz cache estático de <c>BatteryStaticData.DesignedCapacity</c>, atualiza <c>BatteryFullChargedCapacity</c>
/// e <c>BatteryCycleCount</c> por TTL e mantém <c>BatteryStatus</c> dinâmico a cada ciclo.
/// </summary>
public sealed class ColetorBateriaWindows : IColetorBateria
{
    private readonly OpcoesColetaTelemetria _opcoes;
    private readonly IRelogio _relogio;
    private readonly ILeitorBateriaSistema _leitorSistema;
    private readonly object _travaCache = new();

    private bool _capacidadeOriginalCarregada;
    private ValorTelemetria<double> _capacidadeOriginalCache = ValorTelemetria<double>.Indisponivel("BatteryStaticData indisponível", "mWh");

    private ValorTelemetria<double>? _capacidadeAtualCache;
    private ValorTelemetria<int>? _ciclosCache;
    private DateTimeOffset? _ultimaAtualizacaoSaudeUtc;

    public ColetorBateriaWindows(
        OpcoesColetaTelemetria? opcoes = null,
        IRelogio? relogio = null,
        ILeitorBateriaSistema? leitorSistema = null)
    {
        _opcoes = opcoes ?? OpcoesColetaTelemetria.Padrao;
        _relogio = relogio ?? new RelogioSistema();
        _leitorSistema = leitorSistema ?? new LeitorBateriaSistemaWindows();
    }

    public Task<BateriaSistema> ColetarAsync(CancellationToken cancellationToken)
    {
        return Task.Run(() => ColetarInterno(cancellationToken), cancellationToken);
    }

    private BateriaSistema ColetarInterno(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var nivel = ValorTelemetria<double>.Indisponivel("Nível de bateria indisponível", "%");
        var carregadorConectado = ValorTelemetria<bool>.Indisponivel("Estado AC indisponível");
        var carregando = ValorTelemetria<bool>.Indisponivel("Estado de carga indisponível");
        var capRestante = ValorTelemetria<double>.Indisponivel("RemainingCapacity indisponível", "mWh");

        double? taxaMw = null;
        bool? flagCarregando = null;
        bool? flagDescarregando = null;
        int? minutosRestantesWindows = null;

        var sps = _leitorSistema.LerSystemPowerStatus();
        if (sps is not null)
        {
            if (sps.BatteryLifePercent <= 100)
            {
                nivel = ValorTelemetria<double>.Medido(sps.BatteryLifePercent, "%", "GetSystemPowerStatus");
            }

            if (sps.AcLineStatus is 0 or 1)
            {
                carregadorConectado = ValorTelemetria<bool>.Medido(sps.AcLineStatus == 1, string.Empty, "GetSystemPowerStatus");
            }

            var isCharging = (sps.BatteryFlag & 8) != 0;
            carregando = ValorTelemetria<bool>.Medido(isCharging, string.Empty, "GetSystemPowerStatus");
            flagCarregando = isCharging;
            if (sps.BatteryLifeTime != uint.MaxValue && sps.BatteryLifeTime > 0)
            {
                minutosRestantesWindows = (int)Math.Round(sps.BatteryLifeTime / 60.0);
            }
        }

        var statusWmi = _leitorSistema.LerStatusBateriaWmi(cancellationToken);
        if (statusWmi is not null)
        {
            carregadorConectado = ValorTelemetria<bool>.Medido(statusWmi.PowerOnline, string.Empty, "WMI BatteryStatus");
            carregando = ValorTelemetria<bool>.Medido(statusWmi.Charging, string.Empty, "WMI BatteryStatus");
            flagCarregando = statusWmi.Charging;
            flagDescarregando = statusWmi.Discharging;

            if (statusWmi.RemainingCapacity > 0)
            {
                capRestante = ValorTelemetria<double>.Medido(statusWmi.RemainingCapacity, "mWh", "WMI BatteryStatus");
            }

            if (statusWmi.Charging && statusWmi.ChargeRate > 0)
            {
                taxaMw = statusWmi.ChargeRate;
            }
            else if (statusWmi.Discharging && statusWmi.DischargeRate > 0)
            {
                taxaMw = statusWmi.DischargeRate;
            }
            else if (statusWmi.ChargeRate == 0 && statusWmi.DischargeRate == 0)
            {
                taxaMw = 0;
            }
        }

        var capOriginal = ObterCapacidadeOriginalComCache(cancellationToken);
        var (capAtual, ciclos) = ObterSaudeBateriaComCache(cancellationToken);

        var desgaste = CalculadoraTelemetria.CalcularDesgastePercentual(capOriginal, capAtual);
        var taxaWatts = CalculadoraTelemetria.CalcularTaxaCargaDescargaWatts(taxaMw, flagCarregando, flagDescarregando);
        var consumoSistemaWatts = flagDescarregando == true && taxaWatts.Disponivel
            ? ValorTelemetria<double>.Estimado(Math.Abs(taxaWatts.Valor), "W", "DischargeRate")
            : ValorTelemetria<double>.Indisponivel("Medidor de watts do sistema indisponível na tomada", "W");

        var tempoRestante = CalculadoraTelemetria.CalcularTempoRestante(
            minutosRestantesWindows,
            capRestante.Disponivel ? capRestante.Valor : null,
            taxaWatts.Disponivel ? taxaWatts.Valor : null,
            carregadorConectado.Disponivel ? carregadorConectado.Valor : null);

        var estado = !nivel.Disponivel || !capOriginal.Disponivel ? EstadoColetor.Degradado : EstadoColetor.Ok;

        return new BateriaSistema(
            nivel,
            carregadorConectado,
            carregando,
            ciclos,
            capOriginal,
            capAtual,
            capRestante,
            desgaste,
            taxaWatts,
            consumoSistemaWatts,
            tempoRestante,
            estado);
    }

    private ValorTelemetria<double> ObterCapacidadeOriginalComCache(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_travaCache)
        {
            if (_capacidadeOriginalCarregada)
            {
                return _capacidadeOriginalCache;
            }

            var leitura = _leitorSistema.LerCapacidadeOriginalWmi(cancellationToken);
            _capacidadeOriginalCache = leitura;
            _capacidadeOriginalCarregada = true;
            return leitura;
        }
    }

    private (ValorTelemetria<double> CapacidadeAtual, ValorTelemetria<int> Ciclos) ObterSaudeBateriaComCache(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_travaCache)
        {
            var agoraUtc = _relogio.AgoraUtc;
            if (_capacidadeAtualCache is not null
                && _ciclosCache is not null
                && _ultimaAtualizacaoSaudeUtc.HasValue
                && (agoraUtc - _ultimaAtualizacaoSaudeUtc.Value) < _opcoes.IntervaloAtualizacaoSaudeBateria)
            {
                return (_capacidadeAtualCache, _ciclosCache);
            }

            var capacidadeAtual = _leitorSistema.LerCapacidadeAtualWmi(cancellationToken);
            var ciclos = _leitorSistema.LerCiclosWmi(cancellationToken);
            _capacidadeAtualCache = capacidadeAtual;
            _ciclosCache = ciclos;
            _ultimaAtualizacaoSaudeUtc = agoraUtc;
            return (capacidadeAtual, ciclos);
        }
    }
}
