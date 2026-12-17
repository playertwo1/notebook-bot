using NotebookBot.Core.Aplicativos;

namespace NotebookBot.Core.Historico;

/// <summary>
/// Repositório padrão enquanto o SQLite não estiver registrado (TryAddSingleton). Não grava nada, não lança e
/// devolve apenas dados indisponíveis: nenhum valor é inventado nem vira zero.
/// </summary>
public sealed class RepositorioHistoricoNulo : IRepositorioHistorico
{
    public Task RegistrarAmostrasAsync(IReadOnlyList<AmostraHistorico> amostras, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task RegistrarEventoAsync(EventoHistorico evento, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task<SerieHistorico> ObterSerieAsync(MetricaHistorico metrica, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
        => Task.FromResult(new SerieHistorico(metrica, metrica.ToString(), string.Empty, []));

    public Task<IReadOnlyDictionary<MetricaHistorico, SerieHistorico>> ObterSeriesAsync(
        IReadOnlyCollection<MetricaHistorico> metricas,
        DateTimeOffset inicioUtc,
        DateTimeOffset fimUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metricas);
        IReadOnlyDictionary<MetricaHistorico, SerieHistorico> resultado = metricas
            .Distinct()
            .ToDictionary(m => m, m => new SerieHistorico(m, m.ToString(), string.Empty, []));
        return Task.FromResult(resultado);
    }

    public Task<IReadOnlyList<EventoHistorico>> ObterEventosAsync(DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<EventoHistorico>>([]);

    public Task<IReadOnlyList<ResumoDiario>> ObterResumosDiariosAsync(DateOnly inicio, DateOnly fim, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ResumoDiario>>([]);

    public Task<IReadOnlyList<ResumoMensal>> ObterResumosMensaisAsync(int anoInicio, int mesInicio, int anoFim, int mesFim, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ResumoMensal>>([]);

    public Task<ResultadoManutencaoHistorico> ConsolidarEExpurgarAsync(DateTimeOffset agoraUtc, CancellationToken cancellationToken = default)
        => Task.FromResult(new ResultadoManutencaoHistorico(0, 0, 0));
}

/// <summary>Classifica alertas existentes de aplicativos e automações nos tipos 21–23 de D4 (N7.4).</summary>
public static class ClassificadorAlertasAvisos
{
    private static readonly HashSet<string> CodigosFechamentoInesperado =
    [
        "app_recuperado", "app_recuperacao_falhou", "app_recuperacao_limite_atingido", "agendamento_interrompido"
    ];

    /// <summary>
    /// Mapeamento: fechamento inesperado → 21; sem resposta → 22; demais atenções de agentes, agendamentos e
    /// automações (inclusive confirmações pedidas pelo Telegram) → 23 com severidade Atenção. A chave é o código de origem.
    /// </summary>
    public static AvisoSolicitado Classificar(AlertaMonitoramentoAplicativo alerta)
    {
        ArgumentNullException.ThrowIfNull(alerta);
        var tipo = CodigosFechamentoInesperado.Contains(alerta.Codigo)
            ? TipoAviso.AppFechadoInesperadamente
            : alerta.Codigo is "app_sem_resposta" or "agente_semresposta"
                ? TipoAviso.AppSemResposta
                : TipoAviso.ConfirmacaoAberturaApp;

        return new AvisoSolicitado(
            tipo,
            $"{alerta.Codigo}|{alerta.Aplicativo}",
            alerta.MensagemPtBr,
            SeveridadeAviso.Atencao,
            alerta.OcorridoEmUtc);
    }

    /// <summary>
    /// Mensagem de automação (agendador protegido, /inteligente e restauração) como confirmação/atenção (tipo 23).
    /// A chave é estável: código de origem + id do agendamento, aviso ou app. Nunca a mensagem, que muda com o texto.
    /// </summary>
    public static AvisoSolicitado ClassificarAutomacao(string codigoOrigem, string idOrigem, string mensagemPtBr, DateTimeOffset agoraUtc)
        => new(TipoAviso.ConfirmacaoAberturaApp, $"{codigoOrigem}|{idOrigem}", mensagemPtBr, SeveridadeAviso.Atencao, agoraUtc);
}
