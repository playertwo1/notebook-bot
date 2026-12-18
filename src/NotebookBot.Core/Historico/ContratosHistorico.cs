namespace NotebookBot.Core.Historico;

public enum OrigemValor { Medido = 1, Estimado = 2, Indisponivel = 3 }

public enum MetricaHistorico
{
    CpuPercentual = 1, GpuPercentual = 2, RamPercentual = 3, SsdUsoPercentual = 4,
    TemperaturaMaximaCelsius = 5, BateriaPercentual = 6,
    PotenciaWatts = 7,      // > 0 = consumo/descarga; Medido só quando a bateria reporta taxa
    NaTomada = 8,           // 1/0
    TelaLigada = 9          // 1/0
}

public sealed record AmostraHistorico(DateTimeOffset InstanteUtc, MetricaHistorico Metrica, double? Valor, OrigemValor Origem);
public sealed record EventoHistorico(DateTimeOffset InstanteUtc, string Categoria, string DescricaoPtBr, string? Chave);
public sealed record PontoSerie(DateTimeOffset InstanteUtc, double? Valor, OrigemValor Origem);
public sealed record SerieHistorico(MetricaHistorico Metrica, string NomePtBr, string Unidade, IReadOnlyList<PontoSerie> Pontos);
public sealed record ResumoDiario(DateOnly Dia, MetricaHistorico Metrica, double? Minimo, double? Media, double? Maximo, int Amostras, OrigemValor Origem);
public sealed record ResumoMensal(int Ano, int Mes, MetricaHistorico Metrica, double? Minimo, double? Media, double? Maximo, int Amostras, OrigemValor Origem);
public sealed record ResultadoManutencaoHistorico(int DiasConsolidados, int AmostrasRemovidas, int EventosRemovidos);

public sealed record IndicadorHistorico(string Chave, string NomePtBr, double? Valor, string Unidade, OrigemValor Origem, string? ObservacaoPtBr);

public enum PeriodoRelatorio { Hoje = 1, Ontem = 2, Ultimos7Dias = 3, MesAtual = 4 }

public sealed record RelatorioPeriodo(
    PeriodoRelatorio Periodo, DateTimeOffset InicioUtc, DateTimeOffset FimUtc, string TituloPtBr,
    IReadOnlyList<IndicadorHistorico> Indicadores,   // D8 1–21 quando houver dado; senão Indisponivel com observação
    IReadOnlyList<SerieHistorico> Series,            // CPU, GPU, RAM, temperatura, bateria, potência
    IReadOnlyList<EventoHistorico> Eventos);

public sealed record SeriePeriodo(
    PeriodoRelatorio Periodo,
    DateTimeOffset InicioUtc,
    DateTimeOffset FimUtc,
    string TituloPtBr,
    SerieHistorico Serie);

public sealed record ResumoEnergiaHoje(
    DateTimeOffset InicioUtc,
    DateTimeOffset FimUtc,
    IndicadorHistorico ConsumoKwh,
    IndicadorHistorico CustoReais);

public interface IRepositorioHistorico
{
    Task RegistrarAmostrasAsync(IReadOnlyList<AmostraHistorico> amostras, CancellationToken cancellationToken = default);
    Task RegistrarEventoAsync(EventoHistorico evento, CancellationToken cancellationToken = default);
    Task<SerieHistorico> ObterSerieAsync(MetricaHistorico metrica, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<MetricaHistorico, SerieHistorico>> ObterSeriesAsync(IReadOnlyCollection<MetricaHistorico> metricas, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<EventoHistorico>> ObterEventosAsync(DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<EventoHistorico>> ObterEventosRecentesPorCategoriaAsync(string categoria, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, int limite, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ResumoDiario>> ObterResumosDiariosAsync(DateOnly inicio, DateOnly fim, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ResumoMensal>> ObterResumosMensaisAsync(int anoInicio, int mesInicio, int anoFim, int mesFim, CancellationToken cancellationToken = default);
    Task<ResultadoManutencaoHistorico> ConsolidarEExpurgarAsync(DateTimeOffset agoraUtc, CancellationToken cancellationToken = default);
}

public interface IAnaliticoHistorico
{
    Task<RelatorioPeriodo> GerarRelatorioAsync(PeriodoRelatorio periodo, CancellationToken cancellationToken = default);
    Task<SeriePeriodo> ObterSeriePeriodoAsync(PeriodoRelatorio periodo, MetricaHistorico metrica, CancellationToken cancellationToken = default);
    Task<ResumoEnergiaHoje> ObterResumoEnergiaHojeAsync(CancellationToken cancellationToken = default);
}

// Os 26 avisos de D4, numerados como no questionário.
public enum TipoAviso
{
    Ligado = 1, Desligando = 2, Reiniciando = 3, SuspensaoOuHibernacao = 4, Retorno = 5, DesligamentoInesperadoOuTravamento = 6,
    Carregador = 7, BateriaBaixa = 8, BateriaCritica = 9, CargaNoLimite = 10, ConsumoAnormal = 11, DegradacaoSaude = 12,
    TemperaturaAlta = 13, CpuAltaProlongada = 14, RamAlta = 15, PoucoEspacoSsd = 16, ConsumoExcessivoApp = 17,
    InternetQuedaRetorno = 18, TrocaWifi = 19, OfflineInesperado = 20,
    AppFechadoInesperadamente = 21, AppSemResposta = 22, ConfirmacaoAberturaApp = 23,
    RelatorioDiario = 24, RelatorioSemanal = 25, ResumoAoDesligar = 26
}

public enum SeveridadeAviso { Informativo = 1, Atencao = 2, Critico = 3 }

public sealed record AvisoSolicitado(TipoAviso Tipo, string Chave, string MensagemPtBr, SeveridadeAviso Severidade, DateTimeOffset OcorridoEmUtc);

/// <summary>
/// Desfecho de uma emissão. Só <see cref="Enviado"/> e <see cref="EnfileiradoParaReenvio"/> contam como aceitos: o episódio
/// de origem só fica travado nesses casos. <see cref="Descartado"/> indica erro permanente do Telegram (400/403).
/// </summary>
public enum StatusEmissaoAviso { Enviado = 1, SuprimidoPorCooldown = 2, EnfileiradoParaReenvio = 3, DesativadoPeloDono = 4, Descartado = 5 }

public sealed record ResultadoEmissaoAviso(StatusEmissaoAviso Status, string? MotivoPtBr);

public interface ICentralAvisos
{
    Task<ResultadoEmissaoAviso> EmitirAsync(AvisoSolicitado aviso, CancellationToken cancellationToken = default);

    bool EstaAtivo(TipoAviso tipo);

    bool DefinirAtivo(TipoAviso tipo, bool ativo);
}
