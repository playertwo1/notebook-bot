using System.Text;
using NotebookBot.Core;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// N7.6 (P3): gráficos PNG, PDF, CSV e comandos /grafico, /relatorio e /exportar.
/// Tudo local: analítico falso, relógio falso, transporte simulado e pasta temporária apagada no fim.
/// Nenhum dado real de máquina, rede, Telegram ou token.
/// </summary>
public sealed class N7GraficosExportacaoTests
{
    private static readonly DateTimeOffset InicioUtc = new(2026, 12, 13, 8, 0, 0, TimeSpan.Zero);
    private static readonly byte[] AssinaturaPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    // ------------------------------------------------------------------ renderização e PNG

    [Fact]
    public void RenderizadorGraficos_GeraPngValidoComPontosMedidosEEstimados()
    {
        var renderizador = new RenderizadorGraficos();
        var png = renderizador.RenderizarPng(SerieCpu(), TimeZoneInfo.Utc);

        Assert.True(png.Length > 0);
        Assert.Equal(AssinaturaPng, png.Take(AssinaturaPng.Length).ToArray());
    }

    [Fact]
    public void RenderizadorGraficos_SerieSemDados_AindaGeraPngIndicandoAusenciaDeDados()
    {
        var serie = new SerieHistorico(MetricaHistorico.TemperaturaMaximaCelsius, "Temperatura máxima", "°C",
        [
            new PontoSerie(InicioUtc, null, OrigemValor.Indisponivel),
            new PontoSerie(InicioUtc.AddMinutes(1), null, OrigemValor.Indisponivel)
        ]);

        var png = new RenderizadorGraficos().RenderizarPng(serie, TimeZoneInfo.Utc);

        Assert.Equal(AssinaturaPng, png.Take(AssinaturaPng.Length).ToArray());
    }

    [Fact]
    public void ExportadorPdf_GeraPdfValidoComIndicadoresGraficosEEventos()
    {
        var pdf = new ExportadorPdf().Exportar(RelatorioComTudo(), TimeZoneInfo.Utc, new RenderizadorGraficos());

        var inicio = Encoding.ASCII.GetString(pdf, 0, 4);
        var fim = Encoding.ASCII.GetString(pdf, Math.Max(0, pdf.Length - 64), Math.Min(64, pdf.Length));
        Assert.Equal("%PDF", inicio);
        Assert.Contains("%%EOF", fim);
        Assert.True(pdf.Length > 2000);
    }

    // ------------------------------------------------------------------ CSV

    [Fact]
    public void ExportadorCsv_TemBomSeparadorPontoEVirgulaVirgulaDecimalECabecalhoComOrigem()
    {
        var csv = new ExportadorCsv().Exportar(RelatorioComTudo(), TimeZoneInfo.Utc);

        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, csv.Take(3).ToArray());

        var texto = Encoding.UTF8.GetString(csv, 3, csv.Length - 3);
        var linhas = texto.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal("Tipo;Nome;Data e hora;Valor;Unidade;origem;Observação", linhas[0]);
        Assert.All(linhas, l => Assert.Contains(';', l));

        var indicadorConsumo = linhas.Single(l => l.StartsWith("Indicador;Consumo estimado;", StringComparison.Ordinal));
        Assert.Equal(["Indicador", "Consumo estimado", "", "1,25", "kWh", "Estimado", "Tarifa padrão"], indicadorConsumo.Split(';'));

