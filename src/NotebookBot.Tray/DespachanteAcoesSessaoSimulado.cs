using NotebookBot.Core;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Tray;

/// <summary>
/// Executor estritamente simulado das ações dependentes da sessão interativa (N1.5, D1, D6, D13).
/// Nunca executa comandos de tela, energia ou processos reais no sistema operacional.
/// </summary>
public sealed class DespachanteAcoesSessaoSimulado : IDespachanteAcoesSessao
{
    private readonly IRelogio _relogio;
    private readonly object _trava = new();
    private readonly HashSet<AplicativoSessaoAutorizado> _aplicativosAbertosSimulados = [];
    private readonly List<EventoSessaoIpc> _historicoEventos = [];
    private bool _telaApagadaSimulada;

    public DespachanteAcoesSessaoSimulado(IRelogio relogio)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
    }

    public event Action<EventoSessaoIpc>? EventoGerado;

    public bool TelaApagadaSimulada
    {
        get
        {
            lock (_trava)
            {
                return _telaApagadaSimulada;
            }
        }
    }

    public IReadOnlyCollection<AplicativoSessaoAutorizado> ObterAplicativosAbertosSimulados()
    {
        lock (_trava)
        {
            return [.. _aplicativosAbertosSimulados];
        }
    }

    public IReadOnlyList<EventoSessaoIpc> ObterHistoricoEventos()
    {
        lock (_trava)
        {
            return [.. _historicoEventos];
        }
    }

    public Task<EventoSessaoIpc> DespacharAsync(ComandoSessaoIpc comando, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(comando);
        cancellationToken.ThrowIfCancellationRequested();

        if (!comando.Validar(out var erroValidacao))
        {
            var falha = new EventoSessaoIpc(
                EventoId: Guid.NewGuid(),
                ComandoIdCorrelacionado: comando.ComandoId == Guid.Empty ? null : comando.ComandoId,
                Acao: comando.Acao,
                AplicativoAlvo: comando.AplicativoAlvo,
                Status: StatusExecucaoSessao.FalhaValidacao,
                ModoSimulado: true,
                ResumoSeguro: SanitizadorLogSeguro.SanitizarTexto(erroValidacao ?? "Comando de sessão inválido."),
                OcorridoEmUtc: _relogio.AgoraUtc);

            RegistrarEvento(falha);
            return Task.FromResult(falha);
        }

        string resumo;
        lock (_trava)
        {
            switch (comando.Acao)
            {
                case TipoAcaoSessao.ApagarTela:
                    _telaApagadaSimulada = true;
                    resumo = "Simulado: tela apagada sem bloquear a sessão.";
                    break;

                case TipoAcaoSessao.ReacenderTela:
                    _telaApagadaSimulada = false;
                    resumo = "Simulado: tela reacendida na sessão interativa.";
                    break;

                case TipoAcaoSessao.AbrirAplicativoAutorizado:
                    _aplicativosAbertosSimulados.Add(comando.AplicativoAlvo);
                    resumo = $"Simulado: aplicativo autorizado '{comando.AplicativoAlvo}' marcado para abertura na sessão.";
                    break;

                case TipoAcaoSessao.ConsultarEstadoSessao:
                    var estadoTela = _telaApagadaSimulada ? "apagada" : "ligada";
                    resumo = $"Simulado: tela {estadoTela}; {_aplicativosAbertosSimulados.Count} aplicativo(s) aberto(s).";
                    break;

                default:
                    var rejeitado = new EventoSessaoIpc(
                        EventoId: Guid.NewGuid(),
                        ComandoIdCorrelacionado: comando.ComandoId,
                        Acao: comando.Acao,
                        AplicativoAlvo: comando.AplicativoAlvo,
                        Status: StatusExecucaoSessao.Rejeitado,
                        ModoSimulado: true,
                        ResumoSeguro: "Ação de sessão não suportada.",
                        OcorridoEmUtc: _relogio.AgoraUtc);
                    _historicoEventos.Add(rejeitado);
                    return Task.FromResult(rejeitado);
            }
        }

        var evento = new EventoSessaoIpc(
            EventoId: Guid.NewGuid(),
            ComandoIdCorrelacionado: comando.ComandoId,
            Acao: comando.Acao,
            AplicativoAlvo: comando.AplicativoAlvo,
            Status: StatusExecucaoSessao.SimuladoComSucesso,
            ModoSimulado: true,
            ResumoSeguro: resumo,
            OcorridoEmUtc: _relogio.AgoraUtc);

        RegistrarEvento(evento);
        return Task.FromResult(evento);
    }

    private void RegistrarEvento(EventoSessaoIpc evento)
    {
        lock (_trava)
        {
            _historicoEventos.Add(evento);
        }

        EventoGerado?.Invoke(evento);
    }
}
