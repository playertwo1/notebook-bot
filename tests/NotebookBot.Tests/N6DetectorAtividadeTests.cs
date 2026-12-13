using Microsoft.Extensions.DependencyInjection;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Ipc;
using NotebookBot.Service;
using NotebookBot.Service.Automacoes;
using NotebookBot.Tray;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// Detector de atividade da N6.2. Nenhum teste enumera processos reais, lê a pasta Downloads,
/// chama GetLastInputInfo, rede, energia ou token.
/// </summary>
public sealed class N6DetectorAtividadeTests
{
    private static readonly DateTimeOffset Agora = new(2026, 12, 13, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AgenteVivo_FicaAtiva_EIgnoraAplicativoQueNaoEAgente()
    {
        var cenario = Cenario.Ocioso();
        cenario.Processos.Snapshot = new SnapshotProcessosSessao(
            [
                Processo(AplicativoSessaoAutorizado.Claude),
                Processo(AplicativoSessaoAutorizado.OpenUsage)
            ],
            []);

        var relatorio = await cenario.Detector.AvaliarAsync();

        Assert.Equal(EstadoAtividade.Ativa, relatorio.Estado);
        var item = Assert.Single(relatorio.Itens);
        Assert.Equal(TipoAtividade.Agente, item.Tipo);
        Assert.Equal("Claude em execução", item.DescricaoPtBr);
        Assert.True(relatorio.AgentesEmExecucao);
        Assert.False(relatorio.AgentesConfirmadamenteEncerrados);
        Assert.Empty(relatorio.FontesIndisponiveisPtBr);
        AssertNaoVerificaveis(relatorio);
    }

    [Fact]
    public async Task CompilacaoNaListaFechada_FicaAtiva_SemConfundirClaudeComCl()
    {
        var cenario = Cenario.Ocioso();
        cenario.Listador.Nomes = ["claude", "cl", "MSBuild", "linker", "notepad"];

        var relatorio = await cenario.Detector.AvaliarAsync();

        Assert.Equal(EstadoAtividade.Ativa, relatorio.Estado);
        Assert.Equal(
            [
                new ItemAtividade(TipoAtividade.Compilacao, "MSBuild em execução"),
                new ItemAtividade(TipoAtividade.Compilacao, "cl em execução")
            ],
            relatorio.Itens);
        Assert.False(relatorio.AgentesEmExecucao);
        Assert.True(relatorio.AgentesConfirmadamenteEncerrados);
        AssertNaoVerificaveis(relatorio);
    }

    [Fact]
    public async Task DownloadParcial_FicaAtiva_SemNomeDeArquivo()
    {
        var cenario = Cenario.Ocioso();
        cenario.Sessao.Resposta = EventoAtividade(StatusExecucaoSessao.ExecutadoComSucesso, segundos: 4, downloads: 2);

        var relatorio = await cenario.Detector.AvaliarAsync();

        Assert.Equal(EstadoAtividade.Ativa, relatorio.Estado);
        var item = Assert.Single(relatorio.Itens);
        Assert.Equal(TipoAtividade.Download, item.Tipo);
        Assert.Equal("2 downloads parciais recentes na pasta Downloads", item.DescricaoPtBr);
        Assert.DoesNotContain(".crdownload", item.DescricaoPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(".part", item.DescricaoPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(4, relatorio.SegundosOciosoSessao);
        var comando = Assert.Single(cenario.Sessao.Comandos);
        Assert.Equal(TipoAcaoSessao.ConsultarAtividadeSessao, comando.Acao);
        Assert.Equal(AplicativoSessaoAutorizado.Nenhum, comando.AplicativoAlvo);
        Assert.True(comando.Validar(out _));
        AssertNaoVerificaveis(relatorio);
    }

    [Fact]
    public async Task TodasAsFontesOkESemItem_FicaOciosa_EConfirmaAgentesEncerrados()
    {
        var cenario = Cenario.Ocioso();
        cenario.Processos.Snapshot = new SnapshotProcessosSessao([Processo(AplicativoSessaoAutorizado.Lumen)], []);
        cenario.Listador.Nomes = ["claude", "explorer"];

        var relatorio = await cenario.Detector.AvaliarAsync();

        Assert.Equal(EstadoAtividade.Ociosa, relatorio.Estado);
        Assert.Empty(relatorio.Itens);
        Assert.Empty(relatorio.FontesIndisponiveisPtBr);
        Assert.False(relatorio.AgentesEmExecucao);
        Assert.True(relatorio.AgentesConfirmadamenteEncerrados);
        Assert.Equal(120, relatorio.SegundosOciosoSessao);
        Assert.Equal(Agora, relatorio.AvaliadoEmUtc);
        AssertNaoVerificaveis(relatorio);
    }

    [Fact]
    public async Task SessaoIndisponivel_FicaDesconhecida_ENaoConfirmaAgentes()
    {
        var cenario = Cenario.Ocioso();
        cenario.Processos.Erro = new InvalidOperationException("bandeja ausente");
        cenario.Sessao.Resposta = EventoAtividade(StatusExecucaoSessao.SessaoIndisponivel, segundos: null, downloads: 0);

        var relatorio = await cenario.Detector.AvaliarAsync();

        Assert.Equal(EstadoAtividade.Desconhecida, relatorio.Estado);
        Assert.Empty(relatorio.Itens);
        Assert.Null(relatorio.AgentesConfirmadamenteEncerrados);
        Assert.False(relatorio.AgentesEmExecucao);
        Assert.Null(relatorio.SegundosOciosoSessao);
        Assert.Contains(DetectorAtividadeServico.SessaoIndisponivel, relatorio.FontesIndisponiveisPtBr);
        Assert.Contains(DetectorAtividadeServico.AtividadeSessaoIndisponivel, relatorio.FontesIndisponiveisPtBr);
        Assert.Contains(DetectorAtividadeServico.TerminoNaoConfirmado, relatorio.FontesIndisponiveisPtBr);
        Assert.Contains("não foi possível confirmar o término", relatorio.FontesIndisponiveisPtBr);
        AssertNaoVerificaveis(relatorio);
    }

    [Fact]
    public async Task CompilacaoAtivaComSessaoIndisponivel_FicaAtiva_ENaoConfirmaAgentes()
    {
        var cenario = Cenario.Ocioso();
        cenario.Processos.Erro = new InvalidOperationException("sessão do usuário indisponível");
        cenario.Listador.Nomes = ["cargo"];

        var relatorio = await cenario.Detector.AvaliarAsync();

        Assert.Equal(EstadoAtividade.Ativa, relatorio.Estado);
        Assert.Equal([new ItemAtividade(TipoAtividade.Compilacao, "cargo em execução")], relatorio.Itens);
        Assert.Null(relatorio.AgentesConfirmadamenteEncerrados);
        Assert.Contains(DetectorAtividadeServico.SessaoIndisponivel, relatorio.FontesIndisponiveisPtBr);
        Assert.DoesNotContain(DetectorAtividadeServico.TerminoNaoConfirmado, relatorio.FontesIndisponiveisPtBr);
        AssertNaoVerificaveis(relatorio);
    }

    [Fact]
    public async Task ListagemDeCompilacaoIndisponivel_SemItem_NaoViraOciosa()
    {
        var cenario = Cenario.Ocioso();
        cenario.Listador.Erro = new InvalidOperationException("snapshot falhou");

        var relatorio = await cenario.Detector.AvaliarAsync();

        Assert.Equal(EstadoAtividade.Desconhecida, relatorio.Estado);
        Assert.Empty(relatorio.Itens);
        Assert.True(relatorio.AgentesConfirmadamenteEncerrados);
        Assert.Contains(DetectorAtividadeServico.ProcessosSistemaIndisponiveis, relatorio.FontesIndisponiveisPtBr);
        Assert.Contains("arquivos não salvos", relatorio.NaoVerificaveisPtBr);
    }

    [Fact]
    public async Task AgenteNaoVerificavel_FicaDesconhecida_ENaoConfirmaEncerramento()
    {
        var cenario = Cenario.Ocioso();
        cenario.Processos.Snapshot = new SnapshotProcessosSessao(
            [],
            [],
            [AplicativoSessaoAutorizado.Orca, AplicativoSessaoAutorizado.OpenUsage]);

        var relatorio = await cenario.Detector.AvaliarAsync();

        Assert.Equal(EstadoAtividade.Desconhecida, relatorio.Estado);
        Assert.Empty(relatorio.Itens);
        Assert.Null(relatorio.AgentesConfirmadamenteEncerrados);
        Assert.False(relatorio.AgentesEmExecucao);
        Assert.Contains(DetectorAtividadeServico.AgentesIncompletos, relatorio.FontesIndisponiveisPtBr);
        AssertNaoVerificaveis(relatorio);
    }

    [Fact]
    public async Task ConsultarAtividadeSessao_IdaEVolta_DespachanteRealComExecutorFake()
    {
        var relogio = new RelogioFalso(Agora);
        var executor = new ExecutorAtividadeFake
        {
            Resultado = new ResultadoExecutorSessaoWindows(
                Sucesso: true,
                MensagemPtBr: "ok",
                SegundosOcioso: 42,
                DownloadsParciaisRecentes: 3)
        };
        var despachante = new DespachanteAcoesSessaoWindows(relogio, executor);
        var comando = new ComandoSessaoIpc(
            Guid.NewGuid(),
            TipoAcaoSessao.ConsultarAtividadeSessao,
            AplicativoSessaoAutorizado.Nenhum,
            relogio.AgoraUtc);

        var evento = await despachante.DespacharAsync(comando, CancellationToken.None);

        Assert.Equal(1, executor.Consultas);
        Assert.Equal(TipoAcaoSessao.ConsultarAtividadeSessao, evento.Acao);
        Assert.Equal(comando.ComandoId, evento.ComandoIdCorrelacionado);
        Assert.Equal(StatusExecucaoSessao.ExecutadoComSucesso, evento.Status);
        Assert.False(evento.ModoSimulado);
        Assert.Equal(42, evento.SegundosOcioso);
        Assert.Equal(3, evento.DownloadsParciaisRecentes);
        Assert.DoesNotContain("crdownload", evento.ResumoSeguro, StringComparison.OrdinalIgnoreCase);

        executor.Resultado = new ResultadoExecutorSessaoWindows(
            Sucesso: false,
            MensagemPtBr: "sessão do usuário indisponível",
            Indisponivel: true);
        var falha = await despachante.DespacharAsync(
            new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ConsultarAtividadeSessao, AplicativoSessaoAutorizado.Nenhum, relogio.AgoraUtc),
            CancellationToken.None);

        Assert.Equal(StatusExecucaoSessao.SessaoIndisponivel, falha.Status);
        Assert.Null(falha.SegundosOcioso);
        Assert.Equal(0, falha.DownloadsParciaisRecentes);
        Assert.Equal(2, executor.Consultas);
    }

    [Fact]
    public async Task ConsultarAtividadeSessao_DespachanteSimulado_RespondeSemMedirHost()
    {
        var relogio = new RelogioFalso(Agora);
        var despachante = new DespachanteAcoesSessaoSimulado(relogio);
        var comando = new ComandoSessaoIpc(
            Guid.NewGuid(),
            TipoAcaoSessao.ConsultarAtividadeSessao,
            AplicativoSessaoAutorizado.Nenhum,
            relogio.AgoraUtc);

        var evento = await despachante.DespacharAsync(comando, CancellationToken.None);

        Assert.Equal(TipoAcaoSessao.ConsultarAtividadeSessao, evento.Acao);
        Assert.Equal(comando.ComandoId, evento.ComandoIdCorrelacionado);
        Assert.Equal(StatusExecucaoSessao.SessaoIndisponivel, evento.Status);
        Assert.NotEqual(StatusExecucaoSessao.Rejeitado, evento.Status);
        Assert.True(evento.ModoSimulado);
        Assert.Null(evento.SegundosOcioso);
        Assert.Equal(0, evento.DownloadsParciaisRecentes);
        Assert.Contains("não foi possível confirmar o término", evento.ResumoSeguro);
        Assert.Contains(evento, despachante.ObterHistoricoEventos());
        Assert.False(despachante.TelaApagadaSimulada);
    }

    [Fact]
    public void ContagemDeDownloadsParciais_SoNoTopoENaJanelaDeDoisMinutos()
    {
        var pasta = Path.Combine(Path.GetTempPath(), $"NotebookBot_N6_Dl_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(pasta, "sub"));
        var agora = DateTimeOffset.UtcNow;
        try
        {
            Escrever(pasta, "a.crdownload", agora);
            Escrever(pasta, "b.part", agora.AddMinutes(-5));
            Escrever(pasta, "c.txt", agora);
            Escrever(pasta, Path.Combine("sub", "d.crdownload"), agora);
            Escrever(pasta, "e.download", agora);
            Escrever(pasta, "f.partial", agora);
            Escrever(pasta, "g.PARTIAL", agora);
            Escrever(pasta, "h.part.bak", agora);
            Escrever(pasta, "i.part", agora.AddSeconds(-119));
            Escrever(pasta, "j.part", agora.AddMinutes(-3));

            var quantidade = SondaAtividadeSessaoWindows.ContarDownloadsParciais(pasta, agora);

            Assert.Equal(5, quantidade);
        }
        finally
        {
            Directory.Delete(pasta, recursive: true);
        }
    }

    [Fact]
    public void Servico_RegistraDetectorSemEnumerarProcessos()
    {
        var diretorio = Path.Combine(Path.GetTempPath(), $"NotebookBot_N6_DI_{Guid.NewGuid():N}");
        Directory.CreateDirectory(diretorio);
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AdicionarServicosNotebookBot(opcoes =>
            {
                opcoes.CaminhoDiretorioDados = diretorio;
                opcoes.NomePipe = $"NotebookBot.N6.Pipe.{Guid.NewGuid():N}";
                opcoes.ModoSimulado = true;
            });

            using var provider = services.BuildServiceProvider();
            var detector = provider.GetRequiredService<IDetectorAtividade>();
            var listador = provider.GetRequiredService<IListadorNomesProcessosSistema>();
            var opcoes = provider.GetRequiredService<OpcoesDetectorAtividade>();

            Assert.IsType<DetectorAtividadeServico>(detector);
            Assert.IsType<ListadorNomesProcessosSistemaWindows>(listador);
            Assert.Equal(OpcoesDetectorAtividade.NomesCompilacaoPadrao, opcoes.NomesProcessoCompilacao);
        }
        finally
        {
            Directory.Delete(diretorio, recursive: true);
        }
    }

    private static void Escrever(string pasta, string relativo, DateTimeOffset quandoUtc)
    {
        var caminho = Path.Combine(pasta, relativo);
        File.WriteAllText(caminho, "x");
        File.SetLastWriteTimeUtc(caminho, quandoUtc.UtcDateTime);
    }

    private static void AssertNaoVerificaveis(RelatorioAtividade relatorio)
    {
        Assert.Contains("arquivos não salvos", relatorio.NaoVerificaveisPtBr);
        Assert.Contains(DetectorAtividadeServico.OutrasFerramentasCompilacao, relatorio.NaoVerificaveisPtBr);
    }

    private static ProcessoAutorizadoEmExecucao Processo(AplicativoSessaoAutorizado aplicativo)
        => new(aplicativo, 100 + (int)aplicativo, aplicativo.ToString(), true, null, null, null);

    private static EventoSessaoIpc EventoAtividade(StatusExecucaoSessao status, int? segundos, int downloads)
        => new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            TipoAcaoSessao.ConsultarAtividadeSessao,
            AplicativoSessaoAutorizado.Nenhum,
            status,
            false,
            "teste",
            Agora,
            SegundosOcioso: segundos,
            DownloadsParciaisRecentes: downloads);

    private sealed class Cenario
    {
        public ProcessosFake Processos { get; } = new();
        public ListadorFake Listador { get; } = new();
        public SessaoFake Sessao { get; } = new();
        public DetectorAtividadeServico Detector { get; }

        private Cenario()
        {
            Detector = new DetectorAtividadeServico(
                Processos,
                Listador,
                Sessao.EnviarAsync,
                new RelogioFalso(Agora));
        }

        public static Cenario Ocioso()
        {
            var cenario = new Cenario();
            cenario.Processos.Snapshot = new SnapshotProcessosSessao([], []);
            cenario.Listador.Nomes = [];
            cenario.Sessao.Resposta = EventoAtividade(StatusExecucaoSessao.ExecutadoComSucesso, segundos: 120, downloads: 0);
            return cenario;
        }
    }

    private sealed class ProcessosFake : IGerenciadorProcessos
    {
        public SnapshotProcessosSessao Snapshot { get; set; } = new([], []);
        public Exception? Erro { get; set; }

        public Task<SnapshotProcessosSessao> ConsultarProcessosAutorizadosAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Erro is not null)
            {
                return Task.FromException<SnapshotProcessosSessao>(Erro);
            }

            return Task.FromResult(Snapshot);
        }

