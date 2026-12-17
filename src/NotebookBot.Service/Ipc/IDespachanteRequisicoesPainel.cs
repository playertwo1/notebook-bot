using NotebookBot.Core.Ipc;

namespace NotebookBot.Service.Ipc;

/// <summary>
/// Despachante de requisições de painel e vínculo Telegram recebidas pelo servidor IPC.
/// </summary>
public interface IDespachanteRequisicoesPainel
{
    bool PodeTratar(TipoMensagemIpc tipo);
    Task<EnvelopeIpc?> DespacharAsync(
        EnvelopeIpc envelope,
        byte[]? chaveTransitoSessao,
        CancellationToken cancellationToken);
    void DefinirTokenExecucao(CancellationToken tokenExecucao);
}
