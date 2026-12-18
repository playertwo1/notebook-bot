using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Fachada pública de roteamento de comandos em pt-BR para as fases N2/N3/N4/N5 (D3, D5, D6, D7, D11, D17, D18, D21).
/// Proibido conter comando de despertar remoto/WoL (D17) ou infraestrutura auxiliar (D14, D16).
/// </summary>
public sealed record PreparoControleAgendamento(string? AcaoControle, string MensagemPtBr);

/// <summary>Ação contextual permitida para um aplicativo autorizado no submenu Apps do painel Telegram.</summary>
public sealed record AcaoAplicativoPainel(string Slug, string NomeExibicao, bool PodeAbrir, bool PodeFechar);

public sealed class RoteadorComandosTelegram
{
    public const string PrefixoControleCallback = "controle:";
    public const string PrefixoConfirmacaoCallback = "confirmar:";
    public const string PrefixoCancelamentoCallback = "cancelar:";
    public const string PrefixoConfirmacaoOff = "confirmacao_off_";
    public const string PrefixoAcaoAgendar = "agendar_";
    public const string PrefixoAcaoAutorizar = "autorizar_";
    public const string PrefixoPainel = "painel:";
    public const string PrefixoAcaoPainel = "painel:acao:";
    public const string PrefixoMidiaPainel = "painel:midia:";
    public const string PrefixoAplicarPerfil = "aplicar_perfil_";
    public const string PrefixoAbrirApp = "abrir_app_";
    public const string PrefixoCancelarAgendamento = "cancelar_agendamento_";
    public const string AcaoAutonomoAtivar = "autonomo_ativar";
    public const string AcaoAutonomoSair = "autonomo_sair";
    public const string AcaoTampaTomadaContinuar = "tampa_tomada_continuar";
    public const string AcaoTampaTomadaSuspender = "tampa_tomada_suspender";
    public const string AcaoTampaBateriaSuspender = "tampa_bateria_suspender";
    public const string AcaoTampaBateriaContinuar = "tampa_bateria_continuar";
    public const string CallbackCancelarContagem = "cancelar_contagem";
    public const string CallbackCancelarContagemPainel = "painel:cancelar_contagem";

    private readonly ManipuladorComandosTelemetriaTelegram _telemetria;
    private readonly ManipuladorComandosHistoricoEAvisosTelegram _historicoEAvisos;
    private readonly ManipuladorComandosEnergiaTelegram _energia;
    private readonly ManipuladorComandosAppsTelegram _apps;
    private readonly ManipuladorComandosAgendamentosTelegram _agendamentos;

    public RoteadorComandosTelegram(
        IAgregadorTelemetria? agregadorTelemetria = null,
        IControleTela? controleTela = null,
        GerenciadorModosEnergia? gerenciadorModos = null,
        GerenciadorPerfisEnergia? gerenciadorPerfis = null,
        GerenciadorAcoesEnergia? gerenciadorAcoes = null,
        GerenciadorAplicativosEAgentes? gerenciadorAplicativos = null,
        GerenciadorAgendamentosProtegidos? gerenciadorAgendamentos = null,
        IAnaliticoHistorico? analiticoHistorico = null,
        IRelogio? relogio = null,
        ICentralAvisos? central = null,
        ProvedorOpcoesHistorico? provedorOpcoesHistorico = null)
    {
        _telemetria = new ManipuladorComandosTelemetriaTelegram(agregadorTelemetria);
        _historicoEAvisos = new ManipuladorComandosHistoricoEAvisosTelegram(analiticoHistorico, relogio, central, provedorOpcoesHistorico);
        _energia = new ManipuladorComandosEnergiaTelegram(controleTela, gerenciadorModos, gerenciadorPerfis, gerenciadorAcoes, relogio);
        _apps = new ManipuladorComandosAppsTelegram(gerenciadorAplicativos);
        _agendamentos = new ManipuladorComandosAgendamentosTelegram(gerenciadorAgendamentos);
    }

