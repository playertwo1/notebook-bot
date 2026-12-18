using System.Text;
using System.Text.Json;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;
using NotebookBot.Core.Telegram.Painel;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// Testes dos submenus ao vivo e botões contextuais do PainelTelegram (Histórico, Tela e tampa,
/// Apps e agentes, Energia com verificação de hibernação, Agendamentos com descrição humana e aviso de truncamento).
/// </summary>
public sealed class PainelTelegramSubmenusLiveTests
{
    private const long Dono = 4242;
    private const string TokenSintetico = "123:token-teste";
    private static readonly DateTimeOffset AgoraUtc = new(2026, 12, 16, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Historico_ExibeDisponibilidadeESeisBotoesRapidos_QueEntregamSemConfirmacao()
    {
        using var ctx = new CtxLive(comHistorico: true);
        await ctx.MensagemAsync("/painel");
        var idPainel = ctx.Transporte.ObterEnviosComId()[0].MensagemId;

        await ctx.CallbackAsync("painel:historico", mensagemId: idPainel);

        var edicao = ctx.Transporte.ObterEdicoes().Last();
        Assert.Contains("Histórico local: disponível.", edicao.TextoPtBr, StringComparison.Ordinal);

        var botoes = edicao.Botoes.SelectMany(l => l).ToList();
        var botoesMidia = botoes.Where(b => b.DadosCallback.StartsWith(RoteadorComandosTelegram.PrefixoMidiaPainel, StringComparison.Ordinal)).ToList();
        Assert.Equal(6, botoesMidia.Count);
        Assert.Contains(botoesMidia, b => b.TextoPtBr == "Relatório hoje" && b.DadosCallback == "painel:midia:relatorio_hoje");
        Assert.Contains(botoesMidia, b => b.TextoPtBr == "Relatório 7d" && b.DadosCallback == "painel:midia:relatorio_7d");
        Assert.Contains(botoesMidia, b => b.TextoPtBr == "Gráfico CPU hoje" && b.DadosCallback == "painel:midia:grafico_cpu_hoje");
        Assert.Contains(botoesMidia, b => b.TextoPtBr == "Gráfico Bateria hoje" && b.DadosCallback == "painel:midia:grafico_bateria_hoje");
        Assert.Contains(botoesMidia, b => b.TextoPtBr == "Exportar PDF 7d" && b.DadosCallback == "painel:midia:exportar_pdf_7d");
        Assert.Contains(botoesMidia, b => b.TextoPtBr == "Exportar CSV 7d" && b.DadosCallback == "painel:midia:exportar_csv_7d");

        // Relatório hoje: envia texto + gráfico PNG sem pedir confirmação.
        var resRelatorioHoje = await ctx.CallbackAsync("painel:midia:relatorio_hoje", mensagemId: idPainel);
        Assert.True(resRelatorioHoje.Autorizada);
        Assert.DoesNotContain("Confirmação necessária", resRelatorioHoje.RespostaEnviadaPtBr ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains(ctx.Transporte.ObterMensagensEnviadas(), m => m.TextoPtBr.Contains("Relatório Hoje", StringComparison.Ordinal));
        Assert.NotEmpty(ctx.Transporte.ObterFotosEnviadas());

        // Gráfico CPU hoje e Gráfico Bateria hoje: enviam PNG direto sem confirmação.
        var fotosAntes = ctx.Transporte.ObterFotosEnviadas().Count;
        await ctx.CallbackAsync("painel:midia:grafico_cpu_hoje", mensagemId: idPainel);
        await ctx.CallbackAsync("painel:midia:grafico_bateria_hoje", mensagemId: idPainel);
        Assert.Equal(fotosAntes + 2, ctx.Transporte.ObterFotosEnviadas().Count);

        // Exportar CSV 7d: envia documento CSV sem confirmação.
        await ctx.CallbackAsync("painel:midia:exportar_csv_7d", mensagemId: idPainel);
        Assert.Contains(ctx.Transporte.ObterDocumentosEnviados(), d => d.NomeArquivo.EndsWith(".csv", StringComparison.Ordinal));

        // Exportar PDF 7d e Relatório 7d também passam sem confirmação pelo pipeline de histórico.
        var resRelatorio7d = await ctx.CallbackAsync("painel:midia:relatorio_7d", mensagemId: idPainel);
        Assert.True(resRelatorio7d.Autorizada);
        Assert.DoesNotContain("Confirmação necessária", resRelatorio7d.RespostaEnviadaPtBr ?? string.Empty, StringComparison.Ordinal);

        var resPdf7d = await ctx.CallbackAsync("painel:midia:exportar_pdf_7d", mensagemId: idPainel);
        Assert.True(resPdf7d.Autorizada);
        Assert.DoesNotContain("Confirmação necessária", resPdf7d.RespostaEnviadaPtBr ?? string.Empty, StringComparison.Ordinal);
        // Nenhum dos 6 atalhos gerou pedido de confirmação.
        Assert.DoesNotContain(ctx.Transporte.ObterMensagensComBotoes(), m => m.TextoPtBr.Contains("Confirmação necessária", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Tela_ExibeEstadoAoVivoDeTampaEAutonomo_EBotoesExigemConfirmacao60s()
    {
        using var ctx = new CtxLive();
        await ctx.Modos.DefinirAcaoTampaExplicitaAsync(TipoAlimentacao.Tomada, AcaoTampa.ContinuarFuncionando);
        await ctx.Modos.DefinirAcaoTampaExplicitaAsync(TipoAlimentacao.Bateria, AcaoTampa.Suspender);

        await ctx.MensagemAsync("/painel");
        var idPainel = ctx.Transporte.ObterEnviosComId()[0].MensagemId;
        await ctx.CallbackAsync("painel:tela", mensagemId: idPainel);

        var edicao = ctx.Transporte.ObterEdicoes().Last();
        Assert.Contains("Tampa na tomada: continuar funcionando", edicao.TextoPtBr, StringComparison.Ordinal);
        Assert.Contains("Tampa na bateria: suspender", edicao.TextoPtBr, StringComparison.Ordinal);
        Assert.Contains("Modo autônomo: inativo", edicao.TextoPtBr, StringComparison.Ordinal);
        Assert.Contains("Modo transporte: inativo", edicao.TextoPtBr, StringComparison.Ordinal);

        var botoes = edicao.Botoes.SelectMany(l => l).ToList();
        Assert.Contains(botoes, b => b.TextoPtBr == "Ativar autônomo" && b.DadosCallback == "painel:acao:autonomo_ativar");
        Assert.Contains(botoes, b => b.TextoPtBr == "Tomada: continuar" && b.DadosCallback == "painel:acao:tampa_tomada_continuar");
        Assert.Contains(botoes, b => b.TextoPtBr == "Tomada: suspender" && b.DadosCallback == "painel:acao:tampa_tomada_suspender");
        Assert.Contains(botoes, b => b.TextoPtBr == "Bateria: suspender" && b.DadosCallback == "painel:acao:tampa_bateria_suspender");
        Assert.Contains(botoes, b => b.TextoPtBr == "Bateria: continuar" && b.DadosCallback == "painel:acao:tampa_bateria_continuar");

        // Tocar em "Ativar autônomo" NÃO ativa direto: exige confirmação de 60 s.
        var pedido = await ctx.CallbackAsync("painel:acao:autonomo_ativar", mensagemId: idPainel);
        Assert.Contains("Confirmação necessária para 'Ativar modo autônomo'", pedido.RespostaEnviadaPtBr, StringComparison.Ordinal);
        Assert.False(ctx.Modos.ObterEstadoAtual().ModoAutonomoAtivo);

        // Confirmar ativa o modo autônomo e o submenu passa a exibir "Sair do autônomo".
        var botaoConfirmar = ctx.Transporte.ObterMensagensComBotoes().Last().Botoes.SelectMany(l => l)
            .Single(b => b.DadosCallback.StartsWith("confirmar:", StringComparison.Ordinal));
        await ctx.CallbackAsync(botaoConfirmar.DadosCallback, mensagemId: idPainel);
        Assert.True(ctx.Modos.ObterEstadoAtual().ModoAutonomoAtivo);

        await ctx.CallbackAsync("painel:tela", mensagemId: idPainel);
        var edicaoDepois = ctx.Transporte.ObterEdicoes().Last();
        Assert.Contains("Modo autônomo: ativo", edicaoDepois.TextoPtBr, StringComparison.Ordinal);
        Assert.Contains(edicaoDepois.Botoes.SelectMany(l => l), b => b.TextoPtBr == "Sair do autônomo" && b.DadosCallback == "painel:acao:autonomo_sair");
    }

    [Fact]
    public async Task Apps_RenderizaApenasUmBotaoContextualPorAppConfigurado_EOmiteNaoConfigurados()
    {
        using var ctx = new CtxLive(
            appsConfigurados: [AplicativoSessaoAutorizado.Claude, AplicativoSessaoAutorizado.Codex, AplicativoSessaoAutorizado.T3Code, AplicativoSessaoAutorizado.OpenUsage],
            appsEmExecucao: [AplicativoSessaoAutorizado.Claude, AplicativoSessaoAutorizado.Codex]);

        await ctx.MensagemAsync("/painel");
        var idPainel = ctx.Transporte.ObterEnviosComId()[0].MensagemId;
        await ctx.CallbackAsync("painel:apps", mensagemId: idPainel);

        var edicao = ctx.Transporte.ObterEdicoes().Last();
        var botoes = edicao.Botoes.SelectMany(l => l).ToList();

        // Em execução -> somente Fechar; configurado e fechado -> somente Abrir; não configurado (ex.: Lumen) -> nenhum botão.
        Assert.Contains(botoes, b => b.TextoPtBr == "Fechar Claude" && b.DadosCallback == "painel:acao:fechar_app_claude");
        Assert.DoesNotContain(botoes, b => b.TextoPtBr == "Abrir Claude");

        Assert.Contains(botoes, b => b.TextoPtBr == "Fechar Codex" && b.DadosCallback == "painel:acao:fechar_app_codex");
        Assert.DoesNotContain(botoes, b => b.TextoPtBr == "Abrir Codex");

        Assert.Contains(botoes, b => b.TextoPtBr == "Abrir T3 Code" && b.DadosCallback == "painel:acao:abrir_app_t3code");
        Assert.DoesNotContain(botoes, b => b.TextoPtBr == "Fechar T3 Code");

        Assert.Contains(botoes, b => b.TextoPtBr == "Abrir OpenUsage" && b.DadosCallback == "painel:acao:abrir_app_openusage");
        Assert.DoesNotContain(botoes, b => b.TextoPtBr == "Fechar OpenUsage");

        Assert.DoesNotContain(botoes, b => b.TextoPtBr.Contains("Lumen", StringComparison.Ordinal));

        // 4 botões contextuais + 2 de rodapé = 6 botões (sempre <= 10 mesmo com todos os 8 apps configurados).
        Assert.Equal(6, botoes.Count);
        Assert.Equal(1, ctx.Processos.ConsultasChamadas);
    }

    [Fact]
    public async Task Apps_ComTodosOsOitoConfigurados_NaoPassaDeDezBotoesNoTotal()
    {
        var todos = CatalogoAplicativosAutorizados.Todos.Select(a => a.Id).ToArray();
        using var ctx = new CtxLive(
            appsConfigurados: todos,
            appsEmExecucao: [AplicativoSessaoAutorizado.Claude, AplicativoSessaoAutorizado.Codex]);

        await ctx.MensagemAsync("/painel");
        var idPainel = ctx.Transporte.ObterEnviosComId()[0].MensagemId;
        await ctx.CallbackAsync("painel:apps", mensagemId: idPainel);

        var botoes = ctx.Transporte.ObterEdicoes().Last().Botoes.SelectMany(l => l).ToList();
        Assert.True(botoes.Count <= 10, $"Esperado <= 10 botões, obtido {botoes.Count}.");
        Assert.Equal(10, botoes.Count);
    }

    [Fact]
    public async Task Energia_OcultaHibernarEExibeNotaQuandoIndisponivel_EMostraQuandoDisponivel()
    {
        using (var ctxIndisponivel = new CtxLive(hibernacaoDisponivel: false))
        {
            await ctxIndisponivel.MensagemAsync("/painel");
            var idPainel = ctxIndisponivel.Transporte.ObterEnviosComId()[0].MensagemId;
            await ctxIndisponivel.CallbackAsync("painel:energia", mensagemId: idPainel);

            var edicao = ctxIndisponivel.Transporte.ObterEdicoes().Last();
            Assert.Contains(TextosUsuario.HibernacaoIndisponivelBotaoOculto, edicao.TextoPtBr, StringComparison.Ordinal);
            Assert.DoesNotContain("powercfg", edicao.TextoPtBr, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(edicao.Botoes.SelectMany(l => l), b => b.TextoPtBr == "Hibernar");
            Assert.Contains(edicao.Botoes.SelectMany(l => l), b => b.TextoPtBr == "Suspender");
        }

        using (var ctxDisponivel = new CtxLive(hibernacaoDisponivel: true))
        {
            await ctxDisponivel.MensagemAsync("/painel");
            var idPainel = ctxDisponivel.Transporte.ObterEnviosComId()[0].MensagemId;
            await ctxDisponivel.CallbackAsync("painel:energia", mensagemId: idPainel);

            var edicao = ctxDisponivel.Transporte.ObterEdicoes().Last();
            Assert.DoesNotContain("Hibernação indisponível", edicao.TextoPtBr, StringComparison.Ordinal);
            Assert.Contains(edicao.Botoes.SelectMany(l => l), b => b.TextoPtBr == "Hibernar" && b.DadosCallback == "controle:hibernar_sistema");
        }
    }

    [Fact]
    public async Task Agendamentos_RotulaBotoesDeCancelamentoComDescricaoHumanaEmVezDeIdCru()
    {
        using var ctx = new CtxLive();
        var proposta = ctx.Agendador.RegistrarProposta(
            Dono,
            new SolicitacaoAgendamento(
                AcaoAgendamento.Desligar,
                Aplicativo: null,
                GatilhoAgendamento.HorarioFixo,
                ExecutarEmUtc: AgoraUtc.AddHours(2),
                PoliticaAgendamento.SolicitarAutorizacao,
                PrazoHibernacao: null));
        var confirmacao = await ctx.Agendador.ConfirmarPropostaAsync(proposta.IdProposta, Dono);
        Assert.True(confirmacao.Sucesso && confirmacao.Agendamento is not null);
        var idCurto = confirmacao.Agendamento!.IdCurto;

        await ctx.MensagemAsync("/painel");
        var idPainel = ctx.Transporte.ObterEnviosComId()[0].MensagemId;
        await ctx.CallbackAsync("painel:agendamentos", mensagemId: idPainel);

        var botoes = ctx.Transporte.ObterEdicoes().Last().Botoes.SelectMany(l => l).ToList();
        var botaoCancelar = Assert.Single(botoes, b => b.DadosCallback == $"painel:acao:cancelar_agendamento_{idCurto}");
        Assert.StartsWith("Cancelar: ", botaoCancelar.TextoPtBr, StringComparison.Ordinal);
        Assert.Contains("desligar", botaoCancelar.TextoPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual($"Cancelar {idCurto}", botaoCancelar.TextoPtBr);
        Assert.True(botaoCancelar.TextoPtBr.Length <= 48, botaoCancelar.TextoPtBr);
        Assert.True(Encoding.UTF8.GetByteCount(botaoCancelar.DadosCallback) <= 64);
    }

    [Fact]
    public async Task Tela_PresetDeTampa_PassaPorConfirmacao60sEAtualizaEstadoAoVivo()
    {
        using var ctx = new CtxLive();
        await ctx.MensagemAsync("/painel");
        var idPainel = ctx.Transporte.ObterEnviosComId()[0].MensagemId;

        var pedido = await ctx.CallbackAsync("painel:acao:tampa_tomada_suspender", mensagemId: idPainel);
        Assert.Contains("Confirmação necessária para 'Tampa na tomada: suspender'", pedido.RespostaEnviadaPtBr, StringComparison.Ordinal);
        Assert.Null(ctx.Modos.ObterEstadoAtual().AcaoTampaTomadaAtual);

        var botaoConfirmar = ctx.Transporte.ObterMensagensComBotoes().Last().Botoes.SelectMany(l => l)
            .Single(b => b.DadosCallback.StartsWith("confirmar:", StringComparison.Ordinal));
        await ctx.CallbackAsync(botaoConfirmar.DadosCallback, mensagemId: idPainel);
        Assert.Equal(AcaoTampa.Suspender, ctx.Modos.ObterEstadoAtual().AcaoTampaTomadaAtual);

        await ctx.CallbackAsync("painel:tela", mensagemId: idPainel);
        Assert.Contains("Tampa na tomada: suspender", ctx.Transporte.ObterEdicoes().Last().TextoPtBr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TodosOsSubmenusAoVivo_NuncaMencionamComandoLigar()
    {
        using var ctx = new CtxLive(
            hibernacaoDisponivel: true,
            comHistorico: true,
            appsConfigurados: [AplicativoSessaoAutorizado.Claude, AplicativoSessaoAutorizado.T3Code],
            appsEmExecucao: [AplicativoSessaoAutorizado.Claude]);
        await ctx.MensagemAsync("/painel");
        var idPainel = ctx.Transporte.ObterEnviosComId()[0].MensagemId;

        foreach (var menu in Enum.GetValues<MenuPainelTelegram>().Where(m => m != MenuPainelTelegram.Abrir))
        {
            await ctx.CallbackAsync(CallbacksPainelTelegram.DadosDoMenu(menu), mensagemId: idPainel);
        }

        var comandoLigar = new System.Text.RegularExpressions.Regex(@"(?<![a-zA-Z])/?ligar(?![a-zA-Z])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        Assert.DoesNotContain(ctx.Transporte.ObterEdicoes().Select(e => e.TextoPtBr), t => comandoLigar.IsMatch(t));
        Assert.DoesNotContain(
            ctx.Transporte.ObterEdicoes().SelectMany(e => e.Botoes).SelectMany(l => l).Select(b => b.TextoPtBr),
            t => comandoLigar.IsMatch(t));
        Assert.DoesNotContain(
            ctx.Transporte.ObterEdicoes().SelectMany(e => e.Botoes).SelectMany(l => l).Select(b => b.DadosCallback),
            d => comandoLigar.IsMatch(d));
    }

    [Fact]
    public void Limitar_TextoAcimaDe4000Caracteres_IncluiAvisoVisivelDeTruncamentoEDentroDoLimite()
    {
        var curto = new string('a', 4000);
        Assert.Equal(curto, PainelTelegram.Limitar(curto));

        var longo = new string('x', 4500);
        var limitado = PainelTelegram.Limitar(longo);

        Assert.True(limitado.Length <= 4000, $"Tamanho final excedeu 4000: {limitado.Length}");
        Assert.EndsWith(PainelTelegram.AvisoTruncamentoPtBr, limitado, StringComparison.Ordinal);
        Assert.Contains("truncado", limitado, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Energia_DesligarEReiniciarPeloPainel_IncluemAvisoDeAppsEAgentesAtivos()
    {
        using var ctx = new CtxLive(
            appsConfigurados: [AplicativoSessaoAutorizado.T3Code, AplicativoSessaoAutorizado.Claude],
            appsEmExecucao: [AplicativoSessaoAutorizado.T3Code, AplicativoSessaoAutorizado.Claude],
            agentesEmExecucao: [AplicativoSessaoAutorizado.Claude]);

        await ctx.MensagemAsync("/painel");
        var idPainel = ctx.Transporte.ObterEnviosComId()[0].MensagemId;
        await ctx.CallbackAsync("painel:energia", mensagemId: idPainel);

        var pedidoDesligar = await ctx.CallbackAsync("controle:desligar_sistema", mensagemId: idPainel);
        Assert.Contains("Confirmação necessária para 'Desligar notebook", pedidoDesligar.RespostaEnviadaPtBr, StringComparison.Ordinal);
        Assert.Contains("T3 Code", pedidoDesligar.RespostaEnviadaPtBr, StringComparison.Ordinal);
        Assert.Contains("Claude", pedidoDesligar.RespostaEnviadaPtBr, StringComparison.Ordinal);

        var pedidoReiniciar = await ctx.CallbackAsync("controle:reiniciar_sistema", mensagemId: idPainel);
        Assert.Contains("Confirmação necessária para 'Reiniciar notebook", pedidoReiniciar.RespostaEnviadaPtBr, StringComparison.Ordinal);
        Assert.Contains("T3 Code", pedidoReiniciar.RespostaEnviadaPtBr, StringComparison.Ordinal);
        Assert.Contains("Claude", pedidoReiniciar.RespostaEnviadaPtBr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Confirmacao_ConfirmarCancelarExpirarOuInvalida_EditaEmLugarELimpaTeclado()
    {
        using var ctx = new CtxLive();

        // 1. Cancelar edita em lugar e limpa botões.
        await ctx.CallbackAsync("painel:acao:autonomo_ativar");
        var botaoCancelar = ctx.Transporte.ObterMensagensComBotoes().Last().Botoes.SelectMany(l => l)
            .Single(b => b.DadosCallback.StartsWith("cancelar:", StringComparison.Ordinal));
        const long msgCancel = 2001;
        ctx.Transporte.RegistrarMensagemExistente(Dono, msgCancel);

        var resCancel = await ctx.CallbackAsync(botaoCancelar.DadosCallback, mensagemId: msgCancel);
        Assert.Contains("Solicitação de controle cancelada.", resCancel.RespostaEnviadaPtBr, StringComparison.Ordinal);
        var edicaoCancel = ctx.Transporte.ObterEdicoes().Last();
        Assert.Equal(msgCancel, edicaoCancel.MensagemId);
        Assert.Empty(edicaoCancel.Botoes);

        // 2. Confirmar ação sem contagem edita em lugar e limpa botões.
        await ctx.CallbackAsync("painel:acao:autonomo_ativar");
        var botaoConfirmar = ctx.Transporte.ObterMensagensComBotoes().Last().Botoes.SelectMany(l => l)
            .Single(b => b.DadosCallback.StartsWith("confirmar:", StringComparison.Ordinal));
        const long msgConfirm = 2002;
        ctx.Transporte.RegistrarMensagemExistente(Dono, msgConfirm);

        await ctx.CallbackAsync(botaoConfirmar.DadosCallback, mensagemId: msgConfirm);
        var edicaoConfirm = ctx.Transporte.ObterEdicoes().Last();
        Assert.Equal(msgConfirm, edicaoConfirm.MensagemId);
        Assert.Empty(edicaoConfirm.Botoes);

        // 3. Reuso inválido edita em lugar e limpa botões.
        const long msgInvalida = 2003;
        ctx.Transporte.RegistrarMensagemExistente(Dono, msgInvalida);
        var resInvalida = await ctx.CallbackAsync(botaoConfirmar.DadosCallback, mensagemId: msgInvalida);
        Assert.Contains("Confirmação inválida, já utilizada", resInvalida.RespostaEnviadaPtBr, StringComparison.Ordinal);
        var edicaoInvalida = ctx.Transporte.ObterEdicoes().Last();
        Assert.Equal(msgInvalida, edicaoInvalida.MensagemId);
        Assert.Empty(edicaoInvalida.Botoes);

        // 4. Expirada (> 60s) edita em lugar e limpa botões.
        await ctx.CallbackAsync("painel:acao:autonomo_sair");
        var botaoExpirado = ctx.Transporte.ObterMensagensComBotoes().Last().Botoes.SelectMany(l => l)
            .Single(b => b.DadosCallback.StartsWith("confirmar:", StringComparison.Ordinal));
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(65));
        const long msgExpirada = 2004;
        ctx.Transporte.RegistrarMensagemExistente(Dono, msgExpirada);

        var resExpirada = await ctx.CallbackAsync(botaoExpirado.DadosCallback, mensagemId: msgExpirada);
        Assert.True(resExpirada.DescartadaPorExpiracao);
        var edicaoExpirada = ctx.Transporte.ObterEdicoes().Last();
        Assert.Equal(msgExpirada, edicaoExpirada.MensagemId);
        Assert.Empty(edicaoExpirada.Botoes);

        // 5. Fallback para EnviarMensagemAsync quando a mensagem foi apagada no chat.
        await ctx.CallbackAsync("painel:acao:autonomo_sair");
        var botaoFallback = ctx.Transporte.ObterMensagensComBotoes().Last().Botoes.SelectMany(l => l)
            .Single(b => b.DadosCallback.StartsWith("cancelar:", StringComparison.Ordinal));
        const long msgApagada = 2099; // Não registrada em _mensagensExistentes -> lança MensagemTelegramInexistenteException.
        var enviadasAntes = ctx.Transporte.ObterMensagensEnviadas().Count;

        await ctx.CallbackAsync(botaoFallback.DadosCallback, mensagemId: msgApagada);
        Assert.Equal(enviadasAntes + 1, ctx.Transporte.ObterMensagensEnviadas().Count);
        Assert.Contains("Solicitação de controle cancelada.", ctx.Transporte.ObterMensagensEnviadas().Last().TextoPtBr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ContagemEnergia_ConfirmarMostraBotaoCancelar_EnergiaExibeStatus_ECancelamentoFuncionaDeAmbosOsLocais()
    {
        using var ctx = new CtxLive(manterContagemAtiva: true);
        await ctx.MensagemAsync("/painel");
        var idPainel = ctx.Transporte.ObterEnviosComId()[0].MensagemId;
        await ctx.CallbackAsync("painel:energia", mensagemId: idPainel);

        // 1. Confirmar Desligar transforma a mensagem de confirmação em status de contagem com botão "Cancelar contagem".
        await ctx.CallbackAsync("controle:desligar_sistema", mensagemId: idPainel);
        var botaoConfirmar = ctx.Transporte.ObterMensagensComBotoes().Last().Botoes.SelectMany(l => l)
            .Single(b => b.DadosCallback.StartsWith("confirmar:", StringComparison.Ordinal));
        const long msgConfirmacao = 3001;
        ctx.Transporte.RegistrarMensagemExistente(Dono, msgConfirmacao);

        await ctx.CallbackAsync(botaoConfirmar.DadosCallback, mensagemId: msgConfirmacao);
        var edicaoContagem = ctx.Transporte.ObterEdicoes().Last();
        Assert.Equal(msgConfirmacao, edicaoContagem.MensagemId);
        Assert.Contains("Desligamento agendado em 30s", edicaoContagem.TextoPtBr, StringComparison.Ordinal);
        var botaoCancelarCard = Assert.Single(edicaoContagem.Botoes.SelectMany(l => l));
        Assert.Contains("Cancelar contagem", botaoCancelarCard.TextoPtBr, StringComparison.Ordinal);
        Assert.Equal(RoteadorComandosTelegram.CallbackCancelarContagem, botaoCancelarCard.DadosCallback);

        // 2. Submenu Energia exibe contagem ativa (ação + segundos restantes) e botão "Cancelar contagem" na primeira linha.
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(6));
        await ctx.CallbackAsync("painel:energia", mensagemId: idPainel);
        var edicaoEnergia = ctx.Transporte.ObterEdicoes().Last();
        Assert.Equal(idPainel, edicaoEnergia.MensagemId);
        Assert.Contains("Contagem ativa: Desligar em 24s.", edicaoEnergia.TextoPtBr, StringComparison.Ordinal);
        var primeiraLinha = edicaoEnergia.Botoes[0];
        var botaoCancelarPainel = Assert.Single(primeiraLinha);
        Assert.Contains("Cancelar contagem", botaoCancelarPainel.TextoPtBr, StringComparison.Ordinal);
        Assert.Equal(RoteadorComandosTelegram.CallbackCancelarContagemPainel, botaoCancelarPainel.DadosCallback);

        // 3. Tocar em "Cancelar contagem" no cartão de contagem cancela sem segunda confirmação e limpa o botão em lugar.
        var resCancelarCard = await ctx.CallbackAsync(botaoCancelarCard.DadosCallback, mensagemId: msgConfirmacao);
        Assert.True(resCancelarCard.Autorizada);
        Assert.Contains("cancelada com segurança", resCancelarCard.RespostaEnviadaPtBr, StringComparison.Ordinal);
        Assert.True(ctx.Acoes.ObterContagemPendente()?.Cancelado);
        var edicaoCardCancelado = ctx.Transporte.ObterEdicoes().Last();
        Assert.Equal(msgConfirmacao, edicaoCardCancelado.MensagemId);
        Assert.Empty(edicaoCardCancelado.Botoes);

        // 4. Iniciar nova contagem (Reiniciar) e cancelar pelo botão no submenu Energia: atualiza o submenu e remove o botão.
        await ctx.CallbackAsync("controle:reiniciar_sistema", mensagemId: idPainel);
        var botaoConfirmarReinicio = ctx.Transporte.ObterMensagensComBotoes().Last().Botoes.SelectMany(l => l)
            .Single(b => b.DadosCallback.StartsWith("confirmar:", StringComparison.Ordinal));
        const long msgConfirmacao2 = 3002;
        ctx.Transporte.RegistrarMensagemExistente(Dono, msgConfirmacao2);
        await ctx.CallbackAsync(botaoConfirmarReinicio.DadosCallback, mensagemId: msgConfirmacao2);
        Assert.False(ctx.Acoes.ObterContagemPendente()?.Cancelado);

        var resCancelarPainel = await ctx.CallbackAsync(RoteadorComandosTelegram.CallbackCancelarContagemPainel, mensagemId: idPainel);
        Assert.True(resCancelarPainel.Autorizada);
        Assert.Contains("cancelada com segurança", resCancelarPainel.RespostaEnviadaPtBr, StringComparison.Ordinal);
        Assert.True(ctx.Acoes.ObterContagemPendente()?.Cancelado);
        var edicaoEnergiaDepois = ctx.Transporte.ObterEdicoes().Last();
        Assert.Equal(idPainel, edicaoEnergiaDepois.MensagemId);
        Assert.DoesNotContain("Contagem ativa:", edicaoEnergiaDepois.TextoPtBr, StringComparison.Ordinal);
        Assert.DoesNotContain(edicaoEnergiaDepois.Botoes.SelectMany(l => l), b => b.TextoPtBr.Contains("Cancelar contagem", StringComparison.Ordinal));
    }

    private sealed class CtxLive : IDisposable
    {
        private readonly ICofreCredenciais _cofre;
        private readonly GerenciadorVinculoTelegram _vinculo;

        public CtxLive(
            bool hibernacaoDisponivel = false,
            bool comHistorico = false,
            IReadOnlyList<AplicativoSessaoAutorizado>? appsConfigurados = null,
            IReadOnlyList<AplicativoSessaoAutorizado>? appsEmExecucao = null,
            IReadOnlyList<AplicativoSessaoAutorizado>? agentesEmExecucao = null,
            bool manterContagemAtiva = false)
        {
            Diretorio = Path.Combine(Path.GetTempPath(), $"notebook-bot-live-painel-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Diretorio);
            Relogio = new RelogioFalso(AgoraUtc);
            Transporte = new TransporteTelegramSimulado();
            Transporte.RegistrarBot(TokenSintetico, new IdentidadeBotTelegram(999, "notebook_bot_teste", "Notebook Bot Teste"));
            _cofre = new CofreEmMemoria(TokenSintetico);

            // Pré-grava vínculo do proprietário em JSON para rodar igualmente no Linux e no Windows sem ACL NTFS.
            var configVinculo = new ConfiguracaoSegurancaPersistida
            {
                ProprietarioTelegramUserId = Dono,
                ProprietarioTelegramUsername = "rafa",
                ProprietarioVinculadoEmUtc = AgoraUtc,
                BotId = 999,
                BotUsername = "notebook_bot_teste",
                SessaoAtivaId = Guid.NewGuid(),
                VersaoSessao = 1
            };
            File.WriteAllText(
                Path.Combine(Diretorio, "configuracao-seguranca.json"),
                JsonSerializer.Serialize(configVinculo, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

            _vinculo = new GerenciadorVinculoTelegram(Relogio, _cofre, new RepositorioConfiguracaoSegura(Diretorio), Transporte);

            Energia = new ControleEnergiaFalso(hibernacaoDisponivel);
            Tela = new ControleTelaFalso();
            Modos = new GerenciadorModosEnergia(Energia, Tela, Relogio);
            Func<TimeSpan, CancellationToken, Task> aguardarContagem = manterContagemAtiva
                ? (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct)
                : (_, _) => Task.CompletedTask;
            Acoes = new GerenciadorAcoesEnergia(Energia, Relogio, aguardarAsync: aguardarContagem);

            var repoApps = new RepositorioAppsEmMemoria(Relogio, appsConfigurados ?? []);
            Processos = new GerenciadorProcessosFalso(appsEmExecucao ?? []);
            Apps = new GerenciadorAplicativosEAgentes(repoApps, Processos, new ProvedorAgentesFalso(agentesEmExecucao ?? []), new ProvedorCotasFalso(), Relogio);

            Agendador = new GerenciadorAgendamentosProtegidos(
                new RepositorioAgendamentosEmMemoria(Relogio),
                Relogio,
                new DetectorAtividadeIndisponivel(Relogio),
                Acoes,
                Energia,
                Apps,
                fusoLocal: TimeZoneInfo.Utc);

            IAnaliticoHistorico? analitico = comHistorico ? new AnaliticoComDadosFalso(Relogio) : null;

            var roteador = new RoteadorComandosTelegram(
                controleTela: Tela,
                gerenciadorModos: Modos,
                gerenciadorAcoes: Acoes,
                gerenciadorAplicativos: Apps,
                gerenciadorAgendamentos: Agendador,
                analiticoHistorico: analitico,
                relogio: Relogio);

            RepositorioPainel = new RepositorioPainelTelegram(Diretorio);
            Gateway = new GatewayTelegram(
                Relogio,
                _cofre,
                Transporte,
                _vinculo,
                new AvaliadorExpiracaoComandos(Relogio),
                roteador,
                repositorioPainel: RepositorioPainel);
        }

        public string Diretorio { get; }
        public RelogioFalso Relogio { get; }
        public TransporteTelegramSimulado Transporte { get; }
        public ControleEnergiaFalso Energia { get; }
        public ControleTelaFalso Tela { get; }
        public GerenciadorModosEnergia Modos { get; }
        public GerenciadorAcoesEnergia Acoes { get; }
        public GerenciadorProcessosFalso Processos { get; }
        public GerenciadorAplicativosEAgentes Apps { get; }
        public GerenciadorAgendamentosProtegidos Agendador { get; }
        public RepositorioPainelTelegram RepositorioPainel { get; }
        public GatewayTelegram Gateway { get; }
        private long _proximoUpdate = 10000;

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

        public Task<ResultadoProcessamentoAtualizacao> CallbackAsync(string dados, long? mensagemId = null)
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
                EnviadoEmUtc: null,
                DataMensagemOrigemUtc: null,
                MensagemId: mensagemId));
        }

        public void Dispose()
        {
            Modos.Dispose();
            Acoes.Dispose();
            if (Directory.Exists(Diretorio))
            {
                Directory.Delete(Diretorio, recursive: true);
            }
        }
    }

    private sealed class CofreEmMemoria(string token) : ICofreCredenciais
    {
        public Task SalvarTokenAsync(string tokenBot, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string?> ObterTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(token);
        public Task<bool> PossuiTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task RemoverTokenAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ControleEnergiaFalso(bool hibernacaoDisponivel) : IControleEnergia
    {
        public AcaoTampa? TampaTomada { get; private set; }
        public AcaoTampa? TampaBateria { get; private set; }

        public Task<EstadoEnergiaSistema> ConsultarEstadoEnergiaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new EstadoEnergiaSistema(
                AcaoTampaTomada: TampaTomada,
                AcaoTampaBateria: TampaBateria,
                EstadoTampa: EstadoTampa.Aberta,
                PlanoEnergiaAtivo: PlanoEnergiaBase.Equilibrado,
                HibernacaoDisponivel: hibernacaoDisponivel,
                NaTomada: true,
                NivelBateriaPercentual: 85,
                ModoSimulado: true));

        public Task<bool> ConsultarDisponibilidadeHibernacaoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(hibernacaoDisponivel);

        public Task<ResultadoOperacaoEnergia> DefinirAcaoTampaAsync(TipoAlimentacao alimentacao, AcaoTampa acao, CancellationToken cancellationToken = default)
        {
            if (alimentacao == TipoAlimentacao.Tomada) TampaTomada = acao;
            else TampaBateria = acao;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Ação da tampa ajustada.", modoSimulado: true));
        }

        public Task<ResultadoOperacaoEnergia> AplicarPlanoEnergiaAsync(PlanoEnergiaBase plano, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Plano aplicado.", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> SuspenderAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Suspensão executada.", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> HibernarAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Hibernação executada.", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> ReiniciarAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Reinício executado.", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> DesligarAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Desligamento executado.", modoSimulado: true));
    }

    private sealed class ControleTelaFalso : IControleTela
    {
        public Task<EstadoTela> ConsultarEstadoTelaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new EstadoTela(false, false, 70, 300, 120, false, null, true));
        public Task<ResultadoOperacaoEnergia> ApagarTelaSemBloquearAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Tela apagada.", modoSimulado: true));
        public Task<ResultadoOperacaoEnergia> ReacenderTelaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Tela reacendida.", modoSimulado: true));
        public Task<ResultadoOperacaoEnergia> BloquearSessaoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Sessão bloqueada.", modoSimulado: true));
        public Task<ResultadoOperacaoEnergia> AjustarBrilhoAsync(int percentual, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Brilho ajustado.", modoSimulado: true));
        public Task<ResultadoOperacaoEnergia> DefinirTempoDesligamentoVideoAsync(int segundosTomada, int segundosBateria, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Tempo ajustado.", modoSimulado: true));
        public Task<ResultadoOperacaoEnergia> DefinirInibicaoSuspensaoAsync(bool inibir, string? motivo = null, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Inibição atualizada.", modoSimulado: true));
    }

    private sealed class RepositorioAppsEmMemoria : IRepositorioEstadoAplicativos
    {
        private EstadoCatalogoAplicativos _estado;

        public RepositorioAppsEmMemoria(IRelogio relogio, IReadOnlyList<AplicativoSessaoAutorizado> configurados)
        {
            var set = configurados.ToHashSet();
            var apps = CatalogoAplicativosAutorizados.Todos
                .Select(d => new ConfiguracaoAplicativoAutorizado(
                    d.Id,
                    CaminhoExecutavelLocal: set.Contains(d.Id) ? $@"C:\Apps\{d.Slug}.exe" : null,
                    Favorito: d.Id is AplicativoSessaoAutorizado.T3Code or AplicativoSessaoAutorizado.OpenUsage))
                .ToArray();
            _estado = new EstadoCatalogoAplicativos(1, apps, [], null, [], false, [], relogio.AgoraUtc);
        }

        public EstadoCatalogoAplicativos CarregarOuCriarPadrao() => _estado;
        public void Salvar(EstadoCatalogoAplicativos estado) => _estado = estado;
    }

    private sealed class GerenciadorProcessosFalso(IReadOnlyList<AplicativoSessaoAutorizado> emExecucao) : IGerenciadorProcessos
    {
        public int ConsultasChamadas { get; private set; }

        public Task<IReadOnlyList<ProcessoAutorizadoEmExecucao>> ListarProcessosAutorizadosAsync(CancellationToken cancellationToken = default)
        {
            ConsultasChamadas++;
            IReadOnlyList<ProcessoAutorizadoEmExecucao> lista = emExecucao
                .Select((app, i) => new ProcessoAutorizadoEmExecucao(app, 1000 + i, app.ToString(), true, 4.5, 256.0, null))
                .ToArray();
            return Task.FromResult(lista);
        }

        public Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok($"Aplicativo {aplicativo} aberto."));

        public Task<ResultadoOperacaoAplicativo> FecharAplicativoNormalAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok($"Aplicativo {aplicativo} fechado."));

        public Task<ResultadoOperacaoAplicativo> ReiniciarAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok($"Aplicativo {aplicativo} reiniciado."));
    }

    private sealed class ProvedorAgentesFalso(IReadOnlyList<AplicativoSessaoAutorizado>? emExecucao = null) : IProvedorAgentes
    {
        private readonly IReadOnlyList<AplicativoSessaoAutorizado> _emExecucao = emExecucao ?? [];

        public Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(CancellationToken cancellationToken = default)
        {
            IReadOnlyList<DiagnosticoAgente> lista = _emExecucao
                .Select(app => new DiagnosticoAgente(app, true, EstadoTarefaAgente.EmExecucao, 1, 0, 0, true, "Em execução"))
                .ToArray();
            return Task.FromResult(lista);
        }

        public Task<DiagnosticoAgente> ConsultarAgenteAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
        {
            var ativo = _emExecucao.Contains(aplicativo);
            return Task.FromResult(new DiagnosticoAgente(
                aplicativo,
                ativo,
                ativo ? EstadoTarefaAgente.EmExecucao : EstadoTarefaAgente.Desconhecido,
                ativo ? 1 : null,
                ativo ? 0 : null,
                ativo ? 0 : null,
                ativo,
                ativo ? "Em execução" : "Indisponível"));
        }
    }

    private sealed class ProvedorCotasFalso : IProvedorCotasOpenUsage
    {
        public Task<ResumoCotasOpenUsage> ConsultarCotasAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ResumoCotasOpenUsage(false, null, [], "Indisponível"));
    }

    private sealed class RepositorioAgendamentosEmMemoria(IRelogio relogio) : IRepositorioAgendamentosProtegidos
    {
        private EstadoAgendamentosProtegidos _estado = new(1, [], relogio.AgoraUtc, []);
        public EstadoAgendamentosProtegidos CarregarOuCriarPadrao() => _estado;
        public void Salvar(EstadoAgendamentosProtegidos estado) => _estado = estado;
    }

    private sealed class AnaliticoComDadosFalso(IRelogio relogio) : IAnaliticoHistorico
    {
        public Task<RelatorioPeriodo> GerarRelatorioAsync(PeriodoRelatorio periodo, CancellationToken cancellationToken = default)
        {
            var t0 = relogio.AgoraUtc.AddHours(-2);
            var t1 = relogio.AgoraUtc.AddHours(-1);
            var t2 = relogio.AgoraUtc;
            var titulo = periodo switch
            {
                PeriodoRelatorio.Hoje => "Relatório Hoje",
                PeriodoRelatorio.Ultimos7Dias => "Relatório 7d",
                _ => "Relatório"
            };
            var series = new[]
            {
                new SerieHistorico(
                    MetricaHistorico.CpuPercentual,
                    "CPU",
                    "%",
                    [new(t0, 22, OrigemValor.Medido), new(t1, 35, OrigemValor.Medido), new(t2, 28, OrigemValor.Medido)]),
                new SerieHistorico(
                    MetricaHistorico.BateriaPercentual,
                    "Bateria",
                    "%",
                    [new(t0, 90, OrigemValor.Medido), new(t1, 86, OrigemValor.Medido), new(t2, 82, OrigemValor.Medido)])
            };
            var indicadores = new[]
            {
                new IndicadorHistorico("cpu_media", "CPU média", 28.3, "%", OrigemValor.Medido, null)
            };
            return Task.FromResult(new RelatorioPeriodo(periodo, t0, t2, titulo, indicadores, series, []));
        }

        public async Task<SeriePeriodo> ObterSeriePeriodoAsync(
            PeriodoRelatorio periodo,
            MetricaHistorico metrica,
            CancellationToken cancellationToken = default)
        {
            var relatorio = await GerarRelatorioAsync(periodo, cancellationToken).ConfigureAwait(false);
            var serie = relatorio.Series.FirstOrDefault(s => s.Metrica == metrica)
                ?? new SerieHistorico(metrica, CatalogoHistorico.NomePtBr(metrica), CatalogoHistorico.Unidade(metrica), []);
            return new SeriePeriodo(periodo, relatorio.InicioUtc, relatorio.FimUtc, relatorio.TituloPtBr, serie);
        }

        public Task<ResumoEnergiaHoje> ObterResumoEnergiaHojeAsync(CancellationToken cancellationToken = default)
        {
            var t0 = relogio.AgoraUtc.AddHours(-2);
            var t2 = relogio.AgoraUtc;
            return Task.FromResult(new ResumoEnergiaHoje(
                t0,
                t2,
                new IndicadorHistorico("consumo_kwh", "Consumo da bateria no período", null, "kWh", OrigemValor.Indisponivel, null),
                new IndicadorHistorico("custo_reais", "Custo estimado", null, "R$", OrigemValor.Indisponivel, null)));
        }
    }
}
