using NotebookBot.Core.Telemetria;

namespace NotebookBot.Service.Telemetria;

public sealed record OpcoesColetaTelemetria(
    TimeSpan TimeoutPorColetor,
    TimeSpan IntervaloColetaPeriodica,
    int QuantidadeTopConsumidoresRam,
    LimiaresAlertaTelemetria Limiares)
{
    public static OpcoesColetaTelemetria Padrao { get; } = new(
        TimeoutPorColetor: TimeSpan.FromSeconds(2),
        IntervaloColetaPeriodica: TimeSpan.FromSeconds(30),
        QuantidadeTopConsumidoresRam: 5,
        Limiares: LimiaresAlertaTelemetria.Padrao);
}
