using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Telegram;
using NotebookBot.Core.Telemetria;
using NotebookBot.Service.Avisos;
using NotebookBot.Service.Telemetria;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// Regressões da auditoria CP7 da central de avisos (N7 P2, decisões N7.1). Cada item tem teste que falharia antes.
/// Relógio falso, transporte simulado, histórico em memória e energia falsa. Nenhum dado real de máquina,
/// energia, rede ou Telegram é usado. Pastas temporárias são apagadas ao fim.
/// </summary>
public sealed class N7CorrecoesAvisosTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);

    // ------------------------------------------------------------------ 1. eventos de energia (4 e 5)

    [Fact]
    public async Task FonteFalsa_SuspensaoEmiteAviso4_RetomadaEmiteAviso5ComTempoSuspenso()
    {
        using var ctx = new CtxC();
        var fonte = new FonteEnergiaFalsa();
        using var cts = new CancellationTokenSource();
        var tarefa = new AssinanteEventosEnergiaAvisos(fonte, ctx.Ciclo).ExecutarAsync(cts.Token);

        fonte.DispararSuspensao();
        await Esperar(() => ctx.Transporte.Enviados.Any(t => t.Contains("suspenso ou hibernado")));
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(30));
        fonte.DispararRetomada();
        await Esperar(() => ctx.Transporte.Enviados.Any(t => t.Contains("retomou")));

        cts.Cancel();
        await tarefa;
        var retorno = Assert.Single(ctx.Transporte.Enviados, t => t.Contains("retomou"));
        Assert.Contains("Tempo suspenso: 30 min", retorno);
    }

    [Fact]
    public async Task RetomadasDuplicadas_GeramSoUmAviso5()
    {
        using var ctx = new CtxC();
        var fonte = new FonteEnergiaFalsa();
        using var cts = new CancellationTokenSource();
        var tarefa = new AssinanteEventosEnergiaAvisos(fonte, ctx.Ciclo).ExecutarAsync(cts.Token);

        fonte.DispararSuspensao();
        fonte.DispararSuspensao();
        await Esperar(() => ctx.Transporte.Enviados.Count >= 1);
        fonte.DispararRetomada();
        fonte.DispararRetomada();
        fonte.DispararRetomada();
        await Esperar(() => ctx.Transporte.Enviados.Count >= 2);
        await Task.Delay(100);

        cts.Cancel();
        await tarefa;
        Assert.Equal(2, ctx.Transporte.Enviados.Count);
        Assert.Single(ctx.Transporte.Enviados, t => t.Contains("suspenso ou hibernado"));
        Assert.Single(ctx.Transporte.Enviados, t => t.Contains("retomou"));
    }

    // ------------------------------------------------------------------ 2. consumo anormal fecha a janela

    [Fact]
    public async Task ConsumoAnormal_FechaJanelaComIntervalosIrregulares()
    {
        using var ctx = new CtxC();
        ctx.Historico.SerieBaseline = BaselineDe(10.0);
        var inicio = ctx.Relogio.AgoraUtc;
        var intervalos = new[] { 27, 33, 31 };
        var i = 0;

        await ctx.Motor.AvaliarSnapshotAsync(AuxiliaresAvisosTeste.Snap(ctx.Relogio.AgoraUtc, carregador: false, nivel: 70, watts: 25));
        while (ctx.Relogio.AgoraUtc - inicio < TimeSpan.FromMinutes(9))
        {
            ctx.Relogio.Avancar(TimeSpan.FromSeconds(intervalos[i++ % intervalos.Length]));
            await ctx.Motor.AvaliarSnapshotAsync(AuxiliaresAvisosTeste.Snap(ctx.Relogio.AgoraUtc, carregador: false, nivel: 70, watts: 25));
        }

        Assert.DoesNotContain(ctx.Transporte.Enviados, t => t.Contains("Consumo anormal"));

        while (ctx.Relogio.AgoraUtc - inicio < TimeSpan.FromMinutes(10.5))
        {
            ctx.Relogio.Avancar(TimeSpan.FromSeconds(intervalos[i++ % intervalos.Length]));
            await ctx.Motor.AvaliarSnapshotAsync(AuxiliaresAvisosTeste.Snap(ctx.Relogio.AgoraUtc, carregador: false, nivel: 70, watts: 25));
        }

        Assert.Single(ctx.Transporte.Enviados, t => t.Contains("Consumo anormal"));
    }

    [Fact]
    public async Task ConsumoAnormal_LacunaDeDoisMinutos_ReiniciaAJanela()
    {
        using var ctx = new CtxC();
        ctx.Historico.SerieBaseline = BaselineDe(10.0);

        for (var k = 0; k < 12; k++)                    // 6 min contínuos, amostra a cada 30 s
        {
            await ctx.Motor.AvaliarSnapshotAsync(AuxiliaresAvisosTeste.Snap(ctx.Relogio.AgoraUtc, carregador: false, nivel: 70, watts: 25));
            ctx.Relogio.Avancar(TimeSpan.FromSeconds(30));
        }

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(3));  // lacuna de 3 min sem amostra

        for (var k = 0; k < 12; k++)                    // mais 6 min: a janela nova não chega a 10 min
        {
            await ctx.Motor.AvaliarSnapshotAsync(AuxiliaresAvisosTeste.Snap(ctx.Relogio.AgoraUtc, carregador: false, nivel: 70, watts: 25));
            ctx.Relogio.Avancar(TimeSpan.FromSeconds(30));
        }

        Assert.DoesNotContain(ctx.Transporte.Enviados, t => t.Contains("Consumo anormal"));
    }

    // ------------------------------------------------------------------ 3. críticos não se perdem

    [Fact]
    public async Task Critico_UsaCooldownDoCatalogoMesmoQueOChamadorInformeOutraSeveridade()
    {
        using var ctx = new CtxC();
        var aviso = new AvisoSolicitado(TipoAviso.BateriaCritica, "bateria-x", "Bateria crítica.", SeveridadeAviso.Informativo, BaseUtc);
        Assert.Equal(StatusEmissaoAviso.Enviado, (await ctx.Central.EmitirAsync(aviso)).Status);

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(15));
        var segunda = await ctx.Central.EmitirAsync(aviso with { OcorridoEmUtc = ctx.Relogio.AgoraUtc });

        Assert.Equal(StatusEmissaoAviso.Enviado, segunda.Status);
    }

    [Fact]
    public async Task Motor_EpisodioNaoTravaQuandoCentralSuprime()
    {
        using var ctx = new CtxC();
        var cpuChamadas = 0;
        var central = new CentralRoteirizada((aviso, _) =>
        {
            if (aviso.Tipo != TipoAviso.CpuAltaProlongada)
            {
                return new ResultadoEmissaoAviso(StatusEmissaoAviso.Enviado, null);
            }

            cpuChamadas++;
            return new ResultadoEmissaoAviso(
                cpuChamadas == 1 ? StatusEmissaoAviso.SuprimidoPorCooldown : StatusEmissaoAviso.Enviado, null);
        });
        var motor = new MotorAvisosTelemetria(ctx.Relogio, central, ctx.Historico, ctx.Repo, null, () => TimeZoneInfo.Utc, ctx.Logs.Add);

        for (var k = 0; k < 12; k++)
        {
            await motor.AvaliarSnapshotAsync(AuxiliaresAvisosTeste.Snap(ctx.Relogio.AgoraUtc, cpu: 95));
            ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        }

        // Primeira chamada de CPU suprimida: o episódio não travou. A seguinte é aceita: trava, sem novas chamadas.
        Assert.Equal(2, cpuChamadas);
    }

    [Fact]
    public async Task Lote_CriticoPrimeiro_ExcecaoDeUmDisparoNaoDerrubaOsDemais()
    {
        using var ctx = new CtxC();
        var central = new CentralRoteirizada((aviso, _) =>
        {
            if (aviso.Tipo == TipoAviso.BateriaBaixa)
            {
                throw new InvalidOperationException("falha simulada do aviso 8");
            }

            return new ResultadoEmissaoAviso(StatusEmissaoAviso.Enviado, null);
        });
        var motor = new MotorAvisosTelemetria(ctx.Relogio, central, ctx.Historico, ctx.Repo, null, () => TimeZoneInfo.Utc, ctx.Logs.Add);

        await motor.AvaliarSnapshotAsync(AuxiliaresAvisosTeste.Snap(ctx.Relogio.AgoraUtc, carregador: false, nivel: 50));
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        await motor.AvaliarSnapshotAsync(AuxiliaresAvisosTeste.Snap(ctx.Relogio.AgoraUtc, carregador: false, nivel: 9));

        Assert.Equal(TipoAviso.BateriaCritica, central.Recebidos[0].Tipo);
        Assert.Contains(central.Recebidos, r => r.Tipo == TipoAviso.BateriaBaixa);
        Assert.Contains(ctx.Logs, l => l.Contains("aviso 8") && l.Contains("InvalidOperationException") && !l.Contains("falha simulada"));
    }

    // ------------------------------------------------------------------ 4. estado corrompido

    [Fact]
    public async Task EstadoCorrompido_QuarentenaEAvisoReinicioNoProximoStart()
    {
        using var ctx = new CtxC();
        File.WriteAllText(ctx.Repo.CaminhoArquivo, "{ isto nao e json");

        await ctx.Ciclo.IniciarAsync();

        var aviso23 = Assert.Single(ctx.Transporte.Enviados, t => t.Contains("Estado de avisos reiniciado"));
        Assert.Contains("outbox, cooldowns e tipos desativados foram perdidos", aviso23);
        Assert.Single(Directory.EnumerateFiles(ctx.Dir, "avisos-estado.corrompido-*.json"));
        Assert.Contains(ctx.Logs, l => l.Contains("quarentena"));
        Assert.False(ctx.Repo.Carregar().ReinicioPorQuarentenaPendente);
    }

    [Fact]
    public void VersaoFutura_VaiParaQuarentenaEmVezDeSerLida()
    {
        using var ctx = new CtxC();
        File.WriteAllText(ctx.Repo.CaminhoArquivo, JsonSerializer.Serialize(EstadoAvisosComVersao(99)));

        var estado = ctx.Repo.Carregar();

        Assert.True(estado.ReinicioPorQuarentenaPendente);
        Assert.Single(Directory.EnumerateFiles(ctx.Dir, "avisos-estado.corrompido-*.json"));
    }

    [Fact]
    public void Quarentenas_NoMaximoCinco()
    {
        using var ctx = new CtxC();
        for (var k = 0; k < 7; k++)
        {
            // Repositório novo a cada rodada: o cache em memória do mesmo objeto não relê o arquivo.
            File.WriteAllText(ctx.Repo.CaminhoArquivo, "{ corrompido");
            new RepositorioEstadoAvisos(ctx.Dir, ctx.Relogio).Carregar();
            ctx.Relogio.Avancar(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(5, Directory.EnumerateFiles(ctx.Dir, "avisos-estado.corrompido-*.json").Count());
    }

    // ------------------------------------------------------------------ 5. outbox

    [Fact]
    public async Task Outbox_LimiteDe200_DescartaNaoCriticoMaisAntigo()
    {
        using var ctx = new CtxC();
        ctx.Transporte.Falha = _ => new InvalidOperationException("sem rede");

        for (var i = 0; i <= CatalogoAvisos.LimiteOutbox; i++)
        {
            await ctx.Central.EmitirAsync(new AvisoSolicitado(TipoAviso.Ligado, $"k{i}", $"m{i}", SeveridadeAviso.Informativo, BaseUtc));
        }

        Assert.Equal(CatalogoAvisos.LimiteOutbox, ctx.Central.TamanhoOutbox());
        Assert.DoesNotContain(ctx.Repo.Carregar().Outbox, i => i.MensagemPtBr == "m0");
        Assert.Contains(ctx.Logs, l => l.Contains("descartado(s), não críticos primeiro"));
    }

    [Fact]
    public async Task Outbox_Mais24h_DescartaNaoCriticoEPreservaCriticoComPrefixoAtrasado()
    {
        using var ctx = new CtxC();
        ctx.Transporte.Falha = _ => new InvalidOperationException("sem rede");
        await ctx.Central.EmitirAsync(new AvisoSolicitado(TipoAviso.Carregador, "carregador:x", "Carregador antigo.", SeveridadeAviso.Informativo, BaseUtc));
        await ctx.Central.EmitirAsync(new AvisoSolicitado(TipoAviso.BateriaCritica, "bateria-x", "Bateria crítica antiga.", SeveridadeAviso.Critico, BaseUtc));
        Assert.Equal(2, ctx.Central.TamanhoOutbox());

        ctx.Relogio.Avancar(TimeSpan.FromHours(25));
        ctx.Transporte.Falha = null;
        var enviados = await ctx.Central.DrenarAsync();

        Assert.Equal(1, enviados);
        Assert.Equal(0, ctx.Central.TamanhoOutbox());
        Assert.Contains(ctx.Logs, l => l.Contains("mais de 24 h descartado"));
        var enviado = Assert.Single(ctx.Transporte.Enviados);
        Assert.Matches(new Regex(@"^\[atrasado \d{2}:\d{2}\] Bateria crítica antiga\."), enviado);
    }

    [Fact]
    public async Task ErroPermanente400_RemoveAposTresTentativas()
    {
        using var ctx = new CtxC();
        ctx.Transporte.Falha = _ => new HttpRequestException("recusado", null, HttpStatusCode.BadRequest);
        await ctx.Central.EmitirAsync(new AvisoSolicitado(TipoAviso.Carregador, "carregador:erro", "Recusado.", SeveridadeAviso.Informativo, BaseUtc));
        Assert.Equal(1, ctx.Central.TamanhoOutbox());

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        await ctx.Central.DrenarAsync();
        Assert.Equal(1, ctx.Central.TamanhoOutbox());

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(2));
        await ctx.Central.DrenarAsync();

        Assert.Equal(0, ctx.Central.TamanhoOutbox());
        Assert.Contains(ctx.Logs, l => l.Contains("erro permanente") && l.Contains("HTTP 400"));
    }

    [Fact]
    public async Task Backoff_EsperaOItemAteAProximaTentativaVencida()
    {
        using var ctx = new CtxC();
        var tentativas = 0;
        ctx.Transporte.Falha = _ => { tentativas++; return new InvalidOperationException("sem rede"); };
        await ctx.Central.EmitirAsync(new AvisoSolicitado(TipoAviso.Carregador, "carregador:bk", "Backoff.", SeveridadeAviso.Informativo, BaseUtc));
        Assert.Equal(1, tentativas);

        ctx.Relogio.Avancar(TimeSpan.FromSeconds(30));
        await ctx.Central.DrenarAsync();
        Assert.Equal(1, tentativas);                       // ainda dentro do 1 min de backoff

        ctx.Relogio.Avancar(TimeSpan.FromSeconds(31));
        await ctx.Central.DrenarAsync();
        Assert.Equal(2, tentativas);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 8)]
    [InlineData(5, 16)]
    [InlineData(6, 30)]
    [InlineData(9, 30)]
    public void Backoff_CresceExponencialmenteAte30Minutos(int tentativas, int minutosEsperados)
        => Assert.Equal(TimeSpan.FromMinutes(minutosEsperados), CatalogoAvisos.Backoff(tentativas));

    [Fact]
    public async Task Drenar_NaoSegura_OLockDuranteOEnvioHttp()
    {
        using var ctx = new CtxC();
        var portao = new TaskCompletionSource();
        var chamadas = 0;
        ctx.Transporte.Falha = _ => chamadas++ == 0 ? new InvalidOperationException("sem rede") : null;
        ctx.Transporte.AntesDeEnviar = async () =>
        {
            if (Interlocked.Increment(ref chamadas) == 2)
            {
                await portao.Task;
            }
        };
        await ctx.Central.EmitirAsync(new AvisoSolicitado(TipoAviso.Carregador, "carregador:lock", "Pendente.", SeveridadeAviso.Informativo, BaseUtc));
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));

        var drenagem = ctx.Central.DrenarAsync();
        await Esperar(() => Volatile.Read(ref chamadas) >= 2);

        var emissao = ctx.Central.EmitirAsync(new AvisoSolicitado(TipoAviso.Ligado, "lock-outro", "Novo durante a drenagem.", SeveridadeAviso.Informativo, BaseUtc));
        var terminou = await Task.WhenAny(emissao, Task.Delay(TimeSpan.FromSeconds(5)));

        Assert.Same(emissao, terminou);
        portao.SetResult();
        await drenagem;
    }

    [Fact]
    public async Task Texto_TruncadoEm3500Caracteres()
    {
        using var ctx = new CtxC();
        var longo = new string('a', 5000);

        await ctx.Central.EmitirAsync(new AvisoSolicitado(TipoAviso.Ligado, "longo", longo, SeveridadeAviso.Informativo, BaseUtc));

        var enviado = Assert.Single(ctx.Transporte.Enviados);
        Assert.Equal(CatalogoAvisos.LimiteCaracteresMensagem, enviado.Length);
        Assert.EndsWith("…", enviado);
    }

    // ------------------------------------------------------------------ 6. falso positivo do aviso 6

    [Fact]
    public async Task EncerramentoLimpo_MarcadoAntesDaAcaoDeEnergiaQueOBotPediu()
    {
        using var ctx = new CtxC();
        var energia = new ControleEnergiaObservador(() => ctx.Heartbeat.Carregar().EncerramentoLimpoUtc is not null);
        using var gerenciador = new GerenciadorAcoesEnergia(
            energia,
            ctx.Relogio,
            (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct),
            null,
            (contagem, ct) => ctx.AvisarExecucaoAsync(contagem, ct));

        await gerenciador.IniciarContagemRegressivaAsync(TipoAcaoEnergiaCritica.Desligar, "equilibrado", false);
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(30));
        await gerenciador.ProcessarContagemSeVencidaAsync();

        Assert.True(energia.MarcadoNoMomentoDaAcao);
    }

    [Fact]
    public async Task ContagemCancelada_NaoEmiteNadaNemGravaMarcador()
    {
        using var ctx = new CtxC();
        var energia = new ControleEnergiaObservador(() => false);
        using var gerenciador = new GerenciadorAcoesEnergia(
            energia,
            ctx.Relogio,
            (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct),
            null,
            (contagem, ct) => ctx.AvisarExecucaoAsync(contagem, ct));

        await gerenciador.IniciarContagemRegressivaAsync(TipoAcaoEnergiaCritica.Reiniciar, "equilibrado", false);
        Assert.True(gerenciador.CancelarContagem().Sucesso);
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(30));
        await gerenciador.ProcessarContagemSeVencidaAsync();

        Assert.Equal(0, energia.Acoes);
        Assert.Empty(ctx.Transporte.Enviados);
        Assert.Null(ctx.Heartbeat.Carregar().EncerramentoLimpoUtc);
    }

    [Fact]
    public async Task CicloVidaAvisosWorker_StopAsyncMarcaEncerramentoLimpo_ENaoGeraSeisNoProximoStart()
    {
        using var ctx = new CtxC();
        var worker = new CicloVidaAvisosWorker(NullLogger<CicloVidaAvisosWorker>.Instance, ctx.Relogio, ctx.Ciclo, ctx.Relatorios, ctx.Central);

        await worker.StartAsync(CancellationToken.None);
        await Esperar(() => ctx.Heartbeat.Carregar().UltimoSinalUtc is not null);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(5));
        await worker.StopAsync(CancellationToken.None);

        Assert.NotNull(ctx.Heartbeat.Carregar().EncerramentoLimpoUtc);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(5));
        var novoCiclo = new CicloVidaAvisos(ctx.Relogio, ctx.Repo, ctx.Heartbeat, ctx.Central, () => TimeZoneInfo.Utc);
        await novoCiclo.IniciarAsync();
        Assert.DoesNotContain(ctx.Transporte.Enviados, t => t.Contains("Desligamento inesperado"));
    }

    [Fact]
    public async Task LoopDeFalha_SeisRepetidosNaJanelaDoCooldownSaoContidos()
    {
        using var ctx = new CtxC();
        for (var k = 0; k < 3; k++)
        {
            var ciclo = new CicloVidaAvisos(ctx.Relogio, ctx.Repo, ctx.Heartbeat, ctx.Central, () => TimeZoneInfo.Utc);
            await ciclo.IniciarAsync();                  // sem encerramento limpo: 6 inferido a cada start
            ctx.Relogio.Avancar(TimeSpan.FromMinutes(2));
        }

        Assert.Equal(1, ctx.Transporte.Enviados.Count(t => t.Contains("Desligamento inesperado")));
    }

    [Fact]
    public async Task IniciarAsync_NaoGravaNovoCicloSeOSeisNaoForEmitido()
    {
        using var ctx = new CtxC();
        var anterior = BaseUtc.AddMinutes(-30);
        ctx.Heartbeat.Gravar(new HeartbeatAvisos(anterior, null));
        var central = new CentralRoteirizada((_, _) => throw new InvalidOperationException("central indisponível"));
        var ciclo = new CicloVidaAvisos(ctx.Relogio, ctx.Repo, ctx.Heartbeat, central, () => TimeZoneInfo.Utc);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ciclo.IniciarAsync());

        Assert.Equal(anterior, ctx.Heartbeat.Carregar().UltimoSinalUtc);
    }

    // ------------------------------------------------------------------ 7. avisos 2/3/26 só na execução

    [Fact]
    public async Task Reiniciar_EmiteAviso3NaExecucaoComTextoDeReinicio()
    {
        using var ctx = new CtxC();
        var contagem = new ContagemEnergiaPendente(
            Guid.NewGuid(), TipoAcaoEnergiaCritica.Reiniciar, BaseUtc, BaseUtc.AddSeconds(30),
            new ResumoPreDesligamento("equilibrado", false, true, 80, "Resumo."), false, false);

        await ctx.Ciclo.NotificarContagemExecutadaAsync(contagem);

        var texto = Assert.Single(ctx.Transporte.Enviados);
        Assert.Contains("será reiniciado agora", texto);
        Assert.Contains(ctx.Historico.Eventos, e => e.Chave == CatalogoAvisos.ChaveHistorico(TipoAviso.Reiniciando, $"contagem:{contagem.Id:N}"));
    }

    // ------------------------------------------------------------------ 8. relatórios: atrasados e falha do analítico

    [Fact]
    public async Task RelatorioDiario_NaoEnviadoOntem_EEnviadoComoAtrasadoNoDiaSeguinte()
    {
        using var ctx = new CtxC();
        await ctx.Ciclo.IniciarAsync();
        ctx.Transporte.Enviados.Clear();

        ctx.Relogio.DefinirUtc(new DateTimeOffset(2026, 12, 14, 8, 0, 0, TimeSpan.Zero));
        var emitidos = await ctx.Relatorios.AvaliarAsync();

        Assert.Contains(TipoAviso.RelatorioDiario, emitidos);
        var texto = Assert.Single(ctx.Transporte.Enviados, t => t.Contains("Relatório diário"));
        Assert.Contains("(atrasado)", texto);
        Assert.Contains("13/12/2026", texto);
    }

    [Fact]
    public async Task FalhaDoAnalitico_NaoMarca_ATerceiraFalhaEnviaTextoDeFalhaEMarca()
    {
        using var ctx = new CtxC();
        var analitico = new AnaliticoFalhando(falhasAntes: 3);
        var relatorios = new RelatoriosAvisos(ctx.Relogio, ctx.Repo, ctx.Central, analitico, () => TimeZoneInfo.Utc);
        // Segunda-feira 22h: só o diário de hoje é devido (o semanal cai no domingo).
        ctx.Relogio.DefinirUtc(new DateTimeOffset(2026, 12, 14, 22, 0, 0, TimeSpan.Zero));

        Assert.Empty(await relatorios.AvaliarAsync());
        Assert.DoesNotContain("diario:2026-12-14", ctx.Repo.Carregar().RelatoriosEnviados);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        Assert.Empty(await relatorios.AvaliarAsync());
        Assert.Empty(ctx.Transporte.Enviados);

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        Assert.Equal([TipoAviso.RelatorioDiario], await relatorios.AvaliarAsync());

        var texto = Assert.Single(ctx.Transporte.Enviados);
        Assert.Contains("Não foi possível gerar os indicadores após 3 tentativas", texto);
        Assert.Contains("diario:2026-12-14", ctx.Repo.Carregar().RelatoriosEnviados);
    }

    // ------------------------------------------------------------------ 9. classificação estável dos códigos

    [Fact]
    public void ClassificarAutomacao_ChaveEstavelNaoDependeDaMensagem()
    {
        var a = ClassificadorAlertasAvisos.ClassificarAutomacao("automacao_aviso", "agend-1", "Confirme /autorizar x.", BaseUtc);
        var b = ClassificadorAlertasAvisos.ClassificarAutomacao("automacao_aviso", "agend-1", "Texto totalmente diferente.", BaseUtc);

        Assert.Equal(a.Chave, b.Chave);
        Assert.Equal("automacao_aviso|agend-1", a.Chave);
        Assert.Equal(TipoAviso.ConfirmacaoAberturaApp, a.Tipo);
    }

    [Fact]
    public void AgenteSemResposta_ComCodigoReal_EhClassificadoComo22()
    {
        var codigoReal = $"agente_{EstadoTarefaAgente.SemResposta.ToString().ToLowerInvariant()}";
        var alerta = new AlertaMonitoramentoAplicativo(AplicativoSessaoAutorizado.T3Code, codigoReal, "Agente sem resposta.", BaseUtc);

        Assert.Equal("agente_semresposta", codigoReal);
        Assert.Equal(TipoAviso.AppSemResposta, ClassificadorAlertasAvisos.Classificar(alerta).Tipo);
    }

    // ------------------------------------------------------------------ 10. limiares, episódios e persistência

    [Fact]
    public async Task Cpu_NoLimite90_NaoDispara_AcimaDe90_Dispara()
    {
        using var ctx = new CtxC();
        for (var k = 0; k < 7; k++)
        {
            await ctx.Motor.AvaliarSnapshotAsync(AuxiliaresAvisosTeste.Snap(ctx.Relogio.AgoraUtc, cpu: 90));
            ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        }

        Assert.DoesNotContain(ctx.Transporte.Enviados, t => t.Contains("CPU acima"));

        for (var k = 0; k < 7; k++)
        {
            await ctx.Motor.AvaliarSnapshotAsync(AuxiliaresAvisosTeste.Snap(ctx.Relogio.AgoraUtc, cpu: 90.5));
            ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        }

        Assert.Single(ctx.Transporte.Enviados, t => t.Contains("CPU acima"));
    }

    [Fact]
    public async Task LeituraIndisponivelPorMaisDeDoisMinutos_ReiniciaAJanela()
    {
        using var ctx = new CtxC();
        for (var k = 0; k < 4; k++)                       // t0..t3 alto
        {
            await ctx.Motor.AvaliarSnapshotAsync(AuxiliaresAvisosTeste.Snap(ctx.Relogio.AgoraUtc, cpu: 95));
            ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        }

        for (var k = 0; k < 4; k++)                       // t4..t7 CPU indisponível (4 min)
        {
            await ctx.Motor.AvaliarSnapshotAsync(CpuIndisponivel(ctx.Relogio.AgoraUtc));
            ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        }

        for (var k = 0; k < 2; k++)                       // t8..t9 alto de novo: janela recomeça em t8
        {
            await ctx.Motor.AvaliarSnapshotAsync(AuxiliaresAvisosTeste.Snap(ctx.Relogio.AgoraUtc, cpu: 95));
            ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        }

        Assert.DoesNotContain(ctx.Transporte.Enviados, t => t.Contains("CPU acima"));
    }

    [Fact]
    public async Task SsdJaAvisado_NaoRepeteAposReinicioDoServico()
    {
        using var ctx = new CtxC();
        await ctx.Motor.AvaliarSnapshotAsync(AuxiliaresAvisosTeste.Snap(ctx.Relogio.AgoraUtc, livreGb: 10));
        Assert.Single(ctx.Transporte.Enviados, t => t.Contains("Pouco espaço no SSD"));

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(31));     // passou o cooldown: só o episódio persistido impede
        var reiniciado = new MotorAvisosTelemetria(ctx.Relogio, new CentralAvisos(ctx.Relogio, ctx.Repo, ctx.Destino, ctx.Transporte, ctx.Historico),
            ctx.Historico, new RepositorioEstadoAvisos(ctx.Dir, ctx.Relogio), null, () => TimeZoneInfo.Utc);
        await reiniciado.AvaliarSnapshotAsync(AuxiliaresAvisosTeste.Snap(ctx.Relogio.AgoraUtc, livreGb: 10));

        Assert.Single(ctx.Transporte.Enviados, t => t.Contains("Pouco espaço no SSD"));
    }

    [Fact]
    public async Task SaudeDaBateria_GravaNoMaximoUmaVezPorDia()
    {
        using var ctx = new CtxC();
        await ctx.Motor.AvaliarSnapshotAsync(AuxiliaresAvisosTeste.Snap(ctx.Relogio.AgoraUtc, capOrig: 1000, capAtual: 950));
        ctx.Relogio.Avancar(TimeSpan.FromHours(1));
        await ctx.Motor.AvaliarSnapshotAsync(AuxiliaresAvisosTeste.Snap(ctx.Relogio.AgoraUtc, capOrig: 1000, capAtual: 940));
        ctx.Relogio.Avancar(TimeSpan.FromHours(1));
        await ctx.Motor.AvaliarSnapshotAsync(AuxiliaresAvisosTeste.Snap(ctx.Relogio.AgoraUtc, capOrig: 1000, capAtual: 930));

        var hoje = ctx.Repo.Carregar().SaudeBateria;
        var linha = Assert.Single(hoje);
        Assert.Equal(95.0, linha.Percentual, 3);
    }

    // ------------------------------------------------------------------ 11. /avisos

    [Fact]
    public void Avisos_ListaOs26_DesligaNaoCritico_RecusaCritico()
    {
        using var ctx = new CtxC();
        var comando = new ComandosAvisosTelegram(ctx.Central);

        var lista = comando.Processar([]);
        Assert.Equal(26, Regex.Matches(lista, @"^\d{2} ", RegexOptions.Multiline).Count);
        Assert.Contains("08 Bateria baixa — ativo", lista);

        Assert.Contains("desativado", comando.Processar(["off", "8"]));
        Assert.Contains("08 Bateria baixa — desativado", comando.Processar([]));
        Assert.Contains("crítico e não pode ser desativado", comando.Processar(["off", "6"]));
        Assert.Contains("crítico e não pode ser desativado", comando.Processar(["off", "9"]));
        Assert.Contains("crítico e não pode ser desativado", comando.Processar(["off", "13"]));
        Assert.Contains("ativado", comando.Processar(["on", "8"]));
        Assert.Contains("Uso:", comando.Processar(["off", "27"]));
    }

    [Fact]
    public void Avisos_ComandoEhMutavelPeloGateway()
    {
        Assert.True(RoteadorComandosTelegram.EhComandoTextoMutavel("/avisos"));
    }

    // ------------------------------------------------------------------ 12. heartbeat em arquivo próprio

    [Fact]
    public void RegistrarHeartbeat_NaoReescreveOEstadoCompleto()
    {
        using var ctx = new CtxC();
        ctx.Repo.Atualizar(e => e with { Desativados = [TipoAviso.BateriaBaixa] });
        var antes = File.ReadAllText(ctx.Repo.CaminhoArquivo);

        ctx.Ciclo.RegistrarHeartbeat();
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        ctx.Ciclo.RegistrarHeartbeat();

        Assert.Equal(antes, File.ReadAllText(ctx.Repo.CaminhoArquivo));
        Assert.Equal(ctx.Relogio.AgoraUtc, ctx.Heartbeat.Carregar().UltimoSinalUtc);
    }

    // ------------------------------------------------------------------ 13. caminhos de produção

    [Fact]
    public async Task ColetorTelemetriaWorker_MotorECentral_EmitemSsdPeloCaminhoDeProducao()
    {
        using var ctx = new CtxC();
        var agregador = new AgregadorFalso(AuxiliaresAvisosTeste.Snap(ctx.Relogio.AgoraUtc, livreGb: 10));
        var worker = new ColetorTelemetriaWorker(
            NullLogger<ColetorTelemetriaWorker>.Instance, ctx.Relogio, agregador, OpcoesColetaTelemetria.Padrao, ctx.Motor);

        await worker.StartAsync(CancellationToken.None);
        await Esperar(() => ctx.Transporte.Enviados.Any(t => t.Contains("Pouco espaço no SSD")));
        await worker.StopAsync(CancellationToken.None);

        Assert.Single(ctx.Transporte.Enviados, t => t.Contains("Pouco espaço no SSD"));
    }

    // ------------------------------------------------------------------ helpers

    private static async Task Esperar(Func<bool> condicao)
    {
        for (var i = 0; i < 400 && !condicao(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condicao(), "Condição não atingida a tempo.");
    }

    private static SeveridadeAviso Nenhuma => SeveridadeAviso.Informativo;

    private static SerieHistorico SerieBaseline(double watts) => new(MetricaHistorico.PotenciaWatts, "Potência", "W", BaselineDe(watts));

    private static PontoSerie[] BaselineDe(double watts) => Enumerable.Range(0, 10)
        .Select(i => new PontoSerie(BaseUtc.AddDays(-i - 1), watts, OrigemValor.Medido))
        .ToArray();

    private static string EstadoAvisosComVersao(int versao) => JsonSerializer.Serialize(new
    {
        Versao = versao,
        Outbox = Array.Empty<object>(),
        Emissoes = Array.Empty<object>(),
        Desativados = Array.Empty<object>(),
        RelatoriosEnviados = Array.Empty<object>(),
        SaudeBateria = Array.Empty<object>(),
        InicioSessaoUtc = (DateTimeOffset?)null,
        InicioSuspensaoUtc = (DateTimeOffset?)null,
        EpisodiosAvisados = Array.Empty<object>(),
        ReinicioPorQuarentenaPendente = false,
        PrimeiroInicioUtc = (DateTimeOffset?)null
    });

    private static SnapshotSistema CpuIndisponivel(DateTimeOffset t)
    {
        var s = AuxiliaresAvisosTeste.Snap(t, cpu: 95);
        return s with { Desempenho = s.Desempenho with { UsoCpuPercentual = ValorTelemetria<double>.Indisponivel(null, "%") } };
    }

    /// <summary>Contexto próprio dos testes de regressão: pasta temporária, fakes e relógio falso.</summary>
    private sealed class CtxC : IDisposable
    {
        public string Dir { get; } = Path.Combine(Path.GetTempPath(), "n7c-" + Guid.NewGuid().ToString("N"));
        public RelogioFalso Relogio { get; } = new(BaseUtc);
        public TransporteRoteirizado Transporte { get; } = new();
        public AuxiliaresAvisosTeste.DestinoFalso Destino { get; } = new();
        public AuxiliaresAvisosTeste.HistoricoFalso Historico { get; } = new();
        public List<string> Logs { get; } = [];
        public RepositorioEstadoAvisos Repo { get; }
        public RepositorioHeartbeatAvisos Heartbeat { get; }
        public CentralAvisos Central { get; }
        public MotorAvisosTelemetria Motor { get; }
        public CicloVidaAvisos Ciclo { get; }
        public RelatoriosAvisos Relatorios { get; }

        public CtxC()
        {
            Directory.CreateDirectory(Dir);
            Repo = new RepositorioEstadoAvisos(Dir, Relogio, Logs.Add);
            Heartbeat = new RepositorioHeartbeatAvisos(Dir);
            Central = new CentralAvisos(Relogio, Repo, Destino, Transporte, Historico, Logs.Add);
            Motor = new MotorAvisosTelemetria(Relogio, Central, Historico, Repo, null, () => TimeZoneInfo.Utc, Logs.Add);
            Ciclo = new CicloVidaAvisos(Relogio, Repo, Heartbeat, Central, () => TimeZoneInfo.Utc);
            Relatorios = new RelatoriosAvisos(Relogio, Repo, Central, new AuxiliaresAvisosTeste.AnaliticoFalso(), () => TimeZoneInfo.Utc);
        }

        /// <summary>Mesmo caminho do serviço: encerramento limpo, depois avisos 2/3 e 26 na execução da contagem.</summary>
        public async Task AvisarExecucaoAsync(ContagemEnergiaPendente contagem, CancellationToken ct)
        {
            Ciclo.MarcarEncerramentoLimpo();
            await Ciclo.NotificarContagemExecutadaAsync(contagem, ct);
            await Relatorios.EmitirResumoAoDesligarAsync(contagem.Resumo, ct);
        }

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

    /// <summary>Transporte simulado: registra o texto enviado e pode falhar sob roteiro. Sem rede.</summary>
    private sealed class TransporteRoteirizado : ITransporteTelegram
    {
        public Task<long> EnviarMensagemComBotoesRetornandoIdAsync(string tokenBot, long chatId, string textoPtBr, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Não usado neste teste.");

        public Task EditarMensagemComBotoesAsync(string tokenBot, long chatId, long mensagemId, string textoPtBr, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Não usado neste teste.");

        public Task FixarMensagemAsync(string tokenBot, long chatId, long mensagemId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Não usado neste teste.");

        public List<string> Enviados { get; } = [];
        public Func<string, Exception?>? Falha { get; set; }
        public Func<Task>? AntesDeEnviar { get; set; }

        public async Task EnviarMensagemAsync(string tokenBot, long chatId, string textoPtBr, CancellationToken cancellationToken = default)
        {
            if (AntesDeEnviar is { } antes)
            {
                await antes().ConfigureAwait(false);
            }

            var erro = Falha?.Invoke(textoPtBr);
            if (erro is not null)
            {
                throw erro;
            }

            lock (Enviados)
            {
                Enviados.Add(textoPtBr);
            }
        }

        public Task<IdentidadeBotTelegram> ObterIdentidadeBotAsync(string tokenBot, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Não usado pelos testes de avisos.");

        public Task EnviarMensagemComBotoesAsync(string tokenBot, long chatId, string textoPtBr, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Não usado pelos testes de avisos.");

        public Task ResponderCallbackAsync(string tokenBot, string callbackId, string? textoAvisoPtBr, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Não usado pelos testes de avisos.");

        public Task<IReadOnlyList<AtualizacaoTelegram>> ReceberAtualizacoesAsync(string tokenBot, long offset, TimeSpan timeoutLongPolling, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Não usado pelos testes de avisos.");

        public Task EnviarFotoAsync(string tokenBot, long chatId, byte[] png, string legendaPtBr, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Não usado pelos testes de avisos.");

        public Task EnviarDocumentoAsync(string tokenBot, long chatId, byte[] conteudo, string nomeArquivo, string legendaPtBr, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Não usado pelos testes de avisos.");
    }

    /// <summary>Central de teste: responde por roteiro e registra cada aviso recebido.</summary>
    private sealed class CentralRoteirizada(Func<AvisoSolicitado, int, ResultadoEmissaoAviso> responder) : ICentralAvisos
    {
        public List<AvisoSolicitado> Recebidos { get; } = [];

        public Task<ResultadoEmissaoAviso> EmitirAsync(AvisoSolicitado aviso, CancellationToken cancellationToken = default)
        {
            Recebidos.Add(aviso);
            return Task.FromResult(responder(aviso, Recebidos.Count));
        }

        public bool EstaAtivo(TipoAviso tipo) => true;

        public bool DefinirAtivo(TipoAviso tipo, bool ativo) => true;
    }

    /// <summary>Fonte de energia falsa: dispara os eventos sob comando do teste.</summary>
    private sealed class FonteEnergiaFalsa : IFonteEventosEnergiaSistema
    {
        public event Action? Suspendendo;

        public event Action? Retomado;

        public void DispararSuspensao() => Suspendendo?.Invoke();

        public void DispararRetomada() => Retomado?.Invoke();
    }

    /// <summary>Analítico que falha as primeiras vezes e depois devolve um relatório mínimo.</summary>
    private sealed class AnaliticoFalhando(int falhasAntes) : IAnaliticoHistorico
    {
        private int _chamadas;

        public Task<RelatorioPeriodo> GerarRelatorioAsync(PeriodoRelatorio periodo, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _chamadas) <= falhasAntes)
            {
                throw new InvalidOperationException("analítico indisponível (simulado)");
            }

            return Task.FromResult(new RelatorioPeriodo(periodo, BaseUtc.AddDays(-1), BaseUtc, periodo.ToString(), [], [], []));
        }

        public Task<SeriePeriodo> ObterSeriePeriodoAsync(PeriodoRelatorio periodo, MetricaHistorico metrica, CancellationToken cancellationToken = default)
            => Task.FromResult(new SeriePeriodo(periodo, BaseUtc.AddDays(-1), BaseUtc, periodo.ToString(),
                new SerieHistorico(metrica, CatalogoHistorico.NomePtBr(metrica), CatalogoHistorico.Unidade(metrica), [])));

        public Task<ResumoEnergiaHoje> ObterResumoEnergiaHojeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ResumoEnergiaHoje(BaseUtc.AddDays(-1), BaseUtc,
                new IndicadorHistorico("consumo_kwh", "Consumo da bateria no período", null, "kWh", OrigemValor.Indisponivel, null),
                new IndicadorHistorico("custo_reais", "Custo estimado", null, "R$", OrigemValor.Indisponivel, null)));
    }

    /// <summary>Controle de energia falso que registra a ação e o estado do marcador no instante da ação.</summary>
    private sealed class ControleEnergiaObservador(Func<bool> marcadorGravado) : IControleEnergia
    {
        public int Acoes { get; private set; }

        public bool MarcadoNoMomentoDaAcao { get; private set; }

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

        public Task<ResultadoOperacaoEnergia> ReiniciarAsync(CancellationToken cancellationToken = default) => Acao();

        public Task<ResultadoOperacaoEnergia> DesligarAsync(CancellationToken cancellationToken = default) => Acao();

        private Task<ResultadoOperacaoEnergia> Acao()
        {
            Acoes++;
            MarcadoNoMomentoDaAcao = marcadorGravado();
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("simulado"));
        }
    }

    /// <summary>Agregador falso: devolve sempre o mesmo snapshot (sem coleta real).</summary>
    private sealed class AgregadorFalso(SnapshotSistema snapshot) : IAgregadorTelemetria
    {
        public SnapshotSistema? UltimoSnapshot => snapshot;

        public IReadOnlyList<EventoTransicaoTelemetria> HistoricoEventosRecentes => [];

        public Task<SnapshotSistema> ColetarAgoraAsync(CancellationToken cancellationToken = default) => Task.FromResult(snapshot);

        public Task<SnapshotSistema> ObterUltimoSnapshotOuColetarAsync(CancellationToken cancellationToken = default) => Task.FromResult(snapshot);
    }
}
