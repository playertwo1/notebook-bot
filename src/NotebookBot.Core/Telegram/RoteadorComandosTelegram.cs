using NotebookBot.Core.Energia;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Roteador base de comandos em pt-BR para as fases N2/N3/N4 (D3, D6, D7, D11, D17, D18, D21).
/// Proibido conter comando de despertar remoto/WoL (D17) ou infraestrutura auxiliar (D14, D16).
/// </summary>
public sealed class RoteadorComandosTelegram
{
    public const string PrefixoControleCallback = "controle:";
    public const string PrefixoConfirmacaoCallback = "confirmar:";
    public const string PrefixoCancelamentoCallback = "cancelar:";

    private readonly IAgregadorTelemetria? _agregadorTelemetria;
    private readonly IControleTela? _controleTela;
    private readonly GerenciadorModosEnergia? _gerenciadorModos;
    private readonly GerenciadorPerfisEnergia? _gerenciadorPerfis;
    private readonly GerenciadorAcoesEnergia? _gerenciadorAcoes;

    public RoteadorComandosTelegram(
        IAgregadorTelemetria? agregadorTelemetria = null,
        IControleTela? controleTela = null,
        GerenciadorModosEnergia? gerenciadorModos = null,
        GerenciadorPerfisEnergia? gerenciadorPerfis = null,
        GerenciadorAcoesEnergia? gerenciadorAcoes = null)
    {
        _agregadorTelemetria = agregadorTelemetria;
        _controleTela = controleTela;
        _gerenciadorModos = gerenciadorModos;
        _gerenciadorPerfis = gerenciadorPerfis;
        _gerenciadorAcoes = gerenciadorAcoes;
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
        "/cancelar"
    };

    public event Action<string>? ControleConfirmadoExecutado;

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

            case "/perfis":
                return await ProcessarComandoPerfisAsync(argumentos, cancellationToken).ConfigureAwait(false);

            case "/cancelar":
                if (_gerenciadorAcoes is null) return "Gerenciador de ações de energia não configurado.";
                return _gerenciadorAcoes.CancelarContagem().MensagemPtBr;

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

    public static bool EhComandoTextoMutavel(string? comandoNormalizado)
    {
        var cmd = (comandoNormalizado ?? string.Empty).Trim().ToLowerInvariant();
        return cmd is "/apagartela" or "/reacendertela" or "/bloquear" or "/brilho" or "/tempovideo"
            or "/tampa" or "/autonomo" or "/transporte"
            or "/economico" or "/equilibrado" or "/desempenho" or "/modoia" or "/noturno" or "/servidor" or "/inteligente" or "/perfis"
            or "/suspender" or "/hibernar" or "/reiniciar" or "/desligar" or "/cancelar";
    }

    public static bool EhAcaoControleSuportada(string? acaoControle)
    {
        if (string.IsNullOrWhiteSpace(acaoControle))
        {
            return false;
        }

        return AcoesControleCatalogo.Contains(acaoControle.Trim().ToLowerInvariant());
    }

    public static string ObterNomeAcaoSeguraParaLog(string? acaoControle)
    {
        if (string.IsNullOrWhiteSpace(acaoControle))
        {
            return "desconhecida";
        }

        var normalizada = acaoControle.Trim().ToLowerInvariant();
        return AcoesControleCatalogo.Contains(normalizada) ? normalizada : "desconhecida";
    }

    public static string ObterCategoriaSeguraCallback(string? dadosCallback)
    {
        if (EhCallbackNavegacaoPainel(dadosCallback))
        {
            return "callback:navegacao";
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
            _ => "Ação de controle desconhecida"
        };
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
                "/suspender | /hibernar | /reiniciar | /desligar | /cancelar — Ações de energia",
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
