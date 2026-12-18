using System.Data;
using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NotebookBot.Core;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;
using NotebookBot.Core.Telemetria;
using NotebookBot.Service;
using NotebookBot.Service.Historico;
using PdfSharp.Fonts;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// Correções da auditoria CP7 (P1 a P3 do histórico): cada teste falharia sem a correção correspondente.
/// Tudo local: SQLite em pasta temporária, relógio falso, fuso fixo UTC-03:00, transporte simulado ou HttpMessageHandler falso.
/// Nenhum dado real da máquina, rede, Telegram ou token.
/// </summary>
public sealed class N7CorrecoesAuditoriaTests
{
    // Brasília sem horário de verão: UTC-03:00 fixo, sem depender do fuso instalado na máquina.
    private static readonly TimeZoneInfo FusoLocal = TimeZoneInfo.CreateCustomTimeZone(
        "Brasilia-fixo", TimeSpan.FromHours(-3), "Brasilia-fixo", "Brasilia-fixo");

    // 13/12/2026 15:00 locais (UTC-03:00) = 18:00 UTC.
    private static readonly DateTimeOffset AgoraUtc = new(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);

    private const MetricaHistorico Cpu = MetricaHistorico.CpuPercentual;
    private const MetricaHistorico Potencia = MetricaHistorico.PotenciaWatts;

    // ------------------------------------------------------------------ item 1: resumo permanente

    [Fact]
    public async Task AmostraTardia_DiaConsolidadoEExpurgado_NaoAlteraResumoDiarioNemMensal()
    {
        using var ctx = new CtxHistorico();
        var t0 = Local(2026, 9, 4, 10);
        await ctx.InserirNoInstanteAsync(t0.AddHours(1), Amostra(t0, Cpu, 10), Amostra(t0.AddHours(1), Cpu, 20));
        await ctx.Repo.ConsolidarEExpurgarAsync(AgoraUtc);

        var dia = CatalogoHistorico.DiaLocal(t0, FusoLocal);
        // Dia antigo já foi expurgado (fora da retenção de 90 dias): nada de detalhe sobra.
        Assert.Empty((await ctx.Repo.ObterSerieAsync(Cpu, t0.AddDays(-1), t0.AddDays(2))).Pontos);
        var diarioAntes = await ctx.Repo.ObterResumosDiariosAsync(dia, dia);
        var mensalAntes = await ctx.Repo.ObterResumosMensaisAsync(dia.Year, dia.Month, dia.Year, dia.Month);

        await ctx.InserirNoInstanteAsync(t0.AddHours(1), Amostra(t0.AddMinutes(30), Cpu, 1000));
        var segunda = await ctx.Repo.ConsolidarEExpurgarAsync(AgoraUtc);

        Assert.Equal(new ResultadoManutencaoHistorico(0, 0, 0), segunda);
        Assert.Equal(diarioAntes, await ctx.Repo.ObterResumosDiariosAsync(dia, dia));
        Assert.Equal(mensalAntes, await ctx.Repo.ObterResumosMensaisAsync(dia.Year, dia.Month, dia.Year, dia.Month));
        Assert.Equal(1, ctx.Repo.DescartadasDiaConsolidado);
        Assert.Empty((await ctx.Repo.ObterSerieAsync(Cpu, t0.AddDays(-1), t0.AddDays(2))).Pontos);
    }

    [Fact]
    public async Task AmostraTardia_DiaConsolidadoAindaNaoExpurgado_NaoAlteraResumo()
    {
        using var ctx = new CtxHistorico();
        var t = Local(2026, 12, 10, 10);
        await ctx.InserirNoInstanteAsync(t.AddHours(1), Amostra(t, Cpu, 10), Amostra(t.AddHours(1), Cpu, 20));
        await ctx.Repo.ConsolidarEExpurgarAsync(AgoraUtc);

        var dia = CatalogoHistorico.DiaLocal(t, FusoLocal);
        var diarioAntes = await ctx.Repo.ObterResumosDiariosAsync(dia, dia);
        var mensalAntes = await ctx.Repo.ObterResumosMensaisAsync(dia.Year, dia.Month, dia.Year, dia.Month);
        Assert.Equal(2, Assert.Single(diarioAntes).Amostras);

        await ctx.InserirNoInstanteAsync(t.AddHours(1), Amostra(t.AddMinutes(30), Cpu, 1000));
        await ctx.Repo.ConsolidarEExpurgarAsync(AgoraUtc);

        Assert.Equal(diarioAntes, await ctx.Repo.ObterResumosDiariosAsync(dia, dia));
        Assert.Equal(mensalAntes, await ctx.Repo.ObterResumosMensaisAsync(dia.Year, dia.Month, dia.Year, dia.Month));
        Assert.Equal(1, ctx.Repo.DescartadasDiaConsolidado);
        // Ainda dentro da retenção: os detalhes continuam lá, sem a amostra tardia.
        Assert.Equal(new double?[] { 10, 20 }, (await ctx.Repo.ObterSerieAsync(Cpu, t.AddDays(-1), t.AddDays(2))).Pontos.Select(p => p.Valor).ToArray());
    }

    [Fact]
    public async Task EventoTardio_DiaConsolidado_EDescartadoEContado()
    {
        using var ctx = new CtxHistorico();
        var t = Local(2026, 12, 10, 10);
        await ctx.Repo.RegistrarEventoAsync(new EventoHistorico(t, CatalogoHistorico.CategoriaEventoAviso, "antes", CatalogoAvisos.ChaveHistorico(TipoAviso.Reiniciando, "a")));
        await ctx.Repo.ConsolidarEExpurgarAsync(AgoraUtc);

        await ctx.Repo.RegistrarEventoAsync(new EventoHistorico(t.AddMinutes(5), CatalogoHistorico.CategoriaEventoAviso, "tarde", CatalogoAvisos.ChaveHistorico(TipoAviso.Reiniciando, "b")));

        Assert.Equal(1, ctx.Repo.DescartadasDiaConsolidado);
        var eventos = await ctx.Repo.ObterEventosAsync(t.AddDays(-1), t.AddDays(1));
        Assert.Equal("antes", Assert.Single(eventos).DescricaoPtBr);
    }

    // ------------------------------------------------------------------ item 2: instante validado

    [Fact]
    public async Task AmostraComInstanteForaDaJanela_ESDescartadaEContadaComLog()
    {
        var logs = new List<string>();
        using var ctx = new CtxHistorico(registrarAviso: logs.Add);

        var noFuturo = AgoraUtc.AddMinutes(10);
        var muitoAntiga = AgoraUtc.AddDays(-3);
        var dentroDaTolerancia = AgoraUtc.AddMinutes(4);
        var ontem = AgoraUtc.AddDays(-1);
        await ctx.Repo.RegistrarAmostrasAsync([Amostra(noFuturo, Cpu, 1), Amostra(muitoAntiga, Cpu, 2), Amostra(dentroDaTolerancia, Cpu, 3), Amostra(ontem, Cpu, 4)]);

        Assert.Equal(2, ctx.Repo.DescartadasInstanteInvalido);
        Assert.Contains(logs, l => l.Contains("fora da janela", StringComparison.Ordinal));
        var serie = await ctx.Repo.ObterSerieAsync(Cpu, AgoraUtc.AddDays(-5), AgoraUtc.AddHours(1));
        Assert.Equal(new double?[] { 4, 3 }, serie.Pontos.Select(p => p.Valor).ToArray());
    }

