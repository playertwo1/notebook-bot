using System.IO;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Painel;
using NotebookBot.Core.Telemetria;
using NotebookBot.Service.Painel;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// Testes de paridade, regressão de contagem de consultas e pooling SQLite para leituras em lote e direcionadas.
/// </summary>
public sealed class N7BatchQueriesPoolingTests
{
    private static readonly TimeZoneInfo FusoLocal = TimeZoneInfo.CreateCustomTimeZone(
        "Brasilia-fixo", TimeSpan.FromHours(-3), "Brasilia-fixo", "Brasilia-fixo");

    // 13/12/2026 15:00 locais (UTC-03:00) = 18:00 UTC.
    private static readonly DateTimeOffset AgoraUtc = new(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);

    // ------------------------------------------------------------------ ObterSeriesAsync parity

    [Fact]
    public async Task ObterSeriesAsync_RetornaParidadeExataComObterSerieAsync_IncluindoOrdemENulos()
    {
        using var ctx = new CtxSqlite();
        var t0 = Local(2026, 12, 13, 10, 0);
        await ctx.Repo.RegistrarAmostrasAsync(
        [
            new AmostraHistorico(t0, MetricaHistorico.CpuPercentual, 15.5, OrigemValor.Medido),
            new AmostraHistorico(t0, MetricaHistorico.CpuPercentual, 22.0, OrigemValor.Estimado), // mesmo instante: ordenação por rowid
            new AmostraHistorico(t0.AddMinutes(1), MetricaHistorico.CpuPercentual, null, OrigemValor.Medido),
            new AmostraHistorico(t0, MetricaHistorico.RamPercentual, 64.2, OrigemValor.Medido),
            new AmostraHistorico(t0.AddMinutes(2), MetricaHistorico.PotenciaWatts, 18.75, OrigemValor.Estimado),
            new AmostraHistorico(t0.AddMinutes(3), MetricaHistorico.TelaLigada, 1, OrigemValor.Medido)
        ]);

        var inicio = t0.AddHours(-1);
        var fim = t0.AddHours(1);
        MetricaHistorico[] solicitadas =
        [
            MetricaHistorico.CpuPercentual,
            MetricaHistorico.RamPercentual,
            MetricaHistorico.GpuPercentual, // sem dados
            MetricaHistorico.PotenciaWatts,
            MetricaHistorico.CpuPercentual  // duplicada: deve deduplicar sem erro
        ];

        var emLote = await ctx.Repo.ObterSeriesAsync(solicitadas, inicio, fim);

        Assert.Equal(4, emLote.Count);
        Assert.DoesNotContain(MetricaHistorico.TelaLigada, emLote.Keys);

        foreach (var metrica in solicitadas.Distinct())
        {
            var individual = await ctx.Repo.ObterSerieAsync(metrica, inicio, fim);
            var lote = emLote[metrica];
            Assert.Equal(individual.Metrica, lote.Metrica);
            Assert.Equal(individual.NomePtBr, lote.NomePtBr);
            Assert.Equal(individual.Unidade, lote.Unidade);
            Assert.Equal(individual.Pontos, lote.Pontos);
        }

        // Lista vazia retorna dicionário vazio.
        var vazio = await ctx.Repo.ObterSeriesAsync([], inicio, fim);
        Assert.Empty(vazio);

        // Métrica inválida e intervalo invertido lançam ArgumentException.
        await Assert.ThrowsAsync<ArgumentException>(() => ctx.Repo.ObterSeriesAsync([(MetricaHistorico)999], inicio, fim));
        await Assert.ThrowsAsync<ArgumentException>(() => ctx.Repo.ObterSeriesAsync([MetricaHistorico.CpuPercentual], fim, inicio));
    }

    // ------------------------------------------------------------------ Paridade de relatórios entre lote e leitura individual

