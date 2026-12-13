namespace NotebookBot.Core.Telegram;

public enum StatusExecucaoControleUpdate
{
    EmAndamento = 1,
    Concluido = 2,
    ResultadoIncertoSemReexecucao = 3
}

public enum DecisaoInicioControleUpdate
{
    PermitirExecucao = 1,
    BloquearResultadoIncerto = 2,
    BloquearJaConcluido = 3
}

public sealed record RegistroControleUpdateTelegram(
    long BotId,
    long UpdateId,
    string TipoControleSeguro,
    StatusExecucaoControleUpdate Status,
    DateTimeOffset IniciadoEmUtc,
    DateTimeOffset AtualizadoEmUtc);

/// <summary>
/// Persistência durável pré-efeito por (BotId, UpdateId) para impedir reexecução de controles mutáveis
/// após falhas entre o efeito e o avanço do offset de polling (N2, D10, D21).
/// </summary>
public interface IRepositorioControleUpdatesTelegram
{
    Task<DecisaoInicioControleUpdate> TentarIniciarControleAsync(
        long botId,
        long updateId,
        string tipoControleSeguro,
        DateTimeOffset agoraUtc,
        CancellationToken cancellationToken = default);

    Task MarcarControleConcluidoAsync(
        long botId,
        long updateId,
        DateTimeOffset agoraUtc,
        CancellationToken cancellationToken = default);

    Task<RegistroControleUpdateTelegram?> ObterRegistroAsync(
        long botId,
        long updateId,
        CancellationToken cancellationToken = default);
}
