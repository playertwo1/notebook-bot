using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NotebookBot.Core;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Telemetria;
using NotebookBot.Core.Telegram;
using NotebookBot.Service;
using NotebookBot.Service.Telemetria;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// Testes de regressão e instrumentação para cache de metadados estáticos, atualização por TTL,
/// reuso de contadores PDH persistentes, descarte de coleções WMI e coleta sob demanda de processos.
/// Somente fakes: nenhum hardware, WMI, PDH ou enumeração real de processos é tocado.
/// </summary>
public sealed class OtimizacaoColetaTelemetriaTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    // ---------------------------------------------------------------------------------------------
    // 1) Cache boot-static de metadados WMI (Win32_VideoController, BatteryStaticData, BiosManager)
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ColetoresWindows_ConsultamMetadadosEstaticosWmiApenasUmaVezPorInstancia()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var leitorDesempenho = new LeitorDesempenhoFalso();
        var fabricaPdh = new FabricaPdhFalsa();
        var leitorBateria = new LeitorBateriaFalso();
        var leitorSamsung = new LeitorSamsungFalso();

        using var coletorDesempenho = new ColetorDesempenhoWindows(OpcoesColetaTelemetria.Padrao, relogio, leitorDesempenho, fabricaPdh);
        var coletorBateria = new ColetorBateriaWindows(OpcoesColetaTelemetria.Padrao, relogio, leitorBateria);
        var coletorSamsung = new ColetorSamsungWindows(leitorSamsung);

        for (var i = 0; i < 4; i++)
        {
            relogio.Avancar(TimeSpan.FromMinutes(20));
            var d = await coletorDesempenho.ColetarAsync(CancellationToken.None);
            var b = await coletorBateria.ColetarAsync(CancellationToken.None);
            var s = await coletorSamsung.ColetarAsync(CancellationToken.None);

            Assert.Equal("NVIDIA GeForce RTX 4060", d.NomeGpu.Valor);
            Assert.Equal(84000, b.CapacidadeOriginalMwh.Valor);
            Assert.Equal(EstadoColetor.Degradado, s.EstadoColetor);
        }

        Assert.Equal(1, leitorDesempenho.ChamadasNomeGpu);
        Assert.Equal(1, leitorBateria.ChamadasCapacidadeOriginal);
        Assert.Equal(1, leitorSamsung.ChamadasBiosManager);
    }

    [Fact]
    public async Task CacheEstatico_NaoMemorizaCancelamentoAntesDaPrimeiraLeituraValida()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var leitorDesempenho = new LeitorDesempenhoFalso();
        var fabricaPdh = new FabricaPdhFalsa();
        var leitorBateria = new LeitorBateriaFalso();
        var leitorSamsung = new LeitorSamsungFalso();

        using var coletorDesempenho = new ColetorDesempenhoWindows(OpcoesColetaTelemetria.Padrao, relogio, leitorDesempenho, fabricaPdh);
        var coletorBateria = new ColetorBateriaWindows(OpcoesColetaTelemetria.Padrao, relogio, leitorBateria);
        var coletorSamsung = new ColetorSamsungWindows(leitorSamsung);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coletorDesempenho.ColetarAsync(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coletorBateria.ColetarAsync(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coletorSamsung.ColetarAsync(cts.Token));

        var d = await coletorDesempenho.ColetarAsync(CancellationToken.None);
        var b = await coletorBateria.ColetarAsync(CancellationToken.None);
        var s = await coletorSamsung.ColetarAsync(CancellationToken.None);

        Assert.True(d.NomeGpu.Disponivel);
        Assert.True(b.CapacidadeOriginalMwh.Disponivel);
        Assert.Equal(EstadoColetor.Degradado, s.EstadoColetor);
        Assert.Equal(1, leitorDesempenho.ChamadasNomeGpu);
        Assert.Equal(1, leitorBateria.ChamadasCapacidadeOriginal);
        Assert.Equal(1, leitorSamsung.ChamadasBiosManager);
    }

    // ---------------------------------------------------------------------------------------------
    // 2) Atualização por TTL de saúde SSD (10 min) e saúde/ciclos de bateria (15 min)
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ColetorDesempenho_AtualizaSaudeSsdPorTtlEDetectorContinuaDetectandoCritico()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var leitor = new LeitorDesempenhoFalso { SaudeSsdAtual = "Saudável" };
        var fabricaPdh = new FabricaPdhFalsa();
        using var coletor = new ColetorDesempenhoWindows(OpcoesColetaTelemetria.Padrao, relogio, leitor, fabricaPdh);

        var s1 = await coletor.ColetarAsync(CancellationToken.None);
        Assert.Equal("Saudável", s1.SaudeSsd.Valor);
        Assert.Equal(1, leitor.ChamadasSaudeSsd);

        // Dentro do TTL de 10 minutos: reutiliza cache sem consultar WMI novamente.
        leitor.SaudeSsdAtual = "Crítico";
        relogio.Avancar(TimeSpan.FromMinutes(9));
        var s2 = await coletor.ColetarAsync(CancellationToken.None);
        Assert.Equal("Saudável", s2.SaudeSsd.Valor);
        Assert.Equal(1, leitor.ChamadasSaudeSsd);

        // Após expirar o TTL de 10 minutos: reconsulta MSFT_PhysicalDisk e reflete "Crítico".
        relogio.Avancar(TimeSpan.FromMinutes(1));
        var s3 = await coletor.ColetarAsync(CancellationToken.None);
        Assert.Equal("Crítico", s3.SaudeSsd.Valor);
        Assert.Equal(2, leitor.ChamadasSaudeSsd);

        // DetectorTransicoesTelemetria continua detectando transição para SSD crítico.
        var detector = new DetectorTransicoesTelemetria();
        var baseSnap = N3TelemetriaESensoresTests.CriarSnapshotSintetico(BaseUtc, true, 75, true, "wifi", 20, 40, 40, 50);
        Assert.Empty(detector.Avaliar(baseSnap with { Desempenho = s2 }));
        var eventos = detector.Avaliar(baseSnap with { ColetadoEmUtc = relogio.AgoraUtc, Desempenho = s3 });
        Assert.Contains(eventos, e => e.Tipo == TipoEventoTelemetria.SsdCritico);
    }

    [Fact]
    public async Task ColetorBateria_AtualizaCapacidadeAtualECiclosPorTtlMantendoBatteryStatusDinamico()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var leitor = new LeitorBateriaFalso
        {
            CapacidadeAtualMwh = 79000,
            Ciclos = 42,
            RemainingCapacity = 60000
        };
        var coletor = new ColetorBateriaWindows(OpcoesColetaTelemetria.Padrao, relogio, leitor);

        var b1 = await coletor.ColetarAsync(CancellationToken.None);
        Assert.Equal(79000, b1.CapacidadeAtualMwh.Valor);
        Assert.Equal(42, b1.Ciclos.Valor);
        Assert.Equal(60000, b1.CapacidadeRestanteMwh.Valor);
        Assert.Equal(1, leitor.ChamadasStatusBateria);
        Assert.Equal(1, leitor.ChamadasCapacidadeAtual);
        Assert.Equal(1, leitor.ChamadasCiclos);
        Assert.Equal(1, leitor.ChamadasCapacidadeOriginal);

        // Dentro do TTL de 15 minutos: BatteryStatus atualiza a cada ciclo, saúde/ciclos usam cache.
        leitor.RemainingCapacity = 55000;
        leitor.CapacidadeAtualMwh = 76000;
        leitor.Ciclos = 43;
        relogio.Avancar(TimeSpan.FromMinutes(14));

        var b2 = await coletor.ColetarAsync(CancellationToken.None);
        Assert.Equal(55000, b2.CapacidadeRestanteMwh.Valor);
        Assert.Equal(79000, b2.CapacidadeAtualMwh.Valor);
        Assert.Equal(42, b2.Ciclos.Valor);
        Assert.Equal(2, leitor.ChamadasStatusBateria);
        Assert.Equal(1, leitor.ChamadasCapacidadeAtual);
        Assert.Equal(1, leitor.ChamadasCiclos);

        // Após 15 minutos: saúde e ciclos são atualizados, DesignedCapacity segue estático.
        relogio.Avancar(TimeSpan.FromMinutes(1));
        var b3 = await coletor.ColetarAsync(CancellationToken.None);
        Assert.Equal(76000, b3.CapacidadeAtualMwh.Valor);
        Assert.Equal(43, b3.Ciclos.Valor);
        Assert.Equal(3, leitor.ChamadasStatusBateria);
        Assert.Equal(2, leitor.ChamadasCapacidadeAtual);
        Assert.Equal(2, leitor.ChamadasCiclos);
        Assert.Equal(1, leitor.ChamadasCapacidadeOriginal);
    }

    // ---------------------------------------------------------------------------------------------
    // 3) Reuso de contadores PDH persistentes, recuperação de erro, TTL e Dispose()
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ColetorDesempenho_ReutilizaContadoresPdhGpuERecuperaEmExcecaoEDescartaNoDispose()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var leitor = new LeitorDesempenhoFalso();
        var fabricaPdh = new FabricaPdhFalsa
        {
            InstanciasGpu =
            [
                "pid_100_luid_0x0_eng_0_engtype_3D",
                "pid_100_luid_0x0_eng_1_engtype_Copy",
                "pid_200_luid_0x0_eng_0_engtype_Compute"
            ],
            ValorPadraoGpu = 18.5f
        };

        var coletor = new ColetorDesempenhoWindows(OpcoesColetaTelemetria.Padrao, relogio, leitor, fabricaPdh);

        // 3 ciclos consecutivos dentro do TTL: 1 contador CPU + 2 contadores GPU (3D e Compute).
        for (var i = 0; i < 3; i++)
        {
            relogio.Avancar(TimeSpan.FromSeconds(30));
            var d = await coletor.ColetarAsync(CancellationToken.None);
            Assert.True(d.UsoGpuPercentual.Disponivel);
            Assert.Equal(37.0, d.UsoGpuPercentual.Valor);
        }

        Assert.Equal(1, fabricaPdh.EnumeracoesCategoria("GPU Engine"));
        Assert.Equal(2, fabricaPdh.ContadoresCriados("GPU Engine"));
        Assert.Equal(0, fabricaPdh.ContadoresDescartados("GPU Engine"));

        // Simula exceção de leitura (ex.: processo GPU encerrado) -> descarta antigos, reenumera e recupera no mesmo ciclo.
        fabricaPdh.FalharProximaLeituraEm("GPU Engine");
        fabricaPdh.InstanciasGpu = ["pid_300_luid_0x0_eng_0_engtype_3D"];
        fabricaPdh.ValorPadraoGpu = 22.0f;

        relogio.Avancar(TimeSpan.FromSeconds(30));
        var recuperado = await coletor.ColetarAsync(CancellationToken.None);
        Assert.True(recuperado.UsoGpuPercentual.Disponivel);
        Assert.Equal(22.0, recuperado.UsoGpuPercentual.Valor);
        Assert.Equal(2, fabricaPdh.EnumeracoesCategoria("GPU Engine"));
        Assert.Equal(3, fabricaPdh.ContadoresCriados("GPU Engine"));
        Assert.Equal(2, fabricaPdh.ContadoresDescartados("GPU Engine"));

        // Avança TTL de reenumeração PDH (5 min) -> reenumera e descarta anterior.
        relogio.Avancar(OpcoesColetaTelemetria.Padrao.IntervaloReenumeracaoContadoresPdh);
        _ = await coletor.ColetarAsync(CancellationToken.None);
        Assert.Equal(3, fabricaPdh.EnumeracoesCategoria("GPU Engine"));
        Assert.Equal(4, fabricaPdh.ContadoresCriados("GPU Engine"));
        Assert.Equal(3, fabricaPdh.ContadoresDescartados("GPU Engine"));

        // Dispose libera todos os contadores persistentes (CPU + GPU).
        coletor.Dispose();
        Assert.Equal(fabricaPdh.TotalContadoresCriados, fabricaPdh.TotalContadoresDescartados);
    }

    [Fact]
    public async Task ColetorTermico_ReutilizaContadoresPdhRecuperaComFallbackWmiEDescartaNoDispose()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var fabricaPdh = new FabricaPdhFalsa
        {
            InstanciasTermicas = [@"\_TZ.TZ00", @"\_TZ.TZ01"],
            ValorPadraoTermicoKelvin = 325.15f // 52.0 °C
        };
        var leitorWmi = new LeitorTermicoWmiFalso();

        var coletor = new ColetorTermicoWindows(OpcoesColetaTelemetria.Padrao, relogio, fabricaPdh, leitorWmi);

        for (var i = 0; i < 4; i++)
        {
            relogio.Avancar(TimeSpan.FromSeconds(30));
            var t = await coletor.ColetarAsync(CancellationToken.None);
            Assert.True(t.TemperaturaMaximaZonaAcpiCelsius.Disponivel);
            Assert.Equal(52.0, t.TemperaturaMaximaZonaAcpiCelsius.Valor);
            Assert.Equal(2, t.ZonasTermicas.Count);
        }

        Assert.Equal(1, fabricaPdh.EnumeracoesCategoria("Thermal Zone Information"));
        Assert.Equal(2, fabricaPdh.ContadoresCriados("Thermal Zone Information"));
        Assert.Equal(0, fabricaPdh.ContadoresDescartados("Thermal Zone Information"));
        Assert.Equal(0, leitorWmi.Chamadas);

        // Falha pontual em um contador -> descarta antigos, reenumera e recupera sem perder o ciclo.
        fabricaPdh.FalharProximaLeituraEm("Thermal Zone Information");
        fabricaPdh.ValorPadraoTermicoKelvin = 330.15f; // 57.0 °C
        relogio.Avancar(TimeSpan.FromSeconds(30));

        var recuperado = await coletor.ColetarAsync(CancellationToken.None);
        Assert.Equal(57.0, recuperado.TemperaturaMaximaZonaAcpiCelsius.Valor);
        Assert.Equal(2, fabricaPdh.EnumeracoesCategoria("Thermal Zone Information"));
        Assert.Equal(4, fabricaPdh.ContadoresCriados("Thermal Zone Information"));
        Assert.Equal(2, fabricaPdh.ContadoresDescartados("Thermal Zone Information"));
        Assert.Equal(0, leitorWmi.Chamadas);

        // Se PDH falhar completamente na enumeração, degrada para fallback WMI sem lançar exceção.
        fabricaPdh.LancarErroNaCategoriaTermica = true;
        relogio.Avancar(OpcoesColetaTelemetria.Padrao.IntervaloReenumeracaoContadoresPdh);
        var fallback = await coletor.ColetarAsync(CancellationToken.None);
        Assert.Equal(1, leitorWmi.Chamadas);
        Assert.Equal(61.5, fallback.TemperaturaMaximaZonaAcpiCelsius.Valor);

        coletor.Dispose();
        Assert.Equal(fabricaPdh.TotalContadoresCriados, fabricaPdh.TotalContadoresDescartados);
    }

    // ---------------------------------------------------------------------------------------------
    // 4) Varredura de processos sob demanda (worker periódico + /status vs /statuscompleto)
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task WorkerPeriodicoEComandosTelegram_ExecutamProcessScanSomenteEmStatusCompleto()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var leitorDesempenho = new LeitorDesempenhoFalso();
        var fabricaPdh = new FabricaPdhFalsa();
        using var coletorDesempenho = new ColetorDesempenhoWindows(OpcoesColetaTelemetria.Padrao, relogio, leitorDesempenho, fabricaPdh);

        var agregador = new AgregadorTelemetria(
            relogio,
            coletorDesempenho,
            new ColetorBateriaWindows(OpcoesColetaTelemetria.Padrao, relogio, new LeitorBateriaFalso()),
            new ColetorTermicoWindows(OpcoesColetaTelemetria.Padrao, relogio, fabricaPdh, new LeitorTermicoWmiFalso()),
            new ColetorRedeFixo(),
            new ColetorSamsungWindows(new LeitorSamsungFalso()));

        // 1) ColetorTelemetriaWorker periódico executa em modo Resumido (zero varreduras de processo).
        var diretorioTemp = Path.Combine(Path.GetTempPath(), $"nb-otim-{Guid.NewGuid():N}");
        Directory.CreateDirectory(diretorioTemp);
        try
        {
            var opcoesRapidas = OpcoesColetaTelemetria.Padrao with { IntervaloColetaPeriodica = TimeSpan.FromMilliseconds(30) };
            var motorAvisos = new MotorAvisosTelemetria(
                relogio,
                new CentralAvisosDescartavelTeste(),
                new RepositorioHistoricoNulo(),
                new RepositorioEstadoAvisos(diretorioTemp, relogio),
                opcoesRapidas.Limiares,
                () => TimeZoneInfo.Utc);

            using var worker = new ColetorTelemetriaWorker(
                NullLogger<ColetorTelemetriaWorker>.Instance,
                relogio,
                agregador,
                opcoesRapidas,
                motorAvisos);

            using var cts = new CancellationTokenSource();
            await worker.StartAsync(cts.Token);
            await Task.Delay(120);
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            if (Directory.Exists(diretorioTemp))
            {
                Directory.Delete(diretorioTemp, recursive: true);
            }
        }

        Assert.NotNull(agregador.UltimoSnapshot);
        Assert.Equal(0, leitorDesempenho.ChamadasTopProcessos);

        // 2) Telegram /status e callbacks atualizar_status / status executam em modo Resumido.
        var manipulador = new ManipuladorComandosTelemetriaTelegram(agregador);
        var statusVinculo = new StatusVinculoTelegram(true, 1L, "notebook_bot", true, 2L, "dono", Guid.NewGuid(), 1, false, null, null);

        var respStatus = await manipulador.ProcessarComandoAsync("/status", statusVinculo, 0, CancellationToken.None);
        var respAtualizar = await manipulador.ProcessarCallbackAsync("atualizar_status", statusVinculo, 0, CancellationToken.None);
        var respCbStatus = await manipulador.ProcessarCallbackAsync("status", statusVinculo, 0, CancellationToken.None);

        Assert.Contains("CPU:", respStatus);
        Assert.Contains("CPU:", respAtualizar);
        Assert.Contains("CPU:", respCbStatus);
        Assert.Equal(0, leitorDesempenho.ChamadasTopProcessos);

        // 3) Telegram /statuscompleto e callback statuscompleto executam varredura e renderizam TopConsumidoresRam.
        var respCompleto = await manipulador.ProcessarComandoAsync("/statuscompleto", statusVinculo, 0, CancellationToken.None);
        Assert.Contains("Top consumidores RAM:", respCompleto);
        Assert.Contains("chrome", respCompleto);
        Assert.Equal(1, leitorDesempenho.ChamadasTopProcessos);

        var respCbCompleto = await manipulador.ProcessarCallbackAsync("statuscompleto", statusVinculo, 0, CancellationToken.None);
        Assert.Contains("Top consumidores RAM:", respCbCompleto);
        Assert.Contains("chrome", respCbCompleto);
        Assert.Equal(2, leitorDesempenho.ChamadasTopProcessos);
    }

    // ---------------------------------------------------------------------------------------------
    // 5) Concorrência, DI real e contratos de descarte WMI / remoção de AdapterRAM
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ColetaConcorrenteResumidaECompleta_PermaneceSeguraSemVazamentoDeContadores()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var leitorDesempenho = new LeitorDesempenhoFalso();
        var fabricaPdh = new FabricaPdhFalsa();

        using var coletorDesempenho = new ColetorDesempenhoWindows(OpcoesColetaTelemetria.Padrao, relogio, leitorDesempenho, fabricaPdh);
        using var coletorTermico = new ColetorTermicoWindows(OpcoesColetaTelemetria.Padrao, relogio, fabricaPdh, new LeitorTermicoWmiFalso());
        var coletorBateria = new ColetorBateriaWindows(OpcoesColetaTelemetria.Padrao, relogio, new LeitorBateriaFalso());
        var coletorSamsung = new ColetorSamsungWindows(new LeitorSamsungFalso());

        var tarefas = Enumerable.Range(0, 12).Select(i => Task.Run(async () =>
        {
            var modo = i % 3 == 0 ? ModoColetaTelemetria.Completo : ModoColetaTelemetria.Resumido;
            var d = await coletorDesempenho.ColetarAsync(modo, CancellationToken.None);
            var b = await coletorBateria.ColetarAsync(CancellationToken.None);
            var t = await coletorTermico.ColetarAsync(CancellationToken.None);
            var s = await coletorSamsung.ColetarAsync(CancellationToken.None);

            Assert.True(d.NomeGpu.Disponivel);
            Assert.True(b.CapacidadeOriginalMwh.Disponivel);
            Assert.True(t.TemperaturaMaximaZonaAcpiCelsius.Disponivel);
            Assert.Equal(EstadoColetor.Degradado, s.EstadoColetor);
        }));

        await Task.WhenAll(tarefas);

        Assert.Equal(1, leitorDesempenho.ChamadasNomeGpu);
        Assert.Equal(4, leitorDesempenho.ChamadasTopProcessos);

        coletorDesempenho.Dispose();
        coletorTermico.Dispose();
        Assert.Equal(fabricaPdh.TotalContadoresCriados, fabricaPdh.TotalContadoresDescartados);
    }

    [Fact]
    public void ServiceDI_ResolveTodosOsColetoresOtimizadosEPreservaPadroesDeCadenciaETimeout()
    {
        Assert.Equal(TimeSpan.FromSeconds(2), OpcoesColetaTelemetria.Padrao.TimeoutPorColetor);
        Assert.Equal(TimeSpan.FromSeconds(30), OpcoesColetaTelemetria.Padrao.IntervaloColetaPeriodica);
        Assert.Equal(TimeSpan.FromMinutes(10), OpcoesColetaTelemetria.Padrao.IntervaloAtualizacaoSaudeSsd);
        Assert.Equal(TimeSpan.FromMinutes(15), OpcoesColetaTelemetria.Padrao.IntervaloAtualizacaoSaudeBateria);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AdicionarServicosNotebookBot();

        using var provider = services.BuildServiceProvider();

        var d1 = provider.GetRequiredService<IColetorDesempenho>();
        var d2 = provider.GetRequiredService<IColetorDesempenho>();
        var b1 = provider.GetRequiredService<IColetorBateria>();
        var t1 = provider.GetRequiredService<IColetorTermico>();
        var s1 = provider.GetRequiredService<IColetorSamsung>();

        Assert.Same(d1, d2);
        Assert.IsType<ColetorDesempenhoWindows>(d1);
        Assert.IsType<ColetorBateriaWindows>(b1);
        Assert.IsType<ColetorTermicoWindows>(t1);
        Assert.IsType<ColetorSamsungWindows>(s1);
        Assert.IsAssignableFrom<IDisposable>(d1);
        Assert.IsAssignableFrom<IDisposable>(t1);
    }

    [Fact]
    public void CodigoFonteTelemetria_DescartaTodaManagementObjectCollectionENaoConsultaAdapterRam()
    {
        var raiz = LocalizarRaizRepositorio();
        var pastaTelemetria = Path.Combine(raiz, "src", "NotebookBot.Service", "Telemetria");
        var arquivos = Directory.EnumerateFiles(pastaTelemetria, "*.cs", SearchOption.TopDirectoryOnly).ToArray();
        Assert.NotEmpty(arquivos);

        var regexGet = new Regex(@"\.Get\(\)", RegexOptions.CultureInvariant);
        var regexUsingGet = new Regex(@"\busing\s+var\s+\w+\s*=\s*\w+\.Get\(\)\s*;", RegexOptions.CultureInvariant);

        var totalChamadasGet = 0;
        foreach (var arquivo in arquivos)
        {
            var conteudo = File.ReadAllText(arquivo);
            Assert.DoesNotContain("AdapterRAM", conteudo, StringComparison.OrdinalIgnoreCase);

            var linhas = File.ReadAllLines(arquivo);
            foreach (var linha in linhas)
            {
                if (!regexGet.IsMatch(linha))
                {
                    continue;
                }

                totalChamadasGet++;
                Assert.True(
                    regexUsingGet.IsMatch(linha),
                    $"ManagementObjectSearcher.Get() sem 'using var' em {Path.GetFileName(arquivo)}: {linha.Trim()}");
            }
        }

        Assert.True(totalChamadasGet >= 6, $"Esperava ao menos 6 consultas WMI descartadas com using, encontradas {totalChamadasGet}.");
    }

    // ---------------------------------------------------------------------------------------------
    // 6) Instrumentação de 24 horas (2.880 ciclos de 30s): valida redução >85% de WMI, PDH e processos
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Instrumentacao24Horas_ReduzConsultasWmiContadoresPdhEVarredurasDeProcessosConformeMetas()
    {
        const int ciclosPorDia = 2880; // 24h a cada 30s
        var relogio = new RelogioFalso(BaseUtc);
        var leitorDesempenho = new LeitorDesempenhoFalso();
        var fabricaPdh = new FabricaPdhFalsa
        {
            InstanciasGpu =
            [
                "pid_1_luid_0x0_eng_0_engtype_3D",
                "pid_2_luid_0x0_eng_0_engtype_Compute",
                "pid_3_luid_0x0_eng_0_engtype_3D",
                "pid_4_luid_0x0_eng_0_engtype_3D"
            ],
            InstanciasTermicas = [@"\_TZ.TZ00", @"\_TZ.TZ01"]
        };
        var leitorBateria = new LeitorBateriaFalso();
        var leitorTermicoWmi = new LeitorTermicoWmiFalso();
        var leitorSamsung = new LeitorSamsungFalso();

        using var coletorDesempenho = new ColetorDesempenhoWindows(OpcoesColetaTelemetria.Padrao, relogio, leitorDesempenho, fabricaPdh);
        var coletorBateria = new ColetorBateriaWindows(OpcoesColetaTelemetria.Padrao, relogio, leitorBateria);
        using var coletorTermico = new ColetorTermicoWindows(OpcoesColetaTelemetria.Padrao, relogio, fabricaPdh, leitorTermicoWmi);
        var coletorSamsung = new ColetorSamsungWindows(leitorSamsung);

        var agregador = new AgregadorTelemetria(
            relogio,
            coletorDesempenho,
            coletorBateria,
            coletorTermico,
            new ColetorRedeFixo(),
            coletorSamsung);

        for (var i = 0; i < ciclosPorDia; i++)
        {
            if (i > 0)
            {
                relogio.Avancar(OpcoesColetaTelemetria.Padrao.IntervaloColetaPeriodica);
            }

            _ = await agregador.ColetarAgoraAsync(ModoColetaTelemetria.Resumido, CancellationToken.None);
        }

        // Baseline anterior por ciclo: 7 consultas WMI (MSFT_PhysicalDisk, Win32_VideoController,
        // BatteryStatus, BatteryFullChargedCapacity, BatteryStaticData, BatteryCycleCount, BiosManager) = 20.160/dia.
        const int baselineWmiDiario = ciclosPorDia * 7;
        var totalWmiOtimizado =
            leitorDesempenho.ChamadasSaudeSsd
            + leitorDesempenho.ChamadasNomeGpu
            + leitorBateria.ChamadasStatusBateria
            + leitorBateria.ChamadasCapacidadeAtual
            + leitorBateria.ChamadasCapacidadeOriginal
            + leitorBateria.ChamadasCiclos
            + leitorSamsung.ChamadasBiosManager
            + leitorTermicoWmi.Chamadas;

        // Esperado: 2880 (BatteryStatus) + 144 (SSD 10m) + 96 (FullCharged 15m) + 96 (Cycles 15m) + 3 (estáticos) = 3219 (~84% redução; >84% vs 20.160).
        Assert.Equal(ciclosPorDia, leitorBateria.ChamadasStatusBateria);
        Assert.Equal(1, leitorDesempenho.ChamadasNomeGpu);
        Assert.Equal(1, leitorBateria.ChamadasCapacidadeOriginal);
        Assert.Equal(1, leitorSamsung.ChamadasBiosManager);
        Assert.Equal(144, leitorDesempenho.ChamadasSaudeSsd);
        Assert.Equal(96, leitorBateria.ChamadasCapacidadeAtual);
        Assert.Equal(96, leitorBateria.ChamadasCiclos);
        Assert.True(
            totalWmiOtimizado <= 3300 && totalWmiOtimizado < baselineWmiDiario * 0.17,
            $"Total WMI diário esperado <= 3300, obtido {totalWmiOtimizado} (baseline {baselineWmiDiario}).");

        // Baseline anterior de alocações PDH efêmeras: 2880 * (4 GPU + 2 Thermal) = 17.280 alocações/dia (até 92.160+ com 32 GPUs).
        // Com reuso persistente + TTL de 5 min: 288 reenumerações * 6 contadores + 1 CPU = 1.729 alocações (redução de ~90%).
        var baselinePdhEfemero = ciclosPorDia * (fabricaPdh.InstanciasGpu.Count + fabricaPdh.InstanciasTermicas.Count);
        Assert.True(
            fabricaPdh.TotalContadoresCriados < baselinePdhEfemero * 0.15,
            $"Alocações PDH diárias esperadas < 15% do baseline ({baselinePdhEfemero}), obtido {fabricaPdh.TotalContadoresCriados}.");

        // Zero varreduras Process.GetProcesses() nos 2.880 ciclos periódicos.
        Assert.Equal(0, leitorDesempenho.ChamadasTopProcessos);

        // Uma chamada /statuscompleto sob demanda dispara exatamente 1 varredura de processos.
        var completo = await agregador.ColetarAgoraAsync(ModoColetaTelemetria.Completo, CancellationToken.None);
        Assert.Equal(1, leitorDesempenho.ChamadasTopProcessos);
        Assert.NotEmpty(completo.Desempenho.TopConsumidoresRam);
    }

    // ---------------------------------------------------------------------------------------------
    // Fakes determinísticos
    // ---------------------------------------------------------------------------------------------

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

        throw new DirectoryNotFoundException("Não foi possível localizar NotebookBot.sln.");
    }

    private sealed class LeitorDesempenhoFalso : ILeitorDesempenhoSistema
    {
        private int _chamadasSaudeSsd;
        private int _chamadasNomeGpu;
        private int _chamadasTopProcessos;

        public string SaudeSsdAtual { get; set; } = "Saudável";
        public int ChamadasSaudeSsd => Volatile.Read(ref _chamadasSaudeSsd);
        public int ChamadasNomeGpu => Volatile.Read(ref _chamadasNomeGpu);
        public int ChamadasTopProcessos => Volatile.Read(ref _chamadasTopProcessos);

        public (ValorTelemetria<double> UsadaGb, ValorTelemetria<double> TotalGb, ValorTelemetria<double> UsoPct) LerMemoria()
            => (
                ValorTelemetria<double>.Medido(12.0, "GB", "Fake"),
                ValorTelemetria<double>.Medido(32.0, "GB", "Fake"),
                ValorTelemetria<double>.Medido(37.5, "%", "Fake"));

        public (ValorTelemetria<double> LivreGb, ValorTelemetria<double> TotalGb, ValorTelemetria<double> UsoPct) LerEspacoDisco()
            => (
                ValorTelemetria<double>.Medido(500.0, "GB", "Fake"),
                ValorTelemetria<double>.Medido(1000.0, "GB", "Fake"),
                ValorTelemetria<double>.Medido(50.0, "%", "Fake"));

        public ValorTelemetria<string> LerSaudeSsd(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _chamadasSaudeSsd);
            return ValorTelemetria<string>.Medido(SaudeSsdAtual, string.Empty, "MSFT_PhysicalDisk");
        }

        public ValorTelemetria<string> LerNomeGpu(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _chamadasNomeGpu);
            return ValorTelemetria<string>.Medido("NVIDIA GeForce RTX 4060", string.Empty, "Win32_VideoController");
        }

        public (IReadOnlyList<ConsumidorRam> Top, ValorTelemetria<int> TotalProcessos) LerTopConsumidoresRam(
            int quantidade,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _chamadasTopProcessos);
            return (
                [new ConsumidorRam("chrome", 842.5, OrigemLeituraSensor.Medido)],
                ValorTelemetria<int>.Medido(140, "processos", "Process"));
        }
    }

    private sealed class LeitorBateriaFalso : ILeitorBateriaSistema
    {
        private int _chamadasStatusBateria;
        private int _chamadasCapacidadeAtual;
        private int _chamadasCapacidadeOriginal;
        private int _chamadasCiclos;

        public double CapacidadeAtualMwh { get; set; } = 78827;
        public int Ciclos { get; set; } = 43;
        public double RemainingCapacity { get; set; } = 72000;

        public int ChamadasStatusBateria => Volatile.Read(ref _chamadasStatusBateria);
        public int ChamadasCapacidadeAtual => Volatile.Read(ref _chamadasCapacidadeAtual);
        public int ChamadasCapacidadeOriginal => Volatile.Read(ref _chamadasCapacidadeOriginal);
        public int ChamadasCiclos => Volatile.Read(ref _chamadasCiclos);

        public LeituraEnergiaSistema? LerSystemPowerStatus() => new(1, 8, 91, 14400);

        public LeituraStatusBateriaWmi? LerStatusBateriaWmi(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _chamadasStatusBateria);
            return new LeituraStatusBateriaWmi(true, true, false, 15000, 0, RemainingCapacity);
        }

        public ValorTelemetria<double> LerCapacidadeAtualWmi(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _chamadasCapacidadeAtual);
            return ValorTelemetria<double>.Medido(CapacidadeAtualMwh, "mWh", "WMI BatteryFullChargedCapacity");
        }

        public ValorTelemetria<double> LerCapacidadeOriginalWmi(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _chamadasCapacidadeOriginal);
            return ValorTelemetria<double>.Medido(84000, "mWh", "WMI BatteryStaticData");
        }

        public ValorTelemetria<int> LerCiclosWmi(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _chamadasCiclos);
            return ValorTelemetria<int>.Medido(Ciclos, "ciclos", "WMI BatteryCycleCount");
        }
    }

    private sealed class LeitorTermicoWmiFalso : ILeitorTermicoWmi
    {
        private int _chamadas;
        public int Chamadas => Volatile.Read(ref _chamadas);

        public IReadOnlyList<LeituraZonaTermica> LerZonasAcpiWmi(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _chamadas);
            return [new LeituraZonaTermica(@"\_TZ.TZ00", ValorTelemetria<double>.Medido(61.5, "°C", "WMI MSAcpi_ThermalZoneTemperature"))];
        }
    }

    private sealed class LeitorSamsungFalso : ILeitorSamsungWmi
    {
        private int _chamadas;
        public int ChamadasBiosManager => Volatile.Read(ref _chamadas);

        public SamsungSistema SondarBiosManager(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _chamadas);
            return SamsungSistema.Indisponivel(EstadoColetor.Degradado, "BiosManager sem instâncias");
        }
    }

    private sealed class FabricaPdhFalsa : IFabricaContadoresPdh
    {
        private readonly object _trava = new();
        private readonly Dictionary<string, int> _enumeracoes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _criados = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _descartados = new(StringComparer.Ordinal);
        private readonly HashSet<string> _falharProximaLeitura = new(StringComparer.Ordinal);

        public IReadOnlyList<string> InstanciasGpu { get; set; } = ["pid_1_luid_0x0_eng_0_engtype_3D"];
        public IReadOnlyList<string> InstanciasTermicas { get; set; } = [@"\_TZ.TZ00"];
        public float ValorPadraoCpu { get; set; } = 24.5f;
        public float ValorPadraoGpu { get; set; } = 15.0f;
        public float ValorPadraoTermicoKelvin { get; set; } = 325.15f;
        public bool LancarErroNaCategoriaTermica { get; set; }

        public int EnumeracoesCategoria(string categoria)
        {
            lock (_trava)
            {
                return _enumeracoes.GetValueOrDefault(categoria);
            }
        }

        public int ContadoresCriados(string categoria)
        {
            lock (_trava)
            {
                return _criados.GetValueOrDefault(categoria);
            }
        }

        public int ContadoresDescartados(string categoria)
        {
            lock (_trava)
            {
                return _descartados.GetValueOrDefault(categoria);
            }
        }

        public int TotalContadoresCriados
        {
            get
            {
                lock (_trava)
                {
                    return _criados.Values.Sum();
                }
            }
        }

        public int TotalContadoresDescartados
        {
            get
            {
                lock (_trava)
                {
                    return _descartados.Values.Sum();
                }
            }
        }

        public void FalharProximaLeituraEm(string categoria)
        {
            lock (_trava)
            {
                _falharProximaLeitura.Add(categoria);
            }
        }

        public IContadorDesempenho? CriarContadorCpu()
        {
            RegistrarCriacao("CPU");
            return new ContadorFalso(this, "CPU", "_Total", () => ValorPadraoCpu);
        }

        public IReadOnlyList<string> ObterInstanciasCategoria(string categoria)
        {
            lock (_trava)
            {
                _enumeracoes[categoria] = _enumeracoes.GetValueOrDefault(categoria) + 1;
            }

            if (categoria == "Thermal Zone Information")
            {
                if (LancarErroNaCategoriaTermica)
                {
                    throw new InvalidOperationException("Categoria PDH térmica indisponível");
                }

                return InstanciasTermicas;
            }

            if (categoria == "GPU Engine")
            {
                return InstanciasGpu;
            }

            return [];
        }

        public IContadorDesempenho CriarContador(string categoria, string contador, string instancia)
        {
            RegistrarCriacao(categoria);
            Func<float> leitor = categoria == "Thermal Zone Information"
                ? () => ValorPadraoTermicoKelvin
                : () => ValorPadraoGpu;

            return new ContadorFalso(this, categoria, instancia, leitor);
        }

        private void RegistrarCriacao(string categoria)
        {
            lock (_trava)
            {
                _criados[categoria] = _criados.GetValueOrDefault(categoria) + 1;
            }
        }

        private void RegistrarDescarte(string categoria)
        {
            lock (_trava)
            {
                _descartados[categoria] = _descartados.GetValueOrDefault(categoria) + 1;
            }
        }

        private bool ConsumirFalhaPendente(string categoria)
        {
            lock (_trava)
            {
                return _falharProximaLeitura.Remove(categoria);
            }
        }

        private sealed class ContadorFalso(
            FabricaPdhFalsa fabrica,
            string categoria,
            string nomeInstancia,
            Func<float> obterValor) : IContadorDesempenho
        {
            private int _descartado;

            public string NomeInstancia { get; } = nomeInstancia;

            public float ProximoValor()
            {
                if (Volatile.Read(ref _descartado) != 0)
                {
                    throw new ObjectDisposedException(nameof(ContadorFalso));
                }

                if (fabrica.ConsumirFalhaPendente(categoria))
                {
                    throw new InvalidOperationException("Instância PDH removida");
                }

                return obterValor();
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _descartado, 1) == 0)
                {
                    fabrica.RegistrarDescarte(categoria);
                }
            }
        }
    }

    private sealed class ColetorRedeFixo : IColetorRede
    {
        public Task<RedeSistema> ColetarAsync(CancellationToken cancellationToken)
            => Task.FromResult(N3TelemetriaESensoresTests.CriarRedeSintetica());
    }

    private sealed class RepositorioHistoricoNulo : IRepositorioHistorico
    {
        public Task RegistrarAmostrasAsync(IReadOnlyList<AmostraHistorico> amostras, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RegistrarEventoAsync(EventoHistorico evento, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<SerieHistorico> ObterSerieAsync(MetricaHistorico metrica, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(new SerieHistorico(metrica, string.Empty, string.Empty, []));

        public Task<IReadOnlyDictionary<MetricaHistorico, SerieHistorico>> ObterSeriesAsync(IReadOnlyCollection<MetricaHistorico> metricas, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyDictionary<MetricaHistorico, SerieHistorico>>(new Dictionary<MetricaHistorico, SerieHistorico>());

        public Task<IReadOnlyList<EventoHistorico>> ObterEventosAsync(DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<EventoHistorico>>([]);

        public Task<IReadOnlyList<EventoHistorico>> ObterEventosRecentesPorCategoriaAsync(string categoria, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, int limite, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<EventoHistorico>>([]);

        public Task<IReadOnlyList<ResumoDiario>> ObterResumosDiariosAsync(DateOnly inicio, DateOnly fim, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ResumoDiario>>([]);

        public Task<IReadOnlyList<ResumoMensal>> ObterResumosMensaisAsync(int anoInicio, int mesInicio, int anoFim, int mesFim, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ResumoMensal>>([]);

        public Task<ResultadoManutencaoHistorico> ConsolidarEExpurgarAsync(DateTimeOffset agoraUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(new ResultadoManutencaoHistorico(0, 0, 0));
    }
}
