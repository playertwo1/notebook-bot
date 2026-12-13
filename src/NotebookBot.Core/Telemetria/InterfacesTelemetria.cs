namespace NotebookBot.Core.Telemetria;

public interface IColetorDesempenho
{
    Task<DesempenhoSistema> ColetarAsync(CancellationToken cancellationToken);
}

public interface IColetorBateria
{
    Task<BateriaSistema> ColetarAsync(CancellationToken cancellationToken);
}

public interface IColetorTermico
{
    Task<TermicoSistema> ColetarAsync(CancellationToken cancellationToken);
}

public interface IColetorRede
{
    Task<RedeSistema> ColetarAsync(CancellationToken cancellationToken);
}

public interface IColetorSamsung
{
    Task<SamsungSistema> ColetarAsync(CancellationToken cancellationToken);
}

public interface IAgregadorTelemetria
{
    SnapshotSistema? UltimoSnapshot { get; }
    IReadOnlyList<EventoTransicaoTelemetria> HistoricoEventosRecentes { get; }
    Task<SnapshotSistema> ColetarAgoraAsync(CancellationToken cancellationToken = default);
    Task<SnapshotSistema> ObterUltimoSnapshotOuColetarAsync(CancellationToken cancellationToken = default);
}
