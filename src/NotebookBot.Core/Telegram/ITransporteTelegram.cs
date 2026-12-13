namespace NotebookBot.Core.Telegram;

/// <summary>
/// Abstração testável do transporte Telegram Bot API (long polling, sem rede real em testes; N2.6, D14, D16).
/// </summary>
public interface ITransporteTelegram
{
    Task<IdentidadeBotTelegram> ObterIdentidadeBotAsync(
        string tokenBot,
        CancellationToken cancellationToken = default);

    Task EnviarMensagemAsync(
        string tokenBot,
        long chatId,
        string textoPtBr,
        CancellationToken cancellationToken = default);

    Task EnviarMensagemComBotoesAsync(
        string tokenBot,
        long chatId,
        string textoPtBr,
        IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline,
        CancellationToken cancellationToken = default);

    Task ResponderCallbackAsync(
        string tokenBot,
        string callbackId,
        string? textoAvisoPtBr,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AtualizacaoTelegram>> ReceberAtualizacoesAsync(
        string tokenBot,
        long offset,
        TimeSpan timeoutLongPolling,
        CancellationToken cancellationToken = default);
}