    [Theory]
    [InlineData(PeriodoRelatorio.Hoje)]
    [InlineData(PeriodoRelatorio.Ontem)]
    [InlineData(PeriodoRelatorio.Ultimos7Dias)]
    [InlineData(PeriodoRelatorio.MesAtual)]
    public async Task GerarRelatorioAsync_ParidadeExataEntreLoteELeituraIndividual(PeriodoRelatorio periodo)
    {
        using var ctx = new CtxSqlite();
        await PopularHistoricoCompletoAsync(ctx);
        var snapshot = CriarSnapshotCompleto();

        var analiticoLote = new AnaliticoHistorico(ctx.Repo, ctx.Relogio, () => FusoLocal, () => snapshot);
        var analiticoIndividual = new AnaliticoHistorico(new RepositorioIndividualWrapper(ctx.Repo), ctx.Relogio, () => FusoLocal, () => snapshot);

        var relatorioLote = await analiticoLote.GerarRelatorioAsync(periodo);
        var relatorioIndividual = await analiticoIndividual.GerarRelatorioAsync(periodo);

        Assert.Equal(relatorioIndividual.Periodo, relatorioLote.Periodo);
        Assert.Equal(relatorioIndividual.InicioUtc, relatorioLote.InicioUtc);
        Assert.Equal(relatorioIndividual.FimUtc, relatorioLote.FimUtc);
        Assert.Equal(relatorioIndividual.TituloPtBr, relatorioLote.TituloPtBr);
        Assert.Equal(relatorioIndividual.Indicadores, relatorioLote.Indicadores);
        Assert.Equal(relatorioIndividual.Eventos, relatorioLote.Eventos);
        Assert.Equal(relatorioIndividual.Series.Count, relatorioLote.Series.Count);

        for (var i = 0; i < relatorioIndividual.Series.Count; i++)
        {
            Assert.Equal(relatorioIndividual.Series[i].Metrica, relatorioLote.Series[i].Metrica);
            Assert.Equal(relatorioIndividual.Series[i].NomePtBr, relatorioLote.Series[i].NomePtBr);
            Assert.Equal(relatorioIndividual.Series[i].Unidade, relatorioLote.Series[i].Unidade);
            Assert.Equal(relatorioIndividual.Series[i].Pontos, relatorioLote.Series[i].Pontos);
        }
    }

    [Fact]
    public async Task MetodosDirecionados_ParidadeExataComGerarRelatorioAsync()
    {
        using var ctx = new CtxSqlite();
        await PopularHistoricoCompletoAsync(ctx);
        var analitico = new AnaliticoHistorico(ctx.Repo, ctx.Relogio, () => FusoLocal, () => null);

        var relatorioHoje = await analitico.GerarRelatorioAsync(PeriodoRelatorio.Hoje);
        var resumoHoje = await analitico.ObterResumoEnergiaHojeAsync();

        Assert.Equal(relatorioHoje.InicioUtc, resumoHoje.InicioUtc);
        Assert.Equal(relatorioHoje.FimUtc, resumoHoje.FimUtc);
        Assert.Equal(relatorioHoje.Indicadores.Single(i => i.Chave == "consumo_kwh"), resumoHoje.ConsumoKwh);
        Assert.Equal(relatorioHoje.Indicadores.Single(i => i.Chave == "custo_reais"), resumoHoje.CustoReais);

        foreach (var periodo in Enum.GetValues<PeriodoRelatorio>())
        {
            var relatorio = await analitico.GerarRelatorioAsync(periodo);
            foreach (var serieEsperada in relatorio.Series)
            {
                var serieDirecionada = await analitico.ObterSeriePeriodoAsync(periodo, serieEsperada.Metrica);
                Assert.Equal(relatorio.Periodo, serieDirecionada.Periodo);
                Assert.Equal(relatorio.InicioUtc, serieDirecionada.InicioUtc);
                Assert.Equal(relatorio.FimUtc, serieDirecionada.FimUtc);
                Assert.Equal(relatorio.TituloPtBr, serieDirecionada.TituloPtBr);
                Assert.Equal(serieEsperada.Metrica, serieDirecionada.Serie.Metrica);
                Assert.Equal(serieEsperada.NomePtBr, serieDirecionada.Serie.NomePtBr);
                Assert.Equal(serieEsperada.Unidade, serieDirecionada.Serie.Unidade);
                Assert.Equal(serieEsperada.Pontos, serieDirecionada.Serie.Pontos);
            }
        }
    }

    [Fact]
    public async Task ObterResumoEnergiaHojeAsync_SemDados_RetornaIndisponivelIgualAoRelatorio()
    {
        using var ctx = new CtxSqlite();
        var analitico = new AnaliticoHistorico(ctx.Repo, ctx.Relogio, () => FusoLocal, () => null);

        var relatorioHoje = await analitico.GerarRelatorioAsync(PeriodoRelatorio.Hoje);
        var resumoHoje = await analitico.ObterResumoEnergiaHojeAsync();

        Assert.Equal(relatorioHoje.Indicadores.Single(i => i.Chave == "consumo_kwh"), resumoHoje.ConsumoKwh);
        Assert.Equal(relatorioHoje.Indicadores.Single(i => i.Chave == "custo_reais"), resumoHoje.CustoReais);
        Assert.Null(resumoHoje.ConsumoKwh.Valor);
        Assert.Equal(OrigemValor.Indisponivel, resumoHoje.ConsumoKwh.Origem);
        Assert.Null(resumoHoje.CustoReais.Valor);
        Assert.Equal(OrigemValor.Indisponivel, resumoHoje.CustoReais.Origem);
    }

