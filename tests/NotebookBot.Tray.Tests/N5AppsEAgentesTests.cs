using System.Security.Principal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;
using NotebookBot.Service;
using NotebookBot.Service.Aplicativos;
using NotebookBot.Tray;
using Xunit;

namespace NotebookBot.Tests;

public sealed class N5AppsEAgentesTests
{
    [Fact]
    public async Task D5_AllowlistEstrita_RejeitaCaminhosArgumentosEAppsNaoAutorizados()
    {
        using var ctx = new ContextoN5Teste();

        var abrirArbitrario = await ctx.Gerenciador.AbrirAplicativoAsync(@"C:\Windows\System32\cmd.exe /c calc");
        Assert.False(abrirArbitrario.Sucesso);
        Assert.True(abrirArbitrario.BloqueadoPorSeguranca);

        var favArbitrario = ctx.Gerenciador.EditarFavorito("notepad.exe", favorito: true);
        Assert.False(favArbitrario.Sucesso);
        Assert.True(favArbitrario.BloqueadoPorSeguranca);

        var grupoArbitrario = ctx.Gerenciador.CriarOuAtualizarGrupo("dev", ["claude", @"D:\scripts\evil.bat"]);
        Assert.False(grupoArbitrario.Sucesso);
        Assert.True(grupoArbitrario.BloqueadoPorSeguranca);

        var (agendArbitrario, agObj) = ctx.Gerenciador.AgendarAplicativo("powershell", TipoAcaoAgendamentoAplicativo.Abrir, ctx.Relogio.AgoraUtc.AddMinutes(10));
        Assert.False(agendArbitrario.Sucesso);
        Assert.True(agendArbitrario.BloqueadoPorSeguranca);
        Assert.Null(agObj);

        Assert.Empty(ctx.ProcessosFake.ChamadasAbrir);
    }

    [Fact]
    public async Task D5_FavoritosEGrupos_Persistentes_AbremEExigemConfirmacaoParaFechar()
    {
        using var ctx = new ContextoN5Teste();

        Assert.True(ctx.Gerenciador.EditarFavorito("claude", true).Sucesso);
        Assert.True(ctx.Gerenciador.EditarFavorito("openusage", true).Sucesso);

        var abrirFav = await ctx.Gerenciador.AbrirFavoritosAsync();
        Assert.True(abrirFav.Sucesso);
        Assert.Contains(AplicativoSessaoAutorizado.Claude, ctx.ProcessosFake.ChamadasAbrir);
        Assert.Contains(AplicativoSessaoAutorizado.OpenUsage, ctx.ProcessosFake.ChamadasAbrir);

        // Sem confirmação recente -> mantém aberto e pede confirmação.
        var fecharFavSemConf = await ctx.Gerenciador.FecharFavoritosAsync(confirmacaoRecenteValida: false);
        Assert.False(fecharFavSemConf.Sucesso);
        Assert.True(fecharFavSemConf.RequerConfirmacao);
        Assert.Empty(ctx.ProcessosFake.ChamadasFecharNormal);

        // Com confirmação recente e agentes ociosos -> fecha normalmente.
        ctx.AgentesFake.DefinirEstado(AplicativoSessaoAutorizado.Claude, emExecucao: true, EstadoTarefaAgente.Ocioso, integracaoDisponivel: true);
        var fecharFavComConf = await ctx.Gerenciador.FecharFavoritosAsync(confirmacaoRecenteValida: true);
        Assert.True(fecharFavComConf.Sucesso);
        Assert.Contains(AplicativoSessaoAutorizado.Claude, ctx.ProcessosFake.ChamadasFecharNormal);
        Assert.Contains(AplicativoSessaoAutorizado.OpenUsage, ctx.ProcessosFake.ChamadasFecharNormal);

        // Grupos persistentes: recria repositório a partir do disco e valida persistência.
        Assert.True(ctx.Gerenciador.CriarOuAtualizarGrupo("ia", ["codex", "lumen"], restaurarAposReinicio: true).Sucesso);
        var repoRecarregado = new RepositorioEstadoAplicativos(ctx.DiretorioDados, ctx.Relogio);
        var estadoRecarregado = repoRecarregado.CarregarOuCriarPadrao();
        Assert.Single(estadoRecarregado.Grupos);
        Assert.Equal("ia", estadoRecarregado.GrupoRestauracaoPosReinicio);

        var abrirGrupo = await ctx.Gerenciador.AbrirGrupoAsync("ia");
        Assert.True(abrirGrupo.Sucesso);
        Assert.Contains(AplicativoSessaoAutorizado.Codex, ctx.ProcessosFake.ChamadasAbrir);

        var fecharGrupoSemConf = await ctx.Gerenciador.FecharGrupoAsync("ia", confirmacaoRecenteValida: false);
        Assert.False(fecharGrupoSemConf.Sucesso);
        Assert.True(fecharGrupoSemConf.RequerConfirmacao);
    }

