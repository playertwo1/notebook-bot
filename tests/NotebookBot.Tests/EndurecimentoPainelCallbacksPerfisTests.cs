using System.Text;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;
using NotebookBot.Core.Telegram.Painel;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// Testes de endurecimento do painel Telegram, limpeza de teclados de confirmação,
/// alertas pré-desligamento em callbacks, limite de IDs de perfis e preservação do menu do painel fixado.
/// </summary>
public sealed class EndurecimentoPainelCallbacksPerfisTests
{
    private const long Dono = 4242;
    private const long BotId = 999;
    private const string TokenSintetico = "123:token-teste";
    private static readonly DateTimeOffset AgoraUtc = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("controle:desligar_sistema")]
    [InlineData("controle:reiniciar_sistema")]
    public async Task CallbackDesligarOuReiniciar_ComAgenteAtivo_IncluiAvisoContextualNaConfirmacao(string dadosCallback)
    {
        var relogio = new RelogioFalso(AgoraUtc);
        var transporte = new TransporteTelegramSimulado();
        var processos = new GerenciadorProcessosFake(
            [new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Claude, 101, "Claude", true, 8.5, 320.0, null)]);
        var gerenciadorApps = CriarGerenciadorApps(relogio, processos);
        var roteador = new RoteadorComandosTelegram(gerenciadorAplicativos: gerenciadorApps, relogio: relogio);
        var processador = CriarProcessadorCallbacks(relogio, transporte, roteador);

        var resultado = await processador.ProcessarCallbackAutorizadoAsync(
            CriarCallback(100, dadosCallback, mensagemId: 500),
            BotId,
            CriarStatusVinculado(),
            TokenSintetico,
            [],
            CancellationToken.None);

        var acao = dadosCallback[RoteadorComandosTelegram.PrefixoControleCallback.Length..];
        var avisoEsperado = await roteador.ObterAvisoContextualConfirmacaoAsync(acao, CancellationToken.None);
        Assert.False(string.IsNullOrWhiteSpace(avisoEsperado));
        Assert.Contains("ATENÇÃO: trabalhos em andamento", avisoEsperado, StringComparison.Ordinal);

        Assert.True(resultado.Autorizada);
        Assert.Contains("Confirmação necessária", resultado.RespostaEnviadaPtBr, StringComparison.Ordinal);
        Assert.Contains("Claude", resultado.RespostaEnviadaPtBr, StringComparison.Ordinal);
        Assert.Contains(avisoEsperado, resultado.RespostaEnviadaPtBr, StringComparison.Ordinal);

        var mensagemEnviada = Assert.Single(transporte.ObterMensagensComBotoes());
        Assert.Equal(resultado.RespostaEnviadaPtBr, mensagemEnviada.TextoPtBr);
        Assert.Contains(mensagemEnviada.Botoes.SelectMany(l => l), b => b.DadosCallback.StartsWith("confirmar:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConfirmacaoCallback_Confirmada_EditaMensagemRemovendoBotoes()
    {
        var relogio = new RelogioFalso(AgoraUtc);
        var transporte = new TransporteTelegramSimulado();
        var roteador = new RoteadorComandosTelegram(relogio: relogio);
        var processador = CriarProcessadorCallbacks(relogio, transporte, roteador);
        var status = CriarStatusVinculado();

        await processador.ProcessarCallbackAutorizadoAsync(
            CriarCallback(101, "controle:apagar_tela_simulada", mensagemId: 500),
            BotId, status, TokenSintetico, [], CancellationToken.None);

        var dadosConfirmar = transporte.ObterMensagensComBotoes().Last().Botoes.SelectMany(l => l)
            .Single(b => b.DadosCallback.StartsWith("confirmar:", StringComparison.Ordinal)).DadosCallback;

        const long idMensagemConfirmacao = 601;
        transporte.RegistrarMensagemExistente(Dono, idMensagemConfirmacao, "Confirmação necessária...");
        var enviosAntes = transporte.ObterMensagensEnviadas().Count;

        var resultado = await processador.ProcessarCallbackAutorizadoAsync(
            CriarCallback(102, dadosConfirmar, mensagemId: idMensagemConfirmacao),
            BotId, status, TokenSintetico, [], CancellationToken.None);

        Assert.True(resultado.Autorizada);
        Assert.False(resultado.DescartadaPorExpiracao);
        var edicao = Assert.Single(transporte.ObterEdicoes());
        Assert.Equal(idMensagemConfirmacao, edicao.MensagemId);
        Assert.Empty(edicao.Botoes);
        Assert.Contains("Controle confirmado", edicao.TextoPtBr, StringComparison.Ordinal);
        Assert.Equal(enviosAntes, transporte.ObterMensagensEnviadas().Count);
    }

    [Fact]
    public async Task ConfirmacaoCallback_Cancelada_EditaMensagemRemovendoBotoes()
    {
        var relogio = new RelogioFalso(AgoraUtc);
        var transporte = new TransporteTelegramSimulado();
        var roteador = new RoteadorComandosTelegram(relogio: relogio);
        var processador = CriarProcessadorCallbacks(relogio, transporte, roteador);
        var status = CriarStatusVinculado();

        await processador.ProcessarCallbackAutorizadoAsync(
            CriarCallback(103, "controle:apagar_tela_simulada", mensagemId: 500),
            BotId, status, TokenSintetico, [], CancellationToken.None);

        var dadosCancelar = transporte.ObterMensagensComBotoes().Last().Botoes.SelectMany(l => l)
            .Single(b => b.DadosCallback.StartsWith("cancelar:", StringComparison.Ordinal)).DadosCallback;

        const long idMensagemConfirmacao = 602;
        transporte.RegistrarMensagemExistente(Dono, idMensagemConfirmacao, "Confirmação necessária...");
        var enviosAntes = transporte.ObterMensagensEnviadas().Count;

        var resultado = await processador.ProcessarCallbackAutorizadoAsync(
            CriarCallback(104, dadosCancelar, mensagemId: idMensagemConfirmacao),
            BotId, status, TokenSintetico, [], CancellationToken.None);

        Assert.True(resultado.Autorizada);
        var edicao = Assert.Single(transporte.ObterEdicoes());
        Assert.Equal(idMensagemConfirmacao, edicao.MensagemId);
        Assert.Empty(edicao.Botoes);
        Assert.Contains("cancelada", edicao.TextoPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(enviosAntes, transporte.ObterMensagensEnviadas().Count);
    }

    [Fact]
    public async Task ConfirmacaoCallback_ExpiradaEJaUtilizada_EditamMensagemRemovendoBotoes()
    {
        var relogio = new RelogioFalso(AgoraUtc);
        var transporte = new TransporteTelegramSimulado();
        var roteador = new RoteadorComandosTelegram(relogio: relogio);
        var processador = CriarProcessadorCallbacks(relogio, transporte, roteador);
        var status = CriarStatusVinculado();

        await processador.ProcessarCallbackAutorizadoAsync(
            CriarCallback(105, "controle:apagar_tela_simulada", mensagemId: 500),
            BotId, status, TokenSintetico, [], CancellationToken.None);

        var dadosConfirmar = transporte.ObterMensagensComBotoes().Last().Botoes.SelectMany(l => l)
            .Single(b => b.DadosCallback.StartsWith("confirmar:", StringComparison.Ordinal)).DadosCallback;

        const long idMensagemConfirmacao = 603;
        transporte.RegistrarMensagemExistente(Dono, idMensagemConfirmacao, "Confirmação necessária...");

        // Expirada (> 60s).
        relogio.Avancar(TimeSpan.FromSeconds(65));
        var resExpirada = await processador.ProcessarCallbackAutorizadoAsync(
            CriarCallback(106, dadosConfirmar, mensagemId: idMensagemConfirmacao),
            BotId, status, TokenSintetico, [], CancellationToken.None);

        Assert.True(resExpirada.DescartadaPorExpiracao);
        var edicaoExpirada = Assert.Single(transporte.ObterEdicoes());
        Assert.Equal(idMensagemConfirmacao, edicaoExpirada.MensagemId);
        Assert.Empty(edicaoExpirada.Botoes);
        Assert.Contains("expirada", edicaoExpirada.TextoPtBr, StringComparison.OrdinalIgnoreCase);

        // Reuso / já utilizada.
        var resReuso = await processador.ProcessarCallbackAutorizadoAsync(
            CriarCallback(107, dadosConfirmar, mensagemId: idMensagemConfirmacao),
            BotId, status, TokenSintetico, [], CancellationToken.None);

        Assert.False(resReuso.DescartadaPorExpiracao);
        var edicoes = transporte.ObterEdicoes();
        Assert.Equal(2, edicoes.Count);
        Assert.Equal(idMensagemConfirmacao, edicoes[1].MensagemId);
        Assert.Empty(edicoes[1].Botoes);
        Assert.Contains("inválida, já utilizada", edicoes[1].TextoPtBr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConfirmacaoCallback_QuandoMensagemInexistenteOuSemId_CaiParaEnvioDeNovaMensagem()
    {
        var relogio = new RelogioFalso(AgoraUtc);
        var transporte = new TransporteTelegramSimulado();
        var roteador = new RoteadorComandosTelegram(relogio: relogio);
        var processador = CriarProcessadorCallbacks(relogio, transporte, roteador);
        var status = CriarStatusVinculado();

        // Caso 1: mensagem apagada (MensagemTelegramInexistenteException).
        await processador.ProcessarCallbackAutorizadoAsync(
            CriarCallback(108, "controle:apagar_tela_simulada", mensagemId: 500),
            BotId, status, TokenSintetico, [], CancellationToken.None);

        var dadosConfirmar1 = transporte.ObterMensagensComBotoes().Last().Botoes.SelectMany(l => l)
            .Single(b => b.DadosCallback.StartsWith("confirmar:", StringComparison.Ordinal)).DadosCallback;
        var enviosAntes1 = transporte.ObterMensagensEnviadas().Count;

        // Mensagem 777 não existe em TransporteTelegramSimulado -> lança MensagemTelegramInexistenteException.
        await processador.ProcessarCallbackAutorizadoAsync(
            CriarCallback(109, dadosConfirmar1, mensagemId: 777),
            BotId, status, TokenSintetico, [], CancellationToken.None);

        Assert.Single(transporte.ObterEdicoes());
        Assert.Equal(enviosAntes1 + 1, transporte.ObterMensagensEnviadas().Count);
        Assert.Contains("Controle confirmado", transporte.ObterMensagensEnviadas().Last().TextoPtBr, StringComparison.Ordinal);

        // Caso 2: MensagemId ausente (null) -> envia diretamente sem tentar editar.
        await processador.ProcessarCallbackAutorizadoAsync(
            CriarCallback(110, "controle:apagar_tela_simulada", mensagemId: 500),
            BotId, status, TokenSintetico, [], CancellationToken.None);

        var dadosCancelar = transporte.ObterMensagensComBotoes().Last().Botoes.SelectMany(l => l)
            .Single(b => b.DadosCallback.StartsWith("cancelar:", StringComparison.Ordinal)).DadosCallback;
        var enviosAntes2 = transporte.ObterMensagensEnviadas().Count;

        await processador.ProcessarCallbackAutorizadoAsync(
            CriarCallback(111, dadosCancelar, mensagemId: null),
            BotId, status, TokenSintetico, [], CancellationToken.None);

        Assert.Single(transporte.ObterEdicoes());
        Assert.Equal(enviosAntes2 + 1, transporte.ObterMensagensEnviadas().Count);
        Assert.Contains("cancelada", transporte.ObterMensagensEnviadas().Last().TextoPtBr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PerfisPersonalizados_RejeitamIdAcimaDe17CaracteresOuBytesUtf8_EMantemLegadoUsavelPorTexto()
    {
        var perfis = new GerenciadorPerfisEnergia(new ControleTelaFake(), new ControleEnergiaFake());

        // 17 caracteres ASCII: aceito.
        var idLimite = new string('a', GerenciadorPerfisEnergia.TamanhoMaximoIdPerfilPersonalizado);
        var perfilLimite = CriarPerfilCustom(idLimite, "Perfil Limite");
        Assert.True(perfis.CriarPerfilPersonalizado(perfilLimite).Sucesso);
        Assert.True(perfis.AtualizarPerfilPersonalizado(perfilLimite with { BrilhoPercentual = 60 }).Sucesso);

        // 18 caracteres ASCII: rejeitado na criação e atualização.
        var idLongo = new string('b', GerenciadorPerfisEnergia.TamanhoMaximoIdPerfilPersonalizado + 1);
        var resCriarLongo = perfis.CriarPerfilPersonalizado(CriarPerfilCustom(idLongo, "Longo"));
        Assert.False(resCriarLongo.Sucesso);
        Assert.Contains("17", resCriarLongo.MensagemPtBr, StringComparison.Ordinal);

        var resAtualizarLongo = perfis.AtualizarPerfilPersonalizado(CriarPerfilCustom(idLongo, "Longo"));
        Assert.False(resAtualizarLongo.Sucesso);
        Assert.Contains("17", resAtualizarLongo.MensagemPtBr, StringComparison.Ordinal);

        // Multi-byte UTF-8: 9 caracteres 'ã' = 18 bytes > 17 bytes -> rejeitado.
        var idMultiByte = new string('ã', 9);
        Assert.True(idMultiByte.Length <= 17);
        Assert.True(Encoding.UTF8.GetByteCount(idMultiByte) > 17);
        Assert.False(perfis.CriarPerfilPersonalizado(CriarPerfilCustom(idMultiByte, "Acentuado")).Sucesso);
        Assert.False(perfis.AtualizarPerfilPersonalizado(CriarPerfilCustom(idMultiByte, "Acentuado")).Sucesso);

        // Perfil legado já existente com > 17 caracteres continua legível e aplicável por texto.
        const string idLegado = "perfil_legado_muito_longo_2026";
        perfis.RegistrarPerfilLegadoParaTeste(CriarPerfilCustom(idLegado, "Legado Longo"));
        Assert.NotNull(perfis.ObterPerfil(idLegado));
        var resAplicarLegado = await perfis.AplicarPerfilAsync(idLegado);
        Assert.True(resAplicarLegado.Sucesso);
        Assert.Equal(idLegado, perfis.PerfilAtivoId);
    }

    [Fact]
    public async Task PainelPerfis_FiltraPerfisLegadosAcimaDoLimite_ENotaComandoTextoNoSubmenu()
    {
        var diretorio = CriarDiretorioTemporario();
        try
        {
            var relogio = new RelogioFalso(AgoraUtc);
            var transporte = new TransporteTelegramSimulado();
            var perfis = new GerenciadorPerfisEnergia(new ControleTelaFake(), new ControleEnergiaFake());

            // Perfil válido (17 chars ASCII) + legados inválidos (>17 chars e multi-byte > 64 bytes na confirmação).
            var idValido = "perfil_17_chars_1";
            Assert.Equal(17, idValido.Length);
            Assert.True(perfis.CriarPerfilPersonalizado(CriarPerfilCustom(idValido, "Válido 17")).Sucesso);

            const string idLegadoLongo = "perfil_legado_com_identificador_extenso";
            perfis.RegistrarPerfilLegadoParaTeste(CriarPerfilCustom(idLegadoLongo, "Legado Longo"));

            var idLegadoMultiByte = new string('é', 17); // 17 chars (passaria length <= 32), mas 34 bytes UTF-8 -> confirmação > 64 bytes
            perfis.RegistrarPerfilLegadoParaTeste(CriarPerfilCustom(idLegadoMultiByte, "Legado Acentuado"));

            var roteador = new RoteadorComandosTelegram(gerenciadorPerfis: perfis, relogio: relogio);
            var repositorio = new RepositorioPainelTelegram(diretorio);
            var painel = new PainelTelegram(transporte, relogio, roteador, repositorio);

            const long idMensagemNaoFixada = 801;
            transporte.RegistrarMensagemExistente(Dono, idMensagemNaoFixada, "Resumo");

            await painel.NavegarAsync(
                TokenSintetico,
                Dono,
                idMensagemNaoFixada,
                MenuPainelTelegram.Perfis,
                CriarStatusVinculado(),
                0,
                CancellationToken.None);

            var edicao = Assert.Single(transporte.ObterEdicoes());
            var botoesPerfil = edicao.Botoes
                .SelectMany(l => l)
                .Where(b => b.DadosCallback.StartsWith($"{RoteadorComandosTelegram.PrefixoAcaoPainel}{RoteadorComandosTelegram.PrefixoAplicarPerfil}", StringComparison.Ordinal))
                .ToList();

            Assert.Contains(botoesPerfil, b => b.DadosCallback == $"painel:acao:aplicar_perfil_{idValido}");
            Assert.DoesNotContain(botoesPerfil, b => b.DadosCallback.Contains(idLegadoLongo, StringComparison.Ordinal));
            Assert.DoesNotContain(botoesPerfil, b => b.DadosCallback.Contains(idLegadoMultiByte, StringComparison.Ordinal));

            foreach (var botao in botoesPerfil)
            {
                var acao = botao.DadosCallback[RoteadorComandosTelegram.PrefixoAcaoPainel.Length..];
                Assert.True(CatalogoComandosTelegram.EhAcaoPainelConfirmavel(acao), $"Ação rejeitada: {acao}");
                Assert.True(Encoding.UTF8.GetByteCount(botao.DadosCallback) <= 64, $"Botão excede 64 bytes: {botao.DadosCallback}");
                // Verifica também que o callback de confirmação gerado (confirmar:<16hex>:<acao>) cabe em 64 bytes UTF-8.
                var confirmacaoSimulada = $"{RoteadorComandosTelegram.PrefixoConfirmacaoCallback}0123456789abcdef:{acao}";
                Assert.True(Encoding.UTF8.GetByteCount(confirmacaoSimulada) <= 64, $"Confirmação excede 64 bytes: {confirmacaoSimulada}");
            }

            Assert.Contains("/perfis aplicar", edicao.TextoPtBr, StringComparison.Ordinal);
        }
        finally
        {
            RemoverDiretorio(diretorio);
        }
    }

    [Fact]
    public async Task NavegarMensagemStatusNaoFixada_NaoSobrescreveMenuDoPainelFixadoNemAlteraReedicacoesPorSinal()
    {
        var diretorio = CriarDiretorioTemporario();
        try
        {
            const long idPainelFixado = 901;
            const long idMensagemStatus = 902;

            // Pré-semeia o repositório com painel fixado na tela Energia.
            await File.WriteAllTextAsync(
                Path.Combine(diretorio, RepositorioPainelTelegram.NomeArquivo),
                $"{{\"VersaoEsquema\":2,\"MensagensPorChat\":{{\"{Dono}\":{idPainelFixado}}},\"MenusPorChat\":{{\"{Dono}\":\"Energia\"}}}}");

            var relogio = new RelogioFalso(AgoraUtc);
            var transporte = new TransporteTelegramSimulado();
            transporte.RegistrarMensagemExistente(Dono, idPainelFixado, "Painel Energia");
            transporte.RegistrarMensagemExistente(Dono, idMensagemStatus, "Resumo /status");

            var agendador = new AgendadorFalso();
            var roteador = new RoteadorComandosTelegram(relogio: relogio);
            var repositorio = new RepositorioPainelTelegram(diretorio);
            var painel = new PainelTelegram(transporte, relogio, roteador, repositorio, agendador: agendador);
            var status = CriarStatusVinculado();

            // Usuário toca "Detalhes" (MenuPainelTelegram.Status) na mensagem não fixada do /status.
            var relatoNav = await painel.NavegarAsync(
                TokenSintetico,
                Dono,
                idMensagemStatus,
                MenuPainelTelegram.Status,
                status,
                0,
                CancellationToken.None);

            Assert.Equal("Painel atualizado.", relatoNav);
            Assert.Equal(MenuPainelTelegram.Energia, await repositorio.ObterMenuAsync(Dono));
            var edicaoStatus = Assert.Single(transporte.ObterEdicoes());
            Assert.Equal(idMensagemStatus, edicaoStatus.MensagemId);

            // 1) ReeditarInicioPorSinalAsync deve continuar renderizando Energia no painel fixado.
            var relatoSinal1 = await painel.ReeditarInicioPorSinalAsync(TokenSintetico, Dono, status, 0, CancellationToken.None);
            Assert.Equal("Painel atualizado por evento.", relatoSinal1);

            var edicaoSinal1 = transporte.ObterEdicoes().Last();
            Assert.Equal(idPainelFixado, edicaoSinal1.MensagemId);
            Assert.Contains("Energia:", edicaoSinal1.TextoPtBr, StringComparison.Ordinal);

            // 2) Sinal dentro da janela de 30s agenda ReeditarNoFimDaJanelaAsync, que também mantém Energia.
            relogio.Avancar(TimeSpan.FromSeconds(5));
            var relatoSinal2 = await painel.ReeditarInicioPorSinalAsync(TokenSintetico, Dono, status, 0, CancellationToken.None);
            Assert.Contains("agendada", relatoSinal2, StringComparison.OrdinalIgnoreCase);

            relogio.Avancar(TimeSpan.FromSeconds(25));
            agendador.Disparar();
            await painel.AguardarReedicaoAgendadaAsync();

            var edicaoFimJanela = transporte.ObterEdicoes().Last();
            Assert.Equal(3, transporte.ObterEdicoes().Count);
            Assert.Equal(idPainelFixado, edicaoFimJanela.MensagemId);
            Assert.Contains("Energia:", edicaoFimJanela.TextoPtBr, StringComparison.Ordinal);
        }
        finally
        {
            RemoverDiretorio(diretorio);
        }
    }

    private static ProcessadorCallbacksTelegram CriarProcessadorCallbacks(
        IRelogio relogio,
        ITransporteTelegram transporte,
        RoteadorComandosTelegram roteador)
    {
        var diretorio = Path.Combine(Path.GetTempPath(), $"nb-proc-cb-{Guid.NewGuid():N}");
        var vinculo = new GerenciadorVinculoTelegram(relogio, new CofreMemoriaFake(TokenSintetico), new RepositorioConfiguracaoSegura(diretorio), transporte);
        var autorizador = new AutorizadorAtualizacoesTelegram(relogio, transporte, vinculo, new RepositorioControleUpdatesMemoriaFake(), _ => { });
        return new ProcessadorCallbacksTelegram(
            relogio,
            transporte,
            new AvaliadorExpiracaoComandos(relogio),
            roteador,
            new GerenciadorConfirmacoesCallback(relogio),
            autorizador,
            painel: null,
            emitirLogSeguro: _ => { });
    }

    private static GerenciadorAplicativosEAgentes CriarGerenciadorApps(IRelogio relogio, IGerenciadorProcessos processos)
    {
        var estado = new EstadoCatalogoAplicativos(
            Versao: 1,
            Aplicativos: [new ConfiguracaoAplicativoAutorizado(AplicativoSessaoAutorizado.Claude, @"C:\Apps\Claude.exe", Favorito: true)],
            Grupos: [],
            GrupoRestauracaoPosReinicio: null,
            Agendamentos: [],
            RestauracaoPosReinicioPendente: false,
            FechamentosVoluntariosRecentes: [],
            AtualizadoEmUtc: relogio.AgoraUtc);

        return new GerenciadorAplicativosEAgentes(
            new RepositorioAppsMemoriaFake(estado),
            processos,
            new ProvedorAgentesAtivoFake(),
            new CotasVaziasFake(),
            relogio,
            new InicioSistemaFixo(AgoraUtc.AddHours(-1)));
    }

    private static StatusVinculoTelegram CriarStatusVinculado() =>
        new(
            PossuiTokenConfigurado: true,
            BotId: BotId,
            BotUsername: "notebook_bot_teste",
            PossuiProprietarioVinculado: true,
            ProprietarioUserId: Dono,
            ProprietarioUsername: "rafa",
            SessaoAtivaId: Guid.Parse("11111111-1111-1111-1111-111111111111"),
            VersaoSessao: 1,
            PossuiDesafioAtivo: false,
            DesafioExpiraEmUtc: null,
            SolicitacaoPendente: null);

    private static AtualizacaoTelegram CriarCallback(long updateId, string dados, long? mensagemId) =>
        new(
            AtualizacaoId: updateId,
            Tipo: TipoAtualizacaoTelegram.CallbackQuery,
            ChatId: Dono,
            TipoChat: TipoChatTelegram.Privado,
            UserId: Dono,
            Username: "rafa",
            NomeExibicao: "Rafa",
            TextoMensagem: null,
            CallbackId: $"cb-{updateId}",
            DadosCallback: dados,
            EnviadoEmUtc: null,
            DataMensagemOrigemUtc: null,
            MensagemId: mensagemId);

    private static PerfilEnergia CriarPerfilCustom(string id, string nome) =>
        new(
            Id: id,
            Nome: nome,
            EhPadraoSistema: false,
            BrilhoPercentual: 45,
            PlanoEnergia: PlanoEnergiaBase.Equilibrado,
            AppsPrioritarios: [],
            InibirSuspensao: false,
            AcaoTampaTomada: null,
            AcaoTampaBateria: null,
            ApagarTelaOciosa: false,
            NivelNotificacao: NivelNotificacaoPerfil.Todas);

    private static string CriarDiretorioTemporario()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"notebook-bot-endurecimento-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void RemoverDiretorio(string diretorio)
    {
        if (Directory.Exists(diretorio))
        {
            Directory.Delete(diretorio, recursive: true);
        }
    }

    private sealed class RepositorioControleUpdatesMemoriaFake : IRepositorioControleUpdatesTelegram
    {
        private readonly Dictionary<(long BotId, long UpdateId), RegistroControleUpdateTelegram> _registros = [];

        public Task<DecisaoInicioControleUpdate> TentarIniciarControleAsync(
            long botId, long updateId, string tipoControleSeguro, DateTimeOffset agoraUtc, CancellationToken cancellationToken = default)
        {
            if (_registros.TryGetValue((botId, updateId), out var existente))
            {
                return Task.FromResult(existente.Status == StatusExecucaoControleUpdate.Concluido
                    ? DecisaoInicioControleUpdate.BloquearJaConcluido
                    : DecisaoInicioControleUpdate.BloquearResultadoIncerto);
            }

            _registros[(botId, updateId)] = new RegistroControleUpdateTelegram(botId, updateId, tipoControleSeguro, StatusExecucaoControleUpdate.EmAndamento, agoraUtc, agoraUtc);
            return Task.FromResult(DecisaoInicioControleUpdate.PermitirExecucao);
        }

        public Task MarcarControleConcluidoAsync(long botId, long updateId, DateTimeOffset agoraUtc, CancellationToken cancellationToken = default)
        {
            if (_registros.TryGetValue((botId, updateId), out var existente))
            {
                _registros[(botId, updateId)] = existente with { Status = StatusExecucaoControleUpdate.Concluido, AtualizadoEmUtc = agoraUtc };
            }

            return Task.CompletedTask;
        }

        public Task<RegistroControleUpdateTelegram?> ObterRegistroAsync(long botId, long updateId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_registros.TryGetValue((botId, updateId), out var r) ? r : null);
    }

    private sealed class CofreMemoriaFake(string? token) : ICofreCredenciais
    {
        public Task SalvarTokenAsync(string tokenBot, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string?> ObterTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(token);
        public Task<bool> PossuiTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(token is not null);
        public Task RemoverTokenAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class RepositorioAppsMemoriaFake(EstadoCatalogoAplicativos estado) : IRepositorioEstadoAplicativos
    {
        private EstadoCatalogoAplicativos _estado = estado;
        public EstadoCatalogoAplicativos CarregarOuCriarPadrao() => _estado;
        public void Salvar(EstadoCatalogoAplicativos estado) => _estado = estado;
    }

    private sealed class CotasVaziasFake : IProvedorCotasOpenUsage
    {
        public Task<ResumoCotasOpenUsage> ConsultarCotasAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ResumoCotasOpenUsage(false, null, [], "Indisponível"));
    }

    private sealed class InicioSistemaFixo(DateTimeOffset inicio) : IProvedorInicioSistema
    {
        public DateTimeOffset ObterInicioSistemaUtc() => inicio;
    }

    private sealed class ProvedorAgentesAtivoFake : IProvedorAgentes
    {
        public Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DiagnosticoAgente>>(
            [
                new DiagnosticoAgente(AplicativoSessaoAutorizado.Claude, true, EstadoTarefaAgente.EmExecucao, 320, 8, null, true, "Tarefa ativa")
            ]);

        public Task<DiagnosticoAgente> ConsultarAgenteAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DiagnosticoAgente(aplicativo, aplicativo == AplicativoSessaoAutorizado.Claude, EstadoTarefaAgente.EmExecucao, 320, 8, null, true, "Tarefa ativa"));
    }

    private sealed class GerenciadorProcessosFake(IReadOnlyList<ProcessoAutorizadoEmExecucao> emExecucao) : IGerenciadorProcessos
    {
        public Task<IReadOnlyList<ProcessoAutorizadoEmExecucao>> ListarProcessosAutorizadosAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(emExecucao);

        public Task<SnapshotProcessosSessao> ConsultarProcessosAutorizadosAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SnapshotProcessosSessao(emExecucao, [], []));

        public Task<SnapshotProcessosSessao> InspecionarProcessosAutorizadosAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SnapshotProcessosSessao(emExecucao, [], []));

        public Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoAplicativo.Ok("Aberto"));

        public Task<ResultadoOperacaoAplicativo> FecharAplicativoNormalAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoAplicativo.Ok("Fechado"));

        public Task<ResultadoOperacaoAplicativo> ReiniciarAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoAplicativo.Ok("Reiniciado"));
    }

    private sealed class ControleTelaFake : IControleTela
    {
        public Task<EstadoTela> ConsultarEstadoTelaAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new EstadoTela(false, false, null, null, null, false, null, true));
        public Task<ResultadoOperacaoEnergia> ApagarTelaSemBloquearAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Tela apagada", modoSimulado: true));
        public Task<ResultadoOperacaoEnergia> ReacenderTelaAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Tela reacendida", modoSimulado: true));
        public Task<ResultadoOperacaoEnergia> BloquearSessaoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Sessão bloqueada", modoSimulado: true));
        public Task<ResultadoOperacaoEnergia> AjustarBrilhoAsync(int percentual, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok($"Brilho {percentual}%", modoSimulado: true));
        public Task<ResultadoOperacaoEnergia> DefinirTempoDesligamentoVideoAsync(int segundosTomada, int segundosBateria, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Tempo atualizado", modoSimulado: true));
        public Task<ResultadoOperacaoEnergia> DefinirInibicaoSuspensaoAsync(bool inibir, string? motivo = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Inibição atualizada", modoSimulado: true));
    }

    private sealed class ControleEnergiaFake : IControleEnergia
    {
        public Task<EstadoEnergiaSistema> ConsultarEstadoEnergiaAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new EstadoEnergiaSistema(null, null, EstadoTampa.Aberta, null, true, false, null, true));
        public Task<ResultadoOperacaoEnergia> DefinirAcaoTampaAsync(TipoAlimentacao alimentacao, AcaoTampa acao, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Tampa atualizada", modoSimulado: true));
        public Task<ResultadoOperacaoEnergia> AplicarPlanoEnergiaAsync(PlanoEnergiaBase plano, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Plano aplicado", modoSimulado: true));
        public Task<bool> ConsultarDisponibilidadeHibernacaoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
        public Task<ResultadoOperacaoEnergia> SuspenderAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Suspenso", modoSimulado: true));
        public Task<ResultadoOperacaoEnergia> HibernarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Hibernado", modoSimulado: true));
        public Task<ResultadoOperacaoEnergia> ReiniciarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Reiniciado", modoSimulado: true));
        public Task<ResultadoOperacaoEnergia> DesligarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Desligado", modoSimulado: true));
    }

    private sealed class AgendadorFalso : IAgendadorReedicaoPainel
    {
        private readonly List<TaskCompletionSource> _esperas = [];

        public Task AguardarAsync(TimeSpan atraso, CancellationToken cancellationToken)
        {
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
}
