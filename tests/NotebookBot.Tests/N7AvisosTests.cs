using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Telegram;
using NotebookBot.Core.Telemetria;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// N7.4 (P2): central de avisos, motor de telemetria, ciclo de vida, relatórios e os 26 avisos de D4.
/// Relógio falso, transporte simulado, histórico e analítico em memória, estado em pasta temporária apagada ao fim.
/// Nenhum dado real de máquina, rede, energia ou Telegram é usado.
/// </summary>
public sealed class N7AvisosTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Minuto = TimeSpan.FromMinutes(1);

    public static IEnumerable<object[]> TodosTipos() => Enum.GetValues<TipoAviso>().Select(t => new object[] { t });
    public static IEnumerable<object[]> NumerosTipos() => Enumerable.Range(1, CatalogoAvisos.TotalTipos).Select(n => new object[] { n });

    // ------------------------------------------------------------------ catálogo e os 26 avisos

    [Fact]
    public void CatalogoTemOs26TiposDeD4_ECriticosNaoDesativaveis()
    {
        Assert.Equal(CatalogoAvisos.TotalTipos, CatalogoAvisos.TodosTipos.Count);
        Assert.Equal(Enumerable.Range(1, 26), CatalogoAvisos.TodosTipos.Select(t => (int)t));

        foreach (var tipo in CatalogoAvisos.TodosTipos)
        {
            var esperadoNaoDesativavel = tipo is TipoAviso.DesligamentoInesperadoOuTravamento or TipoAviso.BateriaCritica or TipoAviso.TemperaturaAlta;
            Assert.Equal(!esperadoNaoDesativavel, CatalogoAvisos.EhDesativavel(tipo));
        }
    }

    [Theory]
    [MemberData(nameof(TodosTipos))]
    public async Task CadaUmDos26TiposEmiteEMoveAoDonoPorMeioDaCentral(TipoAviso tipo)
    {
        using var ctx = new Ctx();
        var resultado = await ctx.Central.EmitirAsync(new AvisoSolicitado(
            tipo, "teste", $"Aviso D4 numero {(int)tipo}.", CatalogoAvisos.SeveridadePadrao(tipo), BaseUtc));

        Assert.Equal(StatusEmissaoAviso.Enviado, resultado.Status);
        var enviada = Assert.Single(ctx.Mensagens());
        Assert.Equal(42, enviada.ChatId);
        Assert.Equal($"Aviso D4 numero {(int)tipo}.", enviada.TextoPtBr);
        Assert.Contains(ctx.Historico.Eventos, e => e.Chave == CatalogoAvisos.ChaveHistorico(tipo, "teste"));
    }

    /// <summary>Cada número de D4 é disparado pelo caminho de produção correspondente (teste por tipo).</summary>
    [Theory]
    [MemberData(nameof(NumerosTipos))]
    public async Task CadaNumeroDeD4EMaterializadoPeloCaminhoDeProducao(int numero)
    {
        using var ctx = new Ctx();
        await ExecutarCaminhoDeProducaoAsync(numero, ctx);

        var prefixo = $"D4-{numero:00}|";
        Assert.True(
            ctx.Historico.Eventos.Any(e => e.Chave is not null && e.Chave.StartsWith(prefixo, StringComparison.Ordinal)),
            $"O aviso {numero} de D4 não foi emitido pelo caminho de produção.");
    }

    private static async Task ExecutarCaminhoDeProducaoAsync(int numero, Ctx ctx)
    {
        switch (numero)
        {
            case 1:
                await ctx.Ciclo.IniciarAsync();
                break;

            case 2:
                await ctx.Ciclo.NotificarContagemExecutadaAsync(ctx.Contagem(TipoAcaoEnergiaCritica.Desligar));
                break;

            case 3:
                await ctx.Ciclo.NotificarContagemExecutadaAsync(ctx.Contagem(TipoAcaoEnergiaCritica.Reiniciar));
                break;

            case 4:
                await ctx.Ciclo.NotificarSuspensaoAsync();
                break;

            case 5:
                await ctx.Ciclo.NotificarSuspensaoAsync();
                ctx.Relogio.Avancar(TimeSpan.FromMinutes(30));
                await ctx.Ciclo.NotificarRetornoAsync();
                break;

            case 6:
                ctx.SementarUltimoSinal(BaseUtc.AddMinutes(-3));
                await ctx.Ciclo.IniciarAsync();
                break;

            case 7:
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, carregador: false, nivel: 50));
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, carregador: true, nivel: 51));
                break;

            case 8:
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, carregador: false, nivel: 30));
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, carregador: false, nivel: 19));
                break;

            case 9:
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, carregador: false, nivel: 9));
                break;

            case 10:
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, carregador: false, nivel: 60));
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, carregador: true, nivel: 80));
                break;

            case 11:
                ctx.Historico.SerieBaseline = Enumerable.Range(0, 10)
                    .Select(i => new PontoSerie(BaseUtc.AddDays(-i), 10.0, OrigemValor.Medido))
                    .ToArray();
                for (var i = 0; i <= 10; i++)
                {
                    await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, carregador: false, nivel: 70, watts: 25));
                    ctx.Relogio.Avancar(Minuto);
                }

                break;

            case 12:
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, capOrig: 1000, capAtual: 700));
                break;

            case 13:
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, temp: 92));
                ctx.Relogio.Avancar(TimeSpan.FromMinutes(2));
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, temp: 92));
                break;

            case 14:
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, cpu: 95));
                ctx.Relogio.Avancar(TimeSpan.FromMinutes(5));
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, cpu: 95));
                break;

            case 15:
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, ram: 95));
                ctx.Relogio.Avancar(TimeSpan.FromMinutes(5));
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, ram: 95));
                break;

            case 16:
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, livreGb: 15));
                break;

            case 17:
                await ctx.Motor.AvaliarAplicativosAsync([ctx.Processo(cpu: 60)]);
                ctx.Relogio.Avancar(TimeSpan.FromMinutes(10));
                await ctx.Motor.AvaliarAplicativosAsync([ctx.Processo(cpu: 60)]);
                break;

            case 18:
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, internet: true));
                ctx.Relogio.Avancar(Minuto);
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, internet: false));
                ctx.Relogio.Avancar(TimeSpan.FromMinutes(4));
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, internet: true));
                break;

            case 19:
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, wifi: "identidade-a"));
                await ctx.Motor.AvaliarSnapshotAsync(Snap(ctx.Relogio.AgoraUtc, wifi: "identidade-b"));
                break;

            case 20:
                ctx.SementarUltimoSinal(BaseUtc.AddMinutes(-30));
                await ctx.Ciclo.IniciarAsync();
                break;

            case 21:
                await ctx.Central.EmitirAsync(ClassificadorAlertasAvisos.Classificar(ctx.Alerta("app_recuperado")));
                break;

            case 22:
                await ctx.Central.EmitirAsync(ClassificadorAlertasAvisos.Classificar(ctx.Alerta("app_sem_resposta")));
                break;

            case 23:
                await ctx.Central.EmitirAsync(ClassificadorAlertasAvisos.ClassificarAutomacao("automacao_aviso", "abc", "Confirme /autorizar abc para abrir o app.", BaseUtc));
                break;

            case 24:
                ctx.Relogio.DefinirUtc(new DateTimeOffset(2026, 12, 14, 22, 0, 0, TimeSpan.Zero));
                await ctx.Relatorios.AvaliarAsync();
                break;

            case 25:
                ctx.Relogio.DefinirUtc(new DateTimeOffset(2026, 12, 13, 20, 0, 0, TimeSpan.Zero));
                await ctx.Relatorios.AvaliarAsync();
                break;

            case 26:
                await ctx.Relatorios.EmitirResumoAoDesligarAsync(ctx.Resumo());
                break;

            default:
                throw new InvalidOperationException($"Sem caminho de produção para o aviso {numero}.");
        }
    }

    // ------------------------------------------------------------------ inferência de ciclo de vida

    [Fact]
    public async Task DesligamentoInesperadoEOffline_SaoInferidosNoRetorno_ComATextoDeLimitacao()
    {
        using var ctx = new Ctx();
        ctx.SementarUltimoSinal(BaseUtc.AddMinutes(-30));

        await ctx.Ciclo.IniciarAsync();

        var mensagens = ctx.Mensagens().Select(m => m.TextoPtBr).ToArray();
        var inesperado = Assert.Single(mensagens, m => m.Contains("Desligamento inesperado"));
        Assert.Contains("inferida", inesperado);
        Assert.Contains("observador externo", inesperado);
        var offline = Assert.Single(mensagens, m => m.Contains("offline inesperadamente"));
        Assert.Contains("inferida no retorno", offline);
        Assert.Contains("observador externo", offline);
    }

    [Fact]
    public async Task EncerramentoLimpo_NaoGeraDesligamentoInesperado()
    {
        using var ctx = new Ctx();
        ctx.SementarUltimoSinal(BaseUtc.AddMinutes(-2));
        ctx.Heartbeat.Gravar(new HeartbeatAvisos(BaseUtc.AddMinutes(-2), BaseUtc.AddMinutes(-1)));

        await ctx.Ciclo.IniciarAsync();

        Assert.DoesNotContain(ctx.Mensagens(), m => m.TextoPtBr.Contains("Desligamento inesperado"));
        Assert.Contains(ctx.Mensagens(), m => m.TextoPtBr.Contains("iniciado em"));
    }

    // ------------------------------------------------------------------ cooldown, rearme e anti-spam

    [Fact]
    public async Task Cooldown_SuprimeRepeticaoDentroDoIntervaloELiberaDepois()
    {
        using var ctx = new Ctx();
        var aviso = new AvisoSolicitado(TipoAviso.BateriaBaixa, "bateria", "Bateria baixa.", SeveridadeAviso.Atencao, BaseUtc);

        Assert.Equal(StatusEmissaoAviso.Enviado, (await ctx.Central.EmitirAsync(aviso)).Status);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(10));
        Assert.Equal(StatusEmissaoAviso.SuprimidoPorCooldown, (await ctx.Central.EmitirAsync(aviso with { OcorridoEmUtc = ctx.Relogio.AgoraUtc })).Status);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(21));
        Assert.Equal(StatusEmissaoAviso.Enviado, (await ctx.Central.EmitirAsync(aviso with { OcorridoEmUtc = ctx.Relogio.AgoraUtc })).Status);
        Assert.Equal(2, ctx.Mensagens().Count);
    }

    [Fact]
    public async Task Critico_TemCooldownDe10Min()
    {
        using var ctx = new Ctx();
        var aviso = new AvisoSolicitado(TipoAviso.BateriaCritica, "bateria", "Bateria crítica.", SeveridadeAviso.Critico, BaseUtc);

        await ctx.Central.EmitirAsync(aviso);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(5));
        Assert.Equal(StatusEmissaoAviso.SuprimidoPorCooldown, (await ctx.Central.EmitirAsync(aviso with { OcorridoEmUtc = ctx.Relogio.AgoraUtc })).Status);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(6));
        Assert.Equal(StatusEmissaoAviso.Enviado, (await ctx.Central.EmitirAsync(aviso with { OcorridoEmUtc = ctx.Relogio.AgoraUtc })).Status);
    }

    /// <summary>
    /// A condição de CPU dispara uma vez por episódio, não se rearma com normalidade curta (1 min) e só se rearma
    /// após 2 min contínuos normais. O segundo episódio dispara de novo quando o cooldown de 30 min já passou.
    /// </summary>
    [Fact]
    public async Task Rearme_DisparaUmaVezPorEpisodio_ERearmaSomenteAposDoisMinutosNormais()
    {
        using var ctx = new Ctx();
        int CpuEnviados() => ctx.Mensagens().Count(m => m.TextoPtBr.StartsWith("CPU acima"));

        await Passo(ctx, cpu: 95);                                       // t0 início
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(5));
        await Passo(ctx, cpu: 95);                                       // t5 dispara
        Assert.Equal(1, CpuEnviados());

        for (var i = 0; i < 15; i++)                                     // t6..t20 ainda ativo: sem repetir
        {
            ctx.Relogio.Avancar(Minuto);
            await Passo(ctx, cpu: 95);
        }

        Assert.Equal(1, CpuEnviados());
        ctx.Relogio.Avancar(Minuto);
        await Passo(ctx, cpu: 20);                                       // t21 normal
        ctx.Relogio.Avancar(Minuto);
        await Passo(ctx, cpu: 20);                                       // t22: só 1 min normal, não rearma
        ctx.Relogio.Avancar(Minuto);
        await Passo(ctx, cpu: 95);                                       // t23 volta a ativo: ainda o mesmo episódio
        ctx.Relogio.Avancar(Minuto);
        await Passo(ctx, cpu: 95);
        Assert.Equal(1, CpuEnviados());

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(17));                   // ~t41: normal por 2 min, depois ativo
        await Passo(ctx, cpu: 20);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(2));
        await Passo(ctx, cpu: 20);                                       // normal por 2 min: rearma
        ctx.Relogio.Avancar(Minuto);
        await Passo(ctx, cpu: 95);                                       // novo episódio
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(5));
        await Passo(ctx, cpu: 95);                                       // dispara; cooldown de 30 min já passou
        Assert.Equal(2, CpuEnviados());

        static Task Passo(Ctx c, double cpu) => c.Motor.AvaliarSnapshotAsync(Snap(c.Relogio.AgoraUtc, cpu: cpu));
    }

    // ------------------------------------------------------------------ desativação e críticos

    [Fact]
    public async Task CriticoNaoPodeSerDesativado_EComumPodeSer()
    {
        using var ctx = new Ctx();

        Assert.False(ctx.Central.DefinirAtivo(TipoAviso.BateriaCritica, ativo: false));
        Assert.Equal(StatusEmissaoAviso.Enviado,
            (await ctx.Central.EmitirAsync(new AvisoSolicitado(TipoAviso.BateriaCritica, "bateria", "Crítica.", SeveridadeAviso.Critico, BaseUtc))).Status);

        Assert.True(ctx.Central.DefinirAtivo(TipoAviso.BateriaBaixa, ativo: false));
        Assert.Equal(StatusEmissaoAviso.DesativadoPeloDono,
            (await ctx.Central.EmitirAsync(new AvisoSolicitado(TipoAviso.BateriaBaixa, "bateria", "Baixa.", SeveridadeAviso.Atencao, BaseUtc))).Status);

        Assert.True(ctx.Central.DefinirAtivo(TipoAviso.BateriaBaixa, ativo: true));
        Assert.Equal(StatusEmissaoAviso.Enviado,
            (await ctx.Central.EmitirAsync(new AvisoSolicitado(TipoAviso.BateriaBaixa, "bateria", "Baixa.", SeveridadeAviso.Atencao, BaseUtc))).Status);
    }

    // ------------------------------------------------------------------ outbox, dono e persistência

    [Fact]
    public async Task Outbox_ReenviaNoProximoCicloAposFalhaDoTelegram()
    {
        using var ctx = new Ctx();
        ctx.Transporte.FalharProximoEnvio = true;

        var resultado = await ctx.Central.EmitirAsync(new AvisoSolicitado(TipoAviso.Carregador, "carregador:conectado", "Carregador conectado.", SeveridadeAviso.Informativo, BaseUtc));

        Assert.Equal(StatusEmissaoAviso.EnfileiradoParaReenvio, resultado.Status);
        Assert.Equal(1, ctx.Central.TamanhoOutbox());
        Assert.Empty(ctx.Mensagens());

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        var enviados = await ctx.Central.DrenarAsync();

        Assert.Equal(1, enviados);
        Assert.Equal(0, ctx.Central.TamanhoOutbox());
        Assert.Equal("Carregador conectado.", Assert.Single(ctx.Mensagens()).TextoPtBr);
    }

    [Fact]
    public async Task Outbox_SobreviveAReinicioDoServico()
    {
        using var ctx = new Ctx();
        ctx.Transporte.FalharProximoEnvio = true;
        await ctx.Central.EmitirAsync(new AvisoSolicitado(TipoAviso.Carregador, "carregador:conectado", "Pendente.", SeveridadeAviso.Informativo, BaseUtc));

        var reiniciado = ctx.NovaCentralMesmoDiretorio();
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        var enviados = await reiniciado.DrenarAsync();

        Assert.Equal(1, enviados);
        Assert.Equal("Pendente.", Assert.Single(ctx.Mensagens()).TextoPtBr);
    }

    [Fact]
    public async Task SemDonoVinculado_NadaSaiParaNinguem_E_AAvisoEsperaVinculo()
    {
        using var ctx = new Ctx();
        ctx.Destino.Destino = null;

        var resultado = await ctx.Central.EmitirAsync(new AvisoSolicitado(TipoAviso.Carregador, "carregador:conectado", "Aguardando dono.", SeveridadeAviso.Informativo, BaseUtc));
        Assert.Equal(StatusEmissaoAviso.EnfileiradoParaReenvio, resultado.Status);
        Assert.Empty(ctx.Mensagens());
        Assert.Equal(0, await ctx.Central.DrenarAsync());
        Assert.Equal(1, ctx.Central.TamanhoOutbox());

        ctx.Destino.Destino = new DestinoAvisoDono("token-sintetico", 42);
        Assert.Equal(1, await ctx.Central.DrenarAsync());
        Assert.Equal(42, Assert.Single(ctx.Mensagens()).ChatId);
    }

    [Fact]
    public void EstadoCorrompido_VaiParaQuarentena_EComecaVazio()
    {
        using var ctx = new Ctx();
        File.WriteAllText(ctx.Repo.CaminhoArquivo, "{ isto nao e json");

        var estado = new RepositorioEstadoAvisos(ctx.Dir, ctx.Relogio).Carregar();

        Assert.Empty(estado.Outbox);
        Assert.Single(Directory.EnumerateFiles(ctx.Dir, "avisos-estado.corrompido-*.json"));
    }

    // ------------------------------------------------------------------ relatórios

    [Fact]
    public async Task RelatorioDiario_NaoDuplicaAposReinicio()
    {
        using var ctx = new Ctx();
        ctx.Relogio.DefinirUtc(new DateTimeOffset(2026, 12, 14, 22, 0, 0, TimeSpan.Zero));

        var primeiro = await ctx.Relatorios.AvaliarAsync();
        Assert.Equal(new[] { TipoAviso.RelatorioDiario }, primeiro);

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(30));
        var reiniciado = ctx.NovoRelatorioMesmoDiretorio();
        Assert.Empty(await reiniciado.AvaliarAsync());

        Assert.Single(ctx.Mensagens());
    }

    [Fact]
    public async Task RelatorioSemanal_SoAosDomingosAs20h_EUmaVez()
    {
        using var ctx = new Ctx();
        ctx.Relogio.DefinirUtc(new DateTimeOffset(2026, 12, 13, 19, 0, 0, TimeSpan.Zero));
        Assert.Empty(await ctx.Relatorios.AvaliarAsync());

        ctx.Relogio.DefinirUtc(new DateTimeOffset(2026, 12, 13, 20, 0, 0, TimeSpan.Zero));
        Assert.Equal(new[] { TipoAviso.RelatorioSemanal }, await ctx.Relatorios.AvaliarAsync());
        Assert.Empty(await ctx.Relatorios.AvaliarAsync());
    }

    [Fact]
    public void Relatorio_MostraAOrigemDeCadaValor_E_IndisponivelNaoVira0()
    {
        var relatorio = new RelatorioPeriodo(
            PeriodoRelatorio.Hoje,
            BaseUtc,
            BaseUtc.AddDays(1),
            "Hoje",
            [
                new IndicadorHistorico("consumo", "Consumo", 1.2, "kWh", OrigemValor.Estimado, null),
                new IndicadorHistorico("autonomia", "Autonomia", null, "h", OrigemValor.Indisponivel, "sem taxa de descarga")
            ],
            [],
            []);

        var texto = RelatoriosAvisos.FormatarRelatorio("Cabeçalho", relatorio);

        Assert.Contains("Consumo: 1,2 kWh [Estimado]", texto);
        Assert.Contains("Autonomia: Indisponível [Indisponível] (sem taxa de descarga)", texto);
        Assert.DoesNotContain("0 h", texto);
    }

    [Fact]
    public async Task ResumoAoDesligar_ViaGerenciadorDeEnergia_EmiteAvisos2e26SoNaExecucao()
    {
        using var ctx = new Ctx();
        var energia = new ControleEnergiaFalso();
        using var gerenciador = new GerenciadorAcoesEnergia(
            energia,
            ctx.Relogio,
            (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct),
            null,
            (contagem, ct) => ctx.AvisarExecucaoAsync(contagem, ct));

        var (resultado, contagem) = await gerenciador.IniciarContagemRegressivaAsync(TipoAcaoEnergiaCritica.Desligar, "equilibrado", false);

        Assert.NotNull(contagem);
        Assert.True(resultado.Sucesso);
        Assert.DoesNotContain(ctx.Historico.Eventos, e => e.Chave == CatalogoAvisos.ChaveHistorico(TipoAviso.Desligando, $"contagem:{contagem!.Id:N}"));

        ctx.Relogio.Avancar(TimeSpan.FromSeconds(30));
        var executada = await gerenciador.ProcessarContagemSeVencidaAsync();

        Assert.NotNull(executada);
        Assert.Contains(ctx.Historico.Eventos, e => e.Chave == CatalogoAvisos.ChaveHistorico(TipoAviso.Desligando, $"contagem:{contagem.Id:N}"));
        Assert.Contains(ctx.Historico.Eventos, e => e.Chave == CatalogoAvisos.ChaveHistorico(TipoAviso.ResumoAoDesligar, "ao-desligar"));
        Assert.Equal(1, energia.ChamadasDesligar);
    }

    // ------------------------------------------------------------------ helpers e fakes

    internal static SnapshotSistema Snap(
        DateTimeOffset t,
        double cpu = 20,
        double ram = 50,
        double temp = 60,
        double livreGb = 200,
        double nivel = 80,
        bool carregador = true,
        double? watts = null,
        double? capAtual = null,
        double? capOrig = null,
        bool internet = true,
        string? wifi = null)
    {
        var desempenho = new DesempenhoSistema(
            ValorTelemetria<double>.Medido(cpu, "%"),
            ValorTelemetria<double>.Indisponivel(null, "%"),
            ValorTelemetria<string>.Indisponivel(null),
            ValorTelemetria<double>.Indisponivel(null, "GB"),
            ValorTelemetria<double>.Indisponivel(null, "GB"),
            ValorTelemetria<double>.Medido(ram, "%"),
            ValorTelemetria<double>.Medido(livreGb, "GB"),
            ValorTelemetria<double>.Indisponivel(null, "GB"),
            ValorTelemetria<double>.Medido(60, "%"),
            ValorTelemetria<string>.Indisponivel(null),
            ValorTelemetria<TimeSpan>.Indisponivel(null),
            [],
            ValorTelemetria<int>.Indisponivel(null));

        var bateria = new BateriaSistema(
            ValorTelemetria<double>.Medido(nivel, "%"),
            ValorTelemetria<bool>.Medido(carregador),
            ValorTelemetria<bool>.Indisponivel(null),
            ValorTelemetria<int>.Indisponivel(null),
            capOrig is null ? ValorTelemetria<double>.Indisponivel(null, "mWh") : ValorTelemetria<double>.Medido(capOrig.Value, "mWh"),
            capAtual is null ? ValorTelemetria<double>.Indisponivel(null, "mWh") : ValorTelemetria<double>.Medido(capAtual.Value, "mWh"),
            ValorTelemetria<double>.Indisponivel(null, "mWh"),
            ValorTelemetria<double>.Indisponivel(null, "%"),
            watts is null ? ValorTelemetria<double>.Indisponivel(null, "W") : ValorTelemetria<double>.Medido(watts.Value, "W"),
            ValorTelemetria<double>.Indisponivel(null, "W"),
            ValorTelemetria<TimeSpan>.Indisponivel(null));

        var termico = new TermicoSistema(
            ValorTelemetria<double>.Medido(temp, "°C"),
            ValorTelemetria<double>.Indisponivel(null, "°C"),
            ValorTelemetria<double>.Indisponivel(null, "°C"),
            ValorTelemetria<double>.Indisponivel(null, "°C"),
            []);

        var rede = new RedeSistema(
            ValorTelemetria<bool>.Medido(internet),
            ValorTelemetria<bool>.Medido(wifi is not null),
            wifi is null ? ValorTelemetria<string>.Indisponivel(null) : ValorTelemetria<string>.Medido(wifi),
            ValorTelemetria<string>.Indisponivel(null),
            ValorTelemetria<double>.Indisponivel(null, "Mbps"),
            ValorTelemetria<double>.Indisponivel(null, "kbps"),
            ValorTelemetria<double>.Indisponivel(null, "kbps"),
            ValorTelemetria<int>.Indisponivel(null, "%"));

        var samsung = new SamsungSistema(
            ValorTelemetria<bool>.Indisponivel(null),
            ValorTelemetria<int>.Indisponivel(null, "%"),
            ValorTelemetria<string>.Indisponivel(null),
            ValorTelemetria<bool>.Indisponivel(null));

        return new SnapshotSistema(t, desempenho, bateria, termico, rede, samsung, []);
    }

    private sealed class Ctx : IDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "n7-avisos-" + Guid.NewGuid().ToString("N"));
        public RelogioFalso Relogio { get; } = new(BaseUtc);
        public TransporteComFalhaControlada Transporte { get; }
        public DestinoFalso Destino { get; } = new();
        public HistoricoFalso Historico { get; } = new();
        public AnaliticoFalso Analitico { get; } = new();
        public RepositorioEstadoAvisos Repo { get; }
        public RepositorioHeartbeatAvisos Heartbeat { get; }
        public CentralAvisos Central { get; private set; }
        public MotorAvisosTelemetria Motor { get; private set; }
        public CicloVidaAvisos Ciclo { get; private set; }
        public RelatoriosAvisos Relatorios { get; private set; }

        /// <summary>Mesmo caminho de produção do serviço: encerramento limpo, depois os avisos 2/3 e 26 na execução.</summary>
        public async Task AvisarExecucaoAsync(ContagemEnergiaPendente contagem, CancellationToken ct)
        {
            Ciclo.MarcarEncerramentoLimpo();
            await Ciclo.NotificarContagemExecutadaAsync(contagem, ct);
            await Relatorios.EmitirResumoAoDesligarAsync(contagem.Resumo, ct);
        }

        public Ctx()
        {
            Directory.CreateDirectory(Dir);
            Transporte = new TransporteComFalhaControlada(new TransporteTelegramSimulado());
            Repo = new RepositorioEstadoAvisos(Dir, Relogio);
            Heartbeat = new RepositorioHeartbeatAvisos(Dir);
            Central = new CentralAvisos(Relogio, Repo, Destino, Transporte, Historico);
            Motor = new MotorAvisosTelemetria(Relogio, Central, Historico, Repo, null, () => TimeZoneInfo.Utc);
            Ciclo = new CicloVidaAvisos(Relogio, Repo, Heartbeat, Central, () => TimeZoneInfo.Utc);
            Relatorios = new RelatoriosAvisos(Relogio, Repo, Central, Analitico, () => TimeZoneInfo.Utc);
        }

        public IReadOnlyList<(long ChatId, string TextoPtBr)> Mensagens() => Transporte.ObterEnviadas();

        public CentralAvisos NovaCentralMesmoDiretorio()
        {
            var repo = new RepositorioEstadoAvisos(Dir, Relogio);
            Central = new CentralAvisos(Relogio, repo, Destino, Transporte, Historico);
            return Central;
        }

        public RelatoriosAvisos NovoRelatorioMesmoDiretorio()
        {
            var repo = new RepositorioEstadoAvisos(Dir, Relogio);
            var central = new CentralAvisos(Relogio, repo, Destino, Transporte, Historico);
            return new RelatoriosAvisos(Relogio, repo, central, Analitico, () => TimeZoneInfo.Utc);
        }

        public void SementarUltimoSinal(DateTimeOffset ultimoSinal)
        {
            Heartbeat.Gravar(new HeartbeatAvisos(ultimoSinal, null));
        }

        public ContagemEnergiaPendente Contagem(TipoAcaoEnergiaCritica acao) => new(
            Guid.NewGuid(), acao, Relogio.AgoraUtc, Relogio.AgoraUtc.AddSeconds(30),
            Resumo(), false, false);

        public ResumoPreDesligamento Resumo() => new(
            "equilibrado", false, true, 80, "Alimentação: na tomada; bateria: 80%.");

        public AlertaMonitoramentoAplicativo Alerta(string codigo) => new(
            AplicativoSessaoAutorizado.T3Code, codigo, $"Mensagem do alerta {codigo}.", Relogio.AgoraUtc);

        public ProcessoAutorizadoEmExecucao Processo(double cpu) => new(
            AplicativoSessaoAutorizado.T3Code, 1234, "t3code", true, cpu, 100.0, null);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Dir))
                {
                    Directory.Delete(Dir, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    internal sealed class DestinoFalso : IDestinoAvisosDono
    {
        public DestinoAvisoDono? Destino { get; set; } = new("token-sintetico", 42);

        public Task<DestinoAvisoDono?> ObterAsync(CancellationToken cancellationToken = default) => Task.FromResult(Destino);
    }

    internal sealed class HistoricoFalso : IRepositorioHistorico
    {
        public List<EventoHistorico> Eventos { get; } = [];
        public PontoSerie[] SerieBaseline { get; set; } = [];

        public Task RegistrarAmostrasAsync(IReadOnlyList<AmostraHistorico> amostras, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RegistrarEventoAsync(EventoHistorico evento, CancellationToken cancellationToken = default)
        {
            Eventos.Add(evento);
            return Task.CompletedTask;
        }

        public Task<SerieHistorico> ObterSerieAsync(MetricaHistorico metrica, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(new SerieHistorico(metrica, metrica.ToString(), "W", metrica == MetricaHistorico.PotenciaWatts ? SerieBaseline : []));

        public Task<IReadOnlyDictionary<MetricaHistorico, SerieHistorico>> ObterSeriesAsync(
            IReadOnlyCollection<MetricaHistorico> metricas,
            DateTimeOffset inicioUtc,
            DateTimeOffset fimUtc,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyDictionary<MetricaHistorico, SerieHistorico> resultado = metricas
                .Distinct()
                .ToDictionary(m => m, m => new SerieHistorico(m, m.ToString(), "W", m == MetricaHistorico.PotenciaWatts ? SerieBaseline : []));
            return Task.FromResult(resultado);
        }

        public Task<IReadOnlyList<EventoHistorico>> ObterEventosAsync(DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<EventoHistorico>>(Eventos.ToArray());

        public Task<IReadOnlyList<EventoHistorico>> ObterEventosRecentesPorCategoriaAsync(string categoria, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, int limite, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<EventoHistorico>>(
                Eventos
                    .Where(e => e.Categoria == categoria && e.InstanteUtc >= inicioUtc && e.InstanteUtc < fimUtc)
                    .OrderByDescending(e => e.InstanteUtc)
                    .Take(limite)
                    .ToArray());

        public Task<IReadOnlyList<ResumoDiario>> ObterResumosDiariosAsync(DateOnly inicio, DateOnly fim, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ResumoDiario>>([]);

        public Task<IReadOnlyList<ResumoMensal>> ObterResumosMensaisAsync(int anoInicio, int mesInicio, int anoFim, int mesFim, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ResumoMensal>>([]);

        public Task<ResultadoManutencaoHistorico> ConsolidarEExpurgarAsync(DateTimeOffset agoraUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(new ResultadoManutencaoHistorico(0, 0, 0));
    }

    internal sealed class AnaliticoFalso : IAnaliticoHistorico
    {
        public Task<RelatorioPeriodo> GerarRelatorioAsync(PeriodoRelatorio periodo, CancellationToken cancellationToken = default)
            => Task.FromResult(new RelatorioPeriodo(
                periodo,
                BaseUtc.AddDays(-1),
                BaseUtc,
                periodo.ToString(),
                [new IndicadorHistorico("consumo", "Consumo", 1.2, "kWh", OrigemValor.Estimado, null)],
                [],
                []));

        public Task<SeriePeriodo> ObterSeriePeriodoAsync(PeriodoRelatorio periodo, MetricaHistorico metrica, CancellationToken cancellationToken = default)
            => Task.FromResult(new SeriePeriodo(
                periodo,
                BaseUtc.AddDays(-1),
                BaseUtc,
                periodo.ToString(),
                new SerieHistorico(metrica, CatalogoHistorico.NomePtBr(metrica), CatalogoHistorico.Unidade(metrica), [])));

        public Task<ResumoEnergiaHoje> ObterResumoEnergiaHojeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ResumoEnergiaHoje(
                BaseUtc.AddDays(-1),
                BaseUtc,
                new IndicadorHistorico("consumo_kwh", "Consumo da bateria no período", 1.2, "kWh", OrigemValor.Estimado, null),
                new IndicadorHistorico("custo_reais", "Custo estimado", 0.96, "R$", OrigemValor.Estimado, null)));
    }

    /// <summary>Transporte que grava envios em <see cref="TransporteTelegramSimulado"/> e pode falhar sob comando.</summary>
    private sealed class TransporteComFalhaControlada(TransporteTelegramSimulado simulado) : ITransporteTelegram
    {
        public Task<long> EnviarMensagemComBotoesRetornandoIdAsync(string tokenBot, long chatId, string textoPtBr, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline, CancellationToken cancellationToken = default)
            => _simulado.EnviarMensagemComBotoesRetornandoIdAsync(tokenBot, chatId, textoPtBr, botoesInline, cancellationToken);

        public Task EditarMensagemComBotoesAsync(string tokenBot, long chatId, long mensagemId, string textoPtBr, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline, CancellationToken cancellationToken = default)
            => _simulado.EditarMensagemComBotoesAsync(tokenBot, chatId, mensagemId, textoPtBr, botoesInline, cancellationToken);

        public Task FixarMensagemAsync(string tokenBot, long chatId, long mensagemId, CancellationToken cancellationToken = default)
            => _simulado.FixarMensagemAsync(tokenBot, chatId, mensagemId, cancellationToken);

        private readonly TransporteTelegramSimulado _simulado = simulado;
        private readonly List<(long ChatId, string TextoPtBr)> _enviadas = [];

        public bool FalharProximoEnvio { get; set; }

        public IReadOnlyList<(long ChatId, string TextoPtBr)> ObterEnviadas() => [.. _enviadas];

        public Task EnviarMensagemAsync(string tokenBot, long chatId, string textoPtBr, CancellationToken cancellationToken = default)
        {
            if (FalharProximoEnvio)
            {
                FalharProximoEnvio = false;
                throw new InvalidOperationException("Falha simulada no envio ao Telegram.");
            }

            _enviadas.Add((chatId, textoPtBr));
            return _simulado.EnviarMensagemAsync(tokenBot, chatId, textoPtBr, cancellationToken);
        }

        public Task<IdentidadeBotTelegram> ObterIdentidadeBotAsync(string tokenBot, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Não usado pela central de avisos.");

        public Task EnviarMensagemComBotoesAsync(string tokenBot, long chatId, string textoPtBr, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Não usado pela central de avisos.");

        public Task ResponderCallbackAsync(string tokenBot, string callbackId, string? textoAvisoPtBr, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Não usado pela central de avisos.");

        public Task<IReadOnlyList<AtualizacaoTelegram>> ReceberAtualizacoesAsync(string tokenBot, long offset, TimeSpan timeoutLongPolling, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Não usado pela central de avisos.");

        public Task EnviarFotoAsync(string tokenBot, long chatId, byte[] png, string legendaPtBr, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Não usado pela central de avisos.");

        public Task EnviarDocumentoAsync(string tokenBot, long chatId, byte[] conteudo, string nomeArquivo, string legendaPtBr, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Não usado pela central de avisos.");
    }

    /// <summary>Controle de energia falso: nenhuma ação real de energia é executada nos testes.</summary>
    internal sealed class ControleEnergiaFalso : IControleEnergia
    {
        public int ChamadasDesligar { get; private set; }

        public Task<EstadoEnergiaSistema> ConsultarEstadoEnergiaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new EstadoEnergiaSistema(null, null, EstadoTampa.Aberta, null, false, true, 80, true));

        public Task<bool> ConsultarDisponibilidadeHibernacaoAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task<ResultadoOperacaoEnergia> DefinirAcaoTampaAsync(TipoAlimentacao alimentacao, AcaoTampa acao, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ResultadoOperacaoEnergia> AplicarPlanoEnergiaAsync(PlanoEnergiaBase plano, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ResultadoOperacaoEnergia> SuspenderAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ResultadoOperacaoEnergia> HibernarAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ResultadoOperacaoEnergia> ReiniciarAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ResultadoOperacaoEnergia> DesligarAsync(CancellationToken cancellationToken = default)
        {
            ChamadasDesligar++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("simulado"));
        }
    }
}
