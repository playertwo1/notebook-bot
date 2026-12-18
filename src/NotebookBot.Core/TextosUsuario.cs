using System.Globalization;

namespace NotebookBot.Core;

/// <summary>
/// Textos voltados ao usuário em português brasileiro (pt-BR), compartilhados entre a interface WPF,
/// o serviço local e o bot do Telegram, sem códigos internos de especificação, flags de CLI, jargão IPC ou UTC cru.
/// </summary>
public static class TextosUsuario
{
    public static readonly CultureInfo CulturaPtBr = CultureInfo.GetCultureInfo("pt-BR");

    // --- Hibernação ---

    public const string HibernacaoAceitaNoWindows = "Disponível no Windows.";

    public const string HibernacaoIndisponivelIndicador =
        "Hibernação desativada no Windows neste PC. Nunca é substituída por desligamento.";

    public const string HibernacaoIndisponivelBotaoOculto =
        "A hibernação está desativada no Windows neste PC, por isso o botão está oculto. O desligamento nunca substitui a hibernação.";

    public const string HibernacaoIndisponivelAcaoRecusada =
        "A hibernação está desativada no Windows neste PC. Nenhuma ação foi executada e o desligamento não foi usado como substituto.";

    public const string HibernacaoIndisponivelAcaoTampa =
        "A hibernação está desativada no Windows neste PC. A ação da tampa não foi alterada e não foi substituída por desligamento.";

    // --- Expiração de comandos ---

    public const string ComandoSemHorarioDescartado =
        "Não foi possível confirmar o horário de envio do comando; a ação foi descartada por segurança. Agendamentos confirmados permanecem preservados.";

    public static string LimiteExpiracaoBandeja(TimeSpan limite) =>
        $"Comandos expiram em {limite.TotalSeconds:0}s";

    public static string RegraExpiracaoTelemetria(TimeSpan limite, int quantidadeAgendamentosPreservados) =>
        $"Comandos com atraso acima de {limite.TotalSeconds:0}s são descartados | Agendamentos confirmados preservados: {quantidadeAgendamentosPreservados}";

    public static string RegraExpiracaoResumo(TimeSpan limite) =>
        $"Comandos com atraso acima de {limite.TotalSeconds:0}s são descartados";

    public static string ConfirmacaoNecessariaAcao(string rotuloAcao, string? avisoContextual, TimeSpan limite)
    {
        var sufixoAviso = string.IsNullOrWhiteSpace(avisoContextual) ? string.Empty : $" {avisoContextual}";
        return $"Confirmação necessária para '{rotuloAcao}'.{sufixoAviso} Clique em Confirmar em até {limite.TotalSeconds:0}s (uso único).";
    }

    // --- Estado de conexão local ---

    public const string IntegracaoSessaoLocal = "Ações da sessão interativa conectadas ao serviço local";
    public const string EstadoConexaoConectado = "Conectado ao serviço local";
    public const string EstadoConexaoConectando = "Conectando ao serviço...";
    public const string EstadoConexaoReconectando = "Reconectando ao serviço...";
    public const string EstadoConexaoBloqueadoConfiguracao = "Bloqueado (configuração de segurança ausente)";
    public const string EstadoConexaoRejeitadoSeguranca = "Rejeitado (falha de segurança do serviço)";
    public const string EstadoConexaoVersaoIncompativel = "Versão incompatível com o serviço local";
    public const string EstadoConexaoDesconectado = "Desconectado do serviço local";

    public const string ConexaoLocalEncerrada = "Conexão com o serviço encerrada.";

    public static string ConexaoLocalRejeitada(string detalheSeguro) =>
        $"Conexão com o serviço rejeitada por segurança: {detalheSeguro}";

    public static string VersaoServicoIncompativel(string detalheSeguro) =>
        $"Versão incompatível com o serviço local: {detalheSeguro}";

    // --- Vínculo e respostas do Telegram ---

    public const string AguardandoVinculoTelegram = "Telegram aguardando vínculo local seguro.";

    public const string AjudaGestaoAplicativos =
        "/favoritos | /grupos | /agentes | /cotas | /inicializacao — Aplicativos, agentes e inicialização";

    public const string ControleTesteConfirmado =
        "Controle de teste confirmado e executado em modo simulado.";

    public static string ProprietarioVinculadoTelegram(long? proprietarioUserId) =>
        $"Proprietário vinculado no Telegram (ID {proprietarioUserId})";

    public static string CodigoTemporarioGerado(DateTimeOffset expiraEmUtc) =>
        $"Código temporário gerado. Expira às {FormatarHoraLocal(expiraEmUtc)} (horário local).";

    public static string ConexaoAtivaTelegram() =>
        $"Conexão ativa com o {IdentidadeProduto.NomeProduto}. Canal privado autenticado.";

    public static string TesteConexaoOkTelegram() =>
        $"Teste de conexão OK ({IdentidadeProduto.NomeProduto}).";

    public static string ControleSimuladoConfirmado(string descricaoAcao, int quantidadeAgendamentosPreservados) =>
        $"Controle confirmado e registrado em modo simulado: {descricaoAcao} ({quantidadeAgendamentosPreservados} agendamento(s) preservado(s)).";

    public static string ConsultaSessaoConfirmada(long? proprietarioUserId) =>
        $"Consulta de sessão confirmada (proprietário ID {proprietarioUserId}).";

    // --- Telemetria e formatação de horário local ---

    public static string CabecalhoStatusResumido(string botTexto, long? proprietarioUserId) =>
        $"Bot: {botTexto} | Proprietário vinculado: ID {proprietarioUserId}";

    public static string CabecalhoStatusCompleto(int quantidadeAgendamentosPreservados) =>
        $"Agendamentos preservados: {quantidadeAgendamentosPreservados}";

    public static string ColetaLocal(DateTimeOffset coletadoEmUtc) =>
        $"Coleta: {FormatarDataHoraLocal(coletadoEmUtc)} (horário local)";

    public static string FormatarHoraLocal(DateTimeOffset instanteUtc) =>
        instanteUtc.ToLocalTime().ToString("HH:mm", CulturaPtBr);

    public static string FormatarDataHoraLocal(DateTimeOffset instanteUtc) =>
        instanteUtc.ToLocalTime().ToString("dd/MM HH:mm", CulturaPtBr);
}
