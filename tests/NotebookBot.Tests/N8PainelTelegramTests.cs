using System.Net;
using System.Text;
using System.Text.Json;
using NotebookBot.Core;
using NotebookBot.Core.Painel;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;
using NotebookBot.Core.Telegram.Painel;
using NotebookBot.Service;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>N8.5 e N8.6: painel fixado, navegação, sinais agrupados e transporte de edição/fixação do Telegram.</summary>
public sealed class N8PainelTelegramTests
{
    private const long Dono = 4242;
    private const long Estranho = 555;
    private const long GrupoId = -100123;
    private const string TokenSintetico = "123:token-teste";
    private static readonly DateTimeOffset AgoraUtc = new(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ComandoPainel_EnviaEFixaUmaVez_EDepoisEditaAMesmaMensagem()
    {
        using var ctx = new CtxPainel();

        var primeiro = await ctx.MensagemAsync("/painel");
        Assert.True(primeiro.Autorizada);
        Assert.Single(ctx.Transporte.ObterEnviosComId());
        Assert.Single(ctx.Transporte.ObterFixacoes());
        Assert.Empty(ctx.Transporte.ObterEdicoes());

        var idPainel = ctx.Transporte.ObterEnviosComId()[0].MensagemId;
        Assert.Equal(idPainel, ctx.Transporte.ObterFixacoes()[0].MensagemId);
        Assert.Equal(idPainel, await ctx.Repositorio.ObterMensagemIdAsync(Dono));

        await ctx.MensagemAsync("/painel");

        // Segundo /painel edita o existente: sem novo envio e sem nova fixação.
        Assert.Single(ctx.Transporte.ObterEnviosComId());
        Assert.Single(ctx.Transporte.ObterFixacoes());
        var edicao = Assert.Single(ctx.Transporte.ObterEdicoes());
        Assert.Equal(idPainel, edicao.MensagemId);
    }

    [Fact]
    public async Task NavegacaoEVoltar_EditamAMesmaMensagemClicada()
    {
        using var ctx = new CtxPainel();
        await ctx.MensagemAsync("/painel");
        var idPainel = ctx.Transporte.ObterEnviosComId()[0].MensagemId;

        await ctx.CallbackAsync("painel:energia", mensagemId: idPainel);
        await ctx.CallbackAsync("painel:inicio", mensagemId: idPainel);

        var edicoes = ctx.Transporte.ObterEdicoes();
        Assert.Equal(2, edicoes.Count);
        Assert.All(edicoes, e => Assert.Equal(idPainel, e.MensagemId));
        Assert.Contains("Energia:", edicoes[0].TextoPtBr);
        Assert.Contains(edicoes[1].Botoes.SelectMany(l => l).Select(b => b.DadosCallback), d => d == "painel:energia");

        // Navegação não envia mensagem nova nem fixa outra.
        Assert.Single(ctx.Transporte.ObterEnviosComId());
        Assert.Single(ctx.Transporte.ObterFixacoes());
    }

    [Fact]
    public async Task CallbackDeOutroUsuarioOuDeGrupo_EhRecusado()
    {
        using var ctx = new CtxPainel();
        await ctx.MensagemAsync("/painel");
        var idPainel = ctx.Transporte.ObterEnviosComId()[0].MensagemId;

        var deOutro = await ctx.CallbackAsync("painel:energia", usuario: Estranho, chat: Estranho, mensagemId: idPainel);
        var deGrupo = await ctx.CallbackAsync("painel:energia", usuario: Dono, chat: GrupoId, tipo: TipoChatTelegram.Grupo, mensagemId: idPainel);

        Assert.False(deOutro.Autorizada);
        Assert.False(deGrupo.Autorizada);
        Assert.Empty(ctx.Transporte.ObterEdicoes());
        Assert.DoesNotContain(ctx.Transporte.ObterEdicoes(), e => e.TextoPtBr.Contains("Energia:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CallbackExpirado_EhRecusadoSemEdicao()
    {
        using var ctx = new CtxPainel();
        await ctx.MensagemAsync("/painel");
        var idPainel = ctx.Transporte.ObterEnviosComId()[0].MensagemId;

        var resultado = await ctx.CallbackAsync(
            "painel:energia",
            mensagemId: idPainel,
            enviadoEmUtc: ctx.Relogio.AgoraUtc.AddSeconds(-120));

        Assert.True(resultado.DescartadaPorExpiracao);
        Assert.Contains("preservados", resultado.RespostaEnviadaPtBr, StringComparison.Ordinal);
        Assert.Empty(ctx.Transporte.ObterEdicoes());
    }

    [Fact]
    public async Task UmaHoraSemSinal_NaoEditaNada()
    {
        using var ctx = new CtxPainel();
        await ctx.MensagemAsync("/painel");

        ctx.Relogio.Avancar(TimeSpan.FromHours(1));
        await ctx.Gateway.AguardarSinaisPainelAsync();

        Assert.Empty(ctx.Transporte.ObterEdicoes());
    }

    [Fact]
    public async Task SinalUnico_EditaUmaVez()
    {
        using var ctx = new CtxPainel();
        await ctx.MensagemAsync("/painel");
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(31));

        ctx.Sinal.Sinalizar("Aviso crítico de teste");
        await ctx.Gateway.AguardarSinaisPainelAsync();

        Assert.Single(ctx.Transporte.ObterEdicoes());
        Assert.Empty(ctx.Agendador.Atrasos);
    }

    [Fact]
    public async Task CincoSinaisEm10s_UmaEdicaoImediataEUmaNoFimDaJanela()
    {
        using var ctx = new CtxPainel();
        await ctx.MensagemAsync("/painel");
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(31));
        var edicoesAntes = ctx.Transporte.ObterEdicoes().Count;

        for (var i = 0; i < 5; i++)
        {
            ctx.Sinal.Sinalizar("Aviso crítico de teste");
            await ctx.Gateway.AguardarSinaisPainelAsync();
            ctx.Relogio.Avancar(TimeSpan.FromSeconds(2));
        }

        // Um sinal imediato (fora da janela) e nenhuma edição extra enquanto a janela espera: só UMA reedição agendada.
        Assert.Equal(edicoesAntes + 1, ctx.Transporte.ObterEdicoes().Count);
        var atraso = Assert.Single(ctx.Agendador.Atrasos);
        Assert.Equal(TimeSpan.FromSeconds(28), atraso);

        // Fim da janela (T31 + 30 s = T61; relógio está em T39).
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(22));
        ctx.Agendador.Disparar();
        await ctx.Gateway.AguardarReedicaoPainelAgendadaAsync();

        Assert.Equal(edicoesAntes + 2, ctx.Transporte.ObterEdicoes().Count);
    }

    [Fact]
    public async Task SinalDentroDaJanelaSemNadaDepois_ReeditaNoFimDaJanela()
    {
        using var ctx = new CtxPainel();
        await ctx.MensagemAsync("/painel");
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(31));
        ctx.Sinal.Sinalizar("Aviso de atenção");
        await ctx.Gateway.AguardarSinaisPainelAsync();
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(10));

