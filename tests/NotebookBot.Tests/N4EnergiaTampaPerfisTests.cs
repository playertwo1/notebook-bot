using NotebookBot.Core;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;
using NotebookBot.Tray;
using Xunit;

namespace NotebookBot.Tests;

public sealed class N4EnergiaTampaPerfisTests
{
    private sealed class ControleTelaSimuladoTeste : IControleTela
    {
        public bool TelaApagada { get; private set; }
        public bool SessaoBloqueada { get; private set; }
        public int Brilho { get; private set; } = 50;
        public int TempoVideoAc { get; private set; } = 1800;
        public int TempoVideoDc { get; private set; } = 600;
        public bool SuspensaoInibida { get; private set; }
        public string? MotivoInibicao { get; private set; }

        public Task<EstadoTela> ConsultarEstadoTelaAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new EstadoTela(TelaApagada, SessaoBloqueada, Brilho, TempoVideoAc, TempoVideoDc, SuspensaoInibida, MotivoInibicao, true));

        public Task<ResultadoOperacaoEnergia> ApagarTelaSemBloquearAsync(CancellationToken cancellationToken = default)
        {
            TelaApagada = true;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Simulado: tela apagada sem bloquear sessão.", true));
        }

        public Task<ResultadoOperacaoEnergia> ReacenderTelaAsync(CancellationToken cancellationToken = default)
        {
            TelaApagada = false;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Simulado: tela reacendida.", true));
        }

        public Task<ResultadoOperacaoEnergia> BloquearSessaoAsync(CancellationToken cancellationToken = default)
        {
            SessaoBloqueada = true;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Simulado: sessão bloqueada.", true));
        }

