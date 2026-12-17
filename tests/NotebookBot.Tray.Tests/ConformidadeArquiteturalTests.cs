using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NotebookBot.Core;
using NotebookBot.Service;
using NotebookBot.Tray;
using Xunit;

namespace NotebookBot.Tests;

public sealed class ConformidadeArquiteturalTests
{
    [Fact]
    public void IsolamentoDeProjetos_CoreNaoReferenciaServiceOuTray_ETrayNaoReferenciaService()
    {
        var raiz = LocalizarRaizRepositorio();

        var refsCore = ObterReferenciasDeProjeto(Path.Combine(raiz, "src", "NotebookBot.Core", "NotebookBot.Core.csproj"));
        var refsService = ObterReferenciasDeProjeto(Path.Combine(raiz, "src", "NotebookBot.Service", "NotebookBot.Service.csproj"));
        var refsTray = ObterReferenciasDeProjeto(Path.Combine(raiz, "src", "NotebookBot.Tray", "NotebookBot.Tray.csproj"));

        Assert.Empty(refsCore);
        Assert.Equal(["NotebookBot.Core.csproj"], refsService);
        Assert.Equal(["NotebookBot.Core.csproj"], refsTray);

        var coreAssemblyRefs = typeof(AvaliadorExpiracaoComandos).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray();
        Assert.DoesNotContain("NotebookBot.Service", coreAssemblyRefs);
        Assert.DoesNotContain("NotebookBot.Tray", coreAssemblyRefs);
        Assert.DoesNotContain("PresentationFramework", coreAssemblyRefs);
        Assert.DoesNotContain("System.Windows.Forms", coreAssemblyRefs);
        Assert.DoesNotContain("Microsoft.Extensions.Hosting", coreAssemblyRefs);

        var serviceAssemblyRefs = typeof(ConfiguracaoServicoNotebookBot).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray();
        Assert.Contains("NotebookBot.Core", serviceAssemblyRefs);
        Assert.DoesNotContain("NotebookBot.Tray", serviceAssemblyRefs);
        Assert.DoesNotContain("PresentationFramework", serviceAssemblyRefs);

        var trayAssemblyRefs = typeof(ConfiguracaoBandejaNotebookBot).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray();
        Assert.Contains("NotebookBot.Core", trayAssemblyRefs);
        Assert.DoesNotContain("NotebookBot.Service", trayAssemblyRefs);
        Assert.DoesNotContain("Microsoft.Extensions.Hosting.WindowsServices", trayAssemblyRefs);

        var trayExportedTypes = typeof(ConfiguracaoBandejaNotebookBot).Assembly.GetExportedTypes().Select(t => t.Name).ToArray();
        Assert.DoesNotContain("DespachanteAcoesSessaoSimulado", trayExportedTypes);
        Assert.DoesNotContain(
            typeof(ConfiguracaoBandejaNotebookBot).Assembly.GetTypes(),
            t => string.Equals(t.Name, "DespachanteAcoesSessaoSimulado", StringComparison.Ordinal));
    }

    [Fact]
    public void RegraD17_CodigoFonteEmSrcNaoContemComandoLigarOuWakeOnLan()
    {
        var raiz = LocalizarRaizRepositorio();
        var pastaSrc = Path.Combine(raiz, "src");
        var extensoes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".cs", ".csproj", ".xaml" };
        string[] termosProibidos =
        [
            "/" + "ligar",
            "wake" + "onlan",
            "wake-on-" + "lan",
            "magic" + "packet"
        ];

        var arquivos = Directory
            .EnumerateFiles(pastaSrc, "*.*", SearchOption.AllDirectories)
            .Where(caminho =>
                extensoes.Contains(Path.GetExtension(caminho))
                && !caminho.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                && !caminho.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.NotEmpty(arquivos);

        foreach (var arquivo in arquivos)
        {
            var conteudo = File.ReadAllText(arquivo);
            foreach (var termo in termosProibidos)
            {
                Assert.False(
                    conteudo.Contains(termo, StringComparison.OrdinalIgnoreCase),
                    $"Termo proibido por D17 encontrado em {arquivo}: {termo}");
            }
        }
    }

    [Fact]
    public void ServiceDI_ResolveNucleoEWorkerIsoladosSemIniciarServicoOuRede()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AdicionarServicosNotebookBot();

        using var provider = services.BuildServiceProvider();

        var relogio = provider.GetRequiredService<IRelogio>();
        var avaliador = provider.GetRequiredService<AvaliadorExpiracaoComandos>();
        var hostedServices = provider.GetServices<IHostedService>().ToArray();

