using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Catálogo estático de comandos, prefixos de callback, detecção de ações críticas e rótulos pt-BR.
/// </summary>
internal static class CatalogoComandosTelegram
{
    public static readonly HashSet<string> AcoesControleCatalogo = new(StringComparer.Ordinal)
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

    public static readonly HashSet<string> ComandosConhecidos = new(StringComparer.Ordinal)
    {
        "/ajuda", "/menu", "/status", "/statuscompleto", "/testeconexao", "/ping", "/start", "/vincular",
        "/apagartela", "/reacendertela", "/bloquear", "/brilho", "/tempovideo",
        "/tampa", "/autonomo", "/transporte",
        "/economico", "/equilibrado", "/desempenho", "/modoia", "/noturno", "/servidor", "/inteligente", "/perfis",
        "/suspender", "/hibernar", "/reiniciar", "/desligar", "/cancelar",
        "/apps", "/abrir", "/fechar", "/reiniciarapp", "/favoritos", "/grupos", "/agentes", "/cotas", "/agendarapp", "/inicializacao",
        "/agendar", "/agendamentos", "/cancelaragendamento", "/autorizar",
        "/grafico", "/relatorio", "/exportar", "/avisos", "/tarifa", "/painel"
    };

    public static bool EhCallbackNavegacaoPainel(string? dadosCallback)
    {
        var normalizado = (dadosCallback ?? string.Empty).Trim().ToLowerInvariant();
        return normalizado is "atualizar_status" or "status" or "statuscompleto" or "teste_conexao" or "ping" or "ajuda" or "menu" or "painel"
            || normalizado.StartsWith("navegar:", StringComparison.Ordinal);
    }

    public static bool TentarExtrairAcaoControleCallback(string? dadosCallback, out string acaoControle)
    {
        acaoControle = string.Empty;
        if (string.IsNullOrWhiteSpace(dadosCallback)) return false;

        var normalizado = dadosCallback.Trim().ToLowerInvariant();
        if (!normalizado.StartsWith(RoteadorComandosTelegram.PrefixoControleCallback, StringComparison.Ordinal)) return false;

        var acao = normalizado[RoteadorComandosTelegram.PrefixoControleCallback.Length..].Trim();
        if (!AcoesControleCatalogo.Contains(acao)) return false;

        acaoControle = acao;
        return true;
    }

    public static bool TentarExtrairAcaoPainelCallback(string? dadosCallback, out string acaoControle)
    {
        acaoControle = string.Empty;
        if (string.IsNullOrWhiteSpace(dadosCallback)) return false;

        var normalizado = dadosCallback.Trim().ToLowerInvariant();
        if (!normalizado.StartsWith(RoteadorComandosTelegram.PrefixoAcaoPainel, StringComparison.Ordinal)) return false;

        var acao = normalizado[RoteadorComandosTelegram.PrefixoAcaoPainel.Length..].Trim();
        if (!EhAcaoPainelConfirmavel(acao)) return false;

        acaoControle = acao;
        return true;
    }

