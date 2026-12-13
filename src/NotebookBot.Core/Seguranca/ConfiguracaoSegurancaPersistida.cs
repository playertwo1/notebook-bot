namespace NotebookBot.Core.Seguranca;

/// <summary>
/// Evento de auditoria local sem segredos para histórico de vínculo, rotação de token e tentativas não autorizadas (D10, D21).
/// </summary>
public sealed record EventoAuditoriaSeguranca(
    Guid EventoId,
    DateTimeOffset OcorridoEmUtc,
    string TipoEvento,
    string ResumoSeguro);

/// <summary>
/// Configuração de segurança persistida em diretório com ACL restrita (SID autorizado, proprietário Telegram, identidade do bot e sessão ativa).
/// Nunca armazena o token do bot em texto puro (D10, D21).
/// </summary>
public sealed record ConfiguracaoSegurancaPersistida
{
    public const int VersaoAtualEsquema = 1;

    public int VersaoEsquema { get; init; } = VersaoAtualEsquema;
    public string? SidProprietarioAutorizado { get; init; }
    public string? SidServidorEsperado { get; init; }
    public long? ProprietarioTelegramUserId { get; init; }
    public string? ProprietarioTelegramUsername { get; init; }
    public DateTimeOffset? ProprietarioVinculadoEmUtc { get; init; }
    public long? BotId { get; init; }
    public string? BotUsername { get; init; }
    public Guid? SessaoAtivaId { get; init; }
    public long VersaoSessao { get; init; }
    public IReadOnlyList<EventoAuditoriaSeguranca> HistoricoEventos { get; init; } = [];
}
