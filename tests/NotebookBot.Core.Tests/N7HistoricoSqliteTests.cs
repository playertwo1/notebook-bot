using System.IO;
using System.Security.AccessControl;
using Microsoft.Data.Sqlite;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Telemetria;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// N7 P1: histórico SQLite, retenção, consolidação, amostragem a partir do snapshot e analítico (N7.1–N7.3, N7.5).
/// Bancos em pasta temporária apagada no fim; relógio falso; fuso fixo UTC-03:00; nenhum dado real da máquina.
/// </summary>
public sealed class N7HistoricoSqliteTests
{
    // Brasília sem horário de verão: UTC-03:00 fixo, sem depender de fuso instalado na máquina.
    private static readonly TimeZoneInfo FusoLocal = TimeZoneInfo.CreateCustomTimeZone(
        "Brasilia-fixo", TimeSpan.FromHours(-3), "Brasilia-fixo", "Brasilia-fixo");

    // 13/12/2026 15:00 locais (UTC-03:00) = 18:00 UTC.
    private static readonly DateTimeOffset AgoraUtc = new(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);

    private const MetricaHistorico Cpu = MetricaHistorico.CpuPercentual;
    private const MetricaHistorico Gpu = MetricaHistorico.GpuPercentual;
    private const MetricaHistorico Potencia = MetricaHistorico.PotenciaWatts;

    // ------------------------------------------------------------------ migração (N7.1 item 1)

    [Fact]
    public async Task MigracaoDeBancoVazio_CriaEsquemaNaVersao1_EReabreSemPerderDados()
    {
        using var ctx = new Ctx();
        await ctx.Repo.RegistrarAmostrasAsync([Amostra(AgoraUtc, Cpu, 33)]);

        Assert.Equal(RepositorioHistoricoSqlite.VersaoEsquemaAtual, LerVersaoEsquema(ctx.Diretorio));
        Assert.Equal(
            new[] { "amostras", "dias_consolidados", "eventos", "resumos_diarios", "resumos_mensais" },
            LerTabelas(ctx.Diretorio));
        Assert.Contains("fuso_id", LerColunas(ctx.Diretorio, "dias_consolidados"));
        if (OperatingSystem.IsWindows())
        {
            Assert.True(new FileInfo(ctx.Repo.CaminhoBanco).GetAccessControl().AreAccessRulesProtected);
        }

        var reaberto = new RepositorioHistoricoSqlite(ctx.Diretorio, () => FusoLocal, relogio: ctx.Relogio);

        var serie = await reaberto.ObterSerieAsync(Cpu, AgoraUtc.AddHours(-1), AgoraUtc.AddHours(1));
        Assert.Equal(33, Assert.Single(serie.Pontos).Valor);
        Assert.Equal(RepositorioHistoricoSqlite.VersaoEsquemaAtual, LerVersaoEsquema(ctx.Diretorio));
    }

    [Fact]
    public async Task Migracao_RecusaBancoCriadoPorVersaoMaisNova()
    {
        var diretorio = Path.Combine(Path.GetTempPath(), $"notebookbot-n7-versao-{Guid.NewGuid():N}");
        Directory.CreateDirectory(diretorio);
        try
        {
            using (var conexao = AbrirArquivo(diretorio))
            {
                conexao.Open();
                using var cmd = conexao.CreateCommand();
                cmd.CommandText = "PRAGMA user_version = 99;";
                cmd.ExecuteNonQuery();
            }

            var repo = new RepositorioHistoricoSqlite(diretorio, () => FusoLocal);
            await Assert.ThrowsAsync<InvalidOperationException>(() => repo.ObterSerieAsync(Cpu, AgoraUtc.AddDays(-1), AgoraUtc));
        }
        finally
        {
            ApagarPasta(diretorio);
        }
    }

    // ------------------------------------------------------------------ retenção e consolidação (N7.1 item 3, D9)

