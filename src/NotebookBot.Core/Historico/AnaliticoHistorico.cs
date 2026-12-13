using NotebookBot.Core.Telemetria;

namespace NotebookBot.Core.Historico;

/// <summary>
/// Relatórios Hoje, Ontem, Últimos 7 dias e Mês atual (N7.5, D8 1–21). Cada indicador vem com origem
/// (Medido, Estimado ou Indisponivel). Sem dado, o indicador é Indisponivel com observação, nunca zero.
/// </summary>
public sealed class AnaliticoHistorico : IAnaliticoHistorico
{
    private const string SemDadoNoPeriodo = "Sem dado no período";
    private const string SnapshotAusente = "Snapshot de telemetria ainda não disponível";

    private static readonly MetricaHistorico[] MetricasDoRelatorio =
    [
        MetricaHistorico.CpuPercentual,
        MetricaHistorico.GpuPercentual,
        MetricaHistorico.RamPercentual,
        MetricaHistorico.TemperaturaMaximaCelsius,
        MetricaHistorico.BateriaPercentual,
        MetricaHistorico.PotenciaWatts
    ];

    private readonly IRepositorioHistorico _repositorio;
    private readonly IRelogio _relogio;
    private readonly Func<TimeZoneInfo> _fusoLocal;
    private readonly Func<SnapshotSistema?> _obterSnapshot;
    private readonly OpcoesHistorico _opcoes;

    public AnaliticoHistorico(
        IRepositorioHistorico repositorio,
        IRelogio relogio,
        Func<TimeZoneInfo> fusoLocal,
        Func<SnapshotSistema?> obterSnapshot,
        OpcoesHistorico? opcoes = null)
    {
        _repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _fusoLocal = fusoLocal ?? throw new ArgumentNullException(nameof(fusoLocal));
        _obterSnapshot = obterSnapshot ?? throw new ArgumentNullException(nameof(obterSnapshot));
        _opcoes = opcoes ?? OpcoesHistorico.Padrao;
    }

    public async Task<RelatorioPeriodo> GerarRelatorioAsync(PeriodoRelatorio periodo, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(periodo))
        {
            throw new ArgumentOutOfRangeException(nameof(periodo));
        }

        var agora = _relogio.AgoraUtc;
        var fuso = _fusoLocal();
        var (inicio, fim) = Janela(periodo, agora, fuso);

        var series = new Dictionary<MetricaHistorico, SerieHistorico>();
        foreach (var metrica in Enum.GetValues<MetricaHistorico>())
        {
            series[metrica] = await _repositorio.ObterSerieAsync(metrica, inicio, fim, cancellationToken).ConfigureAwait(false);
        }

        var eventos = await _repositorio.ObterEventosAsync(inicio, fim, cancellationToken).ConfigureAwait(false);
        var snapshot = _obterSnapshot();
        var energia = IntegrarKwh(series[MetricaHistorico.PotenciaWatts]);

        var indicadores = new List<IndicadorHistorico>();
        AdicionarIndicadoresDeEnergia(indicadores, series, energia, snapshot);
        AdicionarIndicadoresDeBateria(indicadores, snapshot);
        AdicionarIndicadoresDeHistorico(indicadores, series, eventos);

        if (periodo == PeriodoRelatorio.Hoje)
        {
            var hoje = CatalogoHistorico.DiaLocal(agora, fuso);
            var inicioOntem = Inicio(hoje.AddDays(-1), fuso);
            var inicioHoje = Inicio(hoje, fuso);
            var potenciaOntem = await _repositorio.ObterSerieAsync(MetricaHistorico.PotenciaWatts, inicioOntem, inicioHoje, cancellationToken).ConfigureAwait(false);
            var energiaOntem = IntegrarKwh(potenciaOntem);
            indicadores.Add(Indicador("consumo_kwh_ontem", "Consumo da bateria de ontem", energiaOntem.Kwh, "kWh", energiaOntem.Origem));
            var variacao = energia.Kwh is not null && energiaOntem.Kwh is > 0
                ? ((energia.Kwh.Value - energiaOntem.Kwh.Value) / energiaOntem.Kwh.Value) * 100d
                : (double?)null;
            indicadores.Add(Indicador("variacao_kwh_vs_ontem", "Variação do consumo em relação a ontem", variacao, "%", OrigemValor.Estimado,
                "Sem consumo de ontem para comparar"));
        }
        else if (periodo == PeriodoRelatorio.Ultimos7Dias)
        {
            var media = energia.Kwh is null ? (double?)null : energia.Kwh.Value / 7d;
            indicadores.Add(Indicador("media_diaria_kwh_7dias", "Média diária de consumo (7 dias)", media, "kWh", OrigemValor.Estimado));
        }

