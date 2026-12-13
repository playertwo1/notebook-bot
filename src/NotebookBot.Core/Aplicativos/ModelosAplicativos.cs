using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Aplicativos;

/// <summary>
/// Metadados estáticos do catálogo fechado de aplicativos autorizados (D1, D5).
/// Nenhum caminho arbitrário ou comando livre pode ser adicionado pelo Telegram.
/// </summary>
public sealed record DefinicaoAplicativoAutorizado(
    AplicativoSessaoAutorizado Id,
    string Slug,
    string NomeExibicao,
    bool EhAgente,
    IReadOnlyList<string> NomesProcessoConhecidos);

/// <summary>
/// Catálogo fechado dos 8 aplicativos autorizados definidos em D1/D5.
/// </summary>
public static class CatalogoAplicativosAutorizados
{
    public static readonly IReadOnlyList<DefinicaoAplicativoAutorizado> Todos =
    [
        new(AplicativoSessaoAutorizado.T3Code, "t3code", "T3 Code", true, ["T3 Code", "T3 Code (Nightly)", "t3-code", "t3code"]),
        new(AplicativoSessaoAutorizado.OpenUsage, "openusage", "OpenUsage", false, ["OpenUsage", "openusage", "OpenUsage.Windows"]),
        new(AplicativoSessaoAutorizado.Lumen, "lumen", "Lumen", false, ["Lumen", "lumen"]),
        new(AplicativoSessaoAutorizado.Claude, "claude", "Claude", true, ["Claude", "claude", "claude-code"]),
        new(AplicativoSessaoAutorizado.Codex, "codex", "Codex", true, ["Codex", "codex"]),
        new(AplicativoSessaoAutorizado.Antigravity, "antigravity", "Antigravity", true, ["Antigravity", "Antigravity IDE", "antigravity", "agy"]),
        new(AplicativoSessaoAutorizado.Orca, "orca", "Orca", true, ["Orca", "orca"]),
        new(AplicativoSessaoAutorizado.HermesAgent, "hermes", "Hermes Agent", true, ["HermesAgent", "hermes-agent", "hermes"])
    ];

    private static readonly Dictionary<AplicativoSessaoAutorizado, DefinicaoAplicativoAutorizado> PorId =
        Todos.ToDictionary(x => x.Id);

    public static DefinicaoAplicativoAutorizado? ObterDefinicao(AplicativoSessaoAutorizado app)
        => PorId.TryGetValue(app, out var def) ? def : null;

    public static string ObterNomeExibicao(AplicativoSessaoAutorizado app)
        => ObterDefinicao(app)?.NomeExibicao ?? app.ToString();

    public static bool EhAgente(AplicativoSessaoAutorizado app)
        => ObterDefinicao(app)?.EhAgente ?? false;

    /// <summary>
    /// Resolve estritamente um identificador tipado do catálogo autorizado.
    /// Rejeita caminhos, argumentos, espaços extras suspeitos ou apps fora da allowlist.
    /// </summary>
    public static bool TentarResolverPorIdentificador(string? texto, out AplicativoSessaoAutorizado aplicativo)
    {
        aplicativo = AplicativoSessaoAutorizado.Nenhum;
        if (string.IsNullOrWhiteSpace(texto))
        {
            return false;
        }

        var normalizado = texto.Trim().ToLowerInvariant();
        if (normalizado.Contains('/') || normalizado.Contains('\\') || normalizado.Contains("..") || normalizado.Contains(' '))
        {
            // Permite apenas aliases compostos conhecidos sem separadores de caminho.
            if (normalizado is not ("t3 code" or "hermes agent"))
            {
                return false;
            }
        }

        aplicativo = normalizado switch
        {
            "t3code" or "t3-code" or "t3 code" or "t3_code" => AplicativoSessaoAutorizado.T3Code,
            "openusage" or "open-usage" or "open_usage" => AplicativoSessaoAutorizado.OpenUsage,
            "lumen" => AplicativoSessaoAutorizado.Lumen,
            "claude" => AplicativoSessaoAutorizado.Claude,
            "codex" => AplicativoSessaoAutorizado.Codex,
            "antigravity" or "agy" => AplicativoSessaoAutorizado.Antigravity,
            "orca" => AplicativoSessaoAutorizado.Orca,
            "hermes" or "hermesagent" or "hermes-agent" or "hermes agent" or "hermes_agent" => AplicativoSessaoAutorizado.HermesAgent,
            _ => AplicativoSessaoAutorizado.Nenhum
        };

        return aplicativo != AplicativoSessaoAutorizado.Nenhum;
    }
}

public sealed record ConfiguracaoAplicativoAutorizado(
    AplicativoSessaoAutorizado Aplicativo,
    string? CaminhoExecutavelLocal = null,
    bool Favorito = false,
    bool IniciarComWindows = false,
    bool MonitorarRecuperacao = false,
    bool ExigirConfirmacaoFechamento = true,
    bool RestaurarAposReinicio = false);

public sealed record GrupoAplicativos(
    string Nome,
    IReadOnlyList<AplicativoSessaoAutorizado> Aplicativos,
    bool RestaurarAposReinicio = false);

public enum TipoAcaoAgendamentoAplicativo
{
    Abrir = 1,
    Fechar = 2
}

public sealed record AgendamentoAplicativo(
    Guid Id,
    AplicativoSessaoAutorizado Aplicativo,
    TipoAcaoAgendamentoAplicativo TipoAcao,
    DateTimeOffset ExecutarEmUtc,
    bool ExigeConfirmacaoRecente = true,
    DateTimeOffset? ConfirmadoEmUtc = null,
    bool Executado = false,
    bool Cancelado = false,
    string? UltimoAvisoPtBr = null,
    bool NaoExecutadoPorAtraso = false,
    bool Disparando = false,
    bool Interrompido = false,
    bool Migrado = false);

