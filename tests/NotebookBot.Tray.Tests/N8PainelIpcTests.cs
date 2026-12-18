using System.Text.Json;
using Microsoft.Extensions.Logging;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;
using NotebookBot.Core.Telemetria;
using NotebookBot.Service;
using NotebookBot.Service.Painel;
using NotebookBot.Tray;
using Xunit;

namespace NotebookBot.Tests;

public sealed class N8PainelIpcTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 13, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task IdaEVoltaDoDto_PainelChegaPeloPipeComVersaoSeriesEIndicadores()
    {
        await using var cenario = await Cenario.CriarAsync();
        var painel = await cenario.Cliente.ObterPainelAsync(CancellationToken.None);

        Assert.Equal(ContratoPainel.Versao, painel.Versao);
        Assert.Equal(BaseUtc, painel.GeradoEmUtc);
        Assert.Equal("Dispositivo de teste", painel.NomeDispositivo);
        Assert.Equal("equilibrado", cenario.Perfis.PerfilAtivoId);
        Assert.Contains(painel.Perfis, p => p.Id == "equilibrado" && p.Ativo);
        Assert.Equal(19, painel.Indicadores.Count); // 17 + hibernação disponível (CP8 item 2) + estado da tela (CP8 item 8)
        Assert.Equal(4, painel.SeriesUltimaHora.Count);
        Assert.All(painel.SeriesUltimaHora, s => Assert.Equal(ContratoPainel.MaximoPontosSerie, s.Pontos.Count));

        // O DTO sobrevive ao contrato JSON completo usado no envelope.
        var json = JsonSerializer.Serialize(painel);
        var ida = JsonSerializer.Deserialize<PainelServicoIpc>(json);
        Assert.NotNull(ida);
        Assert.Equal(painel.Indicadores.Count, ida!.Indicadores.Count);
        Assert.Equal(painel.EstadoIcone, ida.EstadoIcone);
    }

    [Fact]
    public async Task IndicadorSemLeitura_FicaNuloIndisponivelNuncaZero()
    {
        await using var cenario = await Cenario.CriarAsync();
        cenario.Snapshot = null;

        var painel = await cenario.Cliente.ObterPainelAsync(CancellationToken.None);

        // Telemetria ausente zera os indicadores. O estado da tela (CP8 item 8) vem de outra leitura e segue o fake.
        Assert.All(painel.Indicadores.Where(i => i.Chave != ChavesIndicadoresPainelEnergia.TelaEstado), i =>
        {
            Assert.Null(i.Valor);
            Assert.Equal(OrigemValor.Indisponivel, i.Origem);
        });

        // Com snapshot parcial: CPU medida aparece; RAM sem leitura continua nula.
        var desempenho = DesempenhoSistema.Indisponivel() with
        {
            UsoCpuPercentual = ValorTelemetria<double>.Medido(42d, "%")
        };
        cenario.Snapshot = new SnapshotSistema(
            BaseUtc,
            desempenho,
            BateriaSistema.Indisponivel(),
            TermicoSistema.Indisponivel(),
            RedeSistema.Indisponivel(),
            SamsungSistema.Indisponivel(),
            []);

        painel = await cenario.Cliente.ObterPainelAsync(CancellationToken.None);
        var cpu = painel.Indicadores.Single(i => i.Chave == ContratoPainel.ChaveCpu);
        var ram = painel.Indicadores.Single(i => i.Chave == ContratoPainel.ChaveRam);
        Assert.Equal(42d, cpu.Valor);
        Assert.Equal(OrigemValor.Medido, cpu.Origem);
        Assert.Null(ram.Valor);
        Assert.Equal(OrigemValor.Indisponivel, ram.Origem);
    }

    [Fact]
    public async Task AvisoRecente_VemDoHistoricoEAlertaOIcone()
    {
        await using var cenario = await Cenario.CriarAsync();
        var chave = CatalogoAvisos.ChaveHistorico(TipoAviso.BateriaCritica, "bateria");
        cenario.Historico.Eventos.Add(new EventoHistorico(BaseUtc.AddMinutes(-10), "aviso", "Bateria crítica: 5%.", chave));
        cenario.Historico.Eventos.Add(new EventoHistorico(BaseUtc.AddHours(-25), "aviso", "Antigo.", CatalogoAvisos.ChaveHistorico(TipoAviso.RamAlta, "ram")));

        var painel = await cenario.Cliente.ObterPainelAsync(CancellationToken.None);

        var aviso = Assert.Single(painel.AvisosRecentes);
        Assert.Equal(9, aviso.NumeroD4);
        Assert.Equal(SeveridadeAviso.Critico, aviso.Severidade);
        Assert.Equal(CatalogoAvisos.NomePtBr(TipoAviso.BateriaCritica), aviso.NomePtBr);
        Assert.Equal(BaseUtc.AddMinutes(-10), aviso.OcorridoEmUtc);
        Assert.Equal(EstadoIconeBandeja.Alerta, painel.EstadoIcone);
    }

    [Fact]
    public async Task AcaoComDataExpiradaOuRepetida_SaoRecusadas()
    {
        await using var cenario = await Cenario.CriarAsync();

        var expirada = await cenario.Cliente.ExecutarAcaoPainelAsync(
            new SolicitacaoAcaoPainelIpc(Guid.NewGuid(), AcaoPainel.ApagarTela, null, false, BaseUtc.AddSeconds(-61)),
            CancellationToken.None);
        Assert.False(expirada.Sucesso);
        Assert.Equal(0, cenario.Tela.ApagarChamadas);

        var futura = await cenario.Cliente.ExecutarAcaoPainelAsync(
            new SolicitacaoAcaoPainelIpc(Guid.NewGuid(), AcaoPainel.ApagarTela, null, false, BaseUtc.AddSeconds(6)),
            CancellationToken.None);
        Assert.False(futura.Sucesso);

        var idRepetido = Guid.NewGuid();
        var primeira = await cenario.Cliente.ExecutarAcaoPainelAsync(
            new SolicitacaoAcaoPainelIpc(idRepetido, AcaoPainel.ApagarTela, null, false, BaseUtc),
            CancellationToken.None);
        Assert.True(primeira.Sucesso);

        var replay = await cenario.Cliente.ExecutarAcaoPainelAsync(
            new SolicitacaoAcaoPainelIpc(idRepetido, AcaoPainel.ApagarTela, null, false, BaseUtc),
            CancellationToken.None);
        Assert.False(replay.Sucesso);
        Assert.Equal(1, cenario.Tela.ApagarChamadas);
    }

    [Fact]
    public async Task EnergiaSemConfirmacao_E_RecusadaSemContagemNemExecucao()
    {
        await using var cenario = await Cenario.CriarAsync();

        var resultado = await cenario.Cliente.ExecutarAcaoPainelAsync(
            new SolicitacaoAcaoPainelIpc(Guid.NewGuid(), AcaoPainel.IniciarDesligamento, null, false, BaseUtc),
            CancellationToken.None);

        Assert.False(resultado.Sucesso);
        Assert.Null(cenario.Acoes.ObterContagemPendente());
        Assert.Equal(0, cenario.Energia.DesligarChamadas);
    }

    [Fact]
    public async Task HibernacaoOuSuspensao_NaoExecutaDiretoNemViraDesligar()
    {
        // CP8 item 2: suspender entra na contagem de 30 s; hibernar indisponível (fake) é recusada antes dela.
        await using var cenario = await Cenario.CriarAsync();

        var hibernar = await cenario.Cliente.ExecutarAcaoPainelAsync(
            new SolicitacaoAcaoPainelIpc(Guid.NewGuid(), AcaoPainel.IniciarHibernacao, null, true, BaseUtc),
            CancellationToken.None);
        var suspender = await cenario.Cliente.ExecutarAcaoPainelAsync(
            new SolicitacaoAcaoPainelIpc(Guid.NewGuid(), AcaoPainel.IniciarSuspensao, null, true, BaseUtc),
            CancellationToken.None);

        Assert.False(hibernar.Sucesso);
        Assert.True(suspender.Sucesso);
        Assert.Equal(0, cenario.Energia.HibernarChamadas);
        Assert.Equal(0, cenario.Energia.SuspenderChamadas);
        Assert.Equal(0, cenario.Energia.DesligarChamadas);
        Assert.Equal(TipoAcaoEnergiaCritica.Suspender, cenario.Acoes.ObterContagemPendente()!.Acao);
    }

    [Fact]
    public async Task DesligarComConfirmacao_IniciaContagemNoFake_CancelarContagemFunciona()
    {
        await using var cenario = await Cenario.CriarAsync();

        var iniciou = await cenario.Cliente.ExecutarAcaoPainelAsync(
            new SolicitacaoAcaoPainelIpc(Guid.NewGuid(), AcaoPainel.IniciarDesligamento, null, true, BaseUtc),
            CancellationToken.None);

        Assert.True(iniciou.Sucesso);
        Assert.NotNull(cenario.Acoes.ObterContagemPendente());
        var painel = await cenario.Cliente.ObterPainelAsync(CancellationToken.None);
        Assert.NotNull(painel.ContagemEmAndamento);
        Assert.Equal("Desligamento", painel.ContagemEmAndamento!.AcaoPtBr);

        var cancelou = await cenario.Cliente.ExecutarAcaoPainelAsync(
            new SolicitacaoAcaoPainelIpc(Guid.NewGuid(), AcaoPainel.CancelarContagem, null, false, BaseUtc),
            CancellationToken.None);

        Assert.True(cancelou.Sucesso);
        painel = await cenario.Cliente.ObterPainelAsync(CancellationToken.None);
        Assert.Null(painel.ContagemEmAndamento);
        Assert.Equal(0, cenario.Energia.DesligarChamadas);
        Assert.Equal(0, cenario.Energia.ReiniciarChamadas);
    }

    [Fact]
    public async Task AplicarPerfil_ChegaAoGerenciadorDePerfis()
    {
        await using var cenario = await Cenario.CriarAsync();

        var resultado = await cenario.Cliente.ExecutarAcaoPainelAsync(
            new SolicitacaoAcaoPainelIpc(Guid.NewGuid(), AcaoPainel.AplicarPerfil, "economico", false, BaseUtc),
            CancellationToken.None);

        Assert.True(resultado.Sucesso);
        Assert.Equal("economico", cenario.Perfis.PerfilAtivoId);
        Assert.True(cenario.Energia.AplicarPlanoChamadas >= 1);
    }

    [Fact]
    public async Task PainelInvalidado_ChegaAoClienteComDebounce()
    {
        await using var cenario = await Cenario.CriarAsync();
        var recebidos = 0;
        cenario.Cliente.PainelInvalidado += () => Interlocked.Increment(ref recebidos);

        cenario.Sinal.Sinalizar("Perfil alterado.");
        await EsperarAsync(() => Volatile.Read(ref recebidos) >= 1, TimeSpan.FromSeconds(6));
        Assert.Equal(1, Volatile.Read(ref recebidos));

        // Rajada de cinco sinais dentro de 2 s vira um único PainelInvalidado.
        for (var i = 0; i < 5; i++)
        {
            cenario.Sinal.Sinalizar($"Rajada {i}.");
        }

        await Task.Delay(TimeSpan.FromSeconds(3.5));
        Assert.Equal(2, Volatile.Read(ref recebidos));
    }

    private static async Task EsperarAsync(Func<bool> condicao, TimeSpan limite)
    {
        var fim = DateTime.UtcNow.Add(limite);
        while (!condicao() && DateTime.UtcNow < fim)
        {
            await Task.Delay(50);
        }
    }

    private sealed class Cenario : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly Task _tarefaServidor;
        private readonly ILoggerFactory _loggerFactory;
        private readonly SnapshotMutavel _snapshot;

        private Cenario(
            CancellationTokenSource cts,
            Task tarefaServidor,
            ILoggerFactory loggerFactory,
            ClienteIpcNamedPipe cliente,
            TelaSimulada tela,
            EnergiaSimulada energia,
            GerenciadorAcoesEnergia acoes,
            GerenciadorPerfisEnergia perfis,
            HistoricoSimulado historico,
            SinalPainel sinal,
            SnapshotMutavel snapshot)
        {
            _cts = cts;
            _tarefaServidor = tarefaServidor;
            _loggerFactory = loggerFactory;
            Cliente = cliente;
            Tela = tela;
            Energia = energia;
            Acoes = acoes;
            Perfis = perfis;
            Historico = historico;
            Sinal = sinal;
            _snapshot = snapshot;
        }

        public ClienteIpcNamedPipe Cliente { get; }
        public TelaSimulada Tela { get; }
        public EnergiaSimulada Energia { get; }
        public GerenciadorAcoesEnergia Acoes { get; }
        public GerenciadorPerfisEnergia Perfis { get; }
        public HistoricoSimulado Historico { get; }
        public SinalPainel Sinal { get; }
        public SnapshotSistema? Snapshot
        {
            get => _snapshot.Valor;
            set => _snapshot.Valor = value;
        }

        public static async Task<Cenario> CriarAsync()
        {
            var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
            var nomePipe = $"NotebookBot.Test.{Guid.NewGuid():N}";
            var relogio = new RelogioFalso(BaseUtc);
            var loggerFactory = LoggerFactory.Create(_ => { });

            var tela = new TelaSimulada();
            var energia = new EnergiaSimulada();
            var acoes = new GerenciadorAcoesEnergia(
                energia,
                relogio,
                aguardarAsync: (tempo, ct) => Task.Delay(Timeout.Infinite, ct));
            var perfis = new GerenciadorPerfisEnergia(tela, energia);
            var historico = new HistoricoSimulado();
            var sinal = new SinalPainel();
            var agendamentos = new AgendamentosSimulados();
            var aplicativos = new AplicativosSimulados(relogio);
            var snapshot = new SnapshotMutavel();

            var montador = new MontadorPainelServico(
                relogio,
                () => snapshot.Valor,
                historico,
                new AnaliticoSimulado(relogio),
                perfis,
                agendamentos,
                aplicativos,
                () => new EstadoModosEnergia(false, false, null, null, 0, false, null, null),
                tela,
                energia,
                acoes,
                nomeDispositivo: () => "Dispositivo de teste");

            var processador = new ProcessadorAcoesPainel(
                relogio,
                acoes,
                perfis,
                agendamentos,
                aplicativos,
                tela);

            var servidor = new ServidorIpcNamedPipe(
                new OpcoesIpcServidor
                {
                    NomePipe = nomePipe,
                    SidProprietarioAutorizado = sidAtual,
                    PoliticaTimeout = new PoliticaTimeoutIpc(
                        TimeoutConexao: TimeSpan.FromSeconds(2),
                        TimeoutHandshake: TimeSpan.FromSeconds(2),
                        TimeoutLeituraEscrita: TimeSpan.FromSeconds(3),
                        IntervaloPing: TimeSpan.FromSeconds(10))
                },
                relogio,
                new ResolvedorIdentidadePipeWindows(),
                loggerFactory.CreateLogger<ServidorIpcNamedPipe>(),
                montadorPainel: montador,
                processadorPainel: processador,
                sinalPainel: sinal);

            var cliente = new ClienteIpcNamedPipe(
                new OpcoesIpcCliente
                {
                    NomePipe = nomePipe,
                    SidServidorEsperado = sidAtual
                },
                relogio,
                new ResolvedorIdentidadePipeWindows(),
                new DespachanteAcoesSessaoSimulado(relogio));

            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var tarefaServidor = servidor.ExecutarAsync(cts.Token);
            await servidor.AguardarServidorProntoAsync(cts.Token);
            await cliente.ConectarAsync(cts.Token);
            await servidor.AguardarSessaoConectadaAsync(cts.Token);

            return new Cenario(cts, tarefaServidor, loggerFactory, cliente, tela, energia, acoes, perfis, historico, sinal, snapshot);
        }

        public async ValueTask DisposeAsync()
        {
            await Cliente.DisposeAsync();
            Acoes.CancelarContagem();
            await _cts.CancelAsync();
            try
            {
                await _tarefaServidor;
            }
            catch (OperationCanceledException)
            {
            }

            Acoes.Dispose();
            _loggerFactory.Dispose();
            _cts.Dispose();
        }
    }

    private sealed class SnapshotMutavel
    {
        public SnapshotSistema? Valor { get; set; }
    }

    private sealed class TelaSimulada : IControleTela
    {
        public int ApagarChamadas { get; private set; }

        public Task<EstadoTela> ConsultarEstadoTelaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new EstadoTela(
                TelaApagada: false,
                SessaoBloqueada: false,
                BrilhoPercentual: null,
                TempoDesligamentoVideoAcSegundos: null,
                TempoDesligamentoVideoDcSegundos: null,
                SuspensaoInibida: false,
                MotivoInibicaoSuspensao: null,
                ModoSimulado: true));

        public Task<ResultadoOperacaoEnergia> ApagarTelaSemBloquearAsync(CancellationToken cancellationToken = default)
        {
            ApagarChamadas++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Tela apagada (simulado).", modoSimulado: true));
        }

        public Task<ResultadoOperacaoEnergia> ReacenderTelaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Tela reacesa (simulado).", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> BloquearSessaoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Sessão bloqueada (simulado).", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> AjustarBrilhoAsync(int percentual, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Brilho ajustado (simulado).", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> DefinirTempoDesligamentoVideoAsync(
            int segundosTomada,
            int segundosBateria,
            CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Tempo de vídeo ajustado (simulado).", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> DefinirInibicaoSuspensaoAsync(
            bool inibir,
            string? motivo = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Suspensão ajustada (simulado).", modoSimulado: true));
    }

    private sealed class EnergiaSimulada : IControleEnergia
    {
        public int AplicarPlanoChamadas { get; private set; }
        public int DesligarChamadas { get; private set; }
        public int ReiniciarChamadas { get; private set; }
        public int HibernarChamadas { get; private set; }
        public int SuspenderChamadas { get; private set; }

        public Task<EstadoEnergiaSistema> ConsultarEstadoEnergiaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new EstadoEnergiaSistema(
                AcaoTampaTomada: null,
                AcaoTampaBateria: null,
                EstadoTampa: EstadoTampa.Fechada,
                PlanoEnergiaAtivo: null,
                HibernacaoDisponivel: false,
                NaTomada: true,
                NivelBateriaPercentual: null,
                ModoSimulado: true));

        public Task<bool> ConsultarDisponibilidadeHibernacaoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<ResultadoOperacaoEnergia> DefinirAcaoTampaAsync(
            TipoAlimentacao alimentacao,
            AcaoTampa acao,
            CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Tampa ajustada (simulado).", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> AplicarPlanoEnergiaAsync(PlanoEnergiaBase plano, CancellationToken cancellationToken = default)
        {
            AplicarPlanoChamadas++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Plano aplicado (simulado).", modoSimulado: true));
        }

        public Task<ResultadoOperacaoEnergia> SuspenderAsync(CancellationToken cancellationToken = default)
        {
            SuspenderChamadas++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Suspensão (simulada).", modoSimulado: true));
        }

        public Task<ResultadoOperacaoEnergia> HibernarAsync(CancellationToken cancellationToken = default)
        {
            HibernarChamadas++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Hibernação (simulada).", modoSimulado: true));
        }

        public Task<ResultadoOperacaoEnergia> ReiniciarAsync(CancellationToken cancellationToken = default)
        {
            ReiniciarChamadas++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Reinício (simulado).", modoSimulado: true));
        }

        public Task<ResultadoOperacaoEnergia> DesligarAsync(CancellationToken cancellationToken = default)
        {
            DesligarChamadas++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Desligamento (simulado).", modoSimulado: true));
        }
    }

    private sealed class HistoricoSimulado : IRepositorioHistorico
    {
        public List<EventoHistorico> Eventos { get; } = [];

        public Task RegistrarAmostrasAsync(IReadOnlyList<AmostraHistorico> amostras, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RegistrarEventoAsync(EventoHistorico evento, CancellationToken cancellationToken = default)
        {
            Eventos.Add(evento);
            return Task.CompletedTask;
        }

        public Task<SerieHistorico> ObterSerieAsync(
            MetricaHistorico metrica,
            DateTimeOffset inicioUtc,
            DateTimeOffset fimUtc,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new SerieHistorico(metrica, metrica.ToString(), "%", []));

        public Task<IReadOnlyDictionary<MetricaHistorico, SerieHistorico>> ObterSeriesAsync(
            IReadOnlyCollection<MetricaHistorico> metricas,
            DateTimeOffset inicioUtc,
            DateTimeOffset fimUtc,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyDictionary<MetricaHistorico, SerieHistorico> resultado = metricas
                .Distinct()
                .ToDictionary(m => m, m => new SerieHistorico(m, m.ToString(), "%", []));
            return Task.FromResult(resultado);
        }

        public Task<IReadOnlyList<EventoHistorico>> ObterEventosAsync(
            DateTimeOffset inicioUtc,
            DateTimeOffset fimUtc,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<EventoHistorico>>(
                Eventos.Where(e => e.InstanteUtc >= inicioUtc && e.InstanteUtc <= fimUtc).ToArray());

        public Task<IReadOnlyList<EventoHistorico>> ObterEventosRecentesPorCategoriaAsync(
            string categoria,
            DateTimeOffset inicioUtc,
            DateTimeOffset fimUtc,
            int limite,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<EventoHistorico>>(
                Eventos
                    .Where(e => e.Categoria == categoria && e.InstanteUtc >= inicioUtc && e.InstanteUtc <= fimUtc)
                    .OrderByDescending(e => e.InstanteUtc)
                    .Take(limite)
                    .ToArray());

        public Task<IReadOnlyList<ResumoDiario>> ObterResumosDiariosAsync(DateOnly inicio, DateOnly fim, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ResumoDiario>>([]);

        public Task<IReadOnlyList<ResumoMensal>> ObterResumosMensaisAsync(int anoInicio, int mesInicio, int anoFim, int mesFim, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ResumoMensal>>([]);

        public Task<ResultadoManutencaoHistorico> ConsolidarEExpurgarAsync(DateTimeOffset agoraUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(new ResultadoManutencaoHistorico(0, 0, 0));
    }

    private sealed class AnaliticoSimulado(IRelogio relogio) : IAnaliticoHistorico
    {
        public Task<RelatorioPeriodo> GerarRelatorioAsync(PeriodoRelatorio periodo, CancellationToken cancellationToken = default)
            => Task.FromResult(new RelatorioPeriodo(
                periodo,
                relogio.AgoraUtc,
                relogio.AgoraUtc,
                "Hoje",
                [],
                [],
                []));

        public Task<SeriePeriodo> ObterSeriePeriodoAsync(PeriodoRelatorio periodo, MetricaHistorico metrica, CancellationToken cancellationToken = default)
            => Task.FromResult(new SeriePeriodo(
                periodo,
                relogio.AgoraUtc,
                relogio.AgoraUtc,
                "Hoje",
                new SerieHistorico(metrica, CatalogoHistorico.NomePtBr(metrica), CatalogoHistorico.Unidade(metrica), [])));

        public Task<ResumoEnergiaHoje> ObterResumoEnergiaHojeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ResumoEnergiaHoje(
                relogio.AgoraUtc,
                relogio.AgoraUtc,
                new IndicadorHistorico("consumo_kwh", "Consumo da bateria no período", null, "kWh", OrigemValor.Indisponivel, null),
                new IndicadorHistorico("custo_reais", "Custo estimado", null, "R$", OrigemValor.Indisponivel, null)));
    }

    private sealed class AgendamentosSimulados : IFonteAgendamentosPainel
    {
        public IReadOnlyList<AgendamentoProtegido> ListarAtivos() => [];

        public string DescreverCurto(AgendamentoProtegido agendamento) => agendamento.IdCurto;

        public ResultadoAgendamentoProtegido Cancelar(string? id)
            => ResultadoAgendamentoProtegido.Falha("Agendamento ativo não encontrado.");
    }

    private sealed class AplicativosSimulados(IRelogio relogio) : IFonteAplicativosPainel
    {
        public EstadoCatalogoAplicativos ObterEstadoAtual()
            => new(
                Versao: 1,
                Aplicativos: [],
                Grupos: [],
                GrupoRestauracaoPosReinicio: null,
                Agendamentos: [],
                RestauracaoPosReinicioPendente: false,
                FechamentosVoluntariosRecentes: [],
                AtualizadoEmUtc: relogio.AgoraUtc);

        public Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(string? identificadorApp, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok($"Aplicativo {identificadorApp} aberto (simulado)."));

        public Task<ResultadoOperacaoAplicativo> FecharAplicativoAsync(
            string? identificadorApp,
            bool confirmacaoRecenteValida,
            CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok($"Aplicativo {identificadorApp} fechado (simulado)."));

        public Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DiagnosticoAgente>>([]);

        public Task<SnapshotProcessosSessao> ConsultarProgramasAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new SnapshotProcessosSessao([], []));
    }
}