    [Fact]
    public async Task Retencao_RemoveDetalheComMais90Dias_MantemDe89Dias_ESoAposConsolidar()
    {
        using var ctx = new Ctx();
        var antigo = AgoraUtc.AddDays(-90).AddMinutes(-1);
        var recente = AgoraUtc.AddDays(-89);
        // Amostra mais de 2 dias antiga é descartada: grava com o relógio no instante das amostras e volta depois.
        ctx.Relogio.DefinirUtc(recente);
        await ctx.Repo.RegistrarAmostrasAsync([Amostra(antigo, Cpu, 10), Amostra(recente, Cpu, 20)]);
        await ctx.Repo.RegistrarEventoAsync(new EventoHistorico(antigo, CatalogoHistorico.CategoriaEventoAviso, "antigo", CatalogoAvisos.ChaveHistorico(TipoAviso.Reiniciando, "t")));
        await ctx.Repo.RegistrarEventoAsync(new EventoHistorico(recente, CatalogoHistorico.CategoriaEventoAviso, "recente", CatalogoAvisos.ChaveHistorico(TipoAviso.Reiniciando, "t")));
        ctx.Relogio.DefinirUtc(AgoraUtc);

        var resultado = await ctx.Repo.ConsolidarEExpurgarAsync(AgoraUtc);

        Assert.Equal(1, resultado.AmostrasRemovidas);
        Assert.Equal(1, resultado.EventosRemovidos);
        var serie = await ctx.Repo.ObterSerieAsync(Cpu, AgoraUtc.AddYears(-1), AgoraUtc);
        Assert.Equal(new double?[] { 20 }, serie.Pontos.Select(p => p.Valor).ToArray());
        var eventos = await ctx.Repo.ObterEventosAsync(AgoraUtc.AddYears(-1), AgoraUtc);
        Assert.Equal("recente", Assert.Single(eventos).DescricaoPtBr);
    }

    [Fact]
    public async Task Consolidacao_SoFechaDiasEncerrados_EDiaAtualFicaDeFora()
    {
        using var ctx = new Ctx();
        var hoje = Local(2026, 12, 13, 0, 30);
        await ctx.Repo.RegistrarAmostrasAsync([Amostra(hoje, Cpu, 55)]);

        await ctx.Repo.ConsolidarEExpurgarAsync(AgoraUtc);
        var diaAtual = await ctx.Repo.ObterResumosDiariosAsync(new DateOnly(2026, 12, 13), new DateOnly(2026, 12, 13));
        Assert.Empty(diaAtual);

        var amanha = AgoraUtc.AddDays(1);
        var resultado = await ctx.Repo.ConsolidarEExpurgarAsync(amanha);
        Assert.True(resultado.DiasConsolidados >= 1);
        var resumo = Assert.Single(await ctx.Repo.ObterResumosDiariosAsync(new DateOnly(2026, 12, 13), new DateOnly(2026, 12, 13)));
        Assert.Equal(55, resumo.Media);
        Assert.Equal(1, resumo.Amostras);
    }