        var pontoCpu = linhas.Single(l => l.StartsWith("Série;CPU;", StringComparison.Ordinal) && l.Contains(";35,5;", StringComparison.Ordinal));
        Assert.Contains(";Estimado;", pontoCpu, StringComparison.Ordinal);
    }

    [Fact]
    public void ExportadorCsv_IndisponivelFicaVazioEComOrigemIndisponivel_NuncaZero()
    {
        var csv = new ExportadorCsv().Exportar(RelatorioComTudo(), TimeZoneInfo.Utc);
        var linhas = Encoding.UTF8.GetString(csv, 3, csv.Length - 3).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        var temperaturaMinima = linhas.Single(l => l.StartsWith("Indicador;Temperatura mínima;", StringComparison.Ordinal)).Split(';');
        Assert.Equal("", temperaturaMinima[3]);
        Assert.Equal("Indisponível", temperaturaMinima[5]);

        var lacunaCpu = linhas.Single(l => l.StartsWith("Série;CPU;", StringComparison.Ordinal) && l.Split(';')[5] == "Indisponível").Split(';');
        Assert.Equal("", lacunaCpu[3]);

        Assert.DoesNotContain(linhas.Skip(1), l => l.Split(';')[3] == "0" && l.Split(';')[5] == "Indisponível");
    }

    [Fact]
    public void ExportadorCsv_EscapaCamposComSeparadorOuAspas()
    {
        var relatorio = new RelatorioPeriodo(
            PeriodoRelatorio.Hoje, InicioUtc, InicioUtc.AddDays(1), "Título",
            [new IndicadorHistorico("x", "Nome; com \"aspas\"", 1, "u", OrigemValor.Medido, null)],
            [],
            []);

        var csv = new ExportadorCsv().Exportar(relatorio, TimeZoneInfo.Utc);
        var linhas = Encoding.UTF8.GetString(csv, 3, csv.Length - 3)
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        Assert.Contains("Indicador;\"Nome; com \"\"aspas\"\"\";", linhas[1], StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ comandos via gateway real

    [Fact]
    public async Task Grafico_EnviaFotoPngPeloTransporteViaGateway()
    {
        using var ctx = new Ctx(RelatorioComTudo());

        await ctx.MensagemAsync("/grafico cpu hoje");

        var fotos = ctx.Transporte.ObterFotosEnviadas();
        Assert.Single(fotos);
        Assert.Equal(Ctx.Dono, fotos[0].ChatId);
        Assert.Equal(AssinaturaPng, fotos[0].Png.Take(AssinaturaPng.Length).ToArray());
        Assert.Contains("CPU", fotos[0].LegendaPtBr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Grafico_SemDadosNaoEnviaFotoEInformaAusencia()
    {
        using var ctx = new Ctx(RelatorioComTudo());

        await ctx.MensagemAsync("/grafico temperatura");

        Assert.Empty(ctx.Transporte.ObterFotosEnviadas());
        Assert.Contains(ctx.Transporte.ObterMensagensEnviadas(), m => m.TextoPtBr.Contains("Sem dados de Temperatura máxima", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Grafico_UsoInvalidoRespondeAjudaSemMidia()
    {
        using var ctx = new Ctx(RelatorioComTudo());

        await ctx.MensagemAsync("/grafico inexistente");

        Assert.Empty(ctx.Transporte.ObterFotosEnviadas());
        Assert.Contains(ctx.Transporte.ObterMensagensEnviadas(), m => m.TextoPtBr == ComandosHistoricoTelegram.UsoGrafico);
    }

    [Fact]
    public async Task Relatorio_EnviaTextoComOrigemEIndisponivelSemZeroEGraficos()
    {
        using var ctx = new Ctx(RelatorioComTudo());

        await ctx.MensagemAsync("/relatorio 7d");

        var texto = ctx.Transporte.ObterMensagensEnviadas().Last().TextoPtBr;
        Assert.Contains("Consumo estimado: 1,25 kWh [Estimado]", texto, StringComparison.Ordinal);
        Assert.Contains("Temperatura mínima: indisponível", texto, StringComparison.Ordinal);
        Assert.DoesNotContain("Temperatura mínima: 0", texto, StringComparison.Ordinal);
        Assert.Contains("Eventos no período: 1", texto, StringComparison.Ordinal);

        var fotos = ctx.Transporte.ObterFotosEnviadas();
        Assert.Equal(2, fotos.Count);
        Assert.All(fotos, f => Assert.Equal(AssinaturaPng, f.Png.Take(AssinaturaPng.Length).ToArray()));
    }

    [Fact]
    public async Task Exportar_CsvEnviaDocumentoComBomPeloTransporte()
    {
        using var ctx = new Ctx(RelatorioComTudo());

        await ctx.MensagemAsync("/exportar csv hoje");

        var documento = Assert.Single(ctx.Transporte.ObterDocumentosEnviados());
        Assert.EndsWith(".csv", documento.NomeArquivo, StringComparison.Ordinal);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, documento.Conteudo.Take(3).ToArray());
        Assert.Contains("origem", Encoding.UTF8.GetString(documento.Conteudo), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Exportar_PdfEnviaDocumentoValidoPeloTransporte()
    {
        using var ctx = new Ctx(RelatorioComTudo());

        await ctx.MensagemAsync("/exportar pdf mes");

        var documento = Assert.Single(ctx.Transporte.ObterDocumentosEnviados());
        Assert.EndsWith(".pdf", documento.NomeArquivo, StringComparison.Ordinal);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(documento.Conteudo, 0, 4));
        Assert.Contains("%%EOF", Encoding.ASCII.GetString(documento.Conteudo, documento.Conteudo.Length - 64, 64));
    }

    [Fact]
    public async Task Exportar_FormatoInvalidoNaoEnviaArquivo()
    {
        using var ctx = new Ctx(RelatorioComTudo());

        await ctx.MensagemAsync("/exportar xlsx");

        Assert.Empty(ctx.Transporte.ObterDocumentosEnviados());
        Assert.Contains(ctx.Transporte.ObterMensagensEnviadas(), m => m.TextoPtBr == ComandosHistoricoTelegram.UsoExportar);
    }

    [Fact]
    public async Task ComandosDeMidia_NaoRespondemAoTerceiroNemComandoExpirado()
    {
        using var ctx = new Ctx(RelatorioComTudo());

        await ctx.MensagemAsync("/grafico cpu", usuario: Ctx.Dono + 1);
        await ctx.MensagemAsync("/exportar csv", enviadoEmUtc: ctx.Relogio.AgoraUtc.AddSeconds(-120));

        Assert.Empty(ctx.Transporte.ObterFotosEnviadas());
        Assert.Empty(ctx.Transporte.ObterDocumentosEnviados());
    }

    [Fact]
    public async Task Ajuda_ListaOsComandosDeHistorico()
    {
        using var ctx = new Ctx(RelatorioComTudo());

        await ctx.MensagemAsync("/ajuda");

        var ajuda = ctx.Transporte.ObterMensagensEnviadas().Last().TextoPtBr;
        Assert.Contains("/grafico", ajuda, StringComparison.Ordinal);
        Assert.Contains("/relatorio", ajuda, StringComparison.Ordinal);
        Assert.Contains("/exportar", ajuda, StringComparison.Ordinal);
        Assert.DoesNotContain("/ligar", ajuda, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ dados de teste

    private static SerieHistorico SerieCpu() => new(
        MetricaHistorico.CpuPercentual, "CPU", "%",
    [
        new PontoSerie(InicioUtc, 10, OrigemValor.Medido),
        new PontoSerie(InicioUtc.AddMinutes(1), null, OrigemValor.Indisponivel),
        new PontoSerie(InicioUtc.AddMinutes(2), 35.5, OrigemValor.Estimado),
        new PontoSerie(InicioUtc.AddMinutes(3), 40, OrigemValor.Medido)
    ]);

    private static RelatorioPeriodo RelatorioComTudo() => new(
        PeriodoRelatorio.Hoje,
        InicioUtc,
        InicioUtc.AddDays(1),
        "Relatório de hoje",
        [
            new IndicadorHistorico("consumo_kwh", "Consumo estimado", 1.25, "kWh", OrigemValor.Estimado, "Tarifa padrão"),
            new IndicadorHistorico("temperatura_minima", "Temperatura mínima", null, "°C", OrigemValor.Indisponivel, "Sem sensor de temperatura")
        ],
        [SerieCpu(), SerieBateria()],
        [new EventoHistorico(InicioUtc.AddHours(1), "energia", "Carregador conectado", null)]);

    private static SerieHistorico SerieBateria() => new(
        MetricaHistorico.BateriaPercentual, "Bateria", "%",
    [
        new PontoSerie(InicioUtc, 80, OrigemValor.Medido),
        new PontoSerie(InicioUtc.AddMinutes(30), 79, OrigemValor.Medido)
    ]);

    /// <summary>Analítico falso: devolve um relatório fixo e conta as consultas.</summary>
    private sealed class AnaliticoFalso(RelatorioPeriodo relatorio) : IAnaliticoHistorico
    {
        public int Consultas { get; private set; }

        public Task<RelatorioPeriodo> GerarRelatorioAsync(PeriodoRelatorio periodo, CancellationToken cancellationToken = default)
        {
            Consultas++;
            return Task.FromResult(relatorio with { Periodo = periodo });
        }

        public Task<SeriePeriodo> ObterSeriePeriodoAsync(PeriodoRelatorio periodo, MetricaHistorico metrica, CancellationToken cancellationToken = default)
        {
            Consultas++;
            var serie = relatorio.Series.FirstOrDefault(s => s.Metrica == metrica)
                ?? new SerieHistorico(metrica, CatalogoHistorico.NomePtBr(metrica), CatalogoHistorico.Unidade(metrica), []);
            return Task.FromResult(new SeriePeriodo(periodo, relatorio.InicioUtc, relatorio.FimUtc, relatorio.TituloPtBr, serie));
        }

        public Task<ResumoEnergiaHoje> ObterResumoEnergiaHojeAsync(CancellationToken cancellationToken = default)
        {
            Consultas++;
            var consumo = relatorio.Indicadores.FirstOrDefault(i => i.Chave == "consumo_kwh")
                ?? new IndicadorHistorico("consumo_kwh", "Consumo da bateria no período", null, "kWh", OrigemValor.Indisponivel, null);
            var custo = relatorio.Indicadores.FirstOrDefault(i => i.Chave == "custo_reais")
                ?? new IndicadorHistorico("custo_reais", "Custo estimado", null, "R$", OrigemValor.Indisponivel, null);
            return Task.FromResult(new ResumoEnergiaHoje(relatorio.InicioUtc, relatorio.FimUtc, consumo, custo));
        }
    }

    /// <summary>Gateway real com dono vinculado, relógio falso, transporte simulado e pasta temporária.</summary>
    private sealed class Ctx : IDisposable
    {
        public const long Dono = 4242;
        private readonly string _diretorio;
        private readonly ICofreCredenciais _cofre = new CofreFalso();
        private readonly GerenciadorVinculoTelegram _vinculo;
        private readonly GatewayTelegram _gateway;
        private long _proximoUpdate = 7000;

        public Ctx(RelatorioPeriodo relatorio)
        {
            _diretorio = Path.Combine(Path.GetTempPath(), $"NotebookBot_N7P3_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_diretorio);
            Relogio = new RelogioFalso(InicioUtc.AddHours(3));
            Transporte = new TransporteTelegramSimulado();
            Transporte.RegistrarBot("123:token-teste", new IdentidadeBotTelegram(999, "notebook_bot_teste", "Notebook Bot Teste"));
            _vinculo = new GerenciadorVinculoTelegram(Relogio, _cofre, new RepositorioConfiguracaoSegura(_diretorio), Transporte);
            VincularDono();

            var roteador = new RoteadorComandosTelegram(
                analiticoHistorico: new AnaliticoFalso(relatorio),
                relogio: Relogio);
            _gateway = new GatewayTelegram(
                Relogio, _cofre, Transporte, _vinculo, new AvaliadorExpiracaoComandos(Relogio), roteador);
        }

        public RelogioFalso Relogio { get; }
        public TransporteTelegramSimulado Transporte { get; }

        public Task<ResultadoProcessamentoAtualizacao> MensagemAsync(
            string texto,
            long? usuario = null,
            DateTimeOffset? enviadoEmUtc = null)
        {
            var id = ++_proximoUpdate;
            var remetente = usuario ?? Dono;
            return _gateway.ProcessarAtualizacaoAsync(
                new AtualizacaoTelegram(id, TipoAtualizacaoTelegram.Mensagem, remetente, TipoChatTelegram.Privado, remetente,
                    "rafa", "Rafa", texto, null, null, enviadoEmUtc ?? Relogio.AgoraUtc));
        }

        private void VincularDono()
        {
            var desafio = _vinculo.GerarDesafioLocal();
            var (aceito, solicitacao, _) = _vinculo.ProcessarTentativaDesafioTelegram(
                new AtualizacaoTelegram(1, TipoAtualizacaoTelegram.Mensagem, Dono, TipoChatTelegram.Privado, Dono, "rafa", "Rafa",
                    $"/vincular {desafio.CodigoTemporario}", null, null, Relogio.AgoraUtc),
                desafio.CodigoTemporario);
            Assert.True(aceito && solicitacao is not null);
            var (vinculado, _, _) = _vinculo.ConfirmarVinculoLocalAsync(solicitacao!.SolicitacaoId, Dono).GetAwaiter().GetResult();
            Assert.True(vinculado);
        }

        public void Dispose()
        {
            if (Directory.Exists(_diretorio))
            {
                Directory.Delete(_diretorio, recursive: true);
            }
        }
    }

    private sealed class CofreFalso : ICofreCredenciais
    {
        public Task SalvarTokenAsync(string tokenBot, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string?> ObterTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>("123:token-teste");
        public Task<bool> PossuiTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task RemoverTokenAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
