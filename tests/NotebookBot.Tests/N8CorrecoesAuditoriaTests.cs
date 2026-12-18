using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;
using NotebookBot.Core.Telegram.Painel;
using NotebookBot.Service;
using NotebookBot.Service.Painel;
using NotebookBot.Tray;
using NotebookBot.Tray.Painel.ViewModels;
using NotebookBot.Tray.Temas;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Telemetria;
using NotebookBot.Core.Painel;
using NotebookBot.Tray.Painel;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>Regressões da auditoria independente do CP8 (N8). Cada item tem seu próprio grupo de testes.</summary>
public sealed class N8CorrecoesAuditoriaTests
{
    private static readonly DateTimeOffset InicioUtc = new(2026, 12, 13, 14, 32, 0, TimeSpan.Zero);

    // ---------- Item 1: ícone da bandeja sincronizado por evento, sem timer ----------

    [Fact]
    public async Task Item1_AoConectar_BuscaUmaVezEIconeFicaConectado()
    {
        var cliente = new ClienteCp8Falso(EstadoIconeBandeja.Conectado);
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), new ConfirmadorCp8Falso());
        var sincronizador = new SincronizadorIconeBandeja(contexto);

        await sincronizador.AoConectarAsync();

        Assert.Equal(1, cliente.ChamadasObter);
        Assert.Equal(EstadoIconeBandeja.Conectado, contexto.EstadoIcone);
    }

    [Fact]
    public async Task Item1_PainelInvalidado_ComJanelaEPainelCompactoFechados_BuscaUmaVezEIconeVaiParaAlerta()
    {
        var cliente = new ClienteCp8Falso(EstadoIconeBandeja.Alerta);
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), new ConfirmadorCp8Falso());
        var sincronizador = new SincronizadorIconeBandeja(contexto);

        await sincronizador.AoPainelInvalidadoAsync();

        Assert.Equal(1, cliente.ChamadasObter);
        Assert.Equal(EstadoIconeBandeja.Alerta, contexto.EstadoIcone);
    }

    [Fact]
    public async Task Item1_SemEvento_NenhumaBuscaAoLongoDoTempo()
    {
        var cliente = new ClienteCp8Falso(EstadoIconeBandeja.Conectado);
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), new ConfirmadorCp8Falso());
        _ = new SincronizadorIconeBandeja(contexto);

        await Task.Delay(TimeSpan.FromMilliseconds(150));

        Assert.Equal(0, cliente.ChamadasObter);
        Assert.Equal(EstadoIconeBandeja.SemContato, contexto.EstadoIcone);
    }

    // ---------- Item 2: suspender e hibernar pela contagem cancelável de 30 s ----------

    [Fact]
    public async Task Item2_Suspender_ContagemExecutaSuspensaoSemDesligar()
    {
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: true);
        var concluida = new TaskCompletionSource<ResultadoOperacaoEnergia>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acoes = new GerenciadorAcoesEnergia(energia, new RelogioFalso(InicioUtc), aguardarAsync: (_, _) => Task.CompletedTask);
        acoes.ContagemConcluida += (_, r) => concluida.TrySetResult(r);

        var (resultado, contagem) = await acoes.IniciarContagemRegressivaAsync(TipoAcaoEnergiaCritica.Suspender, "equilibrado", false);

        Assert.True(resultado.Sucesso);
        Assert.NotNull(contagem);
        Assert.Equal(TipoAcaoEnergiaCritica.Suspender, contagem!.Acao);
        await concluida.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, energia.SuspenderChamadas);
        Assert.Equal(0, energia.DesligarChamadas);
        Assert.Equal(0, energia.ReiniciarChamadas);
    }

    [Fact]
    public async Task Item2_Hibernar_ComHibernacaoDisponivel_ContagemExecutaHibernacaoSemDesligar()
    {
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: true);
        var concluida = new TaskCompletionSource<ResultadoOperacaoEnergia>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acoes = new GerenciadorAcoesEnergia(energia, new RelogioFalso(InicioUtc), aguardarAsync: (_, _) => Task.CompletedTask);
        acoes.ContagemConcluida += (_, r) => concluida.TrySetResult(r);

        var (resultado, _) = await acoes.IniciarContagemRegressivaAsync(TipoAcaoEnergiaCritica.Hibernar, "equilibrado", false);

        Assert.True(resultado.Sucesso);
        await concluida.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, energia.HibernarChamadas);
        Assert.Equal(0, energia.DesligarChamadas);
    }

    [Fact]
    public async Task Item2_Hibernar_IndisponivelEhRecusadaAntesDaContagem_SemDesligar()
    {
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: false);
        var aguardos = 0;
        var acoes = new GerenciadorAcoesEnergia(
            energia,
            new RelogioFalso(InicioUtc),
            aguardarAsync: (_, _) =>
            {
                Interlocked.Increment(ref aguardos);
                return Task.Delay(Timeout.Infinite);
            });

        var (resultado, contagem) = await acoes.IniciarContagemRegressivaAsync(TipoAcaoEnergiaCritica.Hibernar, "equilibrado", false);

        Assert.False(resultado.Sucesso);
        Assert.True(resultado.AvisoIndisponibilidade);
        Assert.Null(contagem);
        Assert.Null(acoes.ObterContagemPendente());
        Assert.Equal(0, aguardos);
        Assert.Equal(0, energia.HibernarChamadas);
        Assert.Equal(0, energia.DesligarChamadas);
    }

    [Fact]
    public async Task Item2_Hibernar_IndisponivelNoFimDaContagem_NaoDesliga()
    {
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: true);
        var concluida = new TaskCompletionSource<ResultadoOperacaoEnergia>(TaskCreationOptions.RunContinuationsAsynchronously);
        var liberar = new TaskCompletionSource();
        var acoes = new GerenciadorAcoesEnergia(energia, new RelogioFalso(InicioUtc), aguardarAsync: (_, _) => liberar.Task);
        acoes.ContagemConcluida += (_, r) => concluida.TrySetResult(r);

        await acoes.IniciarContagemRegressivaAsync(TipoAcaoEnergiaCritica.Hibernar, "equilibrado", false);
        energia.HibernacaoDisponivel = false;
        liberar.SetResult();

        var resultado = await concluida.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(resultado.Sucesso);
        Assert.Equal(0, energia.HibernarChamadas);
        Assert.Equal(0, energia.DesligarChamadas);
    }

    [Fact]
    public async Task Item2_Suspender_CancelamentoImpedeAExecucao()
    {
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: true);
        var acoes = new GerenciadorAcoesEnergia(
            energia,
            new RelogioFalso(InicioUtc),
            aguardarAsync: (tempo, ct) => Task.Delay(Timeout.Infinite, ct));

        var (inicio, _) = await acoes.IniciarContagemRegressivaAsync(TipoAcaoEnergiaCritica.Suspender, "equilibrado", false);
        Assert.True(inicio.Sucesso);

        var cancelamento = acoes.CancelarContagem();
        Assert.True(cancelamento.Sucesso);

        await Task.Delay(TimeSpan.FromMilliseconds(150));
        Assert.Equal(0, energia.SuspenderChamadas);
        Assert.Equal(0, energia.DesligarChamadas);
    }

    [Fact]
    public async Task Item2_PainelHibernar_EntraNaContagemSemExecutarDireto()
    {
        var relogio = new RelogioFalso(InicioUtc);
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: true);
        var acoes = new GerenciadorAcoesEnergia(energia, relogio, aguardarAsync: (_, ct) => Task.Delay(Timeout.Infinite, ct));
        var tela = new TelaCp8Falsa();
        var processador = new ProcessadorAcoesPainel(relogio, acoes, new GerenciadorPerfisEnergia(tela, energia), new AgendamentosCp8Falsos(), new AplicativosCp8Falsos(relogio), tela);

        var resultado = await processador.ProcessarAsync(new SolicitacaoAcaoPainelIpc(Guid.NewGuid(), AcaoPainel.IniciarHibernacao, null, true, InicioUtc));

        Assert.True(resultado.Sucesso);
        Assert.Equal(TipoAcaoEnergiaCritica.Hibernar, acoes.ObterContagemPendente()!.Acao);
        Assert.Equal(0, energia.HibernarChamadas);
        Assert.Equal(0, energia.DesligarChamadas);
    }

    [Fact]
    public async Task Item2_PainelSuspender_EntraNaContagemSemExecutarDireto()
    {
        var relogio = new RelogioFalso(InicioUtc);
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: true);
        var acoes = new GerenciadorAcoesEnergia(energia, relogio, aguardarAsync: (_, ct) => Task.Delay(Timeout.Infinite, ct));
        var tela = new TelaCp8Falsa();
        var processador = new ProcessadorAcoesPainel(relogio, acoes, new GerenciadorPerfisEnergia(tela, energia), new AgendamentosCp8Falsos(), new AplicativosCp8Falsos(relogio), tela);

        var resultado = await processador.ProcessarAsync(new SolicitacaoAcaoPainelIpc(Guid.NewGuid(), AcaoPainel.IniciarSuspensao, null, true, InicioUtc));

        Assert.True(resultado.Sucesso);
        Assert.Equal(TipoAcaoEnergiaCritica.Suspender, acoes.ObterContagemPendente()!.Acao);
        Assert.Equal(0, energia.SuspenderChamadas);
    }

    [Fact]
    public async Task Item2_PainelHibernarIndisponivel_RecusadaSemContagemENemDesligar()
    {
        var relogio = new RelogioFalso(InicioUtc);
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: false);
        var acoes = new GerenciadorAcoesEnergia(energia, relogio, aguardarAsync: (_, ct) => Task.Delay(Timeout.Infinite, ct));
        var tela = new TelaCp8Falsa();
        var processador = new ProcessadorAcoesPainel(relogio, acoes, new GerenciadorPerfisEnergia(tela, energia), new AgendamentosCp8Falsos(), new AplicativosCp8Falsos(relogio), tela);

        var resultado = await processador.ProcessarAsync(new SolicitacaoAcaoPainelIpc(Guid.NewGuid(), AcaoPainel.IniciarHibernacao, null, true, InicioUtc));

        Assert.False(resultado.Sucesso);
        Assert.Null(acoes.ObterContagemPendente());
        Assert.Equal(0, energia.HibernarChamadas);
        Assert.Equal(0, energia.DesligarChamadas);
    }

    [Fact]
    public void Item2_BotaoHibernar_SoAparecQuandoOWindowsAceitaHibernacao()
    {
        var contexto = new ContextoPainel(new ClienteCp8Falso(EstadoIconeBandeja.Conectado), new RelogioFalso(InicioUtc), new ConfirmadorCp8Falso());
        var pagina = new PaginaEnergiaViewModel(contexto);

        pagina.Atualizar(PainelCp8(EstadoIconeBandeja.Conectado, [
            new IndicadorPainel(ChavesIndicadoresPainelEnergia.HibernacaoDisponivel, "Hibernação", null, "bool", OrigemValor.Indisponivel, "Indisponível.")
        ]));

        Assert.DoesNotContain(pagina.Acoes, a => a.Texto == "Hibernar");
        Assert.Contains(pagina.Acoes, a => a.Texto == "Suspender");
        Assert.Contains(pagina.Faixas, f => f.Texto == TextosUsuario.HibernacaoIndisponivelBotaoOculto);

        pagina.Atualizar(PainelCp8(EstadoIconeBandeja.Conectado, [
            new IndicadorPainel(ChavesIndicadoresPainelEnergia.HibernacaoDisponivel, "Hibernação", 1, "bool", OrigemValor.Medido, "Aceita.")
        ]));

        Assert.Contains(pagina.Acoes, a => a.Texto == "Hibernar");
        Assert.DoesNotContain(pagina.Faixas, f => f.Texto.Contains("Hibernação indisponível"));
    }

    // ---------- Item 3: aplicativos com estado real e fechar pela regra N5 ----------

    [Fact]
    public async Task Item3_Painel_MostraEstadoRealDosAplicativos()
    {
        var relogio = new RelogioFalso(InicioUtc);
        var processos = new ProcessosCp8Falsos();
        processos.DefinirEmExecucao(new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Claude, 10, "Claude", true, null, null, null));
        processos.NaoVerificaveis.Add(AplicativoSessaoAutorizado.Antigravity);
        var gerenciador = CriarGerenciadorCp8(relogio, processos, new AgentesCp8Falsos());
        var montador = CriarMontadorCp8(relogio, gerenciador.Gerenciador, out _);

        var painel = await montador.MontarAsync(CancellationToken.None);

        var claude = painel.Aplicativos.Single(a => a.Id == "claude");
        Assert.Equal("Em execução", claude.EstadoPtBr);
        Assert.True(claude.PodeFechar);
        Assert.False(claude.PodeAbrir);

        var openUsage = painel.Aplicativos.Single(a => a.Id == "openusage");
        Assert.Equal("Fechado", openUsage.EstadoPtBr);
        Assert.True(openUsage.PodeAbrir);
        Assert.False(openUsage.PodeFechar);

        var codex = painel.Aplicativos.Single(a => a.Id == "codex");
        Assert.Equal("Não configurado", codex.EstadoPtBr);
        Assert.False(codex.PodeAbrir);
        Assert.False(codex.PodeFechar);

        var antigravity = painel.Aplicativos.Single(a => a.Id == "antigravity");
        Assert.Equal("Estado desconhecido", antigravity.EstadoPtBr);
        Assert.False(antigravity.PodeAbrir);
        Assert.False(antigravity.PodeFechar);
    }

    [Fact]
    public async Task Item3_FecharComTarefaAtiva_NaoFechaERecusaComOMotivo()
    {
        var relogio = new RelogioFalso(InicioUtc);
        var processos = new ProcessosCp8Falsos();
        var agentes = new AgentesCp8Falsos();
        agentes.DefinirEstado(AplicativoSessaoAutorizado.Claude, emExecucao: true, EstadoTarefaAgente.EmExecucao);
        var gerenciador = CriarGerenciadorCp8(relogio, processos, agentes).Gerenciador;
        var processador = CriarProcessadorCp8(relogio, gerenciador);

        var resultado = await processador.ProcessarAsync(
            new SolicitacaoAcaoPainelIpc(Guid.NewGuid(), AcaoPainel.FecharAplicativo, "claude", true, InicioUtc));

        Assert.False(resultado.Sucesso);
        Assert.Contains("mantido aberto", resultado.MensagemPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Claude", resultado.MensagemPtBr);
        Assert.Empty(processos.ChamadasFecharNormal);
    }

    [Fact]
    public async Task Item3_FecharSemTarefaAtiva_FechaPeloCaminhoDoGerenciador()
    {
        var relogio = new RelogioFalso(InicioUtc);
        var processos = new ProcessosCp8Falsos();
        processos.DefinirEmExecucao(new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Claude, 10, "Claude", true, null, null, null));
        var agentes = new AgentesCp8Falsos();
        agentes.DefinirEstado(AplicativoSessaoAutorizado.Claude, emExecucao: true, EstadoTarefaAgente.Ocioso);
        var gerenciador = CriarGerenciadorCp8(relogio, processos, agentes).Gerenciador;
        var processador = CriarProcessadorCp8(relogio, gerenciador);

        var resultado = await processador.ProcessarAsync(
            new SolicitacaoAcaoPainelIpc(Guid.NewGuid(), AcaoPainel.FecharAplicativo, "claude", true, InicioUtc));

        Assert.True(resultado.Sucesso);
        Assert.Contains(AplicativoSessaoAutorizado.Claude, processos.ChamadasFecharNormal);
    }

    // ---------- Item 4: DI completa com validação de build e de escopo ----------

    [Fact]
    public async Task Item4_DiDoServico_ValidaNoBuildEResolveOsPontosPrincipais()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"NotebookBot_CP8_DI_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AdicionarServicosNotebookBot(opcoes =>
            {
                opcoes.CaminhoDiretorioDados = dir;
                opcoes.NomePipe = $"NotebookBot.Test.{Guid.NewGuid():N}";
                opcoes.SidProprietarioAutorizado = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
            });

            await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true
            });

            await Task.Run(() =>
            {
                Assert.NotNull(provider.GetRequiredService<ServidorIpcNamedPipe>());
                Assert.NotNull(provider.GetRequiredService<MontadorPainelServico>());
                Assert.NotNull(provider.GetRequiredService<ProcessadorAcoesPainel>());
                Assert.NotNull(provider.GetRequiredService<GatewayTelegram>());
                Assert.NotEmpty(provider.GetServices<IHostedService>());
            }).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Item4_DiDaBandeja_ValidaNoBuildEResolveClienteIpcEViewModels()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"NotebookBot_CP8_DIBandeja_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var services = new ServiceCollection();
            services.AdicionarServicosBandeja(opcoes =>
            {
                opcoes.CaminhoDiretorioDados = dir;
            });

            await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true
            });

            await Task.Run(() =>
            {
                Assert.IsType<ClientePainelBandejaIpc>(provider.GetRequiredService<IClientePainelBandeja>());
                Assert.NotNull(provider.GetRequiredService<PainelBandejaViewModel>());
                Assert.NotNull(provider.GetRequiredService<JanelaPrincipalViewModel>());
                Assert.NotNull(provider.GetRequiredService<PainelCompactoViewModel>());
                Assert.NotNull(provider.GetRequiredService<ContextoPainel>());
                Assert.NotNull(provider.GetRequiredService<GerenciadorConexaoIpcBandeja>());
            }).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------- Item 5: callback sem horário de envio (como em produção) ----------

    [Fact]
    public async Task Item5_CallbackSemEnviadoEmUtc_NavegacaoEhLeituraEAcaoSoGeraConfirmacao()
    {
        using var ctx = new HarnessCp8Telegram();
        await ctx.MensagemAsync("/painel");
        var idPainel = ctx.Transporte.ObterEnviosComId()[0].MensagemId;
        var edicoesAntes = ctx.Transporte.ObterEdicoes().Count;

        // O transporte real entrega callbacks sem EnviadoEmUtc: o Telegram não informa o horário do clique.
        var navegacao = await ctx.CallbackAsync("painel:energia", mensagemId: idPainel, enviadoEmUtc: null);

        Assert.False(navegacao.DescartadaPorExpiracao);
        Assert.True(ctx.Transporte.ObterEdicoes().Count > edicoesAntes);

        var acao = await ctx.CallbackAsync("painel:acao:aplicar_perfil_economico", enviadoEmUtc: null);

        Assert.False(acao.DescartadaPorExpiracao);
        Assert.Contains("Confirmação necessária", acao.RespostaEnviadaPtBr, StringComparison.Ordinal);
        var botoes = ctx.Transporte.ObterMensagensComBotoes().Last().Botoes.SelectMany(l => l).ToArray();
        var confirmar = Assert.Single(botoes, b => b.DadosCallback.StartsWith("confirmar:", StringComparison.Ordinal));

        // A expiração de botões é a confirmação de uso único de 60 s: passado o prazo, o "confirmar" não executa.
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(61));
        var expirado = await ctx.CallbackAsync(confirmar.DadosCallback, enviadoEmUtc: null);

        Assert.DoesNotContain("Perfil aplicado", expirado.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("expir", expirado.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);
    }

    // ---------- Item 6: montagem do painel sem travar o IPC ----------

    [Fact]
    public async Task Item6_FonteLenta_PainelVoltaNoOrcamentoComAFonteIndisponivel()
    {
        var relogio = new RelogioFalso(InicioUtc);
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: true) { AtrasoConsultaEstado = TimeSpan.FromSeconds(10) };
        var tela = new TelaCp8Falsa();
        var acoes = new GerenciadorAcoesEnergia(energia, relogio, aguardarAsync: (_, ct) => Task.Delay(Timeout.Infinite, ct));
        var montador = new MontadorPainelServico(
            relogio,
            () => null,
            new HistoricoCp8Falso(),
            new AnaliticoCp8Falso(),
            new GerenciadorPerfisEnergia(tela, energia),
            new AgendamentosCp8Falsos(),
            new AplicativosCp8Falsos(relogio),
            () => new EstadoModosEnergia(false, false, null, null, 0, false, null, null),
            tela,
            energia,
            acoes,
            nomeDispositivo: () => "Teste");

        var cronometro = System.Diagnostics.Stopwatch.StartNew();
        var painel = await montador.MontarAsync(CancellationToken.None);
        cronometro.Stop();

        Assert.True(cronometro.Elapsed < TimeSpan.FromSeconds(2.5), $"Montagem levou {cronometro.Elapsed.TotalSeconds:0.00} s.");
        Assert.Equal("Tampa não informada", painel.EstadoTampaPtBr);
    }

    [Fact]
    public async Task Item6_RelatorioDoDia_FicaEmCacheDe60Segundos()
    {
        var relogio = new RelogioFalso(InicioUtc);
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: true);
        var tela = new TelaCp8Falsa();
        var acoes = new GerenciadorAcoesEnergia(energia, relogio, aguardarAsync: (_, ct) => Task.Delay(Timeout.Infinite, ct));
        var analitico = new AnaliticoContadorCp8(relogio);
        var montador = new MontadorPainelServico(
            relogio,
            () => null,
            new HistoricoCp8Falso(),
            analitico,
            new GerenciadorPerfisEnergia(tela, energia),
            new AgendamentosCp8Falsos(),
            new AplicativosCp8Falsos(relogio),
            () => new EstadoModosEnergia(false, false, null, null, 0, false, null, null),
            tela,
            energia,
            acoes,
            nomeDispositivo: () => "Teste");

        await montador.MontarAsync(CancellationToken.None);
        await montador.MontarAsync(CancellationToken.None);
        Assert.Equal(1, analitico.Chamadas);

        relogio.Avancar(TimeSpan.FromSeconds(61));
        await montador.MontarAsync(CancellationToken.None);
        Assert.Equal(2, analitico.Chamadas);
    }

    // ---------- Item 7: resultado desconhecido quando a ação não tem resposta a tempo ----------

    [Fact]
    public async Task Item7_TempoEsgotadoEmAcao_DizResultadoDesconhecidoEAtualizaOPainel()
    {
        var cliente = new ClienteCp8Falso(EstadoIconeBandeja.Conectado) { AcaoNaoResponde = true };
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), new ConfirmadorCp8Falso(), TimeSpan.FromMilliseconds(50));
        var temporizador = new TemporizadorCp8Falso();
        var temas = new GerenciadorTemas(Path.Combine(Path.GetTempPath(), "nb-cp8-" + Guid.NewGuid().ToString("N"), "bandeja.json"));
        var janela = new JanelaPrincipalViewModel(contexto, temporizador, temas, null, null);
        janela.DefinirJanelaVisivel(true);
        await WaitAsync(() => cliente.ChamadasObter >= 1);

        var resultado = await contexto.ExecutarAsync(AcaoPainel.IniciarDesligamento);

        Assert.False(resultado.Sucesso);
        Assert.Equal("O serviço não respondeu a tempo. O resultado é desconhecido: confira o painel antes de repetir.", resultado.MensagemPtBr);
        Assert.DoesNotContain("Nada foi confirmado", resultado.MensagemPtBr, StringComparison.Ordinal);
        Assert.Equal(resultado.MensagemPtBr, contexto.UltimaMensagem);
        await WaitAsync(() => cliente.ChamadasObter >= 2);
    }

    private static async Task WaitAsync(Func<bool> condicao)
    {
        var limite = DateTime.UtcNow.AddSeconds(3);
        while (!condicao())
        {
            if (DateTime.UtcNow > limite)
            {
                throw new TimeoutException("Condição não atendida a tempo.");
            }

            await Task.Delay(10);
        }
    }

    // ---------- Item 8: estado da tela desconhecido não vira "acesa" ----------

    [Fact]
    public void Item8_TelaSemLeitura_PaginaMostraDesconhecidoENaoAcesa()
    {
        var contexto = new ContextoPainel(new ClienteCp8Falso(EstadoIconeBandeja.Conectado), new RelogioFalso(InicioUtc), new ConfirmadorCp8Falso());
        var pagina = new PaginaTelaTampaViewModel(contexto);

        pagina.Atualizar(PainelCp8(EstadoIconeBandeja.Conectado, [
            new IndicadorPainel(ChavesIndicadoresPainelEnergia.TelaEstado, "Tela", null, "tela", OrigemValor.Indisponivel, "Sem leitura.")
        ]));

        var tela = pagina.Cartoes.Single(c => c.Titulo == "Tela");
        Assert.Equal("Desconhecido", tela.Valor);
        Assert.Contains("Estado da tela desconhecido", tela.Detalhe, StringComparison.Ordinal);
        Assert.DoesNotContain("Acesa", pagina.Cartoes.Select(c => c.Valor));
    }

    [Fact]
    public void Item8_TelaComLeitura_PaginaMostraApagadaOuAcesa()
    {
        var contexto = new ContextoPainel(new ClienteCp8Falso(EstadoIconeBandeja.Conectado), new RelogioFalso(InicioUtc), new ConfirmadorCp8Falso());
        var pagina = new PaginaTelaTampaViewModel(contexto);

        pagina.Atualizar(PainelCp8(EstadoIconeBandeja.Conectado, [
            new IndicadorPainel(ChavesIndicadoresPainelEnergia.TelaEstado, "Tela", 0, "tela", OrigemValor.Medido, null)
        ]));
        Assert.Equal("Acesa", pagina.Cartoes.Single(c => c.Titulo == "Tela").Valor);

        pagina.Atualizar(PainelCp8(EstadoIconeBandeja.Conectado, [
            new IndicadorPainel(ChavesIndicadoresPainelEnergia.TelaEstado, "Tela", 1, "tela", OrigemValor.Medido, null)
        ]));
        Assert.Equal("Apagada", pagina.Cartoes.Single(c => c.Titulo == "Tela").Valor);
    }

    [Fact]
    public async Task Item8_Montador_LeituraDaTelaFalha_IndicadorFicaIndisponivel()
    {
        var relogio = new RelogioFalso(InicioUtc);
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: true);
        var tela = new TelaCp8Falsa { FalharConsultaEstado = true };
        var acoes = new GerenciadorAcoesEnergia(energia, relogio, aguardarAsync: (_, ct) => Task.Delay(Timeout.Infinite, ct));
        var montador = new MontadorPainelServico(
            relogio,
            () => null,
            new HistoricoCp8Falso(),
            new AnaliticoCp8Falso(),
            new GerenciadorPerfisEnergia(tela, energia),
            new AgendamentosCp8Falsos(),
            new AplicativosCp8Falsos(relogio),
            () => new EstadoModosEnergia(false, false, null, null, 0, false, null, null),
            tela,
            energia,
            acoes,
            nomeDispositivo: () => "Teste");

        var painel = await montador.MontarAsync(CancellationToken.None);

        var indicador = Assert.Single(painel.Indicadores, i => i.Chave == ChavesIndicadoresPainelEnergia.TelaEstado);
        Assert.Equal(OrigemValor.Indisponivel, indicador.Origem);
        Assert.Null(indicador.Valor);
    }

    // ---------- Item 10: painel compacto conta agentes ativos e diz se a atualização foi manual ----------

    [Fact]
    public async Task Item10_ContagemDeAgentes_SoContaAgentesAtivos()
    {
        var cliente = new ClienteCp8Falso(EstadoIconeBandeja.Conectado)
        {
            PainelFixo = PainelCp8(EstadoIconeBandeja.Conectado, agentes: [
                new AgentePainel("claude", "Claude", "Em execução", null),
                new AgentePainel("codex", "Codex", "Parado", null),
                new AgentePainel("orca", "Orca", "Em execução", null)
            ])
        };
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), new ConfirmadorCp8Falso());
        var compacto = new PainelCompactoViewModel(contexto);

        await compacto.AtualizarAsync(manual: false);

        Assert.Equal("2 agentes ativos", compacto.TextoAgentes);
    }

    [Fact]
    public async Task Item10_TextoDeAtualizacao_ManualSoQuandoFoiManual()
    {
        var cliente = new ClienteCp8Falso(EstadoIconeBandeja.Conectado);
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), new ConfirmadorCp8Falso());
        var compacto = new PainelCompactoViewModel(contexto);
        var hora = Formatacao.Hora(InicioUtc);

        await compacto.AtualizarAsync(manual: false);
        Assert.Equal($"Atualizado às {hora}", compacto.AtualizadoTexto);

        await compacto.AtualizarAsync(manual: true);
        Assert.Equal($"Atualizado manualmente · {hora}", compacto.AtualizadoTexto);
    }

    // ---------- Fakes e utilitários compartilhados ----------

    private sealed record GerenciadorCp8(GerenciadorAplicativosEAgentes Gerenciador);

    private static GerenciadorCp8 CriarGerenciadorCp8(IRelogio relogio, ProcessosCp8Falsos processos, AgentesCp8Falsos agentes)
    {
        var repositorio = new RepositorioCp8Memoria(new EstadoCatalogoAplicativos(
            Versao: 1,
            Aplicativos:
            [
                new ConfiguracaoAplicativoAutorizado(AplicativoSessaoAutorizado.Claude, CaminhoExecutavelLocal: @"C:\Teste\claude.exe"),
                new ConfiguracaoAplicativoAutorizado(AplicativoSessaoAutorizado.OpenUsage, CaminhoExecutavelLocal: @"C:\Teste\openusage.exe"),
                new ConfiguracaoAplicativoAutorizado(AplicativoSessaoAutorizado.Antigravity, CaminhoExecutavelLocal: @"C:\Teste\agy.exe")
            ],
            Grupos: [],
            GrupoRestauracaoPosReinicio: null,
            Agendamentos: [],
            RestauracaoPosReinicioPendente: false,
            FechamentosVoluntariosRecentes: [],
            AtualizadoEmUtc: relogio.AgoraUtc));

        return new GerenciadorCp8(new GerenciadorAplicativosEAgentes(
            repositorio,
            processos,
            agentes,
            new CotasCp8Falsas(),
            relogio));
    }

    private static MontadorPainelServico CriarMontadorCp8(IRelogio relogio, IFonteAplicativosPainel aplicativos, out EnergiaCp8Falsa energia)
    {
        energia = new EnergiaCp8Falsa(hibernacaoDisponivel: true);
        var tela = new TelaCp8Falsa();
        var acoes = new GerenciadorAcoesEnergia(energia, relogio, aguardarAsync: (_, ct) => Task.Delay(Timeout.Infinite, ct));
        return new MontadorPainelServico(
            relogio,
            () => null,
            new HistoricoCp8Falso(),
            new AnaliticoCp8Falso(),
            new GerenciadorPerfisEnergia(tela, energia),
            new AgendamentosCp8Falsos(),
            aplicativos,
            () => new EstadoModosEnergia(false, false, null, null, 0, false, null, null),
            tela,
            energia,
            acoes,
            nomeDispositivo: () => "Teste");
    }

    private static ProcessadorAcoesPainel CriarProcessadorCp8(IRelogio relogio, IFonteAplicativosPainel aplicativos)
    {
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: true);
        var tela = new TelaCp8Falsa();
        var acoes = new GerenciadorAcoesEnergia(energia, relogio, aguardarAsync: (_, ct) => Task.Delay(Timeout.Infinite, ct));
        return new ProcessadorAcoesPainel(relogio, acoes, new GerenciadorPerfisEnergia(tela, energia), new AgendamentosCp8Falsos(), aplicativos, tela);
    }

    private sealed class ProcessosCp8Falsos : IGerenciadorProcessos
    {
        private List<ProcessoAutorizadoEmExecucao> _emExecucao = [];

        public List<AplicativoSessaoAutorizado> NaoVerificaveis { get; } = [];

        public List<AplicativoSessaoAutorizado> ChamadasFecharNormal { get; } = [];

        public void DefinirEmExecucao(params ProcessoAutorizadoEmExecucao[] processos) => _emExecucao = [.. processos];

        public Task<IReadOnlyList<ProcessoAutorizadoEmExecucao>> ListarProcessosAutorizadosAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ProcessoAutorizadoEmExecucao>>(_emExecucao.ToArray());

        public Task<SnapshotProcessosSessao> ConsultarProcessosAutorizadosAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new SnapshotProcessosSessao(_emExecucao.ToArray(), [], NaoVerificaveis.ToArray()));

        public Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok("Aberto (falso)."));

        public Task<ResultadoOperacaoAplicativo> FecharAplicativoNormalAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
        {
            ChamadasFecharNormal.Add(aplicativo);
            return Task.FromResult(ResultadoOperacaoAplicativo.Ok("Fechado (falso)."));
        }

        public Task<ResultadoOperacaoAplicativo> ReiniciarAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok("Reiniciado (falso)."));
    }

    private sealed class AgentesCp8Falsos : IProvedorAgentes
    {
        private readonly Dictionary<AplicativoSessaoAutorizado, DiagnosticoAgente> _estados = [];

        public void DefinirEstado(AplicativoSessaoAutorizado app, bool emExecucao, EstadoTarefaAgente estado)
        {
            _estados[app] = new DiagnosticoAgente(app, emExecucao, estado, 0, 0, 0, true, "Estado falso.");
        }

        public Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DiagnosticoAgente>>(_estados.Values.ToArray());

        public Task<DiagnosticoAgente> ConsultarAgenteAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => Task.FromResult(_estados.TryGetValue(aplicativo, out var estado)
                ? estado
                : new DiagnosticoAgente(aplicativo, false, EstadoTarefaAgente.Ocioso, 0, 0, 0, true, "Sem tarefas."));
    }

    private sealed class CotasCp8Falsas : IProvedorCotasOpenUsage
    {
        public Task<ResumoCotasOpenUsage> ConsultarCotasAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ResumoCotasOpenUsage(false, null, [], "Cotas indisponíveis (falso)."));
    }

    private sealed class RepositorioCp8Memoria(EstadoCatalogoAplicativos estado) : IRepositorioEstadoAplicativos
    {
        private EstadoCatalogoAplicativos _estado = estado;

        public EstadoCatalogoAplicativos CarregarOuCriarPadrao() => _estado;

        public void Salvar(EstadoCatalogoAplicativos novo) => _estado = novo;
    }

    private sealed class HistoricoCp8Falso : IRepositorioHistorico
    {
        public Task RegistrarAmostrasAsync(IReadOnlyList<AmostraHistorico> amostras, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RegistrarEventoAsync(EventoHistorico evento, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<SerieHistorico> ObterSerieAsync(MetricaHistorico metrica, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Histórico indisponível neste teste.");

        public Task<IReadOnlyDictionary<MetricaHistorico, SerieHistorico>> ObterSeriesAsync(
            IReadOnlyCollection<MetricaHistorico> metricas,
            DateTimeOffset inicioUtc,
            DateTimeOffset fimUtc,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Histórico indisponível neste teste.");

        public Task<IReadOnlyList<EventoHistorico>> ObterEventosAsync(DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Histórico indisponível neste teste.");

        public Task<IReadOnlyList<EventoHistorico>> ObterEventosRecentesPorCategoriaAsync(string categoria, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, int limite, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Histórico indisponível neste teste.");

        public Task<IReadOnlyList<ResumoDiario>> ObterResumosDiariosAsync(DateOnly inicio, DateOnly fim, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Histórico indisponível neste teste.");

        public Task<IReadOnlyList<ResumoMensal>> ObterResumosMensaisAsync(int anoInicio, int mesInicio, int anoFim, int mesFim, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Histórico indisponível neste teste.");

        public Task<ResultadoManutencaoHistorico> ConsolidarEExpurgarAsync(DateTimeOffset agoraUtc, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Histórico indisponível neste teste.");
    }

    private sealed class AnaliticoContadorCp8(IRelogio relogio) : IAnaliticoHistorico
    {
        public int Chamadas { get; private set; }

        public Task<RelatorioPeriodo> GerarRelatorioAsync(PeriodoRelatorio periodo, CancellationToken cancellationToken = default)
        {
            Chamadas++;
            return Task.FromResult(new RelatorioPeriodo(periodo, relogio.AgoraUtc, relogio.AgoraUtc, "Hoje", [], [], []));
        }

        public Task<SeriePeriodo> ObterSeriePeriodoAsync(PeriodoRelatorio periodo, MetricaHistorico metrica, CancellationToken cancellationToken = default)
        {
            Chamadas++;
            return Task.FromResult(new SeriePeriodo(periodo, relogio.AgoraUtc, relogio.AgoraUtc, "Hoje",
                new SerieHistorico(metrica, CatalogoHistorico.NomePtBr(metrica), CatalogoHistorico.Unidade(metrica), [])));
        }

        public Task<ResumoEnergiaHoje> ObterResumoEnergiaHojeAsync(CancellationToken cancellationToken = default)
        {
            Chamadas++;
            return Task.FromResult(new ResumoEnergiaHoje(
                relogio.AgoraUtc,
                relogio.AgoraUtc,
                new IndicadorHistorico("consumo_kwh", "Consumo da bateria no período", null, "kWh", OrigemValor.Indisponivel, null),
                new IndicadorHistorico("custo_reais", "Custo estimado", null, "R$", OrigemValor.Indisponivel, null)));
        }
    }

    private sealed class AnaliticoCp8Falso : IAnaliticoHistorico
    {
        public Task<RelatorioPeriodo> GerarRelatorioAsync(PeriodoRelatorio periodo, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Relatório indisponível neste teste.");

        public Task<SeriePeriodo> ObterSeriePeriodoAsync(PeriodoRelatorio periodo, MetricaHistorico metrica, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Série indisponível neste teste.");

        public Task<ResumoEnergiaHoje> ObterResumoEnergiaHojeAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Resumo de energia indisponível neste teste.");
    }

    private sealed class TelaCp8Falsa : IControleTela
    {
        public Task<EstadoTela> ConsultarEstadoTelaAsync(CancellationToken cancellationToken = default)
            => FalharConsultaEstado
                ? throw new InvalidOperationException("Leitura da tela indisponível (falso).")
                : Task.FromResult(new EstadoTela(
                TelaApagada: false,
                SessaoBloqueada: false,
                BrilhoPercentual: null,
                TempoDesligamentoVideoAcSegundos: null,
                TempoDesligamentoVideoDcSegundos: null,
                SuspensaoInibida: false,
                MotivoInibicaoSuspensao: null,
                ModoSimulado: true));

        public bool FalharConsultaEstado { get; init; }

        public Task<ResultadoOperacaoEnergia> ApagarTelaSemBloquearAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Tela apagada (falsa).", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> ReacenderTelaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Tela acesa (falsa).", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> BloquearSessaoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Sessão bloqueada (falsa).", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> AjustarBrilhoAsync(int percentual, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Brilho (falso).", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> DefinirTempoDesligamentoVideoAsync(int segundosTomada, int segundosBateria, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Tempo de vídeo (falso).", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> DefinirInibicaoSuspensaoAsync(bool inibir, string? motivo = null, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Inibição (falsa).", modoSimulado: true));
    }

    private sealed class AgendamentosCp8Falsos : IFonteAgendamentosPainel
    {
        public IReadOnlyList<AgendamentoProtegido> ListarAtivos() => [];

        public string DescreverCurto(AgendamentoProtegido agendamento) => agendamento.IdCurto;

        public ResultadoAgendamentoProtegido Cancelar(string? id)
            => ResultadoAgendamentoProtegido.Falha("Agendamento ativo não encontrado.");
    }

    private sealed class AplicativosCp8Falsos(IRelogio relogio) : IFonteAplicativosPainel
    {
        public EstadoCatalogoAplicativos ObterEstadoAtual()
            => new(
                Versao: 1,
                Aplicativos: [],
                Grupos: [],
                GrupoRestauracaoPosReinicio: null,
                Agendamentos: [],
                RestauracaoPosReinicioPendente: false,
                FechamentosVoluntariosRecentes: [],
                AtualizadoEmUtc: relogio.AgoraUtc);

        public Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(string? identificadorApp, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok("Aberto (falso)."));

        public Task<ResultadoOperacaoAplicativo> FecharAplicativoAsync(string? identificadorApp, bool confirmacaoRecenteValida, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok("Fechado (falso)."));

        public Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DiagnosticoAgente>>([]);

        public Task<SnapshotProcessosSessao> ConsultarProgramasAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new SnapshotProcessosSessao([], []));
    }

    private sealed class EnergiaCp8Falsa : IControleEnergia
    {
        public EnergiaCp8Falsa(bool hibernacaoDisponivel)
        {
            HibernacaoDisponivel = hibernacaoDisponivel;
        }

        public bool HibernacaoDisponivel { get; set; }

        /// <summary>Atraso simulado da leitura de energia. Ignora o cancelamento de propósito, como uma fonte presa.</summary>
        public TimeSpan AtrasoConsultaEstado { get; set; }

        public int SuspenderChamadas { get; private set; }

        public int HibernarChamadas { get; private set; }

        public int ReiniciarChamadas { get; private set; }

        public int DesligarChamadas { get; private set; }

        public async Task<EstadoEnergiaSistema> ConsultarEstadoEnergiaAsync(CancellationToken cancellationToken = default)
        {
            if (AtrasoConsultaEstado > TimeSpan.Zero)
            {
                await Task.Delay(AtrasoConsultaEstado);
            }

            return new EstadoEnergiaSistema(
                AcaoTampaTomada: null,
                AcaoTampaBateria: null,
                EstadoTampa: EstadoTampa.Fechada,
                PlanoEnergiaAtivo: null,
                HibernacaoDisponivel: HibernacaoDisponivel,
                NaTomada: true,
                NivelBateriaPercentual: null,
                ModoSimulado: true);
        }

        public Task<bool> ConsultarDisponibilidadeHibernacaoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(HibernacaoDisponivel);

        public Task<ResultadoOperacaoEnergia> DefinirAcaoTampaAsync(TipoAlimentacao alimentacao, AcaoTampa acao, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Tampa (falso).", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> AplicarPlanoEnergiaAsync(PlanoEnergiaBase plano, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Plano (falso).", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> SuspenderAsync(CancellationToken cancellationToken = default)
        {
            SuspenderChamadas++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Suspensão (falsa).", modoSimulado: true));
        }

        public Task<ResultadoOperacaoEnergia> HibernarAsync(CancellationToken cancellationToken = default)
        {
            HibernarChamadas++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Hibernação (falsa).", modoSimulado: true));
        }

        public Task<ResultadoOperacaoEnergia> ReiniciarAsync(CancellationToken cancellationToken = default)
        {
            ReiniciarChamadas++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Reinício (falso).", modoSimulado: true));
        }

        public Task<ResultadoOperacaoEnergia> DesligarAsync(CancellationToken cancellationToken = default)
        {
            DesligarChamadas++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Desligamento (falso).", modoSimulado: true));
        }
    }

    private static PainelServicoIpc PainelCp8(
        EstadoIconeBandeja estado,
        IReadOnlyList<IndicadorPainel>? indicadores = null,
        IReadOnlyList<AgentePainel>? agentes = null)
        => new(
            Versao: ContratoPainel.Versao,
            GeradoEmUtc: InicioUtc,
            NomeDispositivo: "Dispositivo de teste",
            EstadoIcone: estado,
            ResumoEstadoPtBr: "Resumo de teste.",
            PerfilAtivoPtBr: "Equilibrado",
            ModoAutonomoAtivo: false,
            TelaApagada: false,
            EstadoTampaPtBr: "Tampa aberta",
            Indicadores: indicadores ?? [],
            SeriesUltimaHora: [],
            Perfis: [],
            Agendamentos: [],
            AvisosRecentes: [],
            Aplicativos: [],
            Agentes: agentes ?? [],
            ContagemEmAndamento: null);

    private sealed class TemporizadorCp8Falso : ITemporizadorPainel
    {
        public bool EmExecucao { get; private set; }

        public void Iniciar(TimeSpan intervalo, Action acao) => EmExecucao = true;

        public void Parar() => EmExecucao = false;
    }

    private sealed class ClienteCp8Falso : IClientePainelBandeja
    {
        private readonly EstadoIconeBandeja _estado;

        /// <summary>Quando verdadeiro, a ação nunca recebe resposta (simula serviço travado).</summary>
        public bool AcaoNaoResponde { get; init; }

        /// <summary>Painel devolvido na próxima leitura; nulo usa o painel padrão do estado.</summary>
        public PainelServicoIpc? PainelFixo { get; init; }

        public ClienteCp8Falso(EstadoIconeBandeja estado)
        {
            _estado = estado;
        }

        public int ChamadasObter { get; private set; }

        public event Action? PainelInvalidado
        {
            add { }
            remove { }
        }

        public Task<PainelServicoIpc> ObterPainelAsync(CancellationToken cancellationToken)
        {
            ChamadasObter++;
            return Task.FromResult(PainelFixo ?? PainelCp8(_estado));
        }

        public Task<ResultadoAcaoPainelIpc> ExecutarAcaoAsync(SolicitacaoAcaoPainelIpc solicitacao, CancellationToken cancellationToken)
            => AcaoNaoResponde
                ? new TaskCompletionSource<ResultadoAcaoPainelIpc>().Task
                : Task.FromResult(new ResultadoAcaoPainelIpc(solicitacao.IdSolicitacao, true, "ok"));
    }

    private sealed class ConfirmadorCp8Falso : IConfirmadorLocal
    {
        public bool Confirmar(string titulo, string mensagem) => false;
    }

    private sealed class HarnessCp8Telegram : IDisposable
    {
        private const long Dono = 4242;
        private const string TokenSintetico = "123:token-teste";
        private static readonly DateTimeOffset AgoraUtc = new(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);
        private readonly string _diretorio;
        private readonly CofreTokenCp8 _cofre;
        private readonly GerenciadorVinculoTelegram _vinculo;
        private long _proximoUpdate = 9000;

        public HarnessCp8Telegram()
        {
            _diretorio = Path.Combine(Path.GetTempPath(), $"notebook-bot-cp8-telegram-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_diretorio);
            Relogio = new RelogioFalso(AgoraUtc);
            Transporte = new TransporteTelegramSimulado();
            Transporte.RegistrarBot(TokenSintetico, new IdentidadeBotTelegram(999, "notebook_bot_teste", "Notebook Bot Teste"));
            _cofre = new CofreTokenCp8(TokenSintetico);
            _vinculo = new GerenciadorVinculoTelegram(Relogio, _cofre, new RepositorioConfiguracaoSegura(_diretorio), Transporte);
            VincularDono();

            Gateway = new GatewayTelegram(
                Relogio,
                _cofre,
                Transporte,
                _vinculo,
                new AvaliadorExpiracaoComandos(Relogio),
                new RoteadorComandosTelegram(relogio: Relogio),
                repositorioPainel: new RepositorioPainelTelegram(_diretorio),
                sinalPainel: new SinalPainel(),
                agendadorReedicaoPainel: new AgendadorCp8Falso());
        }

        public RelogioFalso Relogio { get; }

        public TransporteTelegramSimulado Transporte { get; }

        public GatewayTelegram Gateway { get; }

        public Task<ResultadoProcessamentoAtualizacao> MensagemAsync(string texto)
        {
            var id = ++_proximoUpdate;
            return Gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
                AtualizacaoId: id,
                Tipo: TipoAtualizacaoTelegram.Mensagem,
                ChatId: Dono,
                TipoChat: TipoChatTelegram.Privado,
                UserId: Dono,
                Username: "rafa",
                NomeExibicao: "Rafa",
                TextoMensagem: texto,
                CallbackId: null,
                DadosCallback: null,
                EnviadoEmUtc: Relogio.AgoraUtc));
        }

        public Task<ResultadoProcessamentoAtualizacao> CallbackAsync(string dados, long? mensagemId = null, DateTimeOffset? enviadoEmUtc = null)
        {
            var id = ++_proximoUpdate;
            return Gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
                AtualizacaoId: id,
                Tipo: TipoAtualizacaoTelegram.CallbackQuery,
                ChatId: Dono,
                TipoChat: TipoChatTelegram.Privado,
                UserId: Dono,
                Username: "rafa",
                NomeExibicao: "Rafa",
                TextoMensagem: null,
                CallbackId: $"cb-{id}",
                DadosCallback: dados,
                EnviadoEmUtc: enviadoEmUtc,
                DataMensagemOrigemUtc: null,
                MensagemId: mensagemId));
        }

        public void Dispose()
        {
            if (Directory.Exists(_diretorio))
            {
                Directory.Delete(_diretorio, recursive: true);
            }
        }

        private void VincularDono()
        {
            var desafio = _vinculo.GerarDesafioLocal();
            var (aceito, solicitacao, _) = _vinculo.ProcessarTentativaDesafioTelegram(
                new AtualizacaoTelegram(1, TipoAtualizacaoTelegram.Mensagem, Dono, TipoChatTelegram.Privado, Dono, "rafa", "Rafa",
                    $"/vincular {desafio.CodigoTemporario}", null, null, Relogio.AgoraUtc),
                desafio.CodigoTemporario);
            var (vinculado, _, _) = _vinculo.ConfirmarVinculoLocalAsync(solicitacao!.SolicitacaoId, Dono).GetAwaiter().GetResult();
            if (!aceito || !vinculado)
            {
                throw new InvalidOperationException("Vínculo de teste não concluído.");
            }
        }
    }

    private sealed class CofreTokenCp8(string token) : ICofreCredenciais
    {
        public Task SalvarTokenAsync(string tokenBot, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string?> ObterTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(token);
        public Task<bool> PossuiTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task RemoverTokenAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class AgendadorCp8Falso : IAgendadorReedicaoPainel
    {
        public Task AguardarAsync(TimeSpan atraso, CancellationToken cancellationToken)
            => Task.Delay(Timeout.Infinite, cancellationToken);
    }
}
