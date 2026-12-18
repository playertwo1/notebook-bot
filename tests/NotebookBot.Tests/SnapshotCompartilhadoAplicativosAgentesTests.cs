using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;
using NotebookBot.Core.Telemetria;
using NotebookBot.Service.Aplicativos;
using NotebookBot.Service.Painel;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// Testes unitários e de regressão para o compartilhamento de um único snapshot de processos
/// entre as projeções de aplicativos e agentes no painel e no alerta pré-desligamento.
/// </summary>
public sealed class SnapshotCompartilhadoAplicativosAgentesTests
{
    private static readonly DateTimeOffset InicioUtc = new(2026, 12, 16, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task MontadorPainelServico_MontarAsync_ConsultaProcessosUmaUnicaVezEProjetaAppsEAgentes()
    {
        var relogio = new RelogioFixo(InicioUtc);
        var processos = new GerenciadorProcessosContadorFake
        {
            SnapshotAtual = new SnapshotProcessosSessao(
                EmExecucao:
                [
                    new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Claude, 101, "Claude", true, 5.2, 240.0, null),
                    new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Lumen, 102, "Lumen", true, 1.0, 90.0, null)
                ],
                SaidasObservadas: [],
                AplicativosNaoVerificaveis: [AplicativoSessaoAutorizado.Antigravity])
        };

        var provedorAgentes = new ProvedorAgentesLocal(processos);
        var gerenciador = CriarGerenciador(relogio, processos, provedorAgentes);
        var montador = CriarMontador(relogio, gerenciador);

        var painel = await montador.MontarAsync(CancellationToken.None);

        Assert.Equal(1, processos.ChamadasConsultar);
        Assert.Equal(0, processos.ChamadasInspecionar);
        Assert.Equal(0, processos.ChamadasListar);

        var claudeApp = painel.Aplicativos.Single(a => a.Id == "claude");
        Assert.Equal("Em execução", claudeApp.EstadoPtBr);
        Assert.True(claudeApp.Favorito);
        Assert.False(claudeApp.PodeAbrir);
        Assert.True(claudeApp.PodeFechar);

        var openUsageApp = painel.Aplicativos.Single(a => a.Id == "openusage");
        Assert.Equal("Fechado", openUsageApp.EstadoPtBr);
        Assert.True(openUsageApp.PodeAbrir);
        Assert.False(openUsageApp.PodeFechar);

        var codexApp = painel.Aplicativos.Single(a => a.Id == "codex");
        Assert.Equal("Não configurado", codexApp.EstadoPtBr);
        Assert.False(codexApp.PodeAbrir);
        Assert.False(codexApp.PodeFechar);

        var antigravityApp = painel.Aplicativos.Single(a => a.Id == "antigravity");
        Assert.Equal("Estado desconhecido", antigravityApp.EstadoPtBr);
        Assert.False(antigravityApp.PodeAbrir);
        Assert.False(antigravityApp.PodeFechar);

        var claudeAgente = painel.Agentes.Single(a => a.Id == nameof(AplicativoSessaoAutorizado.Claude));
        Assert.Equal("Em execução", claudeAgente.EstadoPtBr);

        var orcaAgente = painel.Agentes.Single(a => a.Id == nameof(AplicativoSessaoAutorizado.Orca));
        Assert.Equal("Parado", orcaAgente.EstadoPtBr);

        // Dentro do TTL de cache curto, reaproveita o snapshot de processos; após invalidar, reflete imediatamente o estado ao vivo.
        processos.SnapshotAtual = new SnapshotProcessosSessao([], [], []);
        montador.InvalidarCacheAplicativos();
        var painel2 = await montador.MontarAsync(CancellationToken.None);

