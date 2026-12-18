using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Painel;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Service.Painel;

/// <summary>
/// Monta a fotografia do painel (<see cref="PainelServicoIpc"/>) a partir das fontes reais do serviço (N8.1 item 3).
/// Nunca lança por fonte indisponível: a leitura ausente vira valor nulo com origem Indisponível, nunca zero.
/// </summary>
public sealed class MontadorPainelServico
{
    private static readonly TimeSpan TempoLimiteFonte = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan JanelaAvisosRecentes = TimeSpan.FromHours(24);
    private static readonly TimeSpan JanelaAlertaIcone = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan JanelaSerie = TimeSpan.FromHours(1);
    private const int LimiteConsultaAvisos = ContratoPainel.MaximoAvisosRecentes * 2;

    private readonly IRelogio _relogio;
    private readonly Func<SnapshotSistema?> _obterSnapshot;
    private readonly IRepositorioHistorico _historico;
    private readonly IAnaliticoHistorico _analitico;
    private readonly GerenciadorPerfisEnergia _perfis;
    private readonly IFonteAgendamentosPainel _agendamentos;
    private readonly IFonteAplicativosPainel _aplicativos;
    private readonly Func<EstadoModosEnergia> _obterModos;
    private readonly IControleTela _controleTela;
    private readonly IControleEnergia _controleEnergia;
    private readonly GerenciadorAcoesEnergia _acoesEnergia;
    private readonly Func<string> _nomeDispositivo;
    private readonly Action<string>? _registrarLog;
    private readonly object _travaCacheRelatorio = new();
    private (DateTimeOffset ObtidoEmUtc, DateOnly Dia, ResumoEnergiaHoje Resumo)? _cacheRelatorioHoje;
    private readonly object _travaCacheSeries = new();
    private (DateTimeOffset ObtidoEmUtc, IReadOnlyDictionary<MetricaHistorico, SerieHistorico> Series)? _cacheSeriesUltimaHora;
    private readonly object _travaCacheAplicativos = new();
    private long _versaoCacheAplicativos;
    private (DateTimeOffset ObtidoEmUtc, SnapshotAplicativosEAgentesPainel Leitura)? _cacheAplicativosEAgentes;