    [Fact]
    public async Task D5_BloqueioSeguranca_TarefaAtivaOuEstadoDesconhecido_MantemAbertoEAvisa()
    {
        using var ctx = new ContextoN5Teste();

        // 1. Tarefa em execução bloqueia fechamento e reinício mesmo com confirmação.
        ctx.AgentesFake.DefinirEstado(AplicativoSessaoAutorizado.Codex, emExecucao: true, EstadoTarefaAgente.EmExecucao, integracaoDisponivel: true);
        var fecharAtivo = await ctx.Gerenciador.FecharAplicativoAsync("codex", confirmacaoRecenteValida: true);
        Assert.False(fecharAtivo.Sucesso);
        Assert.True(fecharAtivo.BloqueadoPorSeguranca);
        Assert.Contains("mantido aberto", fecharAtivo.MensagemPtBr, StringComparison.OrdinalIgnoreCase);

        var reiniciarAtivo = await ctx.Gerenciador.ReiniciarAplicativoAsync("codex", confirmacaoRecenteValida: true);
        Assert.False(reiniciarAtivo.Sucesso);
        Assert.True(reiniciarAtivo.BloqueadoPorSeguranca);

        // 2. Estado desconhecido / integração indisponível em agente em execução também mantém aberto.
        ctx.AgentesFake.DefinirEstado(AplicativoSessaoAutorizado.Antigravity, emExecucao: true, EstadoTarefaAgente.Desconhecido, integracaoDisponivel: false);
        var fecharDesconhecido = await ctx.Gerenciador.FecharAplicativoAsync("antigravity", confirmacaoRecenteValida: true);
        Assert.False(fecharDesconhecido.Sucesso);
        Assert.True(fecharDesconhecido.BloqueadoPorSeguranca);
        Assert.Contains("desconhecido", fecharDesconhecido.MensagemPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(ctx.ProcessosFake.ChamadasFecharNormal);
        Assert.Empty(ctx.ProcessosFake.ChamadasReiniciar);
    }

    [Fact]
    public async Task D5_RecuperacaoPosQueda_ReabreQuedaInesperada_NaoReabreFechamentoVoluntario()
    {
        using var ctx = new ContextoN5Teste();

        ctx.Gerenciador.DefinirPoliticaAplicativo("orca", monitorarRecuperacao: true);
        ctx.Gerenciador.DefinirPoliticaAplicativo("hermes", monitorarRecuperacao: true);

        // Ambos observados em execução no ciclo 1.
        ctx.ProcessosFake.DefinirEmExecucao(
            new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Orca, 101, "Orca", true, 12.5, 420.0, null),
            new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.HermesAgent, 102, "HermesAgent", false, 8.0, 210.0, null));

        var alertasCiclo1 = await ctx.Gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();
        // HermesAgent está sem resposta -> deve emitir alerta.
        Assert.Contains(alertasCiclo1, a => a.Aplicativo == AplicativoSessaoAutorizado.HermesAgent && a.Codigo == "app_sem_resposta");

        // Fecha HermesAgent voluntariamente (com confirmação e tarefa ociosa).
        ctx.AgentesFake.DefinirEstado(AplicativoSessaoAutorizado.HermesAgent, emExecucao: true, EstadoTarefaAgente.Ocioso, integracaoDisponivel: true);
        var fecharVoluntario = await ctx.Gerenciador.FecharAplicativoAsync("hermes", confirmacaoRecenteValida: true);
        Assert.True(fecharVoluntario.Sucesso);