        Assert.Equal(2, processos.ChamadasConsultar);
        Assert.Equal("Fechado", painel2.Aplicativos.Single(a => a.Id == "claude").EstadoPtBr);
        Assert.Equal("Parado", painel2.Agentes.Single(a => a.Id == nameof(AplicativoSessaoAutorizado.Claude)).EstadoPtBr);
    }

    [Fact]
    public async Task GerarAlertaPreDesligamentoAsync_ConsultaProcessosUmaUnicaVezEMantemAvisosIdenticos()
    {
        var relogio = new RelogioFixo(InicioUtc);
        var processos = new GerenciadorProcessosContadorFake
        {
            SnapshotAtual = new SnapshotProcessosSessao(
                EmExecucao:
                [
                    new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Claude, 201, "Claude", true, 3.0, 180.0, null)
                ],
                SaidasObservadas: [],
                AplicativosNaoVerificaveis: [AplicativoSessaoAutorizado.Lumen])
        };

        var provedorAgentes = new ProvedorAgentesLocal(processos);
        var gerenciador = CriarGerenciador(relogio, processos, provedorAgentes);

        var alerta = await gerenciador.GerarAlertaPreDesligamentoAsync(CancellationToken.None);

        Assert.Equal(1, processos.ChamadasConsultar);
        Assert.Equal(0, processos.ChamadasInspecionar);
        Assert.Equal(0, processos.ChamadasListar);

        Assert.Contains("Estado de tarefa desconhecido (integração indisponível) para apps abertos: Claude.", alerta);
        Assert.Contains("Não foi possível verificar se estão abertos (executável não configurado na bandeja): Lumen.", alerta);
        Assert.Contains("Aplicativos autorizados abertos: Claude.", alerta);
    }

    [Fact]
    public async Task SessaoIndisponivel_DegradaPainelEAlertaPreDesligamentoSemExcecoesEComNoMaximoUmaConsulta()
    {
        var relogio = new RelogioFixo(InicioUtc);
        var processos = new GerenciadorProcessosContadorFake
        {
            ErroAoConsultar = new InvalidOperationException("Sessão interativa indisponível.")
        };

        var provedorAgentes = new ProvedorAgentesLocal(processos);
        var gerenciador = CriarGerenciador(relogio, processos, provedorAgentes);
        var montador = CriarMontador(relogio, gerenciador);

        var painel = await montador.MontarAsync(CancellationToken.None);

        Assert.Equal(1, processos.ChamadasConsultar);
        Assert.NotEmpty(painel.Aplicativos);
        Assert.All(painel.Aplicativos, app =>
        {
            Assert.Equal("Estado desconhecido", app.EstadoPtBr);
            Assert.False(app.PodeAbrir);
            Assert.False(app.PodeFechar);
        });
        Assert.Empty(painel.Agentes);

        var alerta = await gerenciador.GerarAlertaPreDesligamentoAsync(CancellationToken.None);

        Assert.Equal(2, processos.ChamadasConsultar);
        Assert.Equal("Não foi possível verificar aplicativos abertos na sessão (Sessão interativa indisponível.).", alerta);
    }

    [Fact]
    public async Task PilhaRealComGerenciadorProcessosServico_EnviaUmComandoIpcENaoDrenaSaidasPendentes()
    {
        var relogio = new RelogioFixo(InicioUtc);
        var comandosListar = 0;
        var entregaSaida = true;
        var evidenciaQueda = new EvidenciaSaidaProcessoAutorizado(
            AplicativoSessaoAutorizado.Orca,
            500,
            CausaSaidaProcessoAutorizado.QuedaInesperada,
            unchecked((int)0xC0000005),
            InicioUtc,
            "Queda simulada");

        Task<EventoSessaoIpc> EnviarIpcAsync(ComandoSessaoIpc comando, CancellationToken _)
        {
            if (comando.Acao == TipoAcaoSessao.ListarProcessosAutorizados)
            {
                comandosListar++;
                IReadOnlyList<EvidenciaSaidaProcessoAutorizado> saidas = entregaSaida ? [evidenciaQueda] : [];
                entregaSaida = false;
                return Task.FromResult(new EventoSessaoIpc(
                    Guid.NewGuid(),
                    comando.ComandoId,
                    comando.Acao,
                    comando.AplicativoAlvo,
                    StatusExecucaoSessao.ExecutadoComSucesso,
                    true,
                    "ok",
                    relogio.AgoraUtc,
                    ProcessosAutorizados:
                    [
                        new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Claude, 301, "Claude", true, null, 150.0, null)
                    ],
                    SaidasObservadas: saidas,
                    AplicativosNaoVerificaveis: [AplicativoSessaoAutorizado.Lumen]));
            }

            throw new InvalidOperationException($"Ação inesperada: {comando.Acao}");
        }

        var gp = new GerenciadorProcessosServico(EnviarIpcAsync, relogio);
        var provedorAgentes = new ProvedorAgentesLocal(gp);
        var gerenciador = CriarGerenciador(relogio, gp, provedorAgentes);
        var montador = CriarMontador(relogio, gerenciador);

        var painel = await montador.MontarAsync(CancellationToken.None);
        Assert.Equal(1, comandosListar);
        Assert.Equal("Em execução", painel.Aplicativos.Single(a => a.Id == "claude").EstadoPtBr);
        Assert.Equal("Em execução", painel.Agentes.Single(a => a.Id == nameof(AplicativoSessaoAutorizado.Claude)).EstadoPtBr);

        var alerta = await gerenciador.GerarAlertaPreDesligamentoAsync(CancellationToken.None);
        Assert.Equal(2, comandosListar);
        Assert.Contains("Aplicativos autorizados abertos: Claude.", alerta);

        // Evidência de queda acumulada em _saidasPendentes só pode ser drenada por InspecionarProcessosAutorizadosAsync.
        var inspecao = await gp.InspecionarProcessosAutorizadosAsync(CancellationToken.None);
        Assert.Single(inspecao.SaidasObservadas);
        Assert.Equal(AplicativoSessaoAutorizado.Orca, inspecao.SaidasObservadas[0].Aplicativo);
    }

    [Fact]
    public async Task FalhaNoProvedorDeAgentes_NaoApagaEstadoRealDosAplicativosNoPainel()
    {
        var relogio = new RelogioFixo(InicioUtc);
        var processos = new GerenciadorProcessosContadorFake
        {
            SnapshotAtual = new SnapshotProcessosSessao(
                EmExecucao:
                [
                    new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Claude, 401, "Claude", true, null, null, null)
                ],
                SaidasObservadas: [])
        };
        var provedorComFalha = new ProvedorAgentesQueFalha();
        var gerenciador = CriarGerenciador(relogio, processos, provedorComFalha);
        var montador = CriarMontador(relogio, gerenciador);

        var painel = await montador.MontarAsync(CancellationToken.None);

        Assert.Equal(1, processos.ChamadasConsultar);
        Assert.Equal("Em execução", painel.Aplicativos.Single(a => a.Id == "claude").EstadoPtBr);
        Assert.Empty(painel.Agentes);
    }

    [Fact]
    public async Task MetodosIsoladosEFakesAntigos_MantemCompatibilidadeEComportamento()
    {
        var relogio = new RelogioFixo(InicioUtc);
        var processos = new GerenciadorProcessosContadorFake
        {
            SnapshotAtual = new SnapshotProcessosSessao(
                EmExecucao:
                [
                    new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Codex, 501, "Codex", true, null, 120.0, null)
                ],
                SaidasObservadas: [])
        };
        var provedorLocal = new ProvedorAgentesLocal(processos);
        var gerenciador = CriarGerenciador(relogio, processos, provedorLocal);

        var snap = await gerenciador.ConsultarProgramasAsync(CancellationToken.None);
        Assert.Single(snap.EmExecucao);

        var agentes = await gerenciador.ConsultarAgentesAsync(CancellationToken.None);
        Assert.True(agentes.Single(a => a.Aplicativo == AplicativoSessaoAutorizado.Codex).EmExecucao);

        var codex = await provedorLocal.ConsultarAgenteAsync(AplicativoSessaoAutorizado.Codex, CancellationToken.None);
        Assert.True(codex.EmExecucao);
        Assert.Equal(3, processos.ChamadasConsultar);

        // Fake antigo sem override do novo método usa implementação padrão da interface.
        IProvedorAgentes fakeAntigo = new ProvedorAgentesSomenteLegadoFake();
        var diagLegado = await fakeAntigo.ConsultarAgentesAsync(snap, CancellationToken.None);
        Assert.Single(diagLegado);
        Assert.Equal(AplicativoSessaoAutorizado.Claude, diagLegado[0].Aplicativo);
    }

    private static GerenciadorAplicativosEAgentes CriarGerenciador(
        IRelogio relogio,
        IGerenciadorProcessos processos,
        IProvedorAgentes provedorAgentes)
    {
        var estado = new EstadoCatalogoAplicativos(
            Versao: 1,
            Aplicativos:
            [
                new ConfiguracaoAplicativoAutorizado(AplicativoSessaoAutorizado.Claude, @"C:\Apps\Claude.exe", Favorito: true),
                new ConfiguracaoAplicativoAutorizado(AplicativoSessaoAutorizado.OpenUsage, @"C:\Apps\OpenUsage.exe"),
                new ConfiguracaoAplicativoAutorizado(AplicativoSessaoAutorizado.Codex, null),
                new ConfiguracaoAplicativoAutorizado(AplicativoSessaoAutorizado.Antigravity, @"C:\Apps\Antigravity.exe"),
                new ConfiguracaoAplicativoAutorizado(AplicativoSessaoAutorizado.Lumen, null),
                new ConfiguracaoAplicativoAutorizado(AplicativoSessaoAutorizado.Orca, @"C:\Apps\Orca.exe")
            ],
            Grupos: [],
            GrupoRestauracaoPosReinicio: null,
            Agendamentos: [],
            RestauracaoPosReinicioPendente: false,
            FechamentosVoluntariosRecentes: [],
            AtualizadoEmUtc: relogio.AgoraUtc);

        return new GerenciadorAplicativosEAgentes(
            new RepositorioMemoriaFake(estado),
            processos,
            provedorAgentes,
            new CotasVaziasFake(),
            relogio,
            new InicioSistemaFixo(InicioUtc.AddHours(-2)));
    }

    private static MontadorPainelServico CriarMontador(IRelogio relogio, IFonteAplicativosPainel fonteAplicativos)
    {
        var tela = new TelaFake();
        var energia = new EnergiaFake();
        return new MontadorPainelServico(
            relogio,
            obterSnapshot: () => null,
            historico: new HistoricoVazioFake(),
            analitico: new AnaliticoVazioFake(),
            perfis: new GerenciadorPerfisEnergia(tela, energia),
            agendamentos: new AgendamentosVaziosFake(),
            aplicativos: fonteAplicativos,
            obterModos: () => new EstadoModosEnergia(false, false, null, null, 0, false, null, null, false),
            controleTela: tela,
            controleEnergia: energia,
            acoesEnergia: new GerenciadorAcoesEnergia(energia, relogio));
    }

    private sealed class RelogioFixo(DateTimeOffset agora) : IRelogio
    {
        public DateTimeOffset AgoraUtc => agora;
    }

    private sealed class InicioSistemaFixo(DateTimeOffset inicio) : IProvedorInicioSistema
    {
        public DateTimeOffset ObterInicioSistemaUtc() => inicio;
    }

    private sealed class RepositorioMemoriaFake(EstadoCatalogoAplicativos estado) : IRepositorioEstadoAplicativos
    {
        private EstadoCatalogoAplicativos _estado = estado;
        public EstadoCatalogoAplicativos CarregarOuCriarPadrao() => _estado;
        public void Salvar(EstadoCatalogoAplicativos estado) => _estado = estado;
    }

    private sealed class CotasVaziasFake : IProvedorCotasOpenUsage
    {
        public Task<ResumoCotasOpenUsage> ConsultarCotasAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ResumoCotasOpenUsage(false, null, [], "Indisponível"));
    }

    private sealed class GerenciadorProcessosContadorFake : IGerenciadorProcessos
    {
        public int ChamadasListar { get; private set; }
        public int ChamadasConsultar { get; private set; }
        public int ChamadasInspecionar { get; private set; }
        public SnapshotProcessosSessao SnapshotAtual { get; set; } = new([], []);
        public Exception? ErroAoConsultar { get; set; }

        public Task<IReadOnlyList<ProcessoAutorizadoEmExecucao>> ListarProcessosAutorizadosAsync(CancellationToken cancellationToken = default)
        {
            ChamadasListar++;
            if (ErroAoConsultar is not null)
            {
                throw ErroAoConsultar;
            }

            return Task.FromResult(SnapshotAtual.EmExecucao);
        }

        public Task<SnapshotProcessosSessao> ConsultarProcessosAutorizadosAsync(CancellationToken cancellationToken = default)
        {
            ChamadasConsultar++;
            if (ErroAoConsultar is not null)
            {
                throw ErroAoConsultar;
            }

            return Task.FromResult(SnapshotAtual);
        }

        public Task<SnapshotProcessosSessao> InspecionarProcessosAutorizadosAsync(CancellationToken cancellationToken = default)
        {
            ChamadasInspecionar++;
            if (ErroAoConsultar is not null)
            {
                throw ErroAoConsultar;
            }

            return Task.FromResult(SnapshotAtual);
        }

        public Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok("ok"));

        public Task<ResultadoOperacaoAplicativo> FecharAplicativoNormalAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok("ok"));

        public Task<ResultadoOperacaoAplicativo> ReiniciarAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok("ok"));
    }

    private sealed class ProvedorAgentesQueFalha : IProvedorAgentes
    {
        public Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Falha simulada no provedor de agentes.");

        public Task<DiagnosticoAgente> ConsultarAgenteAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Falha simulada no provedor de agentes.");
    }

    private sealed class ProvedorAgentesSomenteLegadoFake : IProvedorAgentes
    {
        public Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DiagnosticoAgente>>(
            [
                new DiagnosticoAgente(AplicativoSessaoAutorizado.Claude, true, EstadoTarefaAgente.Ocioso, 0, 0, 0, true, "Legado")
            ]);

        public Task<DiagnosticoAgente> ConsultarAgenteAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => Task.FromResult(new DiagnosticoAgente(aplicativo, false, EstadoTarefaAgente.Ocioso, 0, 0, 0, true, "Legado"));
    }

    private sealed class HistoricoVazioFake : IRepositorioHistorico
    {
        public Task RegistrarAmostrasAsync(IReadOnlyList<AmostraHistorico> amostras, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RegistrarEventoAsync(EventoHistorico evento, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<SerieHistorico> ObterSerieAsync(MetricaHistorico metrica, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(new SerieHistorico(metrica, metrica.ToString(), "%", []));
        public Task<IReadOnlyDictionary<MetricaHistorico, SerieHistorico>> ObterSeriesAsync(
            IReadOnlyCollection<MetricaHistorico> metricas,
            DateTimeOffset inicioUtc,
            DateTimeOffset fimUtc,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyDictionary<MetricaHistorico, SerieHistorico>>(
                metricas.Distinct().ToDictionary(m => m, m => new SerieHistorico(m, m.ToString(), "%", [])));
        public Task<IReadOnlyList<EventoHistorico>> ObterEventosAsync(DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<EventoHistorico>>([]);
        public Task<IReadOnlyList<EventoHistorico>> ObterEventosRecentesPorCategoriaAsync(string categoria, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, int limite, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<EventoHistorico>>([]);
        public Task<IReadOnlyList<ResumoDiario>> ObterResumosDiariosAsync(DateOnly inicio, DateOnly fim, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ResumoDiario>>([]);
        public Task<IReadOnlyList<ResumoMensal>> ObterResumosMensaisAsync(int anoInicio, int mesInicio, int anoFim, int mesFim, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ResumoMensal>>([]);
        public Task<ResultadoManutencaoHistorico> ConsolidarEExpurgarAsync(DateTimeOffset agoraUtc, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class AnaliticoVazioFake : IAnaliticoHistorico
    {
        public Task<RelatorioPeriodo> GerarRelatorioAsync(PeriodoRelatorio periodo, CancellationToken cancellationToken = default)
            => Task.FromResult(new RelatorioPeriodo(periodo, InicioUtc, InicioUtc, "Hoje", [], [], []));
        public Task<SeriePeriodo> ObterSeriePeriodoAsync(PeriodoRelatorio periodo, MetricaHistorico metrica, CancellationToken cancellationToken = default)
            => Task.FromResult(new SeriePeriodo(periodo, InicioUtc, InicioUtc, "Hoje", new SerieHistorico(metrica, metrica.ToString(), "%", [])));
        public Task<ResumoEnergiaHoje> ObterResumoEnergiaHojeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ResumoEnergiaHoje(
                InicioUtc,
                InicioUtc,
                new IndicadorHistorico("consumo_kwh", "Consumo", null, "kWh", OrigemValor.Indisponivel, "Sem dados."),
                new IndicadorHistorico("custo_reais", "Custo", null, "R$", OrigemValor.Indisponivel, "Sem dados.")));
    }

    private sealed class AgendamentosVaziosFake : IFonteAgendamentosPainel
    {
        public IReadOnlyList<AgendamentoProtegido> ListarAtivos() => [];
        public string DescreverCurto(AgendamentoProtegido agendamento) => agendamento.IdCurto;
        public ResultadoAgendamentoProtegido Cancelar(string? id) => ResultadoAgendamentoProtegido.Falha("Não encontrado");
    }

    private sealed class TelaFake : IControleTela
    {
        public Task<EstadoTela> ConsultarEstadoTelaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new EstadoTela(false, false, null, null, null, false, null, true));
        public Task<ResultadoOperacaoEnergia> ApagarTelaSemBloquearAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> ReacenderTelaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> BloquearSessaoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> AjustarBrilhoAsync(int percentual, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> DefinirTempoDesligamentoVideoAsync(int segundosTomada, int segundosBateria, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> DefinirInibicaoSuspensaoAsync(bool inibir, string? motivo = null, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
    }

    private sealed class EnergiaFake : IControleEnergia
    {
        public Task<EstadoEnergiaSistema> ConsultarEstadoEnergiaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new EstadoEnergiaSistema(null, null, EstadoTampa.Aberta, null, true, false, null, true));
        public Task<bool> ConsultarDisponibilidadeHibernacaoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(true);
        public Task<ResultadoOperacaoEnergia> AplicarPlanoEnergiaAsync(PlanoEnergiaBase plano, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> DefinirAcaoTampaAsync(TipoAlimentacao alimentacao, AcaoTampa acao, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> SuspenderAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> HibernarAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> ReiniciarAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
        public Task<ResultadoOperacaoEnergia> DesligarAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));
    }
}
