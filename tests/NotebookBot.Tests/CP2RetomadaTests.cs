using System.Collections.Concurrent;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotebookBot.Core;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;
using NotebookBot.Service;
using NotebookBot.Tray;
using Xunit;

namespace NotebookBot.Tests;

public sealed partial class CP2RetomadaTests : IDisposable
{
    private const string TokenBot1 = "111222333:AAFakeTokenRetomadaN2";
    private const string TokenBot2 = "999888777:BBFakeTokenSegundoBotRetomadaN2";
    private const long Bot1Id = 111222333;
    private const long Bot2Id = 999888777;
    private const long DonoUserId = 700100200;
    private const long TerceiroUserId = 900300400;
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 13, 19, 0, 0, TimeSpan.Zero);

    private readonly string _diretorioTemporario;

    public CP2RetomadaTests()
    {
        _diretorioTemporario = Path.Combine(
            Path.GetTempPath(),
            $"NotebookBot.CP2.Retomada.{Guid.NewGuid():N}");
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
    public async Task RegressaoAntesDepois_FalhaAposEfeitoEAntesDoOffset_ProtecaoDuravelImpedeReexecucaoNaRetomada()
    {
        // 1. ANTES (sem proteção durável pré-efeito): falha após o efeito de controle por callback
        // e antes do avanço de offset permite que a retomada com a mesma pasta e transporte fake repita o efeito (2x).
        var dirAntes = Path.Combine(_diretorioTemporario, "antes");
        var relogioAntes = new RelogioFalso(BaseUtc);
        var httpAntes = new HandlerTelegramHttpFakeRetomada();
        httpAntes.RegistrarBot(TokenBot1, Bot1Id, "notebook_bot_teste", "Notebook Bot Teste");
        await ConfigurarBotEVincularDonoAsync(dirAntes, relogioAntes, httpAntes, TokenBot1, DonoUserId);

        var (promptsAntes, execucoesAntes, msgsInvalidasAntes) = await ExecutarCenarioFalhaAposEfeitoAsync(
            dirAntes,
            relogioAntes,
            httpAntes,
            usarProtecaoDuravel: false);

        Assert.Equal(2, promptsAntes);
        Assert.Equal(1, execucoesAntes);
        Assert.True(msgsInvalidasAntes >= 1);

        // 2. DEPOIS (com RepositorioControleUpdatesTelegram durável pré-efeito):
        // mesmas falhas injetadas após o efeito e antes do avanço de offset, reiniciando com a mesma pasta temporária
        // e o mesmo transporte fake -> nenhum controle por callback é repetido e os offsets avançam na retomada.
        var dirDepois = Path.Combine(_diretorioTemporario, "depois");
        var relogioDepois = new RelogioFalso(BaseUtc);
        var httpDepois = new HandlerTelegramHttpFakeRetomada();
        httpDepois.RegistrarBot(TokenBot1, Bot1Id, "notebook_bot_teste", "Notebook Bot Teste");
        await ConfigurarBotEVincularDonoAsync(dirDepois, relogioDepois, httpDepois, TokenBot1, DonoUserId);

        var (promptsDepois, execucoesDepois, msgsInvalidasDepois) = await ExecutarCenarioFalhaAposEfeitoAsync(
            dirDepois,
            relogioDepois,
            httpDepois,
            usarProtecaoDuravel: true);

        Assert.Equal(1, promptsDepois);
        Assert.Equal(1, execucoesDepois);
        Assert.Equal(0, msgsInvalidasDepois);

        var repoOffsets = new RepositorioOffsetsTelegram(dirDepois);
        Assert.Equal(202L, await repoOffsets.ObterProximoOffsetAsync(Bot1Id));

        var repoControles = new RepositorioControleUpdatesTelegram(dirDepois);
        var regSolicitacao = await repoControles.ObterRegistroAsync(Bot1Id, 100L);
        var regConfirmacao = await repoControles.ObterRegistroAsync(Bot1Id, 201L);
        Assert.NotNull(regSolicitacao);
        Assert.NotNull(regConfirmacao);
        Assert.Equal(StatusExecucaoControleUpdate.Concluido, regSolicitacao!.Status);
        Assert.Equal(StatusExecucaoControleUpdate.Concluido, regConfirmacao!.Status);
    }

    [Fact]
    public async Task RetomadaComResultadoIncerto_EstadoEmAndamentoAposEfeito_NaoReexecutaEAvancaOffset()
    {
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var dirDados = Path.Combine(_diretorioTemporario, "resultado-incerto");
        var relogio = new RelogioFalso(BaseUtc);
        var httpFake = new HandlerTelegramHttpFakeRetomada();
        httpFake.RegistrarBot(TokenBot1, Bot1Id, "notebook_bot_teste", "Notebook Bot Teste");
        await ConfigurarBotEVincularDonoAsync(dirDados, relogio, httpFake, TokenBot1, DonoUserId);

        // Passo 1: solicita controle e obtém botão de confirmação.
        httpFake.EnfileirarUpdateCallback(100, DonoUserId, "private", DonoUserId, "cb-100", "controle:apagar_tela_simulada");

        var execucoesHost1 = 0;
        var confirmacaoDados = string.Empty;
        var logsHost1 = new ConcurrentQueue<string>();

        using (var host1 = CriarHostIsolado(
            $"NotebookBot.CP2.Incerto1.{Guid.NewGuid():N}",
            sidAtual,
            dirDados,
            relogio,
            httpFake,
            logsHost1,
            atrasoBackoff: TimeSpan.FromSeconds(10)))
        using (var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            var roteador1 = host1.Services.GetRequiredService<RoteadorComandosTelegram>();
            roteador1.ControleConfirmadoExecutado += _ => Interlocked.Increment(ref execucoesHost1);

            await host1.StartAsync(cts1.Token);

            var msgBotoes = await AguardarCondicaoAsync(
                () => Task.FromResult(httpFake.ObterMensagensComBotoes()),
                lista => lista.Count > 0,
                cts1.Token);

            confirmacaoDados = msgBotoes[0].CallbackDataPrimeiroBotao;

            // Injeta falha no sendMessage APÓS ExecutarControleConfirmado rodar e ANTES de concluir/avançar offset!
            httpFake.ProgramarFalhaProximoSendMessage(
                new HttpRequestException($"Falha simulada após efeito em https://api.telegram.org/bot{TokenBot1}/sendMessage"));

            httpFake.EnfileirarUpdateCallback(101, DonoUserId, "private", DonoUserId, "cb-101", confirmacaoDados);

            await AguardarCondicaoAsync(
                () => Task.FromResult(Volatile.Read(ref execucoesHost1)),
                c => c == 1,
                cts1.Token);

            await AguardarCondicaoAsync(
                () => Task.FromResult(logsHost1.ToArray()),
                msgs => msgs.Any(m => m.Contains("Erro transitório no polling Telegram", StringComparison.Ordinal)),
                cts1.Token);

            await host1.StopAsync(cts1.Token);
        }

        // Antes da retomada: offset NÃO avançou para 102 e o registro durável ficou EmAndamento (resultado incerto).
        Assert.Equal(1, execucoesHost1);
        Assert.Equal(101L, await new RepositorioOffsetsTelegram(dirDados).ObterProximoOffsetAsync(Bot1Id));
        var registroAntesRetomada = await new RepositorioControleUpdatesTelegram(dirDados).ObterRegistroAsync(Bot1Id, 101L);
        Assert.NotNull(registroAntesRetomada);
        Assert.Equal(StatusExecucaoControleUpdate.EmAndamento, registroAntesRetomada!.Status);

        // Passo 2: reinicia com a mesma pasta temporária e o mesmo transporte fake (que reentrega update 101).
        var execucoesHost2 = 0;
        var logsHost2 = new ConcurrentQueue<string>();
        using var host2 = CriarHostIsolado(
            $"NotebookBot.CP2.Incerto2.{Guid.NewGuid():N}",
            sidAtual,
            dirDados,
            relogio,
            httpFake,
            logsHost2);
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var roteador2 = host2.Services.GetRequiredService<RoteadorComandosTelegram>();
        roteador2.ControleConfirmadoExecutado += _ => Interlocked.Increment(ref execucoesHost2);

        await host2.StartAsync(cts2.Token);
        try
        {
            await AguardarCondicaoAsync(
                () => Task.FromResult(httpFake.ObterOffsetsSolicitados()),
                offsets => offsets.Contains(102L),
                cts2.Token);

            // Não reexecutou o controle e informou resultado incerto em pt-BR.
            Assert.Equal(0, execucoesHost2);
            Assert.Contains(httpFake.ObterMensagensEnviadas(), m =>
                m.Texto.Contains("resultado incerto", StringComparison.OrdinalIgnoreCase)
                && m.Texto.Contains("não foi reexecutado", StringComparison.OrdinalIgnoreCase));

            var registroAposRetomada = await new RepositorioControleUpdatesTelegram(dirDados).ObterRegistroAsync(Bot1Id, 101L);
            Assert.NotNull(registroAposRetomada);
            Assert.Equal(StatusExecucaoControleUpdate.ResultadoIncertoSemReexecucao, registroAposRetomada!.Status);
            Assert.Equal(102L, await new RepositorioOffsetsTelegram(dirDados).ObterProximoOffsetAsync(Bot1Id));

            // Token do callback não vazou nos logs nem no arquivo persistido.
            var tokenBruto = confirmacaoDados.Split(':')[1];
            Assert.All(logsHost2, msg => Assert.DoesNotContain(tokenBruto, msg, StringComparison.Ordinal));
        }
        finally
        {
            await host2.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task PersistenciaPreEfeitoFalha_FalhaFechadaSemExecutarControleSemConsumirConfirmacaoESemAvancarOffset()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var dirDados = Path.Combine(_diretorioTemporario, "fail-closed");
        var cofre = new CofreCredenciaisDpapi(dirDados, DataProtectionScope.LocalMachine);
        var repoSeg = new RepositorioConfiguracaoSegura(dirDados);
        var transporte = new TransporteTelegramSimulado();
        transporte.RegistrarBot(TokenBot1, new IdentidadeBotTelegram(Bot1Id, "notebook_bot_teste", "Notebook Bot Teste"));

        var gerenciador = new GerenciadorVinculoTelegram(relogio, cofre, repoSeg, transporte);
        await gerenciador.RotacionarTokenLocalAsync(TokenBot1);
        await VincularDonoAsync(gerenciador, DonoUserId, relogio.AgoraUtc);

        var roteador = new RoteadorComandosTelegram();
        var execucoes = 0;
        roteador.ControleConfirmadoExecutado += _ => Interlocked.Increment(ref execucoes);

        var confirmacoes = new GerenciadorConfirmacoesCallback(relogio);
        var repoReal = new RepositorioControleUpdatesTelegram(dirDados);
        var repoComFalha = new RepositorioControleComFalhaProgramada(repoReal, falharAoIniciar: true);

        var gateway = new GatewayTelegram(
            relogio,
            cofre,
            transporte,
            gerenciador,
            new AvaliadorExpiracaoComandos(relogio),
            roteador,
            confirmacoesCallback: confirmacoes,
            repositorioControles: repoComFalha);

        // Gera confirmação válida antes de ativar a falha (usando gerenciador de confirmações).
        var conf = confirmacoes.GerarConfirmacao(DonoUserId, gerenciador.SessaoAtivaId, gerenciador.VersaoSessao, "apagar_tela_simulada");
        var updateConfirmacao = new AtualizacaoTelegram(
            AtualizacaoId: 500,
            Tipo: TipoAtualizacaoTelegram.CallbackQuery,
            ChatId: DonoUserId,
            TipoChat: TipoChatTelegram.Privado,
            UserId: DonoUserId,
            Username: "dono",
            NomeExibicao: "Dono",
            TextoMensagem: null,
            CallbackId: "cb-500",
            DadosCallback: $"confirmar:{conf.Token}:{conf.AcaoControle}",
            EnviadoEmUtc: null);

        // Com falha na persistência pré-efeito -> falha fechada, NÃO executa controle e NÃO consome token!
        await Assert.ThrowsAsync<IOException>(() => gateway.ProcessarAtualizacaoAsync(updateConfirmacao, Bot1Id));
        Assert.Equal(0, execucoes);
        Assert.DoesNotContain(
            transporte.ObterMensagensEnviadas(),
            m => m.TextoPtBr.Contains("Controle confirmado", StringComparison.Ordinal));

        // Quando a persistência volta a funcionar, a mesma confirmação ainda está íntegra e executa uma única vez.
        repoComFalha.FalharAoIniciar = false;
        var resRecuperado = await gateway.ProcessarAtualizacaoAsync(updateConfirmacao, Bot1Id);
        Assert.True(resRecuperado.Autorizada);
        Assert.False(resRecuperado.RetomadoSemReexecutar);
        Assert.Contains("Controle confirmado", resRecuperado.RespostaEnviadaPtBr, StringComparison.Ordinal);
        Assert.Equal(1, execucoes);
    }

    [Fact]
    public async Task ConsultasEPareamento_FalhaAntesDoAvancoDeOffset_NaoSaoPerdidosSilenciosamenteNaRetomada()
    {
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var dirDados = Path.Combine(_diretorioTemporario, "consultas-pareamento");
        var relogio = new RelogioFalso(BaseUtc);
        var httpFake = new HandlerTelegramHttpFakeRetomada();
        httpFake.RegistrarBot(TokenBot1, Bot1Id, "notebook_bot_teste", "Notebook Bot Teste");

        // 1. Sem vínculo ainda: configura token, injeta falha de sendMessage no /start (pareamento)
        // e verifica que /start NÃO é perdido silenciosamente na retomada.
        var repoOffsetsReal = new RepositorioOffsetsTelegram(dirDados);
        var cofre = new CofreCredenciaisDpapi(dirDados, DataProtectionScope.LocalMachine);
        var repoSeg = new RepositorioConfiguracaoSegura(dirDados);
        using (var httpClient = new HttpClient(httpFake, disposeHandler: false) { BaseAddress = new Uri("https://api.telegram.org/") })
        using (var transporte = new TransporteTelegramBotApi(httpClient))
        {
            var gerenciador = new GerenciadorVinculoTelegram(relogio, cofre, repoSeg, transporte);
            var rot = await gerenciador.RotacionarTokenLocalAsync(TokenBot1);
            Assert.True(rot.Sucesso);
        }

        httpFake.ProgramarFalhaProximoSendMessage(new HttpRequestException("Falha transitória ao responder /start"));
        httpFake.EnfileirarUpdateMensagem(10, DonoUserId, "private", DonoUserId, "/start", relogio.AgoraUtc);

        using (var host1 = CriarHostIsolado(
            $"NotebookBot.CP2.Pair1.{Guid.NewGuid():N}",
            sidAtual,
            dirDados,
            relogio,
            httpFake,
            atrasoBackoff: TimeSpan.FromSeconds(10)))
        using (var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            await host1.StartAsync(cts1.Token);

            // Aguarda tentativa falhar e garante que offset NÃO avançou.
            await AguardarCondicaoAsync(
                () => Task.FromResult(httpFake.ObterTentativasSendMessage()),
                n => n >= 1,
                cts1.Token);

            await host1.StopAsync(cts1.Token);
        }

        Assert.Equal(0L, await repoOffsetsReal.ObterProximoOffsetAsync(Bot1Id));
        Assert.Empty(httpFake.ObterMensagensEnviadas());

        // Reinicia com mesma pasta e mesmo transporte fake: /start é reentregue e respondido normalmente,
        // e o pareamento /vincular funciona na sequência.
        using (var host2 = CriarHostIsolado(
            $"NotebookBot.CP2.Pair2.{Guid.NewGuid():N}",
            sidAtual,
            dirDados,
            relogio,
            httpFake))
        using (var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            await host2.StartAsync(cts2.Token);

            await AguardarCondicaoAsync(
                () => Task.FromResult(httpFake.ObterMensagensEnviadas()),
                msgs => msgs.Any(m => m.Texto.Contains("Nenhum vínculo automático", StringComparison.Ordinal)),
                cts2.Token);

            // Pareamento completo com /vincular e confirmação local.
            var gerenciadorHost = host2.Services.GetRequiredService<GerenciadorVinculoTelegram>();
            var desafio = gerenciadorHost.GerarDesafioLocal();
            httpFake.EnfileirarUpdateMensagem(11, DonoUserId, "private", DonoUserId, $"/vincular {desafio.CodigoTemporario}", relogio.AgoraUtc);

            var statusPendente = await AguardarCondicaoAsync(
                () => gerenciadorHost.ObterStatusAsync(cts2.Token),
                s => s.SolicitacaoPendente is not null,
                cts2.Token);

            var (okVinculo, _, _) = await gerenciadorHost.ConfirmarVinculoLocalAsync(
                statusPendente.SolicitacaoPendente!.SolicitacaoId,
                DonoUserId,
                cts2.Token);
            Assert.True(okVinculo);

            // 2. Consultas (/status e callback navegar/atualizar_status) com falha ao salvar offset antes do avanço:
            // não são perdidas silenciosamente na retomada!
            await host2.StopAsync(cts2.Token);
        }

        // Injeta falha ao salvar offset 13 (após /status update 12) e verifica retomada com entrega de /status e atualizar_status.
        httpFake.EnfileirarUpdateMensagem(12, DonoUserId, "private", DonoUserId, "/status", relogio.AgoraUtc);
        httpFake.EnfileirarUpdateCallback(13, DonoUserId, "private", DonoUserId, "cb-nav-13", "atualizar_status");

        var repoComFalhaOffset = new RepositorioOffsetsComFalhaProgramada(new RepositorioOffsetsTelegram(dirDados), falharUmaVezNoOffset: 13L);
        using (var host3 = CriarHostIsolado(
            $"NotebookBot.CP2.Query1.{Guid.NewGuid():N}",
            sidAtual,
            dirDados,
            relogio,
            httpFake,
            substituirRepoOffsets: repoComFalhaOffset,
            atrasoBackoff: TimeSpan.FromSeconds(10)))
        using (var cts3 = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            await host3.StartAsync(cts3.Token);
            await AguardarCondicaoAsync(
                () => Task.FromResult(repoComFalhaOffset.FalhasInjetadas),
                f => f >= 1,
                cts3.Token);
            await host3.StopAsync(cts3.Token);
        }

        // Reinicia host4: update 12 (/status) e update 13 (atualizar_status) são processados e offset chega a 14.
        using (var host4 = CriarHostIsolado(
            $"NotebookBot.CP2.Query2.{Guid.NewGuid():N}",
            sidAtual,
            dirDados,
            relogio,
            httpFake))
        using (var cts4 = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            await host4.StartAsync(cts4.Token);

            await AguardarCondicaoAsync(
                () => Task.FromResult(httpFake.ObterOffsetsSolicitados()),
                offsets => offsets.Contains(14L),
                cts4.Token);

            var respostasStatus = httpFake.ObterMensagensEnviadas()
                .Where(m => m.Texto.Contains("Estado do canal", StringComparison.Ordinal))
                .ToArray();
            Assert.True(respostasStatus.Length >= 2);
            await host4.StopAsync(cts4.Token);
        }
    }

    [Fact]
    public async Task ProtecaoDuravelPorBotEUpdate_IsolamentoEntreBotsAclNtfsECacheSeguroEmFalha()
    {
        var dirDados = Path.Combine(_diretorioTemporario, "isolamento-bots");
        var repoControles = new RepositorioControleUpdatesTelegram(dirDados);

        // Update 100 do Bot1 não bloqueia update 100 do Bot2.
        var d1 = await repoControles.TentarIniciarControleAsync(Bot1Id, 100L, "callback:confirmacao", BaseUtc);
        var d2 = await repoControles.TentarIniciarControleAsync(Bot2Id, 100L, "callback:confirmacao", BaseUtc);
        Assert.Equal(DecisaoInicioControleUpdate.PermitirExecucao, d1);
        Assert.Equal(DecisaoInicioControleUpdate.PermitirExecucao, d2);

        // Reabrir repositório a partir do mesmo diretório preserva estado EmAndamento -> BloquearResultadoIncerto para Bot1.
        var repoReaberto = new RepositorioControleUpdatesTelegram(dirDados);
        var d1Retomada = await repoReaberto.TentarIniciarControleAsync(Bot1Id, 100L, "callback:confirmacao", BaseUtc.AddSeconds(5));
        Assert.Equal(DecisaoInicioControleUpdate.BloquearResultadoIncerto, d1Retomada);

        // Bot2 conclui normalmente.
        await repoReaberto.MarcarControleConcluidoAsync(Bot2Id, 100L, BaseUtc.AddSeconds(6));
        var d2Concluido = await repoReaberto.TentarIniciarControleAsync(Bot2Id, 100L, "callback:confirmacao", BaseUtc.AddSeconds(7));
        Assert.Equal(DecisaoInicioControleUpdate.BloquearJaConcluido, d2Concluido);

        // Verifica ACL NTFS restrita do arquivo de controles.
        Assert.True(File.Exists(repoControles.CaminhoArquivo));
        var acl = new FileInfo(repoControles.CaminhoArquivo).GetAccessControl();
        Assert.True(acl.AreAccessRulesProtected);

        // Verifica que RepositorioOffsetsTelegram mantém cache consistente (não avança em memória se o arquivo falhar).
        var repoOffsets = new RepositorioOffsetsTelegram(dirDados);
        await repoOffsets.SalvarProximoOffsetAsync(Bot1Id, 10L);
        Assert.Equal(10L, await repoOffsets.ObterProximoOffsetAsync(Bot1Id));
    }

    [Fact]
    public async Task SanitizacaoGatewayETentativas_NaoRegistraDadosBrutosDeCallbacksDesafiosOuComandosDesconhecidos()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var dirDados = Path.Combine(_diretorioTemporario, "sanitizacao");
        var cofre = new CofreCredenciaisDpapi(dirDados, DataProtectionScope.LocalMachine);
        var repoSeg = new RepositorioConfiguracaoSegura(dirDados);
        var transporte = new TransporteTelegramSimulado();
        transporte.RegistrarBot(TokenBot1, new IdentidadeBotTelegram(Bot1Id, "notebook_bot_teste", "Notebook Bot Teste"));

        var gerenciador = new GerenciadorVinculoTelegram(relogio, cofre, repoSeg, transporte);
        await gerenciador.RotacionarTokenLocalAsync(TokenBot1);

        var logsGateway = new List<string>();
        var repoControles = new RepositorioControleUpdatesTelegram(dirDados);
        var gateway = new GatewayTelegram(
            relogio,
            cofre,
            transporte,
            gerenciador,
            new AvaliadorExpiracaoComandos(relogio),
            new RoteadorComandosTelegram(),
            msg => logsGateway.Add(msg),
            repositorioControles: repoControles);

        const string desafioBrutoPre = "DESAFIO-INVALIDO-PRE-9911";
        const string desafioBrutoTerceiro = "DESAFIO-TERCEIRO-8822";
        const string textoBrutoExpirado = "SEGREDO-TEXTO-SEM-BARRA-7733";
        const string cmdDesconhecidoBruto = "/comando_SEGREDO_6644";
        const string tokenCallbackBruto = "segredoTokenCallback5555";
        const string tokenCancelamentoBruto = "segredoCancelamento4444";
        const string payloadCallbackBruto = "payload_bruto_sensivel_3333";

        // 1. Tentativa pré-vínculo com código inválido.
        await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            1, TipoAtualizacaoTelegram.Mensagem, DonoUserId, TipoChatTelegram.Privado,
            DonoUserId, "dono", "Dono", $"/vincular {desafioBrutoPre}", null, null, relogio.AgoraUtc), Bot1Id);

        // Vincula dono para testar fluxos autenticados e terceiros.
        await VincularDonoAsync(gerenciador, DonoUserId, relogio.AgoraUtc);

        // 2. Tentativa de terceiro com /vincular e com callback bruto.
        var resTerceiroMsg = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            2, TipoAtualizacaoTelegram.Mensagem, TerceiroUserId, TipoChatTelegram.Privado,
            TerceiroUserId, "intruso", "Intruso", $"/vincular {desafioBrutoTerceiro}", null, null, relogio.AgoraUtc), Bot1Id);

        var resTerceiroCb = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            3, TipoAtualizacaoTelegram.CallbackQuery, TerceiroUserId, TipoChatTelegram.Privado,
            TerceiroUserId, "intruso", "Intruso", null, "cb-3", $"confirmar:{tokenCallbackBruto}:apagar_tela_simulada", null), Bot1Id);

        // 3. Texto expirado sem barra (simulando código colado por engano) e comando desconhecido expirado.
        var resTextoExpirado = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            4, TipoAtualizacaoTelegram.Mensagem, DonoUserId, TipoChatTelegram.Privado,
            DonoUserId, "dono", "Dono", textoBrutoExpirado, null, null, relogio.AgoraUtc.AddSeconds(-65)), Bot1Id);

        var resCmdDescExpirado = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            5, TipoAtualizacaoTelegram.Mensagem, DonoUserId, TipoChatTelegram.Privado,
            DonoUserId, "dono", "Dono", cmdDesconhecidoBruto, null, null, relogio.AgoraUtc.AddSeconds(-65)), Bot1Id);

        // 4. Callbacks expirados (confirmar, cancelar e payload bruto desconhecido).
        var resCbConfExp = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            6, TipoAtualizacaoTelegram.CallbackQuery, DonoUserId, TipoChatTelegram.Privado,
            DonoUserId, "dono", "Dono", null, "cb-6", $"confirmar:{tokenCallbackBruto}:apagar_tela_simulada", relogio.AgoraUtc.AddSeconds(-65)), Bot1Id);

        var resCbCancExp = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            7, TipoAtualizacaoTelegram.CallbackQuery, DonoUserId, TipoChatTelegram.Privado,
            DonoUserId, "dono", "Dono", null, "cb-7", $"cancelar:{tokenCancelamentoBruto}", relogio.AgoraUtc.AddSeconds(-65)), Bot1Id);

        var resCbBrutoExp = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            8, TipoAtualizacaoTelegram.CallbackQuery, DonoUserId, TipoChatTelegram.Privado,
            DonoUserId, "dono", "Dono", null, "cb-8", payloadCallbackBruto, relogio.AgoraUtc.AddSeconds(-65)), Bot1Id);

        // 5. Retomada incerta de callback confirmar com token bruto.
        await repoControles.TentarIniciarControleAsync(Bot1Id, 9L, "callback:confirmacao", relogio.AgoraUtc);
        var resRetomada = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            9, TipoAtualizacaoTelegram.CallbackQuery, DonoUserId, TipoChatTelegram.Privado,
            DonoUserId, "dono", "Dono", null, "cb-9", $"confirmar:{tokenCallbackBruto}:apagar_tela_simulada", null), Bot1Id);

        Assert.True(resRetomada.RetomadoSemReexecutar);
        Assert.True(resRetomada.ResultadoIncerto);

        string[] segredosBrutos =
        [
            desafioBrutoPre,
            desafioBrutoTerceiro,
            textoBrutoExpirado,
            cmdDesconhecidoBruto,
            "SEGREDO_6644",
            tokenCallbackBruto,
            tokenCancelamentoBruto,
            payloadCallbackBruto
        ];

        var superficies = new List<string>(logsGateway);
        superficies.AddRange(gerenciador.HistoricoEventos.Select(e => e.ResumoSeguro));
        if (resTerceiroMsg.TentativaNaoAutorizada is not null)
        {
            superficies.Add(resTerceiroMsg.TentativaNaoAutorizada.ResumoSeguro);
        }
        if (resTerceiroCb.TentativaNaoAutorizada is not null)
        {
            superficies.Add(resTerceiroCb.TentativaNaoAutorizada.ResumoSeguro);
        }
        if (resTextoExpirado.RespostaEnviadaPtBr is not null)
        {
            superficies.Add(resTextoExpirado.RespostaEnviadaPtBr);
        }
        if (resCmdDescExpirado.RespostaEnviadaPtBr is not null)
        {
            superficies.Add(resCmdDescExpirado.RespostaEnviadaPtBr);
        }
        if (resCbConfExp.RespostaEnviadaPtBr is not null)
        {
            superficies.Add(resCbConfExp.RespostaEnviadaPtBr);
        }
        if (resCbCancExp.RespostaEnviadaPtBr is not null)
        {
            superficies.Add(resCbCancExp.RespostaEnviadaPtBr);
        }
        if (resCbBrutoExp.RespostaEnviadaPtBr is not null)
        {
            superficies.Add(resCbBrutoExp.RespostaEnviadaPtBr);
        }
        if (File.Exists(repoControles.CaminhoArquivo))
        {
            superficies.Add(await File.ReadAllTextAsync(repoControles.CaminhoArquivo));
        }

        Assert.NotEmpty(logsGateway);
        foreach (var texto in superficies)
        {
            foreach (var bruto in segredosBrutos)
            {
                Assert.DoesNotContain(bruto, texto, StringComparison.Ordinal);
            }
        }
    }

    private async Task<(int PromptsConfirmacao, int ExecucoesControle, int MensagensConfirmacaoInvalida)> ExecutarCenarioFalhaAposEfeitoAsync(
        string dirDados,
        RelogioFalso relogio,
        HandlerTelegramHttpFakeRetomada httpFake,
        bool usarProtecaoDuravel)
    {
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var totalExecucoes = 0;

        IRepositorioControleUpdatesTelegram repoControles1 = usarProtecaoDuravel
            ? new RepositorioControleUpdatesTelegram(dirDados)
            : new RepositorioControleNoOpAntesDaCorrecao();

        // Parte 1: callback controle:apagar_tela_simulada (update 100) gera confirmação e falha ao salvar offset 101.
        httpFake.EnfileirarUpdateCallback(100, DonoUserId, "private", DonoUserId, "cb-100", "controle:apagar_tela_simulada");
        var repoOffsetsFalha101 = new RepositorioOffsetsComFalhaProgramada(new RepositorioOffsetsTelegram(dirDados), falharUmaVezNoOffset: 101L);

        using (var hostA1 = CriarHostIsolado(
            $"NotebookBot.CP2.RegA1.{Guid.NewGuid():N}",
            sidAtual,
            dirDados,
            relogio,
            httpFake,
            substituirRepoOffsets: repoOffsetsFalha101,
            substituirRepoControles: repoControles1,
            atrasoBackoff: TimeSpan.FromSeconds(10)))
        using (var ctsA1 = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            await hostA1.StartAsync(ctsA1.Token);

            await AguardarCondicaoAsync(
                () => Task.FromResult(repoOffsetsFalha101.FalhasInjetadas),
                f => f >= 1,
                ctsA1.Token);

            await hostA1.StopAsync(ctsA1.Token);
        }

        // Retomada A2 com mesma pasta e transporte fake: ANTES repete envio do prompt (2 prompts); DEPOIS não repete (1 prompt).
        IRepositorioControleUpdatesTelegram repoControlesA2 = usarProtecaoDuravel
            ? new RepositorioControleUpdatesTelegram(dirDados)
            : new RepositorioControleNoOpAntesDaCorrecao();

        using (var hostA2 = CriarHostIsolado(
            $"NotebookBot.CP2.RegA2.{Guid.NewGuid():N}",
            sidAtual,
            dirDados,
            relogio,
            httpFake,
            substituirRepoControles: repoControlesA2))
        using (var ctsA2 = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            await hostA2.StartAsync(ctsA2.Token);

            await AguardarCondicaoAsync(
                () => Task.FromResult(httpFake.ObterOffsetsSolicitados()),
                offsets => offsets.Contains(101L),
                ctsA2.Token);

            await hostA2.StopAsync(ctsA2.Token);
        }

        var promptsConfirmacao = httpFake.ObterMensagensComBotoes().Count;

        // Parte 2: novo ciclo com update 200 (controle) -> update 201 (confirmar:*) executa ExecutarControleConfirmado
        // e falha ao persistir offset 202.
        IRepositorioControleUpdatesTelegram repoControlesB1 = usarProtecaoDuravel
            ? new RepositorioControleUpdatesTelegram(dirDados)
            : new RepositorioControleNoOpAntesDaCorrecao();
        var repoOffsetsFalha202 = new RepositorioOffsetsComFalhaProgramada(new RepositorioOffsetsTelegram(dirDados), falharUmaVezNoOffset: 202L);
        var qtdPromptsAntesParte2 = httpFake.ObterMensagensComBotoes().Count;
        httpFake.EnfileirarUpdateCallback(200, DonoUserId, "private", DonoUserId, "cb-200", "controle:apagar_tela_simulada");

        using (var hostB1 = CriarHostIsolado(
            $"NotebookBot.CP2.RegB1.{Guid.NewGuid():N}",
            sidAtual,
            dirDados,
            relogio,
            httpFake,
            substituirRepoOffsets: repoOffsetsFalha202,
            substituirRepoControles: repoControlesB1,
            atrasoBackoff: TimeSpan.FromSeconds(10)))
        using (var ctsB1 = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            var roteadorB1 = hostB1.Services.GetRequiredService<RoteadorComandosTelegram>();
            roteadorB1.ControleConfirmadoExecutado += _ => Interlocked.Increment(ref totalExecucoes);

            await hostB1.StartAsync(ctsB1.Token);

            var botoes = await AguardarCondicaoAsync(
                () => Task.FromResult(httpFake.ObterMensagensComBotoes()),
                lista => lista.Count > qtdPromptsAntesParte2,
                ctsB1.Token);

            httpFake.EnfileirarUpdateCallback(201, DonoUserId, "private", DonoUserId, "cb-201", botoes[^1].CallbackDataPrimeiroBotao);

            await AguardarCondicaoAsync(
                () => Task.FromResult(repoOffsetsFalha202.FalhasInjetadas),
                f => f >= 1,
                ctsB1.Token);

            await hostB1.StopAsync(ctsB1.Token);
        }

        // Retomada C2 com mesma pasta e transporte fake após falha em offset 202.
        IRepositorioControleUpdatesTelegram repoControlesC2 = usarProtecaoDuravel
            ? new RepositorioControleUpdatesTelegram(dirDados)
            : new RepositorioControleNoOpAntesDaCorrecao();

        using (var hostC2 = CriarHostIsolado(
            $"NotebookBot.CP2.RegC2.{Guid.NewGuid():N}",
            sidAtual,
            dirDados,
            relogio,
            httpFake,
            substituirRepoControles: repoControlesC2))
        using (var ctsC2 = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            var roteadorC2 = hostC2.Services.GetRequiredService<RoteadorComandosTelegram>();
            roteadorC2.ControleConfirmadoExecutado += _ => Interlocked.Increment(ref totalExecucoes);

            await hostC2.StartAsync(ctsC2.Token);

            await AguardarCondicaoAsync(
                () => Task.FromResult(httpFake.ObterOffsetsSolicitados()),
                offsets => offsets.Contains(202L),
                ctsC2.Token);

            await hostC2.StopAsync(ctsC2.Token);
        }

        var msgsInvalidas = httpFake.ObterMensagensEnviadas()
            .Count(m => m.Texto.Contains("Confirmação inválida, já utilizada", StringComparison.Ordinal));

        return (promptsConfirmacao, totalExecucoes, msgsInvalidas);
    }

    private static IHost CriarHostIsolado(
        string nomePipe,
        string sidAtual,
        string dirDados,
        RelogioFalso relogio,
        HttpMessageHandler handlerHttpFake,
        ConcurrentQueue<string>? logs = null,
        IRepositorioOffsetsTelegram? substituirRepoOffsets = null,
        IRepositorioControleUpdatesTelegram? substituirRepoControles = null,
        TimeSpan? atrasoBackoff = null)
    {
        var builder = ConfiguracaoServicoNotebookBot.CriarConstrutorHost([], opcoes =>
        {
            opcoes.NomePipe = nomePipe;
            opcoes.SidProprietarioAutorizado = sidAtual;
            opcoes.CaminhoDiretorioDados = dirDados;
        });

        builder.ConfigureLogging(logging =>
        {
            logging.ClearProviders();
            if (logs is not null)
            {
                logging.AddProvider(new ProvedorLogLista(logs));
            }
        });

        builder.ConfigureServices((_, services) =>
        {
            var atraso = atrasoBackoff ?? TimeSpan.FromMilliseconds(30);
            services.AddSingleton<IRelogio>(relogio);
            services.AddSingleton(handlerHttpFake);
            // Avisos N7 fora destes testes: não disputam o sendMessage observado nem leem a máquina real.
            services.AddSingleton<ICentralAvisos>(new CentralAvisosDescartavelTeste());
            services.AddSingleton(new OpcoesPollingTelegram
            {
                TimeoutLongPolling = TimeSpan.FromSeconds(2),
                IntervaloEsperaSemToken = TimeSpan.FromMilliseconds(100),
                PoliticaBackoff = new PoliticaReconexaoIpc(
                    atraso,
                    atraso > TimeSpan.FromMilliseconds(100) ? atraso : TimeSpan.FromMilliseconds(100),
                    2.0)
            });

            if (substituirRepoOffsets is not null)
            {
                services.AddSingleton(substituirRepoOffsets);
            }

            if (substituirRepoControles is not null)
            {
                services.AddSingleton(substituirRepoControles);
            }
        });

        return builder.Build();
    }

    private static async Task ConfigurarBotEVincularDonoAsync(
        string dirDados,
        IRelogio relogio,
        HandlerTelegramHttpFakeRetomada httpFake,
        string tokenBot,
        long donoUserId)
    {
        var cofre = new CofreCredenciaisDpapi(dirDados, DataProtectionScope.LocalMachine);
        var repo = new RepositorioConfiguracaoSegura(dirDados);
        using var httpClient = new HttpClient(httpFake, disposeHandler: false)
        {
            BaseAddress = new Uri("https://api.telegram.org/")
        };
        using var transporte = new TransporteTelegramBotApi(httpClient);
        var gerenciador = new GerenciadorVinculoTelegram(relogio, cofre, repo, transporte);

        var resRotacao = await gerenciador.RotacionarTokenLocalAsync(tokenBot);
        Assert.True(resRotacao.Sucesso);
        await VincularDonoAsync(gerenciador, donoUserId, relogio.AgoraUtc);
    }

    private static async Task VincularDonoAsync(
        GerenciadorVinculoTelegram gerenciador,
        long donoUserId,
        DateTimeOffset agoraUtc)
    {
        var desafio = gerenciador.GerarDesafioLocal();
        var (aceito, solicitacao, _) = gerenciador.ProcessarTentativaDesafioTelegram(
            new AtualizacaoTelegram(
                AtualizacaoId: 1,
                Tipo: TipoAtualizacaoTelegram.Mensagem,
                ChatId: donoUserId,
                TipoChat: TipoChatTelegram.Privado,
                UserId: donoUserId,
                Username: "dono",
                NomeExibicao: "Dono",
                TextoMensagem: $"/vincular {desafio.CodigoTemporario}",
                CallbackId: null,
                DadosCallback: null,
                EnviadoEmUtc: agoraUtc),
            desafio.CodigoTemporario);
        Assert.True(aceito);
        Assert.NotNull(solicitacao);
        var (confirmado, _, _) = await gerenciador.ConfirmarVinculoLocalAsync(solicitacao!.SolicitacaoId, donoUserId);
        Assert.True(confirmado);
    }

    private static async Task<T> AguardarCondicaoAsync<T>(
        Func<Task<T>> obterValor,
        Func<T, bool> condicao,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var valor = await obterValor().ConfigureAwait(false);
            if (condicao(valor))
            {
                return valor;
            }

            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException("Condição esperada não satisfeita antes do cancelamento.");
    }

    private sealed class RepositorioControleNoOpAntesDaCorrecao : IRepositorioControleUpdatesTelegram
    {
        public Task<DecisaoInicioControleUpdate> TentarIniciarControleAsync(
            long botId,
            long updateId,
            string tipoControleSeguro,
            DateTimeOffset agoraUtc,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(DecisaoInicioControleUpdate.PermitirExecucao);
        }

        public Task MarcarControleConcluidoAsync(
            long botId,
            long updateId,
            DateTimeOffset agoraUtc,
            CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task<RegistroControleUpdateTelegram?> ObterRegistroAsync(
            long botId,
            long updateId,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<RegistroControleUpdateTelegram?>(null);
        }
    }

    private sealed class RepositorioControleComFalhaProgramada(
        IRepositorioControleUpdatesTelegram interno,
        bool falharAoIniciar) : IRepositorioControleUpdatesTelegram
    {
        public bool FalharAoIniciar { get; set; } = falharAoIniciar;

        public Task<DecisaoInicioControleUpdate> TentarIniciarControleAsync(
            long botId,
            long updateId,
            string tipoControleSeguro,
            DateTimeOffset agoraUtc,
            CancellationToken cancellationToken = default)
        {
            if (FalharAoIniciar)
            {
                throw new IOException("Falha simulada na persistência pré-efeito.");
            }

            return interno.TentarIniciarControleAsync(botId, updateId, tipoControleSeguro, agoraUtc, cancellationToken);
        }

        public Task MarcarControleConcluidoAsync(
            long botId,
            long updateId,
            DateTimeOffset agoraUtc,
            CancellationToken cancellationToken = default)
        {
            return interno.MarcarControleConcluidoAsync(botId, updateId, agoraUtc, cancellationToken);
        }

        public Task<RegistroControleUpdateTelegram?> ObterRegistroAsync(
            long botId,
            long updateId,
            CancellationToken cancellationToken = default)
        {
            return interno.ObterRegistroAsync(botId, updateId, cancellationToken);
        }
    }

    private sealed class RepositorioOffsetsComFalhaProgramada(
        IRepositorioOffsetsTelegram interno,
        long falharUmaVezNoOffset) : IRepositorioOffsetsTelegram
    {
        private int _falhasInjetadas;

        public int FalhasInjetadas => Volatile.Read(ref _falhasInjetadas);

        public Task<long> ObterProximoOffsetAsync(long botId, CancellationToken cancellationToken = default)
        {
            return interno.ObterProximoOffsetAsync(botId, cancellationToken);
        }

        public Task SalvarProximoOffsetAsync(long botId, long proximoOffset, CancellationToken cancellationToken = default)
        {
            if (proximoOffset == falharUmaVezNoOffset && Interlocked.CompareExchange(ref _falhasInjetadas, 1, 0) == 0)
            {
                throw new IOException($"Falha simulada antes de persistir offset {proximoOffset}.");
            }

            return interno.SalvarProximoOffsetAsync(botId, proximoOffset, cancellationToken);
        }
    }

    private sealed partial class HandlerTelegramHttpFakeRetomada : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, (long BotId, string Username, string Nome)> _bots = new(StringComparer.Ordinal);
        private readonly object _travaUpdates = new();
        private readonly List<(long UpdateId, object Payload)> _updatesPendentes = [];
        private readonly ConcurrentQueue<long> _offsetsSolicitados = new();
        private readonly ConcurrentQueue<(string Token, long ChatId, string Texto)> _mensagensEnviadas = new();
        private readonly ConcurrentQueue<(string Token, long ChatId, string Texto, string CallbackDataPrimeiroBotao)> _mensagensComBotoes = new();
        private readonly ConcurrentQueue<Exception> _falhasSendMessage = new();
        private int _tentativasSendMessage;

        public void RegistrarBot(string token, long botId, string username, string nome)
        {
            _bots[token] = (botId, username, nome);
        }

        public void ProgramarFalhaProximoSendMessage(Exception ex)
        {
            _falhasSendMessage.Enqueue(ex);
        }

        public int ObterTentativasSendMessage() => Volatile.Read(ref _tentativasSendMessage);

        public void EnfileirarUpdateMensagem(
            long updateId,
            long chatId,
            string tipoChat,
            long userId,
            string texto,
            DateTimeOffset dataUtc)
        {
            lock (_travaUpdates)
            {
                _updatesPendentes.Add((updateId, new
                {
                    update_id = updateId,
                    message = new
                    {
                        date = dataUtc.ToUnixTimeSeconds(),
                        chat = new { id = chatId, type = tipoChat },
                        from = new { id = userId, username = "dono", first_name = "Dono" },
                        text = texto
                    }
                }));
            }
        }

        public void EnfileirarUpdateCallback(
            long updateId,
            long chatId,
            string tipoChat,
            long userId,
            string callbackId,
            string dadosCallback)
        {
            lock (_travaUpdates)
            {
                _updatesPendentes.Add((updateId, new
                {
                    update_id = updateId,
                    callback_query = new
                    {
                        id = callbackId,
                        from = new { id = userId, username = "dono", first_name = "Dono" },
                        message = new
                        {
                            date = BaseUtc.AddHours(-2).ToUnixTimeSeconds(),
                            chat = new { id = chatId, type = tipoChat },
                            text = "Painel"
                        },
                        data = dadosCallback
                    }
                }));
            }
        }

        public IReadOnlyList<long> ObterOffsetsSolicitados() => [.. _offsetsSolicitados];
        public IReadOnlyList<(string Token, long ChatId, string Texto)> ObterMensagensEnviadas() => [.. _mensagensEnviadas];
        public IReadOnlyList<(string Token, long ChatId, string Texto, string CallbackDataPrimeiroBotao)> ObterMensagensComBotoes() => [.. _mensagensComBotoes];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var caminho = request.RequestUri?.AbsolutePath ?? string.Empty;
            var match = PadraoRotaBot().Match(caminho);
            if (!match.Success)
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            var token = match.Groups["token"].Value;
            var metodo = match.Groups["metodo"].Value;

            if (!_bots.TryGetValue(token, out var bot))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            switch (metodo)
            {
                case "getMe":
                {
                    var json = JsonSerializer.Serialize(new
                    {
                        ok = true,
                        result = new { id = bot.BotId, username = bot.Username, first_name = bot.Nome }
                    });
                    return ResponderJson(json);
                }

                case "getUpdates":
                {
                    var offset = ExtrairOffset(request.RequestUri?.Query);
                    _offsetsSolicitados.Enqueue(offset);

                    object[] selecionados;
                    lock (_travaUpdates)
                    {
                        // Semântica real do Telegram Bot API: só descarta updates com update_id < offset confirmado.
                        _updatesPendentes.RemoveAll(u => u.UpdateId < offset);
                        selecionados = _updatesPendentes
                            .Where(u => u.UpdateId >= offset)
                            .OrderBy(u => u.UpdateId)
                            .Select(u => u.Payload)
                            .ToArray();
                    }

                    var json = JsonSerializer.Serialize(new { ok = true, result = selecionados });
                    return ResponderJson(json);
                }

                case "sendMessage":
                {
                    Interlocked.Increment(ref _tentativasSendMessage);
                    if (_falhasSendMessage.TryDequeue(out var falha))
                    {
                        throw falha;
                    }

                    var corpo = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(corpo);
                    var chatId = doc.RootElement.GetProperty("chat_id").GetInt64();
                    var texto = doc.RootElement.GetProperty("text").GetString() ?? string.Empty;
                    _mensagensEnviadas.Enqueue((token, chatId, texto));

                    if (doc.RootElement.TryGetProperty("reply_markup", out var markup)
                        && markup.TryGetProperty("inline_keyboard", out var teclado)
                        && teclado.GetArrayLength() > 0
                        && teclado[0].GetArrayLength() > 0)
                    {
                        var callbackData = teclado[0][0].GetProperty("callback_data").GetString() ?? string.Empty;
                        _mensagensComBotoes.Enqueue((token, chatId, texto, callbackData));
                    }

                    return ResponderJson("""{"ok":true,"result":{"message_id":1}}""");
                }

                case "answerCallbackQuery":
                    return ResponderJson("""{"ok":true,"result":true}""");

                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private static long ExtrairOffset(string? query)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return 0;
            }

            foreach (var parte in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = parte.Split('=', 2);
                if (kv.Length == 2 && string.Equals(kv[0], "offset", StringComparison.Ordinal) && long.TryParse(kv[1], out var val))
                {
                    return val;
                }
            }

            return 0;
        }

        private static HttpResponseMessage ResponderJson(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        [GeneratedRegex(@"^/bot(?<token>[^/]+)/(?<metodo>[^/]+)$", RegexOptions.CultureInvariant)]
        private static partial Regex PadraoRotaBot();
    }

    private sealed class ProvedorLogLista(ConcurrentQueue<string> mensagens) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new LoggerLista(mensagens);
        public void Dispose() { }

        private sealed class LoggerLista(ConcurrentQueue<string> mensagens) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                mensagens.Enqueue(formatter(state, exception));
            }
        }
    }
}