        // Ambos somem da lista de processos: Orca teve evidência positiva de queda; HermesAgent foi fechado voluntariamente.
        ctx.ProcessosFake.DefinirEmExecucao();
        ctx.ProcessosFake.DefinirSaidasObservadas(
            new EvidenciaSaidaProcessoAutorizado(
                AplicativoSessaoAutorizado.Orca,
                101,
                CausaSaidaProcessoAutorizado.QuedaInesperada,
                unchecked((int)0xC0000005),
                ctx.Relogio.AgoraUtc,
                "Queda inesperada simulada (0xC0000005)."),
            new EvidenciaSaidaProcessoAutorizado(
                AplicativoSessaoAutorizado.HermesAgent,
                102,
                CausaSaidaProcessoAutorizado.FechamentoNormalVoluntario,
                0,
                ctx.Relogio.AgoraUtc,
                "Fechamento voluntário."));
        var alertasCiclo2 = await ctx.Gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();

        Assert.Contains(alertasCiclo2, a => a.Aplicativo == AplicativoSessaoAutorizado.Orca && a.Codigo == "app_recuperado");
        Assert.Contains(AplicativoSessaoAutorizado.Orca, ctx.ProcessosFake.ChamadasAbrir);
        Assert.DoesNotContain(AplicativoSessaoAutorizado.HermesAgent, ctx.ProcessosFake.ChamadasAbrir);
    }

    [Fact]
    public async Task D5_AgendamentoIndividual_SemConfirmacaoOuComTarefaAtivaMantemAberto_ComConfirmacaoFecha()
    {
        using var ctx = new ContextoN5Teste();

        var (_, agSemConf) = ctx.Gerenciador.AgendarAplicativo("lumen", TipoAcaoAgendamentoAplicativo.Fechar, ctx.Relogio.AgoraUtc.AddMinutes(5));
        var (_, agComConf) = ctx.Gerenciador.AgendarAplicativo("openusage", TipoAcaoAgendamentoAplicativo.Fechar, ctx.Relogio.AgoraUtc.AddMinutes(5));
        Assert.NotNull(agSemConf);
        Assert.NotNull(agComConf);

        // Avança 5 minutos e confirma apenas OpenUsage dentro dos 60s.
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(5));
        Assert.True(ctx.Gerenciador.ConfirmarAgendamentoRecente(agComConf!.Id).Sucesso);

        var alertas = await ctx.Gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();

        // Lumen sem confirmação -> mantido aberto com aviso.
        Assert.Contains(alertas, a => a.Aplicativo == AplicativoSessaoAutorizado.Lumen && a.Codigo == "agendamento_fechamento_sem_confirmacao");
        Assert.DoesNotContain(AplicativoSessaoAutorizado.Lumen, ctx.ProcessosFake.ChamadasFecharNormal);

        // OpenUsage com confirmação recente -> fechado normalmente.
        Assert.Contains(alertas, a => a.Aplicativo == AplicativoSessaoAutorizado.OpenUsage && a.Codigo == "agendamento_fechado");
        Assert.Contains(AplicativoSessaoAutorizado.OpenUsage, ctx.ProcessosFake.ChamadasFecharNormal);
    }

    [Fact]
    public async Task D5_RestauracaoPosReinicio_E_MonitorAgentesECotas_ComDegradacaoHonesta()
    {
        using var ctx = new ContextoN5Teste();

        ctx.Gerenciador.DefinirPoliticaAplicativo("t3code", iniciarComWindows: true);
        ctx.Gerenciador.CriarOuAtualizarGrupo("manha", ["claude", "openusage"], restaurarAposReinicio: true);

        var worker = new MonitorAplicativosAgentesWorker(
            NullLogger<MonitorAplicativosAgentesWorker>.Instance,
            ctx.Relogio,
            ctx.Gerenciador,
            ctx.CofreFake,
            ctx.TransporteTelegram,
            ctx.GerenciadorVinculo);

        await worker.ExecutarRestauracaoInicialAsync(CancellationToken.None);

        Assert.Contains(AplicativoSessaoAutorizado.T3Code, ctx.ProcessosFake.ChamadasAbrir);
        Assert.Contains(AplicativoSessaoAutorizado.Claude, ctx.ProcessosFake.ChamadasAbrir);
        Assert.Contains(AplicativoSessaoAutorizado.OpenUsage, ctx.ProcessosFake.ChamadasAbrir);
        Assert.Contains(ctx.TransporteTelegram.ObterMensagensEnviadas(), m => m.TextoPtBr.Contains("Restauração pós-reinício concluída", StringComparison.OrdinalIgnoreCase));

        // Agente aguardando intervenção dispara alerta no ciclo do worker.
        ctx.AgentesFake.DefinirEstado(AplicativoSessaoAutorizado.Claude, emExecucao: true, EstadoTarefaAgente.AguardandoIntervencao, integracaoDisponivel: true);
        await worker.ExecutarCicloAsync(CancellationToken.None);
        Assert.Contains(ctx.TransporteTelegram.ObterMensagensEnviadas(), m => m.TextoPtBr.Contains("Atenção no agente 'Claude'", StringComparison.OrdinalIgnoreCase));

        // OpenUsage local indisponível -> degradação honesta (sem arquivo fictício nem LocalAppData do serviço).
        var provedorCotasReal = new ProvedorCotasOpenUsageLocal(ctx.Relogio, Path.Combine(ctx.DiretorioDados, "inexistente.json"));
        var cotas = await provedorCotasReal.ConsultarCotasAsync();
        Assert.False(cotas.Disponivel);
        Assert.Contains("indisponível", cotas.MensagemPtBr, StringComparison.OrdinalIgnoreCase);

        var provedorSemCanal = new ProvedorCotasOpenUsageLocal(ctx.Relogio);
        var cotasSemCanal = await provedorSemCanal.ConsultarCotasAsync();
        Assert.False(cotasSemCanal.Disponivel);
        Assert.Contains("indisponíveis", cotasSemCanal.MensagemPtBr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task D5_FluxoAutenticadoGatewayTelegram_E_AlertaPreDesligamento()
    {
        using var ctx = new ContextoN5Teste();
        ctx.ProcessosFake.DefinirEmExecucao(
            new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Codex, 500, "Codex", true, 31.2, 650.0, 14.0));
        ctx.AgentesFake.DefinirEstado(AplicativoSessaoAutorizado.Codex, emExecucao: true, EstadoTarefaAgente.EmExecucao, integracaoDisponivel: true);

        // 1. /apps lista processos e métricas disponíveis.
        var resApps = await ctx.EnviarMensagemProprietarioAsync("/apps", updateId: 1);
        Assert.True(resApps.Autorizada);
        Assert.Contains("Codex", resApps.RespostaEnviadaPtBr);
        Assert.Contains("650", resApps.RespostaEnviadaPtBr);

        // 2. Comando com caminho arbitrário é rejeitado no Telegram.
        var resArbitrario = await ctx.EnviarMensagemProprietarioAsync(@"/abrir C:\temp\malicioso.exe", updateId: 2);
        Assert.Contains("rejeitada", resArbitrario.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);

        // 3. /fechar codex gera confirmação; ao confirmar, mantém aberto por tarefa ativa!
        var resFechar = await ctx.EnviarMensagemProprietarioAsync("/fechar codex", updateId: 3);
        Assert.Contains("Confirmação necessária", resFechar.RespostaEnviadaPtBr);
        var botaoConfirmar = ctx.TransporteTelegram.ObterMensagensComBotoes()[^1].Botoes[0][0].DadosCallback;
        var resConfirmado = await ctx.EnviarCallbackProprietarioAsync(botaoConfirmar, updateId: 4);
        Assert.Contains("mantido aberto", resConfirmado.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);

        // 4. /desligar inclui alerta de trabalho ativo na confirmação E no resumo pré-desligamento.
        var resDesligar = await ctx.EnviarMensagemProprietarioAsync("/desligar", updateId: 5);
        Assert.Contains("trabalhos em andamento", resDesligar.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);
        var botaoConfirmarDesligar = ctx.TransporteTelegram.ObterMensagensComBotoes()[^1].Botoes[0][0].DadosCallback;
        var resDesligarConf = await ctx.EnviarCallbackProprietarioAsync(botaoConfirmarDesligar, updateId: 6);
        Assert.Contains("trabalhos em andamento", resDesligarConf.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task D5_ComposicaoProducaoDI_EIpcNamedPipe_SemEfeitosReaisNoHost()
    {
        var diretorioDados = Path.Combine(Path.GetTempPath(), $"NotebookBot_N5_DI_{Guid.NewGuid():N}");
        Directory.CreateDirectory(diretorioDados);
        var nomePipe = $"NotebookBot.N5.Pipe.{Guid.NewGuid():N}";
        var sidAtual = WindowsIdentity.GetCurrent().User!.Value;

        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AdicionarServicosNotebookBot(op =>
            {
                op.NomePipe = nomePipe;
                op.SidProprietarioAutorizado = sidAtual;
                op.CaminhoDiretorioDados = diretorioDados;
                op.ModoSimulado = false;
            });

            await using var serviceProvider = services.BuildServiceProvider();
            Assert.NotNull(serviceProvider.GetRequiredService<GerenciadorAplicativosEAgentes>());
            Assert.NotNull(serviceProvider.GetRequiredService<IProvedorAgentes>());
            Assert.NotNull(serviceProvider.GetRequiredService<IProvedorCotasOpenUsage>());
            Assert.Contains(serviceProvider.GetServices<IHostedService>(), s => s is MonitorAplicativosAgentesWorker);

            var trayServices = new ServiceCollection();
            trayServices.AdicionarServicosBandeja(op =>
            {
                op.NomePipe = nomePipe;
                op.SidServidorEsperado = sidAtual;
                op.CaminhoDiretorioDados = diretorioDados;
            });
            var executorFake = new ExecutorSessaoN5Fake();
            trayServices.AddSingleton<IExecutorSessaoWindows>(executorFake);

            await using var trayProvider = trayServices.BuildServiceProvider();

            var servidorIpc = serviceProvider.GetRequiredService<ServidorIpcNamedPipe>();
            var clienteTray = trayProvider.GetRequiredService<GerenciadorConexaoIpcBandeja>();

            var conectadoTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            clienteTray.EstadoAlterado += estado =>
            {
                if (estado == EstadoConexaoIpcBandeja.Conectado)
                {
                    conectadoTcs.TrySetResult(true);
                }
            };
            if (clienteTray.EstadoAtual == EstadoConexaoIpcBandeja.Conectado)
            {
                conectadoTcs.TrySetResult(true);
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var taskServidor = servidorIpc.ExecutarAsync(cts.Token);
            await servidorIpc.AguardarServidorProntoAsync(cts.Token);
            var taskCliente = clienteTray.ExecutarLoopAsync(cts.Token);
            await servidorIpc.AguardarSessaoConectadaAsync(cts.Token);
            await conectadoTcs.Task.WaitAsync(cts.Token);

            var gerenciadorProcessos = serviceProvider.GetRequiredService<IGerenciadorProcessos>();
            var lista = await gerenciadorProcessos.ListarProcessosAutorizadosAsync(cts.Token);
            Assert.Single(lista);
            Assert.Equal(AplicativoSessaoAutorizado.Claude, lista[0].Aplicativo);

            var abrir = await gerenciadorProcessos.AbrirAplicativoAsync(AplicativoSessaoAutorizado.Claude, cts.Token);
            Assert.True(abrir.Sucesso);
            Assert.Contains(AplicativoSessaoAutorizado.Claude, executorFake.Aberturas);

            cts.Cancel();
            await Task.WhenAll(taskServidor, taskCliente);
        }
        finally
        {
            if (Directory.Exists(diretorioDados))
            {
                Directory.Delete(diretorioDados, recursive: true);
            }
        }
    }

    private sealed class ContextoN5Teste : IDisposable
    {
        public string DiretorioDados { get; }
        public RelogioFalso Relogio { get; }
        public RepositorioEstadoAplicativos Repositorio { get; }
        public GerenciadorProcessosFake ProcessosFake { get; }
        public ProvedorAgentesFake AgentesFake { get; }
        public ProvedorCotasFake CotasFake { get; }
        public GerenciadorAplicativosEAgentes Gerenciador { get; }
        public TransporteTelegramSimulado TransporteTelegram { get; }
        public ICofreCredenciais CofreFake { get; }
        public GerenciadorVinculoTelegram GerenciadorVinculo { get; }
        public GatewayTelegram Gateway { get; }

        public ContextoN5Teste()
        {
            DiretorioDados = Path.Combine(Path.GetTempPath(), $"NotebookBot_N5_{Guid.NewGuid():N}");
            Directory.CreateDirectory(DiretorioDados);
            Relogio = new RelogioFalso(new DateTimeOffset(2026, 12, 13, 14, 0, 0, TimeSpan.Zero));
            Repositorio = new RepositorioEstadoAplicativos(DiretorioDados, Relogio);
            ProcessosFake = new GerenciadorProcessosFake();
            AgentesFake = new ProvedorAgentesFake();
            CotasFake = new ProvedorCotasFake();
            Gerenciador = new GerenciadorAplicativosEAgentes(Repositorio, ProcessosFake, AgentesFake, CotasFake, Relogio);

            TransporteTelegram = new TransporteTelegramSimulado();
            TransporteTelegram.RegistrarBot("123:token-teste", new IdentidadeBotTelegram(999, "notebook_bot_teste", "Notebook Bot Teste"));
            var repoSeg = new RepositorioConfiguracaoSegura(DiretorioDados);
            CofreFake = new CofreEmMemoriaFake("123:token-teste");
            GerenciadorVinculo = new GerenciadorVinculoTelegram(Relogio, CofreFake, repoSeg, TransporteTelegram);

            var desafio = GerenciadorVinculo.GerarDesafioLocal();
            var (aceito, solicitacao, _) = GerenciadorVinculo.ProcessarTentativaDesafioTelegram(
                new AtualizacaoTelegram(
                    AtualizacaoId: 1000,
                    Tipo: TipoAtualizacaoTelegram.Mensagem,
                    ChatId: 123456789,
                    TipoChat: TipoChatTelegram.Privado,
                    UserId: 123456789,
                    Username: "rafa",
                    NomeExibicao: "Rafa",
                    TextoMensagem: $"/vincular {desafio.CodigoTemporario}",
                    CallbackId: null,
                    DadosCallback: null,
                    EnviadoEmUtc: Relogio.AgoraUtc),
                desafio.CodigoTemporario);
            if (!aceito || solicitacao is null)
            {
                throw new InvalidOperationException("Falha ao criar solicitação de vínculo de teste.");
            }

            var (vinculado, _, _) = GerenciadorVinculo.ConfirmarVinculoLocalAsync(solicitacao.SolicitacaoId, 123456789).GetAwaiter().GetResult();
            if (!vinculado)
            {
                throw new InvalidOperationException("Falha ao confirmar vínculo de teste.");
            }

            var controleEnergiaFake = new ControleEnergiaFake();
            var gerenciadorAcoes = new GerenciadorAcoesEnergia(
                controleEnergiaFake,
                Relogio,
                aguardarAsync: (_, _) => Task.CompletedTask,
                obterAlertaTrabalhoAtivoAsync: ct => Gerenciador.GerarAlertaPreDesligamentoAsync(ct));

            var roteador = new RoteadorComandosTelegram(
                gerenciadorAcoes: gerenciadorAcoes,
                gerenciadorAplicativos: Gerenciador);

            Gateway = new GatewayTelegram(
                Relogio,
                CofreFake,
                TransporteTelegram,
                GerenciadorVinculo,
                new AvaliadorExpiracaoComandos(Relogio),
                roteador);
        }

        public Task<ResultadoProcessamentoAtualizacao> EnviarMensagemProprietarioAsync(string texto, long updateId)
        {
            return Gateway.ProcessarAtualizacaoAsync(
                new AtualizacaoTelegram(
                    AtualizacaoId: updateId,
                    Tipo: TipoAtualizacaoTelegram.Mensagem,
                    ChatId: 123456789,
                    TipoChat: TipoChatTelegram.Privado,
                    UserId: 123456789,
                    Username: "rafa",
                    NomeExibicao: "Rafa",
                    TextoMensagem: texto,
                    CallbackId: null,
                    DadosCallback: null,
                    EnviadoEmUtc: Relogio.AgoraUtc),
                botId: 999);
        }

        public Task<ResultadoProcessamentoAtualizacao> EnviarCallbackProprietarioAsync(string dadosCallback, long updateId)
        {
            return Gateway.ProcessarAtualizacaoAsync(
                new AtualizacaoTelegram(
                    AtualizacaoId: updateId,
                    Tipo: TipoAtualizacaoTelegram.CallbackQuery,
                    ChatId: 123456789,
                    TipoChat: TipoChatTelegram.Privado,
                    UserId: 123456789,
                    Username: "rafa",
                    NomeExibicao: "Rafa",
                    TextoMensagem: null,
                    CallbackId: $"cb-{updateId}",
                    DadosCallback: dadosCallback,
                    EnviadoEmUtc: Relogio.AgoraUtc),
                botId: 999);
        }

        public void Dispose()
        {
            if (Directory.Exists(DiretorioDados))
            {
                Directory.Delete(DiretorioDados, recursive: true);
            }
        }
    }

    private sealed class GerenciadorProcessosFake : IGerenciadorProcessos
    {
        private List<ProcessoAutorizadoEmExecucao> _emExecucao = [];
        private List<EvidenciaSaidaProcessoAutorizado> _saidasObservadas = [];
        public List<AplicativoSessaoAutorizado> ChamadasAbrir { get; } = [];
        public List<AplicativoSessaoAutorizado> ChamadasFecharNormal { get; } = [];
        public List<AplicativoSessaoAutorizado> ChamadasReiniciar { get; } = [];
        public Exception? ExcecaoAoInspecionar { get; set; }

        public void DefinirEmExecucao(params ProcessoAutorizadoEmExecucao[] processos)
            => _emExecucao = [.. processos];

        public void DefinirSaidasObservadas(params EvidenciaSaidaProcessoAutorizado[] saidas)
            => _saidasObservadas = [.. saidas];

        public async Task<IReadOnlyList<ProcessoAutorizadoEmExecucao>> ListarProcessosAutorizadosAsync(CancellationToken cancellationToken = default)
            => (await InspecionarProcessosAutorizadosAsync(cancellationToken).ConfigureAwait(false)).EmExecucao;

        public Task<SnapshotProcessosSessao> InspecionarProcessosAutorizadosAsync(CancellationToken cancellationToken = default)
        {
            if (ExcecaoAoInspecionar is not null)
            {
                return Task.FromException<SnapshotProcessosSessao>(ExcecaoAoInspecionar);
            }

            var saidas = _saidasObservadas.ToArray();
            _saidasObservadas.Clear();
            return Task.FromResult(new SnapshotProcessosSessao(_emExecucao.ToArray(), saidas));
        }

        public Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
        {
            ChamadasAbrir.Add(aplicativo);
            return Task.FromResult(ResultadoOperacaoAplicativo.Ok($"Aberto (simulado): {aplicativo}", [aplicativo]));
        }

        public Task<ResultadoOperacaoAplicativo> FecharAplicativoNormalAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
        {
            ChamadasFecharNormal.Add(aplicativo);
            return Task.FromResult(ResultadoOperacaoAplicativo.Ok($"Fechado normal (simulado): {aplicativo}", [aplicativo]));
        }

        public Task<ResultadoOperacaoAplicativo> ReiniciarAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
        {
            ChamadasReiniciar.Add(aplicativo);
            return Task.FromResult(ResultadoOperacaoAplicativo.Ok($"Reiniciado (simulado): {aplicativo}", [aplicativo]));
        }
    }

    private sealed class ProvedorAgentesFake : IProvedorAgentes
    {
        private readonly Dictionary<AplicativoSessaoAutorizado, DiagnosticoAgente> _estados = new();

        public void DefinirEstado(
            AplicativoSessaoAutorizado app,
            bool emExecucao,
            EstadoTarefaAgente estado,
            bool integracaoDisponivel)
        {
            _estados[app] = new DiagnosticoAgente(
                app,
                emExecucao,
                estado,
                estado == EstadoTarefaAgente.EmExecucao ? 1 : 0,
                0,
                estado == EstadoTarefaAgente.AguardandoIntervencao ? 1 : 0,
                integracaoDisponivel,
                $"Estado simulado: {estado}");
        }

        public Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(CancellationToken cancellationToken = default)
        {
            var lista = CatalogoAplicativosAutorizados.Todos
                .Where(d => d.EhAgente)
                .Select(d => _estados.TryGetValue(d.Id, out var diag)
                    ? diag
                    : new DiagnosticoAgente(d.Id, false, EstadoTarefaAgente.Ocioso, 0, 0, 0, true, "Ocioso (simulado)"))
                .ToArray();
            return Task.FromResult<IReadOnlyList<DiagnosticoAgente>>(lista);
        }

        public Task<DiagnosticoAgente> ConsultarAgenteAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
        {
            if (_estados.TryGetValue(aplicativo, out var diag))
            {
                return Task.FromResult(diag);
            }

            return Task.FromResult(new DiagnosticoAgente(
                aplicativo,
                false,
                EstadoTarefaAgente.Ocioso,
                0,
                0,
                0,
                true,
                "Ocioso (simulado)"));
        }
    }

    private sealed class ProvedorCotasFake : IProvedorCotasOpenUsage
    {
        public Task<ResumoCotasOpenUsage> ConsultarCotasAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ResumoCotasOpenUsage(true, DateTimeOffset.UtcNow, [], "Simulado"));
    }

    private sealed class CofreEmMemoriaFake(string token) : ICofreCredenciais
    {
        public Task SalvarTokenAsync(string t, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string?> ObterTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(token);
        public Task<bool> PossuiTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task RemoverTokenAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ControleEnergiaFake : IControleEnergia
    {
        public Task<EstadoEnergiaSistema> ConsultarEstadoEnergiaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new EstadoEnergiaSistema(
                AcaoTampa.ContinuarFuncionando,
                AcaoTampa.Suspender,
                EstadoTampa.Indisponivel,
                PlanoEnergiaBase.Equilibrado,
                true,
                true,
                95,
                false));
        public Task<bool> ConsultarDisponibilidadeHibernacaoAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<ResultadoOperacaoEnergia> DefinirAcaoTampaAsync(TipoAlimentacao alimentacao, AcaoTampa acao, CancellationToken cancellationToken = default) => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok"));
        public Task<ResultadoOperacaoEnergia> AplicarPlanoEnergiaAsync(PlanoEnergiaBase plano, CancellationToken cancellationToken = default) => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok"));
        public Task<ResultadoOperacaoEnergia> SuspenderAsync(CancellationToken cancellationToken = default) => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok"));
        public Task<ResultadoOperacaoEnergia> HibernarAsync(CancellationToken cancellationToken = default) => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok"));
        public Task<ResultadoOperacaoEnergia> ReiniciarAsync(CancellationToken cancellationToken = default) => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok"));
        public Task<ResultadoOperacaoEnergia> DesligarAsync(CancellationToken cancellationToken = default) => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok"));
    }

    private sealed class ExecutorSessaoN5Fake : IExecutorSessaoWindows
    {
        public List<AplicativoSessaoAutorizado> Aberturas { get; } = [];

        public ResultadoExecutorSessaoWindows ApagarTelaSemBloquear() => new(true, "ok");
        public ResultadoExecutorSessaoWindows ReacenderTela() => new(true, "ok");
        public ResultadoExecutorSessaoWindows BloquearSessao() => new(true, "ok");
        public ResultadoExecutorSessaoWindows AjustarBrilho(int percentual) => new(true, "ok");
        public ResultadoExecutorSessaoWindows DefinirTempoDesligamentoVideo(int segundosTomada, int segundosBateria) => new(true, "ok");
        public ResultadoExecutorSessaoWindows DefinirInibicaoSuspensao(bool inibir, string? motivo) => new(true, "ok");
        public EstadoSessaoWindowsAtual ConsultarEstadoSessao() => new(false, false, 50, 600, 300, false);

        public ResultadoExecutorSessaoWindows AbrirAplicativoAutorizado(AplicativoSessaoAutorizado aplicativo, string? caminhoExecutavelLocal)
        {
            Aberturas.Add(aplicativo);
            return new(true, $"Aberto (fake): {aplicativo}");
        }

        public ResultadoExecutorSessaoWindows ListarProcessosAutorizados()
            => new(true, "ok", ProcessosAutorizados:
            [
                new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Claude, 9001, "Claude", true, null, 310.5, null)
            ]);

        public ResultadoExecutorSessaoWindows ListarProcessosAutorizados(IReadOnlyDictionary<AplicativoSessaoAutorizado, string?> caminhosExecutaveisLocais)
            => ListarProcessosAutorizados();

        public ResultadoExecutorSessaoWindows FecharAplicativoAutorizadoNormal(AplicativoSessaoAutorizado aplicativo, string? caminhoExecutavelLocal)
            => new(true, $"Fechado (fake): {aplicativo}");

        public ResultadoExecutorSessaoWindows ConsultarCotasOpenUsage()
            => new(true, "Cotas simuladas", CotasOpenUsage: new ResumoCotasOpenUsage(true, DateTimeOffset.UtcNow, [], "Simulado"));
    }
}