    // ------------------------------------------------------------------ Regressão de contagem de consultas

    [Theory]
    [InlineData(PeriodoRelatorio.MesAtual, 1, 0, 1)]
    [InlineData(PeriodoRelatorio.Ontem, 1, 0, 1)]
    [InlineData(PeriodoRelatorio.Hoje, 1, 1, 1)]
    [InlineData(PeriodoRelatorio.Ultimos7Dias, 1, 1, 1)]
    public async Task GerarRelatorioAsync_NaoConsultaTelaLigadaEUsaContagemMinimaDeConsultas(
        PeriodoRelatorio periodo,
        int esperadoLote,
        int esperadoIndividual,
        int esperadoEventos)
    {
        using var ctx = new CtxSqlite();
        await PopularHistoricoCompletoAsync(ctx);
        var espião = new RepositorioEspiao(ctx.Repo);
        var analitico = new AnaliticoHistorico(espião, ctx.Relogio, () => FusoLocal, () => null);

        await analitico.GerarRelatorioAsync(periodo);

        Assert.Equal(esperadoLote, espião.ChamadasObterSeries);
        Assert.Equal(esperadoIndividual, espião.ChamadasObterSerie);
        Assert.Equal(esperadoEventos, espião.ChamadasObterEventos);
        Assert.Equal(esperadoLote + esperadoIndividual + esperadoEventos, espião.TotalConsultasLeitura);
        Assert.DoesNotContain(MetricaHistorico.TelaLigada, espião.MetricasConsultadas);
        Assert.Equal(8, espião.UltimaListaMetricasLote.Count);
    }

    [Fact]
    public async Task ProcessarGraficoAsync_ConsultaApenasUmaMetricaENaoChamaGerarRelatorioAsync()
    {
        using var ctx = new CtxSqlite();
        await PopularHistoricoCompletoAsync(ctx);
        var espiãoRepo = new RepositorioEspiao(ctx.Repo);
        var analiticoReal = new AnaliticoHistorico(espiãoRepo, ctx.Relogio, () => FusoLocal, () => null);
        var espiãoAnalitico = new AnaliticoEspiao(analiticoReal);
        var comandos = new ComandosHistoricoTelegram(espiãoAnalitico, ctx.Relogio, () => FusoLocal);

        var resposta = await comandos.ProcessarAsync("/grafico cpu hoje", "/grafico");

        Assert.Equal(0, espiãoAnalitico.ChamadasGerarRelatorio);
        Assert.Equal(1, espiãoAnalitico.ChamadasObterSeriePeriodo);
        Assert.Equal(1, espiãoRepo.ChamadasObterSerie);
        Assert.Equal(0, espiãoRepo.ChamadasObterSeries);
        Assert.Equal(0, espiãoRepo.ChamadasObterEventos);
        Assert.Equal([MetricaHistorico.CpuPercentual], espiãoRepo.MetricasConsultadas);
        Assert.Single(resposta.Arquivos);
        Assert.Equal(TipoMidiaTelegram.Foto, resposta.Arquivos[0].Tipo);
    }