        public Task<IReadOnlyList<ProcessoAutorizadoEmExecucao>> ListarProcessosAutorizadosAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ProcessoAutorizadoEmExecucao>>(Snapshot.EmExecucao);

        public Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Falha("não usado no detector"));

        public Task<ResultadoOperacaoAplicativo> FecharAplicativoNormalAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Falha("não usado no detector"));

        public Task<ResultadoOperacaoAplicativo> ReiniciarAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Falha("não usado no detector"));
    }

    private sealed class ListadorFake : IListadorNomesProcessosSistema
    {
        public IReadOnlyList<string> Nomes { get; set; } = [];
        public Exception? Erro { get; set; }

        public IReadOnlyList<string> ListarNomes()
        {
            if (Erro is not null)
            {
                throw Erro;
            }

            return Nomes;
        }
    }

    private sealed class SessaoFake
    {
        public List<ComandoSessaoIpc> Comandos { get; } = [];
        public EventoSessaoIpc Resposta { get; set; } = EventoAtividade(StatusExecucaoSessao.ExecutadoComSucesso, 0, 0);

        public Task<EventoSessaoIpc> EnviarAsync(ComandoSessaoIpc comando, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Comandos.Add(comando);
            return Task.FromResult(Resposta);
        }
    }

    private sealed class ExecutorAtividadeFake : IExecutorSessaoWindows
    {
        public ResultadoExecutorSessaoWindows Resultado { get; set; } = new(false, "não configurado", Indisponivel: true);
        public int Consultas { get; private set; }

        public ResultadoExecutorSessaoWindows ConsultarAtividadeSessao()
        {
            Consultas++;
            return Resultado;
        }

        public ResultadoExecutorSessaoWindows ApagarTelaSemBloquear() => NaoUsado();
        public ResultadoExecutorSessaoWindows ReacenderTela() => NaoUsado();
        public ResultadoExecutorSessaoWindows BloquearSessao() => NaoUsado();
        public ResultadoExecutorSessaoWindows AjustarBrilho(int percentual) => NaoUsado();
        public ResultadoExecutorSessaoWindows DefinirTempoDesligamentoVideo(int segundosTomada, int segundosBateria) => NaoUsado();
        public ResultadoExecutorSessaoWindows DefinirInibicaoSuspensao(bool inibir, string? motivo) => NaoUsado();
        public EstadoSessaoWindowsAtual ConsultarEstadoSessao() => new(null, false, null, null, null, false);

        private static ResultadoExecutorSessaoWindows NaoUsado() => new(false, "não usado", Indisponivel: true);
    }
}
