using System.IO;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;
using NotebookBot.Core.Telegram;
using NotebookBot.Tray;
using NotebookBot.Tray.Painel;
using NotebookBot.Tray.Painel.ViewModels;
using NotebookBot.Tray.Temas;
using Xunit;

namespace NotebookBot.Tests;

public sealed class ConfiguracoesOfflineEFeedbackTests
{
    private static readonly DateTimeOffset InicioUtc = new(2026, 12, 16, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ConfiguracoesOffline_SemSnapshot_PermaneceVisivelSemEsmaecerEComBannerDeReconexao()
    {
        var pasta = Path.Combine(Path.GetTempPath(), "nb-offline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pasta);
        var executavel = Path.Combine(pasta, "t3code.exe");
        await File.WriteAllBytesAsync(executavel, [0x4D, 0x5A]);

        try
        {
            var relogio = new RelogioFalso(InicioUtc);
            var repositorioApps = new RepositorioAppsMemoria(relogio.AgoraUtc);
            var configurador = new ConfiguradorCaminhosExecutaveisLocais(repositorioApps, relogio);
            var vinculo = new PainelBandejaViewModel(relogio, configurador);
            var cliente = new ClientePainelFalso(_ => throw new IOException("Serviço parado"));
            var contexto = new ContextoPainel(cliente, relogio, new ConfirmadorFalso());
            var temas = new GerenciadorTemas(Path.Combine(pasta, "bandeja.json"));
            using var janela = new JanelaPrincipalViewModel(contexto, new TemporizadorFalso(), temas, vinculo, null);

            await janela.AtualizarAsync();

            Assert.True(janela.SemContato);
            Assert.False(janela.PaginaSelecionada.FuncionaSemContato);
            Assert.True(janela.SemPainelNenhum);
            Assert.False(janela.MostrarBannerSemContato);
            Assert.True(janela.EsmaecerPaginaAtual);

            janela.SelecionarPagina("configuracoes");

            Assert.True(janela.PaginaSelecionada.FuncionaSemContato);
            Assert.False(janela.SemPainelNenhum);
            Assert.True(janela.MostrarBannerSemContato);
            Assert.False(janela.EsmaecerPaginaAtual);
            Assert.Equal(janela.TextoSemPainel, janela.TextoSemContato);

            var configuracoes = Assert.IsType<PaginaConfiguracoesViewModel>(janela.PaginaSelecionada);
            configuracoes.DefinirTema("Claro");
            configuracoes.DefinirDestaque("Azul");
            Assert.Equal("Claro", configuracoes.TemaAtual);
            Assert.Equal("Azul", configuracoes.DestaqueAtual);

            var resultadoExe = vinculo.ConfigurarCaminhoExecutavelLocal(AplicativoSessaoAutorizado.T3Code, executavel);
            Assert.True(resultadoExe.Sucesso);
            Assert.Equal(executavel, vinculo.CaminhoExecutavelConfigurado);

            janela.SelecionarPagina("energia");
            Assert.False(janela.PaginaSelecionada.FuncionaSemContato);
            Assert.True(janela.SemPainelNenhum);
            Assert.False(janela.MostrarBannerSemContato);
            Assert.True(janela.EsmaecerPaginaAtual);
        }
        finally
        {
            if (Directory.Exists(pasta))
            {
                Directory.Delete(pasta, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ConfiguracoesOffline_ComSnapshotAnterior_NaoEsmaeceConfiguracoesMasEsmaeceOutrasPaginas()
    {
        var pasta = Path.Combine(Path.GetTempPath(), "nb-offline-prev-" + Guid.NewGuid().ToString("N"));
        try
        {
            var relogio = new RelogioFalso(InicioUtc);
            var falhar = false;
            var cliente = new ClientePainelFalso(_ => falhar
                ? throw new IOException("Serviço desconectado")
                : Task.FromResult(CriarPainel()));
            var contexto = new ContextoPainel(cliente, relogio, new ConfirmadorFalso());
            var temas = new GerenciadorTemas(Path.Combine(pasta, "bandeja.json"));
            using var janela = new JanelaPrincipalViewModel(contexto, new TemporizadorFalso(), temas, null, null);

            await janela.AtualizarAsync();
            Assert.False(janela.SemContato);

            falhar = true;
            await janela.AtualizarAsync();

            Assert.True(janela.SemContato);
            Assert.True(janela.PossuiPainelAnterior);
            Assert.False(janela.SemPainelNenhum);
            Assert.True(janela.MostrarBannerSemContato);
            Assert.True(janela.EsmaecerPaginaAtual);

            janela.SelecionarPagina("configuracoes");

            Assert.False(janela.SemPainelNenhum);
            Assert.True(janela.MostrarBannerSemContato);
            Assert.False(janela.EsmaecerPaginaAtual);
        }
        finally
        {
            if (Directory.Exists(pasta))
            {
                Directory.Delete(pasta, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("io")]
    [InlineData("timeout")]
    [InlineData("invalid")]
    public async Task OperacoesVinculoIpc_ComFalhas_AtualizamMensagemOperacaoVinculoSemLancar(string tipoFalha)
    {
        var pasta = Path.Combine(Path.GetTempPath(), "nb-ipc-err-" + Guid.NewGuid().ToString("N"));
        try
        {
            var relogio = new RelogioFalso(InicioUtc);
            var vinculo = new PainelBandejaViewModel(relogio);
            vinculo.AtualizarStatusVinculo(new StatusVinculoIpc(
                PossuiTokenConfigurado: true,
                BotId: 123,
                BotUsername: "notebook_bot",
                PossuiProprietarioVinculado: false,
                ProprietarioUserId: null,
                ProprietarioUsername: null,
                VersaoSessao: 1,
                PossuiDesafioAtivo: true,
                DesafioExpiraEmUtc: InicioUtc.AddMinutes(5),
                SolicitacaoPendente: new SolicitacaoVinculoPendente(
                    Guid.NewGuid(),
                    42,
                    "dono",
                    "Dono",
                    InicioUtc,
                    InicioUtc.AddMinutes(5),
                    false)));

            var operacoes = new OperacoesVinculoFalsas(() => tipoFalha switch
            {
                "cancel" => new OperationCanceledException("Operação cancelada."),
                "io" => new IOException("Pipe desconectado."),
                "timeout" => new TimeoutException("Tempo esgotado."),
                _ => new InvalidOperationException("Estado inválido no serviço.")
            });

            var contexto = new ContextoPainel(new ClientePainelFalso(), relogio, new ConfirmadorFalso());
            var temas = new GerenciadorTemas(Path.Combine(pasta, "bandeja.json"));
            var pagina = new PaginaConfiguracoesViewModel(contexto, temas, vinculo, operacoes);

            await pagina.GerarDesafioVinculoAsync();
            Assert.False(string.IsNullOrWhiteSpace(vinculo.MensagemOperacaoVinculo));
            Assert.Equal("Vermelho", vinculo.TomMensagemOperacaoVinculo);

            await pagina.ConfirmarVinculoAsync();
            Assert.False(string.IsNullOrWhiteSpace(vinculo.MensagemOperacaoVinculo));
            Assert.Equal("Vermelho", vinculo.TomMensagemOperacaoVinculo);

            await pagina.RejeitarVinculoAsync();
            Assert.False(string.IsNullOrWhiteSpace(vinculo.MensagemOperacaoVinculo));
            Assert.Equal("Vermelho", vinculo.TomMensagemOperacaoVinculo);

            await pagina.RotacionarTokenAsync("123456:token-teste-valido");
            Assert.False(string.IsNullOrWhiteSpace(vinculo.MensagemOperacaoVinculo));
            Assert.Equal("Vermelho", vinculo.TomMensagemOperacaoVinculo);
        }
        finally
        {
            if (Directory.Exists(pasta))
            {
                Directory.Delete(pasta, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task RotacionarToken_VazioOuEspacos_MostraValidacaoSemChamarIpc(string? token)
    {
        var pasta = Path.Combine(Path.GetTempPath(), "nb-token-vazio-" + Guid.NewGuid().ToString("N"));
        try
        {
            var relogio = new RelogioFalso(InicioUtc);
            var vinculo = new PainelBandejaViewModel(relogio);
            var operacoes = new OperacoesVinculoFalsas();
            var contexto = new ContextoPainel(new ClientePainelFalso(), relogio, new ConfirmadorFalso());
            var temas = new GerenciadorTemas(Path.Combine(pasta, "bandeja.json"));
            var pagina = new PaginaConfiguracoesViewModel(contexto, temas, vinculo, operacoes);

            await pagina.RotacionarTokenAsync(token);

            Assert.Equal(0, operacoes.ChamadasRotacionar);
            Assert.Contains("token", vinculo.MensagemOperacaoVinculo, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("Vermelho", vinculo.TomMensagemOperacaoVinculo);
        }
        finally
        {
            if (Directory.Exists(pasta))
            {
                Directory.Delete(pasta, recursive: true);
            }
        }
    }

    [Fact]
    public void CopiarCodigoDesafio_ComCodigoAtivo_CopiaEInformaUsuario()
    {
        var pasta = Path.Combine(Path.GetTempPath(), "nb-copy-" + Guid.NewGuid().ToString("N"));
        try
        {
            var relogio = new RelogioFalso(InicioUtc);
            var vinculo = new PainelBandejaViewModel(relogio);
            Assert.False(vinculo.PossuiCodigoDesafio);

            vinculo.RegistrarDesafioGerado(new DesafioVinculoGeradoIpc(
                "NB-4829-K7Q1",
                InicioUtc,
                InicioUtc.AddMinutes(5),
                false));

            Assert.True(vinculo.PossuiCodigoDesafio);
            string? textoCopiado = null;
            var contexto = new ContextoPainel(new ClientePainelFalso(), relogio, new ConfirmadorFalso());
            var temas = new GerenciadorTemas(Path.Combine(pasta, "bandeja.json"));
            var pagina = new PaginaConfiguracoesViewModel(
                contexto,
                temas,
                vinculo,
                operacoesVinculo: null,
                copiarParaAreaTransferencia: texto => textoCopiado = texto);

            var copiou = pagina.CopiarCodigoDesafio();

            Assert.True(copiou);
            Assert.Equal("NB-4829-K7Q1", textoCopiado);
            Assert.Contains("copiado", vinculo.MensagemOperacaoVinculo, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(Tons.Destaque, vinculo.TomMensagemOperacaoVinculo);
            Assert.NotNull(contexto.UltimaNotificacao);
            Assert.Equal(TomNotificacaoPainel.Sucesso, contexto.UltimaNotificacao!.Tom);
            Assert.Equal(Tons.Destaque, contexto.UltimaNotificacao.TomEstilo);
        }
        finally
        {
            if (Directory.Exists(pasta))
            {
                Directory.Delete(pasta, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PainelCompacto_ComTimeoutEIndisponibilidade_ExibeMensagemAcaoEDesinscreveNoDispose()
    {
        var relogio = new RelogioFalso(InicioUtc);
        var modoErro = "timeout";
        var cliente = new ClientePainelFalso(
            executarAcao: (solicitacao, _) => modoErro switch
            {
                "timeout" => new TaskCompletionSource<ResultadoAcaoPainelIpc>().Task,
                _ => Task.FromException<ResultadoAcaoPainelIpc>(new PainelIndisponivelException("Serviço indisponível para esta ação."))
            });

        var contexto = new ContextoPainel(cliente, relogio, new ConfirmadorFalso(), timeout: TimeSpan.FromMilliseconds(40));
        var compacto = new PainelCompactoViewModel(contexto);
        await compacto.AtualizarAsync(manual: false);

        compacto.ApagarTelaCommand.Execute(null);
        await AguardarAsync(() => compacto.MensagemAcao.Contains("não respondeu a tempo", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(contexto.UltimaMensagem, compacto.MensagemAcao);

        modoErro = "indisponivel";
        compacto.PerfilSelecionadoId = "economico";
        await AguardarAsync(() => compacto.MensagemAcao == "Serviço indisponível para esta ação.");

        var mensagemAntesDispose = compacto.MensagemAcao;
        compacto.Dispose();
        contexto.Informar("Mensagem publicada após dispose.");

        Assert.Equal(mensagemAntesDispose, compacto.MensagemAcao);
    }

    private static async Task AguardarAsync(Func<bool> condicao)
    {
        var limite = DateTime.UtcNow.AddSeconds(3);
        while (!condicao())
        {
            if (DateTime.UtcNow > limite)
            {
                throw new TimeoutException("Condição de teste não atendida a tempo.");
            }

            await Task.Delay(15);
        }
    }

    private static PainelServicoIpc CriarPainel() => new(
        Versao: ContratoPainel.Versao,
        GeradoEmUtc: InicioUtc,
        NomeDispositivo: "Notebook de teste",
        EstadoIcone: EstadoIconeBandeja.Conectado,
        ResumoEstadoPtBr: "Online",
        PerfilAtivoPtBr: "Equilibrado",
        ModoAutonomoAtivo: false,
        TelaApagada: false,
        EstadoTampaPtBr: "Aberta",
        Indicadores: Array.Empty<IndicadorPainel>(),
        SeriesUltimaHora: Array.Empty<SeriePainel>(),
        Perfis:
        [
            new PerfilPainel("equilibrado", "Equilibrado", "Adapta consumo", true),
            new PerfilPainel("economico", "Econômico", "Reduz consumo", false),
        ],
        Agendamentos: Array.Empty<AgendamentoPainel>(),
        AvisosRecentes: Array.Empty<AvisoRecentePainel>(),
        Aplicativos: Array.Empty<AplicativoPainel>(),
        Agentes: Array.Empty<AgentePainel>(),
        ContagemEmAndamento: null);

    private sealed class ClientePainelFalso : IClientePainelBandeja
    {
        private readonly Func<CancellationToken, Task<PainelServicoIpc>> _obter;
        private readonly Func<SolicitacaoAcaoPainelIpc, CancellationToken, Task<ResultadoAcaoPainelIpc>> _executar;

        public ClientePainelFalso(
            Func<CancellationToken, Task<PainelServicoIpc>>? obter = null,
            Func<SolicitacaoAcaoPainelIpc, CancellationToken, Task<ResultadoAcaoPainelIpc>>? executarAcao = null)
        {
            _obter = obter ?? (_ => Task.FromResult(CriarPainel()));
            _executar = executarAcao ?? ((s, _) => Task.FromResult(new ResultadoAcaoPainelIpc(s.IdSolicitacao, true, "OK")));
        }

        public event Action? PainelInvalidado
        {
            add { }
            remove { }
        }

        public Task<PainelServicoIpc> ObterPainelAsync(CancellationToken cancellationToken) => _obter(cancellationToken);

        public Task<ResultadoAcaoPainelIpc> ExecutarAcaoAsync(SolicitacaoAcaoPainelIpc solicitacao, CancellationToken cancellationToken)
            => _executar(solicitacao, cancellationToken);
    }

    private sealed class OperacoesVinculoFalsas : IOperacoesVinculoIpc
    {
        private readonly Func<Exception>? _fabricaErro;

        public OperacoesVinculoFalsas(Func<Exception>? fabricaErro = null)
        {
            _fabricaErro = fabricaErro;
        }

        public int ChamadasRotacionar { get; private set; }

        public Task<DesafioVinculoGeradoIpc> GerarDesafioVinculoAsync(bool ehTrocaProprietario, CancellationToken cancellationToken)
            => _fabricaErro is not null
                ? Task.FromException<DesafioVinculoGeradoIpc>(_fabricaErro())
                : Task.FromResult(new DesafioVinculoGeradoIpc("NB-1234", InicioUtc, InicioUtc.AddMinutes(5), ehTrocaProprietario));

        public Task<ResultadoOperacaoVinculoIpc> ConfirmarVinculoAsync(Guid solicitacaoId, long userIdEsperado, CancellationToken cancellationToken)
            => _fabricaErro is not null
                ? Task.FromException<ResultadoOperacaoVinculoIpc>(_fabricaErro())
                : Task.FromResult(new ResultadoOperacaoVinculoIpc(true, "Confirmado.", null));

        public Task<ResultadoOperacaoVinculoIpc> RejeitarVinculoAsync(Guid solicitacaoId, CancellationToken cancellationToken)
            => _fabricaErro is not null
                ? Task.FromException<ResultadoOperacaoVinculoIpc>(_fabricaErro())
                : Task.FromResult(new ResultadoOperacaoVinculoIpc(true, "Rejeitado.", null));

        public Task<ResultadoOperacaoVinculoIpc> RotacionarTokenAsync(string novoTokenBot, CancellationToken cancellationToken)
        {
            ChamadasRotacionar++;
            return _fabricaErro is not null
                ? Task.FromException<ResultadoOperacaoVinculoIpc>(_fabricaErro())
                : Task.FromResult(new ResultadoOperacaoVinculoIpc(true, "Token rotacionado.", null));
        }
    }

    private sealed class RepositorioAppsMemoria : IRepositorioEstadoAplicativos
    {
        private EstadoCatalogoAplicativos _estado;

        public RepositorioAppsMemoria(DateTimeOffset agoraUtc)
        {
            _estado = new EstadoCatalogoAplicativos(
                Versao: 1,
                Aplicativos: CatalogoAplicativosAutorizados.Todos
                    .Select(d => new ConfiguracaoAplicativoAutorizado(
                        Aplicativo: d.Id,
                        CaminhoExecutavelLocal: null,
                        Favorito: false,
                        IniciarComWindows: false,
                        MonitorarRecuperacao: false,
                        ExigirConfirmacaoFechamento: true,
                        RestaurarAposReinicio: false))
                    .ToArray(),
                Grupos: [],
                GrupoRestauracaoPosReinicio: null,
                Agendamentos: [],
                RestauracaoPosReinicioPendente: false,
                FechamentosVoluntariosRecentes: [],
                AtualizadoEmUtc: agoraUtc);
        }

        public EstadoCatalogoAplicativos CarregarOuCriarPadrao() => _estado;

        public void Salvar(EstadoCatalogoAplicativos novo) => _estado = novo;
    }

    private sealed class ConfirmadorFalso : IConfirmadorLocal
    {
        public bool Confirmar(string titulo, string mensagem) => true;
    }

    private sealed class TemporizadorFalso : ITemporizadorPainel
    {
        public bool EmExecucao { get; private set; }

        public void Iniciar(TimeSpan intervalo, Action acao) => EmExecucao = true;

        public void Parar() => EmExecucao = false;
    }
}
