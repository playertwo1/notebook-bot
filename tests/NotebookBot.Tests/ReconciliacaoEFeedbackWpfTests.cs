using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Xml.Linq;
using NotebookBot.Core;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Painel;
using NotebookBot.Tray.Painel;
using NotebookBot.Tray.Painel.ViewModels;
using NotebookBot.Tray.Temas;
using NotebookBot.Tray.Views;
using Xunit;

namespace NotebookBot.Tests;

public sealed class ReconciliacaoEFeedbackWpfTests
{
    private static readonly DateTimeOffset InicioUtc = new(2026, 12, 18, 14, 32, 0, TimeSpan.Zero);

    [Fact]
    public async Task TimerAoVivo_AtualizaApenasPaginaSelecionada_EAtualizaOutraAbaAoTrocar()
    {
        var cpuValor = 20.0;
        var potenciaValor = 12.0;
        var temporizador = new TemporizadorFalso();
        var cliente = new ClienteFalso(_ => Task.FromResult(CriarPainel(cpu: cpuValor, potencia: potenciaValor)));
        var (janela, _) = CriarJanela(cliente, temporizador);

        janela.DefinirJanelaVisivel(true);
        await AguardarAsync(() => janela.EstadoConexao == EstadoConexaoPainel.Conectado);

        var visaoGeral = janela.Paginas.Single(p => p.Id == "visao-geral");
        var energia = janela.Paginas.Single(p => p.Id == "energia");
        Assert.Same(visaoGeral, janela.PaginaSelecionada);
        Assert.Empty(energia.Cartoes);

        var cartaoCpuInicial = visaoGeral.Cartoes.Single(c => c.Titulo == "CPU");
        Assert.Equal("20%", cartaoCpuInicial.Valor);

        // Seleciona "energia" uma vez para popular a aba a partir do snapshot em cache e volta para "visao-geral".
        janela.SelecionarPagina("energia");
        var cartaoPotenciaInicial = energia.Cartoes.Single(c => c.Titulo == "Potência agora");
        Assert.Equal("12,0 W", cartaoPotenciaInicial.Valor);
        janela.SelecionarPagina("visao-geral");

        cpuValor = 68.0;
        potenciaValor = 24.5;
        temporizador.Disparar();
        await AguardarAsync(() => cartaoCpuInicial.Valor == "68%");

        // Apenas a página selecionada foi atualizada no tick de 5 s; a instância do cartão foi preservada no lugar.
        Assert.Same(cartaoCpuInicial, visaoGeral.Cartoes.Single(c => c.Titulo == "CPU"));
        Assert.Equal("12,0 W", cartaoPotenciaInicial.Valor);

        // Ao trocar de aba, o snapshot em cache é aplicado imediatamente sem nova chamada IPC.
        var chamadasAntesTroca = cliente.ChamadasObter;
        janela.SelecionarPagina("energia");
        Assert.Equal(chamadasAntesTroca, cliente.ChamadasObter);
        Assert.Same(cartaoPotenciaInicial, energia.Cartoes.Single(c => c.Titulo == "Potência agora"));
        Assert.Equal("24,5 W", cartaoPotenciaInicial.Valor);

        janela.Dispose();
    }

