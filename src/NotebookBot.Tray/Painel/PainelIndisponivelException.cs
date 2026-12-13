namespace NotebookBot.Tray.Painel;

/// <summary>
/// O painel do serviço não pôde ser obtido (serviço parado, IPC caído ou tempo esgotado). A interface mostra o
/// estado "sem conexão" (prancha 28) e nunca trava esperando.
/// </summary>
public sealed class PainelIndisponivelException : Exception
{
    public PainelIndisponivelException(string mensagemPtBr)
        : base(mensagemPtBr)
    {
    }

    public PainelIndisponivelException(string mensagemPtBr, Exception interna)
        : base(mensagemPtBr, interna)
    {
    }
}
