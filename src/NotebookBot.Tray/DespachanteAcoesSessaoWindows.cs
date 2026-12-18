using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Tray;

/// <summary>
/// Despachante de produção para ações tipadas da sessão interativa na bandeja Windows (N4.3, N5.3, D1, D5, D6, D13).
/// Nunca executa comandos livres, nunca força fechamento e nunca ativa ações automaticamente ao iniciar.
/// </summary>
public sealed class DespachanteAcoesSessaoWindows : IDespachanteAcoesSessao, IObservadorEventosSessaoIpc
{
    private readonly IRelogio _relogio;
    private readonly IExecutorSessaoWindows _executor;
    private readonly IRepositorioEstadoAplicativos? _repositorioAplicativos;
    private readonly object _travaReplay = new();
    private readonly Dictionary<Guid, DateTimeOffset> _comandosAplicativoVistos = [];

    /// <summary>Ações de aplicativo com SolicitadoEmUtc mais antigo que isto (ou ComandoId repetido) são recusadas.</summary>
    public static readonly TimeSpan IdadeMaximaComandoAplicativo = TimeSpan.FromSeconds(60);

    public DespachanteAcoesSessaoWindows(
        IRelogio relogio,
        IExecutorSessaoWindows executor,
        IRepositorioEstadoAplicativos? repositorioAplicativos = null)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _repositorioAplicativos = repositorioAplicativos;
    }

    public event Action<EventoSessaoIpc>? EventoGerado;

    public async Task<EventoSessaoIpc> DespacharAsync(ComandoSessaoIpc comando, CancellationToken cancellationToken)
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
            return falhaValidacao;
        }

        if (comando.Acao is TipoAcaoSessao.AbrirAplicativoAutorizado
            or TipoAcaoSessao.FecharAplicativoAutorizado
            or TipoAcaoSessao.ReiniciarAplicativoAutorizado
            && TentarRecusarComandoAplicativoObsoletoOuRepetido(comando, out var motivoRecusa))
        {
            var recusado = new EventoSessaoIpc(
                EventoId: Guid.NewGuid(),
                ComandoIdCorrelacionado: comando.ComandoId,
                Acao: comando.Acao,
                AplicativoAlvo: comando.AplicativoAlvo,
                Status: StatusExecucaoSessao.Rejeitado,
                ModoSimulado: false,
                ResumoSeguro: motivoRecusa!,
                OcorridoEmUtc: _relogio.AgoraUtc);
            EventoGerado?.Invoke(recusado);
            return recusado;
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
                evento = ConverterResultado(
                    comando,
                    _executor.AbrirAplicativoAutorizado(
                        comando.AplicativoAlvo,
                        ObterCaminhoLocalConfigurado(comando.AplicativoAlvo)));
                break;

            case TipoAcaoSessao.FecharAplicativoAutorizado:
                evento = ConverterResultado(
                    comando,
                    _executor.FecharAplicativoAutorizadoNormal(
                        comando.AplicativoAlvo,
                        ObterCaminhoLocalConfigurado(comando.AplicativoAlvo)));
                break;

            case TipoAcaoSessao.ReiniciarAplicativoAutorizado:
                evento = ConverterResultado(
                    comando,
                    await _executor.ReiniciarAplicativoAutorizadoAsync(
                        comando.AplicativoAlvo,
                        ObterCaminhoLocalConfigurado(comando.AplicativoAlvo),
                        cancellationToken).ConfigureAwait(false));
                break;

            case TipoAcaoSessao.ListarProcessosAutorizados:
                evento = ConverterResultado(
                    comando,
                    _executor.ListarProcessosAutorizados(ObterMapaCaminhosLocaisConfigurados()));
                break;

            case TipoAcaoSessao.ConsultarCotasOpenUsage:
                evento = ConverterResultado(
                    comando,
                    await _executor.ConsultarCotasOpenUsageAsync(cancellationToken).ConfigureAwait(false));
                break;

            case TipoAcaoSessao.ConsultarAtividadeSessao:
                evento = ConverterResultado(comando, _executor.ConsultarAtividadeSessao());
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
        return evento;
    }

    private bool TentarRecusarComandoAplicativoObsoletoOuRepetido(ComandoSessaoIpc comando, out string? motivo)
    {
        var agora = _relogio.AgoraUtc;
        var idade = agora - comando.SolicitadoEmUtc;
        if (idade > IdadeMaximaComandoAplicativo || idade < -IdadeMaximaComandoAplicativo)
        {
            motivo = $"Comando de aplicativo recusado: solicitado fora da janela de {IdadeMaximaComandoAplicativo.TotalSeconds:0}s (D20).";
            return true;
        }

        lock (_travaReplay)
        {
            foreach (var antigo in _comandosAplicativoVistos.Where(kv => agora - kv.Value > TimeSpan.FromMinutes(10)).Select(kv => kv.Key).ToArray())
            {
                _comandosAplicativoVistos.Remove(antigo);
            }

            if (!_comandosAplicativoVistos.TryAdd(comando.ComandoId, agora))
            {
                motivo = "Comando de aplicativo recusado: identificador de comando repetido (replay).";
                return true;
            }
        }

        motivo = null;
        return false;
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
            SuspensaoInibida: resultado.SuspensaoInibida,
            ProcessosAutorizados: resultado.ProcessosAutorizados,
            SaidasObservadas: resultado.SaidasObservadas,
            CotasOpenUsage: resultado.CotasOpenUsage,
            AplicativosNaoVerificaveis: resultado.AplicativosNaoVerificaveis,
            SegundosOcioso: resultado.SegundosOcioso,
            DownloadsParciaisRecentes: resultado.DownloadsParciaisRecentes);
    }

    private string? ObterCaminhoLocalConfigurado(AplicativoSessaoAutorizado aplicativo)
    {
        var estado = _repositorioAplicativos?.CarregarSeExistir();
        return estado?.Aplicativos.FirstOrDefault(a => a.Aplicativo == aplicativo)?.CaminhoExecutavelLocal;
    }

    private IReadOnlyDictionary<AplicativoSessaoAutorizado, string?> ObterMapaCaminhosLocaisConfigurados()
    {
        var estado = _repositorioAplicativos?.CarregarSeExistir();
        if (estado is null)
        {
            return new Dictionary<AplicativoSessaoAutorizado, string?>();
        }

        return estado.Aplicativos.ToDictionary(a => a.Aplicativo, a => a.CaminhoExecutavelLocal);
    }
}