        return new RelatorioPeriodo(
            periodo,
            inicio,
            fim,
            TituloPtBr(periodo),
            indicadores,
            [.. MetricasDoRelatorio.Select(m => series[m])],
            eventos);
    }

    // ------------------------------------------------------------------ energia (1–7)

    private void AdicionarIndicadoresDeEnergia(
        List<IndicadorHistorico> indicadores,
        IReadOnlyDictionary<MetricaHistorico, SerieHistorico> series,
        (double? Kwh, OrigemValor Origem) energia,
        SnapshotSistema? snapshot)
    {
        var potencia = series[MetricaHistorico.PotenciaWatts];
        var ultimo = potencia.Pontos.LastOrDefault(p => p.Valor is not null);
        var sensorSemTaxa = "Sem taxa de descarga da bateria no período; consumo na tomada é Indisponível";

        indicadores.Add(Indicador("potencia_instantanea", "Watts instantâneos", ultimo?.Valor, "W",
            ultimo?.Origem ?? OrigemValor.Indisponivel, sensorSemTaxa));

        var estatisticasPotencia = Estatisticas(potencia);
        indicadores.Add(Indicador("potencia_media_horaria", "Média de watts no período", estatisticasPotencia.Media, "W",
            estatisticasPotencia.Origem, sensorSemTaxa));

        indicadores.Add(Indicador("consumo_kwh", "Consumo da bateria no período", energia.Kwh, "kWh", energia.Origem,
            sensorSemTaxa));

        var custo = energia.Kwh is null ? (double?)null : energia.Kwh.Value * (double)_opcoes.TarifaKwhReais;
        indicadores.Add(Indicador("custo_reais", "Custo estimado", custo, "R$", OrigemValor.Estimado,
            $"Tarifa de R$ {_opcoes.TarifaKwhReais:0.00}/kWh (Estimado)"));

        indicadores.Add(new IndicadorHistorico("comparacao_perfis", "Comparação entre perfis", null, "", OrigemValor.Indisponivel,
            "O histórico ainda não grava o perfil ativo em cada amostra"));
        indicadores.Add(new IndicadorHistorico("apps_mais_usam_recursos", "Aplicativos que mais usam recursos", null, "", OrigemValor.Indisponivel,
            "O ranking por aplicativo depende dos eventos de aplicativo, ainda não gravados"));

        indicadores.Add(snapshot is null
            ? SemSnapshot("autonomia_horas", "Autonomia estimada", "h")
            : snapshot.Bateria.CapacidadeRestanteMwh.Disponivel && estatisticasPotencia.Media is > 0
                ? Indicador("autonomia_horas", "Autonomia estimada",
                    snapshot.Bateria.CapacidadeRestanteMwh.Valor / (1000d * estatisticasPotencia.Media.Value), "h", OrigemValor.Estimado)
                : Indicador("autonomia_horas", "Autonomia estimada", null, "h", OrigemValor.Indisponivel,
                    estatisticasPotencia.Media is null ? sensorSemTaxa : "Capacidade restante indisponível no snapshot"));
    }

    // ------------------------------------------------------------------ bateria (8–14)

    private static void AdicionarIndicadoresDeBateria(List<IndicadorHistorico> indicadores, SnapshotSistema? snapshot)
    {
        if (snapshot is null)
        {
            indicadores.Add(SemSnapshot("capacidade_original_mwh", "Capacidade original", "mWh"));
            indicadores.Add(SemSnapshot("capacidade_atual_mwh", "Capacidade atual", "mWh"));
            indicadores.Add(SemSnapshot("desgaste_percentual", "Desgaste", "%"));
            indicadores.Add(SemSnapshot("ciclos", "Ciclos de carga", ""));
            indicadores.Add(SemSnapshot("taxa_carga_descarga_w", "Velocidade de carga e descarga (atual)", "W"));
            indicadores.Add(SemSnapshot("tempo_ate_carga_min", "Tempo até completar a carga", "min"));
            indicadores.Add(SemSnapshot("protecao_bateria_samsung", "Proteção de bateria Samsung (1 = ativa)", ""));
        }
        else
        {
            var bateria = snapshot.Bateria;
            indicadores.Add(DeSnapshot("capacidade_original_mwh", "Capacidade original", bateria.CapacidadeOriginalMwh, "mWh", v => v));
            indicadores.Add(DeSnapshot("capacidade_atual_mwh", "Capacidade atual", bateria.CapacidadeAtualMwh, "mWh", v => v));
            indicadores.Add(DeSnapshot("desgaste_percentual", "Desgaste", bateria.DesgastePercentual, "%", v => v));
            indicadores.Add(DeSnapshot("ciclos", "Ciclos de carga", bateria.Ciclos, "", v => v));
            indicadores.Add(DeSnapshot("taxa_carga_descarga_w", "Velocidade de carga e descarga (atual)", bateria.TaxaCargaDescargaWatts, "W", v => v));
            indicadores.Add(DeSnapshot("tempo_ate_carga_min", "Tempo até completar a carga", bateria.TempoRestante, "min", t => t.TotalMinutes));
            indicadores.Add(DeSnapshot("protecao_bateria_samsung", "Proteção de bateria Samsung (1 = ativa)",
                snapshot.Samsung.ProtecaoBateriaAtiva, "", b => b ? 1d : 0d));
        }

        indicadores.Add(new IndicadorHistorico("degradacao_historico", "Histórico de degradação", null, "%", OrigemValor.Indisponivel,
            "O desgaste ainda não é guardado por dia; use o desgaste atual"));
    }

    // ------------------------------------------------------------------ histórico e funcionamento (15–21)

    private void AdicionarIndicadoresDeHistorico(
        List<IndicadorHistorico> indicadores,
        IReadOnlyDictionary<MetricaHistorico, SerieHistorico> series,
        IReadOnlyList<EventoHistorico> eventos)
    {
        AdicionarMediaEMaximo(indicadores, "cpu", "CPU", series[MetricaHistorico.CpuPercentual], "%");
        AdicionarMediaEMaximo(indicadores, "gpu", "GPU", series[MetricaHistorico.GpuPercentual], "%");
        AdicionarMediaEMaximo(indicadores, "ram", "RAM", series[MetricaHistorico.RamPercentual], "%");
        AdicionarMediaEMaximo(indicadores, "ssd", "SSD (uso)", series[MetricaHistorico.SsdUsoPercentual], "%");

        var temperatura = Estatisticas(series[MetricaHistorico.TemperaturaMaximaCelsius]);
        indicadores.Add(Indicador("temperatura_minima", "Temperatura mínima", temperatura.Min, "°C", temperatura.Origem, SemDadoNoPeriodo));
        indicadores.Add(Indicador("temperatura_media", "Temperatura média", temperatura.Media, "°C", temperatura.Origem, SemDadoNoPeriodo));
        indicadores.Add(Indicador("temperatura_maxima", "Temperatura máxima", temperatura.Max, "°C", temperatura.Origem, SemDadoNoPeriodo));

        var intervaloHoras = _opcoes.IntervaloAmostragem.TotalHours;
        var ciclos = series[MetricaHistorico.CpuPercentual].Pontos.Count;
        var observacaoTempo = $"Estimado: {_opcoes.IntervaloAmostragem.TotalSeconds:0} s por amostra";
        indicadores.Add(Indicador("tempo_ligado_horas", "Tempo ligado", ciclos == 0 ? null : ciclos * intervaloHoras, "h",
            OrigemValor.Estimado, "Sem registros de funcionamento no período"));

        var tomada = TempoEmEstado(series[MetricaHistorico.NaTomada], 1d, intervaloHoras);
        var bateria = TempoEmEstado(series[MetricaHistorico.NaTomada], 0d, intervaloHoras);
        indicadores.Add(Indicador("tempo_na_tomada_horas", "Tempo na tomada", tomada.Horas, "h", tomada.Origem, observacaoTempo));
        indicadores.Add(Indicador("tempo_na_bateria_horas", "Tempo na bateria", bateria.Horas, "h", bateria.Origem, observacaoTempo));

        indicadores.Add(new IndicadorHistorico("tempo_tela_ligada_horas", "Tempo com tela ligada", null, "h", OrigemValor.Indisponivel,
            "O amostrador ainda não grava o estado da tela"));
        indicadores.Add(new IndicadorHistorico("tempo_por_aplicativo", "Tempo por aplicativo monitorado", null, "h", OrigemValor.Indisponivel,
            "Tempo por aplicativo depende dos eventos de aplicativo, ainda não gravados"));

        var origemContagem = ciclos == 0 ? OrigemValor.Indisponivel : OrigemValor.Medido;
        var motivoContagem = "Sem registros de funcionamento no período";
        indicadores.Add(Indicador("reinicializacoes", "Reinicializações", ciclos == 0 ? null : ContarAviso(eventos, TipoAviso.Reiniciando), "",
            origemContagem, motivoContagem));
        indicadores.Add(Indicador("desligamentos", "Desligamentos", ciclos == 0 ? null : ContarAviso(eventos, TipoAviso.Desligando), "",
            origemContagem, motivoContagem));
        indicadores.Add(Indicador("falhas", "Desligamentos inesperados ou travamentos",
            ciclos == 0 ? null : ContarAviso(eventos, TipoAviso.DesligamentoInesperadoOuTravamento), "",
            origemContagem, motivoContagem));
    }

    private void AdicionarMediaEMaximo(List<IndicadorHistorico> indicadores, string chave, string nome, SerieHistorico serie, string unidade)
    {
        var estatisticas = Estatisticas(serie);
        indicadores.Add(Indicador($"{chave}_media", $"{nome} média", estatisticas.Media, unidade, estatisticas.Origem, SemDadoNoPeriodo));
        indicadores.Add(Indicador($"{chave}_maximo", $"{nome} máximo", estatisticas.Max, unidade, estatisticas.Origem, SemDadoNoPeriodo));
    }

    // ------------------------------------------------------------------ cálculos

    /// <summary>Integra os watts amostrados em kWh. Estimado: é uma soma de amostras, não medição contínua.</summary>
    private (double? Kwh, OrigemValor Origem) IntegrarKwh(SerieHistorico potencia)
    {
        var pontos = potencia.Pontos;
        var wh = 0d;
        var usados = 0;
        for (var i = 0; i < pontos.Count; i++)
        {
            var ponto = pontos[i];
            if (ponto.Valor is null)
            {
                continue;
            }

            var proximo = i + 1 < pontos.Count ? pontos[i + 1].InstanteUtc : ponto.InstanteUtc + _opcoes.IntervaloAmostragem;
            var duracao = proximo - ponto.InstanteUtc;
            if (duracao <= TimeSpan.Zero || duracao > _opcoes.IntervaloMaximoIntegracao)
            {
                continue;
            }

            wh += ponto.Valor.Value * duracao.TotalHours;
            usados++;
        }

        return usados == 0 ? (null, OrigemValor.Indisponivel) : (wh / 1000d, OrigemValor.Estimado);
    }

    private static (double? Horas, OrigemValor Origem) TempoEmEstado(SerieHistorico serie, double estado, double intervaloHoras)
    {
        var pontos = serie.Pontos.Where(p => p.Valor is not null && p.Valor.Value == estado).ToArray();
        if (pontos.Length == 0)
        {
            return (null, OrigemValor.Indisponivel);
        }

        return (pontos.Length * intervaloHoras, pontos.Select(p => p.Origem).Aggregate(CatalogoHistorico.Pior));
    }

    private static int ContarAviso(IReadOnlyList<EventoHistorico> eventos, TipoAviso tipo)
        => eventos.Count(e => e.Categoria == CatalogoHistorico.CategoriaEventoAviso
            && string.Equals(e.Chave, tipo.ToString(), StringComparison.Ordinal));

    private static (double? Min, double? Media, double? Max, OrigemValor Origem) Estatisticas(SerieHistorico serie)
    {
        var validos = serie.Pontos.Where(p => p.Valor is not null).ToArray();
        if (validos.Length == 0)
        {
            return (null, null, null, OrigemValor.Indisponivel);
        }

        var valores = validos.Select(p => p.Valor!.Value).ToArray();
        return (valores.Min(), valores.Average(), valores.Max(), validos.Select(p => p.Origem).Aggregate(CatalogoHistorico.Pior));
    }

    private static (DateTimeOffset Inicio, DateTimeOffset Fim) Janela(PeriodoRelatorio periodo, DateTimeOffset agora, TimeZoneInfo fuso)
    {
        var hoje = CatalogoHistorico.DiaLocal(agora, fuso);
        return periodo switch
        {
            PeriodoRelatorio.Hoje => (Inicio(hoje, fuso), agora),
            PeriodoRelatorio.Ontem => (Inicio(hoje.AddDays(-1), fuso), Inicio(hoje, fuso)),
            PeriodoRelatorio.Ultimos7Dias => (Inicio(hoje.AddDays(-6), fuso), agora),
            PeriodoRelatorio.MesAtual => (Inicio(new DateOnly(hoje.Year, hoje.Month, 1), fuso), agora),
            _ => throw new ArgumentOutOfRangeException(nameof(periodo))
        };
    }

    private static DateTimeOffset Inicio(DateOnly dia, TimeZoneInfo fuso) => CatalogoHistorico.InicioDoDiaUtc(dia, fuso);

    private static string TituloPtBr(PeriodoRelatorio periodo) => periodo switch
    {
        PeriodoRelatorio.Hoje => "Relatório de hoje",
        PeriodoRelatorio.Ontem => "Relatório de ontem",
        PeriodoRelatorio.Ultimos7Dias => "Relatório dos últimos 7 dias",
        _ => "Relatório do mês atual"
    };

    // ------------------------------------------------------------------ fábricas de indicador

    private static IndicadorHistorico Indicador(string chave, string nome, double? valor, string unidade, OrigemValor origem, string? observacao = null)
        => valor is null
            ? new IndicadorHistorico(chave, nome, null, unidade, OrigemValor.Indisponivel, observacao ?? SemDadoNoPeriodo)
            : new IndicadorHistorico(chave, nome, valor, unidade, origem, observacao);

    private static IndicadorHistorico SemSnapshot(string chave, string nome, string unidade)
        => new(chave, nome, null, unidade, OrigemValor.Indisponivel, SnapshotAusente);

    private static IndicadorHistorico DeSnapshot<T>(string chave, string nome, ValorTelemetria<T> valor, string unidade, Func<T, double> converter)
    {
        if (valor.Disponivel && valor.Origem != OrigemLeituraSensor.Indisponivel)
        {
            return new IndicadorHistorico(chave, nome, converter(valor.Valor), unidade, CatalogoHistorico.DeOrigemSensor(valor.Origem), null);
        }

        return new IndicadorHistorico(chave, nome, null, unidade, OrigemValor.Indisponivel, valor.MotivoIndisponibilidade ?? "Sem leitura no momento");
    }
}
