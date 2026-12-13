using NotebookBot.Core;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Tray;

/// <summary>
/// Despachante de produção para ações tipadas da sessão interativa na bandeja Windows (N4.3, D1, D6, D13).
/// Nunca executa comandos livres, nunca força fechamento e nunca ativa ações automaticamente ao iniciar.
/// </summary>
public sealed class DespachanteAcoesSessaoWindows : IDespachanteAcoesSessao, IObservadorEventosSessaoIpc
{
    private readonly IRelogio _relogio;
    private readonly IExecutorSessaoWindows _executor;

    public DespachanteAcoesSessaoWindows(IRelogio relogio, IExecutorSessaoWindows executor)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    }

    public event Action<EventoSessaoIpc>? EventoGerado;

    public Task<EventoSessaoIpc> DespacharAsync(ComandoSessaoIpc comando, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(comando);
        cancellationToken.ThrowIfCancellationRequested();

        if (!comando.Validar(out var erroValidacao))
        {
            var falhaValidacao = new EventoSessaoIpc(
                EventoId: Guid.NewGuid(),
                ComandoIdCorrelacionado: comando.ComandoId == Guid.Empty ? null : comando.ComandoId,
                Acao: comando.Acao,
                AplicativoAlvo: comando.AplicativoAlvo,
                Status: StatusExecucaoSessao.FalhaValidacao,
                ModoSimulado: false,
                ResumoSeguro: SanitizadorLogSeguro.SanitizarTexto(erroValidacao ?? "Comando de sessão inválido."),
                OcorridoEmUtc: _relogio.AgoraUtc);

            EventoGerado?.Invoke(falhaValidacao);
            return Task.FromResult(falhaValidacao);
        }

        EventoSessaoIpc evento;
        switch (comando.Acao)
        {
            case TipoAcaoSessao.ApagarTela:
                evento = ConverterResultado(comando, _executor.ApagarTelaSemBloquear());
                break;

            case TipoAcaoSessao.ReacenderTela:
                evento = ConverterResultado(comando, _executor.ReacenderTela());
                break;

            case TipoAcaoSessao.BloquearSessao:
                evento = ConverterResultado(comando, _executor.BloquearSessao());
                break;

            case TipoAcaoSessao.AjustarBrilho:
                evento = ConverterResultado(comando, _executor.AjustarBrilho(comando.ParametroNumerico!.Value));
                break;

            case TipoAcaoSessao.DefinirTempoVideo:
                evento = ConverterResultado(
                    comando,
                    _executor.DefinirTempoDesligamentoVideo(
                        comando.ParametroNumerico!.Value,
                        comando.ParametroSecundario ?? comando.ParametroNumerico.Value));
                break;

            case TipoAcaoSessao.InibirSuspensao:
                evento = ConverterResultado(comando, _executor.DefinirInibicaoSuspensao(true, "Modo ou perfil ativo no Notebook Bot"));
                break;

            case TipoAcaoSessao.PermitirSuspensao:
                evento = ConverterResultado(comando, _executor.DefinirInibicaoSuspensao(false, null));
                break;

            case TipoAcaoSessao.ConsultarEstadoSessao:
                var estado = _executor.ConsultarEstadoSessao();
                var estadoTela = estado.TelaApagada switch
                {
                    true => "apagada",
                    false => "ligada",
                    null => "indeterminada"
                };
                evento = new EventoSessaoIpc(
                    EventoId: Guid.NewGuid(),
                    ComandoIdCorrelacionado: comando.ComandoId,
                    Acao: comando.Acao,
                    AplicativoAlvo: comando.AplicativoAlvo,
                    Status: StatusExecucaoSessao.ExecutadoComSucesso,
                    ModoSimulado: false,
                    ResumoSeguro: $"Sessão Windows ativa: tela {estadoTela}, brilho {(estado.BrilhoPercentual.HasValue ? $"{estado.BrilhoPercentual}%" : "indisponível")}.",
                    OcorridoEmUtc: _relogio.AgoraUtc,
                    TelaApagada: estado.TelaApagada,
                    SessaoBloqueada: estado.SessaoBloqueada,
                    BrilhoPercentual: estado.BrilhoPercentual,
                    TempoVideoAcSegundos: estado.TempoVideoAcSegundos,
                    TempoVideoDcSegundos: estado.TempoVideoDcSegundos,
                    SuspensaoInibida: estado.SuspensaoInibida);
                break;

            case TipoAcaoSessao.AbrirAplicativoAutorizado:
                evento = new EventoSessaoIpc(
                    EventoId: Guid.NewGuid(),
                    ComandoIdCorrelacionado: comando.ComandoId,
                    Acao: comando.Acao,
                    AplicativoAlvo: comando.AplicativoAlvo,
                    Status: StatusExecucaoSessao.Rejeitado,
                    ModoSimulado: false,
                    ResumoSeguro: "Abertura de aplicativos autorizados pertence à fase N5 e ainda não possui executor de produção habilitado.",
                    OcorridoEmUtc: _relogio.AgoraUtc);
                break;

            default:
                evento = new EventoSessaoIpc(
                    EventoId: Guid.NewGuid(),
                    ComandoIdCorrelacionado: comando.ComandoId,
                    Acao: comando.Acao,
                    AplicativoAlvo: comando.AplicativoAlvo,
                    Status: StatusExecucaoSessao.Rejeitado,
                    ModoSimulado: false,
                    ResumoSeguro: "Ação de sessão não suportada.",
                    OcorridoEmUtc: _relogio.AgoraUtc);
                break;
        }

        EventoGerado?.Invoke(evento);
        return Task.FromResult(evento);
    }

    private EventoSessaoIpc ConverterResultado(ComandoSessaoIpc comando, ResultadoExecutorSessaoWindows resultado)
    {
        var status = resultado.Sucesso
            ? StatusExecucaoSessao.ExecutadoComSucesso
            : resultado.Indisponivel
                ? StatusExecucaoSessao.SessaoIndisponivel
                : StatusExecucaoSessao.FalhaExecucao;

        return new EventoSessaoIpc(
            EventoId: Guid.NewGuid(),
            ComandoIdCorrelacionado: comando.ComandoId,
            Acao: comando.Acao,
            AplicativoAlvo: comando.AplicativoAlvo,
            Status: status,
            ModoSimulado: false,
            ResumoSeguro: SanitizadorLogSeguro.SanitizarTexto(resultado.MensagemPtBr),
            OcorridoEmUtc: _relogio.AgoraUtc,
            TelaApagada: resultado.TelaApagada,
            SessaoBloqueada: resultado.SessaoBloqueada,
            BrilhoPercentual: resultado.BrilhoPercentual,
            TempoVideoAcSegundos: resultado.TempoVideoAcSegundos,
            TempoVideoDcSegundos: resultado.TempoVideoDcSegundos,
            SuspensaoInibida: resultado.SuspensaoInibida);
    }
}
