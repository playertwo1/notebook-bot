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
    private const string SensorSemTaxa = "Sem taxa de descarga da bateria no período; consumo na tomada é Indisponível";

    private static readonly MetricaHistorico[] MetricasAtivas =
    [
        MetricaHistorico.CpuPercentual,
        MetricaHistorico.GpuPercentual,
        MetricaHistorico.RamPercentual,
        MetricaHistorico.SsdUsoPercentual,
        MetricaHistorico.TemperaturaMaximaCelsius,
        MetricaHistorico.BateriaPercentual,
        MetricaHistorico.PotenciaWatts,
        MetricaHistorico.NaTomada
    ];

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
    private readonly ProvedorOpcoesHistorico _provedor;

    /// <summary>Opções vigentes, lidas a cada relatório (a tarifa pode mudar pelo /tarifa).</summary>
    private OpcoesHistorico Opcoes => _provedor.Atual;

    public AnaliticoHistorico(
        IRepositorioHistorico repositorio,
        IRelogio relogio,
        Func<TimeZoneInfo> fusoLocal,
        Func<SnapshotSistema?> obterSnapshot,
        OpcoesHistorico? opcoes = null,
        ProvedorOpcoesHistorico? provedorOpcoes = null)
    {
        _repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _fusoLocal = fusoLocal ?? throw new ArgumentNullException(nameof(fusoLocal));
        _obterSnapshot = obterSnapshot ?? throw new ArgumentNullException(nameof(obterSnapshot));
        _provedor = provedorOpcoes ?? new ProvedorOpcoesHistorico(opcoes ?? OpcoesHistorico.Padrao);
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

        var series = await _repositorio.ObterSeriesAsync(MetricasAtivas, inicio, fim, cancellationToken).ConfigureAwait(false);

        var eventos = await _repositorio.ObterEventosAsync(inicio, fim, cancellationToken).ConfigureAwait(false);
        var snapshot = _obterSnapshot();
        var energia = IntegrarKwh(series[MetricaHistorico.PotenciaWatts]);

        var indicadores = new List<IndicadorHistorico>();
        AdicionarIndicadoresDeEnergia(indicadores, series, energia, snapshot);
        AdicionarIndicadoresDeBateria(indicadores, snapshot);
        AdicionarIndicadoresDeHistorico(indicadores, series, eventos);

        if (periodo == PeriodoRelatorio.Hoje)
        {
            // Comparação justa: hoje até agora contra ontem até o mesmo horário local (não contra o dia inteiro de ontem).
            var hoje = CatalogoHistorico.DiaLocal(agora, fuso);
            var inicioOntem = Inicio(hoje.AddDays(-1), fuso);
            var fimOntemMesmoHorario = InstanteMesmoHorarioOntem(agora, hoje, fuso);
            var potenciaOntem = await _repositorio.ObterSerieAsync(MetricaHistorico.PotenciaWatts, inicioOntem, fimOntemMesmoHorario, cancellationToken).ConfigureAwait(false);
            var energiaOntem = IntegrarKwh(potenciaOntem);
            indicadores.Add(Indicador("consumo_kwh_ontem_mesmo_horario", "Consumo da bateria de ontem até este mesmo horário", energiaOntem.Kwh, "kWh", energiaOntem.Origem,
                "Sem dado de ontem neste horário"));
            var variacao = energia.Kwh is not null && energiaOntem.Kwh is > 0
                ? ((energia.Kwh.Value - energiaOntem.Kwh.Value) / energiaOntem.Kwh.Value) * 100d
                : (double?)null;
            indicadores.Add(Indicador("variacao_kwh_vs_ontem_mesmo_horario",
                "Variação do consumo de hoje até agora em relação a ontem no mesmo horário", variacao, "%", OrigemValor.Estimado,
                "Sem consumo de ontem no mesmo horário para comparar"));
        }
        else if (periodo == PeriodoRelatorio.Ultimos7Dias)
        {
            // Média diária dos 7 dias completos anteriores a hoje (o dia de hoje, parcial, fica de fora).
            // Divide pelos dias que têm leitura de potência, para não subestimar quando há lacunas.
            var hoje = CatalogoHistorico.DiaLocal(agora, fuso);
            var serie7Dias = await _repositorio.ObterSerieAsync(
                MetricaHistorico.PotenciaWatts, Inicio(hoje.AddDays(-7), fuso), Inicio(hoje, fuso), cancellationToken).ConfigureAwait(false);
            var energia7Dias = IntegrarKwh(serie7Dias);
            var diasComDado = serie7Dias.Pontos
                .Where(p => p.Valor is not null)
                .Select(p => CatalogoHistorico.DiaLocal(p.InstanteUtc, fuso))
                .Distinct()
                .Count();
            var media = energia7Dias.Kwh is null || diasComDado == 0 ? (double?)null : energia7Dias.Kwh.Value / diasComDado;
            indicadores.Add(Indicador("media_diaria_kwh_7dias",
                "Média diária de consumo (7 dias completos anteriores, por dia com dado)", media, "kWh", OrigemValor.Estimado,
                "Sem dado nos 7 dias completos anteriores"));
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

    public async Task<SeriePeriodo> ObterSeriePeriodoAsync(
        PeriodoRelatorio periodo,
        MetricaHistorico metrica,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(periodo))
        {
            throw new ArgumentOutOfRangeException(nameof(periodo));
        }

        if (!Enum.IsDefined(metrica))
        {
            throw new ArgumentOutOfRangeException(nameof(metrica));
        }

        var agora = _relogio.AgoraUtc;
        var fuso = _fusoLocal();
        var (inicio, fim) = Janela(periodo, agora, fuso);
        var serie = await _repositorio.ObterSerieAsync(metrica, inicio, fim, cancellationToken).ConfigureAwait(false);
        return new SeriePeriodo(periodo, inicio, fim, TituloPtBr(periodo), serie);
    }

    public async Task<ResumoEnergiaHoje> ObterResumoEnergiaHojeAsync(CancellationToken cancellationToken = default)
    {
        var agora = _relogio.AgoraUtc;
        var fuso = _fusoLocal();
        var (inicio, fim) = Janela(PeriodoRelatorio.Hoje, agora, fuso);
        var potencia = await _repositorio.ObterSerieAsync(MetricaHistorico.PotenciaWatts, inicio, fim, cancellationToken).ConfigureAwait(false);
        var energia = IntegrarKwh(potencia);
        var (consumo, custo) = CriarIndicadoresConsumoECusto(energia);
        return new ResumoEnergiaHoje(inicio, fim, consumo, custo);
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

        indicadores.Add(Indicador("potencia_instantanea", "Watts instantâneos", ultimo?.Valor, "W",
            ultimo?.Origem ?? OrigemValor.Indisponivel, SensorSemTaxa));

        var estatisticasPotencia = Estatisticas(potencia);
        indicadores.Add(Indicador("potencia_media_horaria", "Média de watts no período", estatisticasPotencia.Media, "W",
            estatisticasPotencia.Origem, SensorSemTaxa));

        var (consumo, custo) = CriarIndicadoresConsumoECusto(energia);
        indicadores.Add(consumo);
        indicadores.Add(custo);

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
                    estatisticasPotencia.Media is null ? SensorSemTaxa : "Capacidade restante indisponível no snapshot"));
    }

    private (IndicadorHistorico ConsumoKwh, IndicadorHistorico CustoReais) CriarIndicadoresConsumoECusto((double? Kwh, OrigemValor Origem) energia)
    {
        var consumo = Indicador("consumo_kwh", "Consumo da bateria no período", energia.Kwh, "kWh", energia.Origem, SensorSemTaxa);
        var custoValor = energia.Kwh is null ? (double?)null : energia.Kwh.Value * (double)Opcoes.TarifaKwhReais;
        var custo = Indicador("custo_reais", "Custo estimado", custoValor, "R$", OrigemValor.Estimado,
            $"Tarifa de R$ {Opcoes.TarifaKwhReais:0.00}/kWh (Estimado)");
        return (consumo, custo);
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

        var intervaloHoras = Opcoes.IntervaloAmostragem.TotalHours;
        var ciclos = series[MetricaHistorico.CpuPercentual].Pontos.Count;
        var observacaoTempo = $"Estimado: {Opcoes.IntervaloAmostragem.TotalSeconds:0} s por amostra";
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

        // Sem nenhuma amostra no período a contagem é Indisponivel. Com amostras: reinícios e desligamentos pedidos pelo
        // próprio sistema são Medidos (0 é valor válido); desligamento inesperado ou travamento é inferido no retorno, então Estimado.
        var motivoContagem = "Sem registros de funcionamento no período";
        var origemPedida = ciclos == 0 ? OrigemValor.Indisponivel : OrigemValor.Medido;
        var origemInferida = ciclos == 0 ? OrigemValor.Indisponivel : OrigemValor.Estimado;
        indicadores.Add(Indicador("reinicializacoes", "Reinicializações", ciclos == 0 ? null : ContarAviso(eventos, TipoAviso.Reiniciando), "",
            origemPedida, motivoContagem));
        indicadores.Add(Indicador("desligamentos", "Desligamentos", ciclos == 0 ? null : ContarAviso(eventos, TipoAviso.Desligando), "",
            origemPedida, motivoContagem));
        indicadores.Add(Indicador("falhas", "Desligamentos inesperados ou travamentos",
            ciclos == 0 ? null : ContarAviso(eventos, TipoAviso.DesligamentoInesperadoOuTravamento), "",
            origemInferida, motivoContagem));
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

            var proximo = i + 1 < pontos.Count ? pontos[i + 1].InstanteUtc : ponto.InstanteUtc + Opcoes.IntervaloAmostragem;
            var duracao = proximo - ponto.InstanteUtc;
            if (duracao <= TimeSpan.Zero)
            {
                continue;
            }

            // Lacuna maior que o máximo de integração (ou última amostra antes de uma lacuna): a amostra cobre só o próprio intervalo.
            if (duracao > Opcoes.IntervaloMaximoIntegracao)
            {
                duracao = Opcoes.IntervaloAmostragem;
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
            && CatalogoAvisos.TentarObterTipo(e.Chave, out var tipoEvento)
            && tipoEvento == tipo);

    /// <summary>Instante de ontem com o mesmo horário local de <paramref name="agora"/>.</summary>
    private static DateTimeOffset InstanteMesmoHorarioOntem(DateTimeOffset agora, DateOnly hoje, TimeZoneInfo fuso)
    {
        var horaLocal = TimeZoneInfo.ConvertTime(agora, fuso).TimeOfDay;
        var ontemNoMesmoHorario = hoje.AddDays(-1).ToDateTime(TimeOnly.MinValue).Add(horaLocal);
        return CatalogoHistorico.InstanteLocalParaUtc(ontemNoMesmoHorario, fuso);
    }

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
