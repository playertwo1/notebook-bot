using System.Reflection;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Ipc;
using Xunit;

namespace NotebookBot.Tests;

public sealed class ColaboradoresManagersEInterfacesEstreitasTests
{
    private sealed class RelogioControlado : IRelogio
    {
        public DateTimeOffset AgoraUtc { get; set; } = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class ProvedorBootFalso : IProvedorInicioSistema
    {
        public DateTimeOffset BootUtc { get; set; } = new(2026, 6, 15, 8, 0, 0, TimeSpan.Zero);
        public DateTimeOffset ObterInicioSistemaUtc() => BootUtc;
    }

    private sealed class RepositorioAgendamentosMemoria : IRepositorioAgendamentosProtegidos
    {
        private EstadoAgendamentosProtegidos _estado = new(1, [], new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero));
        public EstadoAgendamentosProtegidos CarregarOuCriarPadrao() => _estado;
        public void Salvar(EstadoAgendamentosProtegidos estado) => _estado = estado;
    }

    private sealed class RepositorioAplicativosMemoria : IRepositorioEstadoAplicativos
    {
        private EstadoCatalogoAplicativos _estado;

        public RepositorioAplicativosMemoria(DateTimeOffset agoraUtc)
        {
            _estado = new EstadoCatalogoAplicativos(
                Versao: 1,
                Aplicativos: CatalogoAplicativosAutorizados.Todos
                    .Select(d => new ConfiguracaoAplicativoAutorizado(d.Id))
                    .ToArray(),
                Grupos: [],
                GrupoRestauracaoPosReinicio: null,
                Agendamentos: [],
                RestauracaoPosReinicioPendente: false,
                FechamentosVoluntariosRecentes: [],
                AtualizadoEmUtc: agoraUtc);
        }

        public EstadoCatalogoAplicativos CarregarOuCriarPadrao() => _estado;
        public void Salvar(EstadoCatalogoAplicativos estado) => _estado = estado;
    }

    private sealed class DetectorAtividadeStub : IDetectorAtividade
    {
        public EstadoAtividade Estado { get; set; } = EstadoAtividade.Ociosa;
        public bool? AgentesConfirmadamenteEncerrados { get; set; } = true;
        public IReadOnlyList<ItemAtividade> Itens { get; set; } = [];
        public IReadOnlyList<string> FontesIndisponiveis { get; set; } = [];

