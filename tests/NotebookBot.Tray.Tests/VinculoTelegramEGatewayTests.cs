using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using NotebookBot.Core;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;
using NotebookBot.Service;
using NotebookBot.Tray;
using Xunit;

namespace NotebookBot.Tests;

public sealed class VinculoTelegramEGatewayTests : IDisposable
{
    private const string TokenBotInicial = "111222333:AAFakeTokenInicialSinteticoN2";
    private const string TokenBotRotacionado = "111222333:BBFakeTokenRotacionadoSinteticoN2";
    private const string TokenOutroBot = "999888777:CCFakeTokenOutroBotSinteticoN2";
    private const long DonoUserId = 700100200;
    private const long SegundoDonoUserId = 800200300;
    private const long TerceiroUserId = 900300400;
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);

    private readonly string _diretorioTemporario;

    public VinculoTelegramEGatewayTests()
    {
        _diretorioTemporario = Path.Combine(
            Path.GetTempPath(),
            $"NotebookBot.N2.Gateway.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_diretorioTemporario);
    }

    public void Dispose()
    {
        if (Directory.Exists(_diretorioTemporario))
        {
            Directory.Delete(_diretorioTemporario, recursive: true);
        }
    }

    [Fact]
    public async Task StartSemCodigo_NaoAutoVinculaPrimeiroContato_D10D21()
    {
        var (gateway, gerenciador, transporte, _, _) = await CriarAmbienteAsync();

        var resultado = await gateway.ProcessarAtualizacaoAsync(CriarMensagemPrivada(1, DonoUserId, "/start", BaseUtc));

        Assert.False(resultado.Autorizada);
        Assert.Null(gerenciador.ProprietarioUserIdAtual);
        var status = await gerenciador.ObterStatusAsync();
        Assert.False(status.PossuiProprietarioVinculado);
        Assert.Contains(transporte.ObterMensagensEnviadas(), m => m.ChatId == DonoUserId && m.TextoPtBr.Contains("Nenhum vínculo automático", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VinculoComDesafio128Bits_UsoUnico5MinEConfirmacaoLocalExplicita_FuncionaERejeitaReusoOuExpiracao()
    {
        var (gateway, gerenciador, transporte, relogio, logs) = await CriarAmbienteAsync();

        // 1. Gera desafio local (128 bits => 26 chars Base32 sem hífens)
        var desafio = gerenciador.GerarDesafioLocal();
        var semHifens = desafio.CodigoTemporario.Replace("-", string.Empty, StringComparison.Ordinal);
        Assert.Equal(26, semHifens.Length);
        Assert.Equal(BaseUtc.AddMinutes(5), desafio.ExpiraEmUtc);

        // 2. Usuário envia código válido no Telegram: cria pendência, mas NÃO vincula ainda!
        var resDesafio = await gateway.ProcessarAtualizacaoAsync(
            CriarMensagemPrivada(10, DonoUserId, $"/vincular {desafio.CodigoTemporario}", BaseUtc.AddMinutes(1)));

        Assert.True(resDesafio.Autorizada);
        Assert.Null(gerenciador.ProprietarioUserIdAtual);

        var statusPendente = await gerenciador.ObterStatusAsync();
        Assert.NotNull(statusPendente.SolicitacaoPendente);
        Assert.Equal(DonoUserId, statusPendente.SolicitacaoPendente.UserId);

        // 3. Uso único: tentar reusar o mesmo código falha.
        var resReuso = await gateway.ProcessarAtualizacaoAsync(
            CriarMensagemPrivada(11, TerceiroUserId, $"/vincular {desafio.CodigoTemporario}", BaseUtc.AddMinutes(1)));
        Assert.False(resReuso.Autorizada);

        // 4. Confirmação local explícita conclui o vínculo.
        var (confirmado, _, _) = await gerenciador.ConfirmarVinculoLocalAsync(
            statusPendente.SolicitacaoPendente.SolicitacaoId,
            DonoUserId);
        Assert.True(confirmado);
        Assert.Equal(DonoUserId, gerenciador.ProprietarioUserIdAtual);

        // 5. Desafio expirado (> 5 min) é rejeitado.
        var desafioExpirado = gerenciador.GerarDesafioLocal();
        relogio.Avancar(TimeSpan.FromMinutes(6));
        var resExpirado = await gateway.ProcessarAtualizacaoAsync(
            CriarMensagemPrivada(12, TerceiroUserId, $"/vincular {desafioExpirado.CodigoTemporario}", relogio.AgoraUtc));
        Assert.False(resExpirado.Autorizada);

        // Nenhum token ou código temporário nos logs.
        Assert.All(logs, l => Assert.DoesNotContain(TokenBotInicial, l, StringComparison.Ordinal));
        Assert.All(logs, l => Assert.DoesNotContain(desafio.CodigoTemporario, l, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TrocaDeProprietarioSomenteLocal_InvalidaDesafiosESessoesAnterioresERejeitaAntigoDono()
    {
        var (gateway, gerenciador, transporte, relogio, _) = await CriarAmbienteAsync(vincularDonoInicial: true);
        var sessaoInicial = gerenciador.SessaoAtivaId;
        var versaoInicial = gerenciador.VersaoSessao;
        Assert.NotNull(sessaoInicial);

        // Gera desafio para troca de proprietário (e um desafio intermediário que deve ser invalidado).
        _ = gerenciador.GerarDesafioLocal();
        var desafioTroca = gerenciador.GerarDesafioLocal(ehTrocaProprietario: true);

        await gateway.ProcessarAtualizacaoAsync(
            CriarMensagemPrivada(20, SegundoDonoUserId, $"/start {desafioTroca.CodigoTemporario}", relogio.AgoraUtc));

        var statusPendente = await gerenciador.ObterStatusAsync();
        Assert.NotNull(statusPendente.SolicitacaoPendente);
        Assert.True(statusPendente.SolicitacaoPendente.EhTrocaProprietario);

        var (sucesso, _, donoAnterior) = await gerenciador.ConfirmarVinculoLocalAsync(
            statusPendente.SolicitacaoPendente.SolicitacaoId,
            SegundoDonoUserId);

        Assert.True(sucesso);
        Assert.Equal(DonoUserId, donoAnterior);
        Assert.Equal(SegundoDonoUserId, gerenciador.ProprietarioUserIdAtual);
        Assert.NotEqual(sessaoInicial, gerenciador.SessaoAtivaId);
        Assert.True(gerenciador.VersaoSessao > versaoInicial);

        // Antigo proprietário agora é tratado como terceiro não autorizado, gerando alerta para o novo dono!
        var tentativaAntigoDono = await gateway.ProcessarAtualizacaoAsync(
            CriarMensagemPrivada(21, DonoUserId, "/status", relogio.AgoraUtc));

        Assert.False(tentativaAntigoDono.Autorizada);
        Assert.NotNull(tentativaAntigoDono.TentativaNaoAutorizada);
        Assert.Contains(transporte.ObterMensagensEnviadas(), m =>
            m.ChatId == SegundoDonoUserId
            && m.TextoPtBr.Contains("Alerta de segurança", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RotacaoDeTokenLocal_ValidaIdentidadeDoBotEPreservaHistoricoEVinculo()
    {
        var (gateway, gerenciador, transporte, relogio, logs) = await CriarAmbienteAsync(vincularDonoInicial: true);
        var agendamento = new AgendamentoConfirmado(
            "agendamento-1",
            "suspender",
            DonoUserId,
            relogio.AgoraUtc,
            relogio.AgoraUtc.AddHours(2));
        gateway.DefinirAgendamentosConfirmados([agendamento]);

        var historicoAntes = gerenciador.HistoricoEventos.Count;

        // Rejeita token pertencente a outro BotId.
        var falhaOutroBot = await gerenciador.RotacionarTokenLocalAsync(TokenOutroBot);
        Assert.False(falhaOutroBot.Sucesso);
        Assert.Contains("BotId divergente", falhaOutroBot.MensagemSeguraPtBr, StringComparison.Ordinal);

        // Aceita novo token do mesmo bot e preserva vínculo + histórico + agendamentos.
        var ok = await gerenciador.RotacionarTokenLocalAsync(TokenBotRotacionado);
        Assert.True(ok.Sucesso);
        Assert.Equal(DonoUserId, gerenciador.ProprietarioUserIdAtual);
        Assert.True(gerenciador.HistoricoEventos.Count > historicoAntes);
        Assert.Single(gateway.ObterAgendamentosConfirmados());

        // Próximo comando já usa o token rotacionado no transporte.
        var resStatus = await gateway.ProcessarAtualizacaoAsync(
            CriarMensagemPrivada(30, DonoUserId, "/testeconexao", relogio.AgoraUtc));
        Assert.True(resStatus.Autorizada);
        Assert.Contains(transporte.ObterMensagensEnviadas(), m => m.Token == TokenBotRotacionado && m.ChatId == DonoUserId);
        Assert.All(logs, l => Assert.DoesNotContain(TokenBotRotacionado, l, StringComparison.Ordinal));
    }

    [Fact]
    public async Task GuardaAutorizacao_IgnoraGruposETerceiros_EAlertaProprietario()
    {
        var (gateway, _, transporte, relogio, logs) = await CriarAmbienteAsync(vincularDonoInicial: true);

        // Mensagem em grupo (mesmo que do UserId do dono) é bloqueada.
        var resGrupo = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            AtualizacaoId: 40,
            Tipo: TipoAtualizacaoTelegram.Mensagem,
            ChatId: -100555666,
            TipoChat: TipoChatTelegram.Grupo,
            UserId: DonoUserId,
            Username: "dono",
            NomeExibicao: "Dono",
            TextoMensagem: "/status",
            CallbackId: null,
            DadosCallback: null,
            EnviadoEmUtc: relogio.AgoraUtc));

        Assert.False(resGrupo.Autorizada);
        Assert.NotNull(resGrupo.TentativaNaoAutorizada);

        // Callback de terceiro é rejeitado e não responde ao callback.
        var resCallbackTerceiro = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            AtualizacaoId: 41,
            Tipo: TipoAtualizacaoTelegram.CallbackQuery,
            ChatId: TerceiroUserId,
            TipoChat: TipoChatTelegram.Privado,
            UserId: TerceiroUserId,
            Username: "intruso",
            NomeExibicao: "Intruso",
            TextoMensagem: null,
            CallbackId: "cb-intruso",
            DadosCallback: "atualizar_status",
            EnviadoEmUtc: relogio.AgoraUtc));

        Assert.False(resCallbackTerceiro.Autorizada);
        Assert.NotNull(resCallbackTerceiro.TentativaNaoAutorizada);
        Assert.DoesNotContain(transporte.ObterCallbacksRespondidos(), c => c.CallbackId == "cb-intruso");

        // Dono recebeu alertas de segurança em chat privado.
        var alertasDono = transporte.ObterMensagensEnviadas()
            .Where(m => m.ChatId == DonoUserId && m.TextoPtBr.Contains("Alerta de segurança", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, alertasDono.Length);
        Assert.NotEmpty(logs);
    }

    [Fact]
    public async Task RegraD20_DescartaComandosECallbacksAtrasadosAcimaDe60s_EPreservaAgendamentos()
    {
        var (gateway, _, transporte, relogio, _) = await CriarAmbienteAsync(vincularDonoInicial: true);
        var agendamento = new AgendamentoConfirmado(
            "agendamento-2",
            "desligar",
            DonoUserId,
            relogio.AgoraUtc,
            relogio.AgoraUtc.AddMinutes(30));
        gateway.DefinirAgendamentosConfirmados([agendamento]);

        // Comando com 61s de atraso -> descartado com aviso em pt-BR, agendamento preservado.
        var comandoExpirado = CriarMensagemPrivada(50, DonoUserId, "/status", relogio.AgoraUtc.AddSeconds(-61));
        var resExpirado = await gateway.ProcessarAtualizacaoAsync(comandoExpirado);

        Assert.True(resExpirado.Autorizada);
        Assert.True(resExpirado.DescartadaPorExpiracao);
        Assert.Contains("expirado", resExpirado.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.Single(resExpirado.AgendamentosPreservados);
        Assert.Equal(agendamento.AgendamentoId, resExpirado.AgendamentosPreservados[0].AgendamentoId);

        // Callback válido dentro de 60s é aceito e roteado.
        var callbackValido = new AtualizacaoTelegram(
            AtualizacaoId: 51,
            Tipo: TipoAtualizacaoTelegram.CallbackQuery,
            ChatId: DonoUserId,
            TipoChat: TipoChatTelegram.Privado,
            UserId: DonoUserId,
            Username: "dono",
            NomeExibicao: "Dono",
            TextoMensagem: null,
            CallbackId: "cb-ok",
            DadosCallback: "atualizar_status",
            EnviadoEmUtc: relogio.AgoraUtc.AddSeconds(-15));

        var resCallback = await gateway.ProcessarAtualizacaoAsync(callbackValido);
        Assert.True(resCallback.Autorizada);
        Assert.False(resCallback.DescartadaPorExpiracao);
        Assert.Contains("Proprietário vinculado", resCallback.RespostaEnviadaPtBr, StringComparison.Ordinal);
        Assert.Contains(transporte.ObterCallbacksRespondidos(), c => c.CallbackId == "cb-ok");
    }

    [Fact]
    public async Task FluxoIpcCompleto_TrayEService_GeraDesafioEConfirmaVinculoEmViewModelWpf()
    {
        var (_, gerenciador, _, relogio, _) = await CriarAmbienteAsync();
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var nomePipe = $"NotebookBot.N2.Ipc.{Guid.NewGuid():N}";
        using var loggerFactory = LoggerFactory.Create(_ => { });

        var servidor = new ServidorIpcNamedPipe(
            new OpcoesIpcServidor { NomePipe = nomePipe, SidProprietarioAutorizado = sidAtual },
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            loggerFactory.CreateLogger<ServidorIpcNamedPipe>(),
            gerenciador);

        var viewModel = new PainelBandejaViewModel(relogio);
        await using var gerenciadorBandeja = new GerenciadorConexaoIpcBandeja(
            new OpcoesIpcCliente { NomePipe = nomePipe, SidServidorEsperado = sidAtual },
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            new DespachanteAcoesSessaoSimulado(relogio),
            viewModel);

        var bandejaConectada = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        gerenciadorBandeja.EstadoAlterado += estado =>
        {
            if (estado == EstadoConexaoIpcBandeja.Conectado)
            {
                bandejaConectada.TrySetResult(true);
            }
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var tarefaServidor = servidor.ExecutarAsync(cts.Token);
        var tarefaBandeja = gerenciadorBandeja.ExecutarLoopAsync(cts.Token);

        try
        {
            await servidor.AguardarServidorProntoAsync(cts.Token);
            await servidor.AguardarSessaoConectadaAsync(cts.Token);
            await bandejaConectada.Task.WaitAsync(cts.Token);

            // 1. Bandeja gera desafio via IPC
            var desafioIpc = await gerenciadorBandeja.GerarDesafioVinculoAsync(ehTrocaProprietario: false, cts.Token);
            Assert.Equal(desafioIpc.CodigoTemporario, viewModel.CodigoDesafioTemporario);
            Assert.False(viewModel.PossuiSolicitacaoPendente);

            // 2. Telegram envia o código -> cria solicitação pendente (ainda não vinculado)
            var (aceito, solicitacao, _) = gerenciador.ProcessarTentativaDesafioTelegram(
                CriarMensagemPrivada(60, DonoUserId, $"/vincular {desafioIpc.CodigoTemporario}", relogio.AgoraUtc),
                desafioIpc.CodigoTemporario);
            Assert.True(aceito);
            Assert.NotNull(solicitacao);

            // 3. Bandeja atualiza status e exibe solicitação explícita do UserId
            await gerenciadorBandeja.AtualizarStatusVinculoAsync(cts.Token);
            Assert.True(viewModel.PossuiSolicitacaoPendente);
            Assert.Contains(DonoUserId.ToString(), viewModel.TextoSolicitacaoPendente, StringComparison.Ordinal);

            // 4. Bandeja confirma explicitamente via IPC
            var resultadoConfirmacao = await gerenciadorBandeja.ConfirmarVinculoAsync(
                solicitacao.SolicitacaoId,
                DonoUserId,
                cts.Token);
            Assert.True(resultadoConfirmacao.Sucesso);
            Assert.Equal(DonoUserId, gerenciador.ProprietarioUserIdAtual);
            Assert.False(viewModel.PossuiSolicitacaoPendente);
            Assert.Empty(viewModel.CodigoDesafioTemporario);
        }
        finally
        {
            await cts.CancelAsync();
            await Task.WhenAll(tarefaServidor, tarefaBandeja);
        }
    }

    private async Task<(
        GatewayTelegram Gateway,
        GerenciadorVinculoTelegram Gerenciador,
        TransporteTelegramSimulado Transporte,
        RelogioFalso Relogio,
        List<string> Logs)> CriarAmbienteAsync(bool vincularDonoInicial = false)
    {
        var relogio = new RelogioFalso(BaseUtc);
        var cofre = new CofreCredenciaisDpapi(Path.Combine(_diretorioTemporario, "cofre"), DataProtectionScope.LocalMachine);
        var repositorio = new RepositorioConfiguracaoSegura(Path.Combine(_diretorioTemporario, "config"));
        var transporte = new TransporteTelegramSimulado();

        transporte.RegistrarBot(TokenBotInicial, new IdentidadeBotTelegram(111222333, "notebook_bot_teste", "Notebook Bot Teste"));
        transporte.RegistrarBot(TokenBotRotacionado, new IdentidadeBotTelegram(111222333, "notebook_bot_teste", "Notebook Bot Teste"));
        transporte.RegistrarBot(TokenOutroBot, new IdentidadeBotTelegram(999888777, "outro_bot_teste", "Outro Bot"));

        var gerenciador = new GerenciadorVinculoTelegram(relogio, cofre, repositorio, transporte);
        var rotacaoInicial = await gerenciador.RotacionarTokenLocalAsync(TokenBotInicial);
        Assert.True(rotacaoInicial.Sucesso);

        var logs = new List<string>();
        var gateway = new GatewayTelegram(
            relogio,
            cofre,
            transporte,
            gerenciador,
            new AvaliadorExpiracaoComandos(relogio),
            new RoteadorComandosTelegram(),
            msg => logs.Add(msg));

        if (vincularDonoInicial)
        {
            var desafio = gerenciador.GerarDesafioLocal();
            var (aceito, solicitacao, _) = gerenciador.ProcessarTentativaDesafioTelegram(
                CriarMensagemPrivada(1, DonoUserId, $"/vincular {desafio.CodigoTemporario}", relogio.AgoraUtc),
                desafio.CodigoTemporario);
            Assert.True(aceito);
            var (ok, _, _) = await gerenciador.ConfirmarVinculoLocalAsync(solicitacao!.SolicitacaoId, DonoUserId);
            Assert.True(ok);
        }

        return (gateway, gerenciador, transporte, relogio, logs);
    }

    private static AtualizacaoTelegram CriarMensagemPrivada(
        long updateId,
        long userId,
        string texto,
        DateTimeOffset enviadoEmUtc)
    {
        return new AtualizacaoTelegram(
            AtualizacaoId: updateId,
            Tipo: TipoAtualizacaoTelegram.Mensagem,
            ChatId: userId,
            TipoChat: TipoChatTelegram.Privado,
            UserId: userId,
            Username: "usuario_teste",
            NomeExibicao: "Usuário Teste",
            TextoMensagem: texto,
            CallbackId: null,
            DadosCallback: null,
            EnviadoEmUtc: enviadoEmUtc);
    }
}