    [Fact]
    public async Task MontadorPainelServico_CacheMissUsaNoMaximoTresConsultasDeHistoricoECacheHitUsaDuas()
    {
        using var ctx = new CtxSqlite();
        await PopularHistoricoCompletoAsync(ctx);
        var espiãoRepo = new RepositorioEspiao(ctx.Repo);
        var analiticoReal = new AnaliticoHistorico(espiãoRepo, ctx.Relogio, () => FusoLocal, () => null);
        var espiãoAnalitico = new AnaliticoEspiao(analiticoReal);
        var tela = new TelaSimulada();
        var energia = new EnergiaSimulada();
        var montador = new MontadorPainelServico(
            ctx.Relogio,
            () => CriarSnapshotCompleto(),
            espiãoRepo,
            espiãoAnalitico,
            new GerenciadorPerfisEnergia(tela, energia),
            new AgendamentosSimulados(),
            new AplicativosSimulados(ctx.Relogio),
            () => new EstadoModosEnergia(false, false, null, null, 0, false, null, null),
            tela,
            energia,
            new GerenciadorAcoesEnergia(energia, ctx.Relogio),
            nomeDispositivo: () => "NotebookTeste");

        // Cache miss: 1 ObterSeriesAsync (4 sparklines) + 1 ObterEventosRecentesPorCategoriaAsync + 1 ObterSerieAsync(PotenciaWatts) = 3 consultas.
        var painel1 = await montador.MontarAsync(CancellationToken.None);

        Assert.Equal(0, espiãoAnalitico.ChamadasGerarRelatorio);
        Assert.Equal(1, espiãoAnalitico.ChamadasObterResumoEnergiaHoje);
        Assert.Equal(1, espiãoRepo.ChamadasObterSeries);
        Assert.Equal(0, espiãoRepo.ChamadasObterEventos);
        Assert.Equal(1, espiãoRepo.ChamadasObterEventosPorCategoria);
        Assert.Equal(1, espiãoRepo.ChamadasObterSerie);
        Assert.Equal(3, espiãoRepo.TotalConsultasLeitura);
        Assert.Equal(4, espiãoRepo.UltimaListaMetricasLote.Count);
        Assert.DoesNotContain(MetricaHistorico.TelaLigada, espiãoRepo.MetricasConsultadas);

        Assert.Equal(4, painel1.SeriesUltimaHora.Count);
        var consumo = painel1.Indicadores.Single(i => i.Chave == ContratoPainel.ChaveConsumoHojeKwh);
        var custo = painel1.Indicadores.Single(i => i.Chave == ContratoPainel.ChaveCustoHoje);
        Assert.NotNull(consumo.Valor);
        Assert.Equal(OrigemValor.Estimado, consumo.Origem);
        Assert.NotNull(custo.Valor);
        Assert.Equal(OrigemValor.Estimado, custo.Origem);

        // Cache hit dentro de 60 s: relatório e séries em cache, apenas 1 consulta limitada de avisos.
        espiãoRepo.ZerarContadores();
        var painel2 = await montador.MontarAsync(CancellationToken.None);

        Assert.Equal(0, espiãoAnalitico.ChamadasGerarRelatorio);
        Assert.Equal(1, espiãoAnalitico.ChamadasObterResumoEnergiaHoje);
        Assert.Equal(0, espiãoRepo.ChamadasObterSeries);
        Assert.Equal(0, espiãoRepo.ChamadasObterEventos);
        Assert.Equal(1, espiãoRepo.ChamadasObterEventosPorCategoria);
        Assert.Equal(0, espiãoRepo.ChamadasObterSerie);
        Assert.Equal(1, espiãoRepo.TotalConsultasLeitura);
        Assert.Equal(consumo.Valor, painel2.Indicadores.Single(i => i.Chave == ContratoPainel.ChaveConsumoHojeKwh).Valor);
    }

    // ------------------------------------------------------------------ Pooling e Dispose

    [Fact]
    public async Task RepositorioSqlite_ComPoolingLigado_DisposeLiberaPoolEPermiteRemoverDiretorioTemporario()
    {
        var diretorio = Path.Combine(Path.GetTempPath(), $"notebookbot-pool-{Guid.NewGuid():N}");
        var relogio = new RelogioFalso(AgoraUtc);
        try
        {
            using (var repo = new RepositorioHistoricoSqlite(diretorio, () => FusoLocal, relogio: relogio))
            {
                await repo.RegistrarAmostrasAsync([new AmostraHistorico(AgoraUtc, MetricaHistorico.CpuPercentual, 42, OrigemValor.Medido)]);
                var series = await repo.ObterSeriesAsync([MetricaHistorico.CpuPercentual], AgoraUtc.AddMinutes(-5), AgoraUtc.AddMinutes(5));
                Assert.Equal(42, Assert.Single(series[MetricaHistorico.CpuPercentual].Pontos).Valor);
            }

            // Dispose() deve ter chamado SqliteConnection.ClearPool para este banco, permitindo apagar a pasta sem ClearAllPools().
            Directory.Delete(diretorio, recursive: true);
            Assert.False(Directory.Exists(diretorio));
        }
        finally
        {
            if (Directory.Exists(diretorio))
            {
                Directory.Delete(diretorio, recursive: true);
            }
        }
    }

    // ------------------------------------------------------------------ Apoio

