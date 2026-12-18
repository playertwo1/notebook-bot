using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telemetria;
using NotebookBot.Core.Telegram;
using NotebookBot.Service;
using NotebookBot.Service.Ipc;
using Xunit;

namespace NotebookBot.Tests;

public sealed class RefatoracaoIpcEManagersTests
{
    private sealed class RelogioControlado : IRelogio
    {
        public DateTimeOffset AgoraUtc { get; set; } = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class ColetorDesempenhoFalso : IColetorDesempenho
    {
        public Task<DesempenhoSistema> ColetarAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException("Stub apenas para validação de DI fora do Windows.");
    }

    private sealed class CofreEmMemoria : ICofreCredenciais
    {
        public string? Token { get; set; } = "123456:token-teste-valido";
        public Task<string?> ObterTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(Token);
        public Task SalvarTokenAsync(string token, CancellationToken cancellationToken = default) { Token = token; return Task.CompletedTask; }
        public Task RemoverTokenAsync(CancellationToken cancellationToken = default) { Token = null; return Task.CompletedTask; }
        public Task<bool> PossuiTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(!string.IsNullOrWhiteSpace(Token));
    }

    private sealed class TransporteFalso : ITransporteTelegram
    {
        public List<(long ChatId, string Texto)> Mensagens { get; } = [];
        public List<(long ChatId, string Texto, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> Botoes)> MensagensComBotoes { get; } = [];
        public List<(string CallbackId, string? Texto)> RespostasCallback { get; } = [];

        public Task<IdentidadeBotTelegram> ObterIdentidadeBotAsync(string tokenBot, CancellationToken cancellationToken = default) =>
            Task.FromResult(new IdentidadeBotTelegram(999001, "notebook_bot_teste", "Notebook Bot"));