    // ------------------------------------------------------------------ item 3: fuso gravado e meia-noite inexistente

    [Fact]
    public void InicioDoDia_MeiaNoiteInexistente_UsaPrimeiroInstanteValido()
    {
        var fuso = FusoComHorarioDeVeraoNaMeiaNoite();
        Assert.True(fuso.IsInvalidTime(new DateTime(2026, 10, 18, 0, 0, 0)));

        var inicio = CatalogoHistorico.InicioDoDiaUtc(new DateOnly(2026, 10, 18), fuso);

        // 01:00 local já em horário de verão (UTC-02:00) = 03:00 UTC.
        Assert.Equal(new DateTimeOffset(2026, 10, 18, 3, 0, 0, TimeSpan.Zero), inicio);
    }

    [Fact]
    public async Task Consolidacao_ComMeiaNoiteInexistente_NaoLancaEGravaIdDoFuso()
    {
        var fuso = FusoComHorarioDeVeraoNaMeiaNoite();
        using var ctx = new CtxHistorico(fusoOverride: fuso, relogioInicial: new DateTimeOffset(2026, 10, 18, 12, 0, 0, TimeSpan.Zero));
        await ctx.Repo.RegistrarAmostrasAsync([Amostra(new DateTimeOffset(2026, 10, 18, 3, 30, 0, TimeSpan.Zero), Cpu, 42)]);

        var resultado = await ctx.Repo.ConsolidarEExpurgarAsync(new DateTimeOffset(2026, 10, 20, 12, 0, 0, TimeSpan.Zero));

        Assert.True(resultado.DiasConsolidados >= 1);
        var resumo = Assert.Single(await ctx.Repo.ObterResumosDiariosAsync(new DateOnly(2026, 10, 18), new DateOnly(2026, 10, 18)));
        Assert.Equal(42, resumo.Media);
        Assert.Equal(fuso.Id, LerFusoConsolidado(ctx.Diretorio, "2026-10-18"));
    }

    // ------------------------------------------------------------------ item 5: contrato de eventos e origem honesta

    [Fact]
    public void ParserDeChaveDeAviso_AceitaSoAsChavesDosVinteESeisAvisos()
    {
        Assert.True(CatalogoAvisos.TentarObterTipo("D4-03|boot-1", out var reinicio));
        Assert.Equal(TipoAviso.Reiniciando, reinicio);

        Assert.True(CatalogoAvisos.TentarObterTipo(CatalogoAvisos.ChaveHistorico(TipoAviso.DesligamentoInesperadoOuTravamento, "x"), out var falha));
        Assert.Equal(TipoAviso.DesligamentoInesperadoOuTravamento, falha);

        Assert.False(CatalogoAvisos.TentarObterTipo("D4-99|x", out _));
        Assert.False(CatalogoAvisos.TentarObterTipo("D4-3|x", out _));
        Assert.False(CatalogoAvisos.TentarObterTipo("Reiniciando", out _));
        Assert.False(CatalogoAvisos.TentarObterTipo("", out _));
        Assert.False(CatalogoAvisos.TentarObterTipo(null, out _));
    }

    [Fact]
    public async Task CentralAvisosReal_ReiniciandoAparecePeloAnaliticoReal_ComOrigemMedida()
    {
        using var ctx = new CtxHistorico();
        await ctx.Repo.RegistrarAmostrasAsync([Amostra(AgoraUtc.AddHours(-1), Cpu, 30)]);
        var estado = new RepositorioEstadoAvisos(ctx.Diretorio, ctx.Relogio);
        var central = new CentralAvisos(ctx.Relogio, estado, new DestinoFixoAvisos(), new TransporteTelegramSimulado(), ctx.Repo);

        var resultado = await central.EmitirAsync(
            new AvisoSolicitado(TipoAviso.Reiniciando, "boot-1", "Reinício detectado.", SeveridadeAviso.Informativo, AgoraUtc.AddMinutes(-30)));

        Assert.Equal(StatusEmissaoAviso.Enviado, resultado.Status);
        var hoje = await ctx.Analitico.GerarRelatorioAsync(PeriodoRelatorio.Hoje);
        var reinicios = Indicador(hoje, "reinicializacoes");
        Assert.Equal(1, reinicios.Valor);
        Assert.Equal(OrigemValor.Medido, reinicios.Origem);
    }

    [Fact]
    public async Task SemAmostrasNoPeriodo_ContagensSaoIndisponiveisMesmoComEventos()
    {
        using var ctx = new CtxHistorico();
        await ctx.Repo.RegistrarEventoAsync(new EventoHistorico(AgoraUtc.AddHours(-1), CatalogoHistorico.CategoriaEventoAviso, "boot",
            CatalogoAvisos.ChaveHistorico(TipoAviso.Reiniciando, "b")));

        var hoje = await ctx.Analitico.GerarRelatorioAsync(PeriodoRelatorio.Hoje);

        foreach (var chave in new[] { "reinicializacoes", "desligamentos", "falhas" })
        {
            var indicador = Indicador(hoje, chave);
            Assert.Null(indicador.Valor);
            Assert.Equal(OrigemValor.Indisponivel, indicador.Origem);
        }
    }

    [Fact]
    public async Task FalhaInferidaNoRetorno_ETratadaComoEstimado()
    {
        using var ctx = new CtxHistorico();
        await ctx.Repo.RegistrarAmostrasAsync([Amostra(AgoraUtc.AddHours(-1), Cpu, 30)]);
        await ctx.Repo.RegistrarEventoAsync(new EventoHistorico(AgoraUtc.AddMinutes(-20), CatalogoHistorico.CategoriaEventoAviso, "travou",
            CatalogoAvisos.ChaveHistorico(TipoAviso.DesligamentoInesperadoOuTravamento, "t")));

        var hoje = await ctx.Analitico.GerarRelatorioAsync(PeriodoRelatorio.Hoje);

        Assert.Equal(1, Indicador(hoje, "falhas").Valor);
        Assert.Equal(OrigemValor.Estimado, Indicador(hoje, "falhas").Origem);
    }

    // ------------------------------------------------------------------ item 6: comparações justas

    [Fact]
    public async Task ComparacaoHoje_UsaOntemSoAteOMesmoHorarioLocal()
    {
        using var ctx = new CtxHistorico();
        // Ontem às 14:00–14:59 (antes de 15:00 locais) conta; às 16:00–16:59 (depois) não.
        var dentro = Enumerable.Range(0, 60).Select(i => Amostra(Local(2026, 12, 12, 14, i), Potencia, 1000));
        var depois = Enumerable.Range(0, 60).Select(i => Amostra(Local(2026, 12, 12, 16, i), Potencia, 1000));
        await ctx.InserirNoInstanteAsync(Local(2026, 12, 12, 17), [.. dentro, .. depois]);

        var hoje = await ctx.Analitico.GerarRelatorioAsync(PeriodoRelatorio.Hoje);

        var ontem = Indicador(hoje, "consumo_kwh_ontem_mesmo_horario");
        Assert.Equal(1.0, ontem.Valor!.Value, 6);
        Assert.Equal(OrigemValor.Estimado, ontem.Origem);
        Assert.DoesNotContain(hoje.Indicadores, i => i.Chave == "consumo_kwh_ontem");
    }