        public Task<RelatorioAtividade> AvaliarAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new RelatorioAtividade(
                Estado,
                Itens,
                FontesIndisponiveis,
                [],
                AgentesEmExecucao: Estado == EstadoAtividade.Ativa,
                AgentesConfirmadamenteEncerrados: AgentesConfirmadamenteEncerrados,
                SegundosOciosoSessao: 300,
                AvaliadoEmUtc: new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero)));
    }

    private sealed class ControleEnergiaStub : IControleEnergia
    {
        public bool HibernacaoDisponivel { get; set; } = true;

        public Task<EstadoEnergiaSistema> ConsultarEstadoEnergiaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new EstadoEnergiaSistema(
                AcaoTampa.Suspender, AcaoTampa.Suspender, EstadoTampa.Aberta, PlanoEnergiaBase.Equilibrado,
                HibernacaoDisponivel, true, 90, true));

        public Task<bool> ConsultarDisponibilidadeHibernacaoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(HibernacaoDisponivel);

        public Task<ResultadoOperacaoEnergia> DefinirAcaoTampaAsync(TipoAlimentacao alimentacao, AcaoTampa acao, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("OK", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> AplicarPlanoEnergiaAsync(PlanoEnergiaBase plano, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("OK", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> SuspenderAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Suspenso", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> HibernarAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Hibernado", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> DesligarAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Desligado", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> ReiniciarAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Reiniciado", modoSimulado: true));
    }

    private sealed class ControladorAplicativosStub : IControladorAplicativosAgendados
    {
        public bool AgendadorLegadoAtivo { get; set; } = true;
        public List<AgendamentoAplicativo> LegadosPendentes { get; } = [];
        public List<Guid> Migrados { get; } = [];
        public List<string?> AberturasSolicitadas { get; } = [];
        public List<(string? Id, bool Confirmado)> FechamentosSolicitados { get; } = [];

        public IReadOnlyList<AgendamentoAplicativo> ListarAgendamentosLegadosPendentes()
            => LegadosPendentes.Where(a => !Migrados.Contains(a.Id)).ToArray();

        public void MarcarAgendamentosLegadosMigrados(IEnumerable<Guid> ids)
            => Migrados.AddRange(ids);

        public Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(
            string? identificadorApp,
            CancellationToken cancellationToken = default)
        {
            AberturasSolicitadas.Add(identificadorApp);
            return Task.FromResult(ResultadoOperacaoAplicativo.Ok($"Aplicativo '{identificadorApp}' aberto."));
        }

        public Task<ResultadoOperacaoAplicativo> FecharAplicativoAsync(
            string? identificadorApp,
            bool confirmacaoRecenteValida,
            CancellationToken cancellationToken = default)
        {
            FechamentosSolicitados.Add((identificadorApp, confirmacaoRecenteValida));
            return Task.FromResult(ResultadoOperacaoAplicativo.Ok($"Aplicativo '{identificadorApp}' fechado."));
        }
    }

    private sealed class ExecutorAcoesEnergiaStub : IExecutorAcoesEnergiaAgendadas
    {
        public event Action<ContagemEnergiaPendente, ResultadoOperacaoEnergia>? ContagemConcluida;

        public ContagemEnergiaPendente? ContagemAtual { get; set; }
        public List<TipoAcaoEnergiaCritica> AcoesImediatas { get; } = [];
        public List<TipoAcaoEnergiaCritica> ContagensIniciadas { get; } = [];
        public List<Guid?> ContagensCanceladas { get; } = [];

        public ContagemEnergiaPendente? ObterContagemPendente() => ContagemAtual;

        public ResultadoOperacaoEnergia CancelarContagem(Guid? id = null)
        {
            ContagensCanceladas.Add(id);
            if (ContagemAtual is null || ContagemAtual.Cancelado || ContagemAtual.Executado)
            {
                return ResultadoOperacaoEnergia.Falha("Sem contagem pendente.");
            }

            ContagemAtual = ContagemAtual with { Cancelado = true };
            return ResultadoOperacaoEnergia.Ok("Contagem cancelada.");
        }

        public Task<ResultadoOperacaoEnergia> ExecutarAcaoImediataAsync(
            TipoAcaoEnergiaCritica acao,
            CancellationToken cancellationToken = default)
        {
            AcoesImediatas.Add(acao);
            return Task.FromResult(ResultadoOperacaoEnergia.Ok($"{acao} executado."));
        }

        public Task<(ResultadoOperacaoEnergia Resultado, ContagemEnergiaPendente? Contagem)> IniciarContagemRegressivaAsync(
            TipoAcaoEnergiaCritica acao,
            string perfilAtivo,
            bool modoAutonomoAtivo,
            CancellationToken cancellationToken = default)
        {
            ContagensIniciadas.Add(acao);
            var agora = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
            var contagem = new ContagemEnergiaPendente(
                Guid.NewGuid(),
                acao,
                agora,
                agora.AddSeconds(30),
                new ResumoPreDesligamento(perfilAtivo, modoAutonomoAtivo, true, 90, "Resumo teste"),
                Cancelado: false,
                Executado: false);
            ContagemAtual = contagem;
            return Task.FromResult((ResultadoOperacaoEnergia.Ok($"Contagem de {acao} iniciada."), (ContagemEnergiaPendente?)contagem));
        }

        public void DispararConclusaoContagem(ContagemEnergiaPendente contagem, ResultadoOperacaoEnergia resultado)
        {
            if (ContagemAtual is not null && ContagemAtual.Id == contagem.Id)
            {
                ContagemAtual = ContagemAtual with { Executado = true };
            }

            ContagemConcluida?.Invoke(contagem, resultado);
        }
    }

    private sealed class GerenciadorProcessosStub : IGerenciadorProcessos
    {
        public SnapshotProcessosSessao Snapshot { get; set; } = new([], []);
        public List<AplicativoSessaoAutorizado> Abertos { get; } = [];
        public List<AplicativoSessaoAutorizado> Fechados { get; } = [];

        public Task<IReadOnlyList<ProcessoAutorizadoEmExecucao>> ListarProcessosAutorizadosAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Snapshot.EmExecucao);

        public Task<SnapshotProcessosSessao> InspecionarProcessosAutorizadosAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Snapshot);

        public Task<SnapshotProcessosSessao> ConsultarProcessosAutorizadosAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Snapshot);

        public Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
        {
            Abertos.Add(aplicativo);
            return Task.FromResult(ResultadoOperacaoAplicativo.Ok($"Aberto {aplicativo}", [aplicativo]));
        }

        public Task<ResultadoOperacaoAplicativo> FecharAplicativoNormalAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
        {
            Fechados.Add(aplicativo);
            return Task.FromResult(ResultadoOperacaoAplicativo.Ok($"Fechado {aplicativo}", [aplicativo]));
        }

        public Task<ResultadoOperacaoAplicativo> ReiniciarAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok($"Reiniciado {aplicativo}", [aplicativo]));
    }

    private sealed class ProvedorAgentesStub : IProvedorAgentes
    {
        public IReadOnlyList<DiagnosticoAgente> Agentes { get; set; } = [];

        public Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Agentes);

        public Task<DiagnosticoAgente> ConsultarAgenteAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
        {
            var encontrado = Agentes.FirstOrDefault(a => a.Aplicativo == aplicativo)
                ?? new DiagnosticoAgente(aplicativo, false, EstadoTarefaAgente.Ocioso, 0, 0, 0, true, "Ocioso");
            return Task.FromResult(encontrado);
        }
    }

    private sealed class ProvedorCotasStub : IProvedorCotasOpenUsage
    {
        public Task<ResumoCotasOpenUsage> ConsultarCotasAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ResumoCotasOpenUsage(true, DateTimeOffset.UtcNow, [], "OK"));
    }

    [Fact]
    public void InterfacesEstreitas_DefinemApenasOsCincoMembrosEsperados_EGerenciadorAgendamentosNaoDependeDeConcretos()
    {
        var membrosApps = typeof(IControladorAplicativosAgendados).GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m is not MethodInfo { IsSpecialName: true })
            .Select(m => m.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            [
                nameof(IControladorAplicativosAgendados.AbrirAplicativoAsync),
                nameof(IControladorAplicativosAgendados.AgendadorLegadoAtivo),
                nameof(IControladorAplicativosAgendados.FecharAplicativoAsync),
                nameof(IControladorAplicativosAgendados.ListarAgendamentosLegadosPendentes),
                nameof(IControladorAplicativosAgendados.MarcarAgendamentosLegadosMigrados)
            ],
            membrosApps);

        var membrosEnergia = typeof(IExecutorAcoesEnergiaAgendadas).GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m is not MethodInfo { IsSpecialName: true })
            .Select(m => m.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            [
                nameof(IExecutorAcoesEnergiaAgendadas.CancelarContagem),
                nameof(IExecutorAcoesEnergiaAgendadas.ContagemConcluida),
                nameof(IExecutorAcoesEnergiaAgendadas.ExecutarAcaoImediataAsync),
                nameof(IExecutorAcoesEnergiaAgendadas.IniciarContagemRegressivaAsync),
                nameof(IExecutorAcoesEnergiaAgendadas.ObterContagemPendente)
            ],
            membrosEnergia);

        Assert.True(typeof(IControladorAplicativosAgendados).IsAssignableFrom(typeof(GerenciadorAplicativosEAgentes)));
        Assert.True(typeof(IExecutorAcoesEnergiaAgendadas).IsAssignableFrom(typeof(GerenciadorAcoesEnergia)));

        var ctor = typeof(GerenciadorAgendamentosProtegidos).GetConstructors().Single();
        var parametros = ctor.GetParameters();
        Assert.Equal("acoesEnergia", parametros[3].Name);
        Assert.Equal(typeof(IExecutorAcoesEnergiaAgendadas), parametros[3].ParameterType);
        Assert.Equal("aplicativos", parametros[5].Name);
        Assert.Equal(typeof(IControladorAplicativosAgendados), parametros[5].ParameterType);

        Type[] tiposAgendamentos =
        [
            typeof(GerenciadorAgendamentosProtegidos),
            typeof(RepositorioEstadoAgendamentosInterno),
            typeof(ValidadorECriadorAgendamentos),
            typeof(ExecutorAcoesAgendadas),
            typeof(AvaliadorCicloAgendamentos),
            typeof(FormatadorAgendamentosProtegidos)
        ];

        foreach (var tipo in tiposAgendamentos)
        {
            var campos = tipo.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            Assert.DoesNotContain(campos, f => f.FieldType == typeof(GerenciadorAplicativosEAgentes));
            Assert.DoesNotContain(campos, f => f.FieldType == typeof(GerenciadorAcoesEnergia));
        }
    }

    [Fact]
    public async Task GerenciadorAgendamentosProtegidos_ComStubsEstreitos_MigraLegadosExecutaECancelaContagem()
    {
        var relogio = new RelogioControlado();
        var repo = new RepositorioAgendamentosMemoria();
        var detector = new DetectorAtividadeStub();
        var energia = new ExecutorAcoesEnergiaStub();
        var controleEnergia = new ControleEnergiaStub();
        var apps = new ControladorAplicativosStub();
        var boot = new ProvedorBootFalso { BootUtc = relogio.AgoraUtc.AddHours(-2) };

        apps.LegadosPendentes.Add(new AgendamentoAplicativo(
            Guid.NewGuid(),
            AplicativoSessaoAutorizado.T3Code,
            TipoAcaoAgendamentoAplicativo.Abrir,
            relogio.AgoraUtc.AddMinutes(5),
            ExigeConfirmacaoRecente: false,
            ConfirmadoEmUtc: relogio.AgoraUtc,
            Executado: false,
            Cancelado: false));

        var gerenciador = new GerenciadorAgendamentosProtegidos(
            repo,
            relogio,
            detector,
            energia,
            controleEnergia,
            apps,
            fusoLocal: TimeZoneInfo.Utc,
            provedorBoot: boot);

        // Migração via IControladorAplicativosAgendados
        var migrados = gerenciador.MigrarAgendamentosLegados(usuarioId: 1001);
        Assert.Equal(1, migrados);
        Assert.False(apps.AgendadorLegadoAtivo);
        Assert.Single(apps.Migrados);
        Assert.Single(gerenciador.ObterAvisosPendentes());

        // Execução de abrir app no horário via stub
        relogio.AgoraUtc = relogio.AgoraUtc.AddMinutes(5);
        var avisosAbertura = await gerenciador.AvaliarCicloAsync(relogio.AgoraUtc);
        Assert.Single(avisosAbertura);
        Assert.Equal(["t3code"], apps.AberturasSolicitadas);

        // Agendamento de desligamento dispara contagem regressiva e permite cancelamento durante Disparando
        var criacao = await gerenciador.CriarAsync(
            new SolicitacaoAgendamento(
                AcaoAgendamento.Desligar,
                null,
                GatilhoAgendamento.HorarioFixo,
                relogio.AgoraUtc.AddMinutes(2),
                PoliticaAgendamento.SolicitarAutorizacao,
                null),
            usuarioId: 1001);
        Assert.True(criacao.Sucesso);
        var agDesligar = criacao.Agendamento!;

        relogio.AgoraUtc = relogio.AgoraUtc.AddMinutes(2);
        await gerenciador.AvaliarCicloAsync(relogio.AgoraUtc);
        Assert.Equal([TipoAcaoEnergiaCritica.Desligar], energia.ContagensIniciadas);
        Assert.Equal(EstadoAgendamentoProtegido.Disparando, gerenciador.ObterPorId(agDesligar.IdCurto)!.Estado);

        var cancelamento = gerenciador.Cancelar(agDesligar.IdCurto);
        Assert.True(cancelamento.Sucesso);
        Assert.Equal(EstadoAgendamentoProtegido.Cancelado, gerenciador.ObterPorId(agDesligar.IdCurto)!.Estado);
        Assert.Single(energia.ContagensCanceladas);
    }

    [Fact]
    public async Task GerenciadorAgendamentosProtegidos_ComStubsEstreitos_TrataFalhaDeContagemEAguardaConclusao()
    {
        var relogio = new RelogioControlado();
        var repo = new RepositorioAgendamentosMemoria();
        var detector = new DetectorAtividadeStub { Estado = EstadoAtividade.Ociosa };
        var energia = new ExecutorAcoesEnergiaStub();
        var controleEnergia = new ControleEnergiaStub();
        var apps = new ControladorAplicativosStub();

        var gerenciador = new GerenciadorAgendamentosProtegidos(
            repo,
            relogio,
            detector,
            energia,
            controleEnergia,
            apps,
            fusoLocal: TimeZoneInfo.Utc);

        // 1. Falha no callback ContagemConcluida marca Falhou e enfileira aviso
        var criarReiniciar = await gerenciador.CriarAsync(
            new SolicitacaoAgendamento(
                AcaoAgendamento.Reiniciar,
                null,
                GatilhoAgendamento.HorarioFixo,
                relogio.AgoraUtc.AddMinutes(1),
                PoliticaAgendamento.Cancelar,
                null),
            usuarioId: 1001);
        var idReiniciar = criarReiniciar.Agendamento!.IdCurto;

        relogio.AgoraUtc = relogio.AgoraUtc.AddMinutes(1);
        await gerenciador.AvaliarCicloAsync(relogio.AgoraUtc);
        Assert.NotNull(energia.ContagemAtual);

        energia.DispararConclusaoContagem(energia.ContagemAtual!, ResultadoOperacaoEnergia.Falha("Permissão negada"));
        Assert.Equal(EstadoAgendamentoProtegido.Falhou, gerenciador.ObterPorId(idReiniciar)!.Estado);
        Assert.Contains(gerenciador.ObterAvisosPendentes(), a => a.TextoPtBr.Contains("Permissão negada", StringComparison.Ordinal));

        // 2. Política AguardarConclusao exige 2 ciclos ociosos consecutivos antes de hibernar
        detector.Estado = EstadoAtividade.Ativa;
        detector.Itens = [new ItemAtividade(TipoAtividade.Agente, "Codex executando")];

        var criarHibernar = await gerenciador.CriarAsync(
            new SolicitacaoAgendamento(
                AcaoAgendamento.Hibernar,
                null,
                GatilhoAgendamento.HorarioFixo,
                relogio.AgoraUtc.AddMinutes(1),
                PoliticaAgendamento.AguardarConclusao,
                null),
            usuarioId: 1001);
        var idHibernar = criarHibernar.Agendamento!.IdCurto;

        relogio.AgoraUtc = relogio.AgoraUtc.AddMinutes(1);
        await gerenciador.AvaliarCicloAsync(relogio.AgoraUtc);
        Assert.Equal(EstadoAgendamentoProtegido.AguardandoConclusao, gerenciador.ObterPorId(idHibernar)!.Estado);

        detector.Estado = EstadoAtividade.Ociosa;
        detector.Itens = [];
        relogio.AgoraUtc = relogio.AgoraUtc.AddSeconds(15);
        await gerenciador.AvaliarCicloAsync(relogio.AgoraUtc);
        Assert.Empty(energia.AcoesImediatas); // 1º ciclo ocioso ainda não executa

        relogio.AgoraUtc = relogio.AgoraUtc.AddSeconds(15);
        await gerenciador.AvaliarCicloAsync(relogio.AgoraUtc);
        Assert.Equal([TipoAcaoEnergiaCritica.Hibernar], energia.AcoesImediatas);
        Assert.Equal(EstadoAgendamentoProtegido.Concluido, gerenciador.ObterPorId(idHibernar)!.Estado);
    }

    [Fact]
    public async Task GerenciadorAgendamentosProtegidos_ComStubsEstreitos_FecharAppExigeAutorizacaoERecuperacaoPosBoot()
    {
        var relogio = new RelogioControlado();
        var repo = new RepositorioAgendamentosMemoria();
        var detector = new DetectorAtividadeStub();
        var energia = new ExecutorAcoesEnergiaStub();
        var controleEnergia = new ControleEnergiaStub();
        var apps = new ControladorAplicativosStub();
        var boot = new ProvedorBootFalso { BootUtc = relogio.AgoraUtc.AddHours(-1) };

        var gerenciador = new GerenciadorAgendamentosProtegidos(
            repo,
            relogio,
            detector,
            energia,
            controleEnergia,
            apps,
            fusoLocal: TimeZoneInfo.Utc,
            provedorBoot: boot);

        var criado = await gerenciador.CriarAsync(
            new SolicitacaoAgendamento(
                AcaoAgendamento.FecharAplicativo,
                AplicativoSessaoAutorizado.T3Code,
                GatilhoAgendamento.HorarioFixo,
                relogio.AgoraUtc.AddMinutes(1),
                PoliticaAgendamento.SolicitarAutorizacao,
                null),
            usuarioId: 1001);
        var idCurto = criado.Agendamento!.IdCurto;

        relogio.AgoraUtc = relogio.AgoraUtc.AddMinutes(1);
        await gerenciador.AvaliarCicloAsync(relogio.AgoraUtc);
        Assert.Equal(EstadoAgendamentoProtegido.AguardandoAutorizacao, gerenciador.ObterPorId(idCurto)!.Estado);
        Assert.Empty(apps.FechamentosSolicitados);

        var autorizado = await gerenciador.AutorizarAsync(idCurto, usuarioId: 1001);
        Assert.True(autorizado.Sucesso);
        Assert.Equal([("t3code", true)], apps.FechamentosSolicitados);
        Assert.Equal(EstadoAgendamentoProtegido.Concluido, gerenciador.ObterPorId(idCurto)!.Estado);

        // Recuperação pós-reinício com boot mais novo conclui Desligar em Disparando
        var criarDesligar = await gerenciador.CriarAsync(
            new SolicitacaoAgendamento(
                AcaoAgendamento.Desligar,
                null,
                GatilhoAgendamento.HorarioFixo,
                relogio.AgoraUtc.AddMinutes(1),
                PoliticaAgendamento.Cancelar,
                null),
            usuarioId: 1001);
        relogio.AgoraUtc = relogio.AgoraUtc.AddMinutes(1);
        await gerenciador.AvaliarCicloAsync(relogio.AgoraUtc);
        Assert.Equal(EstadoAgendamentoProtegido.Disparando, gerenciador.ObterPorId(criarDesligar.Agendamento!.IdCurto)!.Estado);

        boot.BootUtc = relogio.AgoraUtc.AddMinutes(2);
        relogio.AgoraUtc = relogio.AgoraUtc.AddMinutes(3);
        var avisosRecuperacao = await gerenciador.RecuperarAposInicioAsync();
        Assert.Contains(avisosRecuperacao, a => a.Contains(GerenciadorAgendamentosProtegidos.AvisoRetornoDesligamento, StringComparison.Ordinal));
        Assert.Equal(EstadoAgendamentoProtegido.Concluido, gerenciador.ObterPorId(criarDesligar.Agendamento!.IdCurto)!.Estado);
    }

    [Fact]
    public void Colaborador_CatalogoEGruposAplicativos_ValidaAllowlistFavoritosEGrupos()
    {
        var relogio = new RelogioControlado();
        var repo = new RepositorioAplicativosMemoria(relogio.AgoraUtc);
        var logs = new List<string>();
        var estado = new EstadoInternoAplicativosEAgentes(repo, relogio, logs.Add);
        var catalogo = new CatalogoEGruposAplicativos(estado);

        var rejeitado = catalogo.EditarFavorito("malware.exe", true);
        Assert.False(rejeitado.Sucesso);
        Assert.True(rejeitado.BloqueadoPorSeguranca);
        Assert.Single(logs);

        var favoritoOk = catalogo.EditarFavorito("t3code", true);
        Assert.True(favoritoOk.Sucesso);
        Assert.True(estado.ObterConfiguracao(AplicativoSessaoAutorizado.T3Code)!.Favorito);

        var grupoOk = catalogo.CriarOuAtualizarGrupo("Dev_Work", ["t3code", "claude"], restaurarAposReinicio: true);
        Assert.True(grupoOk.Sucesso);
        Assert.Equal("dev_work", estado.ObterEstadoAtual().GrupoRestauracaoPosReinicio);

        var removido = catalogo.RemoverGrupo("dev_work");
        Assert.True(removido.Sucesso);
        Assert.Null(estado.ObterEstadoAtual().GrupoRestauracaoPosReinicio);
        Assert.False(CatalogoEGruposAplicativos.TentarNormalizarNomeGrupo("nome invalido!", out _));
    }

    [Fact]
    public async Task Colaborador_MonitorRecuperacaoAplicativos_ReabreEmQuedaInesperadaERespeitaFechamentoVoluntario()
    {
        var relogio = new RelogioControlado();
        var repo = new RepositorioAplicativosMemoria(relogio.AgoraUtc);
        var processos = new GerenciadorProcessosStub();
        var agentes = new ProvedorAgentesStub();
        var estado = new EstadoInternoAplicativosEAgentes(repo, relogio);
        var catalogo = new CatalogoEGruposAplicativos(estado);
        var monitor = new MonitorRecuperacaoAplicativos(estado, processos, agentes, relogio);

        catalogo.DefinirPoliticaAplicativo("t3code", monitorarRecuperacao: true);

        // Evidência positiva de queda -> reabre (tentativa 1/3)
        processos.Snapshot = new SnapshotProcessosSessao(
            [],
            [new EvidenciaSaidaProcessoAutorizado(AplicativoSessaoAutorizado.T3Code, 1234, CausaSaidaProcessoAutorizado.QuedaInesperada, -1, relogio.AgoraUtc, "Crash")]);

        var alertas = await monitor.ExecutarCicloMonitoramentoERecuperacaoAsync();
        Assert.Contains(alertas, a => a.Codigo == "app_recuperado");
        Assert.Equal([AplicativoSessaoAutorizado.T3Code], processos.Abertos);

        // Fechamento voluntário impede reabertura mesmo com saída registrada
        monitor.RegistrarFechamentoVoluntario(AplicativoSessaoAutorizado.T3Code);
        processos.Abertos.Clear();
        var alertasAposVoluntario = await monitor.ExecutarCicloMonitoramentoERecuperacaoAsync();
        Assert.DoesNotContain(alertasAposVoluntario, a => a.Codigo == "app_recuperado");
        Assert.Empty(processos.Abertos);
    }

    [Fact]
    public async Task Colaborador_RestauradorBootEAvisoPreDesligamento_RestauraUmaVezPorBootEAlertaTrabalhoAtivo()
    {
        var relogio = new RelogioControlado();
        var repo = new RepositorioAplicativosMemoria(relogio.AgoraUtc);
        var processos = new GerenciadorProcessosStub();
        var agentes = new ProvedorAgentesStub
        {
            Agentes =
            [
                new DiagnosticoAgente(AplicativoSessaoAutorizado.Codex, true, EstadoTarefaAgente.EmExecucao, 1, 0, 0, true, "Rodando tarefa")
            ]
        };
        var boot = new ProvedorBootFalso { BootUtc = relogio.AgoraUtc.AddMinutes(-5) };
        var estado = new EstadoInternoAplicativosEAgentes(repo, relogio);
        var catalogo = new CatalogoEGruposAplicativos(estado);
        var monitor = new MonitorRecuperacaoAplicativos(estado, processos, agentes, relogio);
        var restaurador = new RestauradorBootEAvisoPreDesligamento(estado, processos, agentes, boot, monitor);

        catalogo.DefinirPoliticaAplicativo("t3code", iniciarComWindows: true);

        var primeira = await restaurador.RestaurarNoBootAtualAsync();
        Assert.Equal(EstadoRestauracaoBoot.Concluida, primeira.Estado);
        Assert.Equal([AplicativoSessaoAutorizado.T3Code], processos.Abertos);

        var segunda = await restaurador.RestaurarNoBootAtualAsync();
        Assert.Equal(EstadoRestauracaoBoot.JaProcessadoNesteBoot, segunda.Estado);
        Assert.Single(processos.Abertos);

        processos.Snapshot = new SnapshotProcessosSessao(
            [new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Codex, 42, "Codex", true, 12.0, 256.0, null)],
            []);
        var alertaPreDesligamento = await restaurador.GerarAlertaPreDesligamentoAsync();
        Assert.Contains("ATENÇÃO: trabalhos em andamento/intervenção", alertaPreDesligamento, StringComparison.Ordinal);
        Assert.Contains("Codex", alertaPreDesligamento, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Colaborador_AgendadorLegadoAplicativos_RespeitaFlagDesligadoEMarcaInterrompidos()
    {
        var relogio = new RelogioControlado();
        var repo = new RepositorioAplicativosMemoria(relogio.AgoraUtc);
        var processos = new GerenciadorProcessosStub();
        var agentes = new ProvedorAgentesStub();
        var cotas = new ProvedorCotasStub();
        var estado = new EstadoInternoAplicativosEAgentes(repo, relogio);
        var monitor = new MonitorRecuperacaoAplicativos(estado, processos, agentes, relogio);
        var controlador = new ControladorProcessosEAgentes(estado, processos, agentes, cotas, monitor);
        var legado = new AgendadorLegadoAplicativos(estado, processos, relogio, monitor, controlador);

        var (res, ag) = legado.AgendarAplicativoEm("t3code", TipoAcaoAgendamentoAplicativo.Abrir, TimeSpan.FromMinutes(1));
        Assert.True(res.Sucesso);
        Assert.NotNull(ag);

        // Desligado pelo N6: não executa nada mesmo vencido
        legado.AgendadorLegadoAtivo = false;
        relogio.AgoraUtc = relogio.AgoraUtc.AddMinutes(2);
        var alertasDesligado = new List<AlertaMonitoramentoAplicativo>();
        await legado.ProcessarAgendamentosVencidosAsync(alertasDesligado, relogio.AgoraUtc, CancellationToken.None);
        Assert.Empty(alertasDesligado);
        Assert.Empty(processos.Abertos);

        // Quando ativo: executa dentro da tolerância
        legado.AgendadorLegadoAtivo = true;
        var alertasAtivo = new List<AlertaMonitoramentoAplicativo>();
        await legado.ProcessarAgendamentosVencidosAsync(alertasAtivo, relogio.AgoraUtc, CancellationToken.None);
        Assert.Contains(alertasAtivo, a => a.Codigo == "agendamento_aberto");
        Assert.Equal([AplicativoSessaoAutorizado.T3Code], processos.Abertos);
    }

    [Fact]
    public void Colaboradores_RepositorioEstadoEFormatadorAgendamentos_GarantemCompareAndSetEFormatacaoPtBr()
    {
        var relogio = new RelogioControlado();
        var repo = new RepositorioAgendamentosMemoria();
        var estadoInterno = new RepositorioEstadoAgendamentosInterno(repo, relogio, () => TimeZoneInfo.Utc);
        var formatador = new FormatadorAgendamentosProtegidos(() => TimeZoneInfo.Utc);

        var ag = new AgendamentoProtegido(
            Guid.NewGuid(),
            "abc123",
            AcaoAgendamento.Hibernar,
            null,
            GatilhoAgendamento.HorarioFixo,
            relogio.AgoraUtc.AddMinutes(10),
            PoliticaAgendamento.AguardarConclusao,
            null,
            EstadoAgendamentoProtegido.Pendente,
            relogio.AgoraUtc,
            relogio.AgoraUtc,
            1001,
            [new TransicaoAgendamento(relogio.AgoraUtc, EstadoAgendamentoProtegido.Pendente, "Criado")]);
        repo.Salvar(new EstadoAgendamentosProtegidos(1, [ag], relogio.AgoraUtc));

        // Compare-and-set rejeita predicado falso sem alterar estado
        var falho = estadoInterno.AtualizarSe(
            ag.Id,
            a => a.Estado == EstadoAgendamentoProtegido.Disparando,
            a => a with { Estado = EstadoAgendamentoProtegido.Cancelado });
        Assert.Null(falho);
        Assert.Equal(EstadoAgendamentoProtegido.Pendente, estadoInterno.ObterPorGuid(ag.Id)!.Estado);

        // Compare-and-set aplica quando predicado casa
        var ok = estadoInterno.Transicionar(ag, EstadoAgendamentoProtegido.Cancelado, "Teste", relogio.AgoraUtc);
        Assert.NotNull(ok);
        Assert.Equal(EstadoAgendamentoProtegido.Cancelado, estadoInterno.ObterPorGuid(ag.Id)!.Estado);

        // Formatação pt-BR
        Assert.Equal("hibernar", FormatadorAgendamentosProtegidos.NomeAcao(AcaoAgendamento.Hibernar));
        Assert.Equal("aguardando conclusão", FormatadorAgendamentosProtegidos.NomeEstado(EstadoAgendamentoProtegido.AguardandoConclusao));
        Assert.Contains("abc123: hibernar", formatador.DescreverCurto(ag), StringComparison.Ordinal);
        Assert.Contains("aguarda a conclusão", formatador.Resumir(new SolicitacaoAgendamento(
            AcaoAgendamento.Hibernar, null, GatilhoAgendamento.HorarioFixo, relogio.AgoraUtc.AddMinutes(10), PoliticaAgendamento.AguardarConclusao, null)), StringComparison.Ordinal);
    }
}
