using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotebookBot.Core;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;
using NotebookBot.Core.Telemetria;
using NotebookBot.Service;
using NotebookBot.Service.Energia;
using NotebookBot.Service.Telemetria;
using NotebookBot.Tray;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// Testes regressivos da revisão do CP4 (N4): composição DI de produção sem efeitos colaterais,
/// adaptadores Windows isolados atrás de interfaces com fakes, fluxo autenticado via Named Pipe isolado,
/// falhas/timeout de bandeja sem sucesso fictício e avaliação periódica do modo autônomo com restauração real.
/// </summary>
public sealed class N4CorrecoesRevisaoCp4Tests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);
    private const long DonoUserId = 8800112233;
    private const long BotId = 44556677;
    private const string TokenFake = "44556677:TOKEN_FAKE_CP4_REVISAO";

    private sealed class AdaptadorEnergiaWindowsFake : IAdaptadorEnergiaWindows
    {
        public AcaoTampa? AcaoTampaTomada { get; set; } = AcaoTampa.Suspender;
        public AcaoTampa? AcaoTampaBateria { get; set; } = AcaoTampa.Suspender;
        public EstadoTampa EstadoTampa { get; set; } = EstadoTampa.Aberta;
        public PlanoEnergiaBase? PlanoAtivo { get; set; } = PlanoEnergiaBase.Equilibrado;
        public bool HibernacaoDisponivel { get; set; }
        public bool NaTomada { get; set; } = true;
        public int? NivelBateria { get; set; } = 85;
        public bool FalharDefinirTampa { get; set; }
        public bool FalharAplicarPlano { get; set; }

        public int ChamadasDefinirTampa { get; private set; }
        public int ChamadasAplicarPlano { get; private set; }
        public int ChamadasSuspender { get; private set; }
        public int ChamadasHibernar { get; private set; }
        public int ChamadasReiniciar { get; private set; }
        public int ChamadasDesligar { get; private set; }

        public EstadoEnergiaSistema ConsultarEstadoEnergia() => new(
            AcaoTampaTomada,
            AcaoTampaBateria,
            EstadoTampa,
            PlanoAtivo,
            HibernacaoDisponivel,
            NaTomada,
            NivelBateria,
            ModoSimulado: false);

        public bool ConsultarDisponibilidadeHibernacao() => HibernacaoDisponivel;

        public ResultadoOperacaoEnergia DefinirAcaoTampa(TipoAlimentacao alimentacao, AcaoTampa acao)
        {
            ChamadasDefinirTampa++;
            if (FalharDefinirTampa)
            {
                return ResultadoOperacaoEnergia.Falha("Falha simulada ao gravar ação da tampa.", modoSimulado: false);
            }

            if (acao == AcaoTampa.Hibernar && !HibernacaoDisponivel)
            {
                return ResultadoOperacaoEnergia.Falha(
                    "Hibernação indisponível no Windows.",
                    modoSimulado: false,
                    avisoIndisponibilidade: true);
            }

            if (alimentacao == TipoAlimentacao.Tomada) AcaoTampaTomada = acao;
            else AcaoTampaBateria = acao;

            return ResultadoOperacaoEnergia.Ok($"Tampa {alimentacao} -> {acao}.", modoSimulado: false);
        }

        public ResultadoOperacaoEnergia AplicarPlanoEnergia(PlanoEnergiaBase plano)
        {
            ChamadasAplicarPlano++;
            if (FalharAplicarPlano)
            {
                return ResultadoOperacaoEnergia.Falha("Falha simulada ao aplicar plano.", modoSimulado: false);
            }

            PlanoAtivo = plano;
            return ResultadoOperacaoEnergia.Ok($"Plano {plano} aplicado.", modoSimulado: false);
        }

        public ResultadoOperacaoEnergia Suspender()
        {
            ChamadasSuspender++;
            return ResultadoOperacaoEnergia.Ok("Suspensão acionada.", modoSimulado: false);
        }

        public ResultadoOperacaoEnergia Hibernar()
        {
            if (!HibernacaoDisponivel)
            {
                return ResultadoOperacaoEnergia.Falha(
                    "Hibernação indisponível no sistema.",
                    modoSimulado: false,
                    avisoIndisponibilidade: true);
            }

            ChamadasHibernar++;
            return ResultadoOperacaoEnergia.Ok("Hibernação acionada.", modoSimulado: false);
        }

        public ResultadoOperacaoEnergia Reiniciar()
        {
            ChamadasReiniciar++;
            return ResultadoOperacaoEnergia.Ok("Reinicialização iniciada sem forçar fechamento.", modoSimulado: false);
        }

        public ResultadoOperacaoEnergia Desligar()
        {
            ChamadasDesligar++;
            return ResultadoOperacaoEnergia.Ok("Desligamento iniciado sem forçar fechamento.", modoSimulado: false);
        }
    }

    private sealed class ExecutorSessaoWindowsFake : IExecutorSessaoWindows
    {
        public bool TelaApagada { get; set; }
        public bool SessaoBloqueada { get; set; }
        public int Brilho { get; set; } = 47;
        public int TempoVideoAc { get; set; } = 1800;
        public int TempoVideoDc { get; set; } = 600;
        public bool SuspensaoInibida { get; set; }
        public string? MotivoInibicao { get; set; }

        public bool FalharApagarTela { get; set; }
        public bool FalharBrilho { get; set; }
        public bool FalharBloquear { get; set; }
        public bool FalharInibicao { get; set; }

        public int ChamadasApagarTela { get; private set; }
        public int ChamadasReacenderTela { get; private set; }
        public int ChamadasBloquear { get; private set; }
        public int ChamadasBrilho { get; private set; }
        public int ChamadasTempoVideo { get; private set; }
        public int ChamadasInibicao { get; private set; }

        public ResultadoExecutorSessaoWindows ApagarTelaSemBloquear()
        {
            ChamadasApagarTela++;
            if (FalharApagarTela)
            {
                return new ResultadoExecutorSessaoWindows(false, "Erro simulado ao apagar tela.");
            }

            TelaApagada = true;
            return new ResultadoExecutorSessaoWindows(
                true,
                "Tela apagada sem bloquear a sessão (atenção: não substitui bloqueio contra acesso físico; use /bloquear se necessário).",
                TelaApagada: true,
                SessaoBloqueada: SessaoBloqueada);
        }

        public ResultadoExecutorSessaoWindows ReacenderTela()
        {
            ChamadasReacenderTela++;
            TelaApagada = false;
            return new ResultadoExecutorSessaoWindows(true, "Tela reacendida.", TelaApagada: false);
        }

        public ResultadoExecutorSessaoWindows BloquearSessao()
        {
            ChamadasBloquear++;
            if (FalharBloquear)
            {
                return new ResultadoExecutorSessaoWindows(false, "LockWorkStation falhou no teste.");
            }

            SessaoBloqueada = true;
            return new ResultadoExecutorSessaoWindows(true, "Sessão bloqueada explicitamente.", SessaoBloqueada: true);
        }

        public ResultadoExecutorSessaoWindows AjustarBrilho(int percentual)
        {
            ChamadasBrilho++;
            if (FalharBrilho)
            {
                return new ResultadoExecutorSessaoWindows(false, "WMI brilho indisponível.", Indisponivel: true);
            }

            Brilho = percentual;
            return new ResultadoExecutorSessaoWindows(true, $"Brilho ajustado para {percentual}%.", BrilhoPercentual: percentual);
        }

        public ResultadoExecutorSessaoWindows DefinirTempoDesligamentoVideo(int segundosTomada, int segundosBateria)
        {
            ChamadasTempoVideo++;
            TempoVideoAc = segundosTomada;
            TempoVideoDc = segundosBateria;
            return new ResultadoExecutorSessaoWindows(
                true,
                $"Tempo de vídeo: {segundosTomada}s / {segundosBateria}s.",
                TempoVideoAcSegundos: segundosTomada,
                TempoVideoDcSegundos: segundosBateria);
        }

        public ResultadoExecutorSessaoWindows DefinirInibicaoSuspensao(bool inibir, string? motivo)
        {
            ChamadasInibicao++;
            if (FalharInibicao)
            {
                return new ResultadoExecutorSessaoWindows(false, "Falha simulada em PowerSetRequest.");
            }

            SuspensaoInibida = inibir;
            MotivoInibicao = inibir ? motivo : null;
            return new ResultadoExecutorSessaoWindows(
                true,
                inibir ? "Suspensão inibida." : "Inibição removida.",
                SuspensaoInibida: inibir);
        }

        public EstadoSessaoWindowsAtual ConsultarEstadoSessao() =>
            new(TelaApagada, SessaoBloqueada, Brilho, TempoVideoAc, TempoVideoDc, SuspensaoInibida);
    }

    private sealed class CofreMemoriaTeste : ICofreCredenciais
    {
        private string? _token;
        public Task<bool> PossuiTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(!string.IsNullOrWhiteSpace(_token));
        public Task SalvarTokenAsync(string token, CancellationToken cancellationToken = default) { _token = token; return Task.CompletedTask; }
        public Task<string?> ObterTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(_token);
        public Task RemoverTokenAsync(CancellationToken cancellationToken = default) { _token = null; return Task.CompletedTask; }
    }

    private sealed class ColetorDesempenhoFixo : IColetorDesempenho
    {
        public Task<Core.Telemetria.DesempenhoSistema> ColetarAsync(CancellationToken cancellationToken)
            => Task.FromResult(N3TelemetriaESensoresTests.CriarDesempenhoSintetico());
    }

    private sealed class ColetorBateriaFixo : IColetorBateria
    {
        public Task<Core.Telemetria.BateriaSistema> ColetarAsync(CancellationToken cancellationToken)
            => Task.FromResult(N3TelemetriaESensoresTests.CriarBateriaSintetica());
    }

    private sealed class ColetorTermicoFixo : IColetorTermico
    {
        public Task<Core.Telemetria.TermicoSistema> ColetarAsync(CancellationToken cancellationToken)
            => Task.FromResult(N3TelemetriaESensoresTests.CriarTermicoSintetico());
    }

    private sealed class ColetorRedeFixo : IColetorRede
    {
        public Task<Core.Telemetria.RedeSistema> ColetarAsync(CancellationToken cancellationToken)
            => Task.FromResult(N3TelemetriaESensoresTests.CriarRedeSintetica());
    }

    private sealed class ColetorSamsungFixo : IColetorSamsung
    {
        public Task<Core.Telemetria.SamsungSistema> ColetarAsync(CancellationToken cancellationToken)
            => Task.FromResult(Core.Telemetria.SamsungSistema.Indisponivel(Core.Telemetria.EstadoColetor.Degradado, "Fake"));
    }

    private static AtualizacaoTelegram CriarMensagem(long updateId, long userId, string texto, DateTimeOffset enviadoEmUtc) =>
        new(
            AtualizacaoId: updateId,
            Tipo: TipoAtualizacaoTelegram.Mensagem,
            ChatId: userId,
            TipoChat: TipoChatTelegram.Privado,
            UserId: userId,
            Username: "owner",
            NomeExibicao: "Owner",
            TextoMensagem: texto,
            CallbackId: null,
            DadosCallback: null,
            EnviadoEmUtc: enviadoEmUtc);

    private static AtualizacaoTelegram CriarCallback(long updateId, long userId, string dadosCallback, string callbackId, DateTimeOffset enviadoEmUtc) =>
        new(
            AtualizacaoId: updateId,
            Tipo: TipoAtualizacaoTelegram.CallbackQuery,
            ChatId: userId,
            TipoChat: TipoChatTelegram.Privado,
            UserId: userId,
            Username: "owner",
            NomeExibicao: "Owner",
            TextoMensagem: null,
            CallbackId: callbackId,
            DadosCallback: dadosCallback,
            EnviadoEmUtc: enviadoEmUtc);

    private static async Task VincularProprietarioAsync(ServiceProvider provider, RelogioFalso relogio, TransporteTelegramSimulado transporte)
    {
        var cofre = provider.GetRequiredService<ICofreCredenciais>();
        await cofre.SalvarTokenAsync(TokenFake);
        transporte.RegistrarBot(TokenFake, new IdentidadeBotTelegram(BotId, "nb_cp4_test", "Notebook Bot CP4"));

        var vinculo = provider.GetRequiredService<GerenciadorVinculoTelegram>();
        var desafio = vinculo.GerarDesafioLocal();
        var (aceito, solicitacao, _) = vinculo.ProcessarTentativaDesafioTelegram(
            CriarMensagem(1, DonoUserId, $"/vincular {desafio.CodigoTemporario}", relogio.AgoraUtc),
            desafio.CodigoTemporario);
        Assert.True(aceito);
        var (confirmado, _, _) = await vinculo.ConfirmarVinculoLocalAsync(solicitacao!.SolicitacaoId, DonoUserId);
        Assert.True(confirmado);
    }

    [Fact]
    public async Task RegressaoAntesDepois_ComposicaoDiProducao_ConectaIpcEDespachanteRealSemSimularOuAtivarNadaAoIniciar()
    {
        var dirService = Path.Combine(Path.GetTempPath(), $"nb-cp4-svc-{Guid.NewGuid():N}");
        var dirTray = Path.Combine(Path.GetTempPath(), $"nb-cp4-tray-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dirService);
        Directory.CreateDirectory(dirTray);

        try
        {
            // ANTES (defeito do CP4): sem IPC, ControleTelaServico não pode jamais retornar sucesso fictício.
            var controleSemIpc = new ControleTelaServico(despacharIpcAsync: null);
            var resSemIpc = await controleSemIpc.ApagarTelaSemBloquearAsync();
            Assert.False(resSemIpc.Sucesso);
            Assert.True(resSemIpc.AvisoIndisponibilidade);

            // DEPOIS (composição DI de produção):
            var services = new ServiceCollection();
            services.AddLogging();
            services.AdicionarServicosNotebookBot(opcoes =>
            {
                opcoes.CaminhoDiretorioDados = dirService;
                opcoes.NomePipe = $"NotebookBot.Test.{Guid.NewGuid():N}";
                opcoes.SidProprietarioAutorizado = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
            });

            await using var serviceProvider = services.BuildServiceProvider();
            using var trayProvider = ConfiguracaoBandejaNotebookBot.ConstruirProvedorServicos(opcoes =>
            {
                opcoes.CaminhoDiretorioDados = dirTray;
            });

            var opcoesIpc = serviceProvider.GetRequiredService<OpcoesIpcServidor>();
            var controleTela = serviceProvider.GetRequiredService<IControleTela>();
            var controleEnergia = serviceProvider.GetRequiredService<IControleEnergia>();
            var adaptadorEnergia = serviceProvider.GetRequiredService<IAdaptadorEnergiaWindows>();
            var modos = serviceProvider.GetRequiredService<GerenciadorModosEnergia>();
            var perfis = serviceProvider.GetRequiredService<GerenciadorPerfisEnergia>();
            var acoes = serviceProvider.GetRequiredService<GerenciadorAcoesEnergia>();
            var hosted = serviceProvider.GetServices<IHostedService>().ToArray();

            Assert.False(opcoesIpc.ModoSimulado);
            Assert.IsType<ControleTelaServico>(controleTela);
            Assert.IsType<ControleEnergiaServico>(controleEnergia);
            Assert.IsType<AdaptadorEnergiaWindows>(adaptadorEnergia);
            Assert.Contains(hosted, h => h is MonitorModosEnergiaWorker);

            // Nada ativado automaticamente na inicialização.
            Assert.False(modos.ObterEstadoAtual().ModoAutonomoAtivo);
            Assert.False(modos.ObterEstadoAtual().ModoTransporteAtivo);
            Assert.False(perfis.InteligenteHabilitado);
            Assert.Null(acoes.ObterContagemPendente());

            // Tray DI usa despachante e executor Windows de produção (não DespachanteAcoesSessaoSimulado).
            var despachanteTray = trayProvider.GetRequiredService<IDespachanteAcoesSessao>();
            var executorTray = trayProvider.GetRequiredService<IExecutorSessaoWindows>();
            Assert.IsType<DespachanteAcoesSessaoWindows>(despachanteTray);
            Assert.IsType<ExecutorSessaoWindows>(executorTray);

            // Com a bandeja desconectada, ControleTelaServico conectado ao ServidorIpcNamedPipe falha claramente (sem sucesso fictício).
            var resApagar = await controleTela.ApagarTelaSemBloquearAsync();
            var resBrilho = await controleTela.AjustarBrilhoAsync(40);
            var resBloquear = await controleTela.BloquearSessaoAsync();
            var resInibir = await controleTela.DefinirInibicaoSuspensaoAsync(true);

            Assert.All([resApagar, resBrilho, resBloquear, resInibir], r =>
            {
                Assert.False(r.Sucesso);
                Assert.True(r.AvisoIndisponibilidade);
                Assert.False(r.ModoSimulado);
            });
        }
        finally
        {
            if (Directory.Exists(dirService)) Directory.Delete(dirService, true);
            if (Directory.Exists(dirTray)) Directory.Delete(dirTray, true);
        }
    }

    [Fact]
    public async Task FluxoAutenticado_IpcNamedPipeIsoladoEAdaptadoresFake_ExecutaN43AN46ComD10D20SemSimular()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nb-cp4-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        var relogio = new RelogioFalso(BaseUtc);
        var transporte = new TransporteTelegramSimulado();
        var adaptadorEnergia = new AdaptadorEnergiaWindowsFake();
        var executorSessao = new ExecutorSessaoWindowsFake();
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var nomePipe = $"NotebookBot.Test.{Guid.NewGuid():N}";

        var services = new ServiceCollection();
        services.AddLogging();
        services.AdicionarServicosNotebookBot(opcoes =>
        {
            opcoes.CaminhoDiretorioDados = dir;
            opcoes.NomePipe = nomePipe;
            opcoes.SidProprietarioAutorizado = sidAtual;
            opcoes.PoliticaTimeout = new PoliticaTimeoutIpc(
                TimeoutConexao: TimeSpan.FromSeconds(2),
                TimeoutHandshake: TimeSpan.FromSeconds(2),
                TimeoutLeituraEscrita: TimeSpan.FromSeconds(2),
                IntervaloPing: TimeSpan.FromSeconds(10));
        });

        services.AddSingleton<IRelogio>(relogio);
        services.AddSingleton<ICofreCredenciais>(new CofreMemoriaTeste());
        services.AddSingleton<ITransporteTelegram>(transporte);
        services.AddSingleton<IAdaptadorEnergiaWindows>(adaptadorEnergia);
        services.AddSingleton<IColetorDesempenho>(new ColetorDesempenhoFixo());
        services.AddSingleton<IColetorBateria>(new ColetorBateriaFixo());
        services.AddSingleton<IColetorTermico>(new ColetorTermicoFixo());
        services.AddSingleton<IColetorRede>(new ColetorRedeFixo());
        services.AddSingleton<IColetorSamsung>(new ColetorSamsungFixo());
        services.AddSingleton(sp => new GerenciadorAcoesEnergia(
            sp.GetRequiredService<IControleEnergia>(),
            relogio,
            (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct)));

        try
        {
            await using var provider = services.BuildServiceProvider();
            await VincularProprietarioAsync(provider, relogio, transporte);

            var servidorIpc = provider.GetRequiredService<ServidorIpcNamedPipe>();
            var gateway = provider.GetRequiredService<GatewayTelegram>();
            var acoes = provider.GetRequiredService<GerenciadorAcoesEnergia>();

            var despachanteTray = new DespachanteAcoesSessaoWindows(relogio, executorSessao);
            var viewModel = new PainelBandejaViewModel(relogio);
            await using var gerenciadorTray = new GerenciadorConexaoIpcBandeja(
                new OpcoesIpcCliente
                {
                    NomePipe = nomePipe,
                    SidServidorEsperado = sidAtual,
                    PoliticaTimeout = new PoliticaTimeoutIpc(
                        TimeoutConexao: TimeSpan.FromSeconds(2),
                        TimeoutHandshake: TimeSpan.FromSeconds(2),
                        TimeoutLeituraEscrita: TimeSpan.FromSeconds(2),
                        IntervaloPing: TimeSpan.FromSeconds(10))
                },
                relogio,
                new ResolvedorIdentidadePipeWindows(),
                despachanteTray,
                viewModel);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var tarefaServidor = servidorIpc.ExecutarAsync(cts.Token);
            await servidorIpc.AguardarServidorProntoAsync(cts.Token);
            var tarefaTray = gerenciadorTray.ExecutarLoopAsync(cts.Token);
            await servidorIpc.AguardarSessaoConectadaAsync(cts.Token);

            // D10: usuário terceiro rejeitado sem tocar adaptadores.
            var resTerceiro = await gateway.ProcessarAtualizacaoAsync(
                CriarMensagem(10, 777999, "/brilho 20", relogio.AgoraUtc),
                BotId,
                cts.Token);
            Assert.False(resTerceiro.Autorizada);
            Assert.Equal(0, executorSessao.ChamadasBrilho);

            // D20: comando de texto expirado (>60s) descartado sem executar.
            var resExpirado = await gateway.ProcessarAtualizacaoAsync(
                CriarMensagem(11, DonoUserId, "/apagartela", relogio.AgoraUtc.AddSeconds(-65)),
                BotId,
                cts.Token);
            Assert.True(resExpirado.DescartadaPorExpiracao);
            Assert.Equal(0, executorSessao.ChamadasApagarTela);

            // N4.3 via IPC autenticado + ExecutorSessaoWindowsFake
            var resApagar = await gateway.ProcessarAtualizacaoAsync(
                CriarMensagem(12, DonoUserId, "/apagartela", relogio.AgoraUtc),
                BotId,
                cts.Token);
            Assert.True(executorSessao.TelaApagada);
            Assert.False(executorSessao.SessaoBloqueada);
            Assert.Contains("não substitui bloqueio", resApagar.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);

            await gateway.ProcessarAtualizacaoAsync(
                CriarMensagem(13, DonoUserId, "/brilho 35", relogio.AgoraUtc),
                BotId,
                cts.Token);
            Assert.Equal(35, executorSessao.Brilho);

            await gateway.ProcessarAtualizacaoAsync(
                CriarMensagem(14, DonoUserId, "/tempovideo 900 300", relogio.AgoraUtc),
                BotId,
                cts.Token);
            Assert.Equal(900, executorSessao.TempoVideoAc);
            Assert.Equal(300, executorSessao.TempoVideoDc);

            // /tampa via AdaptadorEnergiaWindowsFake
            await gateway.ProcessarAtualizacaoAsync(
                CriarMensagem(15, DonoUserId, "/tampa tomada continuar", relogio.AgoraUtc),
                BotId,
                cts.Token);
            Assert.Equal(AcaoTampa.ContinuarFuncionando, adaptadorEnergia.AcaoTampaTomada);

            // /bloquear exige confirmação D10/D20 e dispara LockWorkStation no fake via IPC
            await gateway.ProcessarAtualizacaoAsync(
                CriarMensagem(16, DonoUserId, "/bloquear", relogio.AgoraUtc),
                BotId,
                cts.Token);
            Assert.Equal(0, executorSessao.ChamadasBloquear);
            var cbBloquear = transporte.ObterMensagensComBotoes()[^1].Botoes[0][0].DadosCallback;
            await gateway.ProcessarAtualizacaoAsync(
                CriarCallback(17, DonoUserId, cbBloquear, "cb-bloq", relogio.AgoraUtc),
                BotId,
                cts.Token);
            Assert.Equal(1, executorSessao.ChamadasBloquear);
            Assert.True(executorSessao.SessaoBloqueada);

            // /hibernar indisponível -> avisa sem desligar
            await gateway.ProcessarAtualizacaoAsync(
                CriarMensagem(18, DonoUserId, "/hibernar", relogio.AgoraUtc),
                BotId,
                cts.Token);
            var cbHib = transporte.ObterMensagensComBotoes()[^1].Botoes[0][0].DadosCallback;
            var resHib = await gateway.ProcessarAtualizacaoAsync(
                CriarCallback(19, DonoUserId, cbHib, "cb-hib", relogio.AgoraUtc),
                BotId,
                cts.Token);
            Assert.Contains("indisponível", resHib.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, adaptadorEnergia.ChamadasHibernar);
            Assert.Equal(0, adaptadorEnergia.ChamadasDesligar);

            // /reiniciar confirmado -> contagem 30s -> executa após 30s no fake
            await gateway.ProcessarAtualizacaoAsync(
                CriarMensagem(20, DonoUserId, "/reiniciar", relogio.AgoraUtc),
                BotId,
                cts.Token);
            var cbReiniciar = transporte.ObterMensagensComBotoes()[^1].Botoes[0][0].DadosCallback;
            await gateway.ProcessarAtualizacaoAsync(
                CriarCallback(21, DonoUserId, cbReiniciar, "cb-rein", relogio.AgoraUtc),
                BotId,
                cts.Token);
            Assert.Equal(0, adaptadorEnergia.ChamadasReiniciar);
            relogio.Avancar(TimeSpan.FromSeconds(30));
            await acoes.ProcessarContagemSeVencidaAsync(cts.Token);
            Assert.Equal(1, adaptadorEnergia.ChamadasReiniciar);

            // /desligar confirmado -> /cancelar antes dos 30s impede desligamento
            await gateway.ProcessarAtualizacaoAsync(
                CriarMensagem(22, DonoUserId, "/desligar", relogio.AgoraUtc),
                BotId,
                cts.Token);
            var cbDesligar = transporte.ObterMensagensComBotoes()[^1].Botoes[0][0].DadosCallback;
            await gateway.ProcessarAtualizacaoAsync(
                CriarCallback(23, DonoUserId, cbDesligar, "cb-desl", relogio.AgoraUtc),
                BotId,
                cts.Token);
            relogio.Avancar(TimeSpan.FromSeconds(10));
            await gateway.ProcessarAtualizacaoAsync(
                CriarMensagem(24, DonoUserId, "/cancelar", relogio.AgoraUtc),
                BotId,
                cts.Token);
            relogio.Avancar(TimeSpan.FromSeconds(25));
            await acoes.ProcessarContagemSeVencidaAsync(cts.Token);
            Assert.Equal(0, adaptadorEnergia.ChamadasDesligar);

            // ViewModel da bandeja refletiu eventos reais sem ModoSimulado
            Assert.Contains("sessão", viewModel.ResumoUltimoEventoSessao, StringComparison.OrdinalIgnoreCase);

            await cts.CancelAsync();
            await Task.WhenAll(tarefaServidor, tarefaTray);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task ControleTelaEDespachante_FalhasTimeoutCorrelacaoEDesconexao_FalhamClaramenteSemSucessoFicticio()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var executor = new ExecutorSessaoWindowsFake();
        var despachante = new DespachanteAcoesSessaoWindows(relogio, executor);

        // 1. N5 (AbrirAplicativoAutorizado) sem caminho local configurado falha honestamente como SessaoIndisponivel, nunca simulado como sucesso.
        var evAppN5 = await despachante.DespacharAsync(
            new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.AbrirAplicativoAutorizado, AplicativoSessaoAutorizado.T3Code, relogio.AgoraUtc),
            CancellationToken.None);
        Assert.Equal(StatusExecucaoSessao.SessaoIndisponivel, evAppN5.Status);
        Assert.False(evAppN5.ModoSimulado);

        // 2. Falha no executor Windows -> ControleTelaServico propaga falha e não altera estado.
        executor.FalharBrilho = true;
        var controleComDespachante = new ControleTelaServico(
            async (cmd, ct) => await despachante.DespacharAsync(cmd, ct).ConfigureAwait(false),
            relogio);

        var resBrilhoFalha = await controleComDespachante.AjustarBrilhoAsync(70);
        Assert.False(resBrilhoFalha.Sucesso);
        Assert.True(resBrilhoFalha.AvisoIndisponibilidade);
        Assert.False(resBrilhoFalha.ModoSimulado);
        Assert.Equal(47, executor.Brilho);

        // 3. Correlação divergente no IPC -> rejeitada claramente.
        var controleCorrelacaoErrada = new ControleTelaServico(
            (cmd, _) => Task.FromResult<EventoSessaoIpc?>(new EventoSessaoIpc(
                Guid.NewGuid(),
                Guid.NewGuid(), // ComandoId diferente
                cmd.Acao,
                AplicativoSessaoAutorizado.Nenhum,
                StatusExecucaoSessao.ExecutadoComSucesso,
                ModoSimulado: false,
                "Forjado",
                relogio.AgoraUtc)),
            relogio);

        var resCorrelacao = await controleCorrelacaoErrada.ApagarTelaSemBloquearAsync();
        Assert.False(resCorrelacao.Sucesso);
        Assert.Contains("dessincronizada", resCorrelacao.MensagemPtBr, StringComparison.OrdinalIgnoreCase);

        // 4. Timeout no IPC -> falha claramente sem reportar sucesso.
        var controleTimeout = new ControleTelaServico(
            (_, _) => throw new TimeoutException("Tempo limite excedido no pipe."),
            relogio);

        var resTimeout = await controleTimeout.ReacenderTelaAsync();
        Assert.False(resTimeout.Sucesso);
        Assert.True(resTimeout.AvisoIndisponibilidade);
        Assert.Contains("Tempo limite", resTimeout.MensagemPtBr, StringComparison.OrdinalIgnoreCase);

        // 5. Desconexão da bandeja durante AtivarModoAutonomoAsync faz rollback da tampa e não ativa modo autônomo.
        executor.FalharBrilho = false;
        executor.FalharApagarTela = true;
        var adaptador = new AdaptadorEnergiaWindowsFake
        {
            AcaoTampaTomada = AcaoTampa.Suspender,
            AcaoTampaBateria = AcaoTampa.Suspender
        };
        var energia = new ControleEnergiaServico(adaptador);
        var modos = new GerenciadorModosEnergia(energia, controleComDespachante, relogio);
        var perfis = new GerenciadorPerfisEnergia(controleComDespachante, energia);

        var resAutonomo = await modos.AtivarModoAutonomoAsync(TimeSpan.FromHours(1));
        Assert.False(resAutonomo.Sucesso);
        Assert.False(modos.ObterEstadoAtual().ModoAutonomoAtivo);
        Assert.Equal(AcaoTampa.Suspender, adaptador.AcaoTampaTomada);
        Assert.Equal(AcaoTampa.Suspender, adaptador.AcaoTampaBateria);

        executor.FalharBrilho = true;
        var resPerfil = await perfis.AplicarPerfilAsync("desempenho");
        Assert.False(resPerfil.Sucesso);
        Assert.Equal("equilibrado", perfis.PerfilAtivoId);
    }

    [Fact]
    public async Task MonitorModosEnergiaWorker_AvaliaPeriodicamente_ReageExpiracaoCarregadorBateriaERestauraConfiguracoesReais()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nb-cp4-worker-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        var relogio = new RelogioFalso(BaseUtc);
        var transporte = new TransporteTelegramSimulado();
        var adaptadorEnergia = new AdaptadorEnergiaWindowsFake
        {
            AcaoTampaTomada = AcaoTampa.Suspender,
            AcaoTampaBateria = AcaoTampa.Suspender,
            HibernacaoDisponivel = false,
            NaTomada = true,
            NivelBateria = 80
        };
        var executorSessao = new ExecutorSessaoWindowsFake
        {
            TelaApagada = false,
            SuspensaoInibida = false
        };
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var nomePipe = $"NotebookBot.Test.{Guid.NewGuid():N}";

        var services = new ServiceCollection();
        services.AddLogging();
        services.AdicionarServicosNotebookBot(opcoes =>
        {
            opcoes.CaminhoDiretorioDados = dir;
            opcoes.NomePipe = nomePipe;
            opcoes.SidProprietarioAutorizado = sidAtual;
        });

        services.AddSingleton<IRelogio>(relogio);
        services.AddSingleton<ICofreCredenciais>(new CofreMemoriaTeste());
        services.AddSingleton<ITransporteTelegram>(transporte);
        services.AddSingleton<IAdaptadorEnergiaWindows>(adaptadorEnergia);
        services.AddSingleton(new OpcoesMonitoramentoEnergia(TimeSpan.FromMilliseconds(25)));
        services.AddSingleton<IColetorDesempenho>(new ColetorDesempenhoFixo());
        services.AddSingleton<IColetorBateria>(new ColetorBateriaFixo());
        services.AddSingleton<IColetorTermico>(new ColetorTermicoFixo());
        services.AddSingleton<IColetorRede>(new ColetorRedeFixo());
        services.AddSingleton<IColetorSamsung>(new ColetorSamsungFixo());

        try
        {
            await using var provider = services.BuildServiceProvider();
            await VincularProprietarioAsync(provider, relogio, transporte);

            var servidorIpc = provider.GetRequiredService<ServidorIpcNamedPipe>();
            var modos = provider.GetRequiredService<GerenciadorModosEnergia>();
            modos.DefinirNivelCriticoBateria(15);

            var despachanteTray = new DespachanteAcoesSessaoWindows(relogio, executorSessao);
            var viewModel = new PainelBandejaViewModel(relogio);
            await using var gerenciadorTray = new GerenciadorConexaoIpcBandeja(
                new OpcoesIpcCliente
                {
                    NomePipe = nomePipe,
                    SidServidorEsperado = sidAtual
                },
                relogio,
                new ResolvedorIdentidadePipeWindows(),
                despachanteTray,
                viewModel);

            var worker = provider.GetServices<IHostedService>().OfType<MonitorModosEnergiaWorker>().Single();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var tarefaServidor = servidorIpc.ExecutarAsync(cts.Token);
            await servidorIpc.AguardarServidorProntoAsync(cts.Token);
            var tarefaTray = gerenciadorTray.ExecutarLoopAsync(cts.Token);
            await servidorIpc.AguardarSessaoConectadaAsync(cts.Token);

            // Inicia worker sem modo autônomo ativo -> zero alterações e zero novas mensagens.
            var mensagensAntesWorker = transporte.ObterMensagensEnviadas().Count;
            await worker.StartAsync(cts.Token);
            await Task.Delay(80, cts.Token);
            Assert.Equal(0, adaptadorEnergia.ChamadasDefinirTampa);
            Assert.Equal(mensagensAntesWorker, transporte.ObterMensagensEnviadas().Count);

            // Ativa /autonomo 2h
            var resAtivacao = await modos.AtivarModoAutonomoAsync(TimeSpan.FromHours(2), cts.Token);
            Assert.True(resAtivacao.Sucesso);
            Assert.Equal(AcaoTampa.ContinuarFuncionando, adaptadorEnergia.AcaoTampaTomada);
            Assert.Equal(AcaoTampa.ContinuarFuncionando, adaptadorEnergia.AcaoTampaBateria);
            Assert.True(executorSessao.TelaApagada);
            Assert.True(executorSessao.SuspensaoInibida);

            // Simula carregador desconectado + tampa fechada + bateria crítica (sem hibernação)
            adaptadorEnergia.NaTomada = false;
            adaptadorEnergia.EstadoTampa = EstadoTampa.Fechada;
            adaptadorEnergia.NivelBateria = 10;

            await AguardarCondicaoAsync(
                () => transporte.ObterMensagensEnviadas().Count >= mensagensAntesWorker + 3,
                TimeSpan.FromSeconds(5),
                cts.Token);

            var textos = transporte.ObterMensagensEnviadas().Select(m => m.TextoPtBr).ToArray();
            Assert.Contains(textos, t => t.Contains("carregador desconectado", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(textos, t => t.Contains("tampa fechada na bateria", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(textos, t => t.Contains("hibernação está indisponível", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(0, adaptadorEnergia.ChamadasDesligar);

            // Avança relógio até expirar -> worker restaura configurações reais anteriores e notifica dono
            relogio.Avancar(TimeSpan.FromHours(2));
            await AguardarCondicaoAsync(
                () => !modos.ObterEstadoAtual().ModoAutonomoAtivo,
                TimeSpan.FromSeconds(5),
                cts.Token);

            Assert.Equal(AcaoTampa.Suspender, adaptadorEnergia.AcaoTampaTomada);
            Assert.Equal(AcaoTampa.Suspender, adaptadorEnergia.AcaoTampaBateria);
            Assert.False(executorSessao.TelaApagada);
            Assert.False(executorSessao.SuspensaoInibida);
            Assert.Contains(
                transporte.ObterMensagensEnviadas(),
                m => m.TextoPtBr.Contains("configurações anteriores restauradas", StringComparison.OrdinalIgnoreCase));

            // Agora valida restauração parcial honesta se a bandeja cair antes de sair do modo autônomo
            var resAut2 = await modos.AtivarModoAutonomoAsync(TimeSpan.FromMinutes(30), cts.Token);
            Assert.True(resAut2.Sucesso);
            await gerenciadorTray.DisposeAsync();
            await cts.CancelAsync();
            await Task.WhenAll(tarefaServidor, tarefaTray);

            // Com bandeja desconectada, tampa ainda é restaurada no adaptador, e saída reporta falha parcial honesta.
            await worker.StopAsync(CancellationToken.None);
            var resSaidaSemBandeja = await modos.SairModoAutonomoAsync(CancellationToken.None);
            Assert.False(resSaidaSemBandeja.Sucesso);
            Assert.True(resSaidaSemBandeja.AvisoIndisponibilidade);
            Assert.Equal(AcaoTampa.Suspender, adaptadorEnergia.AcaoTampaTomada);
            Assert.Equal(AcaoTampa.Suspender, adaptadorEnergia.AcaoTampaBateria);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task FluxoAutenticado_HibernarDisponivelDesligarSemCancelarEModoTransporte_ExecutamSemForcarFechamento()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nb-cp4-hib-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        var relogio = new RelogioFalso(BaseUtc);
        var transporte = new TransporteTelegramSimulado();
        var adaptador = new AdaptadorEnergiaWindowsFake { HibernacaoDisponivel = true, NaTomada = true, NivelBateria = 90 };
        var executor = new ExecutorSessaoWindowsFake();
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var nomePipe = $"NotebookBot.Test.{Guid.NewGuid():N}";

        var services = new ServiceCollection();
        services.AddLogging();
        services.AdicionarServicosNotebookBot(opcoes =>
        {
            opcoes.CaminhoDiretorioDados = dir;
            opcoes.NomePipe = nomePipe;
            opcoes.SidProprietarioAutorizado = sidAtual;
        });

        services.AddSingleton<IRelogio>(relogio);
        services.AddSingleton<ICofreCredenciais>(new CofreMemoriaTeste());
        services.AddSingleton<ITransporteTelegram>(transporte);
        services.AddSingleton<IAdaptadorEnergiaWindows>(adaptador);
        services.AddSingleton<IColetorDesempenho>(new ColetorDesempenhoFixo());
        services.AddSingleton<IColetorBateria>(new ColetorBateriaFixo());
        services.AddSingleton<IColetorTermico>(new ColetorTermicoFixo());
        services.AddSingleton<IColetorRede>(new ColetorRedeFixo());
        services.AddSingleton<IColetorSamsung>(new ColetorSamsungFixo());
        services.AddSingleton(sp => new GerenciadorAcoesEnergia(
            sp.GetRequiredService<IControleEnergia>(),
            relogio,
            (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct)));

        try
        {
            await using var provider = services.BuildServiceProvider();
            await VincularProprietarioAsync(provider, relogio, transporte);

            var servidorIpc = provider.GetRequiredService<ServidorIpcNamedPipe>();
            var gateway = provider.GetRequiredService<GatewayTelegram>();
            var acoes = provider.GetRequiredService<GerenciadorAcoesEnergia>();
            var modos = provider.GetRequiredService<GerenciadorModosEnergia>();

            var despachanteTray = new DespachanteAcoesSessaoWindows(relogio, executor);
            await using var gerenciadorTray = new GerenciadorConexaoIpcBandeja(
                new OpcoesIpcCliente { NomePipe = nomePipe, SidServidorEsperado = sidAtual },
                relogio,
                new ResolvedorIdentidadePipeWindows(),
                despachanteTray,
                new PainelBandejaViewModel(relogio));

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var tarefaServidor = servidorIpc.ExecutarAsync(cts.Token);
            await servidorIpc.AguardarServidorProntoAsync(cts.Token);
            var tarefaTray = gerenciadorTray.ExecutarLoopAsync(cts.Token);
            await servidorIpc.AguardarSessaoConectadaAsync(cts.Token);

            // /transporte hibernar com hibernação disponível configura tampa para Hibernar e remove inibição
            var resTransporte = await gateway.ProcessarAtualizacaoAsync(
                CriarMensagem(10, DonoUserId, "/transporte hibernar", relogio.AgoraUtc),
                BotId,
                cts.Token);
            Assert.True(modos.ObterEstadoAtual().ModoTransporteAtivo, resTransporte.RespostaEnviadaPtBr);
            Assert.Equal(AcaoTampa.Hibernar, adaptador.AcaoTampaTomada);
            Assert.Equal(AcaoTampa.Hibernar, adaptador.AcaoTampaBateria);

            // /hibernar confirmado executa via adaptador
            await gateway.ProcessarAtualizacaoAsync(
                CriarMensagem(11, DonoUserId, "/hibernar", relogio.AgoraUtc),
                BotId,
                cts.Token);
            var cbHib = transporte.ObterMensagensComBotoes()[^1].Botoes[0][0].DadosCallback;
            var resHib = await gateway.ProcessarAtualizacaoAsync(
                CriarCallback(12, DonoUserId, cbHib, "cb-hib-ok", relogio.AgoraUtc),
                BotId,
                cts.Token);
            Assert.Contains("Hibernação acionada", resHib.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1, adaptador.ChamadasHibernar);

            // /desligar confirmado sem /cancelar executa após 30s
            await gateway.ProcessarAtualizacaoAsync(
                CriarMensagem(13, DonoUserId, "/desligar", relogio.AgoraUtc),
                BotId,
                cts.Token);
            var cbDesl = transporte.ObterMensagensComBotoes()[^1].Botoes[0][0].DadosCallback;
            await gateway.ProcessarAtualizacaoAsync(
                CriarCallback(14, DonoUserId, cbDesl, "cb-desl-ok", relogio.AgoraUtc),
                BotId,
                cts.Token);
            Assert.Equal(0, adaptador.ChamadasDesligar);
            relogio.Avancar(TimeSpan.FromSeconds(30));
            await acoes.ProcessarContagemSeVencidaAsync(cts.Token);
            Assert.Equal(1, adaptador.ChamadasDesligar);

            await cts.CancelAsync();
            await Task.WhenAll(tarefaServidor, tarefaTray);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void AdaptadoresProducao_NaoContemComandosLivresOuForcarFechamento()
    {
        var raiz = LocalizarRaizRepositorio();
        string[] arquivos =
        [
            Path.Combine(raiz, "src", "NotebookBot.Service", "Energia", "AdaptadorEnergiaWindows.cs"),
            Path.Combine(raiz, "src", "NotebookBot.Service", "Energia", "ControleEnergiaServico.cs"),
            Path.Combine(raiz, "src", "NotebookBot.Service", "Energia", "ControleTelaServico.cs"),
            Path.Combine(raiz, "src", "NotebookBot.Tray", "ExecutorSessaoWindows.cs"),
            Path.Combine(raiz, "src", "NotebookBot.Tray", "DespachanteAcoesSessaoWindows.cs")
        ];

        string[] proibidos =
        [
            "Process.Start",
            "cmd.exe",
            "powershell",
            "shutdown.exe",
            "EWX_FORCE",
            "EwxForce",
            "EWX_FORCEIFHUNG",
            "forceCritical: true"
        ];

        foreach (var arquivo in arquivos)
        {
            Assert.True(File.Exists(arquivo), $"Arquivo ausente: {arquivo}");
            var conteudo = File.ReadAllText(arquivo);
            foreach (var termo in proibidos)
            {
                Assert.DoesNotContain(termo, conteudo, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private static async Task AguardarCondicaoAsync(Func<bool> condicao, TimeSpan limite, CancellationToken cancellationToken)
    {
        var inicio = DateTime.UtcNow;
        while (!condicao())
        {
            if (DateTime.UtcNow - inicio > limite)
            {
                throw new TimeoutException("Condição esperada pelo teste não foi atingida dentro do prazo.");
            }

            await Task.Delay(15, cancellationToken);
        }
    }

    private static string LocalizarRaizRepositorio()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NotebookBot.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("NotebookBot.sln não encontrado.");
    }
}