    [Fact]
    public async Task MediaDiaria7Dias_E_DeDiasCompletosAnterioresASHoje()
    {
        using var ctx = new CtxHistorico();
        // Dois dias completos com 1 kWh cada; hoje (parcial, 2 kWh) não entra na média.
        await ctx.InserirNoInstanteAsync(Local(2026, 12, 6, 15), Enumerable.Range(0, 60).Select(i => Amostra(Local(2026, 12, 6, 14, i), Potencia, 1000)).ToArray());
        await ctx.InserirNoInstanteAsync(Local(2026, 12, 12, 15), Enumerable.Range(0, 60).Select(i => Amostra(Local(2026, 12, 12, 14, i), Potencia, 1000)).ToArray());
        await ctx.Repo.RegistrarAmostrasAsync(Enumerable.Range(0, 60).Select(i => Amostra(Local(2026, 12, 13, 10, i), Potencia, 2000)).ToArray());

        var semana = await ctx.Analitico.GerarRelatorioAsync(PeriodoRelatorio.Ultimos7Dias);

        var media = Indicador(semana, "media_diaria_kwh_7dias");
        Assert.Equal(1.0, media.Valor!.Value, 6);
        Assert.Contains("completos", media.NomePtBr, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ item 7: limites no Telegram

    [Fact]
    public void Reducao_LimitaA1500PontosEMantemLacunasComoLacunas()
    {
        var inicio = Local(2026, 12, 13, 0);
        var pontos = Enumerable.Range(0, 3000)
            .Select(i => i is >= 1000 and < 2000
                ? new PontoSerie(inicio.AddMinutes(i), null, OrigemValor.Indisponivel)
                : new PontoSerie(inicio.AddMinutes(i), 5, OrigemValor.Medido))
            .ToArray();
        var serie = new SerieHistorico(Cpu, "CPU", "%", pontos);

        var reduzida = ComandosHistoricoTelegram.ReduzirSerie(serie);

        Assert.Equal(ComandosHistoricoTelegram.MaximoPontosSerie, reduzida.Pontos.Count);
        Assert.Equal(500, reduzida.Pontos.Count(p => p.Valor is null && p.Origem == OrigemValor.Indisponivel));
        Assert.All(reduzida.Pontos.Where(p => p.Valor is not null), p => Assert.Equal(5, p.Valor));
    }

    [Fact]
    public async Task Geracao_EstourandoOLimite_RespondeMensagemClaraSemArquivo()
    {
        var lento = new AnaliticoLento();
        var comandos = new ComandosHistoricoTelegram(lento, new RelogioFalso(AgoraUtc), () => FusoLocal, TimeSpan.FromMilliseconds(50));

        var resposta = await comandos.ProcessarAsync("/relatorio", "/relatorio");

        Assert.Equal(ComandosHistoricoTelegram.MensagemTempoEsgotado, resposta.TextoPtBr);
        Assert.Empty(resposta.Arquivos);
    }

    [Fact]
    public void QuebraDeTexto_CadaParteTemAteQuatroMilCaracteresSemCortarLinha()
    {
        var linhas = Enumerable.Range(0, 5).Select(i => new string((char)('a' + i), 1500)).ToArray();
        var texto = string.Join('\n', linhas);

        var partes = QuebraTextoTelegram.Dividir(texto);

        Assert.All(partes, p => Assert.True(p.Length <= 4000));
        Assert.Equal(3, partes.Count);
        Assert.Equal(texto, string.Join('\n', partes));
        Assert.All(partes, p => Assert.All(p.Split('\n'), l => Assert.True(l.Length == 1500)));
    }

    [Fact]
    public void QuebraDeTexto_LinhaMaiorQueOLimite_EPartidaEmPedacos()
    {
        var partes = QuebraTextoTelegram.Dividir(new string('x', 9000));

        Assert.Equal(3, partes.Count);
        Assert.All(partes, p => Assert.True(p.Length <= 4000));
    }

    [Fact]
    public void LimiteDeMidia_FotoAcimaDe10MbENaoEnviada_DocumentoAte50MbEhEnviado()
    {
        var fotoGrande = new ArquivoMidiaTelegram(TipoMidiaTelegram.Foto, new byte[10L * 1024 * 1024 + 1], "g.png", "l");
        var fotoNoLimite = new ArquivoMidiaTelegram(TipoMidiaTelegram.Foto, new byte[10L * 1024 * 1024], "g.png", "l");
        var docGrande = new ArquivoMidiaTelegram(TipoMidiaTelegram.Documento, new byte[50L * 1024 * 1024 + 1], "r.csv", "l");

        Assert.False(GatewayTelegram.ArquivoDentroDoLimite(fotoGrande));
        Assert.True(GatewayTelegram.ArquivoDentroDoLimite(fotoNoLimite));
        Assert.False(GatewayTelegram.ArquivoDentroDoLimite(docGrande));
    }

    [Fact]
    public async Task EnvioParcial_FalhaDeUmaFoto_DonoRecebeOQueFoiEOQueNaoFoi()
    {
        using var ctx = new CtxGateway(AnaliticoComSerieCpu(), new RelogioFalso(AgoraUtc), envolverTransporte: t => new TransporteFalhaFoto(t));

        var resultado = await ctx.MensagemAsync("/relatorio hoje");

        Assert.NotNull(resultado.RespostaEnviadaPtBr);
        Assert.Contains("Envio parcial", resultado.RespostaEnviadaPtBr, StringComparison.Ordinal);
        Assert.Contains("Não enviado", resultado.RespostaEnviadaPtBr, StringComparison.Ordinal);
        Assert.Contains(ctx.Transporte.ObterMensagensEnviadas(), m => m.TextoPtBr.Contains("Envio parcial", StringComparison.Ordinal));
        Assert.Empty(ctx.Transporte.ObterFotosEnviadas());
    }

    [Fact]
    public async Task TokenAusente_NaoFingeSucessoNoEnvioDaMidia()
    {
        using var ctx = new CtxGateway(AnaliticoComSerieCpu(), new RelogioFalso(AgoraUtc), tokenCofre: null);

        var resultado = await ctx.MensagemAsync("/grafico cpu hoje");

        Assert.NotNull(resultado.RespostaEnviadaPtBr);
        Assert.StartsWith("Nada foi enviado", resultado.RespostaEnviadaPtBr, StringComparison.Ordinal);
        Assert.Empty(ctx.Transporte.ObterFotosEnviadas());
    }

    // ------------------------------------------------------------------ item 8: valores pequenos

    [Fact]
    public void ValorPositivoPequeno_NuncaAparececomoZero()
    {
        var inicio = Local(2026, 12, 13, 0);
        var relatorio = new RelatorioPeriodo(PeriodoRelatorio.Hoje, inicio, inicio.AddDays(1), "T",
            [
                new IndicadorHistorico("pequeno", "Valor pequeno", 0.00005, "u", OrigemValor.Medido, null),
                new IndicadorHistorico("normal", "Valor normal", 0.5, "u", OrigemValor.Medido, null),
                new IndicadorHistorico("quase", "Valor quase", 0.00012, "u", OrigemValor.Medido, null)
            ],
            [],
            []);

        var bytes = new ExportadorCsv().Exportar(relatorio, TimeZoneInfo.Utc);
        var csv = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        var linhas = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var valores = linhas.Skip(1).Select(l => l.Split(';')[3]).ToArray();

        Assert.Equal(new[] { "< 0,0001", "0,5", "0,0001" }, valores);
        Assert.DoesNotContain("0", valores);
    }

    // ------------------------------------------------------------------ item 9: fonte do PDF

    [Fact]
    public void EscolhaDeFonte_PreferArialDepoisSegoeEDepoisQualquerTtf()
    {
        var pasta = CriarPastaTemporaria();
        try
        {
            File.WriteAllBytes(Path.Combine(pasta, "zz-outra.ttf"), [1]);
            Assert.EndsWith("zz-outra.ttf", ResolvedorFontesPdf.EscolherArquivo(pasta, negrito: false), StringComparison.Ordinal);
            Assert.EndsWith("zz-outra.ttf", ResolvedorFontesPdf.EscolherArquivo(pasta, negrito: true), StringComparison.Ordinal);

            File.WriteAllBytes(Path.Combine(pasta, "segoeui.ttf"), [1]);
            Assert.EndsWith("segoeui.ttf", ResolvedorFontesPdf.EscolherArquivo(pasta, negrito: false), StringComparison.Ordinal);

            File.WriteAllBytes(Path.Combine(pasta, "arial.ttf"), [1]);
            Assert.EndsWith("arial.ttf", ResolvedorFontesPdf.EscolherArquivo(pasta, negrito: false), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(pasta, recursive: true);
        }
    }

    [Fact]
    public void EscolhaDeFonte_PastaSemNenhumaFonte_DevolveNulo()
    {
        var pasta = CriarPastaTemporaria();
        try
        {
            File.WriteAllText(Path.Combine(pasta, "leia-me.txt"), "sem fonte");
            Assert.Null(ResolvedorFontesPdf.EscolherArquivo(pasta, negrito: false));
        }
        finally
        {
            Directory.Delete(pasta, recursive: true);
        }
    }

    [Fact]
    public void RegistroDoResolvedor_EhThreadSafe_RegistraUmaVez()
    {
        Parallel.For(0, 16, _ => ResolvedorFontesPdf.Garantir());

        var primeiro = GlobalFontSettings.FontResolver;
        Assert.IsType<ResolvedorFontesPdf>(primeiro);
        Parallel.For(0, 16, _ => ResolvedorFontesPdf.Garantir());
        Assert.Same(primeiro, GlobalFontSettings.FontResolver);
    }

    // ------------------------------------------------------------------ item 10: fuso lido a cada uso

    [Fact]
    public async Task FusoDoHistorico_ELidoAOCadaUso_NaoCapturadoNoConstrutor()
    {
        var utc = TimeZoneInfo.Utc;
        var usarUtc = false;
        var chamadas = 0;
        TimeZoneInfo Fuso() { chamadas++; return usarUtc ? utc : FusoLocal; }
        var comandos = new ComandosHistoricoTelegram(new AnaliticoComSerieCpuFixa(), new RelogioFalso(AgoraUtc), Fuso);

        var primeiro = await comandos.ProcessarAsync("/exportar csv hoje", "/exportar");
        var chamadasAposPrimeiro = chamadas;
        usarUtc = true;
        var segundo = await comandos.ProcessarAsync("/exportar csv hoje", "/exportar");

        Assert.True(chamadasAposPrimeiro > 0);
        Assert.True(chamadas > chamadasAposPrimeiro);
        var csvPrimeiro = Encoding.UTF8.GetString(Assert.Single(primeiro.Arquivos).Conteudo);
        var csvSegundo = Encoding.UTF8.GetString(Assert.Single(segundo.Arquivos).Conteudo);
        Assert.Contains("13/12/2026 10:00:00", csvPrimeiro, StringComparison.Ordinal);
        Assert.Contains("13/12/2026 13:00:00", csvSegundo, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ item 11: configuração persistida e /tarifa

    [Fact]
    public void ConfiguracaoHistorico_IdaEVolta_ComEscritaAtomicaSemTemporarioSobrando()
    {
        var pasta = CriarPastaTemporaria();
        try
        {
            var opcoes = OpcoesHistorico.Padrao with
            {
                TarifaKwhReais = 0.85m,
                DiasRetencaoDetalhada = 30,
                IntervaloAmostragem = TimeSpan.FromSeconds(120)
            };

            RepositorioConfiguracaoHistorico.Salvar(pasta, opcoes);
            var lido = RepositorioConfiguracaoHistorico.Carregar(pasta);

            Assert.Equal(0.85m, lido.TarifaKwhReais);
            Assert.Equal(30, lido.DiasRetencaoDetalhada);
            Assert.Equal(TimeSpan.FromSeconds(120), lido.IntervaloAmostragem);
            Assert.Empty(Directory.GetFiles(pasta, "*.tmp"));
        }
        finally
        {
            Directory.Delete(pasta, recursive: true);
        }
    }

    [Fact]
    public void ConfiguracaoHistorico_SemArquivo_OuCampoInvalido_UsaPadrao()
    {
        var pasta = CriarPastaTemporaria();
        try
        {
            Assert.Equal(OpcoesHistorico.Padrao, RepositorioConfiguracaoHistorico.Carregar(pasta));

            File.WriteAllText(RepositorioConfiguracaoHistorico.CaminhoArquivo(pasta), "{\"tarifaKwhReais\": 99, \"diasRetencaoDetalhada\": 45}");
            var lido = RepositorioConfiguracaoHistorico.Carregar(pasta);

            Assert.Equal(OpcoesHistorico.Padrao.TarifaKwhReais, lido.TarifaKwhReais);
            Assert.Equal(45, lido.DiasRetencaoDetalhada);
        }
        finally
        {
            Directory.Delete(pasta, recursive: true);
        }
    }

    [Fact]
    public void ProvedorDeOpcoes_DefineTarifaEGravaNoDisco()
    {
        var pasta = CriarPastaTemporaria();
        try
        {
            var provedor = new ProvedorOpcoesHistorico(OpcoesHistorico.Padrao, pasta);

            provedor.DefinirTarifa(0.5m);

            Assert.Equal(0.5m, provedor.Atual.TarifaKwhReais);
            Assert.Equal(0.5m, RepositorioConfiguracaoHistorico.Carregar(pasta).TarifaKwhReais);
            Assert.Throws<ArgumentOutOfRangeException>(() => provedor.DefinirTarifa(10.01m));
            Assert.Throws<ArgumentOutOfRangeException>(() => provedor.DefinirTarifa(0.005m));
            Assert.Equal(0.5m, provedor.Atual.TarifaKwhReais);
        }
        finally
        {
            Directory.Delete(pasta, recursive: true);
        }
    }

    [Fact]
    public async Task Tarifa_NovaValeNoCustoDoAnaliticoSemReiniciar()
    {
        var pasta = CriarPastaTemporaria();
        try
        {
            var provedor = new ProvedorOpcoesHistorico(OpcoesHistorico.Padrao, pasta);
            using var ctx = new CtxHistorico(provedorOpcoes: provedor);
            await ctx.InserirNoInstanteAsync(Local(2026, 12, 13, 11), Enumerable.Range(0, 60).Select(i => Amostra(Local(2026, 12, 13, 10, i), Potencia, 1000)).ToArray());

            provedor.DefinirTarifa(0.5m);
            var hoje = await ctx.Analitico.GerarRelatorioAsync(PeriodoRelatorio.Hoje);

            Assert.Equal(0.5, Indicador(hoje, "custo_reais").Valor!.Value, 6);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(pasta, recursive: true);
        }
    }

    [Fact]
    public void Tarifa_Roteador_MostraDefineERejeitaValoresInvalidos()
    {
        var pasta = CriarPastaTemporaria();
        try
        {
            var provedor = new ProvedorOpcoesHistorico(OpcoesHistorico.Padrao, pasta);
            var roteador = new RoteadorComandosTelegram(provedorOpcoesHistorico: provedor);

            Assert.Contains("Tarifa atual: R$ 0,80", roteador.ProcessarComandoTarifa("/tarifa"), StringComparison.Ordinal);
            Assert.Contains("definida: R$ 0,85", roteador.ProcessarComandoTarifa("/tarifa 0,85"), StringComparison.Ordinal);
            Assert.Equal(0.85m, provedor.Atual.TarifaKwhReais);
            Assert.Contains("definida: R$ 1,20", roteador.ProcessarComandoTarifa("/tarifa 1.20"), StringComparison.Ordinal);
            Assert.Contains("entre 0,01 e 10,00", roteador.ProcessarComandoTarifa("/tarifa 11"), StringComparison.Ordinal);
            Assert.StartsWith("Uso: /tarifa", roteador.ProcessarComandoTarifa("/tarifa abc"), StringComparison.Ordinal);
            Assert.Equal(1.20m, provedor.Atual.TarifaKwhReais);
        }
        finally
        {
            Directory.Delete(pasta, recursive: true);
        }
    }

    [Fact]
    public async Task Tarifa_PelaGateway_SoDonoEmConversaPrivada()
    {
        var pasta = CriarPastaTemporaria();
        try
        {
            var provedor = new ProvedorOpcoesHistorico(OpcoesHistorico.Padrao, pasta);
            using var ctx = new CtxGateway(new AnaliticoComSerieCpuFixa(), new RelogioFalso(AgoraUtc), provedor: provedor);

            var resultado = await ctx.MensagemAsync("/tarifa 0,85");

            Assert.NotNull(resultado.RespostaEnviadaPtBr);
            Assert.Equal(0.85m, provedor.Atual.TarifaKwhReais);
            Assert.Contains(ctx.Transporte.ObterMensagensEnviadas(), m => m.TextoPtBr.Contains("definida", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(pasta, recursive: true);
        }
    }

    // ------------------------------------------------------------------ item 12: AnaliticoHistoricoIndisponivel removido

    [Fact]
    public void AnaliticoHistoricoIndisponivel_FoiRemovidoDoProjeto()
    {
        Assert.Null(typeof(N7CorrecoesAuditoriaTests).Assembly.GetType("NotebookBot.Core.Historico.AnaliticoHistoricoIndisponivel"));
    }

    // ------------------------------------------------------------------ item 13 (a): caminho real SQLite + analítico + gateway

    [Fact]
    public async Task CaminhoReal_RelatorioEExportarCsv_PeloGatewayComSqliteEAnaliticoReais()
    {
        var relogio = new RelogioFalso(AgoraUtc);
        using var ctx = new CtxGateway(relogio: relogio, diretorioSqlite: true);
        await ctx.Historico!.RegistrarAmostrasAsync([Amostra(AgoraUtc.AddMinutes(-30), Cpu, 40)]);

        var relatorio = await ctx.MensagemAsync("/relatorio hoje");
        var csv = await ctx.MensagemAsync("/exportar csv hoje");

        Assert.StartsWith("Enviado:", relatorio.RespostaEnviadaPtBr, StringComparison.Ordinal);
        Assert.Contains(ctx.Transporte.ObterMensagensEnviadas(), m => m.TextoPtBr.Contains("Eventos no período", StringComparison.Ordinal));
        Assert.NotEmpty(ctx.Transporte.ObterFotosEnviadas());
        var documento = Assert.Single(ctx.Transporte.ObterDocumentosEnviados());
        Assert.EndsWith(".csv", documento.NomeArquivo, StringComparison.Ordinal);
        Assert.Contains("Série;CPU;", Encoding.UTF8.GetString(documento.Conteudo), StringComparison.Ordinal);
        Assert.StartsWith(ctx.Diretorio, ctx.Historico.CaminhoBanco, StringComparison.Ordinal);
        Assert.StartsWith("Enviado:", csv.RespostaEnviadaPtBr, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ item 13 (b): DI real

    [Fact]
    public void DI_Real_ResolveRepositorioAnaliticoEAmostrador_SemBancoForaDaPastaTemporaria()
    {
        var pasta = CriarPastaTemporaria();
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AdicionarServicosNotebookBot(opcoes => opcoes.CaminhoDiretorioDados = pasta);
            using var provedor = services.BuildServiceProvider();

            var repositorio = provedor.GetRequiredService<IRepositorioHistorico>();
            Assert.IsType<RepositorioHistoricoSqlite>(repositorio);
            Assert.StartsWith(pasta, ((RepositorioHistoricoSqlite)repositorio).CaminhoBanco, StringComparison.Ordinal);
            Assert.IsType<AnaliticoHistorico>(provedor.GetRequiredService<IAnaliticoHistorico>());
            Assert.NotNull(ActivatorUtilities.CreateInstance<AmostradorHistoricoWorker>(provedor));
            Assert.False(File.Exists(Path.Combine(pasta, RepositorioHistoricoSqlite.NomeArquivoPadrao)));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(pasta, recursive: true);
        }
    }

    // ------------------------------------------------------------------ item 13 (c): worker

    [Fact]
    public async Task Amostrador_DeduplicaPorInstante_ManutencaoUmaVezPorDia()
    {
        var relogio = new RelogioFalso(Local(2026, 12, 13, 10));
        var agregador = new AgregadorFalso(SnapshotEm(relogio.AgoraUtc));
        var repo = new RepositorioContador();
        var opcoes = OpcoesHistorico.Padrao with { IntervaloAmostragem = TimeSpan.FromMilliseconds(20) };
        var worker = new AmostradorHistoricoWorker(NullLogger<AmostradorHistoricoWorker>.Instance, relogio, agregador, repo, opcoes, () => FusoLocal);

        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);
        try
        {
            await EsperarAsync(() => repo.ChamadasRegistro >= 1);
            await Task.Delay(150);
            Assert.Equal(1, repo.ChamadasRegistro); // mesmo instante do snapshot em cache: não regrava
            Assert.Equal(1, repo.ChamadasManutencao);

            agregador.Snapshot = SnapshotEm(relogio.AgoraUtc.AddSeconds(60));
            await EsperarAsync(() => repo.ChamadasRegistro >= 2);

            relogio.Avancar(TimeSpan.FromDays(1));
            await EsperarAsync(() => repo.ChamadasManutencao >= 2);
            Assert.Equal(2, repo.ChamadasManutencao);
        }
        finally
        {
            cts.Cancel();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    // ------------------------------------------------------------------ item 13 (d): transporte Bot API com handler falso

    private const string TokenSintetico = "987654:AAFakeTokenSintetico_123456";

    [Fact]
    public async Task TransporteBotApi_EnviarFoto_UsaHostSendPhotoEGrafico()
    {
        var handler = new HandlerHttpFalso(_ => RespostaOk());
        using var transporte = new TransporteTelegramBotApi(new HttpClient(handler) { BaseAddress = new Uri("https://api.telegram.org/") }, possuiHttpClientProprio: true);

        await transporte.EnviarFotoAsync(TokenSintetico, 42, [0x89, 0x50, 0x4E, 0x47], "legenda");

        var requisicao = Assert.Single(handler.Requisicoes);
        Assert.Equal("api.telegram.org", requisicao.Uri.Host);
        Assert.Equal($"/bot{TokenSintetico}/sendPhoto", requisicao.Uri.AbsolutePath);
        Assert.Contains("filename=grafico.png", handler.Corpos[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task TransporteBotApi_EnviarDocumento_UsaSendDocumentComNomeDoArquivo()
    {
        var handler = new HandlerHttpFalso(_ => RespostaOk());
        using var transporte = new TransporteTelegramBotApi(new HttpClient(handler) { BaseAddress = new Uri("https://api.telegram.org/") }, possuiHttpClientProprio: true);

        await transporte.EnviarDocumentoAsync(TokenSintetico, 42, Encoding.UTF8.GetBytes("a;b"), "notebook-bot-hoje-20261213-1500.csv", "legenda");

        var requisicao = Assert.Single(handler.Requisicoes);
        Assert.Equal($"/bot{TokenSintetico}/sendDocument", requisicao.Uri.AbsolutePath);
        Assert.Contains("filename=notebook-bot-hoje-20261213-1500.csv", handler.Corpos[0], StringComparison.Ordinal);
        Assert.Contains("Content-Type: text/csv", handler.Corpos[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task TransporteBotApi_ExcecaoNaoContemOToken()
    {
        var handler = new HandlerHttpFalso(_ => throw new HttpRequestException($"Falha de rede em https://api.telegram.org/bot{TokenSintetico}/sendPhoto"));
        using var transporte = new TransporteTelegramBotApi(new HttpClient(handler) { BaseAddress = new Uri("https://api.telegram.org/") }, possuiHttpClientProprio: true);

        var erro = await Assert.ThrowsAsync<HttpRequestException>(() => transporte.EnviarFotoAsync(TokenSintetico, 42, [1], "legenda"));

        Assert.DoesNotContain("AAFakeTokenSintetico", erro.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("987654:", erro.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ apoio

    private static AmostraHistorico Amostra(DateTimeOffset instante, MetricaHistorico metrica, double? valor, OrigemValor origem = OrigemValor.Medido)
        => new(instante, metrica, valor, origem);

    private static DateTimeOffset Local(int ano, int mes, int dia, int hora, int minuto = 0)
        => new(ano, mes, dia, hora, minuto, 0, TimeSpan.FromHours(-3));

    private static IndicadorHistorico Indicador(RelatorioPeriodo relatorio, string chave)
        => relatorio.Indicadores.Single(i => i.Chave == chave);

    private static string CriarPastaTemporaria()
    {
        var pasta = Path.Combine(Path.GetTempPath(), $"notebook-bot-n7-cp7-{Guid.NewGuid():N}");
        Directory.CreateDirectory(pasta);
        return pasta;
    }

    private static string LerFusoConsolidado(string diretorio, string dia)
    {
        using var conexao = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(diretorio, RepositorioHistoricoSqlite.NomeArquivoPadrao),
            Pooling = false
        }.ToString());
        conexao.Open();
        using var cmd = conexao.CreateCommand();
        cmd.CommandText = "SELECT fuso_id FROM dias_consolidados WHERE dia = $dia;";
        cmd.Parameters.AddWithValue("$dia", dia);
        return (string)cmd.ExecuteScalar()!;
    }

    /// <summary>Fuso com início de horário de verão à meia-noite (00:00 vira 01:00) em 18/10/2026.</summary>
    private static TimeZoneInfo FusoComHorarioDeVeraoNaMeiaNoite()
    {
        var regra = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            new DateTime(2026, 1, 1),
            new DateTime(2026, 12, 31),
            TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 0, 0, 0), 10, 18),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 0, 0, 0), 12, 31));
        return TimeZoneInfo.CreateCustomTimeZone("Teste-DST-meia-noite", TimeSpan.FromHours(-3), "Teste", "Teste padrao", "Teste verao", [regra]);
    }

    private static SnapshotSistema SnapshotEm(DateTimeOffset instante) => new(
        instante,
        DesempenhoSistema.Indisponivel(),
        BateriaSistema.Indisponivel(),
        TermicoSistema.Indisponivel(),
        RedeSistema.Indisponivel(),
        SamsungSistema.Indisponivel(),
        []);

    private static async Task EsperarAsync(Func<bool> condicao)
    {
        var limite = DateTime.UtcNow.AddSeconds(5);
        while (!condicao())
        {
            if (DateTime.UtcNow > limite)
            {
                Assert.Fail("Condição não atingida a tempo.");
            }

            await Task.Delay(10);
        }
    }

    private static HttpResponseMessage RespostaOk() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("{\"ok\":true,\"result\":true}", Encoding.UTF8, "application/json")
    };

    private static RelatorioPeriodo RelatorioComCpu() => new(
        PeriodoRelatorio.Hoje,
        Local(2026, 12, 13, 0),
        AgoraUtc,
        "Relatório de hoje",
        [new IndicadorHistorico("cpu_media", "CPU média", 40, "%", OrigemValor.Medido, null)],
        [new SerieHistorico(Cpu, "CPU", "%", [new PontoSerie(AgoraUtc.AddMinutes(-30), 40, OrigemValor.Medido), new PontoSerie(AgoraUtc.AddMinutes(-29), 42, OrigemValor.Medido)])],
        []);

    private static AnaliticoComSerieCpuFixa AnaliticoComSerieCpu() => new();

    // ------------------------------------------------------------------ dublês

    /// <summary>Repositório real (SQLite em pasta temporária), analítico real e relógio falso.</summary>
    private sealed class CtxHistorico : IDisposable
    {
        public CtxHistorico(
            Action<string>? registrarAviso = null,
            TimeZoneInfo? fusoOverride = null,
            DateTimeOffset? relogioInicial = null,
            ProvedorOpcoesHistorico? provedorOpcoes = null)
        {
            Diretorio = CriarPastaTemporaria();
            Relogio = new RelogioFalso(relogioInicial ?? AgoraUtc);
            var fuso = fusoOverride ?? FusoLocal;
            Repo = new RepositorioHistoricoSqlite(Diretorio, () => fuso, relogio: Relogio, registrarAviso: registrarAviso);
            Analitico = new AnaliticoHistorico(Repo, Relogio, () => fuso, () => null, provedorOpcoes: provedorOpcoes);
        }

        public string Diretorio { get; }
        public RelogioFalso Relogio { get; }
        public RepositorioHistoricoSqlite Repo { get; }
        public AnaliticoHistorico Analitico { get; }

        /// <summary>Grava amostras com o relógio no instante indicado e volta ao relógio anterior.</summary>
        public async Task InserirNoInstanteAsync(DateTimeOffset instante, params AmostraHistorico[] amostras)
        {
            var anterior = Relogio.AgoraUtc;
            Relogio.DefinirUtc(instante);
            try
            {
                await Repo.RegistrarAmostrasAsync(amostras);
            }
            finally
            {
                Relogio.DefinirUtc(anterior);
            }
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Diretorio))
            {
                Directory.Delete(Diretorio, recursive: true);
            }
        }
    }

    /// <summary>Gateway real com dono vinculado, roteador real e transporte simulado (opcionalmente envolvido).</summary>
    private sealed class CtxGateway : IDisposable
    {
        public const long Dono = 4242;
        private readonly string _diretorio;
        private readonly ICofreCredenciais _cofre;
        private readonly GerenciadorVinculoTelegram _vinculo;
        private readonly GatewayTelegram _gateway;
        private long _proximoUpdate = 9000;

        public CtxGateway(
            IAnaliticoHistorico? analitico = null,
            RelogioFalso? relogio = null,
            string? tokenCofre = "123:token-teste",
            ProvedorOpcoesHistorico? provedor = null,
            Func<ITransporteTelegram, ITransporteTelegram>? envolverTransporte = null,
            bool diretorioSqlite = false)
        {
            _diretorio = CriarPastaTemporaria();
            Relogio = relogio ?? new RelogioFalso(AgoraUtc);
            Transporte = new TransporteTelegramSimulado();
            Transporte.RegistrarBot("123:token-teste", new IdentidadeBotTelegram(999, "notebook_bot_teste", "Notebook Bot Teste"));
            _cofre = new CofreComToken(tokenCofre);
            _vinculo = new GerenciadorVinculoTelegram(Relogio, _cofre, new RepositorioConfiguracaoSegura(_diretorio), Transporte);
            VincularDono();

            if (diretorioSqlite)
            {
                Historico = new RepositorioHistoricoSqlite(_diretorio, () => FusoLocal, relogio: Relogio);
                analitico = new AnaliticoHistorico(Historico, Relogio, () => FusoLocal, () => null, provedorOpcoes: provedor);
            }

            var roteador = new RoteadorComandosTelegram(
                analiticoHistorico: analitico ?? new AnaliticoComSerieCpuFixa(),
                relogio: Relogio,
                provedorOpcoesHistorico: provedor);
            ITransporteTelegram transporteGateway = envolverTransporte is null ? Transporte : envolverTransporte(Transporte);
            _gateway = new GatewayTelegram(Relogio, _cofre, transporteGateway, _vinculo, new AvaliadorExpiracaoComandos(Relogio), roteador);
        }

        public string Diretorio => _diretorio;
        public RelogioFalso Relogio { get; }
        public TransporteTelegramSimulado Transporte { get; }
        public RepositorioHistoricoSqlite? Historico { get; }

        public Task<ResultadoProcessamentoAtualizacao> MensagemAsync(string texto, long? usuario = null)
        {
            var id = ++_proximoUpdate;
            var remetente = usuario ?? Dono;
            return _gateway.ProcessarAtualizacaoAsync(
                new AtualizacaoTelegram(id, TipoAtualizacaoTelegram.Mensagem, remetente, TipoChatTelegram.Privado, remetente,
                    "rafa", "Rafa", texto, null, null, Relogio.AgoraUtc));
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
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(_diretorio))
            {
                Directory.Delete(_diretorio, recursive: true);
            }
        }
    }

    private sealed class CofreComToken(string? token) : ICofreCredenciais
    {
        public Task SalvarTokenAsync(string tokenBot, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string?> ObterTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(token);
        public Task<bool> PossuiTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(token is not null);
        public Task RemoverTokenAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>Analítico que nunca responde: simula consulta lenta até o limite de 30 s.</summary>
    private sealed class AnaliticoLento : IAnaliticoHistorico
    {
        public async Task<RelatorioPeriodo> GerarRelatorioAsync(PeriodoRelatorio periodo, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return RelatorioComCpu();
        }

        public async Task<SeriePeriodo> ObterSeriePeriodoAsync(PeriodoRelatorio periodo, MetricaHistorico metrica, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new SeriePeriodo(periodo, AgoraUtc, AgoraUtc, "Relatório de hoje",
                new SerieHistorico(metrica, CatalogoHistorico.NomePtBr(metrica), CatalogoHistorico.Unidade(metrica), []));
        }

        public async Task<ResumoEnergiaHoje> ObterResumoEnergiaHojeAsync(CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new ResumoEnergiaHoje(AgoraUtc, AgoraUtc,
                new IndicadorHistorico("consumo_kwh", "Consumo da bateria no período", null, "kWh", OrigemValor.Indisponivel, null),
                new IndicadorHistorico("custo_reais", "Custo estimado", null, "R$", OrigemValor.Indisponivel, null));
        }
    }

    /// <summary>Analítico fixo com uma série de CPU de 30 min de hoje.</summary>
    private sealed class AnaliticoComSerieCpuFixa : IAnaliticoHistorico
    {
        public Task<RelatorioPeriodo> GerarRelatorioAsync(PeriodoRelatorio periodo, CancellationToken cancellationToken = default)
        {
            var inicio = new DateTimeOffset(2026, 12, 13, 8, 0, 0, TimeSpan.Zero);
            return Task.FromResult(new RelatorioPeriodo(
                periodo,
                inicio,
                inicio.AddDays(1),
                "Relatório de hoje",
                [new IndicadorHistorico("cpu_media", "CPU média", 40, "%", OrigemValor.Medido, null)],
                [new SerieHistorico(Cpu, "CPU", "%", [new PontoSerie(inicio.AddHours(5), 40, OrigemValor.Medido), new PontoSerie(inicio.AddHours(5).AddMinutes(1), 42, OrigemValor.Medido)])],
                []));
        }

        public Task<SeriePeriodo> ObterSeriePeriodoAsync(PeriodoRelatorio periodo, MetricaHistorico metrica, CancellationToken cancellationToken = default)
        {
            var inicio = new DateTimeOffset(2026, 12, 13, 8, 0, 0, TimeSpan.Zero);
            var serie = metrica == Cpu
                ? new SerieHistorico(Cpu, "CPU", "%", [new PontoSerie(inicio.AddHours(5), 40, OrigemValor.Medido), new PontoSerie(inicio.AddHours(5).AddMinutes(1), 42, OrigemValor.Medido)])
                : new SerieHistorico(metrica, CatalogoHistorico.NomePtBr(metrica), CatalogoHistorico.Unidade(metrica), []);
            return Task.FromResult(new SeriePeriodo(periodo, inicio, inicio.AddDays(1), "Relatório de hoje", serie));
        }

        public Task<ResumoEnergiaHoje> ObterResumoEnergiaHojeAsync(CancellationToken cancellationToken = default)
        {
            var inicio = new DateTimeOffset(2026, 12, 13, 8, 0, 0, TimeSpan.Zero);
            return Task.FromResult(new ResumoEnergiaHoje(
                inicio,
                inicio.AddDays(1),
                new IndicadorHistorico("consumo_kwh", "Consumo da bateria no período", null, "kWh", OrigemValor.Indisponivel, null),
                new IndicadorHistorico("custo_reais", "Custo estimado", null, "R$", OrigemValor.Indisponivel, null)));
        }
    }

    /// <summary>Transporte que falha em toda foto e entrega o restante ao simulado.</summary>
    private sealed class TransporteFalhaFoto(ITransporteTelegram interno) : ITransporteTelegram
    {
        public Task<long> EnviarMensagemComBotoesRetornandoIdAsync(string tokenBot, long chatId, string textoPtBr, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline, CancellationToken cancellationToken = default)
            => interno.EnviarMensagemComBotoesRetornandoIdAsync(tokenBot, chatId, textoPtBr, botoesInline, cancellationToken);

        public Task EditarMensagemComBotoesAsync(string tokenBot, long chatId, long mensagemId, string textoPtBr, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline, CancellationToken cancellationToken = default)
            => interno.EditarMensagemComBotoesAsync(tokenBot, chatId, mensagemId, textoPtBr, botoesInline, cancellationToken);

        public Task FixarMensagemAsync(string tokenBot, long chatId, long mensagemId, CancellationToken cancellationToken = default)
            => interno.FixarMensagemAsync(tokenBot, chatId, mensagemId, cancellationToken);

        public Task<IdentidadeBotTelegram> ObterIdentidadeBotAsync(string tokenBot, CancellationToken cancellationToken = default)
            => interno.ObterIdentidadeBotAsync(tokenBot, cancellationToken);

        public Task EnviarMensagemAsync(string tokenBot, long chatId, string textoPtBr, CancellationToken cancellationToken = default)
            => interno.EnviarMensagemAsync(tokenBot, chatId, textoPtBr, cancellationToken);

        public Task EnviarMensagemComBotoesAsync(string tokenBot, long chatId, string textoPtBr, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline, CancellationToken cancellationToken = default)
            => interno.EnviarMensagemComBotoesAsync(tokenBot, chatId, textoPtBr, botoesInline, cancellationToken);

        public Task ResponderCallbackAsync(string tokenBot, string callbackId, string? textoAvisoPtBr, CancellationToken cancellationToken = default)
            => interno.ResponderCallbackAsync(tokenBot, callbackId, textoAvisoPtBr, cancellationToken);

        public Task EnviarFotoAsync(string tokenBot, long chatId, byte[] png, string legendaPtBr, CancellationToken cancellationToken = default)
            => Task.FromException(new HttpRequestException("falha simulada no envio da foto"));

        public Task EnviarDocumentoAsync(string tokenBot, long chatId, byte[] conteudo, string nomeArquivo, string legendaPtBr, CancellationToken cancellationToken = default)
            => interno.EnviarDocumentoAsync(tokenBot, chatId, conteudo, nomeArquivo, legendaPtBr, cancellationToken);

        public Task<IReadOnlyList<AtualizacaoTelegram>> ReceberAtualizacoesAsync(string tokenBot, long offset, TimeSpan timeoutLongPolling, CancellationToken cancellationToken = default)
            => interno.ReceberAtualizacoesAsync(tokenBot, offset, timeoutLongPolling, cancellationToken);
    }

    private sealed class DestinoFixoAvisos : IDestinoAvisosDono
    {
        public Task<DestinoAvisoDono?> ObterAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<DestinoAvisoDono?>(new DestinoAvisoDono("token-sintetico", 42));
    }

    private sealed class AgregadorFalso(SnapshotSistema inicial) : IAgregadorTelemetria
    {
        public SnapshotSistema Snapshot { get; set; } = inicial;
        public SnapshotSistema? UltimoSnapshot => Snapshot;
        public IReadOnlyList<EventoTransicaoTelemetria> HistoricoEventosRecentes => [];
        public Task<SnapshotSistema> ColetarAgoraAsync(CancellationToken cancellationToken = default) => Task.FromResult(Snapshot);
        public Task<SnapshotSistema> ObterUltimoSnapshotOuColetarAsync(CancellationToken cancellationToken = default) => Task.FromResult(Snapshot);
    }

    private sealed class RepositorioContador : IRepositorioHistorico
    {
        public int ChamadasRegistro { get; private set; }
        public int ChamadasManutencao { get; private set; }

        public Task RegistrarAmostrasAsync(IReadOnlyList<AmostraHistorico> amostras, CancellationToken cancellationToken = default)
        {
            ChamadasRegistro++;
            return Task.CompletedTask;
        }

        public Task RegistrarEventoAsync(EventoHistorico evento, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<SerieHistorico> ObterSerieAsync(MetricaHistorico metrica, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(new SerieHistorico(metrica, metrica.ToString(), string.Empty, []));

        public Task<IReadOnlyDictionary<MetricaHistorico, SerieHistorico>> ObterSeriesAsync(
            IReadOnlyCollection<MetricaHistorico> metricas,
            DateTimeOffset inicioUtc,
            DateTimeOffset fimUtc,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyDictionary<MetricaHistorico, SerieHistorico> resultado = metricas
                .Distinct()
                .ToDictionary(m => m, m => new SerieHistorico(m, m.ToString(), string.Empty, []));
            return Task.FromResult(resultado);
        }

        public Task<IReadOnlyList<EventoHistorico>> ObterEventosAsync(DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<EventoHistorico>>([]);

        public Task<IReadOnlyList<EventoHistorico>> ObterEventosRecentesPorCategoriaAsync(string categoria, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, int limite, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<EventoHistorico>>([]);

        public Task<IReadOnlyList<ResumoDiario>> ObterResumosDiariosAsync(DateOnly inicio, DateOnly fim, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ResumoDiario>>([]);

        public Task<IReadOnlyList<ResumoMensal>> ObterResumosMensaisAsync(int anoInicio, int mesInicio, int anoFim, int mesFim, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ResumoMensal>>([]);

        public Task<ResultadoManutencaoHistorico> ConsolidarEExpurgarAsync(DateTimeOffset agoraUtc, CancellationToken cancellationToken = default)
        {
            ChamadasManutencao++;
            return Task.FromResult(new ResultadoManutencaoHistorico(0, 0, 0));
        }
    }

    /// <summary>Handler HTTP falso: registra a requisição e o corpo multipart; a resposta vem do delegado.</summary>
    private sealed class HandlerHttpFalso(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<(Uri Uri, string Metodo)> Requisicoes { get; } = [];
        public List<string> Corpos { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var corpo = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Requisicoes.Add((request.RequestUri!, request.Method.Method));
            Corpos.Add(corpo);
            return responder(request);
        }
    }
}