        public Task<ResultadoOperacaoEnergia> AjustarBrilhoAsync(int percentual, CancellationToken cancellationToken = default)
        {
            if (percentual is < 0 or > 100)
            {
                return Task.FromResult(ResultadoOperacaoEnergia.Falha("Brilho inválido.", true));
            }

            Brilho = percentual;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok($"Simulado: brilho {percentual}%.", true));
        }

        public Task<ResultadoOperacaoEnergia> DefinirTempoDesligamentoVideoAsync(int segundosTomada, int segundosBateria, CancellationToken cancellationToken = default)
        {
            TempoVideoAc = segundosTomada;
            TempoVideoDc = segundosBateria;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Simulado: tempo de vídeo atualizado.", true));
        }

        public Task<ResultadoOperacaoEnergia> DefinirInibicaoSuspensaoAsync(bool inibir, string? motivo = null, CancellationToken cancellationToken = default)
        {
            SuspensaoInibida = inibir;
            MotivoInibicao = inibir ? motivo : null;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Simulado: inibição atualizada.", true));
        }
    }

    private sealed class ControleEnergiaSimuladoTeste : IControleEnergia
    {
        public AcaoTampa? AcaoTampaTomada { get; set; } = AcaoTampa.ContinuarFuncionando;
        public AcaoTampa? AcaoTampaBateria { get; set; } = AcaoTampa.Suspender;
        public EstadoTampa EstadoTampa { get; set; } = EstadoTampa.Aberta;
        public PlanoEnergiaBase? PlanoAtivo { get; set; } = PlanoEnergiaBase.Equilibrado;
        public bool HibernacaoDisponivel { get; set; }
        public bool NaTomada { get; set; } = true;
        public int? NivelBateria { get; set; } = 85;

        public int ChamadasSuspender { get; private set; }
        public int ChamadasHibernar { get; private set; }
        public int ChamadasReiniciar { get; private set; }
        public int ChamadasDesligar { get; private set; }
        public int AlteracoesTampa { get; private set; }

        public Task<EstadoEnergiaSistema> ConsultarEstadoEnergiaAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new EstadoEnergiaSistema(AcaoTampaTomada, AcaoTampaBateria, EstadoTampa, PlanoAtivo, HibernacaoDisponivel, NaTomada, NivelBateria, true));

        public Task<bool> ConsultarDisponibilidadeHibernacaoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(HibernacaoDisponivel);

        public Task<ResultadoOperacaoEnergia> DefinirAcaoTampaAsync(TipoAlimentacao alimentacao, AcaoTampa acao, CancellationToken cancellationToken = default)
        {
            if (acao == AcaoTampa.Hibernar && !HibernacaoDisponivel)
            {
                return Task.FromResult(ResultadoOperacaoEnergia.Falha("Hibernação indisponível.", true, avisoIndisponibilidade: true));
            }

            AlteracoesTampa++;
            if (alimentacao == TipoAlimentacao.Tomada) AcaoTampaTomada = acao;
            else AcaoTampaBateria = acao;

            return Task.FromResult(ResultadoOperacaoEnergia.Ok($"Simulado: tampa {alimentacao} -> {acao}.", true));
        }

        public Task<ResultadoOperacaoEnergia> AplicarPlanoEnergiaAsync(PlanoEnergiaBase plano, CancellationToken cancellationToken = default)
        {
            PlanoAtivo = plano;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok($"Simulado: plano {plano}.", true));
        }

        public Task<ResultadoOperacaoEnergia> SuspenderAsync(CancellationToken cancellationToken = default)
        {
            ChamadasSuspender++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Simulado: suspenso.", true));
        }

        public Task<ResultadoOperacaoEnergia> HibernarAsync(CancellationToken cancellationToken = default)
        {
            if (!HibernacaoDisponivel)
            {
                return Task.FromResult(ResultadoOperacaoEnergia.Falha("Hibernação indisponível.", true, avisoIndisponibilidade: true));
            }

            ChamadasHibernar++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Simulado: hibernado.", true));
        }

        public Task<ResultadoOperacaoEnergia> ReiniciarAsync(CancellationToken cancellationToken = default)
        {
            ChamadasReiniciar++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Simulado: reiniciado.", true));
        }

        public Task<ResultadoOperacaoEnergia> DesligarAsync(CancellationToken cancellationToken = default)
        {
            ChamadasDesligar++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Simulado: desligado.", true));
        }
    }

    private sealed class CofreMemoriaTeste : ICofreCredenciais
    {
        private string? _token;
        public Task<bool> PossuiTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(!string.IsNullOrWhiteSpace(_token));
        public Task SalvarTokenAsync(string token, CancellationToken cancellationToken = default) { _token = token; return Task.CompletedTask; }
        public Task<string?> ObterTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(_token);
        public Task RemoverTokenAsync(CancellationToken cancellationToken = default) { _token = null; return Task.CompletedTask; }
    }

    private static async Task<(GatewayTelegram Gateway, TransporteTelegramSimulado Transporte, RepositorioConfiguracaoSegura Repo, RelogioFalso Relogio, ControleTelaSimuladoTeste Tela, ControleEnergiaSimuladoTeste Energia, GerenciadorAcoesEnergia Acoes)>
        CriarAmbienteGatewayAsync(bool hibernacaoDisponivel = false)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nb-n4-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var relogio = new RelogioFalso(new DateTimeOffset(2026, 12, 13, 15, 0, 0, TimeSpan.Zero));
        var tela = new ControleTelaSimuladoTeste();
        var energia = new ControleEnergiaSimuladoTeste { HibernacaoDisponivel = hibernacaoDisponivel };
        var modos = new GerenciadorModosEnergia(energia, tela, relogio);
        var perfis = new GerenciadorPerfisEnergia(tela, energia);
        var acoes = new GerenciadorAcoesEnergia(
            energia,
            relogio,
            (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));
        var roteador = new RoteadorComandosTelegram(
            agregadorTelemetria: null,
            controleTela: tela,
            gerenciadorModos: modos,
            gerenciadorPerfis: perfis,
            gerenciadorAcoes: acoes);

        var repo = new RepositorioConfiguracaoSegura(dir);
        var cofre = new CofreMemoriaTeste();
        const string tokenSintetico = "123456:TOKEN_FAKE_TESTE";
        var transporte = new TransporteTelegramSimulado();
        transporte.RegistrarBot(tokenSintetico, new IdentidadeBotTelegram(100, "nb_teste", "Notebook Bot Teste"));

        var vinculo = new GerenciadorVinculoTelegram(relogio, cofre, repo, transporte);
        await vinculo.RotacionarTokenLocalAsync(tokenSintetico);
        var desafio = vinculo.GerarDesafioLocal();
        var (_, solicitacao, _) = vinculo.ProcessarTentativaDesafioTelegram(
            CriarMensagem(1, 999001, $"/vincular {desafio.CodigoTemporario}", relogio.AgoraUtc),
            desafio.CodigoTemporario);
        await vinculo.ConfirmarVinculoLocalAsync(solicitacao!.SolicitacaoId, 999001);

        var gateway = new GatewayTelegram(
            relogio,
            cofre,
            transporte,
            vinculo,
            new AvaliadorExpiracaoComandos(relogio),
            roteador,
            registrarLogSeguro: null,
            confirmacoesCallback: new GerenciadorConfirmacoesCallback(relogio),
            repositorioControles: new RepositorioControleUpdatesTelegram(dir));

        return (gateway, transporte, repo, relogio, tela, energia, acoes);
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

    [Fact]
    public async Task ControleTela_ApagarSemBloquear_Brilho_TempoVideo_Inibicao_E_BloquearExplicito()
    {
        var tela = new ControleTelaSimuladoTeste();

        var resApagar = await tela.ApagarTelaSemBloquearAsync();
        Assert.True(resApagar.Sucesso);
        Assert.True(tela.TelaApagada);
        Assert.False(tela.SessaoBloqueada);

        await tela.ReacenderTelaAsync();
        Assert.False(tela.TelaApagada);

        await tela.AjustarBrilhoAsync(75);
        await tela.DefinirTempoDesligamentoVideoAsync(900, 300);
        await tela.DefinirInibicaoSuspensaoAsync(true, "Compilação");
        await tela.BloquearSessaoAsync();

        var estado = await tela.ConsultarEstadoTelaAsync();
        Assert.True(estado.SessaoBloqueada);
        Assert.Equal(75, estado.BrilhoPercentual);
        Assert.Equal(900, estado.TempoDesligamentoVideoAcSegundos);
        Assert.Equal(300, estado.TempoDesligamentoVideoDcSegundos);
        Assert.True(estado.SuspensaoInibida);
    }

    [Fact]
    public async Task IpcDespachanteTray_ExecutaAcoesTipadasN4_EValidaLimites()
    {
        var relogio = new RelogioFalso(DateTimeOffset.UtcNow);
        var despachante = new DespachanteAcoesSessaoSimulado(relogio);

        var brilhoInvalido = new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.AjustarBrilho, AplicativoSessaoAutorizado.Nenhum, relogio.AgoraUtc, ParametroNumerico: 150);
        var evFalha = await despachante.DespacharAsync(brilhoInvalido, CancellationToken.None);
        Assert.Equal(StatusExecucaoSessao.FalhaValidacao, evFalha.Status);

        var evBrilho = await despachante.DespacharAsync(
            new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.AjustarBrilho, AplicativoSessaoAutorizado.Nenhum, relogio.AgoraUtc, ParametroNumerico: 35),
            CancellationToken.None);
        Assert.Equal(StatusExecucaoSessao.SimuladoComSucesso, evBrilho.Status);
        Assert.Equal(35, despachante.BrilhoSimulado);

        await despachante.DespacharAsync(
            new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.BloquearSessao, AplicativoSessaoAutorizado.Nenhum, relogio.AgoraUtc),
            CancellationToken.None);
        Assert.True(despachante.SessaoBloqueadaSimulada);
    }

    [Fact]
    public async Task ModoAutonomo_ComDuracao_RestauraConfiguracoesAoExpirar_EEmitirAlertas()
    {
        var relogio = new RelogioFalso(new DateTimeOffset(2026, 12, 13, 15, 0, 0, TimeSpan.Zero));
        var tela = new ControleTelaSimuladoTeste();
        var energia = new ControleEnergiaSimuladoTeste
        {
            AcaoTampaTomada = AcaoTampa.Suspender,
            AcaoTampaBateria = AcaoTampa.Suspender,
            HibernacaoDisponivel = false,
            NaTomada = true,
            NivelBateria = 80
        };
        var modos = new GerenciadorModosEnergia(energia, tela, relogio);
        modos.DefinirNivelCriticoBateria(15);

        Assert.False(modos.ObterEstadoAtual().EscolhaExplicitaTampaRegistrada);

        var ativacao = await modos.AtivarModoAutonomoAsync(TimeSpan.FromHours(4));
        Assert.True(ativacao.Sucesso);
        Assert.True(tela.TelaApagada);
        Assert.True(tela.SuspensaoInibida);
        Assert.Equal(AcaoTampa.ContinuarFuncionando, energia.AcaoTampaTomada);
        Assert.Equal(AcaoTampa.ContinuarFuncionando, energia.AcaoTampaBateria);

        // Simula desconexão do carregador + tampa fechada na bateria + bateria crítica sem hibernação
        energia.NaTomada = false;
        energia.EstadoTampa = EstadoTampa.Fechada;
        energia.NivelBateria = 10;

        var alertas = await modos.AvaliarEventosModoAutonomoAsync();
        Assert.Contains(alertas, a => a.Contains("carregador desconectado", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(alertas, a => a.Contains("tampa fechada na bateria", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(alertas, a => a.Contains("hibernação está indisponível", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, energia.ChamadasDesligar);

        // Avança 4 horas no relógio falso -> modo autônomo expira e restaura configurações anteriores
        relogio.Avancar(TimeSpan.FromHours(4));
        var alertasExpiracao = await modos.AvaliarEventosModoAutonomoAsync();
        Assert.Contains(alertasExpiracao, a => a.Contains("expirado", StringComparison.OrdinalIgnoreCase));
        Assert.False(modos.ObterEstadoAtual().ModoAutonomoAtivo);
        Assert.Equal(AcaoTampa.Suspender, energia.AcaoTampaTomada);
        Assert.Equal(AcaoTampa.Suspender, energia.AcaoTampaBateria);
        Assert.False(tela.TelaApagada);
        Assert.False(tela.SuspensaoInibida);
    }

    [Fact]
    public async Task ModoTransporte_DesativaAutonomo_ERestauraSuspensaoSemSubstituirPorDesligamento()
    {
        var relogio = new RelogioFalso(DateTimeOffset.UtcNow);
        var tela = new ControleTelaSimuladoTeste();
        var energia = new ControleEnergiaSimuladoTeste { HibernacaoDisponivel = false };
        var modos = new GerenciadorModosEnergia(energia, tela, relogio);

        await modos.AtivarModoAutonomoAsync();
        var res = await modos.AtivarModoTransporteAsync(preferirHibernacao: true);

        Assert.True(res.Sucesso);
        Assert.True(res.AvisoIndisponibilidade);
        Assert.False(modos.ObterEstadoAtual().ModoAutonomoAtivo);
        Assert.True(modos.ObterEstadoAtual().ModoTransporteAtivo);
        Assert.Equal(AcaoTampa.Suspender, energia.AcaoTampaBateria);
        Assert.Equal(0, energia.ChamadasDesligar);
    }

    [Fact]
    public async Task PerfisEnergia_ConservarTampa_ManualPrevaleceAteReativarInteligente_ECrudPersonalizado()
    {
        var tela = new ControleTelaSimuladoTeste();
        var energia = new ControleEnergiaSimuladoTeste
        {
            AcaoTampaTomada = AcaoTampa.Suspender,
            AcaoTampaBateria = AcaoTampa.Suspender
        };
        var perfis = new GerenciadorPerfisEnergia(tela, energia);

        perfis.ReativarInteligente();
        Assert.Equal(ModoPrecedenciaPerfil.InteligenteAtivo, perfis.ModoPrecedencia);

        // Seleção manual de /desempenho prevalece e conserva tampa atual
        var resManual = await perfis.AplicarPerfilAsync("/desempenho", origemAutomatica: false);
        Assert.True(resManual.Sucesso);
        Assert.Equal(ModoPrecedenciaPerfil.ManualPrevalece, perfis.ModoPrecedencia);
        Assert.Equal(0, energia.AlteracoesTampa);

        // Regra automática não pode sobrescrever seleção manual
        var resAuto = await perfis.AplicarPerfilAsync("economico", origemAutomatica: true);
        Assert.False(resAuto.Sucesso);
        Assert.Equal("desempenho", perfis.PerfilAtivoId);

        // Após reativar /inteligente, regra automática volta a funcionar
        perfis.ReativarInteligente();
        var resAutoDepois = await perfis.AplicarPerfilAsync("modoia", origemAutomatica: true);
        Assert.True(resAutoDepois.Sucesso);
        Assert.Equal("modoia", perfis.PerfilAtivoId);

        // CRUD /perfis
        var custom = new PerfilEnergia("foco", "Foco Total", false, 65, PlanoEnergiaBase.Desempenho, [], true, null, null, false, NivelNotificacaoPerfil.ApenasCriticas);
        Assert.True(perfis.CriarPerfilPersonalizado(custom).Sucesso);
        Assert.True(perfis.AtualizarPerfilPersonalizado(custom with { BrilhoPercentual = 70 }).Sucesso);
        Assert.True((await perfis.AplicarPerfilAsync("foco")).Sucesso);
        Assert.Equal(70, tela.Brilho);
        Assert.True(perfis.RemoverPerfilPersonalizado("foco").Sucesso);
        Assert.False(perfis.RemoverPerfilPersonalizado("economico").Sucesso);
    }

    [Fact]
    public async Task GatewayTelegram_DesligarExigeConfirmacaoRecente_ECancelamentoDentro30sImpedeDesligamento()
    {
        var (gateway, transporte, _, relogio, _, energia, acoes) = await CriarAmbienteGatewayAsync(hibernacaoDisponivel: false);

        // 1. Enviar /desligar não desliga diretamente: pede confirmação com botões
        var resCmd = await gateway.ProcessarAtualizacaoAsync(
            CriarMensagem(10, 999001, "/desligar", relogio.AgoraUtc),
            CancellationToken.None);

        Assert.True(resCmd.Autorizada);
        Assert.Contains("Confirmação necessária", resCmd.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, energia.ChamadasDesligar);
        var msgsBotoes = transporte.ObterMensagensComBotoes();
        Assert.Single(msgsBotoes);

        var callbackConfirmar = msgsBotoes[0].Botoes[0][0].DadosCallback;

        // 2. Confirmar dentro dos 60s inicia contagem regressiva de 30s (não bloqueante)
        var resConfirm = await gateway.ProcessarAtualizacaoAsync(
            CriarCallback(11, 999001, callbackConfirmar, "cb-1", relogio.AgoraUtc),
            CancellationToken.None);

        Assert.Contains("30s", resConfirm.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, energia.ChamadasDesligar);
        Assert.NotNull(acoes.ObterContagemPendente());

        // 3. Cancelar aos 15s impede desligamento mesmo após passar 30s
        relogio.Avancar(TimeSpan.FromSeconds(15));
        var resCancel = await gateway.ProcessarAtualizacaoAsync(
            CriarMensagem(12, 999001, "/cancelar", relogio.AgoraUtc),
            CancellationToken.None);

        Assert.Contains("cancelada", resCancel.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);

        relogio.Avancar(TimeSpan.FromSeconds(20));
        await acoes.ProcessarContagemSeVencidaAsync();
        Assert.Equal(0, energia.ChamadasDesligar);
    }

    [Fact]
    public async Task GatewayTelegram_HibernarIndisponivel_AvisaSemSubstituirPorDesligamento_ED17SemLigar()
    {
        var (gateway, transporte, _, relogio, _, energia, _) = await CriarAmbienteGatewayAsync(hibernacaoDisponivel: false);

        await gateway.ProcessarAtualizacaoAsync(
            CriarMensagem(20, 999001, "/hibernar", relogio.AgoraUtc),
            CancellationToken.None);

        var callbackConfirmar = transporte.ObterMensagensComBotoes()[0].Botoes[0][0].DadosCallback;
        var resHibernar = await gateway.ProcessarAtualizacaoAsync(
            CriarCallback(21, 999001, callbackConfirmar, "cb-2", relogio.AgoraUtc),
            CancellationToken.None);

        Assert.Contains("indisponível", resHibernar.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, energia.ChamadasHibernar);
        Assert.Equal(0, energia.ChamadasDesligar);

        // D17: comando de despertar remoto não existe
        var resD17 = await gateway.ProcessarAtualizacaoAsync(
            CriarMensagem(22, 999001, "/" + "ligar", relogio.AgoraUtc),
            CancellationToken.None);

        Assert.Contains("não reconhecido", resD17.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ContagemRegressiva30s_ExecutaDesligarSimuladoApos30sSemCancelamento()
    {
        var relogio = new RelogioFalso(new DateTimeOffset(2026, 12, 13, 16, 0, 0, TimeSpan.Zero));
        var energia = new ControleEnergiaSimuladoTeste();
        using var acoes = new GerenciadorAcoesEnergia(energia, relogio, (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));

        var (res, contagem) = await acoes.IniciarContagemRegressivaAsync(TipoAcaoEnergiaCritica.Reiniciar, "equilibrado", false);
        Assert.True(res.Sucesso);
        Assert.NotNull(contagem);
        Assert.Equal(0, energia.ChamadasReiniciar);

        relogio.Avancar(TimeSpan.FromSeconds(29));
        await acoes.ProcessarContagemSeVencidaAsync();
        Assert.Equal(0, energia.ChamadasReiniciar);

        relogio.Avancar(TimeSpan.FromSeconds(1));
        await acoes.ProcessarContagemSeVencidaAsync();
        Assert.Equal(1, energia.ChamadasReiniciar);
        Assert.Equal(0, energia.ChamadasDesligar);
    }
}
