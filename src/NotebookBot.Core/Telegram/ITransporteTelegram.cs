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

    /// <summary>Envia uma foto PNG com legenda pt-BR (N7.6, gráficos do histórico).</summary>
    Task EnviarFotoAsync(
        string tokenBot,
        long chatId,
        byte[] png,
        string legendaPtBr,
        CancellationToken cancellationToken = default);

    /// <summary>Envia um documento (CSV ou PDF) com nome de arquivo e legenda pt-BR (N7.6).</summary>
    Task EnviarDocumentoAsync(
        string tokenBot,
        long chatId,
        byte[] conteudo,
        string nomeArquivo,
        string legendaPtBr,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AtualizacaoTelegram>> ReceberAtualizacoesAsync(
        string tokenBot,
        long offset,
        TimeSpan timeoutLongPolling,
        CancellationToken cancellationToken = default);
}