    private static DateTimeOffset Local(int ano, int mes, int dia, int hora, int minuto = 0)
        => new(ano, mes, dia, hora, minuto, 0, TimeSpan.FromHours(-3));

    private static async Task PopularHistoricoCompletoAsync(CtxSqlite ctx)
    {
        // Dia 5 (Mês atual, fora dos últimos 7 dias)
        var dia5 = Local(2026, 12, 5, 11, 0);
        ctx.Relogio.DefinirUtc(dia5.AddMinutes(5));
        await ctx.Repo.RegistrarAmostrasAsync(
        [
            new AmostraHistorico(dia5, MetricaHistorico.CpuPercentual, 25, OrigemValor.Medido),
            new AmostraHistorico(dia5, MetricaHistorico.PotenciaWatts, 15, OrigemValor.Estimado),
            new AmostraHistorico(dia5, MetricaHistorico.NaTomada, 1, OrigemValor.Medido)
        ]);

        // Dia 10 (Últimos 7 dias)
        var dia10 = Local(2026, 12, 10, 14, 0);
        ctx.Relogio.DefinirUtc(dia10.AddMinutes(5));
        await ctx.Repo.RegistrarAmostrasAsync(
        [
            new AmostraHistorico(dia10, MetricaHistorico.CpuPercentual, 35, OrigemValor.Medido),
            new AmostraHistorico(dia10, MetricaHistorico.GpuPercentual, 20, OrigemValor.Estimado),
            new AmostraHistorico(dia10, MetricaHistorico.PotenciaWatts, 30, OrigemValor.Medido),
            new AmostraHistorico(dia10.AddMinutes(1), MetricaHistorico.PotenciaWatts, 30, OrigemValor.Medido)
        ]);

        // Dia 12 (Ontem)
        var dia12 = Local(2026, 12, 12, 12, 0);
        ctx.Relogio.DefinirUtc(dia12.AddMinutes(5));
        await ctx.Repo.RegistrarAmostrasAsync(
        [
            new AmostraHistorico(dia12, MetricaHistorico.CpuPercentual, 50, OrigemValor.Medido),
            new AmostraHistorico(dia12, MetricaHistorico.RamPercentual, 60, OrigemValor.Medido),
            new AmostraHistorico(dia12, MetricaHistorico.SsdUsoPercentual, 45, OrigemValor.Medido),
            new AmostraHistorico(dia12, MetricaHistorico.TemperaturaMaximaCelsius, 68, OrigemValor.Medido),
            new AmostraHistorico(dia12, MetricaHistorico.BateriaPercentual, 85, OrigemValor.Medido),
            new AmostraHistorico(dia12, MetricaHistorico.PotenciaWatts, 40, OrigemValor.Medido),
            new AmostraHistorico(dia12.AddMinutes(1), MetricaHistorico.PotenciaWatts, 40, OrigemValor.Medido),
            new AmostraHistorico(dia12, MetricaHistorico.NaTomada, 0, OrigemValor.Medido),
            new AmostraHistorico(dia12, MetricaHistorico.TelaLigada, 1, OrigemValor.Medido)
        ]);

        // Dia 13 (Hoje, incluindo última hora antes das 15:00 locais)
        ctx.Relogio.DefinirUtc(AgoraUtc);
        var hoje = Local(2026, 12, 13, 14, 30);
        await ctx.Repo.RegistrarAmostrasAsync(
        [
            new AmostraHistorico(hoje, MetricaHistorico.CpuPercentual, 70, OrigemValor.Medido),
            new AmostraHistorico(hoje.AddMinutes(1), MetricaHistorico.CpuPercentual, 80, OrigemValor.Estimado),
            new AmostraHistorico(hoje, MetricaHistorico.GpuPercentual, 40, OrigemValor.Medido),
            new AmostraHistorico(hoje, MetricaHistorico.RamPercentual, 72, OrigemValor.Medido),
            new AmostraHistorico(hoje, MetricaHistorico.SsdUsoPercentual, 46, OrigemValor.Medido),
            new AmostraHistorico(hoje, MetricaHistorico.TemperaturaMaximaCelsius, 75, OrigemValor.Medido),
            new AmostraHistorico(hoje, MetricaHistorico.BateriaPercentual, 78, OrigemValor.Medido),
            new AmostraHistorico(hoje, MetricaHistorico.PotenciaWatts, 60, OrigemValor.Medido),
            new AmostraHistorico(hoje.AddMinutes(1), MetricaHistorico.PotenciaWatts, 60, OrigemValor.Medido),
            new AmostraHistorico(hoje, MetricaHistorico.NaTomada, 1, OrigemValor.Medido),
            new AmostraHistorico(hoje.AddMinutes(1), MetricaHistorico.NaTomada, 0, OrigemValor.Medido),
            new AmostraHistorico(hoje, MetricaHistorico.TelaLigada, 1, OrigemValor.Medido)
        ]);

        await ctx.Repo.RegistrarEventoAsync(new EventoHistorico(
            hoje.AddMinutes(2),
            CatalogoHistorico.CategoriaEventoAviso,
            "Reinício",
            CatalogoAvisos.ChaveHistorico(TipoAviso.Reiniciando, "r1")));
        await ctx.Repo.RegistrarEventoAsync(new EventoHistorico(
            dia12.AddMinutes(5),
            CatalogoHistorico.CategoriaEventoAviso,
            "Desligamento",
            CatalogoAvisos.ChaveHistorico(TipoAviso.Desligando, "d1")));
    }

