using NotebookBot.Core.Ipc;

namespace NotebookBot.Service.Ipc;

/// <summary>
/// Abstração para envio de comandos e envelopes pela sessão IPC interativa ativa sem acoplar consumidores ao servidor Named Pipe.
/// </summary>
public interface IEnviadorComandosSessaoIpc
{
    bool SessaoInterativaConectada { get; }
    EventoSessaoIpc? UltimoEventoSessao { get; }
    Task AguardarSessaoConectadaAsync(CancellationToken cancellationToken);
    Task<EventoSessaoIpc> EnviarComandoSessaoAsync(ComandoSessaoIpc comando, CancellationToken cancellationToken);
    Task<bool> TentarEnviarEnvelopeAtivoAsync(EnvelopeIpc envelope, CancellationToken cancellationToken);
}

/// <summary>
/// Registro interno do canal bidirecional IPC ativo publicado pelo servidor Named Pipe.
/// </summary>
public interface IRegistroCanalSessaoIpc
{
    Task AtivarSessaoAsync(CanalBidirecionalIpc novoCanal);
    void DesativarSessaoSeAtual(CanalBidirecionalIpc canal);
    Task EncerrarSessaoAtivaAsync();
    void RegistrarUltimoEvento(EventoSessaoIpc evento);
}
