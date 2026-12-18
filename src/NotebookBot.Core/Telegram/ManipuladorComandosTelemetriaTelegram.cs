using NotebookBot.Core.Ipc;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Manipulador de comandos e callbacks de telemetria, status, conexão e menu de ajuda.
/// </summary>
internal sealed class ManipuladorComandosTelemetriaTelegram
{
    private readonly IAgregadorTelemetria? _agregadorTelemetria;

    public ManipuladorComandosTelemetriaTelegram(IAgregadorTelemetria? agregadorTelemetria)
    {
        _agregadorTelemetria = agregadorTelemetria;
    }

    public async Task<string> ProcessarComandoAsync(
        string comandoNormalizado,
        StatusVinculoTelegram statusVinculo,
        int quantidadeAgendamentosPreservados,
        CancellationToken cancellationToken)
    {
        if (comandoNormalizado is "/status" or "/statuscompleto" && _agregadorTelemetria is not null)
        {
            var completo = comandoNormalizado == "/statuscompleto";
            var modo = completo ? ModoColetaTelemetria.Completo : ModoColetaTelemetria.Resumido;
            var snapshot = await _agregadorTelemetria.ColetarAgoraAsync(modo, cancellationToken).ConfigureAwait(false);
            return completo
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

    public async Task<string> ProcessarCallbackAsync(
        string? dadosCallback,
        StatusVinculoTelegram statusVinculo,
        int quantidadeAgendamentosPreservados,
        CancellationToken cancellationToken)
    {
        var normalizado = (dadosCallback ?? string.Empty).Trim().ToLowerInvariant();
        if (normalizado is "atualizar_status" or "status" or "statuscompleto" && _agregadorTelemetria is not null)
        {
            var completo = normalizado == "statuscompleto";
            var modo = completo ? ModoColetaTelemetria.Completo : ModoColetaTelemetria.Resumido;
            var snapshot = await _agregadorTelemetria.ColetarAgoraAsync(modo, cancellationToken).ConfigureAwait(false);
            return completo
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
            var nav when nav.StartsWith("navegar:", StringComparison.Ordinal) => MontarMenuAjuda(),
            _ => "Ação de botão não reconhecida na versão atual."
        };
    }

    public static string MontarMenuAjuda()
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

    public static string MontarResumoStatus(StatusVinculoTelegram statusVinculo, int quantidadeAgendamentosPreservados)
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
