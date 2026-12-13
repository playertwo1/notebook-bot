using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Roteador base de comandos em pt-BR para a fase N2 (D17, D18, D21).
/// Proibido conter comando de despertar remoto/WoL (D17) ou infraestrutura auxiliar (D14, D16).
/// </summary>
public sealed class RoteadorComandosTelegram
{
    public const string PrefixoControleCallback = "controle:";
    public const string PrefixoConfirmacaoCallback = "confirmar:";
    public const string PrefixoCancelamentoCallback = "cancelar:";

    private static readonly HashSet<string> AcoesControleCatalogoN2 = new(StringComparer.Ordinal)
    {
        "apagar_tela_simulada",
        "reacender_tela_simulada",
        "consultar_sessao",
        "teste_controle"
    };

    private static readonly HashSet<string> ComandosConhecidosN2 = new(StringComparer.Ordinal)
    {
        "/ajuda",
        "/menu",
        "/status",
        "/testeconexao",
        "/ping",
        "/start",
        "/vincular"
    };

    public event Action<string>? ControleConfirmadoExecutado;

    public string ProcessarComando(
        string comandoNormalizado,
        StatusVinculoTelegram statusVinculo,
        int quantidadeAgendamentosPreservados)
    {
        ArgumentNullException.ThrowIfNull(statusVinculo);

        return comandoNormalizado switch
        {
            "/ajuda" or "/menu" => MontarMenuAjuda(),
            "/status" => MontarResumoStatus(statusVinculo, quantidadeAgendamentosPreservados),
            "/testeconexao" or "/ping" =>
                $"Conexão ativa com o {IdentidadeProduto.NomeProduto}. Canal privado autenticado (sessão v{statusVinculo.VersaoSessao}).",
            _ => "Comando não reconhecido. Envie /ajuda para listar os comandos disponíveis."
        };
    }

    public static bool EhCallbackNavegacaoPainel(string? dadosCallback)
    {
        var normalizado = (dadosCallback ?? string.Empty).Trim().ToLowerInvariant();
        return normalizado is "atualizar_status" or "status" or "teste_conexao" or "ping" or "ajuda" or "menu" or "painel"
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
        if (!AcoesControleCatalogoN2.Contains(acao))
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

    public string ProcessarCallback(
        string? dadosCallback,
        StatusVinculoTelegram statusVinculo,
        int quantidadeAgendamentosPreservados)
    {
        ArgumentNullException.ThrowIfNull(statusVinculo);

        var normalizado = (dadosCallback ?? string.Empty).Trim().ToLowerInvariant();
        return normalizado switch
        {
            "atualizar_status" or "status" => MontarResumoStatus(statusVinculo, quantidadeAgendamentosPreservados),
            "teste_conexao" or "ping" =>
                $"Teste de conexão OK ({IdentidadeProduto.NomeProduto}, sessão v{statusVinculo.VersaoSessao}).",
            "ajuda" or "menu" or "painel" => MontarMenuAjuda(),
            var nav when nav.StartsWith("navegar:", StringComparison.Ordinal) =>
                MontarMenuAjuda(),
            _ => "Ação de botão não reconhecida na versão atual."
        };
    }

    public string ExecutarControleConfirmado(
        string acaoControle,
        StatusVinculoTelegram statusVinculo,
        int quantidadeAgendamentosPreservados)
    {
        ArgumentNullException.ThrowIfNull(statusVinculo);

        var acaoNormalizada = (acaoControle ?? string.Empty).Trim().ToLowerInvariant();
        if (AcoesControleCatalogoN2.Contains(acaoNormalizada))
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

    public static bool EhComandoTextoMutavel(string? comandoNormalizado)
    {
        // Na fase N2 todos os comandos de texto são consultas ou pareamento;
        // controles mutáveis por texto de N4+ deverão ser explicitamente classificados aqui.
        _ = comandoNormalizado;
        return false;
    }

    public static bool EhAcaoControleSuportada(string? acaoControle)
    {
        if (string.IsNullOrWhiteSpace(acaoControle))
        {
            return false;
        }

        return AcoesControleCatalogoN2.Contains(acaoControle.Trim().ToLowerInvariant());
    }

    public static string ObterNomeAcaoSeguraParaLog(string? acaoControle)
    {
        if (string.IsNullOrWhiteSpace(acaoControle))
        {
            return "desconhecida";
        }

        var normalizada = acaoControle.Trim().ToLowerInvariant();
        return AcoesControleCatalogoN2.Contains(normalizada) ? normalizada : "desconhecida";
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

        if (ComandosConhecidosN2.Contains(semBot))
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
            _ => "Ação de controle desconhecida"
        };
    }

    private static string MontarMenuAjuda()
    {
        return string.Join(
            Environment.NewLine,
            [
                $"{IdentidadeProduto.NomeProduto} — Comandos disponíveis (pt-BR):",
                "/status — Exibe o estado do vínculo, sessão e regra D20",
                "/testeconexao — Testa a comunicação privada com o serviço local",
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
