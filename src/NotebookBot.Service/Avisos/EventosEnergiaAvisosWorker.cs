using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotebookBot.Core.Historico;

namespace NotebookBot.Service.Avisos;

/// <summary>Liga a fonte de eventos de energia (suspensão e retomada) ao ciclo de vida dos avisos 4 e 5.</summary>
public sealed class EventosEnergiaAvisosWorker : BackgroundService
{
    private readonly IFonteEventosEnergiaSistema _fonte;
    private readonly CicloVidaAvisos _cicloVida;
    private readonly ILogger<EventosEnergiaAvisosWorker> _logger;

    public EventosEnergiaAvisosWorker(IFonteEventosEnergiaSistema fonte, CicloVidaAvisos cicloVida, ILogger<EventosEnergiaAvisosWorker> logger)
    {
        _fonte = fonte ?? throw new ArgumentNullException(nameof(fonte));
        _cicloVida = cicloVida ?? throw new ArgumentNullException(nameof(cicloVida));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => new AssinanteEventosEnergiaAvisos(_fonte, _cicloVida, mensagem => _logger.LogWarning("{Mensagem}", mensagem))
            .ExecutarAsync(stoppingToken);
}
