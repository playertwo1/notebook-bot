using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NotebookBot.Core;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telemetria;
using NotebookBot.Core.Telegram;
using NotebookBot.Service;
using NotebookBot.Service.Telemetria;
using Xunit;

namespace NotebookBot.Tests;

public sealed class N3TelemetriaESensoresTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 13, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CalculadoraTelemetria_CalculaDesgasteEVelocidadeCarga_PreservandoOrigemMedidoEstimadoEIndisponivel()
    {
        var desgasteMedido = CalculadoraTelemetria.CalcularDesgastePercentual(
            ValorTelemetria<double>.Medido(84000, "mWh"),
            ValorTelemetria<double>.Medido(78827, "mWh"));

        Assert.True(desgasteMedido.Disponivel);
        Assert.Equal(OrigemLeituraSensor.Medido, desgasteMedido.Origem);
        Assert.Equal(6.2, desgasteMedido.Valor);

        var desgasteEstimado = CalculadoraTelemetria.CalcularDesgastePercentual(
            ValorTelemetria<double>.Estimado(84000, "mWh"),
            ValorTelemetria<double>.Medido(78827, "mWh"));

        Assert.True(desgasteEstimado.Disponivel);
        Assert.Equal(OrigemLeituraSensor.Estimado, desgasteEstimado.Origem);

        var desgasteIndisponivel = CalculadoraTelemetria.CalcularDesgastePercentual(
            ValorTelemetria<double>.Indisponivel("BatteryStaticData ausente", "mWh"),
            ValorTelemetria<double>.Medido(78827, "mWh"));

        Assert.False(desgasteIndisponivel.Disponivel);
        Assert.Equal(OrigemLeituraSensor.Indisponivel, desgasteIndisponivel.Origem);

        var cargaMedida = CalculadoraTelemetria.CalcularTaxaCargaDescargaWatts(
            taxaDiretaMw: 24500,
            carregando: true,
            descarregando: false);
        Assert.Equal(OrigemLeituraSensor.Medido, cargaMedida.Origem);
        Assert.Equal(24.5, cargaMedida.Valor);

        var descargaEstimada = CalculadoraTelemetria.CalcularTaxaCargaDescargaWatts(
            taxaDiretaMw: null,
            carregando: false,
            descarregando: true,
            deltaCapacidadeMwh: 5000,
            intervalo: TimeSpan.FromMinutes(30));
        Assert.Equal(OrigemLeituraSensor.Estimado, descargaEstimada.Origem);
        Assert.Equal(-10.0, descargaEstimada.Valor);
    }

    [Fact]
    public async Task AgregadorTelemetria_IsolaFalhaETimeoutDeColetores_DegradandoSemTravar()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var agregador = new AgregadorTelemetria(
            relogio,
            new ColetorDesempenhoSimulado(CriarDesempenhoSintetico()),
            new ColetorBateriaComFalhaSimulada(),
            new ColetorTermicoLentoSimulado(TimeSpan.FromSeconds(5)),
            new ColetorRedeSimulado(CriarRedeSintetica()),
            new ColetorSamsungSimulado(SamsungSistema.Indisponivel(EstadoColetor.Degradado, "BiosManager sem acesso")),
            // 1 s: folga para coletores instantâneos com a suíte paralela; o lento (5 s) continua estourando.
            timeoutPorColetor: TimeSpan.FromSeconds(1));

        var snapshot = await agregador.ColetarAgoraAsync();

        Assert.Equal(BaseUtc, snapshot.ColetadoEmUtc);
        Assert.Equal(EstadoColetor.Ok, snapshot.Desempenho.EstadoColetor);
        Assert.Equal(EstadoColetor.Falha, snapshot.Bateria.EstadoColetor);
        Assert.Equal(OrigemLeituraSensor.Indisponivel, snapshot.Bateria.NivelPercentual.Origem);
        Assert.Equal(EstadoColetor.Timeout, snapshot.Termico.EstadoColetor);
        Assert.Equal(OrigemLeituraSensor.Indisponivel, snapshot.Termico.TemperaturaMaximaZonaAcpiCelsius.Origem);
        Assert.Equal(EstadoColetor.Ok, snapshot.Rede.EstadoColetor);
        Assert.Equal(EstadoColetor.Degradado, snapshot.Samsung.EstadoColetor);

        Assert.Contains(snapshot.DiagnosticosColetores, d => d.NomeColetor == "Bateria" && d.Estado == EstadoColetor.Falha);
        Assert.Contains(snapshot.DiagnosticosColetores, d => d.NomeColetor == "Térmico" && d.Estado == EstadoColetor.Timeout);
    }

    [Fact]
    public void DetectorTransicoes_EmiteEventosDeBordaESemDuplicacaoEnquantoCondicaoPersiste()
    {
        var detector = new DetectorTransicoesTelemetria(new LimiaresAlertaTelemetria(
            TemperaturaCriticaCelsius: 85.0,
            CpuCriticaPercentual: 95.0,
            RamCriticaPercentual: 90.0,
            UsoSsdCriticoPercentual: 90.0,
            LimiteBateriaConfiguradoPadraoPercentual: 80));

        var s1 = CriarSnapshotSintetico(
            BaseUtc,
            carregador: true,
            nivelBateria: 75,
            internet: true,
            nomeWifi: "Rede-Casa-Simulada",
            cpu: 35,
            ram: 50,
            ssd: 40,
            tempAcpi: 55);

        Assert.Empty(detector.Avaliar(s1));

        // Transições simultâneas: desconecta carregador, cai internet, bateria <= 20% e <= 10%, CPU/RAM/SSD/Temp críticos.
        var s2 = CriarSnapshotSintetico(
            BaseUtc.AddSeconds(30),
            carregador: false,
            nivelBateria: 9,
            internet: false,
            nomeWifi: "Rede-Casa-Simulada",
            cpu: 97,
            ram: 93,
            ssd: 92,
            tempAcpi: 88);

        var ev2 = detector.Avaliar(s2);
        Assert.Contains(ev2, e => e.Tipo == TipoEventoTelemetria.CarregadorDesconectado);
        Assert.Contains(ev2, e => e.Tipo == TipoEventoTelemetria.InternetCaiu);
        Assert.Contains(ev2, e => e.Tipo == TipoEventoTelemetria.BateriaLimite20Atingido);
        Assert.Contains(ev2, e => e.Tipo == TipoEventoTelemetria.BateriaLimite10Atingido);
        Assert.Contains(ev2, e => e.Tipo == TipoEventoTelemetria.CpuCritica);
        Assert.Contains(ev2, e => e.Tipo == TipoEventoTelemetria.RamCritica);
        Assert.Contains(ev2, e => e.Tipo == TipoEventoTelemetria.SsdCritico);
        Assert.Contains(ev2, e => e.Tipo == TipoEventoTelemetria.TemperaturaCritica);

        // Repetindo o mesmo estado crítico: não pode duplicar nenhum evento.
        var s3 = CriarSnapshotSintetico(
            BaseUtc.AddSeconds(60),
            carregador: false,
            nivelBateria: 8,
            internet: false,
            nomeWifi: "Rede-Casa-Simulada",
            cpu: 98,
            ram: 94,
            ssd: 92,
            tempAcpi: 89);

        Assert.Empty(detector.Avaliar(s3));

        // Retorno de internet, conexão do carregador, troca de Wi-Fi e limite configurado (80%) atingido na tomada.
        var s4 = CriarSnapshotSintetico(
            BaseUtc.AddSeconds(90),
            carregador: true,
            nivelBateria: 82,
            internet: true,
            nomeWifi: "Rede-Escritorio-Simulada",
            cpu: 40,
            ram: 55,
            ssd: 40,
            tempAcpi: 60);

        var ev4 = detector.Avaliar(s4);
        Assert.Contains(ev4, e => e.Tipo == TipoEventoTelemetria.CarregadorConectado);
        Assert.Contains(ev4, e => e.Tipo == TipoEventoTelemetria.InternetRetornou);
        Assert.Contains(ev4, e => e.Tipo == TipoEventoTelemetria.WifiTrocado);
        Assert.Contains(ev4, e => e.Tipo == TipoEventoTelemetria.BateriaLimiteConfiguradoAtingido);
    }

    [Fact]
    public async Task HostDiRealEGatewayTelegram_RespondemStatusEStatusCompletoSobDemandaEWorkerPeriodico()
    {
        var diretorioTemp = Path.Combine(Path.GetTempPath(), $"notebookbot-n3-{Guid.NewGuid():N}");
        Directory.CreateDirectory(diretorioTemp);

        try
        {
            var relogio = new RelogioFalso(BaseUtc);
            var transporteFake = new TransporteTelegramSimulado();
            const string tokenFake = "999000:TOKEN_FAKE_N3_APENAS_TESTE";
            transporteFake.RegistrarBot(
                tokenFake,
                new IdentidadeBotTelegram(777001L, "notebookbot_n3_simulado", "Notebook Bot N3"));

            var services = new ServiceCollection();
            services.AddLogging();
            services.AdicionarServicosNotebookBot(opcoes =>
            {
                opcoes.CaminhoDiretorioDados = diretorioTemp;
            });

            services.AddSingleton<IRelogio>(relogio);
            services.AddSingleton<ITransporteTelegram>(transporteFake);
            services.AddSingleton(new OpcoesColetaTelemetria(
                TimeSpan.FromSeconds(1),
                TimeSpan.FromMilliseconds(40),
                3,
                LimiaresAlertaTelemetria.Padrao));
            services.AddSingleton<IColetorDesempenho>(new ColetorDesempenhoSimulado(CriarDesempenhoSintetico()));
            services.AddSingleton<IColetorBateria>(new ColetorBateriaSimulado(CriarBateriaSintetica()));
            services.AddSingleton<IColetorTermico>(new ColetorTermicoSimulado(CriarTermicoSintetico()));
            services.AddSingleton<IColetorRede>(new ColetorRedeSimulado(CriarRedeSintetica()));
            services.AddSingleton<IColetorSamsung>(new ColetorSamsungSimulado(
                SamsungSistema.Indisponivel(EstadoColetor.Degradado, "BiosManager inacessível no teste")));

            using var provider = services.BuildServiceProvider();

            var cofre = provider.GetRequiredService<ICofreCredenciais>();
            await cofre.SalvarTokenAsync(tokenFake);

            var vinculo = provider.GetRequiredService<GerenciadorVinculoTelegram>();
            var desafio = vinculo.GerarDesafioLocal();
            var (aceito, solicitacao, _) = vinculo.ProcessarTentativaDesafioTelegram(
                new AtualizacaoTelegram(
                    AtualizacaoId: 100,
                    Tipo: TipoAtualizacaoTelegram.Mensagem,
                    ChatId: 555001L,
                    TipoChat: TipoChatTelegram.Privado,
                    UserId: 555001L,
                    Username: "dono_n3",
                    NomeExibicao: "Dono N3",
                    TextoMensagem: $"/vincular {desafio.CodigoTemporario}",
                    CallbackId: null,
                    DadosCallback: null,
                    EnviadoEmUtc: relogio.AgoraUtc),
                desafio.CodigoTemporario);
            Assert.True(aceito);
            var (confirmado, _, _) = await vinculo.ConfirmarVinculoLocalAsync(solicitacao!.SolicitacaoId, 555001L);
            Assert.True(confirmado);

            // Inicia o worker periódico leve e verifica que coleta ao menos 1 snapshot sem erro.
            var worker = provider.GetServices<IHostedService>().OfType<ColetorTelemetriaWorker>().Single();
            using var ctsWorker = new CancellationTokenSource();
            await worker.StartAsync(ctsWorker.Token);
            await Task.Delay(120);
            await worker.StopAsync(CancellationToken.None);

            var agregador = provider.GetRequiredService<IAgregadorTelemetria>();
            Assert.NotNull(agregador.UltimoSnapshot);

            // Executa /status e /statuscompleto no GatewayTelegram real com transporte fake.
            var gateway = provider.GetRequiredService<GatewayTelegram>();
            var resStatus = await gateway.ProcessarAtualizacaoAsync(
                new AtualizacaoTelegram(
                    AtualizacaoId: 1,
                    Tipo: TipoAtualizacaoTelegram.Mensagem,
                    ChatId: 555001L,
                    TipoChat: TipoChatTelegram.Privado,
                    UserId: 555001L,
                    Username: "dono_n3",
                    NomeExibicao: "Dono N3",
                    TextoMensagem: "/status",
                    CallbackId: null,
                    DadosCallback: null,
                    EnviadoEmUtc: relogio.AgoraUtc),
                777001L);

            Assert.True(resStatus.Autorizada);
            Assert.NotNull(resStatus.RespostaEnviadaPtBr);
            Assert.Contains("CPU:", resStatus.RespostaEnviadaPtBr);
            Assert.Contains("[Medido]", resStatus.RespostaEnviadaPtBr);

            var resCompleto = await gateway.ProcessarAtualizacaoAsync(
                new AtualizacaoTelegram(
                    AtualizacaoId: 2,
                    Tipo: TipoAtualizacaoTelegram.Mensagem,
                    ChatId: 555001L,
                    TipoChat: TipoChatTelegram.Privado,
                    UserId: 555001L,
                    Username: "dono_n3",
                    NomeExibicao: "Dono N3",
                    TextoMensagem: "/statuscompleto",
                    CallbackId: null,
                    DadosCallback: null,
                    EnviadoEmUtc: relogio.AgoraUtc),
                777001L);

            Assert.True(resCompleto.Autorizada);
            Assert.NotNull(resCompleto.RespostaEnviadaPtBr);
            Assert.Contains("/statuscompleto", resCompleto.RespostaEnviadaPtBr);
            Assert.Contains("[Medido]", resCompleto.RespostaEnviadaPtBr);
            Assert.Contains("[Estimado]", resCompleto.RespostaEnviadaPtBr);
            Assert.Contains("Indisponível", resCompleto.RespostaEnviadaPtBr);
            Assert.Contains("Top consumidores RAM", resCompleto.RespostaEnviadaPtBr);

            // Callback de navegação statuscompleto também funciona sem expiração de painel antigo.
            var resCallback = await gateway.ProcessarAtualizacaoAsync(
                new AtualizacaoTelegram(
                    AtualizacaoId: 3,
                    Tipo: TipoAtualizacaoTelegram.CallbackQuery,
                    ChatId: 555001L,
                    TipoChat: TipoChatTelegram.Privado,
                    UserId: 555001L,
                    Username: "dono_n3",
                    NomeExibicao: "Dono N3",
                    TextoMensagem: null,
                    CallbackId: "cb-n3-1",
                    DadosCallback: "statuscompleto",
                    EnviadoEmUtc: null),
                777001L);

            Assert.True(resCallback.Autorizada);
            Assert.Contains("Desempenho:", resCallback.RespostaEnviadaPtBr);
            Assert.Equal(3, transporteFake.ObterMensagensEnviadas().Count(m =>
                m.TextoPtBr.Contains("Estado do canal", StringComparison.Ordinal)
                || m.TextoPtBr.Contains("/statuscompleto", StringComparison.Ordinal)));
        }
        finally
        {
            if (Directory.Exists(diretorioTemp))
            {
                Directory.Delete(diretorioTemp, recursive: true);
            }
        }
    }

    internal static SnapshotSistema CriarSnapshotSintetico(
        DateTimeOffset agora,
        bool carregador,
        double nivelBateria,
        bool internet,
        string nomeWifi,
        double cpu,
        double ram,
        double ssd,
        double tempAcpi)
    {
        var desempenho = CriarDesempenhoSintetico(cpu, ram, ssd);
        var bateria = CriarBateriaSintetica(carregador, nivelBateria);
        var termico = CriarTermicoSintetico(tempAcpi);
        var rede = CriarRedeSintetica(internet, nomeWifi);
        var samsung = new SamsungSistema(
            ValorTelemetria<bool>.Medido(true),
            ValorTelemetria<int>.Medido(80, "%"),
            ValorTelemetria<string>.Indisponivel("Não exposto"),
            ValorTelemetria<bool>.Indisponivel("Não exposto"),
            EstadoColetor.Degradado);

        return new SnapshotSistema(agora, desempenho, bateria, termico, rede, samsung, []);
    }

    internal static DesempenhoSistema CriarDesempenhoSintetico(double cpu = 24.5, double ramPct = 45.0, double ssdPct = 38.0) => new(
        ValorTelemetria<double>.Medido(cpu, "%", "Simulado"),
        ValorTelemetria<double>.Medido(12.0, "%", "Simulado"),
        ValorTelemetria<string>.Medido("GPU Simulada"),
        ValorTelemetria<double>.Medido(14.4, "GB", "Simulado"),
        ValorTelemetria<double>.Medido(32.0, "GB", "Simulado"),
        ValorTelemetria<double>.Medido(ramPct, "%", "Simulado"),
        ValorTelemetria<double>.Medido(620.0, "GB", "Simulado"),
        ValorTelemetria<double>.Medido(1000.0, "GB", "Simulado"),
        ValorTelemetria<double>.Medido(ssdPct, "%", "Simulado"),
        ValorTelemetria<string>.Medido("Saudável"),
        ValorTelemetria<TimeSpan>.Medido(TimeSpan.FromHours(5)),
        [new ConsumidorRam("servico-simulado", 420.5, OrigemLeituraSensor.Medido)],
        ValorTelemetria<int>.Medido(120, "processos"),
        EstadoColetor.Ok);

    internal static BateriaSistema CriarBateriaSintetica(bool carregador = true, double nivel = 92.0) => new(
        ValorTelemetria<double>.Medido(nivel, "%", "Simulado"),
        ValorTelemetria<bool>.Medido(carregador, string.Empty, "Simulado"),
        ValorTelemetria<bool>.Medido(carregador && nivel < 100, string.Empty, "Simulado"),
        ValorTelemetria<int>.Medido(43, "ciclos", "Simulado"),
        ValorTelemetria<double>.Medido(84000, "mWh", "Simulado"),
        ValorTelemetria<double>.Medido(78827, "mWh", "Simulado"),
        ValorTelemetria<double>.Medido(72500, "mWh", "Simulado"),
        ValorTelemetria<double>.Indisponivel("A calcular"),
        ValorTelemetria<double>.Medido(carregador ? 15.2 : -12.4, "W", "Simulado"),
        ValorTelemetria<double>.Estimado(12.4, "W", "Simulado"),
        ValorTelemetria<TimeSpan>.Estimado(TimeSpan.FromHours(5.5), string.Empty, "Simulado"),
        EstadoColetor.Ok);

    internal static TermicoSistema CriarTermicoSintetico(double tempAcpi = 52.0) => new(
        ValorTelemetria<double>.Indisponivel("Sem sensor dedicado de CPU", "°C"),
        ValorTelemetria<double>.Indisponivel("Sem sensor dedicado de GPU", "°C"),
        ValorTelemetria<double>.Indisponivel("Sem sensor SMART SSD", "°C"),
        ValorTelemetria<double>.Medido(tempAcpi, "°C", "Simulado"),
        [new LeituraZonaTermica("_TZ.TZ00", ValorTelemetria<double>.Medido(tempAcpi, "°C", "Simulado"))],
        EstadoColetor.Degradado);

    internal static RedeSistema CriarRedeSintetica(bool internet = true, string nomeWifi = "Rede-Simulada") => new(
        ValorTelemetria<bool>.Estimado(internet, string.Empty, "Simulado"),
        ValorTelemetria<bool>.Medido(true, string.Empty, "Simulado"),
        ValorTelemetria<string>.Medido(nomeWifi, string.Empty, "Simulado"),
        ValorTelemetria<string>.Medido("Wi-Fi", string.Empty, "Simulado"),
        ValorTelemetria<double>.Medido(1100, "Mbps", "Simulado"),
        ValorTelemetria<double>.Medido(350.5, "kbps", "Simulado"),
        ValorTelemetria<double>.Medido(120.2, "kbps", "Simulado"),
        ValorTelemetria<int>.Medido(88, "%", "Simulado"),
        EstadoColetor.Ok);

    private sealed class ColetorDesempenhoSimulado(DesempenhoSistema retorno) : IColetorDesempenho
    {
        public Task<DesempenhoSistema> ColetarAsync(CancellationToken cancellationToken) => Task.FromResult(retorno);
    }

    private sealed class ColetorBateriaSimulado(BateriaSistema retorno) : IColetorBateria
    {
        public Task<BateriaSistema> ColetarAsync(CancellationToken cancellationToken) => Task.FromResult(retorno);
    }

    private sealed class ColetorBateriaComFalhaSimulada : IColetorBateria
    {
        public Task<BateriaSistema> ColetarAsync(CancellationToken cancellationToken)
            => Task.FromException<BateriaSistema>(new InvalidOperationException("Falha simulada de WMI"));
    }

    private sealed class ColetorTermicoSimulado(TermicoSistema retorno) : IColetorTermico
    {
        public Task<TermicoSistema> ColetarAsync(CancellationToken cancellationToken) => Task.FromResult(retorno);
    }

    private sealed class ColetorTermicoLentoSimulado(TimeSpan atraso) : IColetorTermico
    {
        public async Task<TermicoSistema> ColetarAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(atraso, cancellationToken);
            return CriarTermicoSintetico();
        }
    }

    private sealed class ColetorRedeSimulado(RedeSistema retorno) : IColetorRede
    {
        public Task<RedeSistema> ColetarAsync(CancellationToken cancellationToken) => Task.FromResult(retorno);
    }

    private sealed class ColetorSamsungSimulado(SamsungSistema retorno) : IColetorSamsung
    {
        public Task<SamsungSistema> ColetarAsync(CancellationToken cancellationToken) => Task.FromResult(retorno);
    }
}
