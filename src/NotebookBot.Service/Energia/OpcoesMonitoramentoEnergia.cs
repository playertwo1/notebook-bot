namespace NotebookBot.Service.Energia;

public sealed record OpcoesMonitoramentoEnergia(TimeSpan IntervaloAvaliacao)
{
    public static OpcoesMonitoramentoEnergia Padrao { get; } = new(TimeSpan.FromSeconds(15));
}
