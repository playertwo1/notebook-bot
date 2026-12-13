namespace NotebookBot.Core.Historico;

public enum TipoMidiaTelegram { Foto = 1, Documento = 2 }

/// <summary>Arquivo (foto PNG ou documento) a ser enviado pelo transporte, com legenda pt-BR.</summary>
public sealed record ArquivoMidiaTelegram(TipoMidiaTelegram Tipo, byte[] Conteudo, string NomeArquivo, string LegendaPtBr);

/// <summary>Resposta de um comando de leitura com mídia: texto opcional seguido dos arquivos.</summary>
public sealed record RespostaMidiaTelegram(string TextoPtBr, IReadOnlyList<ArquivoMidiaTelegram> Arquivos);

/// <summary>
/// Comandos de leitura do histórico no Telegram: /grafico, /relatorio e /exportar (N7.6, D8).
/// Só lê o analítico e gera arquivos locais; não altera estado nem chama rede.
/// </summary>
public sealed class ComandosHistoricoTelegram
{
    public const string UsoGrafico = "Uso: /grafico <cpu|gpu|ram|temperatura|bateria|energia> [hoje|ontem|7d]";
    public const string UsoRelatorio = "Uso: /relatorio [hoje|ontem|7d|mes]";
    public const string UsoExportar = "Uso: /exportar <csv|pdf> [hoje|ontem|7d|mes]";
    private const string FalhaConsulta = "Não foi possível consultar o histórico agora. Nada foi enviado; tente novamente.";

    private static readonly Dictionary<string, (MetricaHistorico Metrica, string Nome, string Unidade)> Metricas = new(StringComparer.Ordinal)
    {
        ["cpu"] = (MetricaHistorico.CpuPercentual, "CPU", "%"),
        ["gpu"] = (MetricaHistorico.GpuPercentual, "GPU", "%"),
        ["ram"] = (MetricaHistorico.RamPercentual, "RAM", "%"),
        ["temperatura"] = (MetricaHistorico.TemperaturaMaximaCelsius, "Temperatura máxima", "°C"),
        ["bateria"] = (MetricaHistorico.BateriaPercentual, "Bateria", "%"),
        ["energia"] = (MetricaHistorico.PotenciaWatts, "Potência", "W"),
    };

    /// <summary>Máximo de pontos por série em gráfico ou PDF (média por balde; lacunas continuam lacunas).</summary>
    public const int MaximoPontosSerie = 1500;

    /// <summary>Tempo máximo para gerar a resposta de um comando (consulta, gráficos e arquivo).</summary>
    public static readonly TimeSpan LimiteGeracaoPadrao = TimeSpan.FromSeconds(30);

    public const string MensagemTempoEsgotado =
        "A geração do histórico passou de 30 s e foi cancelada. Nada foi enviado; tente um período menor (hoje ou ontem).";

    private readonly IAnaliticoHistorico _analitico;
    private readonly IRelogio _relogio;
    private readonly Func<TimeZoneInfo> _fusoLocal;
    private readonly TimeSpan _limiteGeracao;
    private readonly RenderizadorGraficos _renderizador;
    private readonly ExportadorCsv _exportadorCsv;
    private readonly ExportadorPdf _exportadorPdf;

    /// <param name="fusoLocal">Lido a cada uso, para que uma troca de fuso valha sem reiniciar o serviço.</param>
    public ComandosHistoricoTelegram(
        IAnaliticoHistorico analitico,
        IRelogio relogio,
        Func<TimeZoneInfo>? fusoLocal = null,
        TimeSpan? limiteGeracao = null)
    {
        _analitico = analitico ?? throw new ArgumentNullException(nameof(analitico));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _fusoLocal = fusoLocal ?? (() => TimeZoneInfo.Local);
        _limiteGeracao = limiteGeracao ?? LimiteGeracaoPadrao;
        if (_limiteGeracao <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(limiteGeracao), "O limite de geração deve ser positivo.");
        }