    private static SnapshotSistema CriarSnapshotCompleto() => new(
        AgoraUtc,
        DesempenhoSistema.Indisponivel() with
        {
            UsoCpuPercentual = ValorTelemetria<double>.Medido(55, "%"),
            UsoRamPercentual = ValorTelemetria<double>.Medido(68, "%")
        },
        BateriaSistema.Indisponivel() with
        {
            NivelPercentual = ValorTelemetria<double>.Medido(78, "%"),
            CapacidadeOriginalMwh = ValorTelemetria<double>.Medido(60000, "mWh"),
            CapacidadeAtualMwh = ValorTelemetria<double>.Medido(54000, "mWh"),
            CapacidadeRestanteMwh = ValorTelemetria<double>.Medido(42000, "mWh"),
            DesgastePercentual = ValorTelemetria<double>.Medido(10, "%"),
            Ciclos = ValorTelemetria<int>.Medido(120, ""),
            ConsumoSistemaWatts = ValorTelemetria<double>.Medido(18, "W")
        },
        TermicoSistema.Indisponivel() with
        {
            TemperaturaCpuCelsius = ValorTelemetria<double>.Medido(71, "°C")
        },
        RedeSistema.Indisponivel(),
        SamsungSistema.Indisponivel() with
        {
            ProtecaoBateriaAtiva = ValorTelemetria<bool>.Medido(true)
        },
        []);

    private sealed class CtxSqlite : IDisposable
    {
        public CtxSqlite()
        {
            Diretorio = Path.Combine(Path.GetTempPath(), $"notebookbot-batch-{Guid.NewGuid():N}");
            Relogio = new RelogioFalso(AgoraUtc);
            Repo = new RepositorioHistoricoSqlite(Diretorio, () => FusoLocal, relogio: Relogio);
        }

        public string Diretorio { get; }
        public RelogioFalso Relogio { get; }
        public RepositorioHistoricoSqlite Repo { get; }

        public void Dispose()
        {
            Repo.Dispose();
            if (Directory.Exists(Diretorio))
            {
                Directory.Delete(Diretorio, recursive: true);
            }
        }
    }

    /// <summary>Implementa ObterSeriesAsync delegando um por um a ObterSerieAsync para validar paridade exata.</summary>
    private sealed class RepositorioIndividualWrapper(IRepositorioHistorico interno) : IRepositorioHistorico
    {
        public Task RegistrarAmostrasAsync(IReadOnlyList<AmostraHistorico> amostras, CancellationToken cancellationToken = default)
            => interno.RegistrarAmostrasAsync(amostras, cancellationToken);

        public Task RegistrarEventoAsync(EventoHistorico evento, CancellationToken cancellationToken = default)
            => interno.RegistrarEventoAsync(evento, cancellationToken);