    public static bool TentarExtrairMidiaPainelCallback(
        string? dadosCallback,
        out string textoCompleto,
        out string comandoNormalizado)
    {
        textoCompleto = string.Empty;
        comandoNormalizado = string.Empty;
        if (string.IsNullOrWhiteSpace(dadosCallback)) return false;

        var normalizado = dadosCallback.Trim().ToLowerInvariant();
        if (!normalizado.StartsWith(RoteadorComandosTelegram.PrefixoMidiaPainel, StringComparison.Ordinal)) return false;

        var atalho = normalizado[RoteadorComandosTelegram.PrefixoMidiaPainel.Length..].Trim();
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

    public static bool EhAcaoPainelConfirmavel(string? acao)
    {
        var normalizada = (acao ?? string.Empty).Trim().ToLowerInvariant();
        if (normalizada.Length > 32) return false;

        return normalizada is RoteadorComandosTelegram.AcaoAutonomoAtivar or RoteadorComandosTelegram.AcaoAutonomoSair
                or RoteadorComandosTelegram.AcaoTampaTomadaContinuar or RoteadorComandosTelegram.AcaoTampaTomadaSuspender
                or RoteadorComandosTelegram.AcaoTampaBateriaSuspender or RoteadorComandosTelegram.AcaoTampaBateriaContinuar
            || normalizada.StartsWith(RoteadorComandosTelegram.PrefixoAplicarPerfil, StringComparison.Ordinal) && normalizada.Length > RoteadorComandosTelegram.PrefixoAplicarPerfil.Length
            || normalizada.StartsWith(RoteadorComandosTelegram.PrefixoAbrirApp, StringComparison.Ordinal) && normalizada.Length > RoteadorComandosTelegram.PrefixoAbrirApp.Length
            || normalizada.StartsWith("fechar_app_", StringComparison.Ordinal) && normalizada.Length > "fechar_app_".Length
            || normalizada.StartsWith(RoteadorComandosTelegram.PrefixoCancelarAgendamento, StringComparison.Ordinal) && normalizada.Length > RoteadorComandosTelegram.PrefixoCancelarAgendamento.Length;
    }

    public static bool TentarExtrairConfirmacaoCallback(string? dadosCallback, out string token, out string acaoControle)
    {
        token = string.Empty;
        acaoControle = string.Empty;
        if (string.IsNullOrWhiteSpace(dadosCallback)) return false;

        var normalizado = dadosCallback.Trim().ToLowerInvariant();
        if (!normalizado.StartsWith(RoteadorComandosTelegram.PrefixoConfirmacaoCallback, StringComparison.Ordinal)) return false;

        var partes = normalizado[RoteadorComandosTelegram.PrefixoConfirmacaoCallback.Length..].Split(':', 2, StringSplitOptions.TrimEntries);
        if (partes.Length != 2 || string.IsNullOrWhiteSpace(partes[0]) || string.IsNullOrWhiteSpace(partes[1])) return false;

        token = partes[0];
        acaoControle = partes[1];
        return true;
    }

    public static bool TentarExtrairCancelamentoCallback(string? dadosCallback, out string token)
    {
        token = string.Empty;
        if (string.IsNullOrWhiteSpace(dadosCallback)) return false;

        var normalizado = dadosCallback.Trim().ToLowerInvariant();
        if (!normalizado.StartsWith(RoteadorComandosTelegram.PrefixoCancelamentoCallback, StringComparison.Ordinal)) return false;

        token = normalizado[RoteadorComandosTelegram.PrefixoCancelamentoCallback.Length..].Trim();
        return !string.IsNullOrWhiteSpace(token);
    }

    public static bool TentarExtrairCancelarContagemCallback(string? dadosCallback, out bool origemPainel)
    {
        origemPainel = false;
        if (string.IsNullOrWhiteSpace(dadosCallback)) return false;

        var normalizado = dadosCallback.Trim().ToLowerInvariant();
        if (normalizado == RoteadorComandosTelegram.CallbackCancelarContagem)
        {
            return true;
        }

        if (normalizado == RoteadorComandosTelegram.CallbackCancelarContagemPainel)
        {
            origemPainel = true;
            return true;
        }

        return false;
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

    public static bool TentarObterAcaoCriticaPorTextoCompleto(string? textoCompleto, string comandoNormalizado, out string acaoControle)
    {
        if (TentarObterAcaoCriticaPorComando(comandoNormalizado, out acaoControle)) return true;

        var partes = (textoCompleto ?? string.Empty).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var args = partes.Length > 1 ? partes[1..] : [];

        if (comandoNormalizado == "/fechar" && args.Length == 1
            && CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(args[0], out var appFechar))
        {
            acaoControle = $"fechar_app_{CatalogoAplicativosAutorizados.ObterDefinicao(appFechar)!.Slug}";
            return true;
        }

        if (comandoNormalizado == "/reiniciarapp" && args.Length == 1
            && CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(args[0], out var appReiniciar))
        {
            acaoControle = $"reiniciar_app_{CatalogoAplicativosAutorizados.ObterDefinicao(appReiniciar)!.Slug}";
            return true;
        }

        if (comandoNormalizado == "/favoritos" && args.Length == 1
            && args[0].Equals("fechar", StringComparison.OrdinalIgnoreCase))
        {
            acaoControle = "fechar_favoritos";
            return true;
        }

        if (comandoNormalizado == "/grupos" && args.Length == 2
            && args[0].Equals("fechar", StringComparison.OrdinalIgnoreCase)
            && GerenciadorAplicativosEAgentes.TentarNormalizarNomeGrupo(args[1], out var grupoNormalizado))
        {
            acaoControle = $"fechar_grupo_{grupoNormalizado}";
            return true;
        }

        if (comandoNormalizado == "/inicializacao" && args.Length == 3
            && args[1].Equals("confirmacao", StringComparison.OrdinalIgnoreCase)
            && args[2].Trim().ToLowerInvariant() is "off" or "nao" or "não" or "0" or "desativar"
            && CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(args[0], out var appSemConfirmacao))
        {
            acaoControle = $"{RoteadorComandosTelegram.PrefixoConfirmacaoOff}{CatalogoAplicativosAutorizados.ObterDefinicao(appSemConfirmacao)!.Slug}";
            return true;
        }

        acaoControle = string.Empty;
        return false;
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
        if (string.IsNullOrWhiteSpace(acaoControle)) return false;

        var normalizada = acaoControle.Trim().ToLowerInvariant();
        return AcoesControleCatalogo.Contains(normalizada)
            || normalizada == "fechar_favoritos"
            || normalizada.StartsWith("fechar_app_", StringComparison.Ordinal)
            || normalizada.StartsWith("reiniciar_app_", StringComparison.Ordinal)
            || normalizada.StartsWith("fechar_grupo_", StringComparison.Ordinal)
            || normalizada.StartsWith(RoteadorComandosTelegram.PrefixoConfirmacaoOff, StringComparison.Ordinal)
            || normalizada.StartsWith(RoteadorComandosTelegram.PrefixoAcaoAgendar, StringComparison.Ordinal)
            || normalizada.StartsWith(RoteadorComandosTelegram.PrefixoAcaoAutorizar, StringComparison.Ordinal)
            || EhAcaoPainelConfirmavel(normalizada);
    }

    public static string ObterNomeAcaoSeguraParaLog(string? acaoControle)
    {
        if (string.IsNullOrWhiteSpace(acaoControle)) return "desconhecida";
        var normalizada = acaoControle.Trim().ToLowerInvariant();
        return EhAcaoControleSuportada(normalizada) ? SanitizadorLogSeguro.SanitizarTexto(normalizada, 32) : "desconhecida";
    }

    public static string ObterCategoriaSeguraCallback(string? dadosCallback)
    {
        if (EhCallbackNavegacaoPainel(dadosCallback)) return "callback:navegacao";
        if (TentarExtrairCancelarContagemCallback(dadosCallback, out _)) return "callback:cancelar_contagem";
        if (TentarExtrairMidiaPainelCallback(dadosCallback, out _, out _)) return "callback:painel:midia";
        if (dadosCallback is not null && dadosCallback.Trim().StartsWith(RoteadorComandosTelegram.PrefixoPainel, StringComparison.OrdinalIgnoreCase)
            && !TentarExtrairAcaoPainelCallback(dadosCallback, out _)) return "callback:painel";
        if (TentarExtrairAcaoControleCallback(dadosCallback, out var acaoControle)) return $"callback:controle:{acaoControle}";
        if (TentarExtrairConfirmacaoCallback(dadosCallback, out _, out _)) return "callback:confirmacao";
        if (TentarExtrairCancelamentoCallback(dadosCallback, out _)) return "callback:cancelamento";
        return "callback";
    }

    public static string ObterNomeComandoSeguroParaLog(string? textoMensagem)
    {
        if (string.IsNullOrWhiteSpace(textoMensagem)) return "mensagem";
        var primeiroToken = textoMensagem.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)[0];
        var semBot = primeiroToken.Split('@', 2)[0].Trim().ToLowerInvariant();
        if (ComandosConhecidos.Contains(semBot)) return semBot;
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
            var s when s.StartsWith("fechar_app_", StringComparison.Ordinal) => $"Fechar aplicativo autorizado ({s["fechar_app_".Length..]})",
            var s when s.StartsWith("reiniciar_app_", StringComparison.Ordinal) => $"Reiniciar aplicativo autorizado ({s["reiniciar_app_".Length..]})",
            var s when s.StartsWith("fechar_grupo_", StringComparison.Ordinal) => $"Fechar grupo autorizado ({s["fechar_grupo_".Length..]})",
            var s when s.StartsWith(RoteadorComandosTelegram.PrefixoConfirmacaoOff, StringComparison.Ordinal) => $"Desligar a exigência de confirmação de fechamento ({s[RoteadorComandosTelegram.PrefixoConfirmacaoOff.Length..]})",
            var s when s.StartsWith(RoteadorComandosTelegram.PrefixoAcaoAgendar, StringComparison.Ordinal) => $"Criar agendamento protegido ({s[RoteadorComandosTelegram.PrefixoAcaoAgendar.Length..]})",
            var s when s.StartsWith(RoteadorComandosTelegram.PrefixoAcaoAutorizar, StringComparison.Ordinal) => $"Autorizar execução agora do agendamento ({s[RoteadorComandosTelegram.PrefixoAcaoAutorizar.Length..]})",
            var s when s.StartsWith(RoteadorComandosTelegram.PrefixoAplicarPerfil, StringComparison.Ordinal) => $"Aplicar perfil de energia ({s[RoteadorComandosTelegram.PrefixoAplicarPerfil.Length..]})",
            var s when s.StartsWith(RoteadorComandosTelegram.PrefixoAbrirApp, StringComparison.Ordinal) => $"Abrir aplicativo autorizado ({s[RoteadorComandosTelegram.PrefixoAbrirApp.Length..]})",
            var s when s.StartsWith(RoteadorComandosTelegram.PrefixoCancelarAgendamento, StringComparison.Ordinal) => $"Cancelar agendamento ({s[RoteadorComandosTelegram.PrefixoCancelarAgendamento.Length..]})",
            RoteadorComandosTelegram.AcaoAutonomoAtivar => "Ativar modo autônomo",
            RoteadorComandosTelegram.AcaoAutonomoSair => "Sair do modo autônomo",
            RoteadorComandosTelegram.AcaoTampaTomadaContinuar => "Tampa na tomada: continuar funcionando",
            RoteadorComandosTelegram.AcaoTampaTomadaSuspender => "Tampa na tomada: suspender",
            RoteadorComandosTelegram.AcaoTampaBateriaSuspender => "Tampa na bateria: suspender",
            RoteadorComandosTelegram.AcaoTampaBateriaContinuar => "Tampa na bateria: continuar funcionando",
            _ => "Ação de controle desconhecida"
        };
    }
}
