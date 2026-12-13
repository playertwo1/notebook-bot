namespace NotebookBot.Core.Telegram;

/// <summary>
/// A mensagem que se tentou editar não existe mais no chat (apagada ou inexistente). O painel fixado usa isto para
/// enviar e fixar uma nova mensagem (N8.5).
/// </summary>
public sealed class MensagemTelegramInexistenteException : Exception
{
    public MensagemTelegramInexistenteException()
        : base("A mensagem a editar não existe mais no chat do Telegram.")
    {
    }
}