    public event Action<string>? ControleConfirmadoExecutado;

    public static bool EhComandoHistorico(string? comandoNormalizado) => ComandosHistoricoTelegram.EhComando(comandoNormalizado);

    public Task<RespostaMidiaTelegram> ProcessarComandoHistoricoAsync(
        string? textoCompleto, string comandoNormalizado, CancellationToken cancellationToken = default) =>
        _historicoEAvisos.ProcessarComandoHistoricoAsync(textoCompleto, comandoNormalizado, cancellationToken);

    public static bool EhComandoTarifa(string? comandoNormalizado) => comandoNormalizado is "/tarifa";

    public string ProcessarComandoTarifa(string? textoCompleto) =>
        _historicoEAvisos.ProcessarComandoTarifa(textoCompleto);

    public async Task<string> ProcessarComandoAsync(
        string comandoNormalizado, StatusVinculoTelegram statusVinculo, int quantidadeAgendamentosPreservados, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(statusVinculo);

        if (comandoNormalizado is "/apps" or "/agentes" or "/cotas" or "/agendamentos")
        {
            return await ProcessarComandoTextoAsync(comandoNormalizado, comandoNormalizado, statusVinculo, quantidadeAgendamentosPreservados, cancellationToken)
                .ConfigureAwait(false);
        }

        return await _telemetria.ProcessarComandoAsync(comandoNormalizado, statusVinculo, quantidadeAgendamentosPreservados, cancellationToken)
            .ConfigureAwait(false);
    }

    public string ProcessarComando(string comandoNormalizado, StatusVinculoTelegram statusVinculo, int quantidadeAgendamentosPreservados)
    {
        ArgumentNullException.ThrowIfNull(statusVinculo);
        return _telemetria.ProcessarComando(comandoNormalizado, statusVinculo, quantidadeAgendamentosPreservados);
    }

    public static bool EhCallbackNavegacaoPainel(string? dadosCallback) => CatalogoComandosTelegram.EhCallbackNavegacaoPainel(dadosCallback);
    public static bool TentarExtrairAcaoControleCallback(string? dadosCallback, out string acaoControle) => CatalogoComandosTelegram.TentarExtrairAcaoControleCallback(dadosCallback, out acaoControle);
    public static bool TentarExtrairAcaoPainelCallback(string? dadosCallback, out string acaoControle) => CatalogoComandosTelegram.TentarExtrairAcaoPainelCallback(dadosCallback, out acaoControle);
    public static bool TentarExtrairAcaoDeControleCallback(string? dadosCallback, out string acaoControle) =>
        TentarExtrairAcaoControleCallback(dadosCallback, out acaoControle) || TentarExtrairAcaoPainelCallback(dadosCallback, out acaoControle);
    public static bool EhAcaoPainelConfirmavel(string? acao) => CatalogoComandosTelegram.EhAcaoPainelConfirmavel(acao);
    public static bool TentarExtrairMidiaPainelCallback(string? dadosCallback, out string textoCompleto, out string comandoNormalizado) =>
        CatalogoComandosTelegram.TentarExtrairMidiaPainelCallback(dadosCallback, out textoCompleto, out comandoNormalizado);
    public static bool TentarExtrairConfirmacaoCallback(string? dadosCallback, out string token, out string acaoControle) => CatalogoComandosTelegram.TentarExtrairConfirmacaoCallback(dadosCallback, out token, out acaoControle);
    public static bool TentarExtrairCancelamentoCallback(string? dadosCallback, out string token) => CatalogoComandosTelegram.TentarExtrairCancelamentoCallback(dadosCallback, out token);
    public static bool TentarExtrairCancelarContagemCallback(string? dadosCallback, out bool origemPainel) => CatalogoComandosTelegram.TentarExtrairCancelarContagemCallback(dadosCallback, out origemPainel);

