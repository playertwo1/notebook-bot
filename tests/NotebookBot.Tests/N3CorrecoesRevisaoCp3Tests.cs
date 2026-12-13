using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text;
using NotebookBot.Core;
using NotebookBot.Core.Telegram;
using NotebookBot.Core.Telemetria;
using NotebookBot.Service.Telemetria;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// Regressões da revisão do CP3: prazo real por coletor (inclusive bloqueio síncrono), no máximo uma chamada
/// em voo por coletor, identidade Wi-Fi opaca/efêmera e detecção de troca sem repetição nem exposição de nomes.
/// Somente fakes: nenhum hardware, WMI, WLAN API ou rede real é tocado.
/// </summary>
public sealed class N3CorrecoesRevisaoCp3Tests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 13, 15, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan PrazoColeta = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan LimiteDeEspera = TimeSpan.FromSeconds(1.5);

    // ---------------------------------------------------------------------------------------------
    // 1) Prazo real por coletor
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Agregador_ImpoePrazoRealAColetorQueIgnoraTokenEBloqueiaSincronamente()
    {
        using var portao = new ManualResetEventSlim(false);
        var termico = new ColetorTermicoBloqueanteSimulado(portao, TimeSpan.FromSeconds(2));
        var agregador = CriarAgregador(termico);

        try
        {
            var cronometro = Stopwatch.StartNew();
            var snapshot = await agregador.ColetarAgoraAsync();
            cronometro.Stop();

            Assert.True(
                cronometro.Elapsed < LimiteDeEspera,
                $"A coleta deveria encerrar no prazo, mas levou {cronometro.Elapsed.TotalMilliseconds:0}ms.");
            Assert.Equal(EstadoColetor.Timeout, snapshot.Termico.EstadoColetor);
            Assert.Contains(snapshot.DiagnosticosColetores, d => d.NomeColetor == "Térmico" && d.Estado == EstadoColetor.Timeout);
            Assert.Equal(EstadoColetor.Ok, snapshot.Desempenho.EstadoColetor);
        }
        finally
        {
            portao.Set();
        }
    }

    [Fact]
    public async Task Agregador_PreservaCancelamentoExternoMesmoComColetorQueIgnoraToken()
    {
        using var portao = new ManualResetEventSlim(false);
        var termico = new ColetorTermicoBloqueanteSimulado(portao, TimeSpan.FromSeconds(2));
        var agregador = CriarAgregador(termico, timeout: TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(100));

        try
        {
            var cronometro = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => agregador.ColetarAgoraAsync(cts.Token));
            cronometro.Stop();

            Assert.True(
                cronometro.Elapsed < LimiteDeEspera,
                $"O cancelamento externo deveria ser imediato, mas levou {cronometro.Elapsed.TotalMilliseconds:0}ms.");
        }
        finally
        {
            portao.Set();
        }
    }

    [Fact]
    public async Task Agregador_NaoAcumulaChamadasEmVooEVoltaAColetarQuandoACorridaAnteriorConclui()
    {
        using var portao = new ManualResetEventSlim(false);
        var termico = new ColetorTermicoBloqueanteSimulado(portao, TimeSpan.FromSeconds(4));
        var agregador = CriarAgregador(termico);

        try
        {
            for (var i = 0; i < 4; i++)
            {
                var snapshot = await agregador.ColetarAgoraAsync();
                Assert.Equal(EstadoColetor.Timeout, snapshot.Termico.EstadoColetor);
            }

            Assert.Equal(1, termico.Chamadas);

            portao.Set();

            SnapshotSistema? recuperado = null;
            var limite = Stopwatch.StartNew();
            while (limite.Elapsed < TimeSpan.FromSeconds(5))
            {
                recuperado = await agregador.ColetarAgoraAsync();
                if (recuperado.Termico.EstadoColetor != EstadoColetor.Timeout)
                {
                    break;
                }

                await Task.Delay(20);
            }

            Assert.NotNull(recuperado);
            Assert.NotEqual(EstadoColetor.Timeout, recuperado!.Termico.EstadoColetor);
            Assert.True(recuperado.Termico.TemperaturaMaximaZonaAcpiCelsius.Disponivel);
            Assert.Equal(2, termico.Chamadas);
        }
        finally
        {
            portao.Set();
        }
    }

    [Fact]
    public async Task Agregador_ObservaFalhaTardiaDeColetorAbandonado_SemExcecaoNaoObservada()
    {
        var naoObservadas = new List<Exception>();
        void Observador(object? remetente, UnobservedTaskExceptionEventArgs e)
        {
            lock (naoObservadas)
            {
                naoObservadas.AddRange(e.Exception.Flatten().InnerExceptions);
            }

            e.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += Observador;
        try
        {
            using var portao = new ManualResetEventSlim(false);
            var termico = new ColetorTermicoBloqueanteSimulado(portao, TimeSpan.FromSeconds(4), falharAoLiberar: true);
            var agregador = CriarAgregador(termico);

            var snapshot = await agregador.ColetarAgoraAsync();
            Assert.Equal(EstadoColetor.Timeout, snapshot.Termico.EstadoColetor);

            portao.Set();
            Assert.True(termico.Concluiu.Wait(TimeSpan.FromSeconds(3)));
            await Task.Delay(100);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            lock (naoObservadas)
            {
                Assert.DoesNotContain(naoObservadas, e => e is FalhaTardiaSimuladaException);
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Observador;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // 2) Detecção de troca de Wi-Fi com identidade opaca (sem nome, sem repetição)
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void Detector_TrocaDeWifi_NaoExpoeIdentidadeNemNomeNoEvento()
    {
        var detector = new DetectorTransicoesTelemetria();

        Assert.Empty(detector.Avaliar(SnapshotWifi(0, "opaco-aaaa1111")));
        var eventos = detector.Avaliar(SnapshotWifi(30, "opaco-bbbb2222"));

        var troca = Assert.Single(eventos, e => e.Tipo == TipoEventoTelemetria.WifiTrocado);
        Assert.DoesNotContain("opaco-", troca.DescricaoPtBr, StringComparison.Ordinal);
        Assert.DoesNotContain("aaaa1111", troca.DescricaoPtBr, StringComparison.Ordinal);
        Assert.DoesNotContain("bbbb2222", troca.DescricaoPtBr, StringComparison.Ordinal);
        Assert.Equal(OrigemLeituraSensor.Medido, troca.OrigemLeitura);
    }

    [Fact]
    public void Detector_TrocaAParaBParaB_EmiteUmaUnicaVezEVoltaAEmitirSoNaProximaTroca()
    {
        var detector = new DetectorTransicoesTelemetria();
        var trocas = 0;

        foreach (var (segundos, identidade) in new[]
                 {
                     (0, "opaco-A"), (30, "opaco-B"), (60, "opaco-B"), (90, "opaco-B"), (120, "opaco-A")
                 })
        {
            trocas += detector.Avaliar(SnapshotWifi(segundos, identidade))
                .Count(e => e.Tipo == TipoEventoTelemetria.WifiTrocado);
        }

        Assert.Equal(2, trocas);
    }

    [Fact]
    public void Detector_TrocaDeWifiAposDesconexaoTemporaria_EmiteSoSeIdentidadeDiferir()
    {
        var detector = new DetectorTransicoesTelemetria();

        Assert.Empty(detector.Avaliar(SnapshotWifi(0, "opaco-A")));
        Assert.DoesNotContain(detector.Avaliar(SnapshotWifiDesconectado(30)), e => e.Tipo == TipoEventoTelemetria.WifiTrocado);

        // Reconectou na mesma rede: não é troca.
        Assert.DoesNotContain(detector.Avaliar(SnapshotWifi(60, "opaco-A")), e => e.Tipo == TipoEventoTelemetria.WifiTrocado);

        Assert.DoesNotContain(detector.Avaliar(SnapshotWifiDesconectado(90)), e => e.Tipo == TipoEventoTelemetria.WifiTrocado);

        // Reconectou em outra rede: troca única.
        var eventos = detector.Avaliar(SnapshotWifi(120, "opaco-B"));
        Assert.Single(eventos, e => e.Tipo == TipoEventoTelemetria.WifiTrocado);
        Assert.DoesNotContain(detector.Avaliar(SnapshotWifi(150, "opaco-B")), e => e.Tipo == TipoEventoTelemetria.WifiTrocado);
    }

    [Fact]
    public void Detector_IdentidadeIndisponivelPorAcessoNegado_NaoEmiteTrocaNemInventaIdentidade()
    {
        var detector = new DetectorTransicoesTelemetria();

        Assert.Empty(detector.Avaliar(SnapshotWifi(0, "opaco-A")));

        foreach (var segundos in new[] { 30, 60, 90 })
        {
            Assert.DoesNotContain(
                detector.Avaliar(SnapshotWifi(segundos, identidade: null)),
                e => e.Tipo == TipoEventoTelemetria.WifiTrocado);
        }

        Assert.DoesNotContain(detector.Avaliar(SnapshotWifi(120, "opaco-A")), e => e.Tipo == TipoEventoTelemetria.WifiTrocado);
    }

    [Fact]
    public void PaineisTelegram_NuncaExibemIdentidadeOpacaDeWifi()
    {
        var status = new StatusVinculoTelegram(true, 1L, "bot_teste", true, 2L, "dono", Guid.NewGuid(), 1, false, null, null);
        var snapshot = SnapshotWifi(0, "opaco-SEGREDO-9f9f");

        var resumido = FormatadorPainelTelemetria.FormatarStatusResumido(status, 0, snapshot);
        var completo = FormatadorPainelTelemetria.FormatarStatusCompleto(status, 0, snapshot);

        Assert.DoesNotContain("SEGREDO", resumido, StringComparison.Ordinal);
        Assert.DoesNotContain("SEGREDO", completo, StringComparison.Ordinal);
        Assert.DoesNotContain("9f9f", completo, StringComparison.Ordinal);
    }


    // ---------------------------------------------------------------------------------------------
    // 3) ColetorRedeWindows com fakes: identidade opaca, sinal e degradação (sem WLAN API real)
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ColetorRede_WifiConectado_GeraIdentidadeOpacaEfemeraESinal_SemExporNemReterSsid()
    {
        var ssidA = Encoding.UTF8.GetBytes("MinhaRedeSecreta");
        var wlan = new LeitorWlanFalso(LeituraWlan.Conectada(ssidA, 72));
        var coletor = CriarColetorRede(InterfaceWifi(), wlan);

        var rede = await coletor.ColetarAsync(CancellationToken.None);

        Assert.True(rede.IdentidadeWifiEfemera.Disponivel);
        Assert.Equal(OrigemLeituraSensor.Medido, rede.IdentidadeWifiEfemera.Origem);
        Assert.StartsWith("wifi-", rede.IdentidadeWifiEfemera.Valor, StringComparison.Ordinal);
        Assert.DoesNotContain("secreta", rede.IdentidadeWifiEfemera.Valor, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Rede", rede.IdentidadeWifiEfemera.Valor, StringComparison.OrdinalIgnoreCase);
        Assert.True(rede.SinalWifiPercentual.Disponivel);
        Assert.Equal(72, rede.SinalWifiPercentual.Valor);
        Assert.Equal(OrigemLeituraSensor.Medido, rede.SinalWifiPercentual.Origem);
        Assert.Equal(EstadoColetor.Ok, rede.EstadoColetor);

        // O coletor não retém o SSID bruto entregue pelo leitor.
        Assert.All(ssidA, b => Assert.Equal(0, b));

        // Nenhum campo do snapshot de rede carrega o nome.
        Assert.DoesNotContain("secreta", rede.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ColetorRede_IdentidadeEstavelNaMesmaRedeDistintaEntreRedesEEfemeraEntreInstancias()
    {
        var wlan = new LeitorWlanFalso(
            LeituraWlan.Conectada(Encoding.UTF8.GetBytes("RedeA"), 60),
            LeituraWlan.Conectada(Encoding.UTF8.GetBytes("RedeA"), 61),
            LeituraWlan.Conectada(Encoding.UTF8.GetBytes("RedeB"), 62));
        var coletor = CriarColetorRede(InterfaceWifi(), wlan);

        var a1 = (await coletor.ColetarAsync(CancellationToken.None)).IdentidadeWifiEfemera.Valor;
        var a2 = (await coletor.ColetarAsync(CancellationToken.None)).IdentidadeWifiEfemera.Valor;
        var b = (await coletor.ColetarAsync(CancellationToken.None)).IdentidadeWifiEfemera.Valor;

        Assert.Equal(a1, a2);
        Assert.NotEqual(a1, b);

        var outroColetor = CriarColetorRede(
            InterfaceWifi(),
            new LeitorWlanFalso(LeituraWlan.Conectada(Encoding.UTF8.GetBytes("RedeA"), 60)));
        var aOutraInstancia = (await outroColetor.ColetarAsync(CancellationToken.None)).IdentidadeWifiEfemera.Valor;

        Assert.NotEqual(a1, aOutraInstancia);
    }

    [Fact]
    public async Task ColetorRede_AcessoNegadoNaWlan_DegradaParaIndisponivelSemExcecaoENomeNenhum()
    {
        var coletor = CriarColetorRede(InterfaceWifi(), new LeitorWlanFalso(LeituraWlan.AcessoNegado()));

        var rede = await coletor.ColetarAsync(CancellationToken.None);

        Assert.False(rede.IdentidadeWifiEfemera.Disponivel);
        Assert.Equal(OrigemLeituraSensor.Indisponivel, rede.IdentidadeWifiEfemera.Origem);
        Assert.Contains("Acesso negado", rede.IdentidadeWifiEfemera.MotivoIndisponibilidade, StringComparison.Ordinal);
        Assert.False(rede.SinalWifiPercentual.Disponivel);
        Assert.Equal(EstadoColetor.Degradado, rede.EstadoColetor);
        Assert.True(rede.WifiConectado.Valor);
        Assert.Equal("Wi-Fi", rede.TipoConexao.Valor);
    }

    [Fact]
    public async Task ColetorRede_LeitorWlanQueLancaExcecao_DegradaSemPropagar()
    {
        var coletor = CriarColetorRede(InterfaceWifi(), new LeitorWlanFalso(new InvalidOperationException("falha simulada")));

        var rede = await coletor.ColetarAsync(CancellationToken.None);

        Assert.False(rede.IdentidadeWifiEfemera.Disponivel);
        Assert.Equal(EstadoColetor.Degradado, rede.EstadoColetor);
    }

    [Fact]
    public async Task ColetorRede_SinalForaDaFaixa_NaoInventaSinalMantendoIdentidade()
    {
        var coletor = CriarColetorRede(
            InterfaceWifi(),
            new LeitorWlanFalso(LeituraWlan.Conectada(Encoding.UTF8.GetBytes("RedeA"), 400)));

        var rede = await coletor.ColetarAsync(CancellationToken.None);

        Assert.True(rede.IdentidadeWifiEfemera.Disponivel);
        Assert.False(rede.SinalWifiPercentual.Disponivel);
    }

    [Fact]
    public async Task ColetorRede_ConexaoEthernetOuSemInterface_NaoConsultaWlan()
    {
        var wlan = new LeitorWlanFalso(LeituraWlan.Conectada(Encoding.UTF8.GetBytes("RedeA"), 80));
        var ethernet = new InterfaceRedeAtiva(NetworkInterfaceType.Ethernet, 1_000_000_000, 10, 10, true);

        var rede = await CriarColetorRede(ethernet, wlan).ColetarAsync(CancellationToken.None);
        Assert.False(rede.WifiConectado.Valor);
        Assert.False(rede.IdentidadeWifiEfemera.Disponivel);
        Assert.Equal(EstadoColetor.Ok, rede.EstadoColetor);

        var semInterface = await CriarColetorRede(null, wlan).ColetarAsync(CancellationToken.None);
        Assert.Equal("Desconectado", semInterface.TipoConexao.Valor);

        Assert.Equal(0, wlan.Chamadas);
    }

    [Fact]
    public async Task Integracao_AgregadorComColetorDeRedeFake_DetectaTrocaAParaBParaBUmaVezSemExporNomes()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var wlan = new LeitorWlanFalso(
            LeituraWlan.Conectada(Encoding.UTF8.GetBytes("CasaDoFulano"), 80),
            LeituraWlan.Conectada(Encoding.UTF8.GetBytes("TrabalhoDoFulano"), 70),
            LeituraWlan.Conectada(Encoding.UTF8.GetBytes("TrabalhoDoFulano"), 71),
            LeituraWlan.AcessoNegado(),
            LeituraWlan.Conectada(Encoding.UTF8.GetBytes("TrabalhoDoFulano"), 72));
        var agregador = new AgregadorTelemetria(
            relogio,
            new ColetorDesempenhoFixo(),
            new ColetorBateriaFixo(),
            new ColetorTermicoFixo(),
            CriarColetorRede(InterfaceWifi(), wlan, relogio),
            new ColetorSamsungFixo(),
            timeoutPorColetor: TimeSpan.FromSeconds(2));

        SnapshotSistema? ultimo = null;
        for (var i = 0; i < 5; i++)
        {
            relogio.Avancar(TimeSpan.FromSeconds(30));
            ultimo = await agregador.ColetarAgoraAsync();
        }

        var trocas = agregador.HistoricoEventosRecentes.Where(e => e.Tipo == TipoEventoTelemetria.WifiTrocado).ToArray();
        var troca = Assert.Single(trocas);
        Assert.DoesNotContain("Fulano", troca.DescricaoPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("wifi-", troca.DescricaoPtBr, StringComparison.Ordinal);
        Assert.Equal(5, wlan.Chamadas);

        var painel = FormatadorPainelTelemetria.FormatarStatusCompleto(
            new StatusVinculoTelegram(true, 1L, "bot_teste", true, 2L, "dono", Guid.NewGuid(), 1, false, null, null),
            0,
            ultimo);
        Assert.DoesNotContain("Fulano", painel, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ultimo!.Rede.IdentidadeWifiEfemera.Valor ?? "__nunca__", painel, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Integracao_LeitorWlanQueIgnoraTokenEBloqueia_RedeEntraEmTimeoutSemAcumularEVoltaAoConcluir()
    {
        var relogio = new RelogioFalso(BaseUtc);
        using var portao = new ManualResetEventSlim(false);
        var wlan = new LeitorWlanBloqueante(portao, TimeSpan.FromSeconds(4), LeituraWlan.Conectada(Encoding.UTF8.GetBytes("RedeA"), 55));
        var agregador = new AgregadorTelemetria(
            relogio,
            new ColetorDesempenhoFixo(),
            new ColetorBateriaFixo(),
            new ColetorTermicoFixo(),
            CriarColetorRede(InterfaceWifi(), wlan, relogio),
            new ColetorSamsungFixo(),
            timeoutPorColetor: PrazoColeta);

        try
        {
            var cronometro = Stopwatch.StartNew();
            for (var i = 0; i < 3; i++)
            {
                var snapshot = await agregador.ColetarAgoraAsync();
                Assert.Equal(EstadoColetor.Timeout, snapshot.Rede.EstadoColetor);
                Assert.NotEqual(EstadoColetor.Timeout, snapshot.Termico.EstadoColetor);
            }

            Assert.True(cronometro.Elapsed < TimeSpan.FromSeconds(3), $"Três coletas levaram {cronometro.Elapsed.TotalMilliseconds:0}ms.");
            Assert.Equal(1, wlan.Chamadas);

            var estatisticaBloqueada = agregador.ObterEstatisticasColetores().Single(e => e.NomeColetor == "Rede");
            Assert.True(estatisticaBloqueada.EmVoo);
            Assert.Equal(1, estatisticaBloqueada.ChamadasIniciadas);
            Assert.Equal(2, estatisticaBloqueada.ChamadasNaoIniciadasPorChamadaEmVoo);
            Assert.Equal(0, estatisticaBloqueada.ConclusoesTardiasObservadas);

            portao.Set();

            SnapshotSistema? recuperado = null;
            var limite = Stopwatch.StartNew();
            while (limite.Elapsed < TimeSpan.FromSeconds(5))
            {
                recuperado = await agregador.ColetarAgoraAsync();
                if (recuperado.Rede.EstadoColetor != EstadoColetor.Timeout)
                {
                    break;
                }

                await Task.Delay(20);
            }

            Assert.NotNull(recuperado);
            Assert.True(recuperado!.Rede.IdentidadeWifiEfemera.Disponivel);
            Assert.Equal(2, wlan.Chamadas);

            var estatisticaFinal = agregador.ObterEstatisticasColetores().Single(e => e.NomeColetor == "Rede");
            Assert.Equal(1, estatisticaFinal.ConclusoesTardiasObservadas);
        }
        finally
        {
            portao.Set();
        }
    }

    [Fact]
    public void LeituraWlan_ToStringNaoExpoeBytesDoSsid()
    {
        var leitura = LeituraWlan.Conectada(Encoding.UTF8.GetBytes("RedeSigilosa"), 50);

        Assert.DoesNotContain("Sigilosa", leitura.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------------------------------------
    // Auxiliares
    // ---------------------------------------------------------------------------------------------

    private static InterfaceRedeAtiva InterfaceWifi()
        => new(NetworkInterfaceType.Wireless80211, 866_000_000, 1_000, 500, true);

    private static ColetorRedeWindows CriarColetorRede(InterfaceRedeAtiva? ativa, ILeitorWlan wlan, IRelogio? relogio = null)
        => new(relogio ?? new RelogioFalso(BaseUtc), new LeitorInterfacesFalso(ativa), wlan);

    private static AgregadorTelemetria CriarAgregador(IColetorTermico termico, TimeSpan? timeout = null)
    {
        return new AgregadorTelemetria(
            new RelogioFalso(BaseUtc),
            new ColetorDesempenhoFixo(),
            new ColetorBateriaFixo(),
            termico,
            new ColetorRedeFixo(),
            new ColetorSamsungFixo(),
            timeoutPorColetor: timeout ?? PrazoColeta);
    }

    private static SnapshotSistema SnapshotWifi(int segundos, string? identidade, int? sinal = 88)
    {
        var baseSnapshot = N3TelemetriaESensoresTests.CriarSnapshotSintetico(
            BaseUtc.AddSeconds(segundos),
            carregador: true,
            nivelBateria: 70,
            internet: true,
            nomeWifi: identidade ?? "ignorado",
            cpu: 20,
            ram: 40,
            ssd: 30,
            tempAcpi: 50);

        var rede = baseSnapshot.Rede with
        {
            WifiConectado = ValorTelemetria<bool>.Medido(true, string.Empty, "Simulado"),
            TipoConexao = ValorTelemetria<string>.Medido("Wi-Fi", string.Empty, "Simulado"),
        };

        rede = identidade is null
            ? RedeComIdentidade(rede, ValorTelemetria<string>.Indisponivel("Acesso negado pela WLAN API"))
            : RedeComIdentidade(rede, ValorTelemetria<string>.Medido(identidade, string.Empty, "Simulado"));

        if (sinal is null)
        {
            rede = rede with { SinalWifiPercentual = ValorTelemetria<int>.Indisponivel("Sem sinal", "%") };
        }

        return baseSnapshot with { Rede = rede };
    }

    private static SnapshotSistema SnapshotWifiDesconectado(int segundos)
    {
        var baseSnapshot = SnapshotWifi(segundos, "ignorado");
        var rede = baseSnapshot.Rede with
        {
            InternetDisponivel = ValorTelemetria<bool>.Medido(false, string.Empty, "Simulado"),
            WifiConectado = ValorTelemetria<bool>.Medido(false, string.Empty, "Simulado"),
            TipoConexao = ValorTelemetria<string>.Medido("Desconectado", string.Empty, "Simulado"),
            SinalWifiPercentual = ValorTelemetria<int>.Indisponivel("Desconectado", "%"),
        };

        return baseSnapshot with { Rede = RedeComIdentidade(rede, ValorTelemetria<string>.Indisponivel("Desconectado")) };
    }

    private static RedeSistema RedeComIdentidade(RedeSistema rede, ValorTelemetria<string> identidade)
        => rede with { IdentidadeWifiEfemera = identidade };

    private sealed class FalhaTardiaSimuladaException() : Exception("Falha tardia simulada de coletor abandonado");

    /// <summary>
    /// Coletor que ignora o token e bloqueia a thread chamadora de forma síncrona (como um WMI <c>Get()</c>).
    /// </summary>
    private sealed class ColetorTermicoBloqueanteSimulado(
        ManualResetEventSlim portao,
        TimeSpan esperaMaxima,
        bool falharAoLiberar = false) : IColetorTermico
    {
        private int _chamadas;

        public int Chamadas => Volatile.Read(ref _chamadas);

        public ManualResetEventSlim Concluiu { get; } = new(false);

        public Task<TermicoSistema> ColetarAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _chamadas);
            try
            {
                portao.Wait(esperaMaxima); // ignora cancellationToken de propósito

                if (falharAoLiberar)
                {
                    throw new FalhaTardiaSimuladaException();
                }

                return Task.FromResult(N3TelemetriaESensoresTests.CriarTermicoSintetico());
            }
            finally
            {
                Concluiu.Set();
            }
        }
    }

    private sealed class LeitorInterfacesFalso(InterfaceRedeAtiva? ativa) : ILeitorInterfacesRede
    {
        public InterfaceRedeAtiva? ObterInterfaceAtiva(CancellationToken cancellationToken) => ativa;
    }

    /// <summary>Leitor Wi-Fi fake: devolve as leituras em sequência (repete a última) ou lança a exceção informada.</summary>
    private sealed class LeitorWlanFalso : ILeitorWlan
    {
        private readonly LeituraWlan[] _leituras;
        private readonly Exception? _excecao;
        private int _chamadas;

        public LeitorWlanFalso(params LeituraWlan[] leituras)
        {
            _leituras = leituras;
        }

        public LeitorWlanFalso(Exception excecao)
        {
            _leituras = [];
            _excecao = excecao;
        }

        public int Chamadas => Volatile.Read(ref _chamadas);

        public LeituraWlan Ler(CancellationToken cancellationToken)
        {
            var indice = Interlocked.Increment(ref _chamadas) - 1;
            if (_excecao is not null)
            {
                throw _excecao;
            }

            return _leituras[Math.Min(indice, _leituras.Length - 1)];
        }
    }

    /// <summary>Leitor Wi-Fi fake que ignora o token e bloqueia de forma síncrona (como a WLAN API/WMI sem resposta).</summary>
    private sealed class LeitorWlanBloqueante(ManualResetEventSlim portao, TimeSpan esperaMaxima, LeituraWlan resultado) : ILeitorWlan
    {
        private int _chamadas;

        public int Chamadas => Volatile.Read(ref _chamadas);

        public LeituraWlan Ler(CancellationToken cancellationToken)
        {
            var numero = Interlocked.Increment(ref _chamadas);
            if (numero == 1)
            {
                portao.Wait(esperaMaxima); // ignora cancellationToken de propósito
            }

            return LeituraWlan.Conectada(Encoding.UTF8.GetBytes("RedeA"), resultado.SinalPercentual);
        }
    }

    private sealed class ColetorTermicoFixo : IColetorTermico
    {
        public Task<TermicoSistema> ColetarAsync(CancellationToken cancellationToken)
            => Task.FromResult(N3TelemetriaESensoresTests.CriarTermicoSintetico());
    }

    private sealed class ColetorDesempenhoFixo : IColetorDesempenho
    {
        public Task<DesempenhoSistema> ColetarAsync(CancellationToken cancellationToken)
            => Task.FromResult(N3TelemetriaESensoresTests.CriarDesempenhoSintetico());
    }

    private sealed class ColetorBateriaFixo : IColetorBateria
    {
        public Task<BateriaSistema> ColetarAsync(CancellationToken cancellationToken)
            => Task.FromResult(N3TelemetriaESensoresTests.CriarBateriaSintetica());
    }

    private sealed class ColetorRedeFixo : IColetorRede
    {
        public Task<RedeSistema> ColetarAsync(CancellationToken cancellationToken)
            => Task.FromResult(N3TelemetriaESensoresTests.CriarRedeSintetica());
    }

    private sealed class ColetorSamsungFixo : IColetorSamsung
    {
        public Task<SamsungSistema> ColetarAsync(CancellationToken cancellationToken)
            => Task.FromResult(SamsungSistema.Indisponivel(EstadoColetor.Degradado, "Fake"));
    }
}
