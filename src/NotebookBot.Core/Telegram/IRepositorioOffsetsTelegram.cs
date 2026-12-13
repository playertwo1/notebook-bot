namespace NotebookBot.Core.Telegram;

/// <summary>
/// Contrato de persistência de offsets de long polling por BotId.
/// </summary>
public interface IRepositorioOffsetsTelegram
{
    Task<long> ObterProximoOffsetAsync(long botId, CancellationToken cancellationToken = default);

    Task SalvarProximoOffsetAsync(
        long botId,
        long proximoOffset,
        CancellationToken cancellationToken = default);
}