    [Fact]
    public async Task ResumosDiariosEMensais_PermanecemIntegrosAposExpurgo()
    {
        using var ctx = new Ctx();
        var t0 = AgoraUtc.AddDays(-100);
        ctx.Relogio.DefinirUtc(t0.AddHours(2));
        await ctx.Repo.RegistrarAmostrasAsync(
        [
            Amostra(t0, Cpu, 10),
            Amostra(t0.AddHours(1), Cpu, 20),
            Amostra(t0.AddHours(2), Cpu, 30)
        ]);
        ctx.Relogio.DefinirUtc(AgoraUtc);

        var resultado = await ctx.Repo.ConsolidarEExpurgarAsync(AgoraUtc);
        Assert.Equal(3, resultado.AmostrasRemovidas);

        var serie = await ctx.Repo.ObterSerieAsync(Cpu, AgoraUtc.AddYears(-1), AgoraUtc);
        Assert.Empty(serie.Pontos);

        var dia = CatalogoHistorico.DiaLocal(t0, FusoLocal);
        var diario = Assert.Single(await ctx.Repo.ObterResumosDiariosAsync(dia, dia));
        Assert.Equal(Cpu, diario.Metrica);
        Assert.Equal(10, diario.Minimo);
        Assert.Equal(20, diario.Media);
        Assert.Equal(30, diario.Maximo);
        Assert.Equal(3, diario.Amostras);
        Assert.Equal(OrigemValor.Medido, diario.Origem);

        var mensal = Assert.Single(await ctx.Repo.ObterResumosMensaisAsync(dia.Year, dia.Month, dia.Year, dia.Month));
        Assert.Equal(Cpu, mensal.Metrica);
        Assert.Equal(10, mensal.Minimo);
        Assert.Equal(20, mensal.Media);
        Assert.Equal(30, mensal.Maximo);
        Assert.Equal(3, mensal.Amostras);
    }

    [Fact]
    public async Task Consolidacao_EIdempotente_SegundaExecucaoNaoAlteraNada()
    {
        using var ctx = new Ctx();
        ctx.Relogio.DefinirUtc(AgoraUtc.AddDays(-2));
        await ctx.Repo.RegistrarAmostrasAsync([Amostra(AgoraUtc.AddDays(-3), Cpu, 40), Amostra(AgoraUtc.AddDays(-2), Gpu, 60)]);
        ctx.Relogio.DefinirUtc(AgoraUtc);
        await ctx.Repo.ConsolidarEExpurgarAsync(AgoraUtc);

        var inicio = new DateOnly(2026, 12, 1);
        var fim = new DateOnly(2026, 12, 12);
        var diariosAntes = await ctx.Repo.ObterResumosDiariosAsync(inicio, fim);
        var mensaisAntes = await ctx.Repo.ObterResumosMensaisAsync(2026, 12, 2026, 12);

        var segunda = await ctx.Repo.ConsolidarEExpurgarAsync(AgoraUtc);

        Assert.Equal(new ResultadoManutencaoHistorico(0, 0, 0), segunda);
        Assert.Equal(diariosAntes, await ctx.Repo.ObterResumosDiariosAsync(inicio, fim));
        Assert.Equal(mensaisAntes, await ctx.Repo.ObterResumosMensaisAsync(2026, 12, 2026, 12));
    }

    // ------------------------------------------------------------------ origens (D8, N7.1 item 4 e 8)

    [Fact]
    public async Task OrigemMedidoEstimadoIndisponivel_SaoPreservadasEValorSemDadoNaoViraZero()
    {
        using var ctx = new Ctx();
        var dia = Local(2026, 12, 10, 10);
        ctx.Relogio.DefinirUtc(dia.AddMinutes(1));
        await ctx.Repo.RegistrarAmostrasAsync(
        [
            Amostra(dia, Cpu, 10, OrigemValor.Medido),
            Amostra(dia.AddMinutes(1), Cpu, 20, OrigemValor.Estimado),
            Amostra(dia, Gpu, 80, OrigemValor.Estimado),
            Amostra(dia, MetricaHistorico.RamPercentual, null, OrigemValor.Medido),
            Amostra(dia.AddMinutes(1), MetricaHistorico.RamPercentual, null, OrigemValor.Medido)
        ]);
        ctx.Relogio.DefinirUtc(AgoraUtc);

        var serieCpu = await ctx.Repo.ObterSerieAsync(Cpu, dia.AddDays(-1), dia.AddDays(1));
        Assert.Equal(new[] { OrigemValor.Medido, OrigemValor.Estimado }, serieCpu.Pontos.Select(p => p.Origem).ToArray());
        var serieGpu = await ctx.Repo.ObterSerieAsync(Gpu, dia.AddDays(-1), dia.AddDays(1));
        Assert.Equal(OrigemValor.Estimado, Assert.Single(serieGpu.Pontos).Origem);
        var serieRam = await ctx.Repo.ObterSerieAsync(MetricaHistorico.RamPercentual, dia.AddDays(-1), dia.AddDays(1));
        Assert.All(serieRam.Pontos, p =>
        {
            Assert.Null(p.Valor);
            Assert.Equal(OrigemValor.Indisponivel, p.Origem);
        });

        await ctx.Repo.ConsolidarEExpurgarAsync(AgoraUtc);
        var diaLocal = CatalogoHistorico.DiaLocal(dia, FusoLocal);
        var resumos = await ctx.Repo.ObterResumosDiariosAsync(diaLocal, diaLocal);

        var resumoCpu = resumos.Single(r => r.Metrica == Cpu);
        Assert.Equal(15, resumoCpu.Media);
        Assert.Equal(OrigemValor.Estimado, resumoCpu.Origem); // pior origem entre as amostras com valor

        var resumoRam = resumos.Single(r => r.Metrica == MetricaHistorico.RamPercentual);
        Assert.Null(resumoRam.Media);
        Assert.Null(resumoRam.Minimo);
        Assert.Equal(0, resumoRam.Amostras);
        Assert.Equal(OrigemValor.Indisponivel, resumoRam.Origem);
    }