        public Task<IReadOnlyList<AtualizacaoTelegram>> ReceberAtualizacoesAsync(string tokenBot, long offset, TimeSpan timeoutLongPolling, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AtualizacaoTelegram>>([]);

        public Task EnviarMensagemAsync(string tokenBot, long chatId, string textoPtBr, CancellationToken cancellationToken = default)
        {
            Mensagens.Add((chatId, textoPtBr));
            return Task.CompletedTask;
        }

        public Task EnviarMensagemComBotoesAsync(string tokenBot, long chatId, string textoPtBr, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline, CancellationToken cancellationToken = default)
        {
            MensagensComBotoes.Add((chatId, textoPtBr, botoesInline));
            return Task.CompletedTask;
        }

        public Task<long> EnviarMensagemComBotoesRetornandoIdAsync(string tokenBot, long chatId, string textoPtBr, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline, CancellationToken cancellationToken = default)
        {
            MensagensComBotoes.Add((chatId, textoPtBr, botoesInline));
            return Task.FromResult(42L);
        }

        public Task EditarMensagemComBotoesAsync(string tokenBot, long chatId, long mensagemId, string textoPtBr, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task FixarMensagemAsync(string tokenBot, long chatId, long mensagemId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ResponderCallbackAsync(string tokenBot, string callbackId, string? textoAvisoPtBr, CancellationToken cancellationToken = default)
        {
            RespostasCallback.Add((callbackId, textoAvisoPtBr));
            return Task.CompletedTask;
        }

        public Task EnviarFotoAsync(string tokenBot, long chatId, byte[] png, string legendaPtBr, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task EnviarDocumentoAsync(string tokenBot, long chatId, byte[] conteudo, string nomeArquivo, string legendaPtBr, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class ControleEnergiaFalso : IControleEnergia
    {
        public AcaoTampa AcaoTomada { get; set; } = AcaoTampa.Suspender;
        public AcaoTampa AcaoBateria { get; set; } = AcaoTampa.Suspender;
        public bool FalharNaBateria { get; set; }
        public PlanoEnergiaBase Plano { get; set; } = PlanoEnergiaBase.Equilibrado;
        public string Esquema { get; set; } = "381b4222-f694-41f0-9685-ff5bb260df2e";

        public Task<EstadoEnergiaSistema> ConsultarEstadoEnergiaAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new EstadoEnergiaSistema(
                AcaoTampaTomada: AcaoTomada,
                AcaoTampaBateria: AcaoBateria,
                EstadoTampa: EstadoTampa.Aberta,
                PlanoEnergiaAtivo: Plano,
                HibernacaoDisponivel: true,
                NaTomada: true,
                NivelBateriaPercentual: 80,
                ModoSimulado: true,
                EsquemaEnergiaAtivoId: Esquema));

        public Task<bool> ConsultarDisponibilidadeHibernacaoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<ResultadoOperacaoEnergia> DefinirAcaoTampaAsync(TipoAlimentacao alimentacao, AcaoTampa acao, CancellationToken cancellationToken = default)
        {
            if (alimentacao == TipoAlimentacao.Bateria && FalharNaBateria)
            {
                return Task.FromResult(ResultadoOperacaoEnergia.Falha("Falha simulada na bateria", modoSimulado: true));
            }

            if (alimentacao == TipoAlimentacao.Tomada) AcaoTomada = acao;
            else AcaoBateria = acao;

            return Task.FromResult(ResultadoOperacaoEnergia.Ok("OK", modoSimulado: true));
        }

        public Task<ResultadoOperacaoEnergia> AplicarPlanoEnergiaAsync(PlanoEnergiaBase plano, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Plano aplicado", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> SuspenderAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Suspenso", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> HibernarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Hibernado", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> DesligarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Desligado", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> ReiniciarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Reiniciado", modoSimulado: true));
    }

    private sealed class ControleTelaFalso : IControleTela
    {
        public bool TelaApagada { get; set; }
        public bool SuspensaoInibida { get; set; }
        public int ChamadasReacender { get; private set; }

        public Task<EstadoTela> ConsultarEstadoTelaAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new EstadoTela(TelaApagada, false, 80, 600, 300, SuspensaoInibida, null, ModoSimulado: true));

        public Task<ResultadoOperacaoEnergia> ApagarTelaSemBloquearAsync(CancellationToken cancellationToken = default)
        {
            TelaApagada = true;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Tela apagada", modoSimulado: true));
        }

        public Task<ResultadoOperacaoEnergia> ReacenderTelaAsync(CancellationToken cancellationToken = default)
        {
            ChamadasReacender++;
            TelaApagada = false;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Tela reacendida", modoSimulado: true));
        }

        public Task<ResultadoOperacaoEnergia> BloquearSessaoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Bloqueada", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> AjustarBrilhoAsync(int percentual, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Brilho ajustado", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> DefinirTempoDesligamentoVideoAsync(int segundosTomada, int segundosBateria, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Tempo atualizado", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> DefinirInibicaoSuspensaoAsync(bool inibir, string? motivoPtBr = null, CancellationToken cancellationToken = default)
        {
            SuspensaoInibida = inibir;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Inibição atualizada", modoSimulado: true));
        }
    }

    private sealed class RepositorioModosMemoria : IRepositorioEstadoModosEnergia
    {
        public EstadoDuravelModoAutonomo? Estado { get; set; }
        public EstadoDuravelModoAutonomo? CarregarSeExistir() => Estado;
        public Task SalvarAsync(EstadoDuravelModoAutonomo estado, CancellationToken cancellationToken = default)
        {
            Estado = estado;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void ConfiguracaoServicoNotebookBot_NaoPossuiLambdasGetRequiredServiceDeServidorIpcEPassaValidateOnBuild()
    {
        var diretorioTemp = Path.Combine(Path.GetTempPath(), $"nb-di-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(diretorioTemp);
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AdicionarServicosNotebookBot(opcoes =>
            {
                opcoes.CaminhoDiretorioDados = diretorioTemp;
                opcoes.ModoSimulado = true;
                opcoes.NomePipe = $"NotebookBot.DiTest.{Guid.NewGuid():N}";
            });
            services.AddSingleton<ICofreCredenciais>(new CofreEmMemoria());
            if (!OperatingSystem.IsWindows())
            {
                services.Replace(ServiceDescriptor.Singleton<IColetorDesempenho, ColetorDesempenhoFalso>());
            }

            using var provider = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true
            });

            var enviador = provider.GetRequiredService<IEnviadorComandosSessaoIpc>();
            var registro = provider.GetRequiredService<IRegistroCanalSessaoIpc>();
            var despachante = provider.GetRequiredService<IDespachanteRequisicoesPainel>();
            var servidor = provider.GetRequiredService<ServidorIpcNamedPipe>();

            Assert.Same(enviador, registro);
            Assert.NotNull(despachante);
            Assert.NotNull(servidor);
            Assert.NotNull(provider.GetRequiredService<IControleTela>());
            Assert.NotNull(provider.GetRequiredService<IGerenciadorProcessos>());
            Assert.NotNull(provider.GetRequiredService<IDetectorAtividade>());
            Assert.NotNull(provider.GetRequiredService<IProvedorCotasOpenUsage>());
            Assert.NotNull(provider.GetRequiredService<GerenciadorModosEnergia>());
            Assert.NotNull(provider.GetRequiredService<RoteadorComandosTelegram>());
            Assert.NotNull(provider.GetRequiredService<GatewayTelegram>());
        }
        finally
        {
            if (Directory.Exists(diretorioTemp))
            {
                Directory.Delete(diretorioTemp, recursive: true);
            }
        }
    }

    [Fact]
    public async Task BarramentoComandosSessaoIpc_SemSessaoConectadaRetornaErroSeguroEValidaComando()
    {
        var relogio = new RelogioControlado();
        var barramento = new BarramentoComandosSessaoIpc(new OpcoesIpcServidor { ModoSimulado = true }, relogio);

        Assert.False(barramento.SessaoInterativaConectada);

        var invalido = await barramento.EnviarComandoSessaoAsync(
            new ComandoSessaoIpc(Guid.Empty, TipoAcaoSessao.ApagarTela, AplicativoSessaoAutorizado.Nenhum, relogio.AgoraUtc),
            CancellationToken.None);
        Assert.Equal(StatusExecucaoSessao.FalhaValidacao, invalido.Status);

        var evento = await barramento.EnviarComandoSessaoAsync(
            new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ApagarTela, AplicativoSessaoAutorizado.Nenhum, relogio.AgoraUtc),
            CancellationToken.None);

        Assert.Equal(StatusExecucaoSessao.SessaoIndisponivel, evento.Status);
        Assert.Contains("Nenhuma bandeja interativa", evento.ResumoSeguro);

        var eventoRecebido = new EventoSessaoIpc(
            Guid.NewGuid(),
            null,
            TipoAcaoSessao.ConsultarEstadoSessao,
            AplicativoSessaoAutorizado.Nenhum,
            StatusExecucaoSessao.ExecutadoComSucesso,
            ModoSimulado: true,
            ResumoSeguro: "OK",
            OcorridoEmUtc: relogio.AgoraUtc);
        barramento.RegistrarUltimoEvento(eventoRecebido);
        Assert.Equal(eventoRecebido, barramento.UltimoEventoSessao);
    }

    [Fact]
    public async Task DespachanteRequisicoesPainel_TrataTiposDePainelEVinculoEExigeChaveTransitoNaRotacao()
    {
        var relogio = new RelogioControlado();
        var barramento = new BarramentoComandosSessaoIpc(new OpcoesIpcServidor { ModoSimulado = true }, relogio);
        var despachante = new DespachanteRequisicoesPainel(
            relogio,
            barramento,
            NullLogger<DespachanteRequisicoesPainel>.Instance,
            gerenciadorVinculo: null,
            montadorPainel: null,
            processadorPainel: null,
            sinalPainel: null);

        Assert.True(despachante.PodeTratar(TipoMensagemIpc.SolicitarPainel));
        Assert.True(despachante.PodeTratar(TipoMensagemIpc.RotacionarToken));
        Assert.False(despachante.PodeTratar(TipoMensagemIpc.Ping));

        var envPainel = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.SolicitarPainel,
            new SolicitarPainelIpc(relogio.AgoraUtc),
            relogio.AgoraUtc);
        var respPainel = await despachante.DespacharAsync(envPainel, chaveTransitoSessao: null, CancellationToken.None);
        Assert.NotNull(respPainel);
        Assert.Equal(TipoMensagemIpc.ErroProtocolo, respPainel!.Tipo);
        Assert.Equal("painel_indisponivel", EnquadramentoIpc.DesserializarPayload<ErroProtocoloIpc>(respPainel).Codigo);

        var envRotacao = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.RotacionarToken,
            new RotacionarTokenIpc("nonce", "ct", "tag"),
            relogio.AgoraUtc);
        var respRotacao = await despachante.DespacharAsync(envRotacao, chaveTransitoSessao: null, CancellationToken.None);
        Assert.NotNull(respRotacao);
        Assert.Equal(TipoMensagemIpc.ErroProtocolo, respRotacao!.Tipo);
        Assert.Equal("vinculo_indisponivel", EnquadramentoIpc.DesserializarPayload<ErroProtocoloIpc>(respRotacao).Codigo);
    }

    [Fact]
    public async Task GerenciadorModosEnergia_AtivacaoFalhaParcialFazRollbackERecuperacaoBootNaoLigaTela()
    {
        var relogio = new RelogioControlado();
        var energia = new ControleEnergiaFalso { FalharNaBateria = true };
        var tela = new ControleTelaFalso();
        var repo = new RepositorioModosMemoria();

        var gerenciador = new GerenciadorModosEnergia(energia, tela, relogio, repo);
        var falha = await gerenciador.AtivarModoAutonomoAsync();

        Assert.False(falha.Sucesso);
        Assert.Equal(AcaoTampa.Suspender, energia.AcaoTomada);
        Assert.False(gerenciador.ObterEstadoAtual().ModoAutonomoAtivo);

        // Ativação bem-sucedida seguida de reinício simulado
        energia.FalharNaBateria = false;
        var ok = await gerenciador.AtivarModoAutonomoAsync(TimeSpan.FromHours(1));
        Assert.True(ok.Sucesso);
        Assert.Equal(AcaoTampa.ContinuarFuncionando, energia.AcaoTomada);
        Assert.True(tela.TelaApagada);

        // Nova instância simulando reinício do serviço
        var gerenciadorPosBoot = new GerenciadorModosEnergia(energia, tela, relogio, repo);
        var rec = await gerenciadorPosBoot.RecuperarAposReinicioAsync();

        Assert.True(rec.Sucesso);
        Assert.Equal(AcaoTampa.Suspender, energia.AcaoTomada);
        Assert.Equal(AcaoTampa.Suspender, energia.AcaoBateria);
        Assert.Equal(0, tela.ChamadasReacender);
        Assert.False(tela.SuspensaoInibida);
    }

    [Fact]
    public async Task RoteadorEGatewayTelegram_RoteiamComandosBloqueiamNaoAutorizadoEExigemConfirmacao()
    {
        var relogio = new RelogioControlado();
        var cofre = new CofreEmMemoria();
        var transporte = new TransporteFalso();
        var tempDir = Path.Combine(Path.GetTempPath(), $"nb-gw-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var repoSeg = new RepositorioConfiguracaoSegura(tempDir);
            var cfgPersistida = new ConfiguracaoSegurancaPersistida
            {
                ProprietarioTelegramUserId = 1001,
                ProprietarioTelegramUsername = "dono",
                ProprietarioVinculadoEmUtc = relogio.AgoraUtc,
                BotId = 999001,
                BotUsername = "notebook_bot_teste",
                SessaoAtivaId = Guid.NewGuid(),
                VersaoSessao = 1
            };
            await File.WriteAllTextAsync(
                repoSeg.CaminhoArquivo,
                JsonSerializer.Serialize(cfgPersistida, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

            var vinculo = new GerenciadorVinculoTelegram(relogio, cofre, repoSeg, transporte);
            var roteador = new RoteadorComandosTelegram();
            var avaliador = new AvaliadorExpiracaoComandos(relogio);
            var gateway = new GatewayTelegram(relogio, cofre, transporte, vinculo, avaliador, roteador);

            // 1. Atualização ignorada não dispara resposta
            var ignorada = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
                2, TipoAtualizacaoTelegram.Ignorada, 1001, TipoChatTelegram.Privado, 1001, null, null, null, null, null, relogio.AgoraUtc));
            Assert.False(ignorada.Autorizada);

            // 2. Comando de texto expirado (> 60s) é descartado pela regra D20
            var expirado = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
                3, TipoAtualizacaoTelegram.Mensagem, 1001, TipoChatTelegram.Privado, 1001, null, null, "/status", null, null, relogio.AgoraUtc.AddSeconds(-90)));
            Assert.True(expirado.Autorizada);
            Assert.True(expirado.DescartadaPorExpiracao);

            // 3. Comando de leitura /ajuda funciona e retorna catálogo
            var ajuda = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
                4, TipoAtualizacaoTelegram.Mensagem, 1001, TipoChatTelegram.Privado, 1001, null, null, "/ajuda", null, null, relogio.AgoraUtc));
            Assert.True(ajuda.Autorizada);
            Assert.False(ajuda.DescartadaPorExpiracao);
            Assert.Contains("/status", ajuda.RespostaEnviadaPtBr);

            // 4. Controle por callback exige confirmação de uso único e aceita cancelamento
            var solicitarControle = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
                5, TipoAtualizacaoTelegram.CallbackQuery, 1001, TipoChatTelegram.Privado, 1001, null, null, null, "cb-1", "controle:apagar_tela", relogio.AgoraUtc),
                botId: 999001);
            Assert.True(solicitarControle.Autorizada);
            Assert.Contains("Confirma", solicitarControle.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);
            Assert.Single(transporte.MensagensComBotoes);

            var callbackCancelar = transporte.MensagensComBotoes[0].Botoes[0][1].DadosCallback;
            var cancelamento = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
                6, TipoAtualizacaoTelegram.CallbackQuery, 1001, TipoChatTelegram.Privado, 1001, null, null, null, "cb-2", callbackCancelar, relogio.AgoraUtc),
                botId: 999001);
            Assert.True(cancelamento.Autorizada);
            Assert.Contains("cancelada", cancelamento.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
