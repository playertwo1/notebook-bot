using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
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

public sealed partial class CP2AuditoriaCorrecoesTests : IDisposable
{
    private const string TokenBot1 = "111222333:AAFakeTokenSinteticoN2Auditoria";
    private const string TokenBot1Rotacionado = "111222333:BBFakeTokenRotacionadoN2Auditoria";
    private const string TokenBot2 = "999888777:CCFakeTokenSegundoBotN2Auditoria";
    private const long Bot1Id = 111222333;
    private const long DonoUserId = 700100200;
    private const long SegundoDonoUserId = 800200300;
    private const long TerceiroUserId = 900300400;
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);

    private readonly string _diretorioTemporario;

    public CP2AuditoriaCorrecoesTests()
    {
        _diretorioTemporario = Path.Combine(
            Path.GetTempPath(),
            $"NotebookBot.CP2.Auditoria.{Guid.NewGuid():N}");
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
    public async Task HostReal_AguardaTokenSemTravarIpc_PermiteParearAntesDoVinculo_EConfirmaLocalmente()
    {
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var nomePipe = $"NotebookBot.CP2.Host.{Guid.NewGuid():N}";
        var dirDados = Path.Combine(_diretorioTemporario, "dados-vinculo");
        var relogio = new RelogioFalso(BaseUtc);
        var httpFake = new HandlerTelegramHttpFake();
        httpFake.RegistrarBot(TokenBot1, Bot1Id, "notebook_bot_teste", "Notebook Bot Teste");

        using var host = CriarHostIsolado(nomePipe, sidAtual, dirDados, relogio, httpFake);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await host.StartAsync(cts.Token);
        try
        {
            var servidorIpc = host.Services.GetRequiredService<ServidorIpcNamedPipe>();
            await servidorIpc.AguardarServidorProntoAsync(cts.Token);

            // 1. Mesmo sem token configurado, o servidor IPC responde normalmente (não trava).
            var viewModel = new PainelBandejaViewModel(relogio);
            await using var clienteIpc = new ClienteIpcNamedPipe(
                new OpcoesIpcCliente { NomePipe = nomePipe, SidServidorEsperado = sidAtual },
                relogio,
                new ResolvedorIdentidadePipeWindows(),
                new DespachanteAcoesSessaoSimulado(relogio));

            await clienteIpc.ConectarAsync(cts.Token);
            var estado = await clienteIpc.SolicitarEstadoServicoAsync(cts.Token);
            Assert.Equal(EstadoOperacionalServico.Ativo, estado.EstadoOperacional);

            var statusInicial = await clienteIpc.SolicitarStatusVinculoAsync(cts.Token);
            Assert.False(statusInicial.PossuiTokenConfigurado);
            Assert.False(statusInicial.PossuiProprietarioVinculado);

            // 2. Configura token via IPC (cifrado em trânsito) e gera desafio local antes do vínculo.
            var resToken = await clienteIpc.RotacionarTokenAsync(TokenBot1, cts.Token);
            Assert.True(resToken.Sucesso);
            Assert.True(resToken.StatusAtualizado?.PossuiTokenConfigurado);

            var desafio = await clienteIpc.GerarDesafioVinculoAsync(ehTrocaProprietario: false, cts.Token);
            viewModel.RegistrarDesafioGerado(desafio);

            // 3. Telegram envia /vincular <codigo> antes de existir proprietário vinculado.
            httpFake.EnfileirarUpdateMensagem(
                updateId: 10,
                chatId: DonoUserId,
                tipoChat: "private",
                userId: DonoUserId,
                texto: $"/vincular {desafio.CodigoTemporario}",
                dataUtc: relogio.AgoraUtc);

            // Aguarda polling processar /vincular e gerar solicitação pendente visível via IPC.
            StatusVinculoIpc statusComPendencia = await AguardarCondicaoAsync(
                () => clienteIpc.SolicitarStatusVinculoAsync(cts.Token),
                s => s.SolicitacaoPendente is not null,
                cts.Token);

            Assert.False(statusComPendencia.PossuiProprietarioVinculado);
            Assert.Equal(DonoUserId, statusComPendencia.SolicitacaoPendente!.UserId);

            // 4. Confirma vínculo localmente via IPC.
            var confirmacao = await clienteIpc.ConfirmarVinculoAsync(
                statusComPendencia.SolicitacaoPendente.SolicitacaoId,
                DonoUserId,
                cts.Token);
            Assert.True(confirmacao.Sucesso);
            Assert.True(confirmacao.StatusAtualizado?.PossuiProprietarioVinculado);
            Assert.Equal(DonoUserId, confirmacao.StatusAtualizado?.ProprietarioUserId);

            // 5. Envia /status como proprietário vinculado e verifica resposta em pt-BR no transporte HTTP fake.
            httpFake.EnfileirarUpdateMensagem(
                updateId: 11,
                chatId: DonoUserId,
                tipoChat: "private",
                userId: DonoUserId,
                texto: "/status",
                dataUtc: relogio.AgoraUtc);

            var mensagensEnviadas = await AguardarCondicaoAsync(
                () => Task.FromResult(httpFake.ObterMensagensEnviadas()),
                lista => lista.Any(m => m.Texto.Contains("Estado do canal", StringComparison.Ordinal)),
                cts.Token);

            Assert.Contains(mensagensEnviadas, m =>
                m.ChatId == DonoUserId
                && m.Texto.Contains($"Proprietário vinculado: ID {DonoUserId}", StringComparison.Ordinal));
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task HostReal_OffsetPersistidoPorBotInclusiveUpdatesIgnorados_InterrupcaoERetomadaSemRepetirControles()
    {
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var dirDados = Path.Combine(_diretorioTemporario, "dados-offset");
        var relogio = new RelogioFalso(BaseUtc);
        var httpFake1 = new HandlerTelegramHttpFake();
        httpFake1.RegistrarBot(TokenBot1, Bot1Id, "notebook_bot_teste", "Notebook Bot Teste");

        await ConfigurarBotEVincularDonoAsync(dirDados, relogio, httpFake1, TokenBot1, DonoUserId);

        // Lote 1: update 100 (/testeconexao) + update 101 (update ignorado, ex. edited_message sem message/callback).
        httpFake1.EnfileirarUpdateMensagem(
            updateId: 100,
            chatId: DonoUserId,
            tipoChat: "private",
            userId: DonoUserId,
            texto: "/testeconexao",
            dataUtc: relogio.AgoraUtc);
        httpFake1.EnfileirarUpdateIgnorado(updateId: 101);

        var nomePipe1 = $"NotebookBot.CP2.Offset1.{Guid.NewGuid():N}";
        using (var host1 = CriarHostIsolado(nomePipe1, sidAtual, dirDados, relogio, httpFake1))
        using (var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            await host1.StartAsync(cts1.Token);

            await AguardarCondicaoAsync(
                () => Task.FromResult(httpFake1.ObterOffsetsSolicitados()),
                offsets => offsets.Contains(102L),
                cts1.Token);

            Assert.Single(httpFake1.ObterMensagensEnviadas(), m =>
                m.Texto.Contains("Conexão ativa com o Notebook Bot", StringComparison.Ordinal));

            await host1.StopAsync(cts1.Token);
        }

        // Verifica arquivo persistido de offsets com ACL NTFS restrita.
        var repoOffsets = new RepositorioOffsetsTelegram(dirDados);
        Assert.True(File.Exists(repoOffsets.CaminhoArquivo));
        Assert.Equal(102L, await repoOffsets.ObterProximoOffsetAsync(Bot1Id));
        var aclOffsets = new FileInfo(repoOffsets.CaminhoArquivo).GetAccessControl();
        Assert.True(aclOffsets.AreAccessRulesProtected);

        // Verifica que outro BotId mantém offset independente.
        Assert.Equal(0L, await repoOffsets.ObterProximoOffsetAsync(999888777L));
        await repoOffsets.SalvarProximoOffsetAsync(999888777L, 55L);
        Assert.Equal(55L, await repoOffsets.ObterProximoOffsetAsync(999888777L));
        Assert.Equal(102L, await repoOffsets.ObterProximoOffsetAsync(Bot1Id));

        // Retomada após interrupção: novo host real no mesmo diretório.
        // Mesmo se o servidor fake tentar reofertar update 100 caso recebesse offset <= 100, o worker deve pedir offset=102.
        var httpFake2 = new HandlerTelegramHttpFake();
        httpFake2.RegistrarBot(TokenBot1, Bot1Id, "notebook_bot_teste", "Notebook Bot Teste");
        httpFake2.EnfileirarUpdateMensagem(
            updateId: 100,
            chatId: DonoUserId,
            tipoChat: "private",
            userId: DonoUserId,
            texto: "/testeconexao",
            dataUtc: relogio.AgoraUtc);
        httpFake2.EnfileirarUpdateMensagem(
            updateId: 102,
            chatId: DonoUserId,
            tipoChat: "private",
            userId: DonoUserId,
            texto: "/ajuda",
            dataUtc: relogio.AgoraUtc);

        var nomePipe2 = $"NotebookBot.CP2.Offset2.{Guid.NewGuid():N}";
        using var host2 = CriarHostIsolado(nomePipe2, sidAtual, dirDados, relogio, httpFake2);
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await host2.StartAsync(cts2.Token);
        try
        {
            var offsetsHost2 = await AguardarCondicaoAsync(
                () => Task.FromResult(httpFake2.ObterOffsetsSolicitados()),
                offsets => offsets.Contains(103L),
                cts2.Token);

            var mensagensHost2 = httpFake2.ObterMensagensEnviadas();
            Assert.Contains(mensagensHost2, m => m.Texto.Contains("Comandos disponíveis", StringComparison.Ordinal));
            Assert.NotEmpty(offsetsHost2);
            Assert.Equal(102L, offsetsHost2[0]);
            Assert.DoesNotContain(mensagensHost2, m => m.Texto.Contains("Conexão ativa", StringComparison.Ordinal));
            Assert.Equal(103L, await new RepositorioOffsetsTelegram(dirDados).ObterProximoOffsetAsync(Bot1Id));
        }
        finally
        {
            await host2.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task HostReal_BackoffCancelamentoERotacaoEmVoo_SemVazarTokenNosLogs()
    {
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var dirDados = Path.Combine(_diretorioTemporario, "dados-backoff");
        var relogio = new RelogioFalso(BaseUtc);
        var logs = new ConcurrentQueue<string>();
        var httpFake = new HandlerTelegramHttpFake();
        httpFake.RegistrarBot(TokenBot1, Bot1Id, "notebook_bot_teste", "Notebook Bot Teste");
        httpFake.RegistrarBot(TokenBot1Rotacionado, Bot1Id, "notebook_bot_teste", "Notebook Bot Teste");

        await ConfigurarBotEVincularDonoAsync(dirDados, relogio, httpFake, TokenBot1, DonoUserId);

        // 1. Primeira tentativa falha com erro HTTP transitório contendo o token na mensagem/URL.
        httpFake.ProgramarFalhaProximaRequisicaoGetUpdates(
            new HttpRequestException($"Falha simulada ao chamar https://api.telegram.org/bot{TokenBot1}/getUpdates (503)."));

        // 2. Após backoff, poll entra em long polling bloqueado até ser cancelado pela rotação.
        httpFake.AtivarBloqueioLongPollingPorToken(TokenBot1);

        var nomePipe = $"NotebookBot.CP2.Backoff.{Guid.NewGuid():N}";
        using var host = CriarHostIsolado(nomePipe, sidAtual, dirDados, relogio, httpFake, logs);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await host.StartAsync(cts.Token);
        try
        {
            // Aguarda entrar no long polling bloqueado do TokenBot1 após recuperar da falha com backoff.
            await httpFake.AguardarLongPollingBloqueadoAsync(cts.Token);

            // Executa rotação de token em voo via IPC.
            await using var clienteIpc = new ClienteIpcNamedPipe(
                new OpcoesIpcCliente { NomePipe = nomePipe, SidServidorEsperado = sidAtual },
                relogio,
                new ResolvedorIdentidadePipeWindows(),
                new DespachanteAcoesSessaoSimulado(relogio));

            await clienteIpc.ConectarAsync(cts.Token);
            var resRotacao = await clienteIpc.RotacionarTokenAsync(TokenBot1Rotacionado, cts.Token);
            Assert.True(resRotacao.Sucesso);

            // Enfileira comando para confirmar que o worker passou a usar imediatamente o token rotacionado.
            httpFake.EnfileirarUpdateMensagem(
                updateId: 200,
                chatId: DonoUserId,
                tipoChat: "private",
                userId: DonoUserId,
                texto: "/testeconexao",
                dataUtc: relogio.AgoraUtc);

            var mensagens = await AguardarCondicaoAsync(
                () => Task.FromResult(httpFake.ObterMensagensEnviadas()),
                // Espera a resposta específica: desde a N7 o serviço também envia o aviso de início ao dono.
                lista => lista.Any(m => m.Token == TokenBot1Rotacionado
                    && m.Texto.Contains("Conexão ativa", StringComparison.Ordinal)),
                cts.Token);

            Assert.Contains(mensagens, m =>
                m.Token == TokenBot1Rotacionado
                && m.Texto.Contains("Conexão ativa", StringComparison.Ordinal));

            // Garante que nenhum token vazou nos logs.
            var todasMensagensLog = logs.ToArray();
            Assert.NotEmpty(todasMensagensLog);
            Assert.All(todasMensagensLog, msg =>
            {
                Assert.DoesNotContain(TokenBot1, msg, StringComparison.Ordinal);
                Assert.DoesNotContain(TokenBot1Rotacionado, msg, StringComparison.Ordinal);
            });
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TransporteTelegramBotApi_CallbackEmPainelAntigoOuSemMensagem_NuncaUsaMessageDateOuUtcNow_ED20NormalParaTexto()
    {
        var dataPainelAntigo = BaseUtc.AddHours(-4);
        var dataTextoExpirado = BaseUtc.AddSeconds(-61);

        var jsonUpdates = JsonSerializer.Serialize(new
        {
            ok = true,
            result = new object[]
            {
                new
                {
                    update_id = 301L,
                    callback_query = new
                    {
                        id = "cb-painel-antigo",
                        from = new { id = DonoUserId, username = "dono", first_name = "Dono" },
                        message = new
                        {
                            date = dataPainelAntigo.ToUnixTimeSeconds(),
                            chat = new { id = DonoUserId, type = "private" },
                            text = "Painel fixado antigo"
                        },
                        data = "atualizar_status"
                    }
                },
                new
                {
                    update_id = 302L,
                    callback_query = new
                    {
                        id = "cb-sem-mensagem",
                        from = new { id = DonoUserId, username = "dono", first_name = "Dono" },
                        data = "controle:apagar_tela_simulada"
                    }
                },
                new
                {
                    update_id = 303L,
                    message = new
                    {
                        date = dataTextoExpirado.ToUnixTimeSeconds(),
                        chat = new { id = DonoUserId, type = "private" },
                        from = new { id = DonoUserId, username = "dono", first_name = "Dono" },
                        text = "/status"
                    }
                },
                new
                {
                    update_id = 304L,
                    edited_message = new
                    {
                        date = BaseUtc.ToUnixTimeSeconds(),
                        text = "edição ignorada"
                    }
                }
            }
        });

        using var handler = new HandlerJsonEstatico(jsonUpdates);
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://api.telegram.org/") };
        using var transporte = new TransporteTelegramBotApi(httpClient);

        var updates = await transporte.ReceberAtualizacoesAsync(TokenBot1, 0, TimeSpan.FromSeconds(5));
        Assert.Equal(4, updates.Count);

        // Callback em painel antigo: EnviadoEmUtc é null (nunca data da mensagem nem UtcNow); DataMensagemOrigemUtc guarda a data do painel.
        Assert.Equal(TipoAtualizacaoTelegram.CallbackQuery, updates[0].Tipo);
        Assert.Null(updates[0].EnviadoEmUtc);
        Assert.Equal(dataPainelAntigo, updates[0].DataMensagemOrigemUtc);

        // Callback sem Message: EnviadoEmUtc também é null (nunca presume clique recente).
        Assert.Equal(TipoAtualizacaoTelegram.CallbackQuery, updates[1].Tipo);
        Assert.Null(updates[1].EnviadoEmUtc);
        Assert.Null(updates[1].DataMensagemOrigemUtc);

        // Texto: preserva timestamp real para D20 normal.
        Assert.Equal(TipoAtualizacaoTelegram.Mensagem, updates[2].Tipo);
        Assert.Equal(dataTextoExpirado, updates[2].EnviadoEmUtc);

        // Update ignorado preserva UpdateId para avanço de offset.
        Assert.Equal(TipoAtualizacaoTelegram.Ignorada, updates[3].Tipo);
        Assert.Equal(304L, updates[3].AtualizacaoId);
    }

    [Fact]
    public async Task GatewayTelegram_PermiteNavegacaoEmPainelAntigo_EExigeConfirmacaoUsoUnico60sVinculadaParaControles()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var cofre = new CofreCredenciaisDpapi(Path.Combine(_diretorioTemporario, "cofre-cb"), DataProtectionScope.LocalMachine);
        var repositorio = new RepositorioConfiguracaoSegura(Path.Combine(_diretorioTemporario, "cfg-cb"));
        var transporte = new TransporteTelegramSimulado();
        transporte.RegistrarBot(TokenBot1, new IdentidadeBotTelegram(Bot1Id, "notebook_bot_teste", "Notebook Bot Teste"));

        var gerenciador = new GerenciadorVinculoTelegram(relogio, cofre, repositorio, transporte);
        await gerenciador.RotacionarTokenLocalAsync(TokenBot1);
        await VincularDonoAsync(gerenciador, DonoUserId, relogio.AgoraUtc);

        var confirmacoes = new GerenciadorConfirmacoesCallback(relogio);
        var gateway = new GatewayTelegram(
            relogio,
            cofre,
            transporte,
            gerenciador,
            new AvaliadorExpiracaoComandos(relogio),
            new RoteadorComandosTelegram(),
            confirmacoesCallback: confirmacoes);

        var agendamento = new AgendamentoConfirmado(
            "agendamento-cb-1",
            "suspender",
            DonoUserId,
            relogio.AgoraUtc,
            relogio.AgoraUtc.AddHours(1));
        gateway.DefinirAgendamentosConfirmados([agendamento]);

        // 1. Navegação em painel antigo (5h atrás, EnviadoEmUtc = null) funciona normalmente.
        var resNavAntiga = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            AtualizacaoId: 1,
            Tipo: TipoAtualizacaoTelegram.CallbackQuery,
            ChatId: DonoUserId,
            TipoChat: TipoChatTelegram.Privado,
            UserId: DonoUserId,
            Username: "dono",
            NomeExibicao: "Dono",
            TextoMensagem: null,
            CallbackId: "cb-nav-antigo",
            DadosCallback: "atualizar_status",
            EnviadoEmUtc: null,
            DataMensagemOrigemUtc: relogio.AgoraUtc.AddHours(-5)));

        Assert.True(resNavAntiga.Autorizada);
        Assert.False(resNavAntiga.DescartadaPorExpiracao);
        Assert.Contains("Proprietário vinculado", resNavAntiga.RespostaEnviadaPtBr, StringComparison.Ordinal);

        // 2. Texto antigo (> 60s) continua descartado normalmente por D20 preservando agendamentos.
        var resTextoExpirado = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            AtualizacaoId: 2,
            Tipo: TipoAtualizacaoTelegram.Mensagem,
            ChatId: DonoUserId,
            TipoChat: TipoChatTelegram.Privado,
            UserId: DonoUserId,
            Username: "dono",
            NomeExibicao: "Dono",
            TextoMensagem: "/status",
            CallbackId: null,
            DadosCallback: null,
            EnviadoEmUtc: relogio.AgoraUtc.AddSeconds(-61)));

        Assert.True(resTextoExpirado.DescartadaPorExpiracao);
        Assert.Single(resTextoExpirado.AgendamentosPreservados);

        // 3. Clique em controle por callback NÃO executa diretamente; exige confirmação recente de uso único (60s).
        var resSolicitaControle = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            AtualizacaoId: 3,
            Tipo: TipoAtualizacaoTelegram.CallbackQuery,
            ChatId: DonoUserId,
            TipoChat: TipoChatTelegram.Privado,
            UserId: DonoUserId,
            Username: "dono",
            NomeExibicao: "Dono",
            TextoMensagem: null,
            CallbackId: "cb-ctrl-1",
            DadosCallback: "controle:apagar_tela_simulada",
            EnviadoEmUtc: null,
            DataMensagemOrigemUtc: relogio.AgoraUtc.AddHours(-5)));

        Assert.True(resSolicitaControle.Autorizada);
        Assert.Contains("Confirmação necessária", resSolicitaControle.RespostaEnviadaPtBr, StringComparison.Ordinal);
        Assert.DoesNotContain("Controle confirmado", resSolicitaControle.RespostaEnviadaPtBr, StringComparison.Ordinal);

        var msgBotoes1 = Assert.Single(transporte.ObterMensagensComBotoes());
        var dadosConfirmar1 = msgBotoes1.Botoes[0][0].DadosCallback;
        Assert.StartsWith("confirmar:", dadosConfirmar1, StringComparison.Ordinal);

        // 4. Confirmação dentro de 60s executa o controle exatamente uma vez.
        relogio.Avancar(TimeSpan.FromSeconds(30));
        var resConfirmacaoOk = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            AtualizacaoId: 4,
            Tipo: TipoAtualizacaoTelegram.CallbackQuery,
            ChatId: DonoUserId,
            TipoChat: TipoChatTelegram.Privado,
            UserId: DonoUserId,
            Username: "dono",
            NomeExibicao: "Dono",
            TextoMensagem: null,
            CallbackId: "cb-conf-1",
            DadosCallback: dadosConfirmar1,
            EnviadoEmUtc: null));

        Assert.True(resConfirmacaoOk.Autorizada);
        Assert.False(resConfirmacaoOk.DescartadaPorExpiracao);
        Assert.Contains("Controle confirmado", resConfirmacaoOk.RespostaEnviadaPtBr, StringComparison.Ordinal);

        // 5. Reuso (replay) do mesmo token de confirmação é rejeitado.
        var resReplay = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            AtualizacaoId: 5,
            Tipo: TipoAtualizacaoTelegram.CallbackQuery,
            ChatId: DonoUserId,
            TipoChat: TipoChatTelegram.Privado,
            UserId: DonoUserId,
            Username: "dono",
            NomeExibicao: "Dono",
            TextoMensagem: null,
            CallbackId: "cb-conf-replay",
            DadosCallback: dadosConfirmar1,
            EnviadoEmUtc: null));

        Assert.Contains("inválida, já utilizada", resReplay.RespostaEnviadaPtBr, StringComparison.Ordinal);

        // 6. Confirmação vencida (> 60s) é descartada preservando agendamentos.
        await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            AtualizacaoId: 6,
            Tipo: TipoAtualizacaoTelegram.CallbackQuery,
            ChatId: DonoUserId,
            TipoChat: TipoChatTelegram.Privado,
            UserId: DonoUserId,
            Username: "dono",
            NomeExibicao: "Dono",
            TextoMensagem: null,
            CallbackId: "cb-ctrl-2",
            DadosCallback: "controle:reacender_tela_simulada",
            EnviadoEmUtc: null));

        var dadosConfirmar2 = transporte.ObterMensagensComBotoes()[1].Botoes[0][0].DadosCallback;
        relogio.Avancar(TimeSpan.FromSeconds(61));

        var resVencido = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            AtualizacaoId: 7,
            Tipo: TipoAtualizacaoTelegram.CallbackQuery,
            ChatId: DonoUserId,
            TipoChat: TipoChatTelegram.Privado,
            UserId: DonoUserId,
            Username: "dono",
            NomeExibicao: "Dono",
            TextoMensagem: null,
            CallbackId: "cb-conf-vencido",
            DadosCallback: dadosConfirmar2,
            EnviadoEmUtc: null));

        Assert.True(resVencido.DescartadaPorExpiracao);
        Assert.Contains("expirada", resVencido.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.Single(resVencido.AgendamentosPreservados);

        // 7. Confirmação vinculada à ação: tentar trocar a ação no callback falha.
        await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            AtualizacaoId: 8,
            Tipo: TipoAtualizacaoTelegram.CallbackQuery,
            ChatId: DonoUserId,
            TipoChat: TipoChatTelegram.Privado,
            UserId: DonoUserId,
            Username: "dono",
            NomeExibicao: "Dono",
            TextoMensagem: null,
            CallbackId: "cb-ctrl-3",
            DadosCallback: "controle:consultar_sessao",
            EnviadoEmUtc: null));

        var dadosConfirmar3 = transporte.ObterMensagensComBotoes()[2].Botoes[0][0].DadosCallback;
        var token3 = dadosConfirmar3.Split(':')[1];
        var resAcaoTrocada = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            AtualizacaoId: 9,
            Tipo: TipoAtualizacaoTelegram.CallbackQuery,
            ChatId: DonoUserId,
            TipoChat: TipoChatTelegram.Privado,
            UserId: DonoUserId,
            Username: "dono",
            NomeExibicao: "Dono",
            TextoMensagem: null,
            CallbackId: "cb-conf-acao-errada",
            DadosCallback: $"confirmar:{token3}:apagar_tela_simulada",
            EnviadoEmUtc: null));

        Assert.Contains("inválida, já utilizada ou incompatível", resAcaoTrocada.RespostaEnviadaPtBr, StringComparison.Ordinal);

        // 8. Nova sessão do mesmo proprietário (re-vínculo) invalida confirmação pendente da sessão anterior.
        await VincularDonoAsync(gerenciador, DonoUserId, relogio.AgoraUtc);
        var resSessaoAntiga = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            AtualizacaoId: 10,
            Tipo: TipoAtualizacaoTelegram.CallbackQuery,
            ChatId: DonoUserId,
            TipoChat: TipoChatTelegram.Privado,
            UserId: DonoUserId,
            Username: "dono",
            NomeExibicao: "Dono",
            TextoMensagem: null,
            CallbackId: "cb-conf-sessao-antiga",
            DadosCallback: dadosConfirmar3,
            EnviadoEmUtc: null));

        Assert.Contains("inválida, já utilizada ou incompatível", resSessaoAntiga.RespostaEnviadaPtBr, StringComparison.Ordinal);

        // 9. Terceiro tentando confirmar é bloqueado pela guarda de autorização e gera alerta.
        var resTerceiro = await gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
            AtualizacaoId: 11,
            Tipo: TipoAtualizacaoTelegram.CallbackQuery,
            ChatId: TerceiroUserId,
            TipoChat: TipoChatTelegram.Privado,
            UserId: TerceiroUserId,
            Username: "terceiro",
            NomeExibicao: "Terceiro",
            TextoMensagem: null,
            CallbackId: "cb-conf-terceiro",
            DadosCallback: dadosConfirmar3,
            EnviadoEmUtc: null));

        Assert.False(resTerceiro.Autorizada);
        Assert.NotNull(resTerceiro.TentativaNaoAutorizada);
    }

    [Fact]
    public async Task IpcTransitoSeguro_RotacionarTokenNaoTrafegaEmClaro_FailClosedSemChave_ESemVazamentoEmLogsToStringEErros()
    {
        // 1. Contrato RotacionarTokenIpc não possui propriedade em claro e ToString não vaza.
        Assert.Null(typeof(RotacionarTokenIpc).GetProperty("NovoTokenBot"));
        var payloadExemplo = new RotacionarTokenIpc("bm9uY2U=", "Y2lmcmFkbw==", "dGFn");
        Assert.Equal("RotacionarTokenIpc([protegido])", payloadExemplo.ToString());

        // 2. Sanitizador redige token inclusive acoplado ao prefixo /bot<token> em URLs.
        var textoComUrl = $"Falha GET https://api.telegram.org/bot{TokenBot1}/getUpdates";
        var textoSanitizado = SanitizadorLogSeguro.SanitizarTexto(textoComUrl);
        Assert.DoesNotContain(TokenBot1, textoSanitizado, StringComparison.Ordinal);
        Assert.Contains("[segredo-omitido]", textoSanitizado, StringComparison.Ordinal);

        // 3. TransporteTelegramBotApi sanitiza erro HTTP sem vazar token na exceção.
        using var handlerErro = new HandlerHttpErroComToken(TokenBot1);
        using var httpClientErro = new HttpClient(handlerErro) { BaseAddress = new Uri("https://api.telegram.org/") };
        using var transporteErro = new TransporteTelegramBotApi(httpClientErro);
        var exHttp = await Assert.ThrowsAsync<HttpRequestException>(() => transporteErro.ObterIdentidadeBotAsync(TokenBot1));
        Assert.DoesNotContain(TokenBot1, exHttp.Message, StringComparison.Ordinal);

        // 4. Comunicação IPC real sobre Named Pipe isolado: captura JSON do fio e valida que token nunca trafega em claro.
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var nomePipe = $"NotebookBot.CP2.IpcSegredo.{Guid.NewGuid():N}";
        var relogio = new RelogioFalso(BaseUtc);
        var cofre = new CofreCredenciaisDpapi(Path.Combine(_diretorioTemporario, "cofre-ipc"), DataProtectionScope.LocalMachine);
        var repo = new RepositorioConfiguracaoSegura(Path.Combine(_diretorioTemporario, "cfg-ipc"));
        var transporteSimulado = new TransporteTelegramSimulado();
        transporteSimulado.RegistrarBot(TokenBot1, new IdentidadeBotTelegram(Bot1Id, "notebook_bot_teste", "Notebook Bot Teste"));
        var gerenciador = new GerenciadorVinculoTelegram(relogio, cofre, repo, transporteSimulado);

        var logsServidor = new ConcurrentQueue<string>();
        using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(new ProvedorLogLista(logsServidor)));

        var servidor = new ServidorIpcNamedPipe(
            new OpcoesIpcServidor { NomePipe = nomePipe, SidProprietarioAutorizado = sidAtual },
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            loggerFactory.CreateLogger<ServidorIpcNamedPipe>(),
            gerenciador);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var tarefaServidor = servidor.ExecutarAsync(cts.Token);

        try
        {
            await servidor.AguardarServidorProntoAsync(cts.Token);

            // 4a. Cliente sem chave ECDH negociada falha fechado ao enviar RotacionarToken.
            await using (var pipeSemChave = new NamedPipeClientStream(".", nomePipe, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await pipeSemChave.ConnectAsync(2000, cts.Token);
                var handshakeSemChave = EnquadramentoIpc.CriarEnvelope(
                    TipoMensagemIpc.Handshake,
                    new HandshakeIpc(1, 1, "SemChave", Guid.NewGuid(), ChavePublicaEcdhBase64: null),
                    BaseUtc);
                await EnquadramentoIpc.EscreverEnvelopeAsync(
                    pipeSemChave, handshakeSemChave, ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes, TimeSpan.FromSeconds(2), cts.Token);

                var respHandshake = await EnquadramentoIpc.LerEnvelopeAsync(
                    pipeSemChave, ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes, TimeSpan.FromSeconds(2), cts.Token);
                Assert.NotNull(respHandshake);

                var reqSemChave = EnquadramentoIpc.CriarEnvelope(
                    TipoMensagemIpc.RotacionarToken,
                    new RotacionarTokenIpc("bm9uY2U=", "Y2lmcmFkbw==", "dGFn"),
                    BaseUtc);
                await EnquadramentoIpc.EscreverEnvelopeAsync(
                    pipeSemChave, reqSemChave, ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes, TimeSpan.FromSeconds(2), cts.Token);

                var erroSemChave = await EnquadramentoIpc.LerEnvelopeAsync(
                    pipeSemChave, ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes, TimeSpan.FromSeconds(2), cts.Token);
                Assert.NotNull(erroSemChave);
                Assert.Equal(TipoMensagemIpc.ErroProtocolo, erroSemChave!.Tipo);
                var payloadErro = EnquadramentoIpc.DesserializarPayload<ErroProtocoloIpc>(erroSemChave);
                Assert.Equal("chave_transporte_ausente", payloadErro.Codigo);
            }

            // 4b. Cifragem em trânsito ECDH + AES-GCM protege o token no envelope JSON serializado.
            using var ecdhA = CriptografiaTransitoIpc.CriarParChavesEfemero();
            using var ecdhB = CriptografiaTransitoIpc.CriarParChavesEfemero();
            var sessaoId = Guid.NewGuid();
            var chaveA = CriptografiaTransitoIpc.DerivarChaveSessao(ecdhA, CriptografiaTransitoIpc.ExportarChavePublicaBase64(ecdhB), sessaoId);
            var chaveB = CriptografiaTransitoIpc.DerivarChaveSessao(ecdhB, CriptografiaTransitoIpc.ExportarChavePublicaBase64(ecdhA), sessaoId);
            var correlacao = Guid.NewGuid();
            var (nonce, cifrado, tag) = CriptografiaTransitoIpc.CifrarSegredo(chaveA, TokenBot1, correlacao);
            var envelopeFio = EnquadramentoIpc.CriarEnvelope(
                TipoMensagemIpc.RotacionarToken,
                new RotacionarTokenIpc(nonce, cifrado, tag),
                BaseUtc,
                correlacao);
            var bytesFio = EnquadramentoIpc.SerializarEnvelope(envelopeFio, ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes);
            var textoFio = Encoding.UTF8.GetString(bytesFio);
            Assert.DoesNotContain(TokenBot1, textoFio, StringComparison.Ordinal);
            Assert.DoesNotContain("AAFakeToken", textoFio, StringComparison.Ordinal);
            Assert.DoesNotContain(TokenBot1, envelopeFio.ToString(), StringComparison.Ordinal);
            Assert.Equal(TokenBot1, CriptografiaTransitoIpc.DecifrarSegredo(chaveB, nonce, cifrado, tag, correlacao));
            CriptografiaTransitoIpc.ZerarChave(ref chaveA);
            CriptografiaTransitoIpc.ZerarChave(ref chaveB);

            // 4c. Fluxo real ClienteIpcNamedPipe -> ServidorIpcNamedPipe grava no cofre DPAPI sem vazar em logs/ToString.
            await using var cliente = new ClienteIpcNamedPipe(
                new OpcoesIpcCliente { NomePipe = nomePipe, SidServidorEsperado = sidAtual },
                relogio,
                new ResolvedorIdentidadePipeWindows(),
                new DespachanteAcoesSessaoSimulado(relogio));

            await cliente.ConectarAsync(cts.Token);
            var res = await cliente.RotacionarTokenAsync(TokenBot1, cts.Token);
            Assert.True(res.Sucesso);
            Assert.Equal(TokenBot1, await cofre.ObterTokenAsync(cts.Token));
            Assert.DoesNotContain(TokenBot1, res.MensagemSeguraPtBr, StringComparison.Ordinal);
            Assert.DoesNotContain(TokenBot1, res.ToString(), StringComparison.Ordinal);
            Assert.All(logsServidor, msg => Assert.DoesNotContain(TokenBot1, msg, StringComparison.Ordinal));
        }
        finally
        {
            await cts.CancelAsync();
            await tarefaServidor;
        }
    }

    private static IHost CriarHostIsolado(
        string nomePipe,
        string sidAtual,
        string dirDados,
        RelogioFalso relogio,
        HttpMessageHandler handlerHttpFake,
        ConcurrentQueue<string>? logs = null)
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
            services.AddSingleton<IRelogio>(relogio);
            services.AddSingleton(handlerHttpFake);
            // Avisos N7 fora destes testes: não disputam o sendMessage observado nem leem a máquina real.
            services.AddSingleton<ICentralAvisos>(new CentralAvisosDescartavelTeste());
            services.AddSingleton(new OpcoesPollingTelegram
            {
                TimeoutLongPolling = TimeSpan.FromSeconds(2),
                IntervaloEsperaSemToken = TimeSpan.FromMilliseconds(150),
                PoliticaBackoff = new PoliticaReconexaoIpc(
                    TimeSpan.FromMilliseconds(30),
                    TimeSpan.FromMilliseconds(100),
                    2.0)
            });
        });

        return builder.Build();
    }

    private static async Task ConfigurarBotEVincularDonoAsync(
        string dirDados,
        IRelogio relogio,
        HandlerTelegramHttpFake httpFake,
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

    private sealed class HandlerJsonEstatico(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class HandlerHttpErroComToken(string token) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            throw new HttpRequestException($"Erro simulado em https://api.telegram.org/bot{token}/getMe");
        }
    }

    private sealed partial class HandlerTelegramHttpFake : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, (long BotId, string Username, string Nome)> _bots = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<(long UpdateId, object Payload)> _filaUpdates = new();
        private readonly ConcurrentQueue<long> _offsetsSolicitados = new();
        private readonly ConcurrentQueue<(string Token, long ChatId, string Texto)> _mensagensEnviadas = new();
        private readonly ConcurrentQueue<Exception> _falhasGetUpdates = new();
        private readonly object _travaBloqueio = new();
        private string? _tokenBloqueioLongPolling;
        private TaskCompletionSource<bool> _longPollingBloqueadoTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void RegistrarBot(string token, long botId, string username, string nome)
        {
            _bots[token] = (botId, username, nome);
        }

        public void ProgramarFalhaProximaRequisicaoGetUpdates(Exception ex)
        {
            _falhasGetUpdates.Enqueue(ex);
        }

        public void AtivarBloqueioLongPollingPorToken(string token)
        {
            lock (_travaBloqueio)
            {
                _tokenBloqueioLongPolling = token;
                _longPollingBloqueadoTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public Task AguardarLongPollingBloqueadoAsync(CancellationToken ct)
        {
            TaskCompletionSource<bool> tcs;
            lock (_travaBloqueio)
            {
                tcs = _longPollingBloqueadoTcs;
            }

            return tcs.Task.WaitAsync(ct);
        }

        public void EnfileirarUpdateMensagem(
            long updateId,
            long chatId,
            string tipoChat,
            long userId,
            string texto,
            DateTimeOffset dataUtc)
        {
            _filaUpdates.Enqueue((updateId, new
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

        public void EnfileirarUpdateIgnorado(long updateId)
        {
            _filaUpdates.Enqueue((updateId, new
            {
                update_id = updateId,
                edited_message = new
                {
                    date = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    text = "ignorado"
                }
            }));
        }

        public IReadOnlyList<long> ObterOffsetsSolicitados() => [.. _offsetsSolicitados];
        public IReadOnlyList<(string Token, long ChatId, string Texto)> ObterMensagensEnviadas() => [.. _mensagensEnviadas];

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
                    if (_falhasGetUpdates.TryDequeue(out var falha))
                    {
                        throw falha;
                    }

                    var offset = ExtrairOffset(request.RequestUri?.Query);
                    _offsetsSolicitados.Enqueue(offset);

                    var selecionados = new List<object>();
                    var naoElegiveis = new List<(long UpdateId, object Payload)>();
                    while (_filaUpdates.TryDequeue(out var item))
                    {
                        if (item.UpdateId >= offset)
                        {
                            selecionados.Add(item.Payload);
                        }
                        else
                        {
                            naoElegiveis.Add(item);
                        }
                    }

                    foreach (var item in naoElegiveis)
                    {
                        _filaUpdates.Enqueue(item);
                    }

                    if (selecionados.Count == 0 && string.Equals(_tokenBloqueioLongPolling, token, StringComparison.Ordinal))
                    {
                        TaskCompletionSource<bool> tcs;
                        lock (_travaBloqueio)
                        {
                            _tokenBloqueioLongPolling = null;
                            tcs = _longPollingBloqueadoTcs;
                        }

                        tcs.TrySetResult(true);
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                    }

                    var json = JsonSerializer.Serialize(new { ok = true, result = selecionados });
                    return ResponderJson(json);
                }

                case "sendMessage":
                {
                    var corpo = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(corpo);
                    var chatId = doc.RootElement.GetProperty("chat_id").GetInt64();
                    var texto = doc.RootElement.GetProperty("text").GetString() ?? string.Empty;
                    _mensagensEnviadas.Enqueue((token, chatId, texto));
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