    [Fact]
    public void MapeadorSnapshot_PreservaOrigemDeCadaLeitura_EIndisponivelNaoViraZero()
    {
        var snapshot = new SnapshotSistema(
            AgoraUtc,
            DesempenhoSistema.Indisponivel() with
            {
                UsoCpuPercentual = ValorTelemetria<double>.Medido(42, "%"),
                UsoGpuPercentual = ValorTelemetria<double>.Estimado(30, "%")
            },
            BateriaSistema.Indisponivel() with
            {
                NivelPercentual = ValorTelemetria<double>.Medido(80, "%"),
                ConsumoSistemaWatts = ValorTelemetria<double>.Estimado(12, "W"),
                CarregadorConectado = ValorTelemetria<bool>.Medido(true)
            },
            TermicoSistema.Indisponivel() with
            {
                TemperaturaCpuCelsius = ValorTelemetria<double>.Medido(70, "°C"),
                TemperaturaGpuCelsius = ValorTelemetria<double>.Estimado(80, "°C")
            },
            RedeSistema.Indisponivel(),
            SamsungSistema.Indisponivel(),
            []);

        var amostras = MapeadorSnapshotHistorico.ParaAmostras(snapshot);

        Assert.Equal(9, amostras.Count);
        Assert.Equal((42d, OrigemValor.Medido), Obter(amostras, Cpu));
        Assert.Equal((30d, OrigemValor.Estimado), Obter(amostras, Gpu));
        Assert.Equal((null, OrigemValor.Indisponivel), Obter(amostras, MetricaHistorico.RamPercentual));
        Assert.Equal((null, OrigemValor.Indisponivel), Obter(amostras, MetricaHistorico.SsdUsoPercentual));
        Assert.Equal((80d, OrigemValor.Estimado), Obter(amostras, MetricaHistorico.TemperaturaMaximaCelsius));
        Assert.Equal((80d, OrigemValor.Medido), Obter(amostras, MetricaHistorico.BateriaPercentual));
        Assert.Equal((12d, OrigemValor.Estimado), Obter(amostras, Potencia));
        Assert.Equal((1d, OrigemValor.Medido), Obter(amostras, MetricaHistorico.NaTomada));
        Assert.Equal((null, OrigemValor.Indisponivel), Obter(amostras, MetricaHistorico.TelaLigada));
    }

    // ------------------------------------------------------------------ analítico (N7.5, D8)

