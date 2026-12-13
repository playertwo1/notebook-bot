using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotebookBot.Core;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Service;

/// <summary>
/// Worker do serviço Windows do Notebook Bot (N0.3, N1.2, N1.3) com servidor IPC local falhando fechado sem configuração.
/// </summary>
public sealed partial class NotebookBotWorker : BackgroundService
{
    private readonly ILogger<NotebookBotWorker> _logger;
    private readonly IRelogio _relogio;
    private readonly OpcoesIpcServidor _opcoesIpc;
    private readonly ServidorIpcNamedPipe _servidorIpc;

    public NotebookBotWorker(
        ILogger<NotebookBotWorker> logger,
        IRelogio relogio,
        OpcoesIpcServidor opcoesIpc,
        ServidorIpcNamedPipe servidorIpc)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _opcoesIpc = opcoesIpc ?? throw new ArgumentNullException(nameof(opcoesIpc));
        _servidorIpc = servidorIpc ?? throw new ArgumentNullException(nameof(servidorIpc));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogServicoIniciado(_logger, IdentidadeProduto.NomeProduto, _relogio.AgoraUtc);

        try
        {
            if (!_opcoesIpc.EstaConfigurado)
            {
                LogIpcDesabilitadoConfiguracaoAusente(_logger, _relogio.AgoraUtc);
                await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
                return;
            }

            await _servidorIpc.ExecutarAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            LogServicoEncerrado(_logger, IdentidadeProduto.NomeProduto, _relogio.AgoraUtc);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Produto} (Serviço Windows) inicializado em {HorarioUtc:O}.")]
    private static partial void LogServicoIniciado(ILogger logger, string produto, DateTimeOffset horarioUtc);

    [LoggerMessage(Level = LogLevel.Warning, Message = "IPC local do serviço bloqueado em {HorarioUtc:O}: SID do proprietário autorizado ausente (falha fechada).")]
    private static partial void LogIpcDesabilitadoConfiguracaoAusente(ILogger logger, DateTimeOffset horarioUtc);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Produto} (Serviço Windows) encerrado em {HorarioUtc:O}.")]
    private static partial void LogServicoEncerrado(ILogger logger, string produto, DateTimeOffset horarioUtc);
}
