using System.Collections;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Xml.Linq;
using NotebookBot.Core;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;
using NotebookBot.Core.Telegram;
using NotebookBot.Tray;
using NotebookBot.Tray.Painel;
using NotebookBot.Tray.Painel.ViewModels;
using NotebookBot.Tray.Temas;
using NotebookBot.Tray.Views;
using Xunit;

namespace NotebookBot.Tests;

public sealed class N8InterfaceWpfTests
{
    private static readonly DateTimeOffset InicioUtc = new(2026, 12, 13, 14, 32, 0, TimeSpan.Zero);

    private static readonly string[] SuperficiesTexto =
    [
        "PincelCartao",
        "PincelSuperficie",
        "PincelFundoJanela",
    ];

    private static readonly string[] PinceisTextoBase =
    [
        "PincelTexto",
        "PincelTextoSecundario",
        "PincelAmbarTexto",
        "PincelVermelho",
        "PincelAzul",
        "PincelRoxo",
    ];

    private static readonly string[] ArquivosViewsWpf =
    [
        "ConfiguracoesView.xaml",
        "JanelaPrincipalView.xaml",
        "PaginaGenericaView.xaml",
        "PainelCompactoView.xaml",
    ];

    private static readonly HashSet<string> ControlesInterativosXaml = new(StringComparer.Ordinal)
    {
        "Button",
        "ComboBox",
        "TextBox",
        "PasswordBox",
        "ListBox",
        "CheckBox",
        "RadioButton",
    };

    private static readonly HashSet<string> ControlesEntradaFormulario = new(StringComparer.Ordinal)
    {
        "ComboBox",
        "TextBox",
        "PasswordBox",
    };

    [Fact]
    public async Task IndicadorNulo_MostraTracoComDicaIndisponivel()
    {
        var cliente = new ClienteFalso(_ => Task.FromResult(CriarPainel(cpu: null)));
        var (janela, _) = CriarJanela(cliente, new TemporizadorFalso());

        await janela.AtualizarAsync();

        janela.SelecionarPagina("monitoramento");
        var monitoramento = janela.Paginas.Single(p => p.Id == "monitoramento");
        var cpu = monitoramento.Cartoes.Single(c => c.Titulo == "CPU");
        Assert.Equal("—", cpu.Valor);
        Assert.Equal("Indisponível", cpu.Dica);
        Assert.Equal("—", Formatacao.Numero(null, "0", "%"));
    }

