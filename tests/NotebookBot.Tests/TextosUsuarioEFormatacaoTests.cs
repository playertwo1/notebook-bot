using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;
using NotebookBot.Core.Telegram;
using NotebookBot.Core.Telemetria;
using NotebookBot.Tray;
using NotebookBot.Tray.Painel;
using NotebookBot.Tray.Painel.ViewModels;
using NotebookBot.Tray.Temas;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// Verifica textos centralizados em pt-BR (sem códigos internos, CLI flags, jargão IPC ou UTC cru),
/// formatação de horários em fuso local e roteamento de feedback de Configurações pelo banner dispensável.
/// </summary>
public sealed class TextosUsuarioEFormatacaoTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 18, 18, 42, 0, TimeSpan.Zero);

    private static readonly string[] TermosProibidos =
    [
        "Regra D20",
        "regra D20",
        "Gestão D5",
        "(N4)",
        "protocolo IPC",
        "IPC local",
        "sessão v",
        "Sessão v",
        "Sessão ativa: v",
        "powercfg /a",
        "Coleta UTC",
        " UTC"
    ];

    [Fact]
    public void RegistrarDesafioGerado_FormataExpiracaoEmHorarioLocalComTomDestaque()
    {
        var relogio = new RelogioFixo(BaseUtc);
        var vm = new PainelBandejaViewModel(relogio);
        var expiraUtc = BaseUtc.AddMinutes(5);

        vm.RegistrarDesafioGerado(new DesafioVinculoGeradoIpc(
            "NB-7492-K8",
            BaseUtc,
            expiraUtc,
            EhTrocaProprietario: false));

        var horaLocalEsperada = Formatacao.Hora(expiraUtc);
        Assert.Contains(horaLocalEsperada, vm.MensagemOperacaoVinculo, StringComparison.Ordinal);
        Assert.Contains("horário local", vm.MensagemOperacaoVinculo, StringComparison.Ordinal);
        Assert.DoesNotContain("UTC", vm.MensagemOperacaoVinculo, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Tons.Destaque, vm.TomMensagemOperacaoVinculo);
    }

    [Fact]
    public void PainelBandejaViewModel_StatusConexaoEPropriedades_NaoExpoemJargaoTecnico()
    {
        var relogio = new RelogioFixo(BaseUtc);
        var vm = new PainelBandejaViewModel(relogio);

        AssertSemTermosProibidos(vm.LimiteExpiracaoTexto);
        AssertSemTermosProibidos(vm.ModoSimuladoTexto);

        foreach (var estado in Enum.GetValues<EstadoConexaoIpcBandeja>())
        {
            vm.AtualizarEstadoIpc(estado, "Descrição segura");
            AssertSemTermosProibidos(vm.TextoEstadoConexao);
        }

        vm.AtualizarStatusVinculo(new StatusVinculoIpc(
            PossuiTokenConfigurado: true,
            BotId: 100,
            BotUsername: "notebook_bot",
            PossuiProprietarioVinculado: true,
            ProprietarioUserId: 48291034,
            ProprietarioUsername: "dono",
            VersaoSessao: 3,
            PossuiDesafioAtivo: false,
            DesafioExpiraEmUtc: null,
            SolicitacaoPendente: null));

        AssertSemTermosProibidos(vm.EstadoVinculoTelegram);
        Assert.Contains("48291034", vm.EstadoVinculoTelegram, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatadorPainelTelemetria_FormataColetaEmHorarioLocalESemCodigosInternos()
    {
        var status = new StatusVinculoTelegram(
            PossuiTokenConfigurado: true,
            BotId: 1L,
            BotUsername: "notebook_bot",
            PossuiProprietarioVinculado: true,
            ProprietarioUserId: 42L,
            ProprietarioUsername: "dono",
            SessaoAtivaId: Guid.NewGuid(),
            VersaoSessao: 4,
            PossuiDesafioAtivo: false,
            DesafioExpiraEmUtc: null,
            SolicitacaoPendente: null);

        var snapshot = CriarSnapshotMinimo(BaseUtc);
        var dataHoraLocalEsperada = Formatacao.DataHora(BaseUtc);

        var resumido = FormatadorPainelTelemetria.FormatarStatusResumido(status, 2, snapshot);
        var completo = FormatadorPainelTelemetria.FormatarStatusCompleto(status, 2, snapshot);

        Assert.Contains(dataHoraLocalEsperada, resumido, StringComparison.Ordinal);
        Assert.Contains("horário local", resumido, StringComparison.Ordinal);
        AssertSemTermosProibidos(resumido);

        Assert.Contains(dataHoraLocalEsperada, completo, StringComparison.Ordinal);
        Assert.Contains("horário local", completo, StringComparison.Ordinal);
        AssertSemTermosProibidos(completo);
    }

    [Fact]
    public void TextosTelegramEPerfis_NaoExpoemCodigosInternosNemFrasesDeRoadmap()
    {
        var status = new StatusVinculoTelegram(
            PossuiTokenConfigurado: true,
            BotId: 1L,
            BotUsername: "notebook_bot",
            PossuiProprietarioVinculado: true,
            ProprietarioUserId: 42L,
            ProprietarioUsername: "dono",
            SessaoAtivaId: Guid.NewGuid(),
            VersaoSessao: 2,
            PossuiDesafioAtivo: false,
            DesafioExpiraEmUtc: null,
            SolicitacaoPendente: null);

        AssertSemTermosProibidos(ManipuladorComandosTelemetriaTelegram.MontarMenuAjuda());
        AssertSemTermosProibidos(ManipuladorComandosTelemetriaTelegram.MontarResumoStatus(status, 1));
        AssertSemTermosProibidos(TextosUsuario.ConexaoAtivaTelegram());
        AssertSemTermosProibidos(TextosUsuario.TesteConexaoOkTelegram());
        AssertSemTermosProibidos(TextosUsuario.HibernacaoIndisponivelBotaoOculto);
        AssertSemTermosProibidos(TextosUsuario.HibernacaoIndisponivelAcaoRecusada);
        AssertSemTermosProibidos(TextosUsuario.HibernacaoIndisponivelAcaoTampa);
        AssertSemTermosProibidos(TextosUsuario.HibernacaoIndisponivelIndicador);

        var contexto = new ContextoPainel(new ClientePainelMinimo(), new RelogioFixo(BaseUtc), new ConfirmadorMinimo());
        var paginaPerfis = new PaginaPerfisViewModel(contexto);
        paginaPerfis.Atualizar(CriarPainelVazio());

        var faixa = Assert.Single(paginaPerfis.Faixas);
        Assert.DoesNotContain("nesta fase", faixa.Texto, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("etapa futura", faixa.Texto, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("somente leitura", faixa.Texto, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PaginaConfiguracoes_RoteiaTemaVinculoEExecutavelParaNotificacaoStatusPainel()
    {
        var pasta = Path.Combine(Path.GetTempPath(), "nb-notif-" + Guid.NewGuid().ToString("N"));
        try
        {
            var relogio = new RelogioFixo(BaseUtc);
            var contexto = new ContextoPainel(new ClientePainelMinimo(), relogio, new ConfirmadorMinimo());
            var temas = new GerenciadorTemas(Path.Combine(pasta, "bandeja.json"));
            var vinculo = new PainelBandejaViewModel(relogio);
            using var pagina = new PaginaConfiguracoesViewModel(contexto, temas, vinculo, operacoesVinculo: null);

            // 1. Alteração de tema -> sucesso (Tons.Destaque)
            pagina.DefinirTema("Claro");
            Assert.NotNull(contexto.UltimaNotificacao);
            Assert.Equal(TomNotificacaoPainel.Sucesso, contexto.UltimaNotificacao!.Tom);
            Assert.Equal(Tons.Destaque, contexto.UltimaNotificacao.TomEstilo);
            Assert.NotNull(contexto.UltimaNotificacao.Descartar);

            // 2. Código temporário gerado -> sucesso com horário local
            vinculo.RegistrarDesafioGerado(new DesafioVinculoGeradoIpc(
                "NB-1234-AB",
                BaseUtc,
                BaseUtc.AddMinutes(5),
                EhTrocaProprietario: false));
            Assert.Equal(TomNotificacaoPainel.Sucesso, contexto.UltimaNotificacao!.Tom);
            Assert.Contains(Formatacao.Hora(BaseUtc.AddMinutes(5)), contexto.UltimaNotificacao.MensagemPtBr, StringComparison.Ordinal);

            // 3. Erro de executável (sem configurador) -> erro (Tons.Vermelho)
            var resultadoExec = pagina.ConfigurarCaminhoExecutavelLocal(AplicativoSessaoAutorizado.T3Code, @"C:\inexistente.exe");
            Assert.NotNull(resultadoExec);
            Assert.False(resultadoExec!.Sucesso);
            Assert.Equal(TomNotificacaoPainel.Erro, contexto.UltimaNotificacao!.Tom);
            Assert.Equal(Tons.Vermelho, contexto.UltimaNotificacao.TomEstilo);

            // 4. Descarte limpa a notificação
            contexto.UltimaNotificacao.Descartar!.Invoke();
            Assert.Null(contexto.UltimaNotificacao);
        }
        finally
        {
            if (Directory.Exists(pasta))
            {
                Directory.Delete(pasta, recursive: true);
            }
        }
    }

    private static void AssertSemTermosProibidos(string texto)
    {
        foreach (var termo in TermosProibidos)
        {
            Assert.DoesNotContain(termo, texto, StringComparison.Ordinal);
        }
    }

    private static SnapshotSistema CriarSnapshotMinimo(DateTimeOffset coletadoEmUtc) =>
        new(
            coletadoEmUtc,
            DesempenhoSistema.Indisponivel(),
            BateriaSistema.Indisponivel(),
            TermicoSistema.Indisponivel(),
            RedeSistema.Indisponivel(),
            SamsungSistema.Indisponivel(),
            []);

    private static PainelServicoIpc CriarPainelVazio() =>
        new(
            ContratoPainel.Versao,
            BaseUtc,
            "PC pessoal",
            EstadoIconeBandeja.Conectado,
            "Conectado",
            "Equilibrado",
            false,
            false,
            "Suspender",
            [],
            [],
            [],
            [],
            [],
            [],
            [],
            null);

    private sealed class RelogioFixo(DateTimeOffset agoraUtc) : IRelogio
    {
        public DateTimeOffset AgoraUtc => agoraUtc;
    }

    private sealed class ClientePainelMinimo : IClientePainelBandeja
    {
        public event Action? PainelInvalidado
        {
            add { }
            remove { }
        }

        public Task<PainelServicoIpc> ObterPainelAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CriarPainelVazio());

        public Task<ResultadoAcaoPainelIpc> ExecutarAcaoAsync(SolicitacaoAcaoPainelIpc solicitacao, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ResultadoAcaoPainelIpc(solicitacao.IdSolicitacao, true, "OK"));
    }

    private sealed class ConfirmadorMinimo : IConfirmadorLocal
    {
        public bool Confirmar(string titulo, string mensagem) => true;
    }
}
