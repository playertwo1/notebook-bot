using System.IO;
using NotebookBot.Core;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;

namespace NotebookBot.Tray.Painel;

/// <summary>
/// Implementação do painel da bandeja sobre o IPC autenticado do serviço (N8.1 item 5). Toda chamada tem limite de
/// 5 s; falha de IPC vira <see cref="PainelIndisponivelException"/> com mensagem em pt-BR, sem travar a interface.
/// </summary>
public sealed class ClientePainelBandejaIpc : IClientePainelBandeja
{
    private static readonly TimeSpan LimiteChamada = TimeSpan.FromSeconds(5);

    private readonly GerenciadorConexaoIpcBandeja _conexao;

    public ClientePainelBandejaIpc(GerenciadorConexaoIpcBandeja conexao)
    {
        _conexao = conexao ?? throw new ArgumentNullException(nameof(conexao));
        _conexao.PainelInvalidado += AoReceberPainelInvalidado;
    }

    public event Action? PainelInvalidado;

    public Task<PainelServicoIpc> ObterPainelAsync(CancellationToken cancellationToken)
    {
        return ExecutarComLimiteAsync(
            ct => _conexao.ObterPainelAsync(ct),
            "obter o painel",
            cancellationToken);
    }

    public Task<ResultadoAcaoPainelIpc> ExecutarAcaoAsync(
        SolicitacaoAcaoPainelIpc solicitacao,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(solicitacao);
        return ExecutarComLimiteAsync(
            ct => _conexao.ExecutarAcaoPainelAsync(solicitacao, ct),
            "enviar a ação ao serviço",
            cancellationToken);
    }

    private async Task<T> ExecutarComLimiteAsync<T>(
        Func<CancellationToken, Task<T>> operacao,
        string descricaoPtBr,
        CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(LimiteChamada);

        try
        {
            return await operacao(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new PainelIndisponivelException(
                $"Não foi possível {descricaoPtBr}: o serviço não respondeu em {LimiteChamada.TotalSeconds:0} segundos.",
                ex);
        }
        catch (Exception ex) when (ex is IOException
            or InvalidDataException
            or InvalidOperationException
            or TimeoutException
            or ObjectDisposedException
            or UnauthorizedAccessException)
        {
            throw new PainelIndisponivelException(
                $"Não foi possível {descricaoPtBr}: o serviço do Notebook Bot está indisponível ({SanitizadorLogSeguro.SanitizarTexto(ex.Message, 160)}).",
                ex);
        }
    }

    private void AoReceberPainelInvalidado()
    {
        PainelInvalidado?.Invoke();
    }
}