    [Fact]
    public async Task AcaoDeEnergiaSemConfirmacao_NaoChamaOCliente()
    {
        var cliente = new ClienteFalso();
        var confirmador = new ConfirmadorFalso(resposta: false);
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), confirmador);

        var resultado = await contexto.ExecutarComConfirmacaoAsync(AcaoPainel.IniciarDesligamento, null, "Desligar", "Confirmar?");

        Assert.Null(resultado);
        Assert.Equal(1, confirmador.Perguntas);
        Assert.Empty(cliente.Solicitacoes);
    }

    [Fact]
    public async Task AcaoDeEnergiaComConfirmacao_EnviaConfirmadoLocalmenteVerdadeiro()
    {
        var cliente = new ClienteFalso();
        var confirmador = new ConfirmadorFalso(resposta: true);
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), confirmador);

        var resultado = await contexto.ExecutarComConfirmacaoAsync(AcaoPainel.IniciarReinicio, null, "Reiniciar", "Confirmar?");

        Assert.NotNull(resultado);
        var solicitacao = Assert.Single(cliente.Solicitacoes);
        Assert.Equal(AcaoPainel.IniciarReinicio, solicitacao.Acao);
        Assert.True(solicitacao.ConfirmadoLocalmente);
        Assert.Equal(InicioUtc, solicitacao.SolicitadoEmUtc);
    }

    [Fact]
    public async Task BotaoDeEnergiaDaPagina_SemConfirmacao_NaoEnviaComando()
    {
        var cliente = new ClienteFalso();
        var (janela, _) = CriarJanela(cliente, new TemporizadorFalso(), new ConfirmadorFalso(resposta: false));
        await janela.AtualizarAsync();

        janela.SelecionarPagina("energia");
        var energia = janela.Paginas.Single(p => p.Id == "energia");
        var suspender = energia.Acoes.Single(a => a.Texto == "Suspender");
        suspender.Comando.Execute(null);

        Assert.Empty(cliente.Solicitacoes);
    }

    [Fact]
    public async Task ExcecaoDeIpc_LevaASemContato_SemLancar()
    {
        var cliente = new ClienteFalso(_ => throw new InvalidOperationException("IPC caído"));
        var (janela, contexto) = CriarJanela(cliente, new TemporizadorFalso());

        await janela.AtualizarAsync();
        Assert.True(janela.SemContato);
        Assert.Equal(EstadoIconeBandeja.SemContato, contexto.EstadoIcone);

        var clienteAsync = new ClienteFalso(_ => Task.FromException<PainelServicoIpc>(new IOException("pipe fechado")));
        var (janelaAsync, contextoAsync) = CriarJanela(clienteAsync, new TemporizadorFalso());
        await janelaAsync.AtualizarAsync();
        Assert.True(janelaAsync.SemContato);
        Assert.Equal(EstadoIconeBandeja.SemContato, contextoAsync.EstadoIcone);
    }

    [Fact]
    public async Task ChamadaSemResposta_ExpiraNoTempoLimite()
    {
        var cliente = new ClienteFalso(_ => new TaskCompletionSource<PainelServicoIpc>().Task);
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), new ConfirmadorFalso(false), TimeSpan.FromMilliseconds(50));

        var painel = await contexto.ObterPainelAsync();

        Assert.Null(painel);
        Assert.Equal(EstadoIconeBandeja.SemContato, contexto.EstadoIcone);
    }

    [Fact]
    public void TemporizadorDeCincoSegundos_SoComJanelaVisivel()
    {
        var temporizador = new TemporizadorFalso();
        var cliente = new ClienteFalso();
        var (janela, _) = CriarJanela(cliente, temporizador);

        janela.DefinirJanelaVisivel(false);
        Assert.Empty(temporizador.Intervalos);

        janela.DefinirJanelaVisivel(true);
        Assert.Equal(new[] { TimeSpan.FromSeconds(5) }, temporizador.Intervalos);
        Assert.Equal(1, cliente.ChamadasObter);

        temporizador.Disparar();
        Assert.Equal(2, cliente.ChamadasObter);

        janela.DefinirJanelaVisivel(false);
        Assert.Equal(1, temporizador.Paradas);
    }

    [Fact]
    public void PainelInvalidado_ComJanelaOculta_NaoBuscaOPainel()
    {
        var cliente = new ClienteFalso();
        var (janela, _) = CriarJanela(cliente, new TemporizadorFalso());

        cliente.Invalidar();
        Assert.Equal(0, cliente.ChamadasObter);

        janela.DefinirJanelaVisivel(true);
        var antes = cliente.ChamadasObter;
        cliente.Invalidar();
        Assert.Equal(antes + 1, cliente.ChamadasObter);
    }

    [Fact]
    public void TrocaDeTema_TresDicionariosTemAsMesmasChaves()
    {
        RodarEmSta(() =>
        {
            var listas = Enum.GetValues<TemaAplicativo>()
                .Select(tema => LerTema(tema).Keys.Cast<object>().Select(k => k.ToString()!).OrderBy(k => k, StringComparer.Ordinal).ToArray())
                .ToList();

            Assert.Equal(3, listas.Count);
            Assert.Equal(listas[0], listas[1]);
            Assert.Equal(listas[0], listas[2]);
            Assert.Contains("PincelDestaque", listas[0]);
            Assert.Contains("PincelDestaqueTexto", listas[0]);
            Assert.Contains("PincelFundoDestaque", listas[0]);
        });
    }

    [Fact]
    public void DestaqueDeAcento_SobrepoeAsTresChavesDeDestaque()
    {
        RodarEmSta(() =>
        {
            foreach (var tema in Enum.GetValues<TemaAplicativo>())
            {
                var destaque = GerenciadorTemas.CriarDicionarioDestaque(tema, AcentoDestaque.Roxo);
                Assert.Contains("PincelDestaque", destaque.Keys.Cast<object>().Select(k => k.ToString()));
                Assert.Contains("PincelDestaqueTexto", destaque.Keys.Cast<object>().Select(k => k.ToString()));
                Assert.Contains("PincelFundoDestaque", destaque.Keys.Cast<object>().Select(k => k.ToString()));
            }
        });
    }

    [Fact]
    public void PreferenciasDeTema_SaoGravadasEmPastaTemporaria()
    {
        var pasta = Path.Combine(Path.GetTempPath(), "nb-n8-" + Guid.NewGuid().ToString("N"));
        var caminho = Path.Combine(pasta, "bandeja.json");
        try
        {
            var gerenciador = new GerenciadorTemas(caminho);
            Assert.Equal(PreferenciasTema.Padrao, gerenciador.Carregar());

            gerenciador.Salvar(new PreferenciasTema(TemaAplicativo.Claro, AcentoDestaque.Roxo));

            Assert.True(File.Exists(caminho));
            Assert.Equal(new PreferenciasTema(TemaAplicativo.Claro, AcentoDestaque.Roxo), new GerenciadorTemas(caminho).Carregar());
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
    public void CoresDeTexto_TemContrasteAANosTresTemas()
    {
        RodarEmSta(() =>
        {
            foreach (var tema in Enum.GetValues<TemaAplicativo>())
            {
                var basico = LerTema(tema);
                foreach (var chaveSuperficie in SuperficiesTexto)
                {
                    var superficie = CorDo(basico, chaveSuperficie);
                    foreach (var chaveTexto in PinceisTextoBase)
                    {
                        var contraste = Contraste(CorDo(basico, chaveTexto), superficie);
                        Assert.True(
                            contraste >= 4.5,
                            $"{chaveTexto} em {tema} sobre {chaveSuperficie}: {contraste:0.00}:1 (< 4.5:1)");
                    }
                }

                foreach (var acento in GerenciadorTemas.AcentosDisponiveis)
                {
                    var destaque = GerenciadorTemas.CriarDicionarioDestaque(tema, acento);
                    var texto = CorDo(destaque, "PincelDestaqueTexto");
                    var fundoDestaque = CorDo(destaque, "PincelFundoDestaque");

                    var contrasteDestaque = Contraste(texto, fundoDestaque);
                    Assert.True(
                        contrasteDestaque >= 4.5,
                        $"Destaque {acento} em {tema} sobre PincelFundoDestaque: {contrasteDestaque:0.00}:1 (< 4.5:1)");

                    foreach (var chaveSuperficie in SuperficiesTexto)
                    {
                        var superficie = CorDo(basico, chaveSuperficie);
                        var contraste = Contraste(texto, superficie);
                        Assert.True(
                            contraste >= 4.5,
                            $"Destaque {acento} em {tema} sobre {chaveSuperficie}: {contraste:0.00}:1 (< 4.5:1)");
                    }
                }
            }
        });
    }

    [Fact]
    public void ViewsWpf_ControlesInterativosExpoemAutomationPropertiesELabels()
    {
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        var totalInterativos = 0;

        foreach (var arquivo in ArquivosViewsWpf)
        {
            var documento = XDocument.Load(CaminhoView(arquivo));
            var nomesElementos = documento.Descendants()
                .Select(e => e.Attribute(xNs + "Name")?.Value)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .ToHashSet(StringComparer.Ordinal);

            var interativos = documento.Descendants()
                .Where(e => ControlesInterativosXaml.Contains(e.Name.LocalName))
                .ToList();
            totalInterativos += interativos.Count;

            foreach (var controle in interativos)
            {
                var nomeAcessivel = controle.Attribute("AutomationProperties.Name")?.Value;
                Assert.False(
                    string.IsNullOrWhiteSpace(nomeAcessivel),
                    $"Controle <{controle.Name.LocalName}> sem AutomationProperties.Name em {arquivo}.");

                if (ControlesEntradaFormulario.Contains(controle.Name.LocalName))
                {
                    var labeledBy = controle.Attribute("AutomationProperties.LabeledBy")?.Value;
                    Assert.False(
                        string.IsNullOrWhiteSpace(labeledBy),
                        $"Campo <{controle.Name.LocalName}> sem AutomationProperties.LabeledBy em {arquivo}.");

                    var correspondencia = Regex.Match(labeledBy!, @"ElementName=(\w+)");
                    Assert.True(
                        correspondencia.Success && nomesElementos.Contains(correspondencia.Groups[1].Value),
                        $"AutomationProperties.LabeledBy '{labeledBy}' não aponta para um x:Name válido em {arquivo}.");
                }
            }

            var textBlocksDeIcone = documento.Descendants()
                .Where(e => e.Name.LocalName == "TextBlock"
                            && string.Equals(e.Attribute("Text")?.Value, "{Binding Icone}", StringComparison.Ordinal))
                .ToList();
            Assert.Empty(textBlocksDeIcone);
        }

        Assert.Equal(35, totalInterativos);
    }

    [Fact]
    public void ComumXaml_TemplatesPersonalizadosPossuemGatilhoDeFocoDeTeclado()
    {
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        var documento = XDocument.Load(CaminhoRecurso("Comum.xaml"));
        var estilos = documento.Root!.Elements()
            .Where(e => e.Name.LocalName == "Style")
            .ToList();

        var alvosObrigatorios = new (string Descricao, Func<XElement, bool> Predicado)[]
        {
            ("EstiloBotao", e => string.Equals(e.Attribute(xNs + "Key")?.Value, "EstiloBotao", StringComparison.Ordinal)),
            ("EstiloItemMenu", e => string.Equals(e.Attribute(xNs + "Key")?.Value, "EstiloItemMenu", StringComparison.Ordinal)),
            ("TextBox", e => e.Attribute(xNs + "Key") is null && string.Equals(e.Attribute("TargetType")?.Value, "TextBox", StringComparison.Ordinal)),
            ("PasswordBox", e => e.Attribute(xNs + "Key") is null && string.Equals(e.Attribute("TargetType")?.Value, "PasswordBox", StringComparison.Ordinal)),
            ("CheckBox", e => e.Attribute(xNs + "Key") is null && string.Equals(e.Attribute("TargetType")?.Value, "CheckBox", StringComparison.Ordinal)),
            ("RadioButton", e => e.Attribute(xNs + "Key") is null && string.Equals(e.Attribute("TargetType")?.Value, "RadioButton", StringComparison.Ordinal)),
            ("ComboBox", e => e.Attribute(xNs + "Key") is null && string.Equals(e.Attribute("TargetType")?.Value, "ComboBox", StringComparison.Ordinal)),
        };

        foreach (var (descricao, predicado) in alvosObrigatorios)
        {
            var estilo = estilos.Single(predicado);
            var gatilhosFoco = estilo.Descendants()
                .Where(e => e.Name.LocalName == "Trigger"
                            && string.Equals(e.Attribute("Value")?.Value, "True", StringComparison.Ordinal)
                            && (string.Equals(e.Attribute("Property")?.Value, "IsKeyboardFocused", StringComparison.Ordinal)
                                || string.Equals(e.Attribute("Property")?.Value, "IsKeyboardFocusWithin", StringComparison.Ordinal)))
                .ToList();

            Assert.NotEmpty(gatilhosFoco);
            Assert.Contains(
                gatilhosFoco.SelectMany(g => g.Elements().Where(s => s.Name.LocalName == "Setter")),
                s => s.Attribute("Value")?.Value.Contains("PincelDestaque", StringComparison.Ordinal) == true);
        }
    }

    [Fact]
    public void ControlesDesenho_AutomationPeersExpoemNomesValoresEOcultamIconeDecorativo()
    {
        RodarEmSta(() =>
        {
            var grafico = new ControleGrafico
            {
                Valores = [18.0, null, 42.0, 24.0],
                Unidade = "%",
            };
            AutomationProperties.SetName(grafico, "CPU");
            var peerGrafico = UIElementAutomationPeer.CreatePeerForElement(grafico);
            Assert.NotNull(peerGrafico);
            Assert.True(peerGrafico!.IsControlElement());
            var nomeGrafico = peerGrafico.GetName();
            Assert.Contains("CPU", nomeGrafico, StringComparison.Ordinal);
            Assert.Contains("24%", nomeGrafico, StringComparison.Ordinal);
            Assert.Contains("18%", nomeGrafico, StringComparison.Ordinal);
            Assert.Contains("42%", nomeGrafico, StringComparison.Ordinal);

            var provedorGrafico = Assert.IsAssignableFrom<IValueProvider>(peerGrafico.GetPattern(PatternInterface.Value));
            Assert.True(provedorGrafico.IsReadOnly);
            Assert.Contains("24%", provedorGrafico.Value, StringComparison.Ordinal);

            var graficoVazio = new ControleGrafico { Valores = [null, null], Unidade = "%" };
            var peerGraficoVazio = UIElementAutomationPeer.CreatePeerForElement(graficoVazio);
            Assert.NotNull(peerGraficoVazio);
            Assert.Contains("sem dados", peerGraficoVazio!.GetName(), StringComparison.OrdinalIgnoreCase);

            var barra = new ControleBarraProgresso { Fracao = 0.82 };
            AutomationProperties.SetName(barra, "Bateria (tomada)");
            var peerBarra = UIElementAutomationPeer.CreatePeerForElement(barra);
            Assert.NotNull(peerBarra);
            Assert.Equal(AutomationControlType.ProgressBar, peerBarra!.GetAutomationControlType());
            Assert.Contains("Bateria (tomada)", peerBarra.GetName(), StringComparison.Ordinal);
            Assert.Contains("82%", peerBarra.GetName(), StringComparison.Ordinal);

            var provedorBarra = Assert.IsAssignableFrom<IRangeValueProvider>(peerBarra.GetPattern(PatternInterface.RangeValue));
            Assert.True(provedorBarra.IsReadOnly);
            Assert.Equal(0, provedorBarra.Minimum);
            Assert.Equal(100, provedorBarra.Maximum);
            Assert.Equal(82.0, provedorBarra.Value);

            var icone = new IconeDecorativo { Text = Iconografia.Cpu };
            var peerIcone = UIElementAutomationPeer.CreatePeerForElement(icone);
            Assert.NotNull(peerIcone);
            Assert.False(peerIcone!.IsControlElement());
            Assert.False(peerIcone.IsContentElement());
            Assert.Equal(string.Empty, peerIcone.GetName());
        });
    }

    [Fact]
    public void EstadoDoIcone_TemTituloECorParaCadaEstado()
    {
        var estados = Enum.GetValues<EstadoIconeBandeja>();
        Assert.Equal(4, estados.Length);

        foreach (var estado in estados)
        {
            Assert.False(string.IsNullOrWhiteSpace(ApresentacaoIconeBandeja.Titulo(estado)));
            using var icone = IconeBandejaDesenhador.Criar(estado);
            Assert.NotNull(icone);
        }

        var cores = estados.Select(ApresentacaoIconeBandeja.CorHex).ToArray();
        Assert.Equal(4, cores.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal("Sem contato / Erro", ApresentacaoIconeBandeja.Titulo(EstadoIconeBandeja.SemContato));
    }

    [Fact]
    public async Task NenhumTextoVisivel_ContemLigar()
    {
        var relogio = new RelogioFalso(InicioUtc);
        var fonte = new FontePainelDemonstracao(relogio);
        var (janela, contexto) = CriarJanela(fonte, new TemporizadorFalso(), relogio: relogio, demonstracao: true);
        await janela.AtualizarAsync();

        var compacto = new PainelCompactoViewModel(contexto);
        await compacto.AtualizarAsync();

        var textos = new List<string>();
        ColetarTextos(janela, textos, 0);
        ColetarTextos(compacto, textos, 0);
        foreach (var pagina in janela.Paginas)
        {
            janela.PaginaSelecionada = pagina;
        }

        ColetarTextos(janela.Paginas, textos, 0);

        Assert.NotEmpty(textos);
        Assert.DoesNotContain(textos, t => t.Contains("/ligar", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DadosDeDemonstracao_IdentificamAFonteComoFicticia()
    {
        var fonte = new FontePainelDemonstracao(new RelogioFalso(InicioUtc));
        var painel = await fonte.ObterPainelAsync(CancellationToken.None);

        Assert.Equal("Notebook de demonstração", painel.NomeDispositivo);
        Assert.Contains(painel.Indicadores, i => i.Valor is null && i.Origem == OrigemValor.Indisponivel);
        Assert.All(painel.SeriesUltimaHora, s => Assert.Equal(60, s.Pontos.Count));
    }

    [Theory]
    [InlineData(OrigemValor.Medido, "Medido")]
    [InlineData(OrigemValor.Estimado, "Estimado")]
    [InlineData(OrigemValor.Indisponivel, "Indisponível")]
    public void RotuloDeOrigem_AcompanhaOOrigemValorDoIndicador(OrigemValor origem, string esperado)
    {
        var indicador = new IndicadorPainel("chave", "Indicador", 1.5, "kWh", origem, null);

        Assert.Equal(esperado, Formatacao.Origem(origem));
        Assert.Equal(esperado, Formatacao.Dica(indicador));
    }

    [Fact]
    public async Task CartoesDeConsumoECusto_NaoAfirmamMedicaoQuandoAOrigemEhEstimado()
    {
        var consumo = new IndicadorPainel(ContratoPainel.ChaveConsumoHojeKwh, "Consumo de hoje", 1.42, "kWh", OrigemValor.Estimado, null);
        var custo = new IndicadorPainel(ContratoPainel.ChaveCustoHoje, "Custo estimado de hoje", 1.18, "R$", OrigemValor.Estimado, null);
        var cliente = new ClienteFalso(_ => Task.FromResult(CriarPainel(adicionais: [consumo, custo])));
        var (janela, _) = CriarJanela(cliente, new TemporizadorFalso());

        await janela.AtualizarAsync();

        janela.SelecionarPagina("historico");
        var historico = janela.Paginas.Single(p => p.Id == "historico");
        Assert.Equal("Estimado", historico.Cartoes.Single(c => c.Titulo == "Consumo de hoje").Dica);
        Assert.Equal("Estimado", historico.Cartoes.Single(c => c.Titulo == "Custo estimado").Dica);
        janela.SelecionarPagina("energia");
        Assert.Equal("Estimado", janela.Paginas.Single(p => p.Id == "energia").Cartoes.Single(c => c.Titulo == "Consumo hoje").Dica);

        foreach (var pagina in janela.Paginas)
        {
            janela.PaginaSelecionada = pagina;
            foreach (var cartao in pagina.Cartoes.Where(c => c.Dica != "Medido"))
            {
                var texto = $"{cartao.Titulo} {cartao.Detalhe}";
                Assert.DoesNotContain("Medição", texto);
                Assert.DoesNotContain("Medido", texto);
            }
        }
    }

    [Fact]
    public async Task SemContato_SemNenhumPainel_MostraMensagemDeSemPainel()
    {
        var cliente = new ClienteFalso(_ => throw new InvalidOperationException("IPC caído"));
        var (janela, _) = CriarJanela(cliente, new TemporizadorFalso());

        await janela.AtualizarAsync();

        Assert.True(janela.SemContato);
        Assert.False(janela.PossuiPainelAnterior);
        Assert.True(janela.SemPainelNenhum);
        Assert.False(janela.MostrarBannerSemContato);
        Assert.Equal("Ainda não recebemos dados do serviço. Verifique se o serviço Notebook Bot está em execução.", janela.TextoSemPainel);
        Assert.Equal(janela.TextoSemPainel, janela.TextoSemContato);
        Assert.DoesNotContain("último estado", janela.TextoSemContato, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SemContato_ComPainelAnterior_MostraUltimoEstadoEHorario()
    {
        var relogio = new RelogioFalso(InicioUtc);
        var falhar = false;
        var cliente = new ClienteFalso(_ => falhar
            ? throw new InvalidOperationException("IPC caído")
            : Task.FromResult(CriarPainel()));
        var (janela, _) = CriarJanela(cliente, new TemporizadorFalso(), relogio: relogio);

        await janela.AtualizarAsync();
        Assert.False(janela.SemContato);

        falhar = true;
        relogio.DefinirUtc(InicioUtc.AddMinutes(3));
        await janela.AtualizarAsync();

        Assert.True(janela.SemContato);
        Assert.True(janela.PossuiPainelAnterior);
        Assert.False(janela.SemPainelNenhum);
        Assert.True(janela.MostrarBannerSemContato);
        Assert.StartsWith($"Último estado recebido às {Formatacao.Hora(InicioUtc)}", janela.TextoSemContato);
        Assert.DoesNotContain("Ainda não recebemos", janela.TextoSemContato);
        Assert.NotEmpty(janela.Paginas.Single(p => p.Id == "visao-geral").Cartoes);
    }

    [Fact]
    public async Task GraficoDeConsumo_LegendaMostraOUltimoValorEAsLacunas()
    {
        var pontos = new[]
        {
            new PontoSeriePainel(InicioUtc.AddMinutes(-2), 10.0),
            new PontoSeriePainel(InicioUtc.AddMinutes(-1), null),
            new PontoSeriePainel(InicioUtc, 11.4),
        };
        var serie = new SeriePainel(MetricaHistorico.PotenciaWatts, "Potência", "W", pontos);
        var cliente = new ClienteFalso(_ => Task.FromResult(CriarPainel(series: [serie])));
        var (janela, _) = CriarJanela(cliente, new TemporizadorFalso());
        await janela.AtualizarAsync();

        var grafico = janela.Paginas.Single(p => p.Id == "visao-geral").Graficos.Single();
        Assert.Equal("agora 11,4 W", grafico.ValorAtual);
        Assert.Equal(pontos.Select(p => p.Valor).ToArray(), grafico.Valores.ToArray());
        Assert.Equal(pontos.Select(p => p.InstanteUtc).ToArray(), grafico.Instantes!.ToArray());
        Assert.Null(grafico.Valores[1]);
    }

    [Fact]
    public void ControlesPadrao_TemEstiloNoTemaNosTresTemas()
    {
        RodarEmSta(() =>
        {
            // Comum.xaml usa conversores do NotebookBot.Tray, que o XamlReader não resolve daqui: confere-se o texto.
            var comumTexto = File.ReadAllText(CaminhoRecurso("Comum.xaml"));
            foreach (var tipo in new[]
            {
                "Button", "ComboBox", "ComboBoxItem", "ScrollBar", "TextBox", "PasswordBox", "CheckBox", "RadioButton", "ToolTip",
            })
            {
                Assert.Contains($"<Style TargetType=\"{tipo}\"", comumTexto);
            }

            var tokens = Regex.Matches(comumTexto, "DynamicResource (Pincel\\w+)")
                .Select(m => m.Groups[1].Value)
                .Distinct()
                .ToArray();
            Assert.NotEmpty(tokens);
            foreach (var tema in Enum.GetValues<TemaAplicativo>())
            {
                var dicionario = LerTema(tema);
                foreach (var token in tokens)
                {
                    Assert.True(dicionario.Contains(token), $"Token {token} ausente no tema {tema}");
                }
            }
        });
    }

    [Fact]
    public async Task JanelaPrincipal_IniciaEmCarregandoInicial_SemPiscarSemContato_EDesabilitaAtualizarDuranteLeitura()
    {
        var primeiraLeitura = new TaskCompletionSource<PainelServicoIpc>();
        var segundaLeitura = new TaskCompletionSource<PainelServicoIpc>();
        var chamada = 0;
        var cliente = new ClienteFalso(_ => ++chamada == 1 ? primeiraLeitura.Task : segundaLeitura.Task);
        var (janela, _) = CriarJanela(cliente, new TemporizadorFalso());

        Assert.Equal(EstadoConexaoPainel.CarregandoInicial, janela.EstadoConexao);
        Assert.True(janela.CarregandoInicial);
        Assert.False(janela.SemContato);
        Assert.False(janela.SemPainelNenhum);
        Assert.True(janela.AtualizarCommand.CanExecute(null));

        var tarefaInicial = janela.AtualizarAsync();
        Assert.True(janela.EstaAtualizando);
        Assert.Equal(EstadoConexaoPainel.CarregandoInicial, janela.EstadoConexao);
        Assert.False(janela.SemPainelNenhum);
        Assert.False(janela.AtualizarCommand.CanExecute(null));
        Assert.False(janela.TentarNovamenteCommand.CanExecute(null));

        primeiraLeitura.SetResult(CriarPainel());
        await tarefaInicial;

        Assert.Equal(EstadoConexaoPainel.Conectado, janela.EstadoConexao);
        Assert.False(janela.CarregandoInicial);
        Assert.False(janela.SemContato);
        Assert.False(janela.EstaAtualizando);
        Assert.True(janela.AtualizarCommand.CanExecute(null));

        var tarefaAtualizacao = janela.AtualizarAsync();
        Assert.Equal(EstadoConexaoPainel.Atualizando, janela.EstadoConexao);
        Assert.True(janela.EstaAtualizando);
        Assert.False(janela.AtualizarCommand.CanExecute(null));

        segundaLeitura.SetResult(CriarPainel());
        await tarefaAtualizacao;

        Assert.Equal(EstadoConexaoPainel.Conectado, janela.EstadoConexao);
        Assert.False(janela.EstaAtualizando);
        Assert.True(janela.AtualizarCommand.CanExecute(null));
    }

    [Fact]
    public async Task NotificacoesEstruturadas_JanelaPrincipal_AplicaTomDescarteEAutoLimpezaDeSucesso()
    {
        var aceitar = false;
        var cliente = new ClienteFalso(
            executar: (s, _) => Task.FromResult(new ResultadoAcaoPainelIpc(
                s.IdSolicitacao,
                aceitar,
                aceitar ? "Ação executada com sucesso." : "Falha simulada no serviço.")));
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), new ConfirmadorFalso(false));
        var temas = new GerenciadorTemas(Path.Combine(Path.GetTempPath(), "nb-n8-" + Guid.NewGuid().ToString("N"), "bandeja.json"));
        using var janela = new JanelaPrincipalViewModel(
            contexto,
            new TemporizadorFalso(),
            temas,
            null,
            null,
            duracaoAutoLimpezaSucesso: TimeSpan.FromMilliseconds(40));

        await contexto.ExecutarAsync(AcaoPainel.ApagarTela);
        Assert.True(janela.MostrarMensagemAcao);
        Assert.Equal(TomNotificacaoPainel.Erro, janela.NotificacaoAcao?.Tom);
        Assert.Equal(Tons.Vermelho, janela.TomMensagemAcao);
        Assert.Equal("Falha simulada no serviço.", janela.MensagemAcao);

        await Task.Delay(80);
        Assert.True(janela.MostrarMensagemAcao);

        janela.DescartarMensagemCommand.Execute(null);
        Assert.False(janela.MostrarMensagemAcao);
        Assert.Equal(string.Empty, janela.MensagemAcao);

        await contexto.ExecutarComConfirmacaoAsync(AcaoPainel.IniciarDesligamento, null, "Desligar", "Confirmar?");
        Assert.Equal(TomNotificacaoPainel.Aviso, janela.NotificacaoAcao?.Tom);
        Assert.Equal(Tons.Ambar, janela.TomMensagemAcao);

        aceitar = true;
        await contexto.ExecutarAsync(AcaoPainel.ApagarTela);
        Assert.Equal(TomNotificacaoPainel.Sucesso, janela.NotificacaoAcao?.Tom);
        Assert.Equal(Tons.Destaque, janela.TomMensagemAcao);

        var limite = DateTime.UtcNow.AddSeconds(2);
        while (janela.MostrarMensagemAcao && DateTime.UtcNow < limite)
        {
            await Task.Delay(20);
        }

        Assert.False(janela.MostrarMensagemAcao);
    }

    [Fact]
    public async Task JanelaPrincipal_IgnoraNotificacoesTardiasAposDispose()
    {
        var filaUi = new Queue<Action>();
        var enfileirar = false;
        var cliente = new ClienteFalso(_ => Task.FromResult(CriarPainel()));
        var contexto = new ContextoPainel(
            cliente,
            new RelogioFalso(InicioUtc),
            new ConfirmadorFalso(true),
            despacharUi: acao =>
            {
                if (enfileirar)
                {
                    filaUi.Enqueue(acao);
                }
                else
                {
                    acao();
                }
            });
        var temas = new GerenciadorTemas(Path.Combine(Path.GetTempPath(), "nb-n8-" + Guid.NewGuid().ToString("N"), "bandeja.json"));
        var janela = new JanelaPrincipalViewModel(
            contexto,
            new TemporizadorFalso(),
            temas,
            null,
            null,
            duracaoAutoLimpezaSucesso: TimeSpan.FromMilliseconds(40));

        Assert.Equal(TimeSpan.FromSeconds(5), JanelaPrincipalViewModel.DuracaoAutoLimpezaSucesso);
        Assert.Equal(TimeSpan.FromSeconds(5), PainelCompactoViewModel.DuracaoAutoLimpezaSucesso);

        contexto.Informar("Ação concluída antes do dispose.", TomNotificacaoPainel.Sucesso);
        var notificacaoAntesDispose = janela.NotificacaoAcao;
        Assert.NotNull(notificacaoAntesDispose);
        Assert.Equal("Ação concluída antes do dispose.", janela.MensagemAcao);

        // Enfileira uma notificação antes do Dispose para simular callback tardio na thread da UI.
        enfileirar = true;
        contexto.Informar("Callback tardio na UI.", TomNotificacaoPainel.Erro);
        Assert.Single(filaUi);

        janela.Dispose();

        // Executa o callback que já estava na fila da UI após o Dispose.
        while (filaUi.Count > 0)
        {
            filaUi.Dequeue()();
        }

        // Publica uma nova notificação após o Dispose.
        enfileirar = false;
        contexto.Informar("Mensagem publicada após dispose.", TomNotificacaoPainel.Aviso);

        // Aguarda além da duração de auto-limpeza para garantir que o timer foi cancelado.
        await Task.Delay(80);

        Assert.Same(notificacaoAntesDispose, janela.NotificacaoAcao);
        Assert.Equal("Ação concluída antes do dispose.", janela.MensagemAcao);
    }

    [Fact]
    public async Task PainelCompacto_MostraBannerDeErro_PlaceholderOffline_EDesabilitaControlesQuandoSemContatoOuAtualizando()
    {
        var falharPainel = false;
        var leituraPendente = new TaskCompletionSource<PainelServicoIpc>();
        var usarPendente = true;
        var cliente = new ClienteFalso(
            obter: _ =>
            {
                if (usarPendente)
                {
                    return leituraPendente.Task;
                }

                return falharPainel
                    ? Task.FromException<PainelServicoIpc>(new IOException("pipe indisponível"))
                    : Task.FromResult(CriarPainel());
            },
            executar: (s, _) => Task.FromResult(new ResultadoAcaoPainelIpc(s.IdSolicitacao, false, "Falha ao executar ação rápida.")));
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), new ConfirmadorFalso(false));
        using var compacto = new PainelCompactoViewModel(contexto);

        Assert.Equal(EstadoConexaoPainel.CarregandoInicial, compacto.EstadoConexao);
        Assert.True(compacto.MostrarCarregando);
        Assert.False(compacto.MostrarPlaceholderSemContato);
        Assert.False(compacto.ApagarTelaCommand.CanExecute(null));
        Assert.False(compacto.PodeAlterarPerfil);

        var tarefa = compacto.AtualizarAsync();
        Assert.True(compacto.EstaAtualizando);
        Assert.False(compacto.AtualizarCommand.CanExecute(null));
        Assert.False(compacto.ApagarTelaCommand.CanExecute(null));
        Assert.False(compacto.PodeAlterarPerfil);

        leituraPendente.SetResult(CriarPainel());
        await tarefa;

        Assert.Equal(EstadoConexaoPainel.Conectado, compacto.EstadoConexao);
        Assert.False(compacto.EstaAtualizando);
        Assert.True(compacto.AtualizarCommand.CanExecute(null));
        Assert.True(compacto.ApagarTelaCommand.CanExecute(null));
        Assert.True(compacto.PodeAlterarPerfil);
        Assert.False(compacto.MostrarPlaceholderSemContato);

        await contexto.ExecutarAsync(AcaoPainel.ApagarTela);
        Assert.True(compacto.MostrarMensagemAcao);
        Assert.Equal(TomNotificacaoPainel.Erro, compacto.NotificacaoAcao?.Tom);
        Assert.Equal("Falha ao executar ação rápida.", compacto.MensagemAcao);

        compacto.DescartarMensagemCommand.Execute(null);
        Assert.False(compacto.MostrarMensagemAcao);

        usarPendente = false;
        falharPainel = true;
        await compacto.AtualizarAsync();

        Assert.Equal(EstadoConexaoPainel.SemContato, compacto.EstadoConexao);
        Assert.True(compacto.SemContato);
        Assert.Empty(compacto.Barras);
        Assert.True(compacto.MostrarPlaceholderSemContato);
        Assert.False(compacto.ApagarTelaCommand.CanExecute(null));
        Assert.False(compacto.PodeAlterarPerfil);

        var chamadasAntes = cliente.Solicitacoes.Count;
        compacto.PerfilSelecionadoId = "desempenho";
        Assert.Equal(chamadasAntes, cliente.Solicitacoes.Count);
    }

    [Fact]
    public async Task PaginaAutomacoes_CancelarAgendamento_ExigeConfirmacaoLocalAntesDeEnviarIpc()
    {
        var agendamento = new AgendamentoPainel("ag-1", "Desligar às 23:00", InicioUtc.AddHours(2), "Agendado", Cancelavel: true);
        var cliente = new ClienteFalso(_ => Task.FromResult(CriarPainel(agendamentos: [agendamento])));

        var confirmadorNegado = new ConfirmadorFalso(resposta: false);
        var (janelaNegada, _) = CriarJanela(cliente, new TemporizadorFalso(), confirmadorNegado);
        await janelaNegada.AtualizarAsync();

        janelaNegada.SelecionarPagina("automacoes");
        var automacoesNegada = janelaNegada.Paginas.Single(p => p.Id == "automacoes");
        var cancelarNegado = Assert.Single(automacoesNegada.Linhas).Primario;
        Assert.NotNull(cancelarNegado);
        cancelarNegado!.Comando.Execute(null);

        Assert.Equal(1, confirmadorNegado.Perguntas);
        Assert.Empty(cliente.Solicitacoes);
        Assert.Equal(TomNotificacaoPainel.Aviso, janelaNegada.NotificacaoAcao?.Tom);

        var confirmadorAceito = new ConfirmadorFalso(resposta: true);
        var (janelaAceita, _) = CriarJanela(cliente, new TemporizadorFalso(), confirmadorAceito);
        await janelaAceita.AtualizarAsync();

        janelaAceita.SelecionarPagina("automacoes");
        var automacoesAceita = janelaAceita.Paginas.Single(p => p.Id == "automacoes");
        var cancelarAceito = Assert.Single(automacoesAceita.Linhas).Primario;
        Assert.NotNull(cancelarAceito);
        cancelarAceito!.Comando.Execute(null);

        Assert.Equal(1, confirmadorAceito.Perguntas);
        var solicitacao = Assert.Single(cliente.Solicitacoes);
        Assert.Equal(AcaoPainel.CancelarAgendamento, solicitacao.Acao);
        Assert.Equal("ag-1", solicitacao.Argumento);
        Assert.True(solicitacao.ConfirmadoLocalmente);
    }

    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(TimeoutException))]
    [InlineData(typeof(OperationCanceledException))]
    [InlineData(typeof(InvalidOperationException))]
    public async Task Configuracoes_OperacoesVinculoOfflineOuFalha_NaoLancaEAtualizaMensagemOperacaoVinculo(Type tipoExcecao)
    {
        Exception CriarErro() => (Exception)Activator.CreateInstance(tipoExcecao, "falha ipc simulada")!;
        var relogio = new RelogioFalso(InicioUtc);
        var vinculo = new PainelBandejaViewModel(relogio);
        vinculo.AtualizarStatusVinculo(new StatusVinculoIpc(
            PossuiTokenConfigurado: true,
            BotId: 999,
            BotUsername: "notebook_bot",
            PossuiProprietarioVinculado: false,
            ProprietarioUserId: null,
            ProprietarioUsername: null,
            VersaoSessao: 1,
            PossuiDesafioAtivo: true,
            DesafioExpiraEmUtc: InicioUtc.AddMinutes(5),
            SolicitacaoPendente: new SolicitacaoVinculoPendente(Guid.NewGuid(), 123456, "usuario", "Usuario", InicioUtc, InicioUtc.AddMinutes(5), EhTrocaProprietario: false)));

        var clienteVinculo = new ClienteVinculoFalso(
            gerar: _ => Task.FromException<DesafioVinculoGeradoIpc>(CriarErro()),
            confirmar: (_, _, _) => Task.FromException<ResultadoOperacaoVinculoIpc>(CriarErro()),
            rejeitar: (_, _) => Task.FromException<ResultadoOperacaoVinculoIpc>(CriarErro()),
            rotacionar: (_, _) => Task.FromException<ResultadoOperacaoVinculoIpc>(CriarErro()));
        var contexto = new ContextoPainel(new ClienteFalso(), relogio, new ConfirmadorFalso(false));
        var temas = new GerenciadorTemas(Path.Combine(Path.GetTempPath(), "nb-n8-" + Guid.NewGuid().ToString("N"), "bandeja.json"));
        using var pagina = new PaginaConfiguracoesViewModel(contexto, temas, vinculo, clienteVinculo);

        Assert.False(await pagina.GerarDesafioVinculoAsync());
        Assert.Contains("Não foi possível gerar o código de vínculo", vinculo.MensagemOperacaoVinculo);

        Assert.False(await pagina.ConfirmarVinculoAsync());
        Assert.Contains("Não foi possível confirmar o vínculo do Telegram", vinculo.MensagemOperacaoVinculo);

        Assert.False(await pagina.RejeitarVinculoAsync());
        Assert.Contains("Não foi possível rejeitar a solicitação de vínculo", vinculo.MensagemOperacaoVinculo);

        var entradaLimpa = false;
        Assert.False(await pagina.RotacionarTokenAsync("123456:TOKEN_SECRETO_TESTE", () => entradaLimpa = true));
        Assert.False(entradaLimpa);
        Assert.Contains("Não foi possível rotacionar o token do bot", vinculo.MensagemOperacaoVinculo);
        Assert.DoesNotContain("TOKEN_SECRETO_TESTE", vinculo.MensagemOperacaoVinculo);
        Assert.False(pagina.EstaExecutandoOperacaoVinculo);
    }

    [Fact]
    public async Task Configuracoes_RotacionarToken_ValidaVazioMantemNaFalhaELimpaSomenteNoSucesso()
    {
        var relogio = new RelogioFalso(InicioUtc);
        var vinculo = new PainelBandejaViewModel(relogio);
        var chamadasRotacao = 0;
        var retornarSucesso = false;
        var clienteVinculo = new ClienteVinculoFalso(
            rotacionar: (_, _) =>
            {
                chamadasRotacao++;
                var resultado = new ResultadoOperacaoVinculoIpc(retornarSucesso, retornarSucesso ? "Token atualizado." : "Token rejeitado pelo serviço.", null);
                vinculo.RegistrarResultadoOperacaoVinculo(resultado);
                return Task.FromResult(resultado);
            });
        var contexto = new ContextoPainel(new ClienteFalso(), relogio, new ConfirmadorFalso(false));
        var temas = new GerenciadorTemas(Path.Combine(Path.GetTempPath(), "nb-n8-" + Guid.NewGuid().ToString("N"), "bandeja.json"));
        using var pagina = new PaginaConfiguracoesViewModel(contexto, temas, vinculo, clienteVinculo);

        var entradaLimpa = false;
        Assert.False(await pagina.RotacionarTokenAsync("   ", () => entradaLimpa = true));
        Assert.Equal(0, chamadasRotacao);
        Assert.False(entradaLimpa);
        Assert.Equal("Informe o novo token do bot antes de rotacionar.", vinculo.MensagemOperacaoVinculo);

        retornarSucesso = false;
        Assert.False(await pagina.RotacionarTokenAsync("123456:TOKEN_INVALIDO", () => entradaLimpa = true));
        Assert.Equal(1, chamadasRotacao);
        Assert.False(entradaLimpa);
        Assert.Equal("Token rejeitado pelo serviço.", vinculo.MensagemOperacaoVinculo);

        retornarSucesso = true;
        Assert.True(await pagina.RotacionarTokenAsync("123456:TOKEN_VALIDO", () => entradaLimpa = true));
        Assert.Equal(2, chamadasRotacao);
        Assert.True(entradaLimpa);
        Assert.Equal("Token atualizado.", vinculo.MensagemOperacaoVinculo);
    }

    [Fact]
    public void VisaoGeral_UsaGradeDeDuasColunasEOutrasPaginasUsamTres()
    {
        var (janela, _) = CriarJanela(new ClienteFalso(), new TemporizadorFalso());

        var visaoGeral = janela.Paginas.Single(p => p.Id == "visao-geral");
        Assert.Equal(2, visaoGeral.ColunasCartoes);

        foreach (var pagina in janela.Paginas.Where(p => p.Id != "visao-geral"))
        {
            Assert.Equal(3, pagina.ColunasCartoes);
        }
    }

    [Fact]
    public async Task AplicativosEAgentes_AgrupamLinhasComCabecalhosDeSecao()
    {
        var painel = CriarPainel(
            aplicativos:
            [
                new AplicativoPainel("claude", "Claude", "Em execução", true, false, true),
                new AplicativoPainel("codex", "Codex", "Fechado", false, true, false),
            ],
            agentes:
            [
                new AgentePainel("claude", "Claude", "Em execução", "Cota 50%"),
                new AgentePainel("orca", "Orca", "Parado", null),
            ]);
        var cliente = new ClienteFalso(_ => Task.FromResult(painel));
        var (janela, _) = CriarJanela(cliente, new TemporizadorFalso());

        await janela.AtualizarAsync();

        janela.SelecionarPagina("aplicativos");
        var aplicativos = janela.Paginas.Single(p => p.Id == "aplicativos");
        Assert.Equal(4, aplicativos.Linhas.Count);
        Assert.Equal("Aplicativos autorizados", aplicativos.Linhas[0].Secao);
        Assert.Null(aplicativos.Linhas[1].Secao);
        Assert.Equal("Agentes de IA", aplicativos.Linhas[2].Secao);
        Assert.Null(aplicativos.Linhas[3].Secao);
        Assert.True(aplicativos.Linhas[0].Secundario?.Perigo);
    }

    [Fact]
    public async Task PainelCompacto_RotuloDeBateriaNaoAfirmaTomada()
    {
        var cliente = new ClienteFalso();
        var (_, contexto) = CriarJanela(cliente, new TemporizadorFalso());
        var compacto = new PainelCompactoViewModel(contexto);

        await compacto.AtualizarAsync();

        Assert.Contains(compacto.Barras, b => b.Rotulo == "Bateria");
        Assert.DoesNotContain(compacto.Barras, b => b.Rotulo.Contains("tomada", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ViewsWpf_AplicamHierarquiaDeAcoesCabecalhosParticionadosEGradeDinamica()
    {
        var comum = File.ReadAllText(CaminhoRecurso("Comum.xaml"));
        var paginaGenerica = File.ReadAllText(CaminhoView("PaginaGenericaView.xaml"));
        var configuracoes = File.ReadAllText(CaminhoView("ConfiguracoesView.xaml"));
        var painelCompacto = File.ReadAllText(CaminhoView("PainelCompactoView.xaml"));

        Assert.Contains("<Style x:Key=\"EstiloBotaoPerigo\"", comum);
        Assert.Contains("<Setter Property=\"BorderBrush\" Value=\"{DynamicResource PincelVermelho}\" />", comum);

        Assert.Contains("Columns=\"{Binding ColunasCartoes}\"", paginaGenerica);
        Assert.Contains("Style=\"{Binding Perigo, Converter={StaticResource ConversorEstiloBotaoPerigo}}\"", paginaGenerica);
        Assert.Contains("Style=\"{Binding Comando.Perigo", paginaGenerica);
        Assert.Contains("Style=\"{Binding Primario.Perigo", paginaGenerica);
        Assert.Contains("Style=\"{Binding Secundario.Perigo", paginaGenerica);
        Assert.Contains("Text=\"{Binding Secao}\"", paginaGenerica);
        Assert.Contains("TextTrimming=\"CharacterEllipsis\"", paginaGenerica);

        Assert.Contains("GroupName=\"TemaAplicativo\"", configuracoes);
        Assert.Contains("GroupName=\"CorDestaque\"", configuracoes);
        Assert.Contains("ConverterParameter=Escuro", configuracoes);
        Assert.Contains("ConverterParameter=Claro", configuracoes);
        Assert.Contains("ConverterParameter=AMOLED", configuracoes);
        Assert.Contains("ConverterParameter='Verde padrão'", configuracoes);
        Assert.Contains("ConverterParameter=Azul", configuracoes);
        Assert.Contains("ConverterParameter=Roxo", configuracoes);
        Assert.Contains("ConverterParameter=Âmbar", configuracoes);
        Assert.Contains("Style=\"{StaticResource EstiloBotaoPrimario}\" Content=\"Confirmar vínculo\"", configuracoes);
        Assert.Contains("Style=\"{StaticResource EstiloBotaoPerigo}\" Content=\"Rejeitar\"", configuracoes);
        Assert.Contains("Style=\"{StaticResource EstiloBotaoPrimario}\" Content=\"Salvar caminho\"", configuracoes);
        Assert.Contains("Style=\"{StaticResource EstiloBotaoPerigo}\" Content=\"Remover caminho\"", configuracoes);

        Assert.Contains("TextTrimming=\"CharacterEllipsis\"", painelCompacto);
    }

    [Fact]
    public void PosicionamentoPainelCompacto_ReancoraAcimaDaBarraDeTarefasEClampaAlturaQuandoConteudoCresce()
    {
        // Área de trabalho típica 1920x1040 (barra de tarefas de 40 px na base).
        var inicial = PosicionamentoPainelCompacto.Calcular(0, 0, 1920, 1040, 360, 320);
        Assert.Equal(1920 - 360 - 12, inicial.Left);
        Assert.Equal(1040 - 320 - 12, inicial.Top);
        Assert.Equal(1040 - 24, inicial.MaxHeight);
        Assert.True(inicial.Top + 320 <= 1040);

        // Após AtualizarAsync preencher 4 barras + notificação, a janela cresce e desloca Top para cima.
        var expandido = PosicionamentoPainelCompacto.Calcular(0, 0, 1920, 1040, 360, 640);
        Assert.Equal(inicial.Left, expandido.Left);
        Assert.True(expandido.Top < inicial.Top);
        Assert.Equal(1040 - 640 - 12, expandido.Top);
        Assert.True(expandido.Top + 640 <= 1040);

        // Em tela menor onde o conteúdo ultrapassa a área de trabalho, altura é limitada e Top respeita a margem superior.
        var compacto = PosicionamentoPainelCompacto.Calcular(0, 40, 1366, 600, 360, 720);
        Assert.Equal(560 - 24, compacto.MaxHeight);
        Assert.Equal(40 + 12, compacto.Top);
        Assert.True(compacto.Top + compacto.MaxHeight <= 600);
    }

    [Fact]
    public void PainelCompacto_XamlECodigoImplementamReancoragemScrollEEscape()
    {
        var codigoJanela = File.ReadAllText(Path.Combine(DiretorioTray(), "Views", "PainelCompactoWindow.xaml.cs"));
        var viewCompacta = XDocument.Load(CaminhoView("PainelCompactoView.xaml"));

        Assert.Contains("SizeChanged +=", codigoJanela);
        Assert.Contains("PreviewKeyDown +=", codigoJanela);
        Assert.Contains("Key.Escape", codigoJanela);
        Assert.Contains("Hide()", codigoJanela);
        Assert.Contains("MaxHeight", codigoJanela);

        var scrollViewer = Assert.Single(viewCompacta.Descendants(), e => e.Name.LocalName == "ScrollViewer");
        Assert.Equal("Auto", scrollViewer.Attribute("VerticalScrollBarVisibility")?.Value);
    }

    [Fact]
    public async Task JanelaPrincipal_SemContatoComSnapshot_NaoEsmaeceContentControlEDesabilitaEReabilitaAcoes()
    {
        var janelaXaml = File.ReadAllText(CaminhoView("JanelaPrincipalView.xaml"));
        Assert.DoesNotContain("Value=\"0.4\"", janelaXaml);

        var falhar = false;
        var cliente = new ClienteFalso(_ => falhar
            ? Task.FromException<PainelServicoIpc>(new IOException("serviço indisponível"))
            : Task.FromResult(CriarPainel(
                agendamentos: [new AgendamentoPainel("ag-1", "Desligar às 23:00", InicioUtc.AddHours(2), "Agendado", Cancelavel: true)],
                aplicativos: [new AplicativoPainel("claude", "Claude", "Em execução", true, false, true)])));
        var (janela, contexto) = CriarJanela(cliente, new TemporizadorFalso());

        await janela.AtualizarAsync();
        Assert.Equal(EstadoIconeBandeja.Conectado, contexto.EstadoIcone);

        // Atualização preguiçosa: só a página selecionada recebe o snapshot; abrir a página aplica o último painel.
        janela.SelecionarPagina("energia");
        var energia = janela.Paginas.Single(p => p.Id == "energia");
        janela.SelecionarPagina("automacoes");
        var automacoes = janela.Paginas.Single(p => p.Id == "automacoes");
        janela.SelecionarPagina("tela-tampa");
        var telaTampa = janela.Paginas.Single(p => p.Id == "tela-tampa");

        Assert.NotEmpty(energia.Acoes);
        Assert.All(energia.Acoes, a => Assert.True(a.Comando.CanExecute(null)));
        Assert.True(Assert.Single(automacoes.Linhas).Primario!.Comando.CanExecute(null));
        Assert.All(telaTampa.Acoes, a => Assert.True(a.Comando.CanExecute(null)));

        var notificacoesCanExecute = 0;
        energia.Acoes[0].Comando.CanExecuteChanged += (_, _) => notificacoesCanExecute++;

        // Perda de contato após snapshot anterior: ações das páginas dependentes ficam desabilitadas.
        falhar = true;
        await janela.AtualizarAsync();

        Assert.True(janela.SemContato);
        Assert.Equal(EstadoIconeBandeja.SemContato, contexto.EstadoIcone);
        Assert.True(notificacoesCanExecute > 0);
        Assert.All(energia.Acoes, a => Assert.False(a.Comando.CanExecute(null)));
        Assert.False(Assert.Single(automacoes.Linhas).Primario!.Comando.CanExecute(null));
        Assert.All(telaTampa.Acoes, a => Assert.False(a.Comando.CanExecute(null)));

        // Comandos globais da janela e Configurações permanecem habilitados offline.
        Assert.True(janela.AtualizarCommand.CanExecute(null));
        Assert.True(janela.TentarNovamenteCommand.CanExecute(null));
        Assert.True(janela.OcultarCommand.CanExecute(null));
        var configuracoes = Assert.IsType<PaginaConfiguracoesViewModel>(janela.Paginas.Single(p => p.Id == "configuracoes"));
        Assert.True(configuracoes.FuncionaSemContato);
        Assert.True(configuracoes.DefinirTemaCommand.CanExecute("Claro"));
        Assert.True(configuracoes.DefinirDestaqueCommand.CanExecute("Azul"));

        // Reconexão do serviço: ações reabilitam automaticamente sem reabrir a janela.
        falhar = false;
        await contexto.ObterPainelAsync();

        Assert.Equal(EstadoIconeBandeja.Conectado, contexto.EstadoIcone);
        Assert.All(energia.Acoes, a => Assert.True(a.Comando.CanExecute(null)));
        Assert.True(Assert.Single(automacoes.Linhas).Primario!.Comando.CanExecute(null));
        Assert.All(telaTampa.Acoes, a => Assert.True(a.Comando.CanExecute(null)));

        janela.Dispose();
    }

    [Fact]
    public async Task PaginaBase_ComandosAcaoDesabilitamSemContatoEReabilitamAoReconectar()
    {
        var falhar = false;
        var painel = CriarPainel(
            agendamentos: [new AgendamentoPainel("ag-1", "Desligar às 23:00", InicioUtc.AddHours(2), "Agendado", Cancelavel: true)]);
        var cliente = new ClienteFalso(_ => falhar
            ? Task.FromException<PainelServicoIpc>(new IOException("serviço indisponível"))
            : Task.FromResult(painel));
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), new ConfirmadorFalso(false));

        using var energia = new PaginaEnergiaViewModel(contexto);
        using var automacoes = new PaginaAutomacoesViewModel(contexto);
        using var telaTampa = new PaginaTelaTampaViewModel(contexto);

        // Conecta e preenche as páginas.
        var obtido = await contexto.ObterPainelAsync();
        Assert.NotNull(obtido);
        energia.Atualizar(obtido!);
        automacoes.Atualizar(obtido!);
        telaTampa.Atualizar(obtido!);

        Assert.Equal(EstadoIconeBandeja.Conectado, contexto.EstadoIcone);
        Assert.NotEmpty(energia.Acoes);
        Assert.All(energia.Acoes, a => Assert.True(a.Comando.CanExecute(null)));
        Assert.True(Assert.Single(automacoes.Linhas).Primario!.Comando.CanExecute(null));
        Assert.All(telaTampa.Acoes, a => Assert.True(a.Comando.CanExecute(null)));

        var eventosCanExecute = 0;
        energia.Acoes[0].Comando.CanExecuteChanged += (_, _) => eventosCanExecute++;

        // Perda de contato: todos os comandos das páginas dependentes do serviço ficam desabilitados.
        falhar = true;
        Assert.Null(await contexto.ObterPainelAsync());
        Assert.Equal(EstadoIconeBandeja.SemContato, contexto.EstadoIcone);
        Assert.True(eventosCanExecute > 0);
        Assert.All(energia.Acoes, a => Assert.False(a.Comando.CanExecute(null)));
        Assert.False(Assert.Single(automacoes.Linhas).Primario!.Comando.CanExecute(null));
        Assert.All(telaTampa.Acoes, a => Assert.False(a.Comando.CanExecute(null)));

        // Reconexão: comandos reabilitam automaticamente via EstadoIconeAlterado.
        var eventosAntesReconexao = eventosCanExecute;
        falhar = false;
        Assert.NotNull(await contexto.ObterPainelAsync());
        Assert.Equal(EstadoIconeBandeja.Conectado, contexto.EstadoIcone);
        Assert.True(eventosCanExecute > eventosAntesReconexao);
        Assert.All(energia.Acoes, a => Assert.True(a.Comando.CanExecute(null)));
        Assert.True(Assert.Single(automacoes.Linhas).Primario!.Comando.CanExecute(null));
        Assert.All(telaTampa.Acoes, a => Assert.True(a.Comando.CanExecute(null)));

        // Dispose desinscreve do EstadoIconeAlterado sem disparar mais eventos.
        var eventosAntesDispose = eventosCanExecute;
        energia.Dispose();
        falhar = true;
        Assert.Null(await contexto.ObterPainelAsync());
        Assert.Equal(eventosAntesDispose, eventosCanExecute);
    }

    [Fact]
    public void ComumXaml_EstiloItemMenuPreservaSelecaoNoHoverEMantemContrasteAANosTresTemas()
    {
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        var comum = XDocument.Load(CaminhoRecurso("Comum.xaml"));
        var estiloItemMenu = comum.Root!.Elements()
            .Single(e => e.Name.LocalName == "Style" && string.Equals(e.Attribute(xNs + "Key")?.Value, "EstiloItemMenu", StringComparison.Ordinal));

        // Hover só aplica fundo/texto de item não selecionado via MultiTrigger (IsMouseOver=True, IsSelected=False).
        var multiTriggers = estiloItemMenu.Descendants().Where(e => e.Name.LocalName == "MultiTrigger").ToList();
        var hoverDesselecionado = Assert.Single(multiTriggers);
        var condicoes = hoverDesselecionado.Descendants()
            .Where(e => e.Name.LocalName == "Condition")
            .Select(c => (c.Attribute("Property")?.Value, c.Attribute("Value")?.Value))
            .ToArray();
        Assert.Contains(("IsMouseOver", "True"), condicoes);
        Assert.Contains(("IsSelected", "False"), condicoes);

        var settersHover = hoverDesselecionado.Elements().Where(e => e.Name.LocalName == "Setter").ToList();
        Assert.Contains(settersHover, s => s.Attribute("Property")?.Value == "Background" && s.Attribute("Value")?.Value == "{DynamicResource PincelBorda}");
        Assert.Contains(settersHover, s => s.Attribute("Property")?.Value == "Foreground" && s.Attribute("Value")?.Value == "{DynamicResource PincelTexto}");

        // Não deve existir Trigger isolado de IsMouseOver que sobrescreva o estado selecionado.
        Assert.DoesNotContain(
            estiloItemMenu.Descendants().Where(e => e.Name.LocalName == "Trigger"),
            t => string.Equals(t.Attribute("Property")?.Value, "IsMouseOver", StringComparison.Ordinal));

        // Confirma contraste >= 4.5:1 de PincelTexto sobre PincelBorda nos 3 temas (lendo hex direto do XAML).
        foreach (var tema in Enum.GetValues<TemaAplicativo>())
        {
            var docTema = XDocument.Load(CaminhoRecurso($"{tema}.xaml"));
            var pinceis = docTema.Root!.Elements()
                .Where(e => e.Name.LocalName == "SolidColorBrush")
                .ToDictionary(e => e.Attribute(xNs + "Key")!.Value, e => e.Attribute("Color")!.Value, StringComparer.Ordinal);

            var contrasteHover = ContrasteHex(pinceis["PincelTexto"], pinceis["PincelBorda"]);
            Assert.True(contrasteHover >= 4.5, $"Hover desselecionado em {tema}: {contrasteHover:0.00}:1 (< 4.5:1)");

            foreach (var acento in GerenciadorTemas.AcentosDisponiveis)
            {
                var (_, destaqueTexto, fundoDestaque) = GerenciadorTemas.CoresDestaque(tema, acento);
                var contrasteSelecionado = ContrasteHex(destaqueTexto, fundoDestaque);
                Assert.True(contrasteSelecionado >= 4.5, $"Selecionado/hover {tema}/{acento}: {contrasteSelecionado:0.00}:1 (< 4.5:1)");
            }
        }
    }

    [Fact]
    public void ConfiguracoesView_UsaRadioButtonsAgrupadosComEstadoSelecionadoParaTemaEDestaque()
    {
        var documento = XDocument.Load(CaminhoView("ConfiguracoesView.xaml"));
        var radios = documento.Descendants().Where(e => e.Name.LocalName == "RadioButton").ToList();

        Assert.Equal(7, radios.Count);

        var radiosTema = radios.Where(r => r.Attribute("GroupName")?.Value == "TemaAplicativo").ToList();
        var radiosDestaque = radios.Where(r => r.Attribute("GroupName")?.Value == "CorDestaque").ToList();

        Assert.Equal(3, radiosTema.Count);
        Assert.Equal(4, radiosDestaque.Count);

        foreach (var radio in radios)
        {
            Assert.Equal("{StaticResource EstiloOpcaoSeletor}", radio.Attribute("Style")?.Value);
            Assert.False(string.IsNullOrWhiteSpace(radio.Attribute("AutomationProperties.Name")?.Value));
            Assert.Contains("ConversorIgualdadeTexto", radio.Attribute("IsChecked")?.Value ?? string.Empty, StringComparison.Ordinal);
        }

        // Verifica também que EstiloOpcaoSeletor possui foco de teclado com PincelDestaque.
        XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
        var comum = XDocument.Load(CaminhoRecurso("Comum.xaml"));
        var estiloSeletor = comum.Root!.Elements()
            .Single(e => e.Name.LocalName == "Style" && string.Equals(e.Attribute(xNs + "Key")?.Value, "EstiloOpcaoSeletor", StringComparison.Ordinal));
        Assert.Contains(
            estiloSeletor.Descendants().Where(e => e.Name.LocalName == "Trigger"),
            t => t.Attribute("Property")?.Value == "IsKeyboardFocused" && t.Attribute("Value")?.Value == "True");
    }

    private static double ContrasteHex(string hexA, string hexB)
    {
        static double LuminanciaHex(string hex)
        {
            var limpo = hex.TrimStart('#');
            static double Canal(byte valor)
            {
                var c = valor / 255.0;
                return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }

            var r = Convert.ToByte(limpo[..2], 16);
            var g = Convert.ToByte(limpo[2..4], 16);
            var b = Convert.ToByte(limpo[4..6], 16);
            return 0.2126 * Canal(r) + 0.7152 * Canal(g) + 0.0722 * Canal(b);
        }

        var la = LuminanciaHex(hexA);
        var lb = LuminanciaHex(hexB);
        var claro = Math.Max(la, lb);
        var escuro = Math.Min(la, lb);
        return (claro + 0.05) / (escuro + 0.05);
    }

    private static (JanelaPrincipalViewModel Janela, ContextoPainel Contexto) CriarJanela(
        IClientePainelBandeja cliente,
        ITemporizadorPainel temporizador,
        IConfirmadorLocal? confirmador = null,
        RelogioFalso? relogio = null,
        bool demonstracao = false)
    {
        var rel = relogio ?? new RelogioFalso(InicioUtc);
        var contexto = new ContextoPainel(cliente, rel, confirmador ?? new ConfirmadorFalso(false));
        var caminho = Path.Combine(Path.GetTempPath(), "nb-n8-" + Guid.NewGuid().ToString("N"), "bandeja.json");
        var temas = new GerenciadorTemas(caminho);
        var janela = new JanelaPrincipalViewModel(contexto, temporizador, temas, null, null, demonstracao);
        return (janela, contexto);
    }

    private static PainelServicoIpc CriarPainel(
        double? cpu = 24,
        ContagemEnergiaPainel? contagem = null,
        IEnumerable<IndicadorPainel>? adicionais = null,
        IReadOnlyList<SeriePainel>? series = null,
        IReadOnlyList<AgendamentoPainel>? agendamentos = null,
        IReadOnlyList<AplicativoPainel>? aplicativos = null,
        IReadOnlyList<AgentePainel>? agentes = null)
    {
        var indicadores = new List<IndicadorPainel>
        {
            new(ContratoPainel.ChaveCpu, "CPU", cpu, "%", cpu is null ? OrigemValor.Indisponivel : OrigemValor.Medido, null),
            new(ContratoPainel.ChaveBateria, "Bateria", 82, "%", OrigemValor.Medido, null),
            new(ContratoPainel.ChavePotencia, "Potência", 11.4, "W", OrigemValor.Estimado, null),
        };
        if (adicionais is not null)
        {
            indicadores.AddRange(adicionais);
        }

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
            Indicadores: indicadores,
            SeriesUltimaHora: series ?? Array.Empty<SeriePainel>(),
            Perfis: [new PerfilPainel("equilibrado", "Equilibrado", "Adapta consumo", true)],
            Agendamentos: agendamentos ?? Array.Empty<AgendamentoPainel>(),
            AvisosRecentes: Array.Empty<AvisoRecentePainel>(),
            Aplicativos: aplicativos ?? Array.Empty<AplicativoPainel>(),
            Agentes: agentes ?? Array.Empty<AgentePainel>(),
            ContagemEmAndamento: contagem);
    }

    private static void RodarEmSta(Action acao)
    {
        Exception? erro = null;
        var thread = new Thread(() =>
        {
            try
            {
                acao();
            }
            catch (Exception ex)
            {
                erro = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (erro is not null)
        {
            ExceptionDispatchInfo.Capture(erro).Throw();
        }
    }

    private static ResourceDictionary LerTema(TemaAplicativo tema) => LerDicionario($"{tema}.xaml");

    private static ResourceDictionary LerDicionario(string nomeArquivo)
    {
        using var stream = File.OpenRead(CaminhoRecurso(nomeArquivo));
        return (ResourceDictionary)XamlReader.Load(stream);
    }

    private static string CaminhoRecurso(string nomeArquivo) =>
        Path.Combine(DiretorioTray(), "Themes", nomeArquivo);

    private static string CaminhoView(string nomeArquivo) =>
        Path.Combine(DiretorioTray(), "Views", nomeArquivo);

    private static string DiretorioTray()
    {
        var atual = new DirectoryInfo(AppContext.BaseDirectory);
        while (atual is not null && !Directory.Exists(Path.Combine(atual.FullName, "src", "NotebookBot.Tray", "Themes")))
        {
            atual = atual.Parent;
        }

        Assert.NotNull(atual);
        return Path.Combine(atual.FullName, "src", "NotebookBot.Tray");
    }

    private static Color CorDo(ResourceDictionary dicionario, string chave) =>
        ((SolidColorBrush)dicionario[chave]).Color;

    private static double Contraste(Color a, Color b)
    {
        var la = Luminancia(a);
        var lb = Luminancia(b);
        var claro = Math.Max(la, lb);
        var escuro = Math.Min(la, lb);
        return (claro + 0.05) / (escuro + 0.05);
    }

    private static double Luminancia(Color cor)
    {
        static double Canal(byte valor)
        {
            var c = valor / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Canal(cor.R) + 0.7152 * Canal(cor.G) + 0.0722 * Canal(cor.B);
    }

    private static void ColetarTextos(object? valor, List<string> textos, int profundidade)
    {
        if (valor is null || profundidade > 6)
        {
            return;
        }

        if (valor is string texto)
        {
            textos.Add(texto);
            return;
        }

        if (valor is ICommand)
        {
            return;
        }

        if (valor is IEnumerable lista)
        {
            foreach (var item in lista)
            {
                ColetarTextos(item, textos, profundidade + 1);
            }

            return;
        }

        if (valor.GetType().Namespace?.StartsWith("NotebookBot.", StringComparison.Ordinal) != true)
        {
            return;
        }

        foreach (var propriedade in valor.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (propriedade.GetIndexParameters().Length > 0)
            {
                continue;
            }

            ColetarTextos(propriedade.GetValue(valor), textos, profundidade + 1);
        }
    }

    private sealed class ClienteFalso : IClientePainelBandeja
    {
        private readonly Func<CancellationToken, Task<PainelServicoIpc>> _obter;
        private readonly Func<SolicitacaoAcaoPainelIpc, CancellationToken, Task<ResultadoAcaoPainelIpc>> _executar;

        public ClienteFalso(
            Func<CancellationToken, Task<PainelServicoIpc>>? obter = null,
            Func<SolicitacaoAcaoPainelIpc, CancellationToken, Task<ResultadoAcaoPainelIpc>>? executar = null)
        {
            _obter = obter ?? (ct => Task.FromResult(CriarPainel()));
            _executar = executar ?? ((solicitacao, _) => Task.FromResult(new ResultadoAcaoPainelIpc(solicitacao.IdSolicitacao, true, "Ação de teste aceita.")));
        }

        public int ChamadasObter { get; private set; }

        public List<SolicitacaoAcaoPainelIpc> Solicitacoes { get; } = [];

        public event Action? PainelInvalidado;

        public void Invalidar() => PainelInvalidado?.Invoke();

        public Task<PainelServicoIpc> ObterPainelAsync(CancellationToken cancellationToken)
        {
            ChamadasObter++;
            return _obter(cancellationToken);
        }

        public Task<ResultadoAcaoPainelIpc> ExecutarAcaoAsync(SolicitacaoAcaoPainelIpc solicitacao, CancellationToken cancellationToken)
        {
            Solicitacoes.Add(solicitacao);
            return _executar(solicitacao, cancellationToken);
        }
    }

    private sealed class ClienteVinculoFalso : IClienteVinculoTelegramBandeja
    {
        private readonly Func<CancellationToken, Task<DesafioVinculoGeradoIpc>>? _gerar;
        private readonly Func<Guid, long, CancellationToken, Task<ResultadoOperacaoVinculoIpc>>? _confirmar;
        private readonly Func<Guid, CancellationToken, Task<ResultadoOperacaoVinculoIpc>>? _rejeitar;
        private readonly Func<string, CancellationToken, Task<ResultadoOperacaoVinculoIpc>>? _rotacionar;

        public ClienteVinculoFalso(
            Func<CancellationToken, Task<DesafioVinculoGeradoIpc>>? gerar = null,
            Func<Guid, long, CancellationToken, Task<ResultadoOperacaoVinculoIpc>>? confirmar = null,
            Func<Guid, CancellationToken, Task<ResultadoOperacaoVinculoIpc>>? rejeitar = null,
            Func<string, CancellationToken, Task<ResultadoOperacaoVinculoIpc>>? rotacionar = null)
        {
            _gerar = gerar;
            _confirmar = confirmar;
            _rejeitar = rejeitar;
            _rotacionar = rotacionar;
        }

        public Task<DesafioVinculoGeradoIpc> GerarDesafioVinculoAsync(bool ehTrocaProprietario, CancellationToken cancellationToken) =>
            _gerar is not null
                ? _gerar(cancellationToken)
                : Task.FromResult(new DesafioVinculoGeradoIpc("ABC123", InicioUtc, InicioUtc.AddMinutes(5), ehTrocaProprietario));

        public Task<ResultadoOperacaoVinculoIpc> ConfirmarVinculoAsync(Guid solicitacaoId, long userIdEsperado, CancellationToken cancellationToken) =>
            _confirmar is not null
                ? _confirmar(solicitacaoId, userIdEsperado, cancellationToken)
                : Task.FromResult(new ResultadoOperacaoVinculoIpc(true, "Confirmado.", null));

        public Task<ResultadoOperacaoVinculoIpc> RejeitarVinculoAsync(Guid solicitacaoId, CancellationToken cancellationToken) =>
            _rejeitar is not null
                ? _rejeitar(solicitacaoId, cancellationToken)
                : Task.FromResult(new ResultadoOperacaoVinculoIpc(true, "Rejeitado.", null));

        public Task<ResultadoOperacaoVinculoIpc> RotacionarTokenAsync(string novoTokenBot, CancellationToken cancellationToken) =>
            _rotacionar is not null
                ? _rotacionar(novoTokenBot, cancellationToken)
                : Task.FromResult(new ResultadoOperacaoVinculoIpc(true, "Token atualizado.", null));
    }

    private sealed class ConfirmadorFalso : IConfirmadorLocal
    {
        private readonly bool _resposta;

        public ConfirmadorFalso(bool resposta)
        {
            _resposta = resposta;
        }

        public int Perguntas { get; private set; }

        public bool Confirmar(string titulo, string mensagem)
        {
            Perguntas++;
            return _resposta;
        }
    }

    private sealed class TemporizadorFalso : ITemporizadorPainel
    {
        private Action? _acao;

        public List<TimeSpan> Intervalos { get; } = [];

        public int Paradas { get; private set; }

        public bool EmExecucao => _acao is not null;

        public void Iniciar(TimeSpan intervalo, Action acao)
        {
            Intervalos.Add(intervalo);
            _acao = acao;
        }

        public void Parar()
        {
            Paradas++;
            _acao = null;
        }

        public void Disparar() => _acao?.Invoke();
    }
}
