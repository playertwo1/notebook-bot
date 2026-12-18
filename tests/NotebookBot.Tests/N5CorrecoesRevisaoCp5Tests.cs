using System.IO;
using System.Security.Principal;
using Microsoft.Extensions.DependencyInjection;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Telegram;
using NotebookBot.Service;
using NotebookBot.Service.Aplicativos;
using NotebookBot.Tray;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// Testes regressivos da auditoria CP5 (N5):
/// 1) ExecutorProcessosAutorizadosInstancia exige .exe local canônico autorizado localmente, sem shell/args/UNC/associação,
///    verifica caminho completo, SID proprietário, sessão e instância antes de listar/fechar, recusando incerteza;
///    configuração acessível localmente na bandeja e isolada de IPC/Telegram.
/// 2) Reiniciar valida destino antes de fechar e aguarda saída normal com prazo, sem iniciar segunda instância.
/// 3) Recuperação pós-queda exige evidência positiva de queda, não reabre em fechamento local voluntário, falha IPC ou causa desconhecida, e limita tentativas.
/// 4) ProvedorCotasOpenUsageLocal consulta o contrato real SnapshotV1 no contexto do dono via IPC e degrada honestamente sem inventar dados.
/// </summary>
public sealed class N5CorrecoesRevisaoCp5Tests
{
    private const string SidDono = "S-1-5-21-1000000001-2000000002-3000000003-1001";
    private const string SidOutroUsuario = "S-1-5-21-1000000001-2000000002-3000000003-1002";
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("claude.exe")]
    [InlineData(@"C:claude.exe")]
    [InlineData(@"\Apps\Claude.exe")]
    [InlineData(@"C:\Apps\..\Windows\System32\Claude.exe")]
    [InlineData(@"\\servidor\compartilhamento\Claude.exe")]
    [InlineData(@"\\?\C:\Apps\Claude.exe")]
    [InlineData(@"C:\Apps\Claude.bat")]
    [InlineData(@"C:\Apps\Claude.cmd")]
    [InlineData(@"C:\Apps\Claude.lnk")]
    [InlineData(@"C:\Apps\Claude.exe --flag")]
    [InlineData("\"C:\\Apps\\Claude.exe\"")]
    [InlineData(@"C:\Apps\Claude.exe:stream")]
    [InlineData(@"C:\Windows\System32\cmd.exe")]
    [InlineData(@"C:\Apps\Codex\Codex.exe")]
    [InlineData(@"C:\Apps\Claude\Uninstall Claude.exe")]
    public void Ponto1_ValidadorExecutavel_RejeitaCaminhosInvalidosUncAssociacaoArgumentosENomeDivergente(string? caminho)
    {
        var fs = new SistemaArquivosFake();
        if (!string.IsNullOrWhiteSpace(caminho))
        {
            fs.AdicionarArquivoLocal(caminho);
        }

        var resultado = ValidadorExecutavelAutorizado.ValidarParaExecucao(
            AplicativoSessaoAutorizado.Claude,
            caminho,
            fs);

        Assert.False(resultado.Valido);
        Assert.Null(resultado.CaminhoCanonico);
    }

    [Fact]
    public void Ponto1_ValidadorExecutavel_RejeitaDriveRedeEReparsePointParaOutroAlvo_AceitaExeLocalCanonicoDoId()
    {
        var fs = new SistemaArquivosFake();
        fs.AdicionarArquivoLocal(@"Z:\Remoto\Claude.exe", driveLocal: false);
        fs.AdicionarArquivoLocal(@"C:\Apps\Claude\Claude.exe", driveLocal: true);
        fs.AdicionarArquivoLocal(@"C:\Apps\T3Code\T3 Code (Nightly).exe", driveLocal: true);
        fs.AdicionarLink(@"C:\Links\Claude.exe", @"C:\Windows\System32\cmd.exe");

        Assert.False(ValidadorExecutavelAutorizado.ValidarParaExecucao(AplicativoSessaoAutorizado.Claude, @"Z:\Remoto\Claude.exe", fs).Valido);
        Assert.False(ValidadorExecutavelAutorizado.ValidarParaExecucao(AplicativoSessaoAutorizado.Claude, @"C:\Links\Claude.exe", fs).Valido);

        var okClaude = ValidadorExecutavelAutorizado.ValidarParaExecucao(AplicativoSessaoAutorizado.Claude, @"C:\Apps\Claude\Claude.exe", fs);
        Assert.True(okClaude.Valido);
        Assert.Equal(@"C:\Apps\Claude\Claude.exe", okClaude.CaminhoCanonico);

        var okT3 = ValidadorExecutavelAutorizado.ValidarParaExecucao(AplicativoSessaoAutorizado.T3Code, @"C:\Apps\T3Code\T3 Code (Nightly).exe", fs);
        Assert.True(okT3.Valido);
        Assert.Equal(@"C:\Apps\T3Code\T3 Code (Nightly).exe", okT3.CaminhoCanonico);
    }

    [Fact]
    public void Ponto1_ExecutorProcessos_VerificaCaminhoCompletoSidSessaoEInstancia_RecusaIncertezaESemShell()
    {
        var fs = new SistemaArquivosFake();
        const string caminhoAutorizado = @"C:\Apps\Claude\Claude.exe";
        fs.AdicionarArquivoLocal(caminhoAutorizado);

        var ambiente = new AmbienteProcessosFake(SidDono, sessaoAtualId: 1, BaseUtc);
        var procMesmoNomeCaminhoErrado = new ProcessoFake(10, "Claude", @"D:\Suspeito\Claude.exe", SidDono, sessaoId: 1, BaseUtc);
        var procMesmoNomeOutroUsuario = new ProcessoFake(11, "Claude", caminhoAutorizado, SidOutroUsuario, sessaoId: 1, BaseUtc);
        var procMesmoNomeOutraSessao = new ProcessoFake(12, "Claude", caminhoAutorizado, SidDono, sessaoId: 2, BaseUtc);
        var procMesmoNomeSessaoZero = new ProcessoFake(13, "Claude", caminhoAutorizado, SidDono, sessaoId: 0, BaseUtc);
        var procIncertoSemCaminho = new ProcessoFake(14, "Claude", caminho: null, SidDono, sessaoId: 1, BaseUtc) { FalharCaminho = true };
        var procIncertoSemSid = new ProcessoFake(15, "Claude", caminhoAutorizado, sid: null, sessaoId: 1, BaseUtc) { FalharSid = true };
        var procLegitimo = new ProcessoFake(16, "Claude", caminhoAutorizado, SidDono, sessaoId: 1, BaseUtc);

        ambiente.DefinirProcessos(
            procMesmoNomeCaminhoErrado,
            procMesmoNomeOutroUsuario,
            procMesmoNomeOutraSessao,
            procMesmoNomeSessaoZero,
            procIncertoSemCaminho,
            procIncertoSemSid,
            procLegitimo);

        using var executor = new ExecutorProcessosAutorizadosInstancia(ambiente, fs, TimeSpan.FromMilliseconds(50));

        // Sem caminho configurado -> recusa listar por nome apenas e recusa fechar.
        var listarSemConfig = executor.ListarProcessosAutorizados(new Dictionary<AplicativoSessaoAutorizado, string?>());
        Assert.True(listarSemConfig.Sucesso);
        Assert.Empty(listarSemConfig.ProcessosAutorizados!);

        var fecharSemConfig = executor.FecharAplicativoAutorizadoNormal(AplicativoSessaoAutorizado.Claude, null);
        Assert.False(fecharSemConfig.Sucesso);
        Assert.Equal(0, procLegitimo.ChamadasFecharNormal);

        // Com caminho autorizado configurado -> lista e fecha APENAS a instância legítima verificada.
        var mapa = new Dictionary<AplicativoSessaoAutorizado, string?> { [AplicativoSessaoAutorizado.Claude] = caminhoAutorizado };
        var listagem = executor.ListarProcessosAutorizados(mapa);
        Assert.True(listagem.Sucesso);
        var listado = Assert.Single(listagem.ProcessosAutorizados!);
        Assert.Equal(16, listado.ProcessId);

        var fechamento = executor.FecharAplicativoAutorizadoNormal(AplicativoSessaoAutorizado.Claude, caminhoAutorizado);
        Assert.True(fechamento.Sucesso);
        Assert.Equal(1, procLegitimo.ChamadasFecharNormal);
        Assert.Equal(0, procMesmoNomeCaminhoErrado.ChamadasFecharNormal);
        Assert.Equal(0, procMesmoNomeOutroUsuario.ChamadasFecharNormal);
        Assert.Equal(0, procMesmoNomeOutraSessao.ChamadasFecharNormal);
        Assert.Equal(0, procMesmoNomeSessaoZero.ChamadasFecharNormal);
        Assert.Equal(0, procIncertoSemCaminho.ChamadasFecharNormal);
        Assert.Equal(0, procIncertoSemSid.ChamadasFecharNormal);

        // Abertura executa direto sem shell e sem argumentos.
        var abertura = executor.AbrirAplicativoAutorizado(AplicativoSessaoAutorizado.Claude, caminhoAutorizado);
        Assert.True(abertura.Sucesso);
        var inicializacao = Assert.Single(ambiente.Inicializacoes);
        Assert.Equal(caminhoAutorizado, inicializacao.CaminhoExe);
        Assert.Equal(@"C:\Apps\Claude", inicializacao.DiretorioTrabalho);
    }

    [Fact]
    public void Ponto1_ConfiguracaoLocalExecutavel_AcessivelViaBandejaDI_IsoladaDeIpcETelegram()
    {
        var diretorioDados = Path.Combine(Path.GetTempPath(), $"NotebookBot_N5_LocalConfig_{Guid.NewGuid():N}");
        Directory.CreateDirectory(diretorioDados);
        try
        {
            var exeTempDir = Path.Combine(diretorioDados, "bin");
            Directory.CreateDirectory(exeTempDir);
            var exeClaude = Path.Combine(exeTempDir, "Claude.exe");
            File.WriteAllBytes(exeClaude, [0x4D, 0x5A]);

            var trayServices = new ServiceCollection();
            trayServices.AdicionarServicosBandeja(op =>
            {
                op.CaminhoDiretorioDados = diretorioDados;
                op.SidServidorEsperado = SidDono;
            });

            using var provider = trayServices.BuildServiceProvider();
            var vm = provider.GetRequiredService<PainelBandejaViewModel>();
            var configurador = provider.GetRequiredService<ConfiguradorCaminhosExecutaveisLocais>();

            // Rejeita executável fora do ID e caminho UNC na interface local.
            var rejeitadoUnc = vm.ConfigurarCaminhoExecutavelLocal(AplicativoSessaoAutorizado.Claude, @"\\server\share\Claude.exe");
            Assert.False(rejeitadoUnc.Sucesso);
            Assert.Null(configurador.ObterCaminhoConfigurado(AplicativoSessaoAutorizado.Claude));

            // Salva caminho local .exe válido pela ViewModel da bandeja.
            var salvo = vm.ConfigurarCaminhoExecutavelLocal(AplicativoSessaoAutorizado.Claude, exeClaude);
            Assert.True(salvo.Sucesso);
            Assert.Equal(Path.GetFullPath(exeClaude), configurador.ObterCaminhoConfigurado(AplicativoSessaoAutorizado.Claude));
            Assert.Equal(Path.GetFullPath(exeClaude), vm.CaminhoExecutavelConfigurado);

            // Isolado de IPC/Telegram: não existe TipoAcaoSessao nem TipoMensagemIpc para configurar caminhos.
            Assert.DoesNotContain(Enum.GetNames<TipoAcaoSessao>(), n => n.Contains("Caminho", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(Enum.GetNames<TipoMensagemIpc>(), n => n.Contains("Caminho", StringComparison.OrdinalIgnoreCase));

            // Remover limpa a configuração local.
            var removido = vm.RemoverCaminhoExecutavelLocal(AplicativoSessaoAutorizado.Claude);
            Assert.True(removido.Sucesso);
            Assert.Null(configurador.ObterCaminhoConfigurado(AplicativoSessaoAutorizado.Claude));
        }
        finally
        {
            if (Directory.Exists(diretorioDados))
            {
                Directory.Delete(diretorioDados, recursive: true);
            }
        }
    }

    [Fact]
    public void Ponto2_Reiniciar_ValidaDestinoAntesDeFechar_ENaoIniciaSegundaInstanciaSeJanelaCancelarOuExpirar()
    {
        var fs = new SistemaArquivosFake();
        const string caminhoAutorizado = @"C:\Apps\Orca\Orca.exe";
        fs.AdicionarArquivoLocal(caminhoAutorizado);

        var ambiente = new AmbienteProcessosFake(SidDono, sessaoAtualId: 1, BaseUtc);
        var proc = new ProcessoFake(200, "Orca", caminhoAutorizado, SidDono, sessaoId: 1, BaseUtc)
        {
            SairAposChamadasPolling = null // Simula usuário cancelando diálogo "Salvar alterações?" ou travado sem sair.
        };
        ambiente.DefinirProcessos(proc);

        using var executor = new ExecutorProcessosAutorizadosInstancia(ambiente, fs, TimeSpan.FromMilliseconds(250));

        // 1. Destino inválido/inexistente -> aborta ANTES de solicitar fechamento da instância aberta.
        var resDestinoInvalido = executor.ReiniciarAplicativoAutorizado(AplicativoSessaoAutorizado.Orca, @"C:\Inexistente\Orca.exe");
        Assert.False(resDestinoInvalido.Sucesso);
        Assert.Equal(0, proc.ChamadasFecharNormal);
        Assert.Empty(ambiente.Inicializacoes);

        // 2. Janela não encerra dentro do prazo -> NÃO inicia segunda instância.
        var resPrazoExpirado = executor.ReiniciarAplicativoAutorizado(AplicativoSessaoAutorizado.Orca, caminhoAutorizado);
        Assert.False(resPrazoExpirado.Sucesso);
        Assert.Contains("segunda instância", resPrazoExpirado.MensagemPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, proc.ChamadasFecharNormal);
        Assert.Empty(ambiente.Inicializacoes);

        // 3. Quando sai normalmente dentro do prazo -> aguarda saída e só então inicia nova instância.
        proc.SairAposChamadasPolling = 2;
        var resNormal = executor.ReiniciarAplicativoAutorizado(AplicativoSessaoAutorizado.Orca, caminhoAutorizado);
        Assert.True(resNormal.Sucesso);
        Assert.True(proc.HasExited);
        Assert.Single(ambiente.Inicializacoes);
    }

    [Fact]
    public async Task Ponto3_Recuperacao_ExigeEvidenciaPositivaDeQueda_NaoReabreFalhaIpcOuSaidaLocal_ELimitaTentativas()
    {
        var diretorioDados = Path.Combine(Path.GetTempPath(), $"NotebookBot_N5_Rec_{Guid.NewGuid():N}");
        Directory.CreateDirectory(diretorioDados);
        try
        {
            var relogio = new RelogioFalso(BaseUtc);
            var repo = new RepositorioEstadoAplicativos(diretorioDados, relogio);
            var processos = new GerenciadorProcessosControladoFake();
            var agentes = new ProvedorAgentesOciosoFake();
            var cotas = new ProvedorCotasVazioFake();
            var gerenciador = new GerenciadorAplicativosEAgentes(repo, processos, agentes, cotas, relogio);

            gerenciador.DefinirPoliticaAplicativo("orca", monitorarRecuperacao: true);

            // Ciclo 1: observa Orca em execução.
            processos.EmExecucao = [new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Orca, 301, "Orca", true, null, 200, null)];
            await gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();
            Assert.Empty(processos.Aberturas);

            // Ciclo 2a: falha de IPC -> NÃO reabre!
            processos.ExcecaoInspecao = new InvalidOperationException("Canal IPC desconectado.");
            var alertasIpc = await gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();
            Assert.Contains(alertasIpc, a => a.Codigo == "sessao_indisponivel");
            Assert.Empty(processos.Aberturas);
            processos.ExcecaoInspecao = null;

            // Ciclo 2b: fechamento voluntário local (código 0) -> NÃO reabre!
            processos.EmExecucao = [];
            processos.Saidas =
            [
                new EvidenciaSaidaProcessoAutorizado(
                    AplicativoSessaoAutorizado.Orca, 301, CausaSaidaProcessoAutorizado.FechamentoNormalVoluntario, 0, relogio.AgoraUtc, "Exit 0")
            ];
            var alertasVoluntario = await gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();
            Assert.Empty(processos.Aberturas);
            Assert.DoesNotContain(alertasVoluntario, a => a.Codigo == "app_recuperado");

            // Ciclo 2c: desaparecimento com causa desconhecida -> NÃO reabre!
            processos.EmExecucao = [new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Orca, 302, "Orca", true, null, 200, null)];
            await gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();
            processos.EmExecucao = [];
            processos.Saidas =
            [
                new EvidenciaSaidaProcessoAutorizado(
                    AplicativoSessaoAutorizado.Orca, 302, CausaSaidaProcessoAutorizado.Desconhecida, null, relogio.AgoraUtc, "Causa desconhecida")
            ];
            await gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();
            Assert.Empty(processos.Aberturas);

            // Ciclo 3+: crashes repetidos com evidência positiva -> limita a 3 tentativas.
            for (var tentativa = 1; tentativa <= 4; tentativa++)
            {
                relogio.Avancar(TimeSpan.FromSeconds(15));
                processos.EmExecucao = [new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Orca, 400 + tentativa, "Orca", true, null, 200, null)];
                await gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();

                processos.EmExecucao = [];
                processos.Saidas =
                [
                    new EvidenciaSaidaProcessoAutorizado(
                        AplicativoSessaoAutorizado.Orca,
                        400 + tentativa,
                        CausaSaidaProcessoAutorizado.QuedaInesperada,
                        unchecked((int)0xC0000005),
                        relogio.AgoraUtc,
                        "Access violation")
                ];
                var alertasCrash = await gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();
                if (tentativa <= GerenciadorAplicativosEAgentes.MaximoTentativasRecuperacao)
                {
                    Assert.Contains(alertasCrash, a => a.Codigo == "app_recuperado");
                }
                else
                {
                    Assert.Contains(alertasCrash, a => a.Codigo == "app_recuperacao_limite_atingido");
                }
            }

            Assert.Equal(GerenciadorAplicativosEAgentes.MaximoTentativasRecuperacao, processos.Aberturas.Count);
        }
        finally
        {
            if (Directory.Exists(diretorioDados))
            {
                Directory.Delete(diretorioDados, recursive: true);
            }
        }
    }

    [Fact]
    public void Ponto3_ExecutorProcessos_ClassificaSaidaNormalZeroVsQuedaNaoZeroVsFechamentoBandeja()
    {
        var fs = new SistemaArquivosFake();
        const string caminhoOrca = @"C:\Apps\Orca\Orca.exe";
        const string caminhoLumen = @"C:\Apps\Lumen\Lumen.exe";
        const string caminhoCodex = @"C:\Apps\Codex\Codex.exe";
        fs.AdicionarArquivoLocal(caminhoOrca);
        fs.AdicionarArquivoLocal(caminhoLumen);
        fs.AdicionarArquivoLocal(caminhoCodex);

        var ambiente = new AmbienteProcessosFake(SidDono, sessaoAtualId: 1, BaseUtc);
        var procOrcaCrash = new ProcessoFake(501, "Orca", caminhoOrca, SidDono, sessaoId: 1, BaseUtc);
        var procLumenNormal = new ProcessoFake(502, "Lumen", caminhoLumen, SidDono, sessaoId: 1, BaseUtc);
        var procCodexBandeja = new ProcessoFake(503, "Codex", caminhoCodex, SidDono, sessaoId: 1, BaseUtc);
        ambiente.DefinirProcessos(procOrcaCrash, procLumenNormal, procCodexBandeja);

        var mapa = new Dictionary<AplicativoSessaoAutorizado, string?>
        {
            [AplicativoSessaoAutorizado.Orca] = caminhoOrca,
            [AplicativoSessaoAutorizado.Lumen] = caminhoLumen,
            [AplicativoSessaoAutorizado.Codex] = caminhoCodex
        };

        using var executor = new ExecutorProcessosAutorizadosInstancia(ambiente, fs);
        var ciclo1 = executor.ListarProcessosAutorizados(mapa);
        Assert.Equal(3, ciclo1.ProcessosAutorizados!.Count);

        // Codex fechado via bandeja (ainda que retorne != 0 ao sair, fechamento voluntário prevalece);
        // Lumen fechado localmente com código 0; Orca caiu com código 0xC0000005.
        Assert.True(executor.FecharAplicativoAutorizadoNormal(AplicativoSessaoAutorizado.Codex, caminhoCodex).Sucesso);
        procCodexBandeja.EncerrarComCodigo(1);
        procLumenNormal.EncerrarComCodigo(0);
        procOrcaCrash.EncerrarComCodigo(unchecked((int)0xC0000005));
        ambiente.DefinirProcessos();

        var ciclo2 = executor.ListarProcessosAutorizados(mapa);
        Assert.Empty(ciclo2.ProcessosAutorizados!);
        var saidas = ciclo2.SaidasObservadas!;
        Assert.Equal(3, saidas.Count);

        Assert.Contains(saidas, s => s.Aplicativo == AplicativoSessaoAutorizado.Orca && s.Causa == CausaSaidaProcessoAutorizado.QuedaInesperada);
        Assert.Contains(saidas, s => s.Aplicativo == AplicativoSessaoAutorizado.Lumen && s.Causa == CausaSaidaProcessoAutorizado.FechamentoNormalVoluntario);
        Assert.Contains(saidas, s => s.Aplicativo == AplicativoSessaoAutorizado.Codex && s.Causa == CausaSaidaProcessoAutorizado.FechamentoNormalVoluntario);
    }

    [Fact]
    public async Task Ponto4_OpenUsage_ContratoRealSnapshotV1_ConsultaViaIpcNoContextoDoDonoEDegradaSemInventar()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var ambienteFake = new AmbienteOpenUsageFake();
        var leitor = new LeitorCotasOpenUsageSessaoWindows(relogio, ambienteFake);

        // 1. Sem router.json -> indisponível honestamente.
        var semConfig = await leitor.ConsultarCotasOpenUsageAsync(CancellationToken.None);
        Assert.False(semConfig.CotasOpenUsage!.Disponivel);
        Assert.Empty(semConfig.CotasOpenUsage.Cotas);

        // 2. URL não-loopback recusada.
        ambienteFake.Config = new ConfiguracaoPonteOpenUsageLocal("http://192.168.0.50:18736", 18737, true, "host-1");
        var naoLoopback = await leitor.ConsultarCotasOpenUsageAsync(CancellationToken.None);
        Assert.False(naoLoopback.CotasOpenUsage!.Disponivel);

        // 3. Loopback válido sem token no Credential Manager -> indisponível.
        ambienteFake.Config = new ConfiguracaoPonteOpenUsageLocal("http://127.0.0.1:18736", 18737, true, "host-1");
        var semToken = await leitor.ConsultarCotasOpenUsageAsync(CancellationToken.None);
        Assert.False(semToken.CotasOpenUsage!.Disponivel);
        Assert.Contains("Credential Manager", semToken.CotasOpenUsage.MensagemPtBr, StringComparison.OrdinalIgnoreCase);

        // 4. SnapshotV1 real (HTTP 404 disabled -> fallback LAN loopback com sucesso) sem inventar percentuais indisponíveis.
        ambienteFake.Token = "token-secreto-nao-deve-vazar";
        ambienteFake.RespostaHttp = new RespostaPonteOpenUsage(false, 404, null, "bridge_disabled");
        ambienteFake.RespostaLan = new RespostaPonteOpenUsage(
            true,
            200,
            """
            {
              "schemaVersion": 1,
              "generatedAt": "2026-12-13T18:00:00Z",
              "accounts": [
                {
                  "accountId": "acc-111122223333",
                  "provider": "claude",
                  "label": "Conta 1",
                  "limits": [
                    {
                      "metricId": "session",
                      "kind": "session",
                      "label": "Session",
                      "usedPercent": 24.5,
                      "observedAt": "2026-12-13T17:58:00Z",
                      "resetsAt": "2026-12-13T21:00:00Z",
                      "status": "current"
                    },
                    {
                      "metricId": "weekly",
                      "kind": "weekly",
                      "label": "Weekly",
                      "usedPercent": null,
                      "observedAt": null,
                      "resetsAt": null,
                      "status": "unavailable"
                    }
                  ]
                }
              ]
            }
            """,
            null);

        var ok = await leitor.ConsultarCotasOpenUsageAsync(CancellationToken.None);
        Assert.True(ok.CotasOpenUsage!.Disponivel);
        Assert.Equal(2, ok.CotasOpenUsage.Cotas.Count);
        Assert.Equal(24.5, ok.CotasOpenUsage.Cotas[0].UsoPercentual);
        Assert.Null(ok.CotasOpenUsage.Cotas[1].UsoPercentual); // Nunca inventa 0% ou 100%!
        Assert.DoesNotContain("token-secreto", ok.CotasOpenUsage.MensagemPtBr, StringComparison.Ordinal);

        // 5. Fluxo completo Service DI -> Named Pipe IPC -> Tray Despachante -> ProvedorCotasOpenUsageLocal.
        var diretorioDados = Path.Combine(Path.GetTempPath(), $"NotebookBot_N5_OpenUsageDI_{Guid.NewGuid():N}");
        Directory.CreateDirectory(diretorioDados);
        var nomePipe = $"NotebookBot.N5.OU.{Guid.NewGuid():N}";
        var sidAtual = WindowsIdentity.GetCurrent().User!.Value;

        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AdicionarServicosNotebookBot(op =>
            {
                op.NomePipe = nomePipe;
                op.SidProprietarioAutorizado = sidAtual;
                op.CaminhoDiretorioDados = diretorioDados;
                op.ModoSimulado = false;
            });

            await using var serviceProvider = services.BuildServiceProvider();
            var provedorCotas = serviceProvider.GetRequiredService<IProvedorCotasOpenUsage>();

            // Com a bandeja desconectada -> degrada honestamente sem erro não tratado nem dados fictícios.
            var semBandeja = await provedorCotas.ConsultarCotasAsync();
            Assert.False(semBandeja.Disponivel);

            var trayServices = new ServiceCollection();
            trayServices.AdicionarServicosBandeja(op =>
            {
                op.NomePipe = nomePipe;
                op.SidServidorEsperado = sidAtual;
                op.CaminhoDiretorioDados = diretorioDados;
            });
            var executorFake = new ExecutorComOpenUsageFake(ok.CotasOpenUsage);
            trayServices.AddSingleton<IExecutorSessaoWindows>(executorFake);
            await using var trayProvider = trayServices.BuildServiceProvider();

            var servidorIpc = serviceProvider.GetRequiredService<ServidorIpcNamedPipe>();
            var clienteTray = trayProvider.GetRequiredService<GerenciadorConexaoIpcBandeja>();

            var conectadoTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            clienteTray.EstadoAlterado += estado =>
            {
                if (estado == EstadoConexaoIpcBandeja.Conectado)
                {
                    conectadoTcs.TrySetResult(true);
                }
            };
            if (clienteTray.EstadoAtual == EstadoConexaoIpcBandeja.Conectado)
            {
                conectadoTcs.TrySetResult(true);
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var taskServidor = servidorIpc.ExecutarAsync(cts.Token);
            await servidorIpc.AguardarServidorProntoAsync(cts.Token);
            var taskCliente = clienteTray.ExecutarLoopAsync(cts.Token);
            await servidorIpc.AguardarSessaoConectadaAsync(cts.Token);
            await conectadoTcs.Task.WaitAsync(cts.Token);

            var viaIpc = await provedorCotas.ConsultarCotasAsync(cts.Token);
            var vmTray = trayProvider.GetRequiredService<PainelBandejaViewModel>();
            Assert.True(viaIpc.Disponivel, $"{viaIpc.MensagemPtBr} | TrayState={clienteTray.EstadoAtual} | TrayMsg={vmTray.EstadoServico} | FakeCalled={executorFake.Chamado}");
            Assert.Equal(2, viaIpc.Cotas.Count);
            Assert.Equal(24.5, viaIpc.Cotas[0].UsoPercentual);

            cts.Cancel();
            await Task.WhenAll(taskServidor, taskCliente);
        }
        finally
        {
            if (Directory.Exists(diretorioDados))
            {
                Directory.Delete(diretorioDados, recursive: true);
            }
        }
    }

    private sealed class SistemaArquivosFake : IProvedorSistemaArquivosExecutavel
    {
        private readonly Dictionary<string, (bool DriveLocal, string? LinkTarget)> _arquivos = new(StringComparer.OrdinalIgnoreCase);

        public void AdicionarArquivoLocal(string caminho, bool driveLocal = true)
            => _arquivos[Path.GetFullPath(caminho)] = (driveLocal, null);

        public void AdicionarLink(string caminho, string destino)
        {
            _arquivos[Path.GetFullPath(caminho)] = (true, Path.GetFullPath(destino));
            _arquivos[Path.GetFullPath(destino)] = (true, null);
        }

        public bool ArquivoExiste(string caminhoCanonico) => _arquivos.ContainsKey(caminhoCanonico);

        public bool EhArquivoRegularLocal(string caminhoCanonico, out string? destinoResolvido)
        {
            destinoResolvido = null;
            if (!_arquivos.TryGetValue(caminhoCanonico, out var info))
            {
                return false;
            }

            destinoResolvido = info.LinkTarget;
            return true;
        }

        public bool EhDriveLocal(string raizDrive)
        {
            if (string.IsNullOrWhiteSpace(raizDrive))
            {
                return false;
            }

            return !raizDrive.StartsWith("Z:", StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed class AmbienteProcessosFake(string? sidAtual, int sessaoAtualId, DateTimeOffset agoraUtc) : IAmbienteProcessosWindows
    {
        private readonly List<ProcessoFake> _processos = [];
        public List<(string CaminhoExe, string DiretorioTrabalho)> Inicializacoes { get; } = [];
        public DateTimeOffset AgoraUtc { get; private set; } = agoraUtc;

        public void DefinirProcessos(params ProcessoFake[] processos)
        {
            _processos.Clear();
            _processos.AddRange(processos);
        }

        public string? ObterSidProprietarioAtual() => sidAtual;
        public int ObterSessaoAtualId() => sessaoAtualId;
        public bool ReinicioOuDesligamentoEmAndamento() => false;

        public void AguardarIntervalo(TimeSpan intervalo)
        {
            AgoraUtc = AgoraUtc.Add(intervalo);
            foreach (var p in _processos)
            {
                p.NotificarPolling();
            }
        }

        public IReadOnlyList<IProcessoSistemaInspecionado> ListarProcessosSistema()
            => _processos.Select(p => p.CriarVisao()).ToArray();

        public bool IniciarProcessoSemShell(string caminhoExeCanonico, string diretorioTrabalho, out int processId, out string? erro)
        {
            Inicializacoes.Add((caminhoExeCanonico, diretorioTrabalho));
            processId = 9900 + Inicializacoes.Count;
            erro = null;
            return true;
        }
    }

    private sealed class ProcessoFake(
        int pid,
        string nome,
        string? caminho,
        string? sid,
        int sessaoId,
        DateTimeOffset inicioUtc)
    {
        public int ProcessId { get; } = pid;
        public string NomeProcesso { get; } = nome;
        public string? Caminho { get; } = caminho;
        public string? Sid { get; } = sid;
        public int SessaoId { get; } = sessaoId;
        public DateTimeOffset InicioUtc { get; } = inicioUtc;
        public bool FalharCaminho { get; init; }
        public bool FalharSid { get; init; }
        public int ChamadasFecharNormal { get; private set; }
        public bool HasExited { get; private set; }
        public int CodigoSaida { get; private set; }
        public int? SairAposChamadasPolling { get; set; }
        private int _pollsAposFechar;
        private bool _fechamentoSolicitado;

        public void EncerrarComCodigo(int codigo)
        {
            CodigoSaida = codigo;
            HasExited = true;
        }

        public void NotificarPolling()
        {
            if (!_fechamentoSolicitado || HasExited || !SairAposChamadasPolling.HasValue)
            {
                return;
            }

            _pollsAposFechar++;
            if (_pollsAposFechar >= SairAposChamadasPolling.Value)
            {
                EncerrarComCodigo(0);
            }
        }

        public bool SolicitarFechamentoNormal()
        {
            ChamadasFecharNormal++;
            _fechamentoSolicitado = true;
            return true;
        }

        public IProcessoSistemaInspecionado CriarVisao() => new VisaoProcessoFake(this);

        private sealed class VisaoProcessoFake(ProcessoFake dono) : IProcessoSistemaInspecionado
        {
            public int ProcessId => dono.ProcessId;
            public string NomeProcesso => dono.NomeProcesso;
            public bool Respondendo => true;
            public double? RamMb => 120.0;
            public bool PossuiJanelaPrincipal => true;
            public bool HasExited => dono.HasExited;
            public bool TryObterCaminhoCompleto(out string? caminhoCompleto) { caminhoCompleto = dono.FalharCaminho ? null : dono.Caminho; return !dono.FalharCaminho; }
            public bool TryObterSidProprietario(out string? sidProprietario) { sidProprietario = dono.FalharSid ? null : dono.Sid; return !dono.FalharSid; }
            public bool TryObterSessaoId(out int sessaoId) { sessaoId = dono.SessaoId; return true; }
            public bool TryObterInicioUtc(out DateTimeOffset inicioUtc) { inicioUtc = dono.InicioUtc; return true; }
            public bool TryObterCodigoSaida(out int codigoSaida) { codigoSaida = dono.CodigoSaida; return dono.HasExited; }
            public bool SolicitarFechamentoNormal() => dono.SolicitarFechamentoNormal();
            public IProcessoSistemaInspecionado? ReterInstanciaParaMonitoramento() => new VisaoProcessoFake(dono);
            public void Dispose() { }
        }
    }

    private sealed class GerenciadorProcessosControladoFake : IGerenciadorProcessos
    {
        public ProcessoAutorizadoEmExecucao[] EmExecucao { get; set; } = [];
        public EvidenciaSaidaProcessoAutorizado[] Saidas { get; set; } = [];
        public Exception? ExcecaoInspecao { get; set; }
        public List<AplicativoSessaoAutorizado> Aberturas { get; } = [];

        public Task<IReadOnlyList<ProcessoAutorizadoEmExecucao>> ListarProcessosAutorizadosAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ProcessoAutorizadoEmExecucao>>(EmExecucao);

        public Task<SnapshotProcessosSessao> InspecionarProcessosAutorizadosAsync(CancellationToken cancellationToken = default)
        {
            if (ExcecaoInspecao is not null)
            {
                return Task.FromException<SnapshotProcessosSessao>(ExcecaoInspecao);
            }

            var s = Saidas;
            Saidas = [];
            return Task.FromResult(new SnapshotProcessosSessao(EmExecucao, s));
        }

        public Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
        {
            Aberturas.Add(aplicativo);
            return Task.FromResult(ResultadoOperacaoAplicativo.Ok("ok", [aplicativo]));
        }

        public Task<ResultadoOperacaoAplicativo> FecharAplicativoNormalAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok("ok", [aplicativo]));

        public Task<ResultadoOperacaoAplicativo> ReiniciarAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok("ok", [aplicativo]));
    }

    private sealed class ProvedorAgentesOciosoFake : IProvedorAgentes
    {
        public Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DiagnosticoAgente>>([]);

        public Task<DiagnosticoAgente> ConsultarAgenteAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => Task.FromResult(new DiagnosticoAgente(aplicativo, false, EstadoTarefaAgente.Ocioso, 0, 0, 0, true, "Ocioso"));
    }

    private sealed class ProvedorCotasVazioFake : IProvedorCotasOpenUsage
    {
        public Task<ResumoCotasOpenUsage> ConsultarCotasAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ResumoCotasOpenUsage(false, null, [], "Indisponível"));
    }

    private sealed class AmbienteOpenUsageFake : IAmbienteOpenUsageLocal
    {
        public ConfiguracaoPonteOpenUsageLocal? Config { get; set; }
        public string? Token { get; set; }
        public RespostaPonteOpenUsage RespostaHttp { get; set; } = new(false, 0, null, "bridge_unavailable");
        public RespostaPonteOpenUsage RespostaLan { get; set; } = new(false, 0, null, "bridge_unavailable");

        public ConfiguracaoPonteOpenUsageLocal? LerConfiguracaoQuotaRouter() => Config;
        public string? LerTokenPareadoCredentialManager() => Token;
        public Task<RespostaPonteOpenUsage> ConsultarSnapshotHttpLoopbackAsync(Uri bridgeBaseUrl, string token, CancellationToken cancellationToken)
            => Task.FromResult(RespostaHttp);
        public Task<RespostaPonteOpenUsage> ConsultarSnapshotLanLoopbackAsync(int porta, string token, string hostId, CancellationToken cancellationToken)
            => Task.FromResult(RespostaLan);
    }

    private sealed class ExecutorComOpenUsageFake(ResumoCotasOpenUsage resumo) : IExecutorSessaoWindows
    {
        public bool Chamado { get; private set; }
        public ResultadoExecutorSessaoWindows ApagarTelaSemBloquear() => new(true, "ok");
        public ResultadoExecutorSessaoWindows ReacenderTela() => new(true, "ok");
        public ResultadoExecutorSessaoWindows BloquearSessao() => new(true, "ok");
        public ResultadoExecutorSessaoWindows AjustarBrilho(int percentual) => new(true, "ok");
        public ResultadoExecutorSessaoWindows DefinirTempoDesligamentoVideo(int segundosTomada, int segundosBateria) => new(true, "ok");
        public ResultadoExecutorSessaoWindows DefinirInibicaoSuspensao(bool inibir, string? motivo) => new(true, "ok");
        public EstadoSessaoWindowsAtual ConsultarEstadoSessao() => new(false, false, 50, 600, 300, false);
        public ResultadoExecutorSessaoWindows ConsultarCotasOpenUsage()
        {
            Chamado = true;
            return new(true, resumo.MensagemPtBr, CotasOpenUsage: resumo);
        }
    }
}