        Assert.IsType<RelogioSistema>(relogio);
        Assert.NotNull(avaliador);
        Assert.Contains(hostedServices, s => s is NotebookBotWorker);
    }

    [Fact]
    public void TrayDI_ResolveViewModelEmPtBrComIdentidadeNotebookBotSemAbrirJanelaReal()
    {
        using var provider = ConfiguracaoBandejaNotebookBot.ConstruirProvedorServicos();

        var viewModel = provider.GetRequiredService<PainelBandejaViewModel>();
        var avaliador = provider.GetRequiredService<AvaliadorExpiracaoComandos>();

        Assert.Equal("Notebook Bot", viewModel.Titulo);
        Assert.Equal("Abrir painel", viewModel.TextoAbrirPainel);
        Assert.Equal("Sair", viewModel.TextoSair);
        Assert.False(string.IsNullOrWhiteSpace(viewModel.EstadoServico));
        Assert.NotNull(avaliador);
    }

    [Fact]
    public void PersistenciaAtomica_NenhumFileMoveForaDoEscritorAtomicoExcetoQuarentenasDeLeitura()
    {
        var raiz = LocalizarRaizRepositorio();
        var pastaCore = Path.Combine(raiz, "src", "NotebookBot.Core");
        var regexFileMove = new Regex(@"\bFile\.Move\s*\(", RegexOptions.CultureInvariant);
        var regexOverwrite = new Regex(@"\bFile\.Move\s*\([^;]*overwrite\s*:\s*true", RegexOptions.CultureInvariant);

        // Apenas os dois movimentos de quarentena no caminho de leitura (sem overwrite) permanecem fora do escritor atômico.
        var arquivosQuarentenaPermitidos = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Automacoes/RepositorioAgendamentosProtegidos.cs",
            "Historico/EstadoAvisos.cs"
        };

        var arquivosCore = Directory
            .EnumerateFiles(pastaCore, "*.cs", SearchOption.AllDirectories)
            .Where(caminho =>
                !caminho.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                && !caminho.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.NotEmpty(arquivosCore);

        foreach (var arquivo in arquivosCore)
        {
            var relativo = Path.GetRelativePath(pastaCore, arquivo).Replace('\\', '/');
            var conteudo = File.ReadAllText(arquivo);
            var chamadasFileMove = regexFileMove.Matches(conteudo).Count;

            if (string.Equals(relativo, "Seguranca/EscritorArquivoAtomicoRestrito.cs", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal(2, chamadasFileMove);
                Assert.Equal(2, regexOverwrite.Matches(conteudo).Count);
                continue;
            }

            Assert.False(
                regexOverwrite.IsMatch(conteudo),
                $"Chamada direta a File.Move(..., overwrite: true) proibida em {relativo}; utilize EscritorArquivoAtomicoRestrito.");

            if (arquivosQuarentenaPermitidos.Contains(relativo))
            {
                Assert.True(
                    chamadasFileMove <= 1,
                    $"Esperada no máximo 1 chamada File.Move (quarentena) em {relativo}, mas foram encontradas {chamadasFileMove}.");
                continue;
            }

            Assert.True(
                chamadasFileMove == 0,
                $"Chamada direta a File.Move proibida em {relativo}; utilize EscritorArquivoAtomicoRestrito.");
        }

        string[] repositoriosMigrados =
        [
            "Aplicativos/RepositorioEstadoAplicativos.cs",
            "Automacoes/RepositorioAgendamentosProtegidos.cs",
            "Energia/RepositorioEstadoModosEnergia.cs",
            "Historico/ConfiguracaoHistorico.cs",
            "Historico/EstadoAvisos.cs",
            "Historico/RepositorioHeartbeatAvisos.cs",
            "Seguranca/CofreCredenciaisDpapi.cs",
            "Seguranca/RepositorioConfiguracaoSegura.cs",
            "Telegram/Painel/RepositorioPainelTelegram.cs",
            "Telegram/RepositorioControleUpdatesTelegram.cs",
            "Telegram/RepositorioOffsetsTelegram.cs"
        ];

        foreach (var relativo in repositoriosMigrados)
        {
            var caminho = Path.Combine(pastaCore, relativo.Replace('/', Path.DirectorySeparatorChar));
            var conteudo = File.ReadAllText(caminho);
            Assert.Contains("EscritorArquivoAtomicoRestrito.GravarAtomicamente", conteudo, StringComparison.Ordinal);
        }
    }

    private static string LocalizarRaizRepositorio()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NotebookBot.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Não foi possível localizar NotebookBot.sln a partir do diretório de testes.");
    }

    private static string[] ObterReferenciasDeProjeto(string csprojPath)
    {
        var doc = XDocument.Load(csprojPath);
        return doc.Descendants()
            .Where(e => e.Name.LocalName == "ProjectReference")
            .Select(e => e.Attribute("Include")?.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => Path.GetFileName(v!))
            .OrderBy(v => v, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
