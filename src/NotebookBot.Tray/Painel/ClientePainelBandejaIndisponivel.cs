using NotebookBot.Core.Painel;

namespace NotebookBot.Tray.Painel;

/// <summary>
/// Cliente padrão quando o IPC do painel ainda não está registrado. Sempre lança
/// <see cref="PainelIndisponivelException"/>, e a interface mostra o estado "sem conexão".
/// </summary>
public sealed class ClientePainelBandejaIndisponivel : IClientePainelBandeja
{
    private const string Mensagem = "Painel do serviço indisponível: a conexão IPC do painel não está configurada.";

    public event Action? PainelInvalidado
    {
        add { }
        remove { }
    }

    public Task<PainelServicoIpc> ObterPainelAsync(CancellationToken cancellationToken) =>
        throw new PainelIndisponivelException(Mensagem);

    public Task<ResultadoAcaoPainelIpc> ExecutarAcaoAsync(SolicitacaoAcaoPainelIpc solicitacao, CancellationToken cancellationToken) =>
        throw new PainelIndisponivelException(Mensagem);
}
