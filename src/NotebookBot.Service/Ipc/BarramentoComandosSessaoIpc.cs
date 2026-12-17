using NotebookBot.Core;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Service.Ipc;

/// <summary>
/// Barramento singleton leve que desacopla o canal ativo da sessão IPC do servidor Named Pipe,
/// eliminando ciclos de DI entre o servidor e os consumidores de comandos de sessão.
/// </summary>
public sealed class BarramentoComandosSessaoIpc : IEnviadorComandosSessaoIpc, IRegistroCanalSessaoIpc
{
    private readonly OpcoesIpcServidor _opcoes;
    private readonly IRelogio _relogio;
    private readonly object _travaSessao = new();
    private TaskCompletionSource<bool> _sessaoConectadaTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CanalBidirecionalIpc? _canalAtivo;
    private EventoSessaoIpc? _ultimoEventoSessao;

    public BarramentoComandosSessaoIpc(OpcoesIpcServidor opcoes, IRelogio relogio)
    {
        _opcoes = opcoes ?? throw new ArgumentNullException(nameof(opcoes));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
    }

    public bool SessaoInterativaConectada
    {
        get
        {
            lock (_travaSessao)
            {
                return _canalAtivo is { EstaAtivo: true };
            }
        }
    }

    public EventoSessaoIpc? UltimoEventoSessao
    {
        get
        {
            lock (_travaSessao)
            {
                return _ultimoEventoSessao;
            }
        }
    }

    public Task AguardarSessaoConectadaAsync(CancellationToken cancellationToken)
    {
        Task tarefa;
        lock (_travaSessao)
        {
            tarefa = _sessaoConectadaTcs.Task;
        }

        return tarefa.WaitAsync(cancellationToken);
    }

    public async Task<EventoSessaoIpc> EnviarComandoSessaoAsync(
        ComandoSessaoIpc comando,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(comando);

        if (!comando.Validar(out var erroValidacao))
        {
            return new EventoSessaoIpc(
                EventoId: Guid.NewGuid(),
                ComandoIdCorrelacionado: comando.ComandoId == Guid.Empty ? null : comando.ComandoId,
                Acao: comando.Acao,
                AplicativoAlvo: comando.AplicativoAlvo,
                Status: StatusExecucaoSessao.FalhaValidacao,
                ModoSimulado: _opcoes.ModoSimulado,
                ResumoSeguro: SanitizadorLogSeguro.SanitizarTexto(erroValidacao ?? "Comando de sessão inválido."),
                OcorridoEmUtc: _relogio.AgoraUtc);
        }

        var canal = ObterCanalAtivo();
        if (canal is null || !canal.EstaAtivo)
        {
            return new EventoSessaoIpc(
                EventoId: Guid.NewGuid(),
                ComandoIdCorrelacionado: comando.ComandoId,
                Acao: comando.Acao,
                AplicativoAlvo: comando.AplicativoAlvo,
                Status: StatusExecucaoSessao.SessaoIndisponivel,
                ModoSimulado: _opcoes.ModoSimulado,
                ResumoSeguro: "Nenhuma bandeja interativa autenticada está conectada no momento.",
                OcorridoEmUtc: _relogio.AgoraUtc);
        }

        var envelope = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.ComandoSessao,
            comando,
            _relogio.AgoraUtc,
            correlacaoId: comando.ComandoId);

        try
        {
            var resposta = await canal.EnviarEReceberAsync(
                envelope,
                _opcoes.PoliticaTimeout.TimeoutLeituraEscrita,
                cancellationToken).ConfigureAwait(false);

            if (resposta.Tipo != TipoMensagemIpc.EventoSessao)
            {
                return new EventoSessaoIpc(
                    EventoId: Guid.NewGuid(),
                    ComandoIdCorrelacionado: comando.ComandoId,
                    Acao: comando.Acao,
                    AplicativoAlvo: comando.AplicativoAlvo,
                    Status: StatusExecucaoSessao.Rejeitado,
                    ModoSimulado: _opcoes.ModoSimulado,
                    ResumoSeguro: "Resposta inesperada recebida da sessão para o comando enviado.",
                    OcorridoEmUtc: _relogio.AgoraUtc);
            }

            var evento = EnquadramentoIpc.DesserializarPayload<EventoSessaoIpc>(resposta);
            RegistrarUltimoEvento(evento);
            return evento;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidDataException or ObjectDisposedException)
        {
            return new EventoSessaoIpc(
                EventoId: Guid.NewGuid(),
                ComandoIdCorrelacionado: comando.ComandoId,
                Acao: comando.Acao,
                AplicativoAlvo: comando.AplicativoAlvo,
                Status: StatusExecucaoSessao.SessaoIndisponivel,
                ModoSimulado: _opcoes.ModoSimulado,
                ResumoSeguro: SanitizadorLogSeguro.SanitizarTexto($"Falha na comunicação com a sessão: {ex.Message}"),
                OcorridoEmUtc: _relogio.AgoraUtc);
        }
    }

    public async Task<bool> TentarEnviarEnvelopeAtivoAsync(EnvelopeIpc envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        var canal = ObterCanalAtivo();
        if (canal is not { EstaAtivo: true })
        {
            return false;
        }

        try
        {
            await canal.EnviarAsync(envelope, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            return false;
        }
    }

    public async Task AtivarSessaoAsync(CanalBidirecionalIpc novoCanal)
    {
        ArgumentNullException.ThrowIfNull(novoCanal);

        CanalBidirecionalIpc? canalAnterior;
        lock (_travaSessao)
        {
            canalAnterior = _canalAtivo;
            _canalAtivo = novoCanal;
            _sessaoConectadaTcs.TrySetResult(true);
        }

        if (canalAnterior is not null && !ReferenceEquals(canalAnterior, novoCanal))
        {
            await canalAnterior.DisposeAsync().ConfigureAwait(false);
        }
    }

    public void DesativarSessaoSeAtual(CanalBidirecionalIpc canal)
    {
        lock (_travaSessao)
        {
            if (ReferenceEquals(_canalAtivo, canal))
            {
                _canalAtivo = null;
                if (_sessaoConectadaTcs.Task.IsCompleted)
                {
                    _sessaoConectadaTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
        }
    }

    public async Task EncerrarSessaoAtivaAsync()
    {
        CanalBidirecionalIpc? canal;
        lock (_travaSessao)
        {
            canal = _canalAtivo;
            _canalAtivo = null;
        }

        if (canal is not null)
        {
            await canal.DisposeAsync().ConfigureAwait(false);
        }
    }

    public void RegistrarUltimoEvento(EventoSessaoIpc evento)
    {
        lock (_travaSessao)
        {
            _ultimoEventoSessao = evento;
        }
    }

    private CanalBidirecionalIpc? ObterCanalAtivo()
    {
        lock (_travaSessao)
        {
            return _canalAtivo;
        }
    }
}
