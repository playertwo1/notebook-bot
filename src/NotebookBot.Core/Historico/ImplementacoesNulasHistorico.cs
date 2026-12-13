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

    public Task<IReadOnlyList<EventoHistorico>> ObterEventosAsync(DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<EventoHistorico>>([]);

    public Task<IReadOnlyList<ResumoDiario>> ObterResumosDiariosAsync(DateOnly inicio, DateOnly fim, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ResumoDiario>>([]);

    public Task<IReadOnlyList<ResumoMensal>> ObterResumosMensaisAsync(int anoInicio, int mesInicio, int anoFim, int mesFim, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ResumoMensal>>([]);

    public Task<ResultadoManutencaoHistorico> ConsolidarEExpurgarAsync(DateTimeOffset agoraUtc, CancellationToken cancellationToken = default)
        => Task.FromResult(new ResultadoManutencaoHistorico(0, 0, 0));
}

/// <summary>Analítico padrão: todo indicador sai como Indisponivel com observação (nunca zero).</summary>
public sealed class AnaliticoHistoricoIndisponivel : IAnaliticoHistorico
{
    public Task<RelatorioPeriodo> GerarRelatorioAsync(PeriodoRelatorio periodo, CancellationToken cancellationToken = default)
    {
        var titulo = periodo switch
        {
            PeriodoRelatorio.Hoje => "Hoje",
            PeriodoRelatorio.Ontem => "Ontem",
            PeriodoRelatorio.Ultimos7Dias => "Últimos 7 dias",
            _ => "Mês atual"
        };

        return Task.FromResult(new RelatorioPeriodo(
            periodo,
            DateTimeOffset.MinValue,
            DateTimeOffset.MinValue,
            titulo,
            [new IndicadorHistorico(
                "historico",
                "Histórico de uso",
                null,
                string.Empty,
                OrigemValor.Indisponivel,
                "Histórico indisponível nesta versão do serviço.")],
            [],
            []));
    }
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

    /// <summary>Mensagem de automação (agendador protegido e /inteligente) enviada como confirmação/atenção (tipo 23).</summary>
    public static AvisoSolicitado ClassificarAutomacao(string mensagemPtBr, DateTimeOffset agoraUtc)
        => new(TipoAviso.ConfirmacaoAberturaApp, mensagemPtBr, mensagemPtBr, SeveridadeAviso.Atencao, agoraUtc);
}
