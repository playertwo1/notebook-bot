using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotebookBot.Core;

namespace NotebookBot.Service;

/// <summary>
/// Worker mínimo do serviço Windows do Notebook Bot (N0.3), sem acesso de rede ou energia nesta fundação.
/// </summary>
public sealed partial class NotebookBotWorker : BackgroundService
{
    private readonly ILogger<NotebookBotWorker> _logger;
    private readonly IRelogio _relogio;

    public NotebookBotWorker(ILogger<NotebookBotWorker> logger, IRelogio relogio)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogServicoIniciado(_logger, IdentidadeProduto.NomeProduto, _relogio.AgoraUtc);

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            LogServicoEncerrado(_logger, IdentidadeProduto.NomeProduto, _relogio.AgoraUtc);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Produto} (Serviço Windows) inicializado em {HorarioUtc:O}.")]
    private static partial void LogServicoIniciado(ILogger logger, string produto, DateTimeOffset horarioUtc);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Produto} (Serviço Windows) encerrado em {HorarioUtc:O}.")]
    private static partial void LogServicoEncerrado(ILogger logger, string produto, DateTimeOffset horarioUtc);
}