        public Task<SerieHistorico> ObterSerieAsync(MetricaHistorico metrica, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
            => interno.ObterSerieAsync(metrica, inicioUtc, fimUtc, cancellationToken);

        public async Task<IReadOnlyDictionary<MetricaHistorico, SerieHistorico>> ObterSeriesAsync(
            IReadOnlyCollection<MetricaHistorico> metricas,
            DateTimeOffset inicioUtc,
            DateTimeOffset fimUtc,
            CancellationToken cancellationToken = default)
        {
            var dict = new Dictionary<MetricaHistorico, SerieHistorico>();
            foreach (var metrica in metricas.Distinct())
            {
                dict[metrica] = await interno.ObterSerieAsync(metrica, inicioUtc, fimUtc, cancellationToken).ConfigureAwait(false);
            }

            return dict;
        }

        public Task<IReadOnlyList<EventoHistorico>> ObterEventosAsync(DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
            => interno.ObterEventosAsync(inicioUtc, fimUtc, cancellationToken);

        public Task<IReadOnlyList<EventoHistorico>> ObterEventosRecentesPorCategoriaAsync(string categoria, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, int limite, CancellationToken cancellationToken = default)
            => interno.ObterEventosRecentesPorCategoriaAsync(categoria, inicioUtc, fimUtc, limite, cancellationToken);

        public Task<IReadOnlyList<ResumoDiario>> ObterResumosDiariosAsync(DateOnly inicio, DateOnly fim, CancellationToken cancellationToken = default)
            => interno.ObterResumosDiariosAsync(inicio, fim, cancellationToken);

        public Task<IReadOnlyList<ResumoMensal>> ObterResumosMensaisAsync(int anoInicio, int mesInicio, int anoFim, int mesFim, CancellationToken cancellationToken = default)
            => interno.ObterResumosMensaisAsync(anoInicio, mesInicio, anoFim, mesFim, cancellationToken);

        public Task<ResultadoManutencaoHistorico> ConsolidarEExpurgarAsync(DateTimeOffset agoraUtc, CancellationToken cancellationToken = default)
            => interno.ConsolidarEExpurgarAsync(agoraUtc, cancellationToken);
    }

    private sealed class RepositorioEspiao(IRepositorioHistorico interno) : IRepositorioHistorico
    {
        private readonly object _trava = new();
        private readonly List<MetricaHistorico> _metricas = [];
        private MetricaHistorico[] _ultimaListaLote = [];

        public int ChamadasObterSerie { get; private set; }
        public int ChamadasObterSeries { get; private set; }
        public int ChamadasObterEventos { get; private set; }
        public int ChamadasObterEventosPorCategoria { get; private set; }
        public int TotalConsultasLeitura => ChamadasObterSerie + ChamadasObterSeries + ChamadasObterEventos + ChamadasObterEventosPorCategoria;
        public IReadOnlyList<MetricaHistorico> MetricasConsultadas { get { lock (_trava) { return [.. _metricas]; } } }
        public IReadOnlyList<MetricaHistorico> UltimaListaMetricasLote { get { lock (_trava) { return _ultimaListaLote; } } }

        public void ZerarContadores()
        {
            lock (_trava)
            {
                ChamadasObterSerie = 0;
                ChamadasObterSeries = 0;
                ChamadasObterEventos = 0;
                ChamadasObterEventosPorCategoria = 0;
                _metricas.Clear();
                _ultimaListaLote = [];
            }
        }

        public Task RegistrarAmostrasAsync(IReadOnlyList<AmostraHistorico> amostras, CancellationToken cancellationToken = default)
            => interno.RegistrarAmostrasAsync(amostras, cancellationToken);

        public Task RegistrarEventoAsync(EventoHistorico evento, CancellationToken cancellationToken = default)
            => interno.RegistrarEventoAsync(evento, cancellationToken);

        public Task<SerieHistorico> ObterSerieAsync(MetricaHistorico metrica, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
        {
            lock (_trava)
            {
                ChamadasObterSerie++;
                _metricas.Add(metrica);
            }

            return interno.ObterSerieAsync(metrica, inicioUtc, fimUtc, cancellationToken);
        }

        public Task<IReadOnlyDictionary<MetricaHistorico, SerieHistorico>> ObterSeriesAsync(
            IReadOnlyCollection<MetricaHistorico> metricas,
            DateTimeOffset inicioUtc,
            DateTimeOffset fimUtc,
            CancellationToken cancellationToken = default)
        {
            lock (_trava)
            {
                ChamadasObterSeries++;
                _metricas.AddRange(metricas);
                _ultimaListaLote = [.. metricas];
            }

            return interno.ObterSeriesAsync(metricas, inicioUtc, fimUtc, cancellationToken);
        }

        public Task<IReadOnlyList<EventoHistorico>> ObterEventosAsync(DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
        {
            lock (_trava)
            {
                ChamadasObterEventos++;
            }

            return interno.ObterEventosAsync(inicioUtc, fimUtc, cancellationToken);
        }

        public Task<IReadOnlyList<EventoHistorico>> ObterEventosRecentesPorCategoriaAsync(string categoria, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, int limite, CancellationToken cancellationToken = default)
        {
            lock (_trava)
            {
                ChamadasObterEventosPorCategoria++;
            }

            return interno.ObterEventosRecentesPorCategoriaAsync(categoria, inicioUtc, fimUtc, limite, cancellationToken);
        }

        public Task<IReadOnlyList<ResumoDiario>> ObterResumosDiariosAsync(DateOnly inicio, DateOnly fim, CancellationToken cancellationToken = default)
            => interno.ObterResumosDiariosAsync(inicio, fim, cancellationToken);

        public Task<IReadOnlyList<ResumoMensal>> ObterResumosMensaisAsync(int anoInicio, int mesInicio, int anoFim, int mesFim, CancellationToken cancellationToken = default)
            => interno.ObterResumosMensaisAsync(anoInicio, mesInicio, anoFim, mesFim, cancellationToken);

        public Task<ResultadoManutencaoHistorico> ConsolidarEExpurgarAsync(DateTimeOffset agoraUtc, CancellationToken cancellationToken = default)
            => interno.ConsolidarEExpurgarAsync(agoraUtc, cancellationToken);
    }

    private sealed class AnaliticoEspiao(IAnaliticoHistorico interno) : IAnaliticoHistorico
    {
        public int ChamadasGerarRelatorio { get; private set; }
        public int ChamadasObterSeriePeriodo { get; private set; }
        public int ChamadasObterResumoEnergiaHoje { get; private set; }

        public Task<RelatorioPeriodo> GerarRelatorioAsync(PeriodoRelatorio periodo, CancellationToken cancellationToken = default)
        {
            ChamadasGerarRelatorio++;
            return interno.GerarRelatorioAsync(periodo, cancellationToken);
        }

        public Task<SeriePeriodo> ObterSeriePeriodoAsync(PeriodoRelatorio periodo, MetricaHistorico metrica, CancellationToken cancellationToken = default)
        {
            ChamadasObterSeriePeriodo++;
            return interno.ObterSeriePeriodoAsync(periodo, metrica, cancellationToken);
        }

        public Task<ResumoEnergiaHoje> ObterResumoEnergiaHojeAsync(CancellationToken cancellationToken = default)
        {
            ChamadasObterResumoEnergiaHoje++;
            return interno.ObterResumoEnergiaHojeAsync(cancellationToken);
        }
    }

    private sealed class TelaSimulada : IControleTela
    {
        public Task<EstadoTela> ConsultarEstadoTelaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new EstadoTela(false, false, null, null, null, false, null, true));
        public Task<ResultadoOperacaoEnergia> ApagarTelaSemBloquearAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> ReacenderTelaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> BloquearSessaoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> AjustarBrilhoAsync(int percentual, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> DefinirTempoDesligamentoVideoAsync(int segundosTomada, int segundosBateria, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> DefinirInibicaoSuspensaoAsync(bool inibir, string? motivo = null, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
    }

    private sealed class EnergiaSimulada : IControleEnergia
    {
        public Task<EstadoEnergiaSistema> ConsultarEstadoEnergiaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new EstadoEnergiaSistema(null, null, EstadoTampa.Aberta, null, false, true, 80, true));
        public Task<bool> ConsultarDisponibilidadeHibernacaoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(true);
        public Task<ResultadoOperacaoEnergia> DefinirAcaoTampaAsync(TipoAlimentacao alimentacao, AcaoTampa acao, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> AplicarPlanoEnergiaAsync(PlanoEnergiaBase plano, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> SuspenderAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> HibernarAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> ReiniciarAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> DesligarAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
    }

    private sealed class AgendamentosSimulados : IFonteAgendamentosPainel
    {
        public IReadOnlyList<AgendamentoProtegido> ListarAtivos() => [];
        public string DescreverCurto(AgendamentoProtegido agendamento) => agendamento.IdCurto;
        public ResultadoAgendamentoProtegido Cancelar(string? id) => ResultadoAgendamentoProtegido.Falha("não encontrado");
    }

    private sealed class AplicativosSimulados(IRelogio relogio) : IFonteAplicativosPainel
    {
        public EstadoCatalogoAplicativos ObterEstadoAtual() => new(1, [], [], null, [], false, [], relogio.AgoraUtc);
        public Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(string? identificadorApp, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok("ok"));
        public Task<ResultadoOperacaoAplicativo> FecharAplicativoAsync(string? identificadorApp, bool forcar = false, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok("ok"));
        public Task<SnapshotProcessosSessao> ConsultarProgramasAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new SnapshotProcessosSessao([], []));
        public Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DiagnosticoAgente>>([]);
    }
}
