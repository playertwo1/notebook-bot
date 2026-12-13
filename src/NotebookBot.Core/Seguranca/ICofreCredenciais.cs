namespace NotebookBot.Core.Seguranca;

/// <summary>
/// Abstração de cofre local de credenciais para armazenar o token do bot Telegram cifrado (D10, D21, N2.2).
/// </summary>
public interface ICofreCredenciais
{
    Task<bool> PossuiTokenAsync(CancellationToken cancellationToken = default);
    Task SalvarTokenAsync(string tokenBot, CancellationToken cancellationToken = default);
    Task<string?> ObterTokenAsync(CancellationToken cancellationToken = default);
    Task RemoverTokenAsync(CancellationToken cancellationToken = default);
}