    public Task<string> ProcessarCallbackAsync(
        string? dadosCallback, StatusVinculoTelegram statusVinculo, int quantidadeAgendamentosPreservados, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(statusVinculo);
        return _telemetria.ProcessarCallbackAsync(dadosCallback, statusVinculo, quantidadeAgendamentosPreservados, cancellationToken);
    }

    public string ProcessarCallback(string? dadosCallback, StatusVinculoTelegram statusVinculo, int quantidadeAgendamentosPreservados)
    {
        ArgumentNullException.ThrowIfNull(statusVinculo);
        return _telemetria.ProcessarCallback(dadosCallback, statusVinculo, quantidadeAgendamentosPreservados);
    }

    public async Task<string> ProcessarComandoTextoAsync(
        string? textoCompleto,
        string comandoNormalizado,
        StatusVinculoTelegram statusVinculo,
        int quantidadeAgendamentosPreservados,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(statusVinculo);

        var partes = (textoCompleto ?? string.Empty).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var argumentos = partes.Length > 1 ? partes[1..] : [];

        if (comandoNormalizado == "/avisos")
        {
            return _historicoEAvisos.ProcessarComandoAvisos(argumentos);
        }

        var resposta = await _energia.TentarProcessarComandoTextoAsync(comandoNormalizado, argumentos, cancellationToken).ConfigureAwait(false)
            ?? await _apps.TentarProcessarComandoTextoAsync(comandoNormalizado, argumentos, cancellationToken).ConfigureAwait(false)
            ?? _agendamentos.TentarProcessarComandoTexto(comandoNormalizado, argumentos);

        return resposta ?? await ProcessarComandoAsync(comandoNormalizado, statusVinculo, quantidadeAgendamentosPreservados, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> ExecutarControleConfirmadoAsync(
        string acaoControle,
        StatusVinculoTelegram statusVinculo,
        int quantidadeAgendamentosPreservados,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(statusVinculo);

        var acaoNormalizada = (acaoControle ?? string.Empty).Trim().ToLowerInvariant();
        if (acaoNormalizada is not ("apagar_tela_simulada" or "reacender_tela_simulada" or "consultar_sessao" or "teste_controle")
            && CatalogoComandosTelegram.AcoesControleCatalogo.Contains(acaoNormalizada))
        {
            ControleConfirmadoExecutado?.Invoke(acaoNormalizada);
        }

        var resposta = await _energia.TentarExecutarControleConfirmadoAsync(acaoNormalizada, cancellationToken).ConfigureAwait(false)
            ?? await _apps.TentarExecutarControleConfirmadoAsync(acaoNormalizada, cancellationToken).ConfigureAwait(false)
            ?? await _agendamentos.TentarExecutarControleConfirmadoAsync(acaoNormalizada, statusVinculo, cancellationToken).ConfigureAwait(false);

        return resposta ?? ExecutarControleConfirmado(acaoNormalizada, statusVinculo, quantidadeAgendamentosPreservados);
    }

    public string ExecutarControleConfirmado(string acaoControle, StatusVinculoTelegram statusVinculo, int quantidadeAgendamentosPreservados)
    {
        ArgumentNullException.ThrowIfNull(statusVinculo);

        var acaoNormalizada = (acaoControle ?? string.Empty).Trim().ToLowerInvariant();
        if (CatalogoComandosTelegram.AcoesControleCatalogo.Contains(acaoNormalizada))
        {
            ControleConfirmadoExecutado?.Invoke(acaoNormalizada);
        }

        return acaoNormalizada switch
        {
            "apagar_tela_simulada" =>
                $"Controle confirmado e registrado em modo simulado: apagar tela (sessão v{statusVinculo.VersaoSessao}; {quantidadeAgendamentosPreservados} agendamento(s) preservado(s)).",
            "reacender_tela_simulada" =>
                $"Controle confirmado e registrado em modo simulado: reacender tela (sessão v{statusVinculo.VersaoSessao}; {quantidadeAgendamentosPreservados} agendamento(s) preservado(s)).",
            "consultar_sessao" =>
                $"Consulta de sessão confirmada (sessão v{statusVinculo.VersaoSessao}, proprietário ID {statusVinculo.ProprietarioUserId}).",
            "teste_controle" =>
                $"Controle de teste confirmado e executado em modo simulado (sessão v{statusVinculo.VersaoSessao}).",
            _ => "Ação de controle não reconhecida na versão atual."
        };
    }

    public static bool TentarObterAcaoCriticaPorComando(string? comandoNormalizado, out string acaoControle) => CatalogoComandosTelegram.TentarObterAcaoCriticaPorComando(comandoNormalizado, out acaoControle);
    public static bool TentarObterAcaoCriticaPorTextoCompleto(string? textoCompleto, string comandoNormalizado, out string acaoControle) => CatalogoComandosTelegram.TentarObterAcaoCriticaPorTextoCompleto(textoCompleto, comandoNormalizado, out acaoControle);
    public Task<string?> ObterAvisoContextualConfirmacaoAsync(string acaoControle, CancellationToken cancellationToken = default) => _apps.ObterAvisoContextualConfirmacaoAsync(acaoControle, cancellationToken);
    public static bool EhComandoTextoMutavel(string? comandoNormalizado) => CatalogoComandosTelegram.EhComandoTextoMutavel(comandoNormalizado);
    public static bool EhAcaoControleSuportada(string? acaoControle) => CatalogoComandosTelegram.EhAcaoControleSuportada(acaoControle);
    public static string ObterNomeAcaoSeguraParaLog(string? acaoControle) => CatalogoComandosTelegram.ObterNomeAcaoSeguraParaLog(acaoControle);
    public static string ObterCategoriaSeguraCallback(string? dadosCallback) => CatalogoComandosTelegram.ObterCategoriaSeguraCallback(dadosCallback);
    public static string ObterNomeComandoSeguroParaLog(string? textoMensagem) => CatalogoComandosTelegram.ObterNomeComandoSeguroParaLog(textoMensagem);
    public static string ObterRotuloAcaoControlePtBr(string acaoControle) => CatalogoComandosTelegram.ObterRotuloAcaoControlePtBr(acaoControle);

    public Task<bool> ConsultarHibernacaoDisponivelPainelAsync(CancellationToken cancellationToken = default) =>
        _energia.ConsultarHibernacaoDisponivelPainelAsync(cancellationToken);
    public bool ModoAutonomoAtivoPainel() => _energia.ModoAutonomoAtivoPainel();
    public bool PossuiContagemEnergiaAtiva() => _energia.PossuiContagemAtiva();
    public (bool Cancelada, string MensagemPtBr) CancelarContagemEnergia() => _energia.CancelarContagemPainel();
    public string DescreverEnergiaPainel(bool? hibernacaoDisponivel = null) => _energia.DescreverEnergiaPainel(hibernacaoDisponivel);
    public string DescreverTelaPainel() => _energia.DescreverTelaPainel();
    public string DescreverHistoricoPainel() => _historicoEAvisos.DescreverHistoricoPainel();
    public Task<(string TextoPtBr, IReadOnlyList<AcaoAplicativoPainel> Acoes)> MontarAppsPainelAsync(CancellationToken cancellationToken = default) =>
        _apps.MontarAppsPainelAsync(cancellationToken);
    public IReadOnlyList<(string Id, string Nome)> ListarPerfisPainel() => _energia.ListarPerfisPainel();
    public IReadOnlyList<(string Id, string Descricao)> ListarAgendamentosCancelaveisPainel() => _agendamentos.ListarAgendamentosCancelaveisPainel();

    public Task<PreparoControleAgendamento?> PrepararConfirmacaoAgendamentoAsync(
        string? textoCompleto, string comandoNormalizado, long usuarioId, CancellationToken cancellationToken = default) =>
        _agendamentos.PrepararConfirmacaoAgendamentoAsync(textoCompleto, comandoNormalizado, usuarioId, cancellationToken);
}