    [Fact]
    public async Task ReconciliacaoNoLugar_PreservaInstanciasDeCartoesGraficosLinhasFaixasEAcoes()
    {
        var potenciaValor = 18.4;
        var agenteEstado = "Em execução";
        var appEstado = "Em execução";
        var contagem = new ContagemEnergiaPainel("Desligar", InicioUtc.AddSeconds(30));

        var cliente = new ClienteFalso(_ => Task.FromResult(CriarPainel(
            potencia: potenciaValor,
            contagem: contagem,
            aplicativos: [new AplicativoPainel("claude", "Claude", appEstado, true, false, true)],
            agentes: [new AgentePainel("claude", "Claude", agenteEstado, "Cota 50%")])));
        var (janela, _) = CriarJanela(cliente, new TemporizadorFalso());

        await janela.AtualizarAsync();

        janela.SelecionarPagina("energia");
        var energia = janela.Paginas.Single(p => p.Id == "energia");
        janela.SelecionarPagina("aplicativos");
        var aplicativos = janela.Paginas.Single(p => p.Id == "aplicativos");

        var cartaoPotencia = energia.Cartoes.Single(c => c.Titulo == "Potência agora");
        var graficoPotencia = Assert.Single(energia.Graficos);
        var acaoDesligar = energia.Acoes.Single(a => a.Texto == "Desligar");
        var comandoDesligar = acaoDesligar.Comando;
        var faixaContagem = energia.Faixas.Single(f => f.Chave == "contagem");
        var linhaApp = aplicativos.Linhas.Single(l => l.Chave == "app:claude");
        var botaoFecharApp = linhaApp.Secundario;

        var eventosEnergia = 0;
        energia.Cartoes.CollectionChanged += (_, _) => eventosEnergia++;
        energia.Graficos.CollectionChanged += (_, _) => eventosEnergia++;
        energia.Acoes.CollectionChanged += (_, _) => eventosEnergia++;
        energia.Faixas.CollectionChanged += (_, _) => eventosEnergia++;

        var eventosAplicativos = 0;
        aplicativos.Linhas.CollectionChanged += (_, _) => eventosAplicativos++;

        potenciaValor = 21.7;
        agenteEstado = "Parado";
        appEstado = "Fechado";
        contagem = new ContagemEnergiaPainel("Desligar", InicioUtc.AddSeconds(25));

        await janela.AtualizarAsync();
        janela.SelecionarPagina("energia");
        janela.SelecionarPagina("aplicativos");

        Assert.Equal(0, eventosEnergia);
        Assert.Equal(0, eventosAplicativos);
        Assert.Same(cartaoPotencia, energia.Cartoes.Single(c => c.Titulo == "Potência agora"));
        Assert.Equal("21,7 W", cartaoPotencia.Valor);
        Assert.Same(graficoPotencia, Assert.Single(energia.Graficos));
        Assert.Same(acaoDesligar, energia.Acoes.Single(a => a.Texto == "Desligar"));
        Assert.Same(comandoDesligar, energia.Acoes.Single(a => a.Texto == "Desligar").Comando);
        Assert.Same(faixaContagem, energia.Faixas.Single(f => f.Chave == "contagem"));
        Assert.Same(linhaApp, aplicativos.Linhas.Single(l => l.Chave == "app:claude"));
        Assert.Equal("Fechado", linhaApp.Estado);
        Assert.Same(botaoFecharApp, linhaApp.Secundario);

        janela.Dispose();
    }

