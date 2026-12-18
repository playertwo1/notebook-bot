using System.Collections.Specialized;
using Microsoft.Data.Sqlite;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;
using NotebookBot.Core.Telemetria;
using NotebookBot.Service.Painel;
using NotebookBot.Tray.Painel;
using NotebookBot.Tray.Painel.ViewModels;
using NotebookBot.Tray.Temas;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// Testes de migração v3, benchmark de 60 s do MontadorPainelServico, invalidação de cache
/// e atualização preguiçosa das páginas WPF na JanelaPrincipalViewModel.
/// </summary>
public sealed class OtimizacaoPainelCacheLazyTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 17, 15, 0, 0, TimeSpan.Zero);

    // ------------------------------------------------------------------ 1. SQLite v3 migration & parity

    [Fact]
    public async Task RepositorioSqlite_MigracaoV2ParaV3_CriaIndiceCompostoERetornaAvisosIdenticosAoScanCompleto()
    {
        var diretorio = Path.Combine(Path.GetTempPath(), $"nb-v3-{Guid.NewGuid():N}");
        Directory.CreateDirectory(diretorio);
        var caminhoBanco = Path.Combine(diretorio, RepositorioHistoricoSqlite.NomeArquivoPadrao);

        try
        {
            // Cria um banco exatamente no esquema v2 antes de abrir o repositório atual.
            CriarBancoEsquemaV2(caminhoBanco);

            var relogio = new RelogioFalso(BaseUtc);
            using var repo = new RepositorioHistoricoSqlite(diretorio, () => TimeZoneInfo.Utc, relogio: relogio);

            // Registra ruído abundante de outras categorias + avisos válidos + avisos com chave desconhecida.
            for (var i = 0; i < 60; i++)
            {
                await repo.RegistrarEventoAsync(new EventoHistorico(
                    BaseUtc.AddMinutes(-120 + i),
                    "energia",
                    $"Evento de energia {i}",
                    $"energia-{i}"));
            }

            for (var i = 0; i < 25; i++)
            {
                var tipo = (i % 2 == 0) ? TipoAviso.BateriaBaixa : TipoAviso.TemperaturaAlta;
                await repo.RegistrarEventoAsync(new EventoHistorico(
                    BaseUtc.AddMinutes(-50 + i),
                    "aviso",
                    $"Aviso válido #{i}",
                    CatalogoAvisos.ChaveHistorico(tipo, $"k-{i}")));
            }

            // Chaves malformadas na categoria "aviso" devem continuar sendo ignoradas pelo filtro CatalogoAvisos.
            await repo.RegistrarEventoAsync(new EventoHistorico(BaseUtc.AddMinutes(-2), "aviso", "Chave inválida 1", "legado-sem-prefixo"));
            await repo.RegistrarEventoAsync(new EventoHistorico(BaseUtc.AddMinutes(-1), "aviso", "Chave nula", null));

            // Confirma upgrade limpo para versão 3 e existência do índice composto + uso no EXPLAIN QUERY PLAN.
            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = caminhoBanco, Pooling = false }.ToString()))
            {
                await conn.OpenAsync();

                await using (var cmdVersao = conn.CreateCommand())
                {
                    cmdVersao.CommandText = "PRAGMA user_version;";
                    var versao = Convert.ToInt32(await cmdVersao.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
                    Assert.Equal(3, versao);
                    Assert.Equal(RepositorioHistoricoSqlite.VersaoEsquemaAtual, versao);
                }

                await using (var cmdIndice = conn.CreateCommand())
                {
                    cmdIndice.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index' AND name = 'ix_eventos_categoria_instante';";
                    var nomeIndice = (string?)await cmdIndice.ExecuteScalarAsync();
                    Assert.Equal("ix_eventos_categoria_instante", nomeIndice);
                }

                await using (var cmdPlano = conn.CreateCommand())
                {
                    cmdPlano.CommandText =
                        "EXPLAIN QUERY PLAN SELECT instante_utc_ms, categoria, descricao, chave FROM eventos WHERE categoria = 'aviso' AND instante_utc_ms >= 0 AND instante_utc_ms < 9999999999999 ORDER BY instante_utc_ms DESC, rowid LIMIT 40;";
                    var detalhesPlano = new List<string>();
                    await using var leitor = await cmdPlano.ExecuteReaderAsync();
                    while (await leitor.ReadAsync())
                    {
                        detalhesPlano.Add(leitor.GetString(3));
                    }

                    var planoCompleto = string.Join(" | ", detalhesPlano);
                    Assert.Contains("ix_eventos_categoria_instante", planoCompleto, StringComparison.Ordinal);
                    Assert.DoesNotContain("USE TEMP B-TREE", planoCompleto, StringComparison.OrdinalIgnoreCase);
                }
            }

            // Verifica paridade exata entre o caminho antigo (ObterEventosAsync completo) e o caminho filtrado no MontadorPainelServico.
            var inicio = BaseUtc.AddHours(-24);
            var todosEventos = await repo.ObterEventosAsync(inicio, BaseUtc);
            var esperados = todosEventos
                .Where(e => e.Categoria == "aviso")
                .OrderByDescending(e => e.InstanteUtc)
                .Select(e => CatalogoAvisos.TentarObterTipo(e.Chave, out var tipo)
                    ? new AvisoRecentePainel(e.InstanteUtc.ToUniversalTime(), (int)tipo, CatalogoAvisos.NomePtBr(tipo), CatalogoAvisos.SeveridadePadrao(tipo), e.DescricaoPtBr)
                    : null)
                .Where(a => a is not null)
                .Take(ContratoPainel.MaximoAvisosRecentes)
                .Cast<AvisoRecentePainel>()
                .ToArray();

            var energia = new ControleEnergiaEspiao();
            var tela = new ControleTelaSimulado();
            var montador = new MontadorPainelServico(
                relogio,
                () => CriarSnapshot(),
                repo,
                new AnaliticoSimulado(relogio),
                new GerenciadorPerfisEnergia(tela, energia),
                new AgendamentosSimulados(),
                new AplicativosEspiao(relogio),
                () => new EstadoModosEnergia(false, false, null, null, 0, false, null, null),
                tela,
                energia,
                new GerenciadorAcoesEnergia(energia, relogio),
                nomeDispositivo: () => "NotebookV3");

            var painel = await montador.MontarAsync(CancellationToken.None);

            Assert.Equal(ContratoPainel.MaximoAvisosRecentes, esperados.Length);
            Assert.Equal(esperados, painel.AvisosRecentes);
        }
        finally
        {
            if (Directory.Exists(diretorio))
            {
                Directory.Delete(diretorio, recursive: true);
            }
        }
    }

    // ------------------------------------------------------------------ 2. Service 60s 12-poll benchmark

    [Fact]
    public async Task MontadorPainelServico_DozePollsEm60Segundos_ReduzConsultasDeSeriesHibernacaoAvisosEProcessos()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var historico = new RepositorioEspiaoBenchmark();
        var energia = new ControleEnergiaEspiao { HibernacaoNoEstado = true };
        var tela = new ControleTelaSimulado();
        var aplicativos = new AplicativosEspiao(relogio);
        var analitico = new AnaliticoSimulado(relogio);
        var montador = new MontadorPainelServico(
            relogio,
            () => CriarSnapshot(),
            historico,
            analitico,
            new GerenciadorPerfisEnergia(tela, energia),
            new AgendamentosSimulados(),
            aplicativos,
            () => new EstadoModosEnergia(false, false, null, null, 0, false, null, null),
            tela,
            energia,
            new GerenciadorAcoesEnergia(energia, relogio),
            nomeDispositivo: () => "NotebookBenchmark");

        // Simula 12 ticks consecutivos de 5 segundos em uma janela de 60 segundos (t = 0, 5, ..., 55 s).
        PainelServicoIpc? ultimoPainel = null;
        for (var tick = 0; tick < 12; tick++)
        {
            if (tick > 0)
            {
                relogio.Avancar(TimeSpan.FromSeconds(5));
            }

            ultimoPainel = await montador.MontarAsync(CancellationToken.None);
        }

        Assert.NotNull(ultimoPainel);
        // 1 chamada de séries em 60 s (vs. 12 antes).
        Assert.Equal(1, historico.ChamadasObterSeries);
        // 1 chamada de relatório do dia em 60 s.
        Assert.Equal(1, analitico.ChamadasResumoHoje);
        // 0 chamadas duplicadas de hibernação quando ConsultarEstadoEnergiaAsync tem sucesso.
        Assert.Equal(12, energia.ChamadasConsultarEstado);
        Assert.Equal(0, energia.ChamadasConsultarHibernacao);
        Assert.Equal(1, ultimoPainel!.Indicadores.Single(i => i.Chave == ChavesIndicadoresPainelEnergia.HibernacaoDisponivel).Valor);
        // 0 scans completos de 24h; apenas leituras limitadas de "aviso".
        Assert.Equal(0, historico.ChamadasObterEventos);
        Assert.Equal(12, historico.ChamadasObterEventosPorCategoria);
        Assert.Equal("aviso", historico.UltimaCategoriaEventos);
        Assert.InRange(historico.UltimoLimiteEventos, ContratoPainel.MaximoAvisosRecentes, ContratoPainel.MaximoAvisosRecentes * 2);
        // Com TTL de 20 s em 12 ticks (0, 5, ..., 55 s), consulta processos em t=0, 20, 40 s -> 3 chamadas (vs. 12 antes).
        Assert.Equal(3, aplicativos.ChamadasConsultarProgramasEAgentes);

        // Após completar 60 s, o cache de séries expira e renova na próxima leitura.
        relogio.Avancar(TimeSpan.FromSeconds(5));
        await montador.MontarAsync(CancellationToken.None);
        Assert.Equal(2, historico.ChamadasObterSeries);
        Assert.Equal(4, aplicativos.ChamadasConsultarProgramasEAgentes);
    }

    [Fact]
    public async Task MontadorPainelServico_QuandoConsultarEstadoEnergiaFalha_UsaFallbackDeHibernacao()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var energia = new ControleEnergiaEspiao { FalharConsultaEstado = true, HibernacaoFallback = true };
        var tela = new ControleTelaSimulado();
        var montador = new MontadorPainelServico(
            relogio,
            () => CriarSnapshot(),
            new RepositorioEspiaoBenchmark(),
            new AnaliticoSimulado(relogio),
            new GerenciadorPerfisEnergia(tela, energia),
            new AgendamentosSimulados(),
            new AplicativosEspiao(relogio),
            () => new EstadoModosEnergia(false, false, null, null, 0, false, null, null),
            tela,
            energia,
            new GerenciadorAcoesEnergia(energia, relogio),
            nomeDispositivo: () => "NotebookFallback");

        var painel = await montador.MontarAsync(CancellationToken.None);

        Assert.Equal(1, energia.ChamadasConsultarEstado);
        Assert.Equal(1, energia.ChamadasConsultarHibernacao);
        Assert.Equal("Tampa não informada", painel.EstadoTampaPtBr);
        var hib = painel.Indicadores.Single(i => i.Chave == ChavesIndicadoresPainelEnergia.HibernacaoDisponivel);
        Assert.Equal(1, hib.Valor);
        Assert.Equal(OrigemValor.Medido, hib.Origem);
    }

    // ------------------------------------------------------------------ 3. Cache invalidation on app action & ISinalPainel

    [Fact]
    public async Task MontadorPainelServico_AcaoDeAplicativoESinalPainel_InvalidamCacheERefletemEstadoEAvisosImediatamente()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var sinal = new SinalPainel();
        var historico = new RepositorioEspiaoBenchmark();
        var energia = new ControleEnergiaEspiao();
        var tela = new ControleTelaSimulado();
        var aplicativos = new AplicativosEspiao(relogio) { ClaudeEmExecucao = false };
        var perfis = new GerenciadorPerfisEnergia(tela, energia);
        var agendamentos = new AgendamentosSimulados();
        var acoesEnergia = new GerenciadorAcoesEnergia(energia, relogio);

        var montador = new MontadorPainelServico(
            relogio,
            () => CriarSnapshot(),
            historico,
            new AnaliticoSimulado(relogio),
            perfis,
            agendamentos,
            aplicativos,
            () => new EstadoModosEnergia(false, false, null, null, 0, false, null, null),
            tela,
            energia,
            acoesEnergia,
            nomeDispositivo: () => "NotebookCache",
            sinalPainel: sinal);

        var processador = new ProcessadorAcoesPainel(
            relogio,
            acoesEnergia,
            perfis,
            agendamentos,
            aplicativos,
            tela,
            sinalPainel: sinal);

        // 1) Primeira leitura: Claude fechado, popula cache.
        var p1 = await montador.MontarAsync(CancellationToken.None);
        Assert.Equal("Fechado", p1.Aplicativos.Single(a => a.Id == "claude").EstadoPtBr);
        Assert.Equal(1, aplicativos.ChamadasConsultarProgramasEAgentes);

        // 2) Sem ação e dentro do TTL (5 s depois): usa cache (não reconsulta).
        relogio.Avancar(TimeSpan.FromSeconds(5));
        await montador.MontarAsync(CancellationToken.None);
        Assert.Equal(1, aplicativos.ChamadasConsultarProgramasEAgentes);

        // 3) Executar ação AbrirAplicativo invalida o cache imediatamente.
        aplicativos.ClaudeEmExecucao = true;
        var resAbrir = await processador.ProcessarAsync(new SolicitacaoAcaoPainelIpc(
            Guid.NewGuid(),
            AcaoPainel.AbrirAplicativo,
            "claude",
            ConfirmadoLocalmente: false,
            relogio.AgoraUtc));
        Assert.True(resAbrir.Sucesso);

        var p2 = await montador.MontarAsync(CancellationToken.None);
        Assert.Equal(2, aplicativos.ChamadasConsultarProgramasEAgentes);
        Assert.Equal("Em execução", p2.Aplicativos.Single(a => a.Id == "claude").EstadoPtBr);

        // 4) Executar ação FecharAplicativo invalida o cache imediatamente.
        aplicativos.ClaudeEmExecucao = false;
        var resFechar = await processador.ProcessarAsync(new SolicitacaoAcaoPainelIpc(
            Guid.NewGuid(),
            AcaoPainel.FecharAplicativo,
            "claude",
            ConfirmadoLocalmente: true,
            relogio.AgoraUtc));
        Assert.True(resFechar.Sucesso);

        var p3 = await montador.MontarAsync(CancellationToken.None);
        Assert.Equal(3, aplicativos.ChamadasConsultarProgramasEAgentes);
        Assert.Equal("Fechado", p3.Aplicativos.Single(a => a.Id == "claude").EstadoPtBr);

        // 5) Disparar ISinalPainel invalida cache de processos e próxima leitura também traz novo aviso.
        aplicativos.ClaudeEmExecucao = true;
        historico.Eventos.Add(new EventoHistorico(
            relogio.AgoraUtc.AddSeconds(-1),
            "aviso",
            "Temperatura acima do limite",
            CatalogoAvisos.ChaveHistorico(TipoAviso.TemperaturaAlta, "cpu")));
        sinal.Sinalizar("Aviso crítico");

        var p4 = await montador.MontarAsync(CancellationToken.None);
        Assert.Equal(4, aplicativos.ChamadasConsultarProgramasEAgentes);
        Assert.Equal("Em execução", p4.Aplicativos.Single(a => a.Id == "claude").EstadoPtBr);
        Assert.Contains(p4.AvisosRecentes, a => a.MensagemPtBr == "Temperatura acima do limite");
    }

    // ------------------------------------------------------------------ 4. Tray ViewModel lazy page updates

    [Fact]
    public async Task JanelaPrincipalViewModel_AtualizarAsync_AtualizaSomentePaginaSelecionadaEAplicaSnapshotAoTrocarPagina()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var versao = 0;
        var cliente = new ClientePainelSimulado(() =>
        {
            versao++;
            return CriarPainelExemplo(relogio.AgoraUtc, cpu: 20 + versao, avisoMensagem: $"Aviso #{versao}");
        });
        var contexto = new ContextoPainel(cliente, relogio, new ConfirmadorSimulado());
        var temporizador = new TemporizadorSimulado();
        var temas = new GerenciadorTemas(Path.Combine(Path.GetTempPath(), $"nb-lazy-{Guid.NewGuid():N}", "bandeja.json"));
        using var janela = new JanelaPrincipalViewModel(contexto, temporizador, temas, null, null);

        var alteracoesPorPagina = janela.Paginas.ToDictionary(p => p.Id, _ => 0);
        var resetsPorPagina = janela.Paginas.ToDictionary(p => p.Id, _ => 0);
        foreach (var pagina in janela.Paginas)
        {
            void ContarAlteracao(object? _, NotifyCollectionChangedEventArgs e)
            {
                alteracoesPorPagina[pagina.Id]++;
                if (e.Action == NotifyCollectionChangedAction.Reset)
                {
                    resetsPorPagina[pagina.Id]++;
                }
            }

            pagina.Cartoes.CollectionChanged += ContarAlteracao;
            pagina.Linhas.CollectionChanged += ContarAlteracao;
            pagina.Acoes.CollectionChanged += ContarAlteracao;
            pagina.Faixas.CollectionChanged += ContarAlteracao;
            pagina.Graficos.CollectionChanged += ContarAlteracao;
        }

        // Executa 12 atualizações de 5 s permanecendo na página inicial ("visao-geral").
        for (var tick = 0; tick < 12; tick++)
        {
            if (tick > 0)
            {
                relogio.Avancar(TimeSpan.FromSeconds(5));
            }

            await janela.AtualizarAsync();
        }

        Assert.Equal("visao-geral", janela.PaginaSelecionada.Id);
        Assert.True(alteracoesPorPagina["visao-geral"] > 0);
        Assert.Equal(0, resetsPorPagina["visao-geral"]);
        // Todas as 9 páginas ocultas devem ter 0 alterações durante os 12 ticks!
        foreach (var paginaOculta in janela.Paginas.Where(p => p.Id != "visao-geral"))
        {
            Assert.Equal(0, alteracoesPorPagina[paginaOculta.Id]);
        }

        // Trocar para "alertas" popula imediatamente a página a partir do último snapshot em cache, sem nova chamada IPC.
        var chamadasIpcAntes = cliente.ChamadasObter;
        janela.SelecionarPagina("alertas");
        Assert.Equal(chamadasIpcAntes, cliente.ChamadasObter);
        var alertas = janela.Paginas.Single(p => p.Id == "alertas");
        Assert.Contains(alertas.Linhas, l => l.Detalhe == "Aviso #12");
        Assert.True(alteracoesPorPagina["alertas"] > 0);
        Assert.Equal(0, resetsPorPagina["alertas"]);

        // Trocar de volta para "visao-geral" sem novo snapshot não dispara novas alterações.
        var alteracoesVisaoAntes = alteracoesPorPagina["visao-geral"];
        janela.SelecionarPagina("visao-geral");
        Assert.Equal(alteracoesVisaoAntes, alteracoesPorPagina["visao-geral"]);
    }

    // ------------------------------------------------------------------ Helpers & Fakes

    private static void CriarBancoEsquemaV2(string caminhoBanco)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = caminhoBanco,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE amostras (
                instante_utc_ms INTEGER NOT NULL,
                metrica INTEGER NOT NULL,
                valor REAL NULL,
                origem INTEGER NOT NULL
            );
            CREATE INDEX ix_amostras_instante ON amostras (instante_utc_ms);
            CREATE INDEX ix_amostras_metrica_instante ON amostras (metrica, instante_utc_ms);
            CREATE TABLE eventos (
                instante_utc_ms INTEGER NOT NULL,
                categoria TEXT NOT NULL,
                descricao TEXT NOT NULL,
                chave TEXT NULL
            );
            CREATE INDEX ix_eventos_instante ON eventos (instante_utc_ms);
            CREATE TABLE resumos_diarios (
                dia TEXT NOT NULL,
                metrica INTEGER NOT NULL,
                minimo REAL NULL,
                media REAL NULL,
                maximo REAL NULL,
                amostras INTEGER NOT NULL,
                origem INTEGER NOT NULL,
                PRIMARY KEY (dia, metrica)
            );
            CREATE TABLE resumos_mensais (
                ano INTEGER NOT NULL,
                mes INTEGER NOT NULL,
                metrica INTEGER NOT NULL,
                minimo REAL NULL,
                media REAL NULL,
                maximo REAL NULL,
                amostras INTEGER NOT NULL,
                origem INTEGER NOT NULL,
                PRIMARY KEY (ano, mes, metrica)
            );
            CREATE TABLE dias_consolidados (
                dia TEXT NOT NULL PRIMARY KEY,
                consolidado_em_utc_ms INTEGER NOT NULL,
                fuso_id TEXT NULL
            );
            PRAGMA user_version = 2;
            """;
        cmd.ExecuteNonQuery();
    }

    private static SnapshotSistema CriarSnapshot() => new(
        BaseUtc,
        DesempenhoSistema.Indisponivel() with
        {
            UsoCpuPercentual = ValorTelemetria<double>.Medido(30, "%"),
            UsoRamPercentual = ValorTelemetria<double>.Medido(40, "%")
        },
        BateriaSistema.Indisponivel() with
        {
            NivelPercentual = ValorTelemetria<double>.Medido(80, "%"),
            ConsumoSistemaWatts = ValorTelemetria<double>.Medido(15, "W")
        },
        TermicoSistema.Indisponivel() with
        {
            TemperaturaCpuCelsius = ValorTelemetria<double>.Medido(55, "°C")
        },
        RedeSistema.Indisponivel(),
        SamsungSistema.Indisponivel(),
        []);

    private static PainelServicoIpc CriarPainelExemplo(DateTimeOffset agora, double cpu, string avisoMensagem) => new(
        Versao: ContratoPainel.Versao,
        GeradoEmUtc: agora,
        NomeDispositivo: "Notebook Teste",
        EstadoIcone: EstadoIconeBandeja.Conectado,
        ResumoEstadoPtBr: "Perfil Equilibrado.",
        PerfilAtivoPtBr: "Equilibrado",
        ModoAutonomoAtivo: false,
        TelaApagada: false,
        EstadoTampaPtBr: "Tampa aberta",
        Indicadores:
        [
            new IndicadorPainel(ContratoPainel.ChaveCpu, "CPU", cpu, "%", OrigemValor.Medido, null),
            new IndicadorPainel(ContratoPainel.ChaveRam, "RAM", 45, "%", OrigemValor.Medido, null),
            new IndicadorPainel(ContratoPainel.ChaveBateria, "Bateria", 80, "%", OrigemValor.Medido, null),
        ],
        SeriesUltimaHora: [],
        Perfis: [new PerfilPainel("equilibrado", "Equilibrado", "Perfil base", true)],
        Agendamentos: [],
        AvisosRecentes: [new AvisoRecentePainel(agora, (int)TipoAviso.TemperaturaAlta, "Temperatura alta", SeveridadeAviso.Critico, avisoMensagem)],
        Aplicativos: [new AplicativoPainel("claude", "Claude", "Fechado", true, true, false)],
        Agentes: [new AgentePainel("Claude", "Claude", "Parado", null)],
        ContagemEmAndamento: null);

    private sealed class RepositorioEspiaoBenchmark : IRepositorioHistorico
    {
        public List<EventoHistorico> Eventos { get; } = [];
        public int ChamadasObterSeries { get; private set; }
        public int ChamadasObterEventos { get; private set; }
        public int ChamadasObterEventosPorCategoria { get; private set; }
        public string? UltimaCategoriaEventos { get; private set; }
        public int UltimoLimiteEventos { get; private set; }

        public Task RegistrarAmostrasAsync(IReadOnlyList<AmostraHistorico> amostras, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RegistrarEventoAsync(EventoHistorico evento, CancellationToken cancellationToken = default)
        {
            Eventos.Add(evento);
            return Task.CompletedTask;
        }

        public Task<SerieHistorico> ObterSerieAsync(MetricaHistorico metrica, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(new SerieHistorico(metrica, metrica.ToString(), "%", []));

        public Task<IReadOnlyDictionary<MetricaHistorico, SerieHistorico>> ObterSeriesAsync(
            IReadOnlyCollection<MetricaHistorico> metricas,
            DateTimeOffset inicioUtc,
            DateTimeOffset fimUtc,
            CancellationToken cancellationToken = default)
        {
            ChamadasObterSeries++;
            IReadOnlyDictionary<MetricaHistorico, SerieHistorico> resultado = metricas
                .Distinct()
                .ToDictionary(m => m, m => new SerieHistorico(m, m.ToString(), "%", []));
            return Task.FromResult(resultado);
        }

        public Task<IReadOnlyList<EventoHistorico>> ObterEventosAsync(DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
        {
            ChamadasObterEventos++;
            return Task.FromResult<IReadOnlyList<EventoHistorico>>(Eventos.ToArray());
        }

        public Task<IReadOnlyList<EventoHistorico>> ObterEventosRecentesPorCategoriaAsync(
            string categoria,
            DateTimeOffset inicioUtc,
            DateTimeOffset fimUtc,
            int limite,
            CancellationToken cancellationToken = default)
        {
            ChamadasObterEventosPorCategoria++;
            UltimaCategoriaEventos = categoria;
            UltimoLimiteEventos = limite;
            return Task.FromResult<IReadOnlyList<EventoHistorico>>(
                Eventos
                    .Where(e => e.Categoria == categoria && e.InstanteUtc >= inicioUtc && e.InstanteUtc < fimUtc)
                    .OrderByDescending(e => e.InstanteUtc)
                    .Take(limite)
                    .ToArray());
        }

        public Task<IReadOnlyList<ResumoDiario>> ObterResumosDiariosAsync(DateOnly inicio, DateOnly fim, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ResumoDiario>>([]);

        public Task<IReadOnlyList<ResumoMensal>> ObterResumosMensaisAsync(int anoInicio, int mesInicio, int anoFim, int mesFim, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ResumoMensal>>([]);

        public Task<ResultadoManutencaoHistorico> ConsolidarEExpurgarAsync(DateTimeOffset agoraUtc, CancellationToken cancellationToken = default)
            => Task.FromResult(new ResultadoManutencaoHistorico(0, 0, 0));
    }

    private sealed class AnaliticoSimulado(IRelogio relogio) : IAnaliticoHistorico
    {
        public int ChamadasResumoHoje { get; private set; }

        public Task<RelatorioPeriodo> GerarRelatorioAsync(PeriodoRelatorio periodo, CancellationToken cancellationToken = default)
            => Task.FromResult(new RelatorioPeriodo(periodo, relogio.AgoraUtc, relogio.AgoraUtc, "Hoje", [], [], []));

        public Task<SeriePeriodo> ObterSeriePeriodoAsync(PeriodoRelatorio periodo, MetricaHistorico metrica, CancellationToken cancellationToken = default)
            => Task.FromResult(new SeriePeriodo(periodo, relogio.AgoraUtc, relogio.AgoraUtc, "Hoje", new SerieHistorico(metrica, metrica.ToString(), "%", [])));

        public Task<ResumoEnergiaHoje> ObterResumoEnergiaHojeAsync(CancellationToken cancellationToken = default)
        {
            ChamadasResumoHoje++;
            return Task.FromResult(new ResumoEnergiaHoje(
                relogio.AgoraUtc.AddHours(-1),
                relogio.AgoraUtc,
                new IndicadorHistorico(ContratoPainel.ChaveConsumoHojeKwh, "Consumo de hoje", 0.5, "kWh", OrigemValor.Estimado, null),
                new IndicadorHistorico(ContratoPainel.ChaveCustoHoje, "Custo de hoje", 0.45, "R$", OrigemValor.Estimado, null)));
        }
    }

    private sealed class ControleEnergiaEspiao : IControleEnergia
    {
        public bool FalharConsultaEstado { get; set; }
        public bool HibernacaoNoEstado { get; set; } = true;
        public bool HibernacaoFallback { get; set; } = true;
        public int ChamadasConsultarEstado { get; private set; }
        public int ChamadasConsultarHibernacao { get; private set; }

        public Task<EstadoEnergiaSistema> ConsultarEstadoEnergiaAsync(CancellationToken cancellationToken = default)
        {
            ChamadasConsultarEstado++;
            if (FalharConsultaEstado)
            {
                throw new InvalidOperationException("Falha simulada ao consultar estado de energia.");
            }

            return Task.FromResult(new EstadoEnergiaSistema(null, null, EstadoTampa.Aberta, PlanoEnergiaBase.Equilibrado, HibernacaoNoEstado, true, 80, true));
        }

        public Task<bool> ConsultarDisponibilidadeHibernacaoAsync(CancellationToken cancellationToken = default)
        {
            ChamadasConsultarHibernacao++;
            return Task.FromResult(HibernacaoFallback);
        }

        public Task<ResultadoOperacaoEnergia> DefinirAcaoTampaAsync(TipoAlimentacao alimentacao, AcaoTampa acao, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("ok", true));

        public Task<ResultadoOperacaoEnergia> AplicarPlanoEnergiaAsync(PlanoEnergiaBase plano, CancellationToken cancellationToken = default)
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

    private sealed class ControleTelaSimulado : IControleTela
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

    private sealed class AgendamentosSimulados : IFonteAgendamentosPainel
    {
        public IReadOnlyList<AgendamentoProtegido> ListarAtivos() => [];
        public string DescreverCurto(AgendamentoProtegido agendamento) => agendamento.IdCurto;
        public ResultadoAgendamentoProtegido Cancelar(string? identificador) => ResultadoAgendamentoProtegido.Falha("não encontrado");
    }

    private sealed class AplicativosEspiao(IRelogio relogio) : IFonteAplicativosPainel
    {
        public bool ClaudeEmExecucao { get; set; }
        public int ChamadasConsultarProgramasEAgentes { get; private set; }

        public EstadoCatalogoAplicativos ObterEstadoAtual() => new(
            1,
            [new ConfiguracaoAplicativoAutorizado(AplicativoSessaoAutorizado.Claude, Favorito: true, CaminhoExecutavelLocal: @"C:\Apps\Claude.exe")],
            [],
            null,
            [],
            false,
            [],
            relogio.AgoraUtc);

        public Task<SnapshotProcessosSessao> ConsultarProgramasAsync(CancellationToken cancellationToken = default)
        {
            IReadOnlyList<ProcessoAutorizadoEmExecucao> emExecucao = ClaudeEmExecucao
                ? [new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Claude, 1001, "Claude", true, 2.0, 150.0, null)]
                : [];
            return Task.FromResult(new SnapshotProcessosSessao(emExecucao, [], []));
        }

        public Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DiagnosticoAgente>>(
                [new DiagnosticoAgente(AplicativoSessaoAutorizado.Claude, ClaudeEmExecucao, EstadoTarefaAgente.Ocioso, 0, 0, 0, true, "ok")]);

        public Task<SnapshotAplicativosEAgentesPainel> ConsultarProgramasEAgentesAsync(CancellationToken cancellationToken = default)
        {
            ChamadasConsultarProgramasEAgentes++;
            IReadOnlyList<ProcessoAutorizadoEmExecucao> emExecucao = ClaudeEmExecucao
                ? [new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Claude, 1001, "Claude", true, 2.0, 150.0, null)]
                : [];
            var processos = new SnapshotProcessosSessao(emExecucao, [], []);
            IReadOnlyList<DiagnosticoAgente> agentes =
            [
                new DiagnosticoAgente(AplicativoSessaoAutorizado.Claude, ClaudeEmExecucao, EstadoTarefaAgente.Ocioso, 0, 0, 0, true, "ok")
            ];
            return Task.FromResult(new SnapshotAplicativosEAgentesPainel(processos, agentes));
        }

        public Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(string? identificadorApp, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok("Aplicativo aberto."));

        public Task<ResultadoOperacaoAplicativo> FecharAplicativoAsync(string? identificadorApp, bool confirmacaoRecenteValida, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok("Aplicativo fechado."));
    }

    private sealed class ClientePainelSimulado(Func<PainelServicoIpc> fabricar) : IClientePainelBandeja
    {
        public int ChamadasObter { get; private set; }
        public event Action? PainelInvalidado
        {
            add { }
            remove { }
        }

        public Task<PainelServicoIpc> ObterPainelAsync(CancellationToken cancellationToken)
        {
            ChamadasObter++;
            return Task.FromResult(fabricar());
        }

        public Task<ResultadoAcaoPainelIpc> ExecutarAcaoAsync(SolicitacaoAcaoPainelIpc solicitacao, CancellationToken cancellationToken)
            => Task.FromResult(new ResultadoAcaoPainelIpc(solicitacao.IdSolicitacao, true, "OK"));
    }

    private sealed class ConfirmadorSimulado : IConfirmadorLocal
    {
        public bool Confirmar(string titulo, string mensagem) => true;
    }

    private sealed class TemporizadorSimulado : ITemporizadorPainel
    {
        public bool EmExecucao { get; private set; }
        public void Iniciar(TimeSpan intervalo, Action aoDisparar) => EmExecucao = true;
        public void Parar() => EmExecucao = false;
    }
}