    public MontadorPainelServico(
        IRelogio relogio,
        Func<SnapshotSistema?> obterSnapshot,
        IRepositorioHistorico historico,
        IAnaliticoHistorico analitico,
        GerenciadorPerfisEnergia perfis,
        IFonteAgendamentosPainel agendamentos,
        IFonteAplicativosPainel aplicativos,
        Func<EstadoModosEnergia> obterModos,
        IControleTela controleTela,
        IControleEnergia controleEnergia,
        GerenciadorAcoesEnergia acoesEnergia,
        Func<string>? nomeDispositivo = null,
        Action<string>? registrarLog = null,
        ISinalPainel? sinalPainel = null)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _obterSnapshot = obterSnapshot ?? throw new ArgumentNullException(nameof(obterSnapshot));
        _historico = historico ?? throw new ArgumentNullException(nameof(historico));
        _analitico = analitico ?? throw new ArgumentNullException(nameof(analitico));
        _perfis = perfis ?? throw new ArgumentNullException(nameof(perfis));
        _agendamentos = agendamentos ?? throw new ArgumentNullException(nameof(agendamentos));
        _aplicativos = aplicativos ?? throw new ArgumentNullException(nameof(aplicativos));
        _obterModos = obterModos ?? throw new ArgumentNullException(nameof(obterModos));
        _controleTela = controleTela ?? throw new ArgumentNullException(nameof(controleTela));
        _controleEnergia = controleEnergia ?? throw new ArgumentNullException(nameof(controleEnergia));
        _acoesEnergia = acoesEnergia ?? throw new ArgumentNullException(nameof(acoesEnergia));
        _nomeDispositivo = nomeDispositivo ?? (() => Environment.MachineName);
        _registrarLog = registrarLog;
        if (sinalPainel is not null)
        {
            sinalPainel.Sinalizado += _ => InvalidarCacheAplicativos();
        }
    }

    /// <summary>Orçamento total da fotografia (CP8 item 6). Quem não responde nesse prazo sai como Indisponível.</summary>
    public static readonly TimeSpan OrcamentoTotalMontagem = TimeSpan.FromSeconds(2);

    /// <summary>O relatório do dia (consumo e custo) é reaproveitado por este prazo (CP8 item 6).</summary>
    public static readonly TimeSpan TempoCacheRelatorioHoje = TimeSpan.FromSeconds(60);

    /// <summary>As séries da última hora são reaproveitadas por este prazo, alinhado à amostragem de 60 s.</summary>
    public static readonly TimeSpan TempoCacheSeriesUltimaHora = TimeSpan.FromSeconds(60);

    /// <summary>Snapshot de processos e agentes é reaproveitado por este prazo curto; ações ou sinais invalidam imediatamente.</summary>
    public static readonly TimeSpan TempoCacheAplicativosEAgentes = TimeSpan.FromSeconds(20);

    public void InvalidarCacheAplicativos()
    {
        lock (_travaCacheAplicativos)
        {
            _versaoCacheAplicativos++;
            _cacheAplicativosEAgentes = null;
        }
    }

    public async Task<PainelServicoIpc> MontarAsync(CancellationToken cancellationToken = default)
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        using var orcamento = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        orcamento.CancelAfter(OrcamentoTotalMontagem);
        var ct = orcamento.Token;

        var snapshot = Tentar("telemetria", _obterSnapshot);
        var modos = Tentar("modos de energia", _obterModos);
        var perfilAtivoId = Tentar("perfil ativo", () => _perfis.PerfilAtivoId) ?? "equilibrado";
        var perfilAtivoNome = Tentar("nome do perfil", () => _perfis.ObterPerfil(perfilAtivoId)?.Nome) ?? perfilAtivoId;
        var modoAutonomo = (modos?.ModoAutonomoAtivo ?? false)
            || TentarBool("precedência", () => _perfis.ModoPrecedencia == ModoPrecedenciaPerfil.InteligenteAtivo);

        // Todas as fontes correm em paralelo sob o mesmo orçamento: nenhuma atrasa a resposta do IPC além dele.
        var tarefaTela = TentarAsync("tela", t => _controleTela.ConsultarEstadoTelaAsync(t), ct);
        var tarefaEnergia = TentarAsync("energia", t => _controleEnergia.ConsultarEstadoEnergiaAsync(t), ct);
        var tarefaEventos = TentarAsync(
            "eventos do histórico",
            t => _historico.ObterEventosRecentesPorCategoriaAsync("aviso", agora.Subtract(JanelaAvisosRecentes), agora, LimiteConsultaAvisos, t),
            ct);
        var estadoAplicativos = Tentar("aplicativos", () => _aplicativos.ObterEstadoAtual());
        var tarefaRelatorio = ObterResumoEnergiaHojeAsync(agora, ct);
        var tarefaAplicativosEAgentes = ObterAplicativosEAgentesAsync(agora, ct);
        var tarefaSeries = ObterSeriesUltimaHoraAsync(agora, ct);

        var estadoTela = await AguardarOrcamentoAsync(tarefaTela, ct, cancellationToken);
        var estadoEnergia = await AguardarOrcamentoAsync(tarefaEnergia, ct, cancellationToken);
        bool? hibernacaoDisponivel;
        if (estadoEnergia is not null)
        {
            hibernacaoDisponivel = estadoEnergia.HibernacaoDisponivel;
        }
        else if (!ct.IsCancellationRequested)
        {
            var tarefaHibernacao = TentarBoolAsync("hibernação", t => _controleEnergia.ConsultarDisponibilidadeHibernacaoAsync(t), ct);
            hibernacaoDisponivel = await AguardarOrcamentoAsync(tarefaHibernacao, ct, cancellationToken);
        }
        else
        {
            hibernacaoDisponivel = null;
        }

        var eventos = await AguardarOrcamentoAsync(tarefaEventos, ct, cancellationToken);
        var resumoEnergiaHoje = await AguardarOrcamentoAsync(tarefaRelatorio, ct, cancellationToken);
        var leituraAplicativosEAgentes = await AguardarOrcamentoAsync(tarefaAplicativosEAgentes, ct, cancellationToken);
        var agentes = leituraAplicativosEAgentes?.Agentes;
        var aplicativos = MontarAplicativos(estadoAplicativos, leituraAplicativosEAgentes?.Processos);

        var seriesPorMetrica = await AguardarOrcamentoAsync(tarefaSeries, ct, cancellationToken);
        var series = new List<SeriePainel>(MetricasSerie.Length);
        foreach (var metrica in MetricasSerie)
        {
            SerieHistorico? serie = null;
            seriesPorMetrica?.TryGetValue(metrica, out serie);
            series.Add(MontarSeriePainel(metrica, agora, serie));
        }

        var avisosRecentes = MontarAvisosRecentes(eventos);
        var alerta = avisosRecentes.Any(a => a.Severidade != SeveridadeAviso.Informativo
            && agora - a.OcorridoEmUtc <= JanelaAlertaIcone);

        var estadoIcone = alerta
            ? EstadoIconeBandeja.Alerta
            : modoAutonomo ? EstadoIconeBandeja.ModoAutonomo : EstadoIconeBandeja.Conectado;

        var contagem = Tentar("contagem de energia", () => _acoesEnergia.ObterContagemPendente());

        return new PainelServicoIpc(
            Versao: ContratoPainel.Versao,
            GeradoEmUtc: agora,
            NomeDispositivo: Tentar("nome do dispositivo", _nomeDispositivo) ?? "Notebook",
            EstadoIcone: estadoIcone,
            ResumoEstadoPtBr: MontarResumo(snapshot, perfilAtivoNome, modoAutonomo, alerta),
            PerfilAtivoPtBr: perfilAtivoNome,
            ModoAutonomoAtivo: modoAutonomo,
            TelaApagada: estadoTela?.TelaApagada ?? false,
            EstadoTampaPtBr: MontarEstadoTampa(estadoEnergia),
            Indicadores: MontarIndicadores(snapshot, resumoEnergiaHoje, hibernacaoDisponivel, estadoTela?.TelaApagada),
            SeriesUltimaHora: series,
            Perfis: MontarPerfis(perfilAtivoId),
            Agendamentos: MontarAgendamentos(),
            AvisosRecentes: avisosRecentes,
            Aplicativos: aplicativos,
            Agentes: MontarAgentes(agentes),
            ContagemEmAndamento: MontarContagem(contagem));
    }

    /// <summary>Espera a tarefa até o orçamento. Esgotado, devolve nulo e a tarefa segue em segundo plano sem travar a montagem.</summary>
    private static async Task<T?> AguardarOrcamentoAsync<T>(Task<T> tarefa, CancellationToken orcamento, CancellationToken cancelamentoExterno)
    {
        try
        {
            return await tarefa.WaitAsync(orcamento).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (orcamento.IsCancellationRequested && !cancelamentoExterno.IsCancellationRequested)
        {
            // Falha tardia da tarefa abandonada é observada aqui, sem virar exceção não tratada.
            _ = tarefa.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return default;
        }
    }

    private async Task<ResumoEnergiaHoje?> ObterResumoEnergiaHojeAsync(DateTimeOffset agora, CancellationToken cancellationToken)
    {
        var dia = DateOnly.FromDateTime(agora.ToLocalTime().DateTime);
        lock (_travaCacheRelatorio)
        {
            if (_cacheRelatorioHoje is { } cache
                && cache.Dia == dia
                && agora - cache.ObtidoEmUtc < TempoCacheRelatorioHoje)
            {
                return cache.Resumo;
            }
        }

        var resumo = await TentarAsync(
            "resumo de energia de hoje",
            ct => _analitico.ObterResumoEnergiaHojeAsync(ct),
            cancellationToken);

        if (resumo is not null)
        {
            lock (_travaCacheRelatorio)
            {
                _cacheRelatorioHoje = (agora, dia, resumo);
            }
        }

        return resumo;
    }

    private async Task<IReadOnlyDictionary<MetricaHistorico, SerieHistorico>?> ObterSeriesUltimaHoraAsync(
        DateTimeOffset agora,
        CancellationToken cancellationToken)
    {
        lock (_travaCacheSeries)
        {
            if (_cacheSeriesUltimaHora is { } cache
                && agora >= cache.ObtidoEmUtc
                && agora - cache.ObtidoEmUtc < TempoCacheSeriesUltimaHora)
            {
                return cache.Series;
            }
        }

        var series = await TentarAsync(
            "séries da última hora",
            t => _historico.ObterSeriesAsync(MetricasSerie, agora.Subtract(JanelaSerie), agora, t),
            cancellationToken);

        if (series is not null)
        {
            lock (_travaCacheSeries)
            {
                _cacheSeriesUltimaHora = (agora, series);
            }
        }

        return series;
    }

    private async Task<SnapshotAplicativosEAgentesPainel?> ObterAplicativosEAgentesAsync(
        DateTimeOffset agora,
        CancellationToken cancellationToken)
    {
        long versaoInicial;
        lock (_travaCacheAplicativos)
        {
            if (_cacheAplicativosEAgentes is { } cache
                && agora >= cache.ObtidoEmUtc
                && agora - cache.ObtidoEmUtc < TempoCacheAplicativosEAgentes)
            {
                return cache.Leitura;
            }

            versaoInicial = _versaoCacheAplicativos;
        }

        var leitura = await TentarAsync(
            "aplicativos e agentes",
            t => _aplicativos.ConsultarProgramasEAgentesAsync(t),
            cancellationToken);

        if (leitura is not null)
        {
            lock (_travaCacheAplicativos)
            {
                if (_versaoCacheAplicativos == versaoInicial)
                {
                    _cacheAplicativosEAgentes = (agora, leitura);
                }
            }
        }

        return leitura;
    }

    private static readonly MetricaHistorico[] MetricasSerie =
    [
        MetricaHistorico.CpuPercentual,
        MetricaHistorico.RamPercentual,
        MetricaHistorico.TemperaturaMaximaCelsius,
        MetricaHistorico.PotenciaWatts
    ];

    private static SeriePainel MontarSeriePainel(MetricaHistorico metrica, DateTimeOffset agora, SerieHistorico? serie)
    {
        var porMinuto = new Dictionary<long, double?>();
        foreach (var ponto in serie?.Pontos ?? Array.Empty<PontoSerie>())
        {
            if (ponto.Origem == OrigemValor.Indisponivel)
            {
                continue;
            }

            porMinuto[ChaveMinuto(ponto.InstanteUtc)] = ponto.Valor;
        }

        var minutoAtual = new DateTimeOffset(agora.Year, agora.Month, agora.Day, agora.Hour, agora.Minute, 0, TimeSpan.Zero);
        var pontos = new List<PontoSeriePainel>(ContratoPainel.MaximoPontosSerie);
        for (var i = ContratoPainel.MaximoPontosSerie - 1; i >= 0; i--)
        {
            var instante = minutoAtual.AddMinutes(-i);
            pontos.Add(new PontoSeriePainel(
                instante,
                porMinuto.TryGetValue(ChaveMinuto(instante), out var valor) ? valor : null));
        }

        var nomePadrao = metrica switch
        {
            MetricaHistorico.CpuPercentual => "CPU",
            MetricaHistorico.RamPercentual => "RAM",
            MetricaHistorico.TemperaturaMaximaCelsius => "Temperatura da CPU",
            _ => "Potência"
        };
        var unidadePadrao = metrica switch
        {
            MetricaHistorico.TemperaturaMaximaCelsius => "°C",
            MetricaHistorico.PotenciaWatts => "W",
            _ => "%"
        };

        return new SeriePainel(
            metrica,
            string.IsNullOrWhiteSpace(serie?.NomePtBr) ? nomePadrao : serie.NomePtBr,
            serie is null || string.IsNullOrWhiteSpace(serie.Unidade) ? unidadePadrao : serie.Unidade,
            pontos);
    }

    private static long ChaveMinuto(DateTimeOffset instante)
        => instante.ToUniversalTime().Ticks / TimeSpan.TicksPerMinute;

    private static IReadOnlyList<AvisoRecentePainel> MontarAvisosRecentes(IReadOnlyList<EventoHistorico>? eventos)
    {
        var resultado = new List<AvisoRecentePainel>();
        if (eventos is null)
        {
            return resultado;
        }

        foreach (var evento in eventos.Where(e => e.Categoria == "aviso").OrderByDescending(e => e.InstanteUtc))
        {
            if (!CatalogoAvisos.TentarObterTipo(evento.Chave, out var tipo))
            {
                continue;
            }

            resultado.Add(new AvisoRecentePainel(
                evento.InstanteUtc.ToUniversalTime(),
                (int)tipo,
                CatalogoAvisos.NomePtBr(tipo),
                CatalogoAvisos.SeveridadePadrao(tipo),
                evento.DescricaoPtBr));

            if (resultado.Count == ContratoPainel.MaximoAvisosRecentes)
            {
                break;
            }
        }

        return resultado;
    }

    private static string MontarResumo(SnapshotSistema? snapshot, string perfilNome, bool modoAutonomo, bool alerta)
    {
        if (snapshot is null)
        {
            return "Aguardando a primeira leitura de telemetria.";
        }

        var partes = new List<string> { $"Perfil {perfilNome}" };
        if (modoAutonomo)
        {
            partes.Add("modo autônomo ativo");
        }

        if (alerta)
        {
            partes.Add("aviso recente de atenção");
        }

        return string.Join(", ", partes) + ".";
    }

    private static string MontarEstadoTampa(EstadoEnergiaSistema? estado)
        => estado?.EstadoTampa switch
        {
            EstadoTampa.Aberta => "Tampa aberta",
            EstadoTampa.Fechada => "Tampa fechada",
            _ => "Tampa não informada"
        };

    private static IReadOnlyList<IndicadorPainel> MontarIndicadores(
        SnapshotSistema? snapshot,
        ResumoEnergiaHoje? resumoEnergiaHoje,
        bool? hibernacaoDisponivel,
        bool? telaApagada)
    {
        var desempenho = snapshot?.Desempenho;
        var bateria = snapshot?.Bateria;
        var termico = snapshot?.Termico;
        var motivoSnapshot = snapshot is null ? "Coleta de telemetria ainda não concluída." : null;

        var capacidadeOriginal = bateria?.CapacidadeOriginalMwh;
        var capacidadeAtual = bateria?.CapacidadeAtualMwh;
        var saude = capacidadeOriginal is { Disponivel: true, Valor: > 0 } && capacidadeAtual is { Disponivel: true }
            ? new ValorTelemetria<double>(true, capacidadeAtual.Valor / capacidadeOriginal.Valor * 100d, OrigemLeituraSensor.Medido, "%")
            : null;

        var discoLivre = desempenho?.UsoDiscoPercentual is { Disponivel: true } usoDisco
            ? new ValorTelemetria<double>(true, 100d - usoDisco.Valor, usoDisco.Origem, "%")
            : null;

        return
        [
            Telemetria(ContratoPainel.ChaveCpu, "CPU", "%", desempenho?.UsoCpuPercentual, motivoSnapshot, v => v),
            Telemetria(ContratoPainel.ChaveCpuTemperatura, "Temperatura da CPU", "°C", termico?.TemperaturaCpuCelsius, motivoSnapshot, v => v),
            Indisponivel(ContratoPainel.ChaveCpuFrequencia, "Frequência da CPU", "GHz", "Frequência da CPU não é coletada nesta versão."),
            Telemetria(ContratoPainel.ChaveRam, "RAM", "%", desempenho?.UsoRamPercentual, motivoSnapshot, v => v),
            Telemetria(ContratoPainel.ChaveRamUsadaGb, "RAM usada", "GB", desempenho?.RamUsadaGb, motivoSnapshot, v => v),
            Telemetria(ContratoPainel.ChaveRamTotalGb, "RAM total", "GB", desempenho?.RamTotalGb, motivoSnapshot, v => v),
            Telemetria(ContratoPainel.ChaveGpu, "GPU", "%", desempenho?.UsoGpuPercentual, motivoSnapshot, v => v),
            Telemetria(ContratoPainel.ChaveGpuTemperatura, "Temperatura da GPU", "°C", termico?.TemperaturaGpuCelsius, motivoSnapshot, v => v),
            Telemetria(ContratoPainel.ChaveBateria, "Bateria", "%", bateria?.NivelPercentual, motivoSnapshot, v => v),
            Telemetria(ContratoPainel.ChaveBateriaSaude, "Saúde da bateria", "%", saude, motivoSnapshot, v => v),
            Telemetria(ContratoPainel.ChaveBateriaCiclos, "Ciclos da bateria", "", bateria?.Ciclos, motivoSnapshot, v => v),
            Telemetria(ContratoPainel.ChaveAutonomia, "Autonomia", "min", bateria?.TempoRestante, motivoSnapshot, t => t.TotalMinutes),
            Telemetria(ContratoPainel.ChavePotencia, "Potência", "W", bateria?.ConsumoSistemaWatts, motivoSnapshot, v => v),
            Telemetria(ContratoPainel.ChaveSsdLivre, "SSD livre", "%", discoLivre, motivoSnapshot, v => v),
            Telemetria(ContratoPainel.ChaveSsdLivreGb, "SSD livre", "GB", desempenho?.DiscoLivreGb, motivoSnapshot, v => v),
            Analitico(ContratoPainel.ChaveConsumoHojeKwh, "Consumo de hoje", "kWh", resumoEnergiaHoje?.ConsumoKwh),
            Analitico(ContratoPainel.ChaveCustoHoje, "Custo de hoje", "R$", resumoEnergiaHoje?.CustoReais),
            Hibernacao(hibernacaoDisponivel),
            EstadoTela(telaApagada)
        ];
    }

    private static IndicadorPainel Telemetria<T>(
        string chave,
        string nome,
        string unidade,
        ValorTelemetria<T>? valor,
        string? motivoAusencia,
        Func<T, double> converter)
    {
        if (valor is null || !valor.Disponivel || valor.Origem == OrigemLeituraSensor.Indisponivel)
        {
            return Indisponivel(chave, nome, unidade, motivoAusencia ?? valor?.MotivoIndisponibilidade ?? "Sem leitura disponível.");
        }

        return new IndicadorPainel(
            chave,
            nome,
            converter(valor.Valor),
            unidade,
            valor.Origem == OrigemLeituraSensor.Estimado ? OrigemValor.Estimado : OrigemValor.Medido,
            null);
    }

    private static IndicadorPainel Hibernacao(bool? disponivel)
        => disponivel switch
        {
            true => new(ChavesIndicadoresPainelEnergia.HibernacaoDisponivel, "Hibernação", 1, "bool", OrigemValor.Medido, "Aceita pelo Windows (powercfg /a)."),
            false => new(ChavesIndicadoresPainelEnergia.HibernacaoDisponivel, "Hibernação", null, "bool", OrigemValor.Indisponivel, "Indisponível no Windows (powercfg /a). Não substituída por desligamento."),
            null => Indisponivel(ChavesIndicadoresPainelEnergia.HibernacaoDisponivel, "Hibernação", "bool", "Consulta de hibernação indisponível.")
        };

    private static IndicadorPainel EstadoTela(bool? telaApagada)
        => telaApagada is null
            ? Indisponivel(ChavesIndicadoresPainelEnergia.TelaEstado, "Tela", "tela", "Estado da tela não lido nesta fotografia.")
            : new IndicadorPainel(
                ChavesIndicadoresPainelEnergia.TelaEstado,
                "Tela",
                telaApagada.Value ? 1 : 0,
                "tela",
                OrigemValor.Medido,
                null);

    private static IndicadorPainel Indisponivel(string chave, string nome, string unidade, string motivo)
        => new(chave, nome, null, unidade, OrigemValor.Indisponivel, motivo);

    private static IndicadorPainel Analitico(string chave, string nome, string unidade, IndicadorHistorico? indicador)
    {
        if (indicador is null || indicador.Origem == OrigemValor.Indisponivel || indicador.Valor is null)
        {
            return Indisponivel(chave, nome, unidade, indicador?.ObservacaoPtBr ?? "Histórico de consumo indisponível.");
        }

        return new IndicadorPainel(chave, nome, indicador.Valor, indicador.Unidade, indicador.Origem, indicador.ObservacaoPtBr);
    }

    private IReadOnlyList<PerfilPainel> MontarPerfis(string perfilAtivoId)
    {
        var perfis = Tentar("perfis", () => _perfis.ListarPerfis()) ?? Array.Empty<PerfilEnergia>();
        return perfis
            .Select(p => new PerfilPainel(
                p.Id,
                p.Nome,
                p.EhPadraoSistema ? "Perfil base do sistema" : "Perfil personalizado",
                string.Equals(p.Id, perfilAtivoId, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
    }

    private IReadOnlyList<AgendamentoPainel> MontarAgendamentos()
    {
        var ativos = Tentar("agendamentos", () => _agendamentos.ListarAtivos()) ?? Array.Empty<AgendamentoProtegido>();
        return ativos
            .Select(a => new AgendamentoPainel(
                a.IdCurto,
                Tentar("descrição do agendamento", () => _agendamentos.DescreverCurto(a)) ?? a.IdCurto,
                a.ExecutarEmUtc,
                GerenciadorAgendamentosProtegidos.NomeEstado(a.Estado),
                Cancelavel: true))
            .ToArray();
    }

    /// <summary>
    /// Aplicativos com o estado real do gerenciador (CP8 item 3): processos em execução e configuração local.
    /// Abrir só vale para app configurado e fechado; fechar só para app em execução. Sem leitura, estado desconhecido
    /// e nenhuma ação. Fechar continua passando pela regra de segurança N5 (tarefa ativa mantém aberto).
    /// </summary>
    private static IReadOnlyList<AplicativoPainel> MontarAplicativos(
        EstadoCatalogoAplicativos? estado,
        SnapshotProcessosSessao? processos)
    {
        return CatalogoAplicativosAutorizados.Todos
            .Select(definicao =>
            {
                var config = estado?.Aplicativos.FirstOrDefault(c => c.Aplicativo == definicao.Id);
                var (estadoPtBr, podeAbrir, podeFechar) = AvaliarAplicativo(definicao, config, processos);
                return new AplicativoPainel(
                    definicao.Slug,
                    definicao.NomeExibicao,
                    estadoPtBr,
                    config?.Favorito ?? false,
                    PodeAbrir: podeAbrir,
                    PodeFechar: podeFechar);
            })
            .ToArray();
    }

    private static (string EstadoPtBr, bool PodeAbrir, bool PodeFechar) AvaliarAplicativo(
        DefinicaoAplicativoAutorizado definicao,
        ConfiguracaoAplicativoAutorizado? config,
        SnapshotProcessosSessao? processos)
    {
        if (processos is null || (processos.AplicativosNaoVerificaveis?.Contains(definicao.Id) ?? false))
        {
            return ("Estado desconhecido", false, false);
        }

        if (processos.EmExecucao.Any(p => p.Aplicativo == definicao.Id))
        {
            return ("Em execução", false, true);
        }

        if (string.IsNullOrWhiteSpace(config?.CaminhoExecutavelLocal))
        {
            return ("Não configurado", false, false);
        }

        return ("Fechado", true, false);
    }

    private static IReadOnlyList<AgentePainel> MontarAgentes(IReadOnlyList<DiagnosticoAgente>? agentes)
    {
        return (agentes ?? Array.Empty<DiagnosticoAgente>())
            .Select(d => new AgentePainel(
                d.Aplicativo.ToString(),
                CatalogoAplicativosAutorizados.ObterNomeExibicao(d.Aplicativo),
                d.EmExecucao ? "Em execução" : "Parado",
                CotaPtBr: null))
            .ToArray();
    }

    private static ContagemEnergiaPainel? MontarContagem(ContagemEnergiaPendente? contagem)
    {
        if (contagem is null || contagem.Cancelado || contagem.Executado)
        {
            return null;
        }

        var nomeAcao = contagem.Acao switch
        {
            TipoAcaoEnergiaCritica.Desligar => "Desligamento",
            TipoAcaoEnergiaCritica.Suspender => "Suspensão",
            TipoAcaoEnergiaCritica.Hibernar => "Hibernação",
            _ => "Reinício"
        };

        return new ContagemEnergiaPainel(nomeAcao, contagem.ExecutaEmUtc);
    }

    private T? Tentar<T>(string nome, Func<T> fonte) where T : class?
    {
        try
        {
            return fonte();
        }
        catch (Exception ex)
        {
            _registrarLog?.Invoke($"Painel: fonte '{nome}' indisponível ({ex.GetType().Name}).");
            return null;
        }
    }

    private bool TentarBool(string nome, Func<bool> fonte)
    {
        try
        {
            return fonte();
        }
        catch (Exception ex)
        {
            _registrarLog?.Invoke($"Painel: fonte '{nome}' indisponível ({ex.GetType().Name}).");
            return false;
        }
    }

    private async Task<bool?> TentarBoolAsync(string nome, Func<CancellationToken, Task<bool>> fonte, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TempoLimiteFonte);
        try
        {
            return await fonte(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _registrarLog?.Invoke($"Painel: fonte '{nome}' indisponível ({ex.GetType().Name}).");
            return null;
        }
    }

    private async Task<T?> TentarAsync<T>(string nome, Func<CancellationToken, Task<T>> fonte, CancellationToken cancellationToken)
        where T : class?
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TempoLimiteFonte);
        try
        {
            return await fonte(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _registrarLog?.Invoke($"Painel: fonte '{nome}' indisponível ({ex.GetType().Name}).");
            return null;
        }
    }
}
