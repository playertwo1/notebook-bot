using System.Collections.Concurrent;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Implementação padrão em memória da proteção pré-efeito por (BotId, UpdateId) usada quando
/// nenhum repositório durável é injetado (ex.: testes unitários).
/// </summary>
internal sealed class RepositorioControleUpdatesEmMemoria : IRepositorioControleUpdatesTelegram
{
    private readonly ConcurrentDictionary<(long BotId, long UpdateId), RegistroControleUpdateTelegram> _registros = new();

    public Task<DecisaoInicioControleUpdate> TentarIniciarControleAsync(
        long botId,
        long updateId,
        string tipoControleSeguro,
        DateTimeOffset agoraUtc,
        CancellationToken cancellationToken = default)
    {
        var chave = (botId, updateId);
        var utc = agoraUtc.ToUniversalTime();

        if (_registros.TryGetValue(chave, out var existente))
        {
            if (existente.Status == StatusExecucaoControleUpdate.Concluido)
            {
                return Task.FromResult(DecisaoInicioControleUpdate.BloquearJaConcluido);
            }

            if (existente.Status == StatusExecucaoControleUpdate.EmAndamento)
            {
                _registros[chave] = existente with
                {
                    Status = StatusExecucaoControleUpdate.ResultadoIncertoSemReexecucao,
                    AtualizadoEmUtc = utc
                };
            }

            return Task.FromResult(DecisaoInicioControleUpdate.BloquearResultadoIncerto);
        }

        _registros[chave] = new RegistroControleUpdateTelegram(
            BotId: botId,
            UpdateId: updateId,
            TipoControleSeguro: tipoControleSeguro,
            Status: StatusExecucaoControleUpdate.EmAndamento,
            IniciadoEmUtc: utc,
            AtualizadoEmUtc: utc);

        return Task.FromResult(DecisaoInicioControleUpdate.PermitirExecucao);
    }

    public Task MarcarControleConcluidoAsync(
        long botId,
        long updateId,
        DateTimeOffset agoraUtc,
        CancellationToken cancellationToken = default)
    {
        var chave = (botId, updateId);
        if (_registros.TryGetValue(chave, out var existente))
        {
            _registros[chave] = existente with
            {
                Status = StatusExecucaoControleUpdate.Concluido,
                AtualizadoEmUtc = agoraUtc.ToUniversalTime()
            };
        }

        return Task.CompletedTask;
    }

    public Task<RegistroControleUpdateTelegram?> ObterRegistroAsync(
        long botId,
        long updateId,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(_registros.TryGetValue((botId, updateId), out var reg) ? reg : null);
    }
}