    [Fact]
    public async Task PainelCompacto_AtualizaBarrasNoLugarEMantemPerfisEstaveisQuandoListaNaoMuda()
    {
        var cpuValor = 30.0;
        var cliente = new ClienteFalso(_ => Task.FromResult(CriarPainel(cpu: cpuValor)));
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), new ConfirmadorFalso());
        using var compacto = new PainelCompactoViewModel(contexto);

        await compacto.AtualizarAsync();

        var barraCpu = compacto.Barras.Single(b => b.Chave == "cpu");
        var perfilInicial = compacto.Perfis[0];
        var alteracoesBarras = 0;
        var alteracoesPerfis = 0;
        compacto.Barras.CollectionChanged += (_, _) => alteracoesBarras++;
        compacto.Perfis.CollectionChanged += (_, _) => alteracoesPerfis++;

        cpuValor = 75.0;
        await compacto.AtualizarAsync();

        Assert.Equal(0, alteracoesBarras);
        Assert.Equal(0, alteracoesPerfis);
        Assert.Same(barraCpu, compacto.Barras.Single(b => b.Chave == "cpu"));
        Assert.Equal("75%", barraCpu.Valor);
        Assert.Equal(0.75, barraCpu.Fracao, 3);
        Assert.Same(perfilInicial, compacto.Perfis[0]);
    }

    [Fact]
    public async Task IndicadorOcupado_AlternaEntreAtualizandoEExecutandoAcaoNaJanelaENoPainelCompacto()
    {
        var leitura = new TaskCompletionSource<PainelServicoIpc>();
        var acao = new TaskCompletionSource<ResultadoAcaoPainelIpc>();
        var cliente = new ClienteFalso(
            obter: _ => leitura.Task,
            executar: (_, _) => acao.Task);
        var (janela, contexto) = CriarJanela(cliente, new TemporizadorFalso());
        using var compacto = new PainelCompactoViewModel(contexto);

        var tarefaAtualizar = janela.AtualizarAsync();
        Assert.True(janela.EstaOcupado);
        Assert.Equal("Atualizando...", janela.TextoEstadoOcupado);

        leitura.SetResult(CriarPainel());
        await tarefaAtualizar;
        Assert.False(janela.EstaOcupado);
        Assert.Equal(string.Empty, janela.TextoEstadoOcupado);

        var tarefaAcao = contexto.ExecutarAsync(AcaoPainel.ApagarTela);
        Assert.True(janela.EstaOcupado);
        Assert.Equal("Executando ação...", janela.TextoEstadoOcupado);
        Assert.True(compacto.EstaOcupado);
        Assert.Equal("Executando ação...", compacto.TextoEstadoOcupado);

        acao.SetResult(new ResultadoAcaoPainelIpc(Guid.NewGuid(), true, "Tela apagada."));
        await tarefaAcao;
        Assert.False(janela.EstaOcupado);
        Assert.False(compacto.EstaOcupado);

        janela.Dispose();
    }

    [Fact]
    public void PainelCompactoWindow_CalcularPosicaoAncorada_MantemPopupAcimaDaBarraDeTarefasAoCrescer()
    {
        var areaTrabalho = new Rect(0, 0, 1920, 1040);

        var inicial = PainelCompactoWindow.CalcularPosicaoAncorada(areaTrabalho, largura: 360, altura: 320);
        Assert.Equal(1920 - 360 - 12, inicial.X);
        Assert.Equal(1040 - 320 - 12, inicial.Y);
        Assert.True(inicial.Y + 320 <= areaTrabalho.Bottom - 12);

        // Após carregamento assíncrono de Barras e MostrarMensagemAcao, a altura cresce.
        var crescido = PainelCompactoWindow.CalcularPosicaoAncorada(areaTrabalho, largura: 360, altura: 560);
        Assert.Equal(1920 - 360 - 12, crescido.X);
        Assert.Equal(1040 - 560 - 12, crescido.Y);
        Assert.True(crescido.Y + 560 <= areaTrabalho.Bottom - 12);

        // Se a altura exceder a área útil, Top permanece dentro do limite superior com margem.
        var gigante = PainelCompactoWindow.CalcularPosicaoAncorada(areaTrabalho, largura: 360, altura: 1400);
        Assert.Equal(areaTrabalho.Top + 12, gigante.Y);
    }

    [Fact]
    public void ViewsEConfirmador_UsamDialogoEstilizadoEIndicadoresInlineSemMessageBox()
    {
        var pastaTray = DiretorioTray();
        var implementacoes = File.ReadAllText(Path.Combine(pastaTray, "Painel", "ImplementacoesWpf.cs"));
        Assert.DoesNotContain("MessageBox.Show", implementacoes, StringComparison.Ordinal);
        Assert.Contains("DialogoConfirmacaoWindow", implementacoes, StringComparison.Ordinal);

        var janelaXaml = File.ReadAllText(Path.Combine(pastaTray, "Views", "JanelaPrincipalView.xaml"));
        Assert.Contains("EstaOcupado", janelaXaml, StringComparison.Ordinal);
        Assert.Contains("TextoEstadoOcupado", janelaXaml, StringComparison.Ordinal);
        Assert.Contains("IsIndeterminate=\"True\"", janelaXaml, StringComparison.Ordinal);

        var compactoXaml = File.ReadAllText(Path.Combine(pastaTray, "Views", "PainelCompactoView.xaml"));
        Assert.Contains("EstaOcupado", compactoXaml, StringComparison.Ordinal);
        Assert.Contains("TextoEstadoOcupado", compactoXaml, StringComparison.Ordinal);
        Assert.Contains("IsIndeterminate=\"True\"", compactoXaml, StringComparison.Ordinal);

        var dialogoPath = Path.Combine(pastaTray, "Views", "DialogoConfirmacaoWindow.xaml");
        var dialogoDoc = XDocument.Load(dialogoPath);
        var dialogoTexto = File.ReadAllText(dialogoPath);
        Assert.Contains("Themes/Comum.xaml", dialogoTexto, StringComparison.Ordinal);
        Assert.Contains("PincelCartao", dialogoTexto, StringComparison.Ordinal);
        Assert.Contains("EstiloBotaoPerigo", dialogoTexto, StringComparison.Ordinal);
        Assert.Contains("IsCancel=\"True\"", dialogoTexto, StringComparison.Ordinal);
        Assert.DoesNotContain("IsDefault=\"True\"", dialogoTexto, StringComparison.Ordinal);
        Assert.All(
            dialogoDoc.Descendants().Where(e => e.Name.LocalName == "Button"),
            botao => Assert.False(string.IsNullOrWhiteSpace(botao.Attribute("AutomationProperties.Name")?.Value)));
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

    private static (JanelaPrincipalViewModel Janela, ContextoPainel Contexto) CriarJanela(
        IClientePainelBandeja cliente,
        ITemporizadorPainel temporizador)
    {
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), new ConfirmadorFalso());
        var temas = new GerenciadorTemas(Path.Combine(Path.GetTempPath(), "nb-rec-" + Guid.NewGuid().ToString("N"), "bandeja.json"));
        var janela = new JanelaPrincipalViewModel(contexto, temporizador, temas, null, null);
        return (janela, contexto);
    }

    private static PainelServicoIpc CriarPainel(
        double? cpu = 24,
        double? potencia = 18.4,
        ContagemEnergiaPainel? contagem = null,
        IReadOnlyList<AplicativoPainel>? aplicativos = null,
        IReadOnlyList<AgentePainel>? agentes = null)
    {
        var seriePotencia = new SeriePainel(
            MetricaHistorico.PotenciaWatts,
            "Potência",
            "W",
            [
                new PontoSeriePainel(InicioUtc.AddMinutes(-1), 15.0),
                new PontoSeriePainel(InicioUtc, potencia),
            ]);

        return new PainelServicoIpc(
            Versao: ContratoPainel.Versao,
            GeradoEmUtc: InicioUtc,
            NomeDispositivo: "Notebook de teste",
            EstadoIcone: EstadoIconeBandeja.Conectado,
            ResumoEstadoPtBr: "Online",
            PerfilAtivoPtBr: "Equilibrado",
            ModoAutonomoAtivo: false,
            TelaApagada: false,
            EstadoTampaPtBr: "Aberta",
            Indicadores:
            [
                new(ContratoPainel.ChaveCpu, "CPU", cpu, "%", OrigemValor.Medido, null),
                new(ContratoPainel.ChaveBateria, "Bateria", 82, "%", OrigemValor.Medido, null),
                new(ContratoPainel.ChavePotencia, "Potência", potencia, "W", OrigemValor.Medido, null),
            ],
            SeriesUltimaHora: [seriePotencia],
            Perfis:
            [
                new PerfilPainel("equilibrado", "Equilibrado", "Adapta consumo", true),
                new PerfilPainel("economico", "Econômico", "Reduz consumo", false),
            ],
            Agendamentos: Array.Empty<AgendamentoPainel>(),
            AvisosRecentes: Array.Empty<AvisoRecentePainel>(),
            Aplicativos: aplicativos ?? Array.Empty<AplicativoPainel>(),
            Agentes: agentes ?? Array.Empty<AgentePainel>(),
            ContagemEmAndamento: contagem);
    }

    private static string DiretorioTray()
    {
        var atual = new DirectoryInfo(AppContext.BaseDirectory);
        while (atual is not null && !Directory.Exists(Path.Combine(atual.FullName, "src", "NotebookBot.Tray", "Themes")))
        {
            atual = atual.Parent;
        }

        Assert.NotNull(atual);
        return Path.Combine(atual!.FullName, "src", "NotebookBot.Tray");
    }

    private sealed class ClienteFalso : IClientePainelBandeja
    {
        private readonly Func<CancellationToken, Task<PainelServicoIpc>> _obter;
        private readonly Func<SolicitacaoAcaoPainelIpc, CancellationToken, Task<ResultadoAcaoPainelIpc>> _executar;

        public ClienteFalso(
            Func<CancellationToken, Task<PainelServicoIpc>>? obter = null,
            Func<SolicitacaoAcaoPainelIpc, CancellationToken, Task<ResultadoAcaoPainelIpc>>? executar = null)
        {
            _obter = obter ?? (_ => Task.FromResult(CriarPainel()));
            _executar = executar ?? ((s, _) => Task.FromResult(new ResultadoAcaoPainelIpc(s.IdSolicitacao, true, "OK")));
        }

        public int ChamadasObter { get; private set; }

        public event Action? PainelInvalidado
        {
            add { }
            remove { }
        }

        public Task<PainelServicoIpc> ObterPainelAsync(CancellationToken cancellationToken)
        {
            ChamadasObter++;
            return _obter(cancellationToken);
        }

        public Task<ResultadoAcaoPainelIpc> ExecutarAcaoAsync(SolicitacaoAcaoPainelIpc solicitacao, CancellationToken cancellationToken) =>
            _executar(solicitacao, cancellationToken);
    }

    private sealed class ConfirmadorFalso : IConfirmadorLocal
    {
        public bool Confirmar(string titulo, string mensagem) => true;
    }

    private sealed class TemporizadorFalso : ITemporizadorPainel
    {
        private Action? _acao;

        public bool EmExecucao => _acao is not null;

        public void Iniciar(TimeSpan intervalo, Action acao) => _acao = acao;

        public void Parar() => _acao = null;

        public void Disparar() => _acao?.Invoke();
    }
}
