using NotebookBot.Core.Ipc;

namespace NotebookBot.Service;

/// <summary>
/// Configurações do loop de long polling Telegram no NotebookBot.Service (N2).
/// </summary>
public sealed class OpcoesPollingTelegram
{
    public static OpcoesPollingTelegram Padrao => new();

    public TimeSpan TimeoutLongPolling { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan IntervaloEsperaSemToken { get; set; } = TimeSpan.FromSeconds(5);
    public PoliticaReconexaoIpc PoliticaBackoff { get; set; } = new(
        AtrasoInicial: TimeSpan.FromSeconds(1),
        AtrasoMaximo: TimeSpan.FromSeconds(30),
        FatorBackoff: 2.0);
}