    [Fact]
    public async Task Analitico_CustoComTarifaPadrao_EEstimadoComKwhIntegrado()
    {
        using var ctx = new Ctx();
        var inicio = Local(2026, 12, 13, 10);
        await ctx.Repo.RegistrarAmostrasAsync(
            Enumerable.Range(0, 60).Select(i => Amostra(inicio.AddMinutes(i), Potencia, 1000)).ToArray());

        var relatorio = await ctx.Analitico.GerarRelatorioAsync(PeriodoRelatorio.Hoje);

        var kwh = Indicador(relatorio, "consumo_kwh");
        Assert.Equal(1.0, kwh.Valor!.Value, 6);
        Assert.Equal(OrigemValor.Estimado, kwh.Origem);

        var custo = Indicador(relatorio, "custo_reais");
        Assert.Equal(0.80, custo.Valor!.Value, 6);
        Assert.Equal(OrigemValor.Estimado, custo.Origem);
    }

    [Fact]
    public async Task Relatorios_HojeOntemESeteDias_UsamRelogioFalsoEJanelasLocais()
    {
        using var ctx = new Ctx();
        await ctx.Repo.RegistrarAmostrasAsync(
        [
            Amostra(Local(2026, 12, 12, 12), Cpu, 50),
            Amostra(Local(2026, 12, 13, 10), Cpu, 70)
        ]);

        var hoje = await ctx.Analitico.GerarRelatorioAsync(PeriodoRelatorio.Hoje);
        Assert.Equal(70, Indicador(hoje, "cpu_media").Valor);
        Assert.Equal(OrigemValor.Medido, Indicador(hoje, "cpu_media").Origem);

        var ontem = await ctx.Analitico.GerarRelatorioAsync(PeriodoRelatorio.Ontem);
        Assert.Equal(50, Indicador(ontem, "cpu_media").Valor);
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 3, 0, 0, TimeSpan.Zero), ontem.InicioUtc);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 3, 0, 0, TimeSpan.Zero), ontem.FimUtc);

        var semana = await ctx.Analitico.GerarRelatorioAsync(PeriodoRelatorio.Ultimos7Dias);
        Assert.Equal(60, Indicador(semana, "cpu_media").Valor);
        Assert.Equal(6, semana.Series.Count);

        ctx.Relogio.Avancar(TimeSpan.FromDays(1));
        var ontemAposVirarDia = await ctx.Analitico.GerarRelatorioAsync(PeriodoRelatorio.Ontem);
        Assert.Equal(70, Indicador(ontemAposVirarDia, "cpu_media").Valor);
    }

    [Fact]
    public async Task Analitico_SemDado_RetornaIndisponivelComObservacaoNuncaZero()
    {
        using var ctx = new Ctx();

        var mes = await ctx.Analitico.GerarRelatorioAsync(PeriodoRelatorio.MesAtual);

        var kwh = Indicador(mes, "consumo_kwh");
        Assert.Null(kwh.Valor);
        Assert.Equal(OrigemValor.Indisponivel, kwh.Origem);
        Assert.False(string.IsNullOrWhiteSpace(kwh.ObservacaoPtBr));

        var reinicios = Indicador(mes, "reinicializacoes");
        Assert.Null(reinicios.Valor);
        Assert.Equal(OrigemValor.Indisponivel, reinicios.Origem);

        var autonomia = Indicador(mes, "autonomia_horas");
        Assert.Null(autonomia.Valor);
        Assert.Equal(OrigemValor.Indisponivel, autonomia.Origem);
    }

    [Fact]
    public async Task Analitico_ContagemDeReinicios_VemDeEventosDeAviso()
    {
        using var ctx = new Ctx();
        await ctx.Repo.RegistrarAmostrasAsync([Amostra(Local(2026, 12, 13, 9), Cpu, 10)]);
        await ctx.Repo.RegistrarEventoAsync(new EventoHistorico(Local(2026, 12, 13, 9, 5), CatalogoHistorico.CategoriaEventoAviso, "Reinício", CatalogoAvisos.ChaveHistorico(TipoAviso.Reiniciando, "reinicio")));
        await ctx.Repo.RegistrarEventoAsync(new EventoHistorico(Local(2026, 12, 13, 9, 10), CatalogoHistorico.CategoriaEventoAviso, "Desligou", CatalogoAvisos.ChaveHistorico(TipoAviso.Desligando, "desligar")));

        var hoje = await ctx.Analitico.GerarRelatorioAsync(PeriodoRelatorio.Hoje);

        Assert.Equal(1, Indicador(hoje, "reinicializacoes").Valor);
        Assert.Equal(OrigemValor.Medido, Indicador(hoje, "reinicializacoes").Origem);
        Assert.Equal(1, Indicador(hoje, "desligamentos").Valor);
        Assert.Equal(0, Indicador(hoje, "falhas").Valor);
        Assert.Equal(OrigemValor.Estimado, Indicador(hoje, "falhas").Origem);
    }

    // ------------------------------------------------------------------ apoio

    private static AmostraHistorico Amostra(DateTimeOffset instante, MetricaHistorico metrica, double? valor, OrigemValor origem = OrigemValor.Medido)
        => new(instante, metrica, valor, origem);

    private static DateTimeOffset Local(int ano, int mes, int dia, int hora, int minuto = 0)
        => new(ano, mes, dia, hora, minuto, 0, TimeSpan.FromHours(-3));

    private static IndicadorHistorico Indicador(RelatorioPeriodo relatorio, string chave)
        => relatorio.Indicadores.Single(i => i.Chave == chave);

    private static (double? Valor, OrigemValor Origem) Obter(IReadOnlyList<AmostraHistorico> amostras, MetricaHistorico metrica)
    {
        var amostra = amostras.Single(a => a.Metrica == metrica);
        return (amostra.Valor, amostra.Origem);
    }

    private static SqliteConnection AbrirArquivo(string diretorio) => new(new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(diretorio, RepositorioHistoricoSqlite.NomeArquivoPadrao),
        Pooling = false
    }.ToString());

    private static int LerVersaoEsquema(string diretorio)
    {
        using var conexao = AbrirArquivo(diretorio);
        conexao.Open();
        using var cmd = conexao.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string[] LerColunas(string diretorio, string tabela)
    {
        using var conexao = AbrirArquivo(diretorio);
        conexao.Open();
        using var cmd = conexao.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({tabela});";
        using var leitor = cmd.ExecuteReader();
        var nomes = new List<string>();
        while (leitor.Read())
        {
            nomes.Add(leitor.GetString(1));
        }

        return nomes.ToArray();
    }

    private static string[] LerTabelas(string diretorio)
    {
        using var conexao = AbrirArquivo(diretorio);
        conexao.Open();
        using var cmd = conexao.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
        using var leitor = cmd.ExecuteReader();
        var nomes = new List<string>();
        while (leitor.Read())
        {
            nomes.Add(leitor.GetString(0));
        }

        return nomes.ToArray();
    }

    private static void ApagarPasta(string diretorio)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(diretorio))
        {
            Directory.Delete(diretorio, recursive: true);
        }
    }

    private sealed class Ctx : IDisposable
    {
        public Ctx()
        {
            Diretorio = Path.Combine(Path.GetTempPath(), $"notebookbot-n7-{Guid.NewGuid():N}");
            Relogio = new RelogioFalso(AgoraUtc);
            Repo = new RepositorioHistoricoSqlite(Diretorio, () => FusoLocal, relogio: Relogio);
            Analitico = new AnaliticoHistorico(Repo, Relogio, () => FusoLocal, () => null);
        }

        public string Diretorio { get; }
        public RelogioFalso Relogio { get; }
        public RepositorioHistoricoSqlite Repo { get; }
        public AnaliticoHistorico Analitico { get; }

        public void Dispose() => ApagarPasta(Diretorio);
    }
}