/// <summary>Instante do pedido de fechamento voluntário (bandeja/Telegram) de um aplicativo autorizado.</summary>
public sealed record MarcaFechamentoVoluntario(
    AplicativoSessaoAutorizado Aplicativo,
    DateTimeOffset SolicitadoEmUtc);

/// <summary>Contador persistido de tentativas de recuperação pós-queda (sobrevive a reinício do serviço).</summary>
public sealed record RegistroRecuperacaoAplicativo(
    AplicativoSessaoAutorizado Aplicativo,
    int Tentativas,
    DateTimeOffset UltimaTentativaUtc,
    bool LimiteAlertado);

public sealed record EstadoCatalogoAplicativos(
    int Versao,
    IReadOnlyList<ConfiguracaoAplicativoAutorizado> Aplicativos,
    IReadOnlyList<GrupoAplicativos> Grupos,
    string? GrupoRestauracaoPosReinicio,
    IReadOnlyList<AgendamentoAplicativo> Agendamentos,
    bool RestauracaoPosReinicioPendente,
    IReadOnlyList<AplicativoSessaoAutorizado> FechamentosVoluntariosRecentes,
    DateTimeOffset AtualizadoEmUtc,
    DateTimeOffset? UltimoBootRestauradoUtc = null,
    IReadOnlyList<MarcaFechamentoVoluntario>? MarcasFechamentoVoluntario = null,
    IReadOnlyList<RegistroRecuperacaoAplicativo>? RegistrosRecuperacao = null);

public sealed record ProcessoAutorizadoEmExecucao(
    AplicativoSessaoAutorizado Aplicativo,
    int ProcessId,
    string NomeProcesso,
    bool Respondendo,
    double? CpuPercentual,
    double? RamMb,
    double? GpuPercentual,
    string? Observacao = null);

public enum CausaSaidaProcessoAutorizado
{
    Desconhecida = 0,
    FechamentoNormalVoluntario = 1,
    QuedaInesperada = 2
}

public sealed record EvidenciaSaidaProcessoAutorizado(
    AplicativoSessaoAutorizado Aplicativo,
    int ProcessId,
    CausaSaidaProcessoAutorizado Causa,
    int? CodigoSaida,
    DateTimeOffset DetectadoEmUtc,
    string ResumoSeguro);

public sealed record SnapshotProcessosSessao(
    IReadOnlyList<ProcessoAutorizadoEmExecucao> EmExecucao,
    IReadOnlyList<EvidenciaSaidaProcessoAutorizado> SaidasObservadas,
    IReadOnlyList<AplicativoSessaoAutorizado>? AplicativosNaoVerificaveis = null);

public enum EstadoTarefaAgente
{
    Desconhecido = 0,
    Ocioso = 1,
    EmExecucao = 2,
    Concluida = 3,
    AguardandoIntervencao = 4,
    SemResposta = 5,
    Erro = 6
}

public sealed record DiagnosticoAgente(
    AplicativoSessaoAutorizado Aplicativo,
    bool EmExecucao,
    EstadoTarefaAgente EstadoTarefa,
    int? TarefasAtivas,
    int? TarefasConcluidas,
    int? TarefasAguardandoIntervencao,
    bool IntegracaoDisponivel,
    string DetalhesPtBr,
    double? CpuPercentual = null,
    double? RamMb = null,
    double? GpuPercentual = null);

public sealed record CotaProvedorOpenUsage(
    string Provedor,
    string? Plano,
    double? UsoPercentual,
    string ResumoPtBr);

public sealed record ResumoCotasOpenUsage(
    bool Disponivel,
    DateTimeOffset? AtualizadoEmUtc,
    IReadOnlyList<CotaProvedorOpenUsage> Cotas,
    string MensagemPtBr);

public sealed record ResultadoOperacaoAplicativo(
    bool Sucesso,
    string MensagemPtBr,
    bool BloqueadoPorSeguranca = false,
    bool RequerConfirmacao = false,
    string? AcaoConfirmacaoSugerida = null,
    IReadOnlyList<AplicativoSessaoAutorizado>? AplicativosAfetados = null,
    bool SessaoIndisponivel = false)
{
    public static ResultadoOperacaoAplicativo Ok(
        string mensagemPtBr,
        IReadOnlyList<AplicativoSessaoAutorizado>? afetados = null)
        => new(true, mensagemPtBr, false, false, null, afetados);

    /// <summary>
    /// <paramref name="sessaoIndisponivel"/> marca falha transitória (bandeja/sessão interativa indisponível):
    /// agendamentos permanecem pendentes para nova tentativa dentro da tolerância.
    /// </summary>
    public static ResultadoOperacaoAplicativo Falha(
        string mensagemPtBr,
        bool bloqueadoPorSeguranca = false,
        bool requerConfirmacao = false,
        string? acaoConfirmacao = null,
        bool sessaoIndisponivel = false)
        => new(false, mensagemPtBr, bloqueadoPorSeguranca, requerConfirmacao, acaoConfirmacao, null, sessaoIndisponivel);
}

public sealed record AlertaMonitoramentoAplicativo(
    AplicativoSessaoAutorizado Aplicativo,
    string Codigo,
    string MensagemPtBr,
    DateTimeOffset OcorridoEmUtc);

public enum EstadoRestauracaoBoot
{
    JaProcessadoNesteBoot = 0,
    SemPolitica = 1,
    AguardandoSessao = 2,
    Concluida = 3
}

public sealed record ResultadoRestauracaoBoot(
    EstadoRestauracaoBoot Estado,
    ResultadoOperacaoAplicativo? Resultado,
    DateTimeOffset BootAtualUtc);
