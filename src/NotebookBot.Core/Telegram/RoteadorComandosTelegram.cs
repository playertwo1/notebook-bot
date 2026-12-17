using System.Globalization;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Roteador base de comandos em pt-BR para as fases N2/N3/N4/N5 (D3, D5, D6, D7, D11, D17, D18, D21).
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

    private readonly IAgregadorTelemetria? _agregadorTelemetria;
    private readonly IControleTela? _controleTela;
    private readonly GerenciadorModosEnergia? _gerenciadorModos;
    private readonly GerenciadorPerfisEnergia? _gerenciadorPerfis;
    private readonly GerenciadorAcoesEnergia? _gerenciadorAcoes;
    private readonly GerenciadorAplicativosEAgentes? _gerenciadorAplicativos;
    private readonly GerenciadorAgendamentosProtegidos? _gerenciadorAgendamentos;
    private readonly ComandosHistoricoTelegram? _comandosHistorico;
    private readonly ComandosAvisosTelegram? _comandosAvisos;
    private readonly ProvedorOpcoesHistorico? _provedorOpcoesHistorico;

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
        _comandosAvisos = central is null ? null : new ComandosAvisosTelegram(central);
        _comandosHistorico = analiticoHistorico is null
            ? null
            : new ComandosHistoricoTelegram(analiticoHistorico, relogio ?? new RelogioSistema(), () => TimeZoneInfo.Local);
        _provedorOpcoesHistorico = provedorOpcoesHistorico;
        _agregadorTelemetria = agregadorTelemetria;
        _controleTela = controleTela;
        _gerenciadorModos = gerenciadorModos;
        _gerenciadorPerfis = gerenciadorPerfis;
        _gerenciadorAcoes = gerenciadorAcoes;
        _gerenciadorAplicativos = gerenciadorAplicativos;
        _gerenciadorAgendamentos = gerenciadorAgendamentos;
    }

    private static readonly HashSet<string> AcoesControleCatalogo = new(StringComparer.Ordinal)
    {
        "apagar_tela_simulada",
        "reacender_tela_simulada",
        "consultar_sessao",
        "teste_controle",
        "apagar_tela",
        "reacender_tela",
        "bloquear_sessao",
        "suspender_sistema",
        "hibernar_sistema",
        "reiniciar_sistema",
        "desligar_sistema"
    };

    private static readonly HashSet<string> ComandosConhecidos = new(StringComparer.Ordinal)
    {
        "/ajuda",
        "/menu",
        "/status",
        "/statuscompleto",
        "/testeconexao",
        "/ping",
        "/start",
        "/vincular",
        "/apagartela",
        "/reacendertela",
        "/bloquear",
        "/brilho",
        "/tempovideo",
        "/tampa",
        "/autonomo",
        "/transporte",
        "/economico",
        "/equilibrado",
        "/desempenho",
        "/modoia",
        "/noturno",
        "/servidor",
        "/inteligente",
        "/perfis",
        "/suspender",
        "/hibernar",
        "/reiniciar",
        "/desligar",
        "/cancelar",
        "/apps",
        "/abrir",
        "/fechar",
        "/reiniciarapp",
        "/favoritos",
        "/grupos",
        "/agentes",
        "/cotas",
        "/agendarapp",
        "/inicializacao",
        "/agendar",
        "/agendamentos",
        "/cancelaragendamento",
        "/autorizar",
        "/grafico",
        "/relatorio",
        "/exportar",
        "/avisos",
        "/tarifa",
        "/painel"
    };

    public event Action<string>? ControleConfirmadoExecutado;

    /// <summary>Comandos de leitura que respondem com foto ou documento (N7.6). Passam pelo gateway como os demais.</summary>
    public static bool EhComandoHistorico(string? comandoNormalizado) => ComandosHistoricoTelegram.EhComando(comandoNormalizado);

    public Task<RespostaMidiaTelegram> ProcessarComandoHistoricoAsync(
        string? textoCompleto,
        string comandoNormalizado,
        CancellationToken cancellationToken = default)
    {
        if (_comandosHistorico is null)
        {
            return Task.FromResult(new RespostaMidiaTelegram("Histórico local não configurado neste serviço. Nada foi enviado.", []));
        }

        return _comandosHistorico.ProcessarAsync(textoCompleto, comandoNormalizado, cancellationToken);
    }

    /// <summary>Comando /tarifa: consulta ou define a tarifa R$/kWh do histórico (N7 pendência P1), gravada em disco.</summary>
    public static bool EhComandoTarifa(string? comandoNormalizado) => comandoNormalizado is "/tarifa";

    public string ProcessarComandoTarifa(string? textoCompleto)
    {
        if (_provedorOpcoesHistorico is null)
        {
            return "Histórico local não configurado neste serviço. Nada foi alterado.";
        }

        var argumentos = (textoCompleto ?? string.Empty)
            .Trim()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .ToArray();

        var cultura = CultureInfo.GetCultureInfo("pt-BR");
        var atual = _provedorOpcoesHistorico.Atual.TarifaKwhReais;
        if (argumentos.Length == 0)
        {
            return $"Tarifa atual: R$ {atual.ToString("0.00", cultura)} por kWh (usada no custo estimado do histórico).";
        }

        if (argumentos.Length > 1 || !TentarInterpretarTarifa(argumentos[0], out var valor))
        {
            return "Uso: /tarifa [valor em reais por kWh, ex.: 0,85]";
        }

        if (valor < RepositorioConfiguracaoHistorico.TarifaMinimaReais || valor > RepositorioConfiguracaoHistorico.TarifaMaximaReais)
        {
            return "A tarifa deve estar entre 0,01 e 10,00 R$/kWh. Nada foi alterado.";
        }

        try
        {
            _provedorOpcoesHistorico.DefinirTarifa(valor);
            return $"Tarifa definida: R$ {valor.ToString("0.00", cultura)} por kWh. Gravada e válida a partir de agora.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Não foi possível gravar a tarifa agora; a tarifa anterior (R$ {atual.ToString("0.00", cultura)}/kWh) continua valendo.";
        }
    }

    /// <summary>Aceita "0,85" ou "0.85"; sem separador de milhar, para não confundir "0.85" com 85.</summary>
    private static bool TentarInterpretarTarifa(string texto, out decimal valor)
    {
        var normalizado = texto.Replace(',', '.');
        return decimal.TryParse(normalizado, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out valor);
    }

    public async Task<string> ProcessarComandoAsync(
        string comandoNormalizado,
        StatusVinculoTelegram statusVinculo,
        int quantidadeAgendamentosPreservados,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(statusVinculo);

        if (comandoNormalizado is "/status" or "/statuscompleto" && _agregadorTelemetria is not null)
        {
            var snapshot = await _agregadorTelemetria.ColetarAgoraAsync(cancellationToken).ConfigureAwait(false);
            return comandoNormalizado == "/statuscompleto"
                ? FormatadorPainelTelemetria.FormatarStatusCompleto(statusVinculo, quantidadeAgendamentosPreservados, snapshot)
                : FormatadorPainelTelemetria.FormatarStatusResumido(statusVinculo, quantidadeAgendamentosPreservados, snapshot);
        }

        if (comandoNormalizado is "/apps" or "/agentes" or "/cotas" or "/agendamentos")
        {
            return await ProcessarComandoTextoAsync(comandoNormalizado, comandoNormalizado, statusVinculo, quantidadeAgendamentosPreservados, cancellationToken)
                .ConfigureAwait(false);
        }

        return ProcessarComando(comandoNormalizado, statusVinculo, quantidadeAgendamentosPreservados);
    }

    public string ProcessarComando(
        string comandoNormalizado,
        StatusVinculoTelegram statusVinculo,
        int quantidadeAgendamentosPreservados)
    {
        ArgumentNullException.ThrowIfNull(statusVinculo);

        return comandoNormalizado switch
        {
            "/ajuda" or "/menu" => MontarMenuAjuda(),
            "/status" => _agregadorTelemetria is not null
                ? FormatadorPainelTelemetria.FormatarStatusResumido(statusVinculo, quantidadeAgendamentosPreservados, _agregadorTelemetria.UltimoSnapshot)
                : MontarResumoStatus(statusVinculo, quantidadeAgendamentosPreservados),
            "/statuscompleto" => FormatadorPainelTelemetria.FormatarStatusCompleto(
                statusVinculo,
                quantidadeAgendamentosPreservados,
                _agregadorTelemetria?.UltimoSnapshot),
            "/testeconexao" or "/ping" =>
                $"Conexão ativa com o {IdentidadeProduto.NomeProduto}. Canal privado autenticado (sessão v{statusVinculo.VersaoSessao}).",
            _ => "Comando não reconhecido. Envie /ajuda para listar os comandos disponíveis."
        };
    }

    public static bool EhCallbackNavegacaoPainel(string? dadosCallback)
    {
        var normalizado = (dadosCallback ?? string.Empty).Trim().ToLowerInvariant();
        return normalizado is "atualizar_status" or "status" or "statuscompleto" or "teste_conexao" or "ping" or "ajuda" or "menu" or "painel"
            || normalizado.StartsWith("navegar:", StringComparison.Ordinal);
    }

    public static bool TentarExtrairAcaoControleCallback(string? dadosCallback, out string acaoControle)
    {
        acaoControle = string.Empty;
        if (string.IsNullOrWhiteSpace(dadosCallback))
        {
            return false;
        }

        var normalizado = dadosCallback.Trim().ToLowerInvariant();
        if (!normalizado.StartsWith(PrefixoControleCallback, StringComparison.Ordinal))
        {
            return false;
        }

        var acao = normalizado[PrefixoControleCallback.Length..].Trim();
        if (!AcoesControleCatalogo.Contains(acao))
        {
            return false;
        }

        acaoControle = acao;
        return true;
    }

    /// <summary>
    /// Ação de controle pedida por um botão do painel (<c>painel:acao:&lt;acao&gt;</c>). Não executa nada: o gateway
    /// transforma em confirmação de uso único de 60 s, como os botões <c>controle:</c>.
    /// </summary>
    public static bool TentarExtrairAcaoPainelCallback(string? dadosCallback, out string acaoControle)
    {
        acaoControle = string.Empty;
        if (string.IsNullOrWhiteSpace(dadosCallback))
        {
            return false;
        }

        var normalizado = dadosCallback.Trim().ToLowerInvariant();
        if (!normalizado.StartsWith(PrefixoAcaoPainel, StringComparison.Ordinal))
        {
            return false;
        }

        var acao = normalizado[PrefixoAcaoPainel.Length..].Trim();
        if (!EhAcaoPainelConfirmavel(acao))
        {
            return false;
        }

        acaoControle = acao;
        return true;
    }

    /// <summary>Controle por botão (catálogo <c>controle:</c>) ou por botão do painel (<c>painel:acao:</c>).</summary>
    public static bool TentarExtrairAcaoDeControleCallback(string? dadosCallback, out string acaoControle)
    {
        return TentarExtrairAcaoControleCallback(dadosCallback, out acaoControle)
            || TentarExtrairAcaoPainelCallback(dadosCallback, out acaoControle);
    }

    /// <summary>
    /// Atalho de leitura do painel Histórico (<c>painel:midia:&lt;atalho&gt;</c>). Não altera estado nem pede confirmação;
    /// o gateway envia o relatório, gráfico PNG ou arquivo CSV/PDF usando o mesmo pipeline de /relatorio, /grafico e /exportar.
    /// </summary>
    public static bool TentarExtrairMidiaPainelCallback(
        string? dadosCallback,
        out string textoCompleto,
        out string comandoNormalizado)
    {
        textoCompleto = string.Empty;
        comandoNormalizado = string.Empty;
        if (string.IsNullOrWhiteSpace(dadosCallback))
        {
            return false;
        }

        var normalizado = dadosCallback.Trim().ToLowerInvariant();
        if (!normalizado.StartsWith(PrefixoMidiaPainel, StringComparison.Ordinal))
        {
            return false;
        }

        var atalho = normalizado[PrefixoMidiaPainel.Length..].Trim();
        (textoCompleto, comandoNormalizado) = atalho switch
        {
            "relatorio_hoje" => ("/relatorio hoje", "/relatorio"),
            "relatorio_7d" => ("/relatorio 7d", "/relatorio"),
            "grafico_cpu_hoje" => ("/grafico cpu hoje", "/grafico"),
            "grafico_bateria_hoje" => ("/grafico bateria hoje", "/grafico"),
            "exportar_pdf_7d" => ("/exportar pdf 7d", "/exportar"),
            "exportar_csv_7d" => ("/exportar csv 7d", "/exportar"),
            _ => (string.Empty, string.Empty)
        };

        return !string.IsNullOrEmpty(comandoNormalizado);
    }

    /// <summary>Ações do painel que exigem confirmação (perfil, app, tampa, modo autônomo e cancelamento de agendamento).</summary>
    public static bool EhAcaoPainelConfirmavel(string? acao)
    {
        var normalizada = (acao ?? string.Empty).Trim().ToLowerInvariant();
        if (normalizada.Length > 32)
        {
            return false;
        }

        return normalizada is AcaoAutonomoAtivar or AcaoAutonomoSair
                or AcaoTampaTomadaContinuar or AcaoTampaTomadaSuspender
                or AcaoTampaBateriaSuspender or AcaoTampaBateriaContinuar
            || normalizada.StartsWith(PrefixoAplicarPerfil, StringComparison.Ordinal) && normalizada.Length > PrefixoAplicarPerfil.Length
            || normalizada.StartsWith(PrefixoAbrirApp, StringComparison.Ordinal) && normalizada.Length > PrefixoAbrirApp.Length
            || normalizada.StartsWith("fechar_app_", StringComparison.Ordinal) && normalizada.Length > "fechar_app_".Length
            || normalizada.StartsWith(PrefixoCancelarAgendamento, StringComparison.Ordinal) && normalizada.Length > PrefixoCancelarAgendamento.Length;
    }

    public static bool TentarExtrairConfirmacaoCallback(
        string? dadosCallback,
        out string token,
        out string acaoControle)
    {
        token = string.Empty;
        acaoControle = string.Empty;
        if (string.IsNullOrWhiteSpace(dadosCallback))
        {
            return false;
        }

        var normalizado = dadosCallback.Trim().ToLowerInvariant();
        if (!normalizado.StartsWith(PrefixoConfirmacaoCallback, StringComparison.Ordinal))
        {
            return false;
        }

        var resto = normalizado[PrefixoConfirmacaoCallback.Length..];
        var partes = resto.Split(':', 2, StringSplitOptions.TrimEntries);
        if (partes.Length != 2 || string.IsNullOrWhiteSpace(partes[0]) || string.IsNullOrWhiteSpace(partes[1]))
        {
            return false;
        }

        token = partes[0];
        acaoControle = partes[1];
        return true;
    }

    public static bool TentarExtrairCancelamentoCallback(string? dadosCallback, out string token)
    {
        token = string.Empty;
        if (string.IsNullOrWhiteSpace(dadosCallback))
        {
            return false;
        }

        var normalizado = dadosCallback.Trim().ToLowerInvariant();
        if (!normalizado.StartsWith(PrefixoCancelamentoCallback, StringComparison.Ordinal))
        {
            return false;
        }

        token = normalizado[PrefixoCancelamentoCallback.Length..].Trim();
        return !string.IsNullOrWhiteSpace(token);
    }

    public async Task<string> ProcessarCallbackAsync(
        string? dadosCallback,
        StatusVinculoTelegram statusVinculo,
        int quantidadeAgendamentosPreservados,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(statusVinculo);

        var normalizado = (dadosCallback ?? string.Empty).Trim().ToLowerInvariant();
        if (normalizado is "atualizar_status" or "status" or "statuscompleto" && _agregadorTelemetria is not null)
        {
            var snapshot = await _agregadorTelemetria.ColetarAgoraAsync(cancellationToken).ConfigureAwait(false);
            return normalizado == "statuscompleto"
                ? FormatadorPainelTelemetria.FormatarStatusCompleto(statusVinculo, quantidadeAgendamentosPreservados, snapshot)
                : FormatadorPainelTelemetria.FormatarStatusResumido(statusVinculo, quantidadeAgendamentosPreservados, snapshot);
        }

        return ProcessarCallback(dadosCallback, statusVinculo, quantidadeAgendamentosPreservados);
    }

    public string ProcessarCallback(
        string? dadosCallback,
        StatusVinculoTelegram statusVinculo,
        int quantidadeAgendamentosPreservados)
    {
        ArgumentNullException.ThrowIfNull(statusVinculo);

        var normalizado = (dadosCallback ?? string.Empty).Trim().ToLowerInvariant();
        return normalizado switch
        {
            "atualizar_status" or "status" => _agregadorTelemetria is not null
                ? FormatadorPainelTelemetria.FormatarStatusResumido(statusVinculo, quantidadeAgendamentosPreservados, _agregadorTelemetria.UltimoSnapshot)
                : MontarResumoStatus(statusVinculo, quantidadeAgendamentosPreservados),
            "statuscompleto" => FormatadorPainelTelemetria.FormatarStatusCompleto(
                statusVinculo,
                quantidadeAgendamentosPreservados,
                _agregadorTelemetria?.UltimoSnapshot),
            "teste_conexao" or "ping" =>
                $"Teste de conexão OK ({IdentidadeProduto.NomeProduto}, sessão v{statusVinculo.VersaoSessao}).",
            "ajuda" or "menu" or "painel" => MontarMenuAjuda(),
            var nav when nav.StartsWith("navegar:", StringComparison.Ordinal) =>
                MontarMenuAjuda(),
            _ => "Ação de botão não reconhecida na versão atual."
        };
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

        switch (comandoNormalizado)
        {
            case "/apagartela":
                if (_controleTela is null) return "Controle de tela não configurado.";
                return (await _controleTela.ApagarTelaSemBloquearAsync(cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case "/reacendertela":
                if (_controleTela is null) return "Controle de tela não configurado.";
                return (await _controleTela.ReacenderTelaAsync(cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case "/brilho":
                if (_controleTela is null) return "Controle de tela não configurado.";
                if (argumentos.Length != 1 || !int.TryParse(argumentos[0].TrimEnd('%'), out var brilho))
                {
                    return "Uso: /brilho <0-100>";
                }

                return (await _controleTela.AjustarBrilhoAsync(brilho, cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case "/tempovideo":
                if (_controleTela is null) return "Controle de tela não configurado.";
                if (argumentos.Length is < 1 or > 2 || !int.TryParse(argumentos[0], out var segAc))
                {
                    return "Uso: /tempovideo <segundos_tomada> [segundos_bateria]";
                }

                var segDc = segAc;
                if (argumentos.Length == 2 && !int.TryParse(argumentos[1], out segDc))
                {
                    return "Uso: /tempovideo <segundos_tomada> [segundos_bateria]";
                }

                return (await _controleTela.DefinirTempoDesligamentoVideoAsync(segAc, segDc, cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case "/tampa":
                return await ProcessarComandoTampaAsync(argumentos, cancellationToken).ConfigureAwait(false);

            case "/autonomo":
                return await ProcessarComandoAutonomoAsync(argumentos, cancellationToken).ConfigureAwait(false);

            case "/transporte":
                if (_gerenciadorModos is null) return "Gerenciador de modos de energia não configurado.";
                var preferirHibernacao = argumentos.Any(a => a.Equals("hibernar", StringComparison.OrdinalIgnoreCase));
                return (await _gerenciadorModos.AtivarModoTransporteAsync(preferirHibernacao, cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case "/economico":
            case "/equilibrado":
            case "/desempenho":
            case "/modoia":
            case "/noturno":
            case "/servidor":
                if (_gerenciadorPerfis is null) return "Gerenciador de perfis não configurado.";
                return (await _gerenciadorPerfis.AplicarPerfilAsync(comandoNormalizado, origemAutomatica: false, cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case "/inteligente":
                if (_gerenciadorPerfis is null) return "Gerenciador de perfis não configurado.";
                return _gerenciadorPerfis.ReativarInteligente().MensagemPtBr;

            case "/avisos":
                return _comandosAvisos is null ? "Central de avisos não configurada." : _comandosAvisos.Processar(argumentos);

            case "/perfis":
                return await ProcessarComandoPerfisAsync(argumentos, cancellationToken).ConfigureAwait(false);

            case "/cancelar":
                if (_gerenciadorAcoes is null) return "Gerenciador de ações de energia não configurado.";
                return _gerenciadorAcoes.CancelarContagem().MensagemPtBr;

            case "/apps":
                return await ProcessarComandoAppsAsync(cancellationToken).ConfigureAwait(false);

            case "/abrir":
                return await ProcessarComandoAbrirAppAsync(argumentos, cancellationToken).ConfigureAwait(false);

            case "/fechar":
                return await ProcessarComandoFecharAppAsync(argumentos).ConfigureAwait(false);

            case "/reiniciarapp":
                return await ProcessarComandoReiniciarAppAsync(argumentos).ConfigureAwait(false);

            case "/favoritos":
                return await ProcessarComandoFavoritosAsync(argumentos, cancellationToken).ConfigureAwait(false);

            case "/grupos":
                return await ProcessarComandoGruposAsync(argumentos, cancellationToken).ConfigureAwait(false);

            case "/agentes":
                return await ProcessarComandoAgentesAsync(cancellationToken).ConfigureAwait(false);

            case "/cotas":
                return await ProcessarComandoCotasAsync(cancellationToken).ConfigureAwait(false);

            case "/agendarapp":
                return ProcessarComandoAgendarApp(argumentos);

            case "/agendar":
            case "/autorizar":
                return "Esta ação exige a confirmação crítica de uso único (60 s) e só é executada pelo canal do Telegram. Nada foi alterado.";

            case "/agendamentos":
                return ProcessarComandoAgendamentos();

            case "/cancelaragendamento":
                return ProcessarComandoCancelarAgendamento(argumentos);

            case "/inicializacao":
                return ProcessarComandoInicializacao(argumentos);

            default:
                return await ProcessarComandoAsync(comandoNormalizado, statusVinculo, quantidadeAgendamentosPreservados, cancellationToken)
                    .ConfigureAwait(false);
        }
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
            && AcoesControleCatalogo.Contains(acaoNormalizada))
        {
            ControleConfirmadoExecutado?.Invoke(acaoNormalizada);
        }

        switch (acaoNormalizada)
        {
            case "apagar_tela":
                return _controleTela is not null
                    ? (await _controleTela.ApagarTelaSemBloquearAsync(cancellationToken).ConfigureAwait(false)).MensagemPtBr
                    : "Controle de tela não configurado.";

            case "reacender_tela":
                return _controleTela is not null
                    ? (await _controleTela.ReacenderTelaAsync(cancellationToken).ConfigureAwait(false)).MensagemPtBr
                    : "Controle de tela não configurado.";

            case "bloquear_sessao":
                return _controleTela is not null
                    ? (await _controleTela.BloquearSessaoAsync(cancellationToken).ConfigureAwait(false)).MensagemPtBr
                    : "Controle de tela não configurado.";

            case "suspender_sistema":
                return _gerenciadorAcoes is not null
                    ? (await _gerenciadorAcoes.ExecutarAcaoImediataAsync(TipoAcaoEnergiaCritica.Suspender, cancellationToken).ConfigureAwait(false)).MensagemPtBr
                    : "Gerenciador de ações de energia não configurado.";

            case "hibernar_sistema":
                return _gerenciadorAcoes is not null
                    ? (await _gerenciadorAcoes.ExecutarAcaoImediataAsync(TipoAcaoEnergiaCritica.Hibernar, cancellationToken).ConfigureAwait(false)).MensagemPtBr
                    : "Gerenciador de ações de energia não configurado.";

            case "reiniciar_sistema":
                if (_gerenciadorAcoes is null) return "Gerenciador de ações de energia não configurado.";
                return (await _gerenciadorAcoes.IniciarContagemRegressivaAsync(
                    TipoAcaoEnergiaCritica.Reiniciar,
                    _gerenciadorPerfis?.PerfilAtivoId ?? "equilibrado",
                    _gerenciadorModos?.ObterEstadoAtual().ModoAutonomoAtivo ?? false,
                    cancellationToken).ConfigureAwait(false)).Resultado.MensagemPtBr;

            case "desligar_sistema":
                if (_gerenciadorAcoes is null) return "Gerenciador de ações de energia não configurado.";
                return (await _gerenciadorAcoes.IniciarContagemRegressivaAsync(
                    TipoAcaoEnergiaCritica.Desligar,
                    _gerenciadorPerfis?.PerfilAtivoId ?? "equilibrado",
                    _gerenciadorModos?.ObterEstadoAtual().ModoAutonomoAtivo ?? false,
                    cancellationToken).ConfigureAwait(false)).Resultado.MensagemPtBr;

            case "fechar_favoritos":
                if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
                return (await _gerenciadorAplicativos.FecharFavoritosAsync(confirmacaoRecenteValida: true, cancellationToken)
                    .ConfigureAwait(false)).MensagemPtBr;

            case var acaoApp when acaoApp.StartsWith("fechar_app_", StringComparison.Ordinal):
                if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
                return (await _gerenciadorAplicativos.FecharAplicativoAsync(
                    acaoApp["fechar_app_".Length..],
                    confirmacaoRecenteValida: true,
                    cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case var acaoReiniciar when acaoReiniciar.StartsWith("reiniciar_app_", StringComparison.Ordinal):
                if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
                return (await _gerenciadorAplicativos.ReiniciarAplicativoAsync(
                    acaoReiniciar["reiniciar_app_".Length..],
                    confirmacaoRecenteValida: true,
                    cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case var acaoGrupo when acaoGrupo.StartsWith("fechar_grupo_", StringComparison.Ordinal):
                if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
                return (await _gerenciadorAplicativos.FecharGrupoAsync(
                    acaoGrupo["fechar_grupo_".Length..],
                    confirmacaoRecenteValida: true,
                    cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case var acaoSemConf when acaoSemConf.StartsWith(PrefixoConfirmacaoOff, StringComparison.Ordinal):
                if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
                return _gerenciadorAplicativos.DefinirPoliticaAplicativo(
                    acaoSemConf[PrefixoConfirmacaoOff.Length..],
                    exigirConfirmacaoFechamento: false).MensagemPtBr;

            case var acaoCriar when acaoCriar.StartsWith(PrefixoAcaoAgendar, StringComparison.Ordinal):
                if (_gerenciadorAgendamentos is null) return "Agendador protegido não configurado.";
                return (await _gerenciadorAgendamentos.ConfirmarPropostaAsync(
                    acaoCriar[PrefixoAcaoAgendar.Length..],
                    statusVinculo.ProprietarioUserId ?? 0,
                    cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case var acaoAutorizar when acaoAutorizar.StartsWith(PrefixoAcaoAutorizar, StringComparison.Ordinal):
                if (_gerenciadorAgendamentos is null) return "Agendador protegido não configurado.";
                return (await _gerenciadorAgendamentos.AutorizarAsync(
                    acaoAutorizar[PrefixoAcaoAutorizar.Length..],
                    statusVinculo.ProprietarioUserId ?? 0,
                    cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case var acaoPerfil when acaoPerfil.StartsWith(PrefixoAplicarPerfil, StringComparison.Ordinal):
                if (_gerenciadorPerfis is null) return "Gerenciador de perfis não configurado.";
                return (await _gerenciadorPerfis.AplicarPerfilAsync(
                    acaoPerfil[PrefixoAplicarPerfil.Length..],
                    origemAutomatica: false,
                    cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case var acaoAbrir when acaoAbrir.StartsWith(PrefixoAbrirApp, StringComparison.Ordinal):
                if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
                return (await _gerenciadorAplicativos.AbrirAplicativoAsync(
                    acaoAbrir[PrefixoAbrirApp.Length..],
                    cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case var acaoCancelar when acaoCancelar.StartsWith(PrefixoCancelarAgendamento, StringComparison.Ordinal):
                if (_gerenciadorAgendamentos is null) return "Agendador protegido não configurado.";
                return _gerenciadorAgendamentos.Cancelar(acaoCancelar[PrefixoCancelarAgendamento.Length..]).MensagemPtBr;

            case AcaoAutonomoAtivar:
                if (_gerenciadorModos is null) return "Gerenciador de modos de energia não configurado.";
                return (await _gerenciadorModos.AtivarModoAutonomoAsync(duracao: null, cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case AcaoAutonomoSair:
                if (_gerenciadorModos is null) return "Gerenciador de modos de energia não configurado.";
                return (await _gerenciadorModos.SairModoAutonomoAsync(cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case AcaoTampaTomadaContinuar:
                if (_gerenciadorModos is null) return "Gerenciador de modos de energia não configurado.";
                return (await _gerenciadorModos.DefinirAcaoTampaExplicitaAsync(TipoAlimentacao.Tomada, AcaoTampa.ContinuarFuncionando, cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case AcaoTampaTomadaSuspender:
                if (_gerenciadorModos is null) return "Gerenciador de modos de energia não configurado.";
                return (await _gerenciadorModos.DefinirAcaoTampaExplicitaAsync(TipoAlimentacao.Tomada, AcaoTampa.Suspender, cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case AcaoTampaBateriaSuspender:
                if (_gerenciadorModos is null) return "Gerenciador de modos de energia não configurado.";
                return (await _gerenciadorModos.DefinirAcaoTampaExplicitaAsync(TipoAlimentacao.Bateria, AcaoTampa.Suspender, cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case AcaoTampaBateriaContinuar:
                if (_gerenciadorModos is null) return "Gerenciador de modos de energia não configurado.";
                return (await _gerenciadorModos.DefinirAcaoTampaExplicitaAsync(TipoAlimentacao.Bateria, AcaoTampa.ContinuarFuncionando, cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            default:
                return ExecutarControleConfirmado(acaoNormalizada, statusVinculo, quantidadeAgendamentosPreservados);
        }
    }

    public string ExecutarControleConfirmado(
        string acaoControle,
        StatusVinculoTelegram statusVinculo,
        int quantidadeAgendamentosPreservados)
    {
        ArgumentNullException.ThrowIfNull(statusVinculo);

        var acaoNormalizada = (acaoControle ?? string.Empty).Trim().ToLowerInvariant();
        if (AcoesControleCatalogo.Contains(acaoNormalizada))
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

    public static bool TentarObterAcaoCriticaPorComando(string? comandoNormalizado, out string acaoControle)
    {
        acaoControle = (comandoNormalizado ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "/bloquear" => "bloquear_sessao",
            "/suspender" => "suspender_sistema",
            "/hibernar" => "hibernar_sistema",
            "/reiniciar" => "reiniciar_sistema",
            "/desligar" => "desligar_sistema",
            _ => string.Empty
        };

        return !string.IsNullOrEmpty(acaoControle);
    }

    public static bool TentarObterAcaoCriticaPorTextoCompleto(
        string? textoCompleto,
        string comandoNormalizado,
        out string acaoControle)
    {
        if (TentarObterAcaoCriticaPorComando(comandoNormalizado, out acaoControle))
        {
            return true;
        }

        var partes = (textoCompleto ?? string.Empty).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var args = partes.Length > 1 ? partes[1..] : [];

        if (comandoNormalizado == "/fechar"
            && args.Length == 1
            && CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(args[0], out var appFechar))
        {
            acaoControle = $"fechar_app_{CatalogoAplicativosAutorizados.ObterDefinicao(appFechar)!.Slug}";
            return true;
        }

        if (comandoNormalizado == "/reiniciarapp"
            && args.Length == 1
            && CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(args[0], out var appReiniciar))
        {
            acaoControle = $"reiniciar_app_{CatalogoAplicativosAutorizados.ObterDefinicao(appReiniciar)!.Slug}";
            return true;
        }

        if (comandoNormalizado == "/favoritos"
            && args.Length == 1
            && args[0].Equals("fechar", StringComparison.OrdinalIgnoreCase))
        {
            acaoControle = "fechar_favoritos";
            return true;
        }

        if (comandoNormalizado == "/grupos"
            && args.Length == 2
            && args[0].Equals("fechar", StringComparison.OrdinalIgnoreCase)
            && GerenciadorAplicativosEAgentes.TentarNormalizarNomeGrupo(args[1], out var grupoNormalizado))
        {
            acaoControle = $"fechar_grupo_{grupoNormalizado}";
            return true;
        }

        if (comandoNormalizado == "/inicializacao"
            && args.Length == 3
            && args[1].Equals("confirmacao", StringComparison.OrdinalIgnoreCase)
            && args[2].Trim().ToLowerInvariant() is "off" or "nao" or "não" or "0" or "desativar"
            && CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(args[0], out var appSemConfirmacao))
        {
            acaoControle = $"{PrefixoConfirmacaoOff}{CatalogoAplicativosAutorizados.ObterDefinicao(appSemConfirmacao)!.Slug}";
            return true;
        }

        acaoControle = string.Empty;
        return false;
    }

    public async Task<string?> ObterAvisoContextualConfirmacaoAsync(
        string acaoControle,
        CancellationToken cancellationToken = default)
    {
        if (_gerenciadorAplicativos is null)
        {
            return null;
        }

        if (acaoControle is "desligar_sistema" or "reiniciar_sistema")
        {
            return await _gerenciadorAplicativos.GerarAlertaPreDesligamentoAsync(cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    public static bool EhComandoTextoMutavel(string? comandoNormalizado)
    {
        var cmd = (comandoNormalizado ?? string.Empty).Trim().ToLowerInvariant();
        return cmd is "/apagartela" or "/reacendertela" or "/bloquear" or "/brilho" or "/tempovideo"
            or "/tampa" or "/autonomo" or "/transporte"
            or "/economico" or "/equilibrado" or "/desempenho" or "/modoia" or "/noturno" or "/servidor" or "/inteligente" or "/perfis"
            or "/suspender" or "/hibernar" or "/reiniciar" or "/desligar" or "/cancelar"
            or "/abrir" or "/fechar" or "/reiniciarapp" or "/favoritos" or "/grupos" or "/agendarapp" or "/inicializacao"
            or "/agendar" or "/cancelaragendamento" or "/autorizar" or "/avisos";
    }

    public static bool EhAcaoControleSuportada(string? acaoControle)
    {
        if (string.IsNullOrWhiteSpace(acaoControle))
        {
            return false;
        }

        var normalizada = acaoControle.Trim().ToLowerInvariant();
        return AcoesControleCatalogo.Contains(normalizada)
            || normalizada == "fechar_favoritos"
            || normalizada.StartsWith("fechar_app_", StringComparison.Ordinal)
            || normalizada.StartsWith("reiniciar_app_", StringComparison.Ordinal)
            || normalizada.StartsWith("fechar_grupo_", StringComparison.Ordinal)
            || normalizada.StartsWith(PrefixoConfirmacaoOff, StringComparison.Ordinal)
            || normalizada.StartsWith(PrefixoAcaoAgendar, StringComparison.Ordinal)
            || normalizada.StartsWith(PrefixoAcaoAutorizar, StringComparison.Ordinal)
            || EhAcaoPainelConfirmavel(normalizada);
    }

    public static string ObterNomeAcaoSeguraParaLog(string? acaoControle)
    {
        if (string.IsNullOrWhiteSpace(acaoControle))
        {
            return "desconhecida";
        }

        var normalizada = acaoControle.Trim().ToLowerInvariant();
        return EhAcaoControleSuportada(normalizada) ? SanitizadorLogSeguro.SanitizarTexto(normalizada, 32) : "desconhecida";
    }

    public static string ObterCategoriaSeguraCallback(string? dadosCallback)
    {
        if (EhCallbackNavegacaoPainel(dadosCallback))
        {
            return "callback:navegacao";
        }

        if (TentarExtrairMidiaPainelCallback(dadosCallback, out _, out _))
        {
            return "callback:painel:midia";
        }

        if (dadosCallback is not null && dadosCallback.Trim().StartsWith(PrefixoPainel, StringComparison.OrdinalIgnoreCase)
            && !TentarExtrairAcaoPainelCallback(dadosCallback, out _))
        {
            return "callback:painel";
        }

        if (TentarExtrairAcaoControleCallback(dadosCallback, out var acaoControle))
        {
            return $"callback:controle:{acaoControle}";
        }

        if (TentarExtrairConfirmacaoCallback(dadosCallback, out _, out _))
        {
            return "callback:confirmacao";
        }

        if (TentarExtrairCancelamentoCallback(dadosCallback, out _))
        {
            return "callback:cancelamento";
        }

        return "callback";
    }

    public static string ObterNomeComandoSeguroParaLog(string? textoMensagem)
    {
        if (string.IsNullOrWhiteSpace(textoMensagem))
        {
            return "mensagem";
        }

        var primeiroToken = textoMensagem.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)[0];
        var semBot = primeiroToken.Split('@', 2)[0].Trim().ToLowerInvariant();

        if (ComandosConhecidos.Contains(semBot))
        {
            return semBot;
        }

        return semBot.StartsWith('/') ? "/comando_desconhecido" : "mensagem";
    }

    public static string ObterRotuloAcaoControlePtBr(string acaoControle)
    {
        return (acaoControle ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "apagar_tela_simulada" => "Apagar tela (simulado)",
            "reacender_tela_simulada" => "Reacender tela (simulado)",
            "consultar_sessao" => "Consultar sessão",
            "teste_controle" => "Teste de controle",
            "apagar_tela" => "Apagar tela sem bloquear",
            "reacender_tela" => "Reacender tela",
            "bloquear_sessao" => "Bloquear sessão do Windows",
            "suspender_sistema" => "Suspender notebook",
            "hibernar_sistema" => "Hibernar notebook",
            "reiniciar_sistema" => "Reiniciar notebook (contagem 30s)",
            "desligar_sistema" => "Desligar notebook (contagem 30s)",
            "fechar_favoritos" => "Fechar todos os aplicativos favoritos (normal)",
            var appFechar when appFechar.StartsWith("fechar_app_", StringComparison.Ordinal) =>
                $"Fechar aplicativo autorizado ({appFechar["fechar_app_".Length..]})",
            var appReiniciar when appReiniciar.StartsWith("reiniciar_app_", StringComparison.Ordinal) =>
                $"Reiniciar aplicativo autorizado ({appReiniciar["reiniciar_app_".Length..]})",
            var grupoFechar when grupoFechar.StartsWith("fechar_grupo_", StringComparison.Ordinal) =>
                $"Fechar grupo autorizado ({grupoFechar["fechar_grupo_".Length..]})",
            var semConf when semConf.StartsWith(PrefixoConfirmacaoOff, StringComparison.Ordinal) =>
                $"Desligar a exigência de confirmação de fechamento ({semConf[PrefixoConfirmacaoOff.Length..]})",
            var agendar when agendar.StartsWith(PrefixoAcaoAgendar, StringComparison.Ordinal) =>
                $"Criar agendamento protegido ({agendar[PrefixoAcaoAgendar.Length..]})",
            var autorizar when autorizar.StartsWith(PrefixoAcaoAutorizar, StringComparison.Ordinal) =>
                $"Autorizar execução agora do agendamento ({autorizar[PrefixoAcaoAutorizar.Length..]})",
            var aplicarPerfil when aplicarPerfil.StartsWith(PrefixoAplicarPerfil, StringComparison.Ordinal) =>
                $"Aplicar perfil de energia ({aplicarPerfil[PrefixoAplicarPerfil.Length..]})",
            var abrirApp when abrirApp.StartsWith(PrefixoAbrirApp, StringComparison.Ordinal) =>
                $"Abrir aplicativo autorizado ({abrirApp[PrefixoAbrirApp.Length..]})",
            var cancelarAg when cancelarAg.StartsWith(PrefixoCancelarAgendamento, StringComparison.Ordinal) =>
                $"Cancelar agendamento ({cancelarAg[PrefixoCancelarAgendamento.Length..]})",
            AcaoAutonomoAtivar => "Ativar modo autônomo",
            AcaoAutonomoSair => "Sair do modo autônomo",
            AcaoTampaTomadaContinuar => "Tampa na tomada: continuar funcionando",
            AcaoTampaTomadaSuspender => "Tampa na tomada: suspender",
            AcaoTampaBateriaSuspender => "Tampa na bateria: suspender",
            AcaoTampaBateriaContinuar => "Tampa na bateria: continuar funcionando",
            _ => "Ação de controle desconhecida"
        };
    }

    /// <summary>Consulta se a hibernação está disponível no Windows para exibir ou ocultar o botão no painel.</summary>
    public Task<bool> ConsultarHibernacaoDisponivelPainelAsync(CancellationToken cancellationToken = default)
    {
        return _gerenciadorAcoes is null
            ? Task.FromResult(false)
            : _gerenciadorAcoes.ConsultarHibernacaoDisponivelAsync(cancellationToken);
    }

    /// <summary>Indica se o modo autônomo está ativo para alternar o rótulo do botão no submenu Tela e tampa.</summary>
    public bool ModoAutonomoAtivoPainel() => _gerenciadorModos?.ObterEstadoAtual().ModoAutonomoAtivo ?? false;

    /// <summary>Resumo de energia do painel (perfil ativo, modos e disponibilidade de hibernação), só leitura.</summary>
    public string DescreverEnergiaPainel(bool? hibernacaoDisponivel = null)
    {
        var perfilId = _gerenciadorPerfis?.PerfilAtivoId ?? "não configurado";
        var nomePerfil = _gerenciadorPerfis?.ListarPerfis().FirstOrDefault(p => p.Id == perfilId)?.Nome ?? perfilId;
        var modos = _gerenciadorModos?.ObterEstadoAtual();
        var linhas = new List<string>
        {
            "Energia:",
            $"Perfil ativo: {nomePerfil}",
            $"Modo autônomo: {(modos?.ModoAutonomoAtivo == true ? "ativo" : "inativo")}",
            $"Modo transporte: {(modos?.ModoTransporteAtivo == true ? "ativo" : "inativo")}"
        };

        if (hibernacaoDisponivel == false)
        {
            linhas.Add("Hibernação indisponível no Windows (powercfg /a): o botão está oculto. O desligamento nunca substitui a hibernação.");
            linhas.Add("Desligar, reiniciar e suspender pedem confirmação de uso único (60 s) antes de qualquer efeito.");
        }
        else
        {
            linhas.Add("Desligar, reiniciar, suspender e hibernar pedem confirmação de uso único (60 s) antes de qualquer efeito.");
        }

        return string.Join(Environment.NewLine, linhas);
    }

    /// <summary>Resumo ao vivo de tela, tampa e modos autônomo/transporte para o painel, só leitura.</summary>
    public string DescreverTelaPainel()
    {
        var modos = _gerenciadorModos?.ObterEstadoAtual();
        var tampaTomada = FormatarAcaoTampaPainel(modos?.AcaoTampaTomadaAtual, _gerenciadorModos is not null);
        var tampaBateria = FormatarAcaoTampaPainel(modos?.AcaoTampaBateriaAtual, _gerenciadorModos is not null);

        var estadoAutonomo = modos?.ModoAutonomoAtivo == true
            ? modos.AutonomoExpiraEmUtc is { } expira
                ? $"ativo (expira às {TimeZoneInfo.ConvertTimeFromUtc(expira.UtcDateTime, TimeZoneInfo.Local).ToString("HH:mm", CultureInfo.GetCultureInfo("pt-BR"))})"
                : "ativo"
            : "inativo";

        var estadoTransporte = modos?.ModoTransporteAtivo == true ? "ativo" : "inativo";

        return string.Join(
            Environment.NewLine,
            [
                "Tela e tampa:",
                $"Tampa na tomada: {tampaTomada}",
                $"Tampa na bateria: {tampaBateria}",
                $"Modo autônomo: {estadoAutonomo}",
                $"Modo transporte: {estadoTransporte}",
                "Apagar a tela não bloqueia a sessão do Windows.",
                "Ações de tela, tampa e modo autônomo pedem confirmação de uso único (60 s)."
            ]);
    }

    /// <summary>Resumo ao vivo do histórico e relatórios para o painel, só leitura.</summary>
    public string DescreverHistoricoPainel()
    {
        var linhas = new List<string>
        {
            "Histórico e relatórios:",
            _comandosHistorico is not null
                ? "Histórico local: disponível."
                : "Histórico local: não configurado neste serviço."
        };

        if (_provedorOpcoesHistorico is not null)
        {
            var cultura = CultureInfo.GetCultureInfo("pt-BR");
            linhas.Add($"Tarifa atual: R$ {_provedorOpcoesHistorico.Atual.TarifaKwhReais.ToString("0.00", cultura)}/kWh (ajuste com /tarifa [valor]).");
        }

        linhas.Add("Toque em um botão abaixo para receber o relatório, gráfico PNG ou exportação direto no chat (leitura, sem confirmação).");
        linhas.Add("Outros períodos ou métricas: /relatorio, /grafico, /exportar.");
        return string.Join(Environment.NewLine, linhas);
    }

    private static string FormatarAcaoTampaPainel(AcaoTampa? acao, bool gerenciadorDisponivel) => acao switch
    {
        AcaoTampa.ContinuarFuncionando => "continuar funcionando",
        AcaoTampa.Suspender => "suspender",
        AcaoTampa.Hibernar => "hibernar",
        _ => gerenciadorDisponivel ? "padrão do Windows (não alterada)" : "não informada"
    };

    /// <summary>Perfis de energia para os botões do painel (id e nome).</summary>
    public IReadOnlyList<(string Id, string Nome)> ListarPerfisPainel()
    {
        return _gerenciadorPerfis is null
            ? []
            : _gerenciadorPerfis.ListarPerfis().Select(p => (p.Id, p.Nome)).ToArray();
    }

    /// <summary>Agendamentos ainda ativos (id curto e descrição) para os botões de cancelamento do painel.</summary>
    public IReadOnlyList<(string Id, string Descricao)> ListarAgendamentosCancelaveisPainel()
    {
        if (_gerenciadorAgendamentos is null)
        {
            return [];
        }

        return _gerenciadorAgendamentos.Listar()
            .Where(a => !a.EhTerminal)
            .Select(a => (a.IdCurto, _gerenciadorAgendamentos.DescreverCurto(a)))
            .ToArray();
    }

    private async Task<string> ProcessarComandoTampaAsync(string[] argumentos, CancellationToken cancellationToken)
    {
        if (_gerenciadorModos is null)
        {
            return "Gerenciador de modos de energia não configurado.";
        }

        if (argumentos.Length < 2)
        {
            return "Uso: /tampa <tomada|bateria> <continuar|suspender|hibernar>";
        }

        var alimentacao = argumentos[0].Trim().ToLowerInvariant() switch
        {
            "tomada" => (TipoAlimentacao?)TipoAlimentacao.Tomada,
            "bateria" => TipoAlimentacao.Bateria,
            _ => null
        };

        var acao = argumentos[1].Trim().ToLowerInvariant() switch
        {
            "continuar" => (AcaoTampa?)AcaoTampa.ContinuarFuncionando,
            "suspender" => AcaoTampa.Suspender,
            "hibernar" => AcaoTampa.Hibernar,
            _ => null
        };

        if (alimentacao is null || acao is null)
        {
            return "Parâmetros inválidos. Uso: /tampa <tomada|bateria> <continuar|suspender|hibernar>";
        }

        var res = await _gerenciadorModos.DefinirAcaoTampaExplicitaAsync(alimentacao.Value, acao.Value, cancellationToken)
            .ConfigureAwait(false);
        return res.MensagemPtBr;
    }

    private async Task<string> ProcessarComandoAutonomoAsync(string[] argumentos, CancellationToken cancellationToken)
    {
        if (_gerenciadorModos is null)
        {
            return "Gerenciador de modos de energia não configurado.";
        }

        if (argumentos.Length > 0 && argumentos[0].Equals("sair", StringComparison.OrdinalIgnoreCase))
        {
            return (await _gerenciadorModos.SairModoAutonomoAsync(cancellationToken).ConfigureAwait(false)).MensagemPtBr;
        }

        TimeSpan? duracao = null;
        if (argumentos.Length > 0)
        {
            if (!GerenciadorModosEnergia.TentarInterpretarDuracao(argumentos[0], out var parsed))
            {
                return "Duração inválida. Exemplos: /autonomo 4h, /autonomo 30m ou /autonomo sair.";
            }

            duracao = parsed;
        }

        return (await _gerenciadorModos.AtivarModoAutonomoAsync(duracao, cancellationToken).ConfigureAwait(false)).MensagemPtBr;
    }

    private async Task<string> ProcessarComandoPerfisAsync(string[] argumentos, CancellationToken cancellationToken)
    {
        if (_gerenciadorPerfis is null)
        {
            return "Gerenciador de perfis não configurado.";
        }

        if (argumentos.Length == 0 || argumentos[0].Equals("listar", StringComparison.OrdinalIgnoreCase))
        {
            var linhas = _gerenciadorPerfis.ListarPerfis()
                .Select(p => $"- {p.Id} ({p.Nome}): plano {p.PlanoEnergia}, brilho {p.BrilhoPercentual}%{(p.Id == _gerenciadorPerfis.PerfilAtivoId ? " [ATIVO]" : "")}");
            return $"Perfis disponíveis (precedência: {_gerenciadorPerfis.ModoPrecedencia}):{Environment.NewLine}{string.Join(Environment.NewLine, linhas)}";
        }

        var sub = argumentos[0].Trim().ToLowerInvariant();
        if (sub == "aplicar" && argumentos.Length >= 2)
        {
            return (await _gerenciadorPerfis.AplicarPerfilAsync(argumentos[1], origemAutomatica: false, cancellationToken).ConfigureAwait(false)).MensagemPtBr;
        }

        if (sub == "remover" && argumentos.Length >= 2)
        {
            return _gerenciadorPerfis.RemoverPerfilPersonalizado(argumentos[1]).MensagemPtBr;
        }

        if (sub is "criar" or "editar" && argumentos.Length >= 4)
        {
            var id = argumentos[1];
            if (!int.TryParse(argumentos[2].TrimEnd('%'), out var brilho))
            {
                return "Brilho inválido. Uso: /perfis criar <id> <0-100> <economico|equilibrado|desempenho>";
            }

            var plano = argumentos[3].Trim().ToLowerInvariant() switch
            {
                "economico" => (PlanoEnergiaBase?)PlanoEnergiaBase.Economico,
                "equilibrado" => PlanoEnergiaBase.Equilibrado,
                "desempenho" => PlanoEnergiaBase.Desempenho,
                _ => null
            };
            if (!plano.HasValue)
            {
                return "Plano inválido. Valores permitidos: economico, equilibrado ou desempenho.";
            }

            var novo = new PerfilEnergia(
                Id: id,
                Nome: id,
                EhPadraoSistema: false,
                BrilhoPercentual: brilho,
                PlanoEnergia: plano.Value,
                AppsPrioritarios: [],
                InibirSuspensao: argumentos.Any(a => a.Equals("inibir", StringComparison.OrdinalIgnoreCase)),
                AcaoTampaTomada: null,
                AcaoTampaBateria: null,
                ApagarTelaOciosa: argumentos.Any(a => a.Equals("apagartela", StringComparison.OrdinalIgnoreCase)),
                NivelNotificacao: NivelNotificacaoPerfil.Todas);

            return (sub == "criar"
                ? _gerenciadorPerfis.CriarPerfilPersonalizado(novo)
                : _gerenciadorPerfis.AtualizarPerfilPersonalizado(novo)).MensagemPtBr;
        }

        return "Uso: /perfis [listar | aplicar <id> | criar <id> <brilho> <plano> | editar <id> <brilho> <plano> | remover <id>]";
    }

    /// <summary>
    /// Monta o texto ao vivo e os botões contextuais do submenu Apps a partir de uma única consulta de processos.
    /// Segue as mesmas regras de habilitação do painel WPF: fechar só para app em execução, abrir só para app
    /// configurado e fechado, e nenhum botão para app não configurado ou com estado desconhecido.
    /// </summary>
    public async Task<(string TextoPtBr, IReadOnlyList<AcaoAplicativoPainel> Acoes)> MontarAppsPainelAsync(
        CancellationToken cancellationToken = default)
    {
        if (_gerenciadorAplicativos is null)
        {
            return ("Gerenciador de aplicativos não configurado.", []);
        }

        var estado = _gerenciadorAplicativos.ObterEstadoAtual();
        IReadOnlyList<ProcessoAutorizadoEmExecucao> abertos;
        IReadOnlyList<AplicativoSessaoAutorizado> naoVerificaveis = [];
        string? erroSessao = null;
        try
        {
            var snapshot = await _gerenciadorAplicativos.ConsultarProgramasAsync(cancellationToken).ConfigureAwait(false);
            abertos = snapshot.EmExecucao;
            naoVerificaveis = snapshot.AplicativosNaoVerificaveis ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            abertos = [];
            erroSessao = ex.Message;
        }

        var acoes = new List<AcaoAplicativoPainel>();
        var linhasCatalogo = new List<string>();
        foreach (var a in estado.Aplicativos)
        {
            var def = CatalogoAplicativosAutorizados.ObterDefinicao(a.Aplicativo)!;
            var procs = abertos.Where(p => p.Aplicativo == a.Aplicativo).ToArray();
            var naoVerificavel = erroSessao is not null || (procs.Length == 0 && naoVerificaveis.Contains(a.Aplicativo));
            var configurado = !string.IsNullOrWhiteSpace(a.CaminhoExecutavelLocal);

            string statusExec;
            if (erroSessao is not null)
            {
                statusExec = "desconhecido (sessão indisponível)";
            }
            else if (procs.Length > 0)
            {
                statusExec = $"aberto ({procs.Length}, RAM {(procs.Sum(p => p.RamMb ?? 0)):0.0} MB, CPU {(procs.Any(p => p.CpuPercentual.HasValue) ? $"{procs.Max(p => p.CpuPercentual ?? 0):0.0}%" : "indisponível")}, GPU {(procs.Any(p => p.GpuPercentual.HasValue) ? $"{procs.Max(p => p.GpuPercentual ?? 0):0.0}%" : "indisponível")})";
            }
            else if (naoVerificaveis.Contains(a.Aplicativo))
            {
                statusExec = "não configurado (estado desconhecido)";
            }
            else if (!configurado)
            {
                statusExec = "não configurado";
            }
            else
            {
                statusExec = "fechado";
            }

            if (!naoVerificavel)
            {
                if (procs.Length > 0)
                {
                    acoes.Add(new AcaoAplicativoPainel(def.Slug, def.NomeExibicao, PodeAbrir: false, PodeFechar: true));
                }
                else if (configurado)
                {
                    acoes.Add(new AcaoAplicativoPainel(def.Slug, def.NomeExibicao, PodeAbrir: true, PodeFechar: false));
                }
            }

            var flags = new List<string>();
            if (a.Favorito) flags.Add("favorito");
            if (a.IniciarComWindows) flags.Add("auto-início");
            if (a.MonitorarRecuperacao) flags.Add("recuperação");
            var flagsTexto = flags.Count > 0 ? $" [{string.Join(", ", flags)}]" : string.Empty;
            linhasCatalogo.Add($"- {def.Slug} ({def.NomeExibicao}): {statusExec}{flagsTexto}");
        }

        var cabecalho = erroSessao is null
            ? "Aplicativos autorizados (D5):"
            : $"Aplicativos autorizados (sessão indisponível: {erroSessao}):";
        var texto = $"{cabecalho}{Environment.NewLine}{string.Join(Environment.NewLine, linhasCatalogo)}";
        return (texto, acoes);
    }

    private async Task<string> ProcessarComandoAppsAsync(CancellationToken cancellationToken)
    {
        var (texto, _) = await MontarAppsPainelAsync(cancellationToken).ConfigureAwait(false);
        return texto;
    }

    private async Task<string> ProcessarComandoAbrirAppAsync(string[] argumentos, CancellationToken cancellationToken)
    {
        if (_gerenciadorAplicativos is null)
        {
            return "Gerenciador de aplicativos não configurado.";
        }

        if (argumentos.Length != 1)
        {
            return "Uso: /abrir <app> (somente aplicativos autorizados, ex.: /abrir claude).";
        }

        return (await _gerenciadorAplicativos.AbrirAplicativoAsync(argumentos[0], cancellationToken).ConfigureAwait(false)).MensagemPtBr;
    }

    private async Task<string> ProcessarComandoFecharAppAsync(string[] argumentos)
    {
        if (_gerenciadorAplicativos is null)
        {
            return "Gerenciador de aplicativos não configurado.";
        }

        if (argumentos.Length != 1)
        {
            return "Uso: /fechar <app> (somente aplicativos autorizados).";
        }

        // Sem passar pela confirmação crítica (uso único, 60 s) nada é fechado, independentemente da política do app.
        return await RecusarSemConfirmacaoAsync(argumentos[0], "fechar", cancellationToken: default).ConfigureAwait(false);
    }

    private async Task<string> ProcessarComandoReiniciarAppAsync(string[] argumentos)
    {
        if (_gerenciadorAplicativos is null)
        {
            return "Gerenciador de aplicativos não configurado.";
        }

        if (argumentos.Length != 1)
        {
            return "Uso: /reiniciarapp <app> (somente aplicativos autorizados).";
        }

        return await RecusarSemConfirmacaoAsync(argumentos[0], "reiniciar", cancellationToken: default).ConfigureAwait(false);
    }

    private async Task<string> RecusarSemConfirmacaoAsync(string identificador, string verbo, CancellationToken cancellationToken)
    {
        if (!CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(identificador, out var app))
        {
            // Mantém o aviso e o log de rejeição por allowlist do gerenciador.
            var rejeicao = verbo == "fechar"
                ? await _gerenciadorAplicativos!.FecharAplicativoAsync(identificador, confirmacaoRecenteValida: false, cancellationToken).ConfigureAwait(false)
                : await _gerenciadorAplicativos!.ReiniciarAplicativoAsync(identificador, confirmacaoRecenteValida: false, cancellationToken).ConfigureAwait(false);
            return rejeicao.MensagemPtBr;
        }

        var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(app);
        return $"Confirmação recente necessária para {verbo} '{nome}' pelo fluxo de confirmação do Telegram. O aplicativo foi mantido como estava.";
    }

    private async Task<string> ProcessarComandoFavoritosAsync(string[] argumentos, CancellationToken cancellationToken)
    {
        if (_gerenciadorAplicativos is null)
        {
            return "Gerenciador de aplicativos não configurado.";
        }

        if (argumentos.Length == 0 || argumentos[0].Equals("listar", StringComparison.OrdinalIgnoreCase))
        {
            var favs = _gerenciadorAplicativos.ObterEstadoAtual().Aplicativos
                .Where(a => a.Favorito)
                .Select(a => CatalogoAplicativosAutorizados.ObterNomeExibicao(a.Aplicativo))
                .ToArray();
            return favs.Length == 0
                ? "Nenhum favorito configurado. Use /favoritos adicionar <app>."
                : $"Favoritos atuais: {string.Join(", ", favs)}.";
        }

        var sub = argumentos[0].Trim().ToLowerInvariant();
        if (sub == "adicionar" && argumentos.Length == 2)
        {
            return _gerenciadorAplicativos.EditarFavorito(argumentos[1], favorito: true).MensagemPtBr;
        }

        if (sub == "remover" && argumentos.Length == 2)
        {
            return _gerenciadorAplicativos.EditarFavorito(argumentos[1], favorito: false).MensagemPtBr;
        }

        if (sub == "abrir" && argumentos.Length == 1)
        {
            return (await _gerenciadorAplicativos.AbrirFavoritosAsync(cancellationToken).ConfigureAwait(false)).MensagemPtBr;
        }

        if (sub == "fechar" && argumentos.Length == 1)
        {
            return "Confirmação recente necessária para fechar todos os favoritos, pelo fluxo de confirmação do Telegram. Os aplicativos foram mantidos abertos.";
        }

        return "Uso: /favoritos [listar | adicionar <app> | remover <app> | abrir | fechar]";
    }

    private async Task<string> ProcessarComandoGruposAsync(string[] argumentos, CancellationToken cancellationToken)
    {
        if (_gerenciadorAplicativos is null)
        {
            return "Gerenciador de aplicativos não configurado.";
        }

        if (argumentos.Length == 0 || argumentos[0].Equals("listar", StringComparison.OrdinalIgnoreCase))
        {
            var estado = _gerenciadorAplicativos.ObterEstadoAtual();
            if (estado.Grupos.Count == 0)
            {
                return "Nenhum grupo configurado. Uso: /grupos criar <nome> <app1,app2>";
            }

            var linhas = estado.Grupos.Select(g =>
            {
                var apps = string.Join(", ", g.Aplicativos.Select(CatalogoAplicativosAutorizados.ObterNomeExibicao));
                var marca = string.Equals(estado.GrupoRestauracaoPosReinicio, g.Nome, StringComparison.OrdinalIgnoreCase)
                    ? " [restaurar pós-reinício]"
                    : string.Empty;
                return $"- {g.Nome}: {apps}{marca}";
            });
            return $"Grupos configurados:{Environment.NewLine}{string.Join(Environment.NewLine, linhas)}";
        }

        var sub = argumentos[0].Trim().ToLowerInvariant();
        if (sub == "criar" && argumentos.Length == 3)
        {
            var apps = argumentos[2].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return _gerenciadorAplicativos.CriarOuAtualizarGrupo(argumentos[1], apps).MensagemPtBr;
        }

        if (sub == "remover" && argumentos.Length == 2)
        {
            return _gerenciadorAplicativos.RemoverGrupo(argumentos[1]).MensagemPtBr;
        }

        if (sub == "abrir" && argumentos.Length == 2)
        {
            return (await _gerenciadorAplicativos.AbrirGrupoAsync(argumentos[1], cancellationToken).ConfigureAwait(false)).MensagemPtBr;
        }

        if (sub == "fechar" && argumentos.Length == 2)
        {
            return $"Confirmação recente necessária para fechar o grupo '{SanitizadorLogSeguro.SanitizarTexto(argumentos[1], 24)}', pelo fluxo de confirmação do Telegram. Os aplicativos foram mantidos abertos.";
        }

        if (sub == "restaurar" && argumentos.Length == 2)
        {
            var alvo = argumentos[1].Equals("nenhum", StringComparison.OrdinalIgnoreCase) ? null : argumentos[1];
            return _gerenciadorAplicativos.DefinirGrupoRestauracaoPosReinicio(alvo).MensagemPtBr;
        }

        return "Uso: /grupos [listar | criar <nome> <app1,app2> | remover <nome> | abrir <nome> | fechar <nome> | restaurar <nome|nenhum>]";
    }

    private async Task<string> ProcessarComandoAgentesAsync(CancellationToken cancellationToken)
    {
        if (_gerenciadorAplicativos is null)
        {
            return "Gerenciador de aplicativos não configurado.";
        }

        var agentes = await _gerenciadorAplicativos.ConsultarAgentesAsync(cancellationToken).ConfigureAwait(false);
        var linhas = agentes.Select(a =>
        {
            var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(a.Aplicativo);
            var ram = a.RamMb.HasValue ? $"{a.RamMb:0.0} MB" : "indisponível";
            var cpu = a.CpuPercentual.HasValue ? $"{a.CpuPercentual:0.0}%" : "indisponível";
            var gpu = a.GpuPercentual.HasValue ? $"{a.GpuPercentual:0.0}%" : "indisponível";
            return $"- {nome}: {(a.EmExecucao ? "ativo" : "inativo")}, tarefa={a.EstadoTarefa}, RAM={ram}, CPU={cpu}, GPU={gpu} ({a.DetalhesPtBr})";
        });

        return $"Agentes monitorados (D5):{Environment.NewLine}{string.Join(Environment.NewLine, linhas)}";
    }

    private async Task<string> ProcessarComandoCotasAsync(CancellationToken cancellationToken)
    {
        if (_gerenciadorAplicativos is null)
        {
            return "Gerenciador de aplicativos não configurado.";
        }

        var resumo = await _gerenciadorAplicativos.ConsultarCotasOpenUsageAsync(cancellationToken).ConfigureAwait(false);
        if (!resumo.Disponivel || resumo.Cotas.Count == 0)
        {
            return $"Cotas OpenUsage: {resumo.MensagemPtBr}";
        }

        var linhas = resumo.Cotas.Select(c =>
            $"- {c.Provedor}{(string.IsNullOrWhiteSpace(c.Plano) ? "" : $" ({c.Plano})")}: {(c.UsoPercentual.HasValue ? $"{c.UsoPercentual:0.0}%" : "s/d")} — {c.ResumoPtBr}");
        return $"Cotas OpenUsage:{Environment.NewLine}{string.Join(Environment.NewLine, linhas)}";
    }

    private string ProcessarComandoAgendarApp(string[] argumentos)
    {
        if (_gerenciadorAgendamentos is null)
        {
            return "Agendador protegido não configurado.";
        }

        if (argumentos.Length == 0 || argumentos[0].Equals("listar", StringComparison.OrdinalIgnoreCase))
        {
            return FormatarListaAgendamentos(somenteApps: true);
        }

        var sub = argumentos[0].Trim().ToLowerInvariant();
        if (sub == "cancelar" && argumentos.Length == 2)
        {
            return _gerenciadorAgendamentos.Cancelar(argumentos[1]).MensagemPtBr;
        }

        if (sub == "confirmar")
        {
            return "A confirmação recente do N5 foi substituída: o fechamento agendado pede autorização no horário. Use /autorizar <id>.";
        }

        if (sub is "abrir" or "fechar")
        {
            return "Criar agendamento de aplicativo exige a confirmação crítica de uso único (60 s) e só é executado pelo canal do Telegram. Nada foi alterado.";
        }

        return "Uso: /agendarapp [listar | abrir <app> <HH:mm|em 30m> | fechar <app> <HH:mm|em 30m> | cancelar <id>]";
    }

    private string ProcessarComandoAgendamentos()
    {
        return _gerenciadorAgendamentos is null
            ? "Agendador protegido não configurado."
            : FormatarListaAgendamentos(somenteApps: false);
    }

    private string ProcessarComandoCancelarAgendamento(string[] argumentos)
    {
        if (_gerenciadorAgendamentos is null)
        {
            return "Agendador protegido não configurado.";
        }

        return argumentos.Length == 1
            ? _gerenciadorAgendamentos.Cancelar(argumentos[0]).MensagemPtBr
            : "Uso: /cancelaragendamento <id>";
    }

    private string FormatarListaAgendamentos(bool somenteApps)
    {
        var todos = _gerenciadorAgendamentos!.Listar()
            .Where(a => !somenteApps || a.Acao is AcaoAgendamento.AbrirAplicativo or AcaoAgendamento.FecharAplicativo)
            .ToArray();
        var ativos = todos.Where(a => !a.EhTerminal).ToArray();
        if (ativos.Length == 0)
        {
            return somenteApps ? "Nenhum agendamento de aplicativo ativo." : "Nenhum agendamento ativo.";
        }

        var linhas = ativos.Select(a => $"- {_gerenciadorAgendamentos.DescreverCurto(a)}");
        var recentes = todos.Where(a => a.EhTerminal).OrderByDescending(a => a.Historico.Count == 0 ? a.CriadoEmUtc : a.Historico[^1].EmUtc).Take(3)
            .Select(a => $"- {a.IdCurto}: {_gerenciadorAgendamentos.DescreverAcao(a)} — {GerenciadorAgendamentosProtegidos.NomeEstado(a.Estado)}")
            .ToArray();
        var texto = $"Agendamentos ativos:{Environment.NewLine}{string.Join(Environment.NewLine, linhas)}";
        return recentes.Length == 0
            ? texto
            : $"{texto}{Environment.NewLine}Recentes:{Environment.NewLine}{string.Join(Environment.NewLine, recentes)}";
    }

    /// <summary>
    /// Prepara a confirmação crítica de /agendar, /agendarapp (abrir|fechar) e /autorizar (N6.4): valida, registra a
    /// proposta em memória e devolve a ação de controle de uso único. Nada é persistido nem executado antes da confirmação.
    /// Retorna null quando o comando não é um dos acima.
    /// </summary>
    public async Task<PreparoControleAgendamento?> PrepararConfirmacaoAgendamentoAsync(
        string? textoCompleto,
        string comandoNormalizado,
        long usuarioId,
        CancellationToken cancellationToken = default)
    {
        var partes = (textoCompleto ?? string.Empty).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var args = partes.Length > 1 ? partes[1..] : [];

        var ehAgendar = comandoNormalizado == "/agendar";
        var ehAgendarApp = comandoNormalizado == "/agendarapp"
            && args.Length > 0 && args[0].Trim().ToLowerInvariant() is "abrir" or "fechar";
        var ehAutorizar = comandoNormalizado == "/autorizar";
        if (!ehAgendar && !ehAgendarApp && !ehAutorizar)
        {
            return null;
        }

        if (_gerenciadorAgendamentos is null)
        {
            return new PreparoControleAgendamento(null, "Agendador protegido não configurado.");
        }

        if (ehAutorizar)
        {
            if (args.Length != 1)
            {
                return new PreparoControleAgendamento(null, "Uso: /autorizar <id>");
            }

            var validacao = _gerenciadorAgendamentos.ValidarAutorizacao(args[0]);
            return validacao.Sucesso
                ? new PreparoControleAgendamento(
                    $"{PrefixoAcaoAutorizar}{validacao.Agendamento!.IdCurto}",
                    $"Executar AGORA o agendamento {validacao.MensagemPtBr}")
                : new PreparoControleAgendamento(null, validacao.MensagemPtBr);
        }

        var agora = _gerenciadorAgendamentos.AgoraUtc;
        var fuso = _gerenciadorAgendamentos.FusoLocal;
        SolicitacaoAgendamento? solicitacao;
        string erro;
        var interpretado = ehAgendar
            ? InterpretadorAgendamento.TentarInterpretarAgendar(args, agora, fuso, out solicitacao, out erro)
            : InterpretadorAgendamento.TentarInterpretarAgendarApp(args, agora, fuso, out solicitacao, out erro);
        if (!interpretado || solicitacao is null)
        {
            return new PreparoControleAgendamento(null, erro);
        }

        var invalido = await _gerenciadorAgendamentos.ValidarSolicitacaoAsync(solicitacao, cancellationToken).ConfigureAwait(false);
        if (invalido is not null)
        {
            return new PreparoControleAgendamento(null, invalido);
        }

        var proposta = _gerenciadorAgendamentos.RegistrarProposta(usuarioId, solicitacao);
        return new PreparoControleAgendamento($"{PrefixoAcaoAgendar}{proposta.IdProposta}", $"Agendar: {proposta.ResumoPtBr}");
    }

    private string ProcessarComandoInicializacao(string[] argumentos)
    {
        if (_gerenciadorAplicativos is null)
        {
            return "Gerenciador de aplicativos não configurado.";
        }

        if (argumentos.Length != 3)
        {
            return "Uso: /inicializacao <app> <auto|recuperacao|confirmacao> <on|off>";
        }

        var modo = argumentos[1].Trim().ToLowerInvariant();
        var valor = argumentos[2].Trim().ToLowerInvariant() switch
        {
            "on" or "sim" or "1" or "ativar" => (bool?)true,
            "off" or "nao" or "não" or "0" or "desativar" => false,
            _ => null
        };
        if (!valor.HasValue)
        {
            return "Valor inválido. Use on ou off.";
        }

        return modo switch
        {
            "auto" => _gerenciadorAplicativos.DefinirPoliticaAplicativo(argumentos[0], iniciarComWindows: valor.Value).MensagemPtBr,
            "recuperacao" => _gerenciadorAplicativos.DefinirPoliticaAplicativo(argumentos[0], monitorarRecuperacao: valor.Value).MensagemPtBr,
            "confirmacao" when !valor.Value => "Desligar a exigência de confirmação de fechamento requer confirmação crítica (uso único, 60 s) pelo Telegram. Nenhuma política foi alterada.",
            "confirmacao" => _gerenciadorAplicativos.DefinirPoliticaAplicativo(argumentos[0], exigirConfirmacaoFechamento: true).MensagemPtBr,
            _ => "Opção inválida. Use auto, recuperacao ou confirmacao."
        };
    }

    private static string MontarMenuAjuda()
    {
        return string.Join(
            Environment.NewLine,
            [
                $"{IdentidadeProduto.NomeProduto} — Comandos disponíveis (pt-BR):",
                "/status — Exibe o estado resumido do sistema, vínculo e telemetria",
                "/statuscompleto — Exibe telemetria detalhada (Medido/Estimado/Indisponível)",
                "/testeconexao — Testa a comunicação privada com o serviço local",
                "/apagartela | /reacendertela — Apaga/reacende a tela (apagar tela NÃO bloqueia a sessão)",
                "/bloquear — Bloqueia explicitamente a sessão do Windows (exige confirmação)",
                "/brilho <0-100> | /tempovideo <ac> [dc] — Ajusta brilho e tempo de vídeo",
                "/tampa <tomada|bateria> <continuar|suspender|hibernar> — Define ação da tampa",
                "/autonomo [duração|sair] | /transporte [hibernar] — Modos operacionais",
                "/economico | /equilibrado | /desempenho | /modoia | /noturno | /servidor | /inteligente | /perfis",
                "/apps | /abrir <app> | /fechar <app> | /reiniciarapp <app> — Apps autorizados",
                "/favoritos | /grupos | /agentes | /cotas | /inicializacao — Gestão D5",
                "/agendar <desligar|reiniciar|hibernar|suspender> <HH:mm|em 2h30m|quando-agentes-terminarem> [aguardar|prazo 60m|perguntar|cancelar] — Agenda ação de energia protegida (confirmação de 60 s)",
                "/agendarapp <abrir|fechar> <app> <HH:mm|em 30m> — Agenda aplicativo (fechar sempre pede autorização)",
                "/agendamentos | /cancelaragendamento <id> | /autorizar <id> — Lista, cancela ou autoriza agendamentos (autorizar exige confirmação de 60 s)",
                "/suspender | /hibernar | /reiniciar | /desligar | /cancelar — Ações de energia",
                "/avisos | /avisos off <n> | /avisos on <n> — Lista e liga/desliga os 26 avisos (6, 9 e 13 são críticos)",
                "/grafico <cpu|gpu|ram|temperatura|bateria|energia> [hoje|ontem|7d] — Gráfico PNG do histórico (lacunas = indisponível)",
                "/relatorio [hoje|ontem|7d|mes] — Indicadores com origem, eventos e gráficos do período",
                "/exportar <csv|pdf> [hoje|ontem|7d|mes] — Envia o relatório em CSV (UTF-8 com BOM, separador ;) ou PDF",
                "/tarifa [valor] — Mostra ou define a tarifa R$/kWh do custo estimado (0,01 a 10,00)",
                "/painel — Envia o painel interativo fixado nesta conversa (um só; edita o existente)",
                "/ajuda — Exibe este menu de comandos",
                "/vincular <codigo> — Solicita vínculo com código temporário gerado no Windows"
            ]);
    }

    private static string MontarResumoStatus(
        StatusVinculoTelegram statusVinculo,
        int quantidadeAgendamentosPreservados)
    {
        var botTexto = string.IsNullOrWhiteSpace(statusVinculo.BotUsername)
            ? "não identificado"
            : $"@{SanitizadorLogSeguro.SanitizarTexto(statusVinculo.BotUsername, 64)}";

        return string.Join(
            Environment.NewLine,
            [
                $"{IdentidadeProduto.NomeProduto} — Estado do canal:",
                $"Bot: {botTexto}",
                $"Proprietário vinculado: ID {statusVinculo.ProprietarioUserId}",
                $"Sessão ativa: v{statusVinculo.VersaoSessao}",
                $"Regra D20: comandos > {AvaliadorExpiracaoComandos.LimiteExpiracaoPadrao.TotalSeconds:0}s são descartados",
                $"Agendamentos confirmados preservados: {quantidadeAgendamentosPreservados}"
            ]);
    }
}