        _renderizador = new RenderizadorGraficos();
        _exportadorCsv = new ExportadorCsv();
        _exportadorPdf = new ExportadorPdf();
    }

    public static bool EhComando(string? comandoNormalizado)
        => comandoNormalizado is "/grafico" or "/relatorio" or "/exportar";

    public async Task<RespostaMidiaTelegram> ProcessarAsync(
        string? textoCompleto,
        string comandoNormalizado,
        CancellationToken cancellationToken = default)
    {
        var argumentos = (textoCompleto ?? string.Empty)
            .Trim()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .Select(a => a.ToLowerInvariant())
            .ToArray();

        using var limite = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limite.CancelAfter(_limiteGeracao);
        try
        {
            return comandoNormalizado switch
            {
                "/grafico" => await ProcessarGraficoAsync(argumentos, limite.Token).ConfigureAwait(false),
                "/relatorio" => await ProcessarRelatorioAsync(argumentos, limite.Token).ConfigureAwait(false),
                "/exportar" => await ProcessarExportarAsync(argumentos, limite.Token).ConfigureAwait(false),
                _ => new RespostaMidiaTelegram("Comando de histórico não reconhecido.", [])
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && limite.IsCancellationRequested)
        {
            // Estourou o limite de 30 s: resposta clara, sem arquivo parcial.
            return new RespostaMidiaTelegram(MensagemTempoEsgotado, []);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (FontesPdfIndisponiveisException ex)
        {
            return new RespostaMidiaTelegram(ex.Message, []);
        }
        catch (Exception)
        {
            // Mensagem genérica: detalhes internos não vão ao chat do proprietário.
            return new RespostaMidiaTelegram(FalhaConsulta, []);
        }
    }

    /// <summary>
    /// Reduz a série a no máximo <paramref name="maximoPontos"/> pontos: média por balde contíguo de pontos válidos.
    /// Balde sem nenhum ponto válido vira uma lacuna Indisponivel (nunca zero).
    /// </summary>
    public static SerieHistorico ReduzirSerie(SerieHistorico serie, int maximoPontos = MaximoPontosSerie)
    {
        ArgumentNullException.ThrowIfNull(serie);
        if (maximoPontos <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximoPontos), "O máximo de pontos deve ser positivo.");
        }

        var pontos = serie.Pontos;
        if (pontos.Count <= maximoPontos)
        {
            return serie;
        }

        var reduzidos = new List<PontoSerie>(maximoPontos);
        for (var balde = 0; balde < maximoPontos; balde++)
        {
            var inicio = (int)((long)balde * pontos.Count / maximoPontos);
            var fim = (int)((long)(balde + 1) * pontos.Count / maximoPontos);
            var validos = new List<PontoSerie>();
            for (var i = inicio; i < fim; i++)
            {
                if (pontos[i].Valor is not null && pontos[i].Origem != OrigemValor.Indisponivel)
                {
                    validos.Add(pontos[i]);
                }
            }

            if (validos.Count == 0)
            {
                reduzidos.Add(new PontoSerie(pontos[inicio].InstanteUtc, null, OrigemValor.Indisponivel));
                continue;
            }

            var media = validos.Average(p => p.Valor!.Value);
            var origem = validos.Select(p => p.Origem).Aggregate(CatalogoHistorico.Pior);
            reduzidos.Add(new PontoSerie(pontos[inicio].InstanteUtc, media, origem));
        }

        return serie with { Pontos = reduzidos };
    }

    private static RelatorioPeriodo ReduzirSeries(RelatorioPeriodo relatorio)
        => relatorio with { Series = relatorio.Series.Select(s => ReduzirSerie(s)).ToArray() };

    private async Task<RespostaMidiaTelegram> ProcessarGraficoAsync(string[] argumentos, CancellationToken ct)
    {
        if (argumentos.Length is < 1 or > 2 || !Metricas.TryGetValue(argumentos[0], out var metrica))
        {
            return new RespostaMidiaTelegram(UsoGrafico, []);
        }

        if (!TentarObterPeriodo(argumentos.Length == 2 ? argumentos[1] : null, aceitaMes: false, out var periodo))
        {
            return new RespostaMidiaTelegram(UsoGrafico, []);
        }

        var relatorio = await _analitico.GerarRelatorioAsync(periodo, ct).ConfigureAwait(false);
        var serie = ReduzirSerie(ObterSerie(relatorio, metrica));
        var titulo = $"{metrica.Nome} - {relatorio.TituloPtBr}";

        if (!TemDados(serie))
        {
            return new RespostaMidiaTelegram(
                $"Sem dados de {metrica.Nome} no período ({relatorio.TituloPtBr}). Nenhum gráfico foi gerado.",
                []);
        }

        var png = _renderizador.RenderizarPng(serie, _fusoLocal());
        var arquivo = new ArquivoMidiaTelegram(
            TipoMidiaTelegram.Foto,
            png,
            $"grafico-{argumentos[0]}-{TokenPeriodo(periodo)}.png",
            $"{titulo}. Legenda: Medido e Estimado; lacunas indicam indisponível.");

        return new RespostaMidiaTelegram(string.Empty, [arquivo]);
    }

    private async Task<RespostaMidiaTelegram> ProcessarRelatorioAsync(string[] argumentos, CancellationToken ct)
    {
        if (argumentos.Length > 1 || !TentarObterPeriodo(argumentos.Length == 1 ? argumentos[0] : null, aceitaMes: true, out var periodo))
        {
            return new RespostaMidiaTelegram(UsoRelatorio, []);
        }

        var relatorio = await _analitico.GerarRelatorioAsync(periodo, ct).ConfigureAwait(false);

        var linhas = new List<string> { relatorio.TituloPtBr, "Indicadores:" };
        linhas.AddRange(relatorio.Indicadores.Select(ExportadorPdf.TextoIndicador).Select(l => "- " + l));
        linhas.Add($"Eventos no período: {relatorio.Eventos.Count}");
        foreach (var evento in relatorio.Eventos.TakeLast(10))
        {
            linhas.Add($"- {FormatarLocal(evento.InstanteUtc)} {evento.Categoria}: {evento.DescricaoPtBr}");
        }

        var arquivos = new List<ArquivoMidiaTelegram>();
        foreach (var serie in ReduzirSeries(relatorio).Series.Where(TemDados))
        {
            var png = _renderizador.RenderizarPng(serie, _fusoLocal());
            arquivos.Add(new ArquivoMidiaTelegram(
                TipoMidiaTelegram.Foto,
                png,
                $"grafico-{TokenPeriodo(periodo)}-{serie.NomePtBr.ToLowerInvariant().Replace(' ', '-')}.png",
                $"{serie.NomePtBr} - {relatorio.TituloPtBr}"));
        }

        if (arquivos.Count == 0)
        {
            linhas.Add("Sem dados suficientes para gerar gráficos neste período.");
        }

        return new RespostaMidiaTelegram(string.Join(Environment.NewLine, linhas), arquivos);
    }

    private async Task<RespostaMidiaTelegram> ProcessarExportarAsync(string[] argumentos, CancellationToken ct)
    {
        if (argumentos.Length is < 1 or > 2 || argumentos[0] is not ("csv" or "pdf"))
        {
            return new RespostaMidiaTelegram(UsoExportar, []);
        }

        if (!TentarObterPeriodo(argumentos.Length == 2 ? argumentos[1] : null, aceitaMes: true, out var periodo))
        {
            return new RespostaMidiaTelegram(UsoExportar, []);
        }

        var relatorio = await _analitico.GerarRelatorioAsync(periodo, ct).ConfigureAwait(false);
        var carimbo = TimeZoneInfo.ConvertTimeFromUtc(_relogio.AgoraUtc.UtcDateTime, _fusoLocal()).ToString("yyyyMMdd-HHmm", System.Globalization.CultureInfo.InvariantCulture);
        var nomeBase = $"notebook-bot-{TokenPeriodo(periodo)}-{carimbo}";

        var arquivo = argumentos[0] == "csv"
            ? new ArquivoMidiaTelegram(
                TipoMidiaTelegram.Documento,
                _exportadorCsv.Exportar(relatorio, _fusoLocal()),
                nomeBase + ".csv",
                $"CSV de {relatorio.TituloPtBr}: UTF-8 com BOM, separador ';', origem em cada linha.")
            : new ArquivoMidiaTelegram(
                TipoMidiaTelegram.Documento,
                _exportadorPdf.Exportar(ReduzirSeries(relatorio), _fusoLocal(), _renderizador),
                nomeBase + ".pdf",
                $"PDF de {relatorio.TituloPtBr} com indicadores, gráficos e eventos.");

        return new RespostaMidiaTelegram(string.Empty, [arquivo]);
    }

    private static SerieHistorico ObterSerie(RelatorioPeriodo relatorio, (MetricaHistorico Metrica, string Nome, string Unidade) metrica)
    {
        return relatorio.Series.FirstOrDefault(s => s.Metrica == metrica.Metrica)
            ?? new SerieHistorico(metrica.Metrica, metrica.Nome, metrica.Unidade, []);
    }

    private static bool TemDados(SerieHistorico serie)
        => serie.Pontos.Any(p => p.Valor.HasValue && p.Origem != OrigemValor.Indisponivel);

    private static bool TentarObterPeriodo(string? token, bool aceitaMes, out PeriodoRelatorio periodo)
    {
        periodo = PeriodoRelatorio.Hoje;
        switch (token?.ToLowerInvariant())
        {
            case null or "" or "hoje":
                periodo = PeriodoRelatorio.Hoje;
                return true;
            case "ontem":
                periodo = PeriodoRelatorio.Ontem;
                return true;
            case "7d":
                periodo = PeriodoRelatorio.Ultimos7Dias;
                return true;
            case "mes" when aceitaMes:
                periodo = PeriodoRelatorio.MesAtual;
                return true;
            default:
                return false;
        }
    }

    private static string TokenPeriodo(PeriodoRelatorio periodo) => periodo switch
    {
        PeriodoRelatorio.Hoje => "hoje",
        PeriodoRelatorio.Ontem => "ontem",
        PeriodoRelatorio.Ultimos7Dias => "7d",
        _ => "mes"
    };

    private string FormatarLocal(DateTimeOffset instanteUtc)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(instanteUtc.UtcDateTime, _fusoLocal());
        return local.ToString("dd/MM HH:mm", System.Globalization.CultureInfo.GetCultureInfo("pt-BR"));
    }
}