        ctx.Sinal.Sinalizar("Aviso crítico dentro da janela");
        await ctx.Gateway.AguardarSinaisPainelAsync();
        // Só a edição imediata até aqui; o segundo sinal ficou pendente com reedição agendada para T61.
        Assert.Single(ctx.Transporte.ObterEdicoes());
        Assert.Equal(TimeSpan.FromSeconds(20), Assert.Single(ctx.Agendador.Atrasos));

        ctx.Relogio.Avancar(TimeSpan.FromSeconds(20));
        ctx.Agendador.Disparar();
        await ctx.Gateway.AguardarReedicaoPainelAgendadaAsync();

        var edicoes = ctx.Transporte.ObterEdicoes();
        Assert.Equal(2, edicoes.Count);
        Assert.Contains(edicoes[1].Botoes.SelectMany(l => l), b => b.DadosCallback == "painel:energia");
    }

    [Fact]
    public async Task SinalComEnergiaAberta_ReeditaAEnergiaComDadosAtuais()
    {
        using var ctx = new CtxPainel();
        await ctx.MensagemAsync("/painel");
        var idPainel = ctx.Transporte.ObterEnviosComId()[0].MensagemId;
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(31));
        await ctx.CallbackAsync("painel:energia", mensagemId: idPainel);

        ctx.Sinal.Sinalizar("Aviso crítico de teste");
        await ctx.Gateway.AguardarSinaisPainelAsync();

        var edicoes = ctx.Transporte.ObterEdicoes();
        Assert.Equal(2, edicoes.Count);
        Assert.Contains("Energia:", edicoes[1].TextoPtBr, StringComparison.Ordinal);
        Assert.Contains(edicoes[1].Botoes.SelectMany(l => l), b => b.TextoPtBr == "Desligar");
    }

    [Fact]
    public async Task ArquivoAntigoSemMenus_LeInicioComoPadrao()
    {
        using var ctx = new CtxPainel();
        await File.WriteAllTextAsync(
            Path.Combine(ctx.Diretorio, RepositorioPainelTelegram.NomeArquivo),
            """{"VersaoEsquema":1,"MensagensPorChat":{"4242":777}}""");
        var repo = new RepositorioPainelTelegram(ctx.Diretorio);

        Assert.Equal(777, await repo.ObterMensagemIdAsync(Dono));
        Assert.Equal(MenuPainelTelegram.Inicio, await repo.ObterMenuAsync(Dono));
    }

    [Fact]
    public async Task Encerramento_CancelaReedicaoAgendada()
    {
        using var ctx = new CtxPainel();
        await ctx.MensagemAsync("/painel");
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(31));
        ctx.Sinal.Sinalizar("Aviso crítico de teste");
        await ctx.Gateway.AguardarSinaisPainelAsync();
        var edicoesAntes = ctx.Transporte.ObterEdicoes().Count;

        ctx.Relogio.Avancar(TimeSpan.FromSeconds(2));
        ctx.Sinal.Sinalizar("Segundo aviso dentro da janela");
        await ctx.Gateway.AguardarSinaisPainelAsync();
        Assert.Single(ctx.Agendador.Atrasos);

        ctx.Gateway.EncerrarPainel();
        Assert.True(ctx.Agendador.UltimoToken.IsCancellationRequested);

        ctx.Relogio.Avancar(TimeSpan.FromSeconds(30));
        ctx.Agendador.Disparar();
        await ctx.Gateway.AguardarReedicaoPainelAgendadaAsync();

        Assert.Equal(edicoesAntes, ctx.Transporte.ObterEdicoes().Count);
    }

    [Fact]
    public async Task SinalSemPainelFixado_NaoEditaNemEnvia()
    {
        using var ctx = new CtxPainel();

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(5));
        ctx.Sinal.Sinalizar("Perfil alterado");
        await ctx.Gateway.AguardarSinaisPainelAsync();

        Assert.Empty(ctx.Transporte.ObterEdicoes());
        Assert.Empty(ctx.Transporte.ObterEnviosComId());
    }

    [Fact]
    public async Task MensagemApagada_EnviaNovaEFixa()
    {
        using var ctx = new CtxPainel();
        await ctx.MensagemAsync("/painel");
        var antigo = ctx.Transporte.ObterEnviosComId()[0].MensagemId;
        ctx.Transporte.RemoverMensagem(Dono, antigo);

        var resposta = await ctx.MensagemAsync("/painel");

        Assert.Equal("Painel enviado e fixado.", resposta.RespostaEnviadaPtBr);
        var envios = ctx.Transporte.ObterEnviosComId();
        Assert.Equal(2, envios.Count);
        var novo = envios[1].MensagemId;
        Assert.NotEqual(antigo, novo);
        Assert.Equal(novo, ctx.Transporte.ObterFixacoes().Last().MensagemId);
        Assert.Equal(novo, await ctx.Repositorio.ObterMensagemIdAsync(Dono));
    }

    [Fact]
    public async Task NenhumTextoOuBotao_MencionaLigar()
    {
        using var ctx = new CtxPainel();
        await ctx.MensagemAsync("/painel");
        await ctx.MensagemAsync("/status");
        await ctx.MensagemAsync("/ajuda");
        var idPainel = ctx.Transporte.ObterEnviosComId()[0].MensagemId;
        foreach (var menu in Enum.GetValues<MenuPainelTelegram>().Where(m => m != MenuPainelTelegram.Abrir))
        {
            await ctx.CallbackAsync(CallbacksPainelTelegram.DadosDoMenu(menu), mensagemId: idPainel);
        }

        var textos = ctx.TodosOsTextos();
        var dados = ctx.TodosOsDadosDeBotao();
        Assert.NotEmpty(textos);
        Assert.NotEmpty(dados);
        // "desligar" é ação válida (controle:desligar_sistema); o comando proibido é o "ligar" isolado.
        var comandoLigar = new System.Text.RegularExpressions.Regex(@"(?<![a-zA-Z])/?ligar(?![a-zA-Z])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        Assert.DoesNotContain(textos, t => comandoLigar.IsMatch(t));
        Assert.DoesNotContain(dados, d => comandoLigar.IsMatch(d));
    }

    [Fact]
    public async Task BotaoDeEnergia_LevaAConfirmacao_SemExecutarNada()
    {
        using var ctx = new CtxPainel();
        await ctx.MensagemAsync("/painel");
        var idPainel = ctx.Transporte.ObterEnviosComId()[0].MensagemId;
        await ctx.CallbackAsync("painel:energia", mensagemId: idPainel);

        var botaoDesligar = ctx.Transporte.ObterEdicoes()[0].Botoes.SelectMany(l => l)
            .Single(b => b.TextoPtBr == "Desligar");
        Assert.Equal("controle:desligar_sistema", botaoDesligar.DadosCallback);

        var resultado = await ctx.CallbackAsync(botaoDesligar.DadosCallback, mensagemId: idPainel);

        Assert.Contains("Confirmação necessária para 'Desligar notebook", resultado.RespostaEnviadaPtBr, StringComparison.Ordinal);
        var ultimaComBotoes = ctx.Transporte.ObterMensagensComBotoes().Last();
        Assert.Contains("Confirmação necessária", ultimaComBotoes.TextoPtBr, StringComparison.Ordinal);
        Assert.Contains(ultimaComBotoes.Botoes.SelectMany(l => l), b => b.DadosCallback.StartsWith("confirmar:", StringComparison.Ordinal));
        Assert.DoesNotContain(ctx.TodosOsTextos(), t => t.Contains("Gerenciador de ações de energia não configurado", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AcaoDePerfilNoPainel_PassaPorConfirmacao()
    {
        using var ctx = new CtxPainel();

        var resultado = await ctx.CallbackAsync("painel:acao:aplicar_perfil_economico");

        Assert.Contains("Confirmação necessária para 'Aplicar perfil de energia (economico)'", resultado.RespostaEnviadaPtBr, StringComparison.Ordinal);
        var ultima = ctx.Transporte.ObterMensagensComBotoes().Last();
        Assert.Contains(ultima.Botoes.SelectMany(l => l), b => b.DadosCallback.EndsWith(":aplicar_perfil_economico", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Status_TemBotoesDetalhesEAbrirPainel()
    {
        using var ctx = new CtxPainel();

        await ctx.MensagemAsync("/status");

        var ultima = ctx.Transporte.ObterMensagensComBotoes().Last();
        var botoes = ultima.Botoes.SelectMany(l => l).ToList();
        Assert.Contains(botoes, b => b.TextoPtBr == "Detalhes" && b.DadosCallback == "painel:status");
        Assert.Contains(botoes, b => b.TextoPtBr == "Abrir painel" && b.DadosCallback == "painel:abrir");
    }

    [Fact]
    public void DadosDeBotao_CabemNoLimiteDoTelegram_EAcoesCabemNoPrazoDeConfirmacao()
    {
        var todos = Enum.GetValues<MenuPainelTelegram>().Select(CallbacksPainelTelegram.DadosDoMenu).ToList();
        todos.Add($"{RoteadorComandosTelegram.PrefixoAcaoPainel}{RoteadorComandosTelegram.PrefixoCancelarAgendamento}a1b2c3d4");
        todos.Add($"{RoteadorComandosTelegram.PrefixoAcaoPainel}fechar_app_navegador");
        todos.Add($"{RoteadorComandosTelegram.PrefixoMidiaPainel}relatorio_hoje");
        todos.Add($"{RoteadorComandosTelegram.PrefixoMidiaPainel}relatorio_7d");
        todos.Add($"{RoteadorComandosTelegram.PrefixoMidiaPainel}grafico_cpu_hoje");
        todos.Add($"{RoteadorComandosTelegram.PrefixoMidiaPainel}grafico_bateria_hoje");
        todos.Add($"{RoteadorComandosTelegram.PrefixoMidiaPainel}exportar_pdf_7d");
        todos.Add($"{RoteadorComandosTelegram.PrefixoMidiaPainel}exportar_csv_7d");
        todos.Add(RoteadorComandosTelegram.CallbackCancelarContagem);
        todos.Add(RoteadorComandosTelegram.CallbackCancelarContagemPainel);

        string[] acoesTela =
        [
            RoteadorComandosTelegram.AcaoAutonomoAtivar,
            RoteadorComandosTelegram.AcaoAutonomoSair,
            RoteadorComandosTelegram.AcaoTampaTomadaContinuar,
            RoteadorComandosTelegram.AcaoTampaTomadaSuspender,
            RoteadorComandosTelegram.AcaoTampaBateriaSuspender,
            RoteadorComandosTelegram.AcaoTampaBateriaContinuar
        ];

        foreach (var acao in acoesTela)
        {
            todos.Add($"{RoteadorComandosTelegram.PrefixoAcaoPainel}{acao}");
            todos.Add($"{RoteadorComandosTelegram.PrefixoConfirmacaoCallback}0123456789abcdef:{acao}");
            Assert.True(acao.Length <= 32, acao);
        }

        Assert.All(todos, d => Assert.True(Encoding.UTF8.GetByteCount(d) <= 64, d));

        // A ação de confirmação é guardada como texto de até 32 caracteres pelo gerenciador de confirmações.
        foreach (var app in NotebookBot.Core.Aplicativos.CatalogoAplicativosAutorizados.Todos)
        {
            Assert.True($"fechar_app_{app.Slug}".Length <= 32, app.Slug);
            Assert.True($"abrir_app_{app.Slug}".Length <= 32, app.Slug);
        }
    }

    [Fact]
    public async Task RepositorioPainel_PersisteEmArquivoEReabre()
    {
        using var ctx = new CtxPainel();
        var repo = new RepositorioPainelTelegram(ctx.Diretorio);

        await repo.DefinirMensagemIdAsync(Dono, 777);
        var reaberto = new RepositorioPainelTelegram(ctx.Diretorio);

        Assert.Equal(777, await reaberto.ObterMensagemIdAsync(Dono));
        Assert.True(File.Exists(Path.Combine(ctx.Diretorio, "painel-telegram.json")));
        Assert.Empty(Directory.GetFiles(ctx.Diretorio, ".tmp-painel-*"));
    }

    [Fact]
    public async Task TransporteReal_EditaComEditMessageText_NoHostDaApi()
    {
        var handler = new HandlerHttpFalso((req, corpo) => RespostaJson(HttpStatusCode.OK, """{"ok":true,"result":{}}"""));
        var transporte = CriarTransporte(handler);

        await transporte.EditarMensagemComBotoesAsync(
            TokenSintetico,
            Dono,
            55,
            "Texto novo",
            [[new BotaoInlineTelegram("Voltar", "painel:inicio")]]);

        var requisicao = Assert.Single(handler.Requisicoes);
        Assert.Equal("api.telegram.org", requisicao.Uri.Host);
        Assert.EndsWith("/editMessageText", requisicao.Uri.AbsolutePath, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(requisicao.Corpo);
        Assert.Equal(55, json.RootElement.GetProperty("message_id").GetInt64());
        Assert.Equal("Texto novo", json.RootElement.GetProperty("text").GetString());
        Assert.Equal("painel:inicio", json.RootElement.GetProperty("reply_markup").GetProperty("inline_keyboard")[0][0].GetProperty("callback_data").GetString());
    }

    [Fact]
    public async Task TransporteReal_MensagemNaoModificada_ContaComoSucesso()
    {
        var handler = new HandlerHttpFalso((_, _) => RespostaJson(
            HttpStatusCode.BadRequest,
            """{"ok":false,"error_code":400,"description":"Bad Request: message is not modified: specified new message content and reply markup are exactly the same"}"""));
        var transporte = CriarTransporte(handler);

        await transporte.EditarMensagemComBotoesAsync(TokenSintetico, Dono, 55, "Igual", []);
    }

    [Fact]
    public async Task TransporteReal_MensagemInexistente_LancaExcecaoTipada()
    {
        var handler = new HandlerHttpFalso((_, _) => RespostaJson(
            HttpStatusCode.BadRequest,
            """{"ok":false,"error_code":400,"description":"Bad Request: message to edit not found"}"""));
        var transporte = CriarTransporte(handler);

        await Assert.ThrowsAsync<MensagemTelegramInexistenteException>(() =>
            transporte.EditarMensagemComBotoesAsync(TokenSintetico, Dono, 55, "x", []));
    }

    [Fact]
    public async Task TransporteReal_FixarUsaPinChatMessageSemNotificacao()
    {
        var handler = new HandlerHttpFalso((_, _) => RespostaJson(HttpStatusCode.OK, """{"ok":true,"result":true}"""));
        var transporte = CriarTransporte(handler);

        await transporte.FixarMensagemAsync(TokenSintetico, Dono, 55);

        var requisicao = Assert.Single(handler.Requisicoes);
        Assert.EndsWith("/pinChatMessage", requisicao.Uri.AbsolutePath, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(requisicao.Corpo);
        Assert.Equal(55, json.RootElement.GetProperty("message_id").GetInt64());
        Assert.True(json.RootElement.GetProperty("disable_notification").GetBoolean());
    }

    [Fact]
    public async Task TransporteReal_EnviarComBotoes_DevolveMessageId()
    {
        var handler = new HandlerHttpFalso((_, _) => RespostaJson(HttpStatusCode.OK, """{"ok":true,"result":{"message_id":91,"date":1,"chat":{"id":4242,"type":"private"}}}"""));
        var transporte = CriarTransporte(handler);

        var id = await transporte.EnviarMensagemComBotoesRetornandoIdAsync(TokenSintetico, Dono, "Painel", []);

        Assert.Equal(91, id);
    }

    [Fact]
    public async Task TransporteReal_ErroHttp_NaoExpoeToken()
    {
        var handler = new HandlerHttpFalso((_, _) => RespostaJson(HttpStatusCode.InternalServerError, """{"ok":false,"description":"erro interno"}"""));
        var transporte = CriarTransporte(handler);

        var erro = await Assert.ThrowsAnyAsync<Exception>(() =>
            transporte.EditarMensagemComBotoesAsync(TokenSintetico, Dono, 55, "x", []));

        Assert.DoesNotContain(TokenSintetico, erro.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(TokenSintetico, erro.Message, StringComparison.Ordinal);
        Assert.IsNotType<MensagemTelegramInexistenteException>(erro);
    }

    [Fact]
    public async Task TransporteReal_ReceberCallback_LeMensagemId()
    {
        const string corpo = """
            {"ok":true,"result":[{"update_id":10,"callback_query":{"id":"cb-1","from":{"id":4242,"first_name":"Rafa"},
            "message":{"message_id":77,"date":1,"chat":{"id":4242,"type":"private"}},"data":"painel:energia"}}]}
            """;
        var handler = new HandlerHttpFalso((_, _) => RespostaJson(HttpStatusCode.OK, corpo));
        var transporte = CriarTransporte(handler);

        var atualizacoes = await transporte.ReceberAtualizacoesAsync(TokenSintetico, 0, TimeSpan.FromSeconds(1));

        var atualizacao = Assert.Single(atualizacoes);
        Assert.Equal(TipoAtualizacaoTelegram.CallbackQuery, atualizacao.Tipo);
        Assert.Equal(77, atualizacao.MensagemId);
        Assert.Equal("painel:energia", atualizacao.DadosCallback);
    }

    private static ITransporteTelegram CriarTransporte(HandlerHttpFalso handler)
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.telegram.org/") };
        return new TransporteTelegramBotApi(http, possuiHttpClientProprio: true);
    }

    private static HttpResponseMessage RespostaJson(HttpStatusCode status, string corpo) =>
        new(status) { Content = new StringContent(corpo, Encoding.UTF8, "application/json") };

    private sealed class HandlerHttpFalso(Func<HttpRequestMessage, string, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<(Uri Uri, string Corpo)> Requisicoes { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var corpo = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requisicoes.Add((request.RequestUri!, corpo));
            return responder(request, corpo);
        }
    }

    private sealed class CtxPainel : IDisposable
    {
        private readonly ICofreCredenciais _cofre;
        private readonly GerenciadorVinculoTelegram _vinculo;

        public CtxPainel()
        {
            Diretorio = Path.Combine(Path.GetTempPath(), $"notebook-bot-n8-painel-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Diretorio);
            Relogio = new RelogioFalso(AgoraUtc);
            Transporte = new TransporteTelegramSimulado();
            Transporte.RegistrarBot(TokenSintetico, new IdentidadeBotTelegram(999, "notebook_bot_teste", "Notebook Bot Teste"));
            _cofre = new CofreComTokenPainel(TokenSintetico);
            _vinculo = new GerenciadorVinculoTelegram(Relogio, _cofre, new RepositorioConfiguracaoSegura(Diretorio), Transporte);
            VincularDono();

            Repositorio = new RepositorioPainelTelegram(Diretorio);
            Sinal = new SinalPainel();
            Agendador = new AgendadorFalso();
            var roteador = new RoteadorComandosTelegram(relogio: Relogio);
            Gateway = new GatewayTelegram(
                Relogio,
                _cofre,
                Transporte,
                _vinculo,
                new AvaliadorExpiracaoComandos(Relogio),
                roteador,
                repositorioPainel: Repositorio,
                sinalPainel: Sinal,
                agendadorReedicaoPainel: Agendador);
        }

        public string Diretorio { get; }
        public RelogioFalso Relogio { get; }
        public TransporteTelegramSimulado Transporte { get; }
        public RepositorioPainelTelegram Repositorio { get; }
        public SinalPainel Sinal { get; }
        public AgendadorFalso Agendador { get; }
        public GatewayTelegram Gateway { get; }
        private long _proximoUpdate = 9000;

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

        public Task<ResultadoProcessamentoAtualizacao> CallbackAsync(
            string dados,
            long? usuario = null,
            long? chat = null,
            TipoChatTelegram tipo = TipoChatTelegram.Privado,
            long? mensagemId = null,
            DateTimeOffset? enviadoEmUtc = null)
        {
            var id = ++_proximoUpdate;
            var remetente = usuario ?? Dono;
            return Gateway.ProcessarAtualizacaoAsync(new AtualizacaoTelegram(
                AtualizacaoId: id,
                Tipo: TipoAtualizacaoTelegram.CallbackQuery,
                ChatId: chat ?? remetente,
                TipoChat: tipo,
                UserId: remetente,
                Username: "rafa",
                NomeExibicao: "Rafa",
                TextoMensagem: null,
                CallbackId: $"cb-{id}",
                DadosCallback: dados,
                EnviadoEmUtc: enviadoEmUtc,
                DataMensagemOrigemUtc: null,
                MensagemId: mensagemId));
        }

        public IReadOnlyList<string> TodosOsTextos()
        {
            var textos = new List<string>();
            textos.AddRange(Transporte.ObterMensagensEnviadas().Select(m => m.TextoPtBr));
            textos.AddRange(Transporte.ObterEdicoes().Select(e => e.TextoPtBr));
            textos.AddRange(Transporte.ObterEnviosComId().Select(e => e.TextoPtBr));
            return textos;
        }

        public IReadOnlyList<string> TodosOsDadosDeBotao()
        {
            var dados = new List<string>();
            dados.AddRange(Transporte.ObterMensagensComBotoes().SelectMany(m => m.Botoes).SelectMany(l => l).Select(b => b.DadosCallback));
            dados.AddRange(Transporte.ObterEdicoes().SelectMany(e => e.Botoes).SelectMany(l => l).Select(b => b.DadosCallback));
            dados.AddRange(Transporte.ObterEnviosComId().SelectMany(e => e.Botoes).SelectMany(l => l).Select(b => b.DadosCallback));
            return dados;
        }

        private void VincularDono()
        {
            var desafio = _vinculo.GerarDesafioLocal();
            var (aceito, solicitacao, _) = _vinculo.ProcessarTentativaDesafioTelegram(
                new AtualizacaoTelegram(1, TipoAtualizacaoTelegram.Mensagem, Dono, TipoChatTelegram.Privado, Dono, "rafa", "Rafa",
                    $"/vincular {desafio.CodigoTemporario}", null, null, Relogio.AgoraUtc),
                desafio.CodigoTemporario);
            Assert.True(aceito && solicitacao is not null);
            var (vinculado, _, _) = _vinculo.ConfirmarVinculoLocalAsync(solicitacao!.SolicitacaoId, Dono).GetAwaiter().GetResult();
            Assert.True(vinculado);
        }

        public void Dispose()
        {
            if (Directory.Exists(Diretorio))
            {
                Directory.Delete(Diretorio, recursive: true);
            }
        }
    }

    /// <summary>Agendador falso: registra os atrasos pedidos e só libera a espera quando o teste dispara.</summary>
    private sealed class AgendadorFalso : IAgendadorReedicaoPainel
    {
        private readonly List<TaskCompletionSource> _esperas = [];

        public List<TimeSpan> Atrasos { get; } = [];
        public CancellationToken UltimoToken { get; private set; }

        public Task AguardarAsync(TimeSpan atraso, CancellationToken cancellationToken)
        {
            Atrasos.Add(atraso);
            UltimoToken = cancellationToken;
            var espera = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => espera.TrySetCanceled(cancellationToken));
            _esperas.Add(espera);
            return espera.Task;
        }

        public void Disparar()
        {
            foreach (var espera in _esperas)
            {
                espera.TrySetResult();
            }
        }
    }

    private sealed class CofreComTokenPainel(string? token) : ICofreCredenciais
    {
        public Task SalvarTokenAsync(string tokenBot, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string?> ObterTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(token);
        public Task<bool> PossuiTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(token is not null);
        public Task RemoverTokenAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
