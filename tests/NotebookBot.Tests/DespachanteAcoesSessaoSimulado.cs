using NotebookBot.Core;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Tests;

/// <summary>
/// Executor estritamente simulado das ações dependentes da sessão interativa (N1.5, D1, D6, D13).
/// Nunca executa comandos de tela, energia ou processos reais no sistema operacional.
/// </summary>
internal sealed class DespachanteAcoesSessaoSimulado : IDespachanteAcoesSessao, IObservadorEventosSessaoIpc
{
    private readonly IRelogio _relogio;
    private readonly object _trava = new();
    private readonly HashSet<AplicativoSessaoAutorizado> _aplicativosAbertosSimulados = [];
    private readonly List<EventoSessaoIpc> _historicoEventos = [];
    private bool _telaApagadaSimulada;
    private bool _sessaoBloqueadaSimulada;
    private int _brilhoSimulado = 50;
    private int _tempoVideoAcSegundosSimulado = 1800;
    private int _tempoVideoDcSegundosSimulado = 600;
    private bool _suspensaoInibidaSimulada;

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

    public bool SessaoBloqueadaSimulada
    {
        get { lock (_trava) { return _sessaoBloqueadaSimulada; } }
    }

    public int BrilhoSimulado
    {
        get { lock (_trava) { return _brilhoSimulado; } }
    }

    public (int AcSegundos, int DcSegundos) TempoVideoSimulado
    {
        get { lock (_trava) { return (_tempoVideoAcSegundosSimulado, _tempoVideoDcSegundosSimulado); } }
    }

    public bool SuspensaoInibidaSimulada
    {
        get { lock (_trava) { return _suspensaoInibidaSimulada; } }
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

                case TipoAcaoSessao.BloquearSessao:
                    _sessaoBloqueadaSimulada = true;
                    resumo = "Simulado: sessão bloqueada explicitamente.";
                    break;

                case TipoAcaoSessao.AjustarBrilho:
                    _brilhoSimulado = comando.ParametroNumerico!.Value;
                    resumo = $"Simulado: brilho ajustado para {_brilhoSimulado}%.";
                    break;

                case TipoAcaoSessao.DefinirTempoVideo:
                    _tempoVideoAcSegundosSimulado = comando.ParametroNumerico!.Value;
                    _tempoVideoDcSegundosSimulado = comando.ParametroSecundario ?? comando.ParametroNumerico.Value;
                    resumo = $"Simulado: tempo de vídeo definido para {_tempoVideoAcSegundosSimulado}s (tomada) / {_tempoVideoDcSegundosSimulado}s (bateria).";
                    break;

                case TipoAcaoSessao.InibirSuspensao:
                    _suspensaoInibidaSimulada = true;
                    resumo = "Simulado: suspensão automática inibida durante tarefas.";
                    break;

                case TipoAcaoSessao.PermitirSuspensao:
                    _suspensaoInibidaSimulada = false;
                    resumo = "Simulado: inibição de suspensão automática removida.";
                    break;

                case TipoAcaoSessao.AbrirAplicativoAutorizado:
                    _aplicativosAbertosSimulados.Add(comando.AplicativoAlvo);
                    resumo = $"Simulado: aplicativo autorizado '{comando.AplicativoAlvo}' marcado para abertura na sessão.";
                    break;

                case TipoAcaoSessao.ConsultarEstadoSessao:
                    var estadoTela = _telaApagadaSimulada ? "apagada" : "ligada";
                    resumo = $"Simulado: tela {estadoTela}; {_aplicativosAbertosSimulados.Count} aplicativo(s) aberto(s).";
                    break;

                case TipoAcaoSessao.ConsultarCotasOpenUsage:
                    resumo = "Simulado: consulta de cotas OpenUsage indisponível no modo simulado.";
                    break;

                case TipoAcaoSessao.ConsultarAtividadeSessao:
                    var semMedicao = new EventoSessaoIpc(
                        EventoId: Guid.NewGuid(),
                        ComandoIdCorrelacionado: comando.ComandoId,
                        Acao: comando.Acao,
                        AplicativoAlvo: comando.AplicativoAlvo,
                        Status: StatusExecucaoSessao.SessaoIndisponivel,
                        ModoSimulado: true,
                        ResumoSeguro: "Simulado: não foi possível confirmar o término (ociosidade e downloads não são medidos).",
                        OcorridoEmUtc: _relogio.AgoraUtc);
                    _historicoEventos.Add(semMedicao);
                    EventoGerado?.Invoke(semMedicao);
                    return Task.FromResult(semMedicao);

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

            var evento = new EventoSessaoIpc(
                EventoId: Guid.NewGuid(),
                ComandoIdCorrelacionado: comando.ComandoId,
                Acao: comando.Acao,
                AplicativoAlvo: comando.AplicativoAlvo,
                Status: StatusExecucaoSessao.SimuladoComSucesso,
                ModoSimulado: true,
                ResumoSeguro: resumo,
                OcorridoEmUtc: _relogio.AgoraUtc,
                TelaApagada: _telaApagadaSimulada,
                SessaoBloqueada: _sessaoBloqueadaSimulada,
                BrilhoPercentual: _brilhoSimulado,
                TempoVideoAcSegundos: _tempoVideoAcSegundosSimulado,
                TempoVideoDcSegundos: _tempoVideoDcSegundosSimulado,
                SuspensaoInibida: _suspensaoInibidaSimulada);

            _historicoEventos.Add(evento);
            EventoGerado?.Invoke(evento);
            return Task.FromResult(evento);
        }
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
