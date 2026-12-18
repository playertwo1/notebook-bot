using NotebookBot.Core.Telemetria;

namespace NotebookBot.Service.Telemetria;

public sealed record OpcoesColetaTelemetria(
    TimeSpan TimeoutPorColetor,
    TimeSpan IntervaloColetaPeriodica,
    int QuantidadeTopConsumidoresRam,
    LimiaresAlertaTelemetria Limiares)
{
    public TimeSpan IntervaloAtualizacaoSaudeSsd { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan IntervaloAtualizacaoSaudeBateria { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan IntervaloReenumeracaoContadoresPdh { get; init; } = TimeSpan.FromMinutes(5);

    public static OpcoesColetaTelemetria Padrao { get; } = new(
        TimeoutPorColetor: TimeSpan.FromSeconds(2),
        IntervaloColetaPeriodica: TimeSpan.FromSeconds(30),
        QuantidadeTopConsumidoresRam: 5,
        Limiares: LimiaresAlertaTelemetria.Padrao);
}
