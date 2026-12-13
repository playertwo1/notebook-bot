using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Core.Historico;

/// <summary>
/// Avalia snapshots e processos autorizados e dispara os avisos de D4 com as janelas de duração da N7.1 (item 4):
/// temperatura 2 min, CPU e RAM 5 min, app 10 min, consumo anormal 10 min (média de 7 dias do histórico).
/// Transições (carregador, bateria, rede, Wi-Fi) vêm de <see cref="DetectorTransicoesTelemetria"/>. Cada condição
/// dispara uma vez por episódio e só se rearma depois de ficar normal por 2 min (anti-spam, N7.1 item 5).
/// </summary>
public sealed class MotorAvisosTelemetria
{
    public static readonly TimeSpan JanelaTemperatura = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan JanelaCpuRam = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan JanelaConsumoApp = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan JanelaConsumoAnormal = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan JanelaBaseline = TimeSpan.FromDays(7);
    public static readonly TimeSpan ValidadeBaseline = TimeSpan.FromHours(1);

    public const double FatorConsumoAnormal = 2.0;
    public const double LimiarSaudePercentual = 80.0;
    public const double QuedaSaudePontos = 2.0;
    public const double LimiteSsdLivreGb = 20.0;
    public const double LimiteCpuAppPercentual = 50.0;
    public const double LimiteRamAppMb = 4096.0;
    public const int MinimoAmostrasBaseline = 10;

    private readonly IRelogio _relogio;
    private readonly ICentralAvisos _central;
    private readonly IRepositorioHistorico _historico;
    private readonly RepositorioEstadoAvisos _repositorio;
    private readonly LimiaresAlertaTelemetria _limiares;
    private readonly DetectorTransicoesTelemetria _detector;
    private readonly Func<TimeZoneInfo> _fuso;
    private readonly object _trava = new();
    private readonly Dictionary<string, ControleCondicao> _condicoes = new(StringComparer.Ordinal);
    private readonly List<(DateTimeOffset Instante, double Watts)> _descarga = [];
    private readonly HashSet<string> _chavesApps = new(StringComparer.Ordinal);
    private DateTimeOffset? _inicioQuedaInternet;
    private double? _baselineWatts;
    private DateTimeOffset? _baselineCalculadaEm;

    public MotorAvisosTelemetria(
        IRelogio relogio,
        ICentralAvisos central,
        IRepositorioHistorico historico,
        RepositorioEstadoAvisos repositorio,
        LimiaresAlertaTelemetria? limiares = null,
        Func<TimeZoneInfo>? fusoHorario = null)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _central = central ?? throw new ArgumentNullException(nameof(central));
        _historico = historico ?? throw new ArgumentNullException(nameof(historico));
        _repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        _limiares = limiares ?? LimiaresAlertaTelemetria.Padrao;
        _detector = new DetectorTransicoesTelemetria(_limiares);
        _fuso = fusoHorario ?? (() => TimeZoneInfo.Local);
    }

    public async Task AvaliarSnapshotAsync(SnapshotSistema atual, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(atual);
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        var baseline = await ObterBaselineSeNecessarioAsync(atual, agora, cancellationToken).ConfigureAwait(false);

        List<Disparo> disparos = [];
        lock (_trava)
        {
            foreach (var evento in _detector.Avaliar(atual))
            {
                MapearEvento(evento, atual, agora, disparos);
            }

            AvaliarTemperatura(atual, agora, disparos);
            AvaliarCpuRam(atual, agora, disparos);
            AvaliarSsd(atual, agora, disparos);
            AvaliarSaudeBateria(atual, agora, disparos);
            AvaliarConsumoAnormal(atual, agora, baseline, disparos);
        }

        foreach (var disparo in disparos)
        {
            await EmitirAsync(disparo, agora, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Consumo por aplicativo autorizado (D4 item 17): CPU > 50% por 10 min ou RAM > 4 GB.</summary>
    public async Task AvaliarAplicativosAsync(IReadOnlyList<ProcessoAutorizadoEmExecucao> processos, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(processos);
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        List<Disparo> disparos = [];

        lock (_trava)
        {
            var grupos = processos
                .GroupBy(p => p.Aplicativo)
                .ToDictionary(
                    g => g.Key,
                    g => (
                        Cpu: g.Where(p => p.CpuPercentual.HasValue).Select(p => p.CpuPercentual!.Value).DefaultIfEmpty(double.NaN).Max(),
                        Ram: g.Where(p => p.RamMb.HasValue).Select(p => p.RamMb!.Value).DefaultIfEmpty(double.NaN).Sum()));

            var chavesAtuais = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (app, medidas) in grupos)
            {
                var nome = app.ToString();
                var chaveCpu = $"app-cpu:{nome}";
                var chaveRam = $"app-ram:{nome}";
                chavesAtuais.Add(chaveCpu);
                chavesAtuais.Add(chaveRam);
                _chavesApps.Add(chaveCpu);
                _chavesApps.Add(chaveRam);

                var cpuAtiva = double.IsNaN(medidas.Cpu) ? (bool?)null : medidas.Cpu > LimiteCpuAppPercentual;
                if (ControleDe(chaveCpu).Atualizar(cpuAtiva, agora, JanelaConsumoApp, CatalogoAvisos.RearmeCondicao))
                {
                    disparos.Add(new Disparo(
                        TipoAviso.ConsumoExcessivoApp,
                        $"cpu:{nome}",
                        $"Aplicativo '{nome}' acima de {LimiteCpuAppPercentual:0}% de CPU por pelo menos {CatalogoAvisos.DuracaoPtBr(JanelaConsumoApp)}: {medidas.Cpu.ToString("0.0", PtBr)}% [Medido].",
                        SeveridadeAviso.Atencao));
                }

                var ramAtiva = double.IsNaN(medidas.Ram) ? (bool?)null : medidas.Ram > LimiteRamAppMb;
                if (ControleDe(chaveRam).Atualizar(ramAtiva, agora, TimeSpan.Zero, CatalogoAvisos.RearmeCondicao))
                {
                    disparos.Add(new Disparo(
                        TipoAviso.ConsumoExcessivoApp,
                        $"ram:{nome}",
                        $"Aplicativo '{nome}' acima de 4 GB de RAM: {(medidas.Ram / 1024.0).ToString("0.0", PtBr)} GB [Medido].",
                        SeveridadeAviso.Atencao));
                }
            }

            foreach (var chave in _chavesApps.Where(k => !chavesAtuais.Contains(k)).ToArray())
            {
                ControleDe(chave).Atualizar(false, agora, TimeSpan.Zero, CatalogoAvisos.RearmeCondicao);
            }
        }

        foreach (var disparo in disparos)
        {
            await EmitirAsync(disparo, agora, cancellationToken).ConfigureAwait(false);
        }
    }

    private static readonly System.Globalization.CultureInfo PtBr = System.Globalization.CultureInfo.GetCultureInfo("pt-BR");

    private void MapearEvento(EventoTransicaoTelemetria evento, SnapshotSistema atual, DateTimeOffset agora, List<Disparo> disparos)
    {
        var origem = CatalogoAvisos.Origem(evento.OrigemLeitura);
        var nivel = atual.Bateria.NivelPercentual.Disponivel ? atual.Bateria.NivelPercentual.Valor.ToString("0", PtBr) : "?";
        switch (evento.Tipo)
        {
            case TipoEventoTelemetria.CarregadorConectado:
                disparos.Add(new Disparo(TipoAviso.Carregador, "carregador:conectado", "Carregador conectado à tomada.", SeveridadeAviso.Informativo));
                break;

            case TipoEventoTelemetria.CarregadorDesconectado:
                disparos.Add(new Disparo(TipoAviso.Carregador, "carregador:desconectado", $"Carregador desconectado: operando na bateria com {nivel}%.", SeveridadeAviso.Informativo));
                break;

            case TipoEventoTelemetria.BateriaLimite20Atingido:
                disparos.Add(new Disparo(TipoAviso.BateriaBaixa, "bateria", $"Bateria baixa: {nivel}% (limite de 20%) [{origem}].", SeveridadeAviso.Atencao));
                break;

            case TipoEventoTelemetria.BateriaLimite10Atingido:
                disparos.Add(new Disparo(TipoAviso.BateriaCritica, "bateria", $"Bateria crítica: {nivel}% (limite de 10%). Conecte o carregador agora [{origem}].", SeveridadeAviso.Critico));
                break;

            case TipoEventoTelemetria.BateriaLimiteConfiguradoAtingido:
                var limite = atual.Samsung.LimiteCargaConfiguradoPercentual.Disponivel
                    ? atual.Samsung.LimiteCargaConfiguradoPercentual.Valor
                    : _limiares.LimiteBateriaConfiguradoPadraoPercentual;
                disparos.Add(new Disparo(TipoAviso.CargaNoLimite, "carga-limite", $"Carga chegou ao limite configurado de {limite}% [{origem}].", SeveridadeAviso.Atencao));
                break;

            case TipoEventoTelemetria.InternetCaiu:
                _inicioQuedaInternet = evento.OcorridoEmUtc;
                break;

            case TipoEventoTelemetria.InternetRetornou:
                var duracao = _inicioQuedaInternet is { } inicio
                    ? $"ficou indisponível por {CatalogoAvisos.DuracaoPtBr(evento.OcorridoEmUtc - inicio)}"
                    : "ficou indisponível por um tempo não medido (queda anterior a este serviço)";
                _inicioQuedaInternet = null;
                disparos.Add(new Disparo(
                    TipoAviso.InternetQuedaRetorno,
                    "internet",
                    $"A internet {duracao} e voltou em {CatalogoAvisos.HorarioLocalPtBr(evento.OcorridoEmUtc, _fuso())}. Aviso emitido no retorno [{origem}].",
                    SeveridadeAviso.Atencao));
                break;

            case TipoEventoTelemetria.WifiTrocado:
                disparos.Add(new Disparo(TipoAviso.TrocaWifi, "wifi", "Rede Wi-Fi alterada. O nome da rede não é exibido por privacidade.", SeveridadeAviso.Informativo));
                break;

            // Recursos críticos (temperatura, CPU, RAM, SSD) usam janelas de duração e são avaliados à parte.
            default:
                break;
        }
    }

    private void AvaliarTemperatura(SnapshotSistema atual, DateTimeOffset agora, List<Disparo> disparos)
    {
        var maior = MaiorTemperaturaDisponivel(atual.Termico);
        var ativa = maior is null ? (bool?)null : maior.Value.Temperatura >= _limiares.TemperaturaCriticaCelsius;
        if (ControleDe("temperatura").Atualizar(ativa, agora, JanelaTemperatura, CatalogoAvisos.RearmeCondicao) && maior is { } m)
        {
            disparos.Add(new Disparo(
                TipoAviso.TemperaturaAlta,
                "temperatura",
                $"Temperatura alta: {m.Temperatura.ToString("0.0", PtBr)} °C ({m.Rotulo}) por pelo menos {CatalogoAvisos.DuracaoPtBr(JanelaTemperatura)} [{CatalogoAvisos.Origem(m.Origem)}].",
                SeveridadeAviso.Critico));
        }
    }

    private void AvaliarCpuRam(SnapshotSistema atual, DateTimeOffset agora, List<Disparo> disparos)
    {
        var cpu = atual.Desempenho.UsoCpuPercentual;
        if (ControleDe("cpu").Atualizar(cpu.Disponivel ? cpu.Valor >= _limiares.CpuCriticaPercentual : null, agora, JanelaCpuRam, CatalogoAvisos.RearmeCondicao)
            && cpu.Disponivel)
        {
            disparos.Add(new Disparo(
                TipoAviso.CpuAltaProlongada,
                "cpu",
                $"CPU acima de {_limiares.CpuCriticaPercentual:0}% por pelo menos {CatalogoAvisos.DuracaoPtBr(JanelaCpuRam)}: {cpu.Valor.ToString("0.0", PtBr)}% [{CatalogoAvisos.Origem(cpu.Origem)}].",
                SeveridadeAviso.Atencao));
        }

        var ram = atual.Desempenho.UsoRamPercentual;
        if (ControleDe("ram").Atualizar(ram.Disponivel ? ram.Valor >= _limiares.RamCriticaPercentual : null, agora, JanelaCpuRam, CatalogoAvisos.RearmeCondicao)
            && ram.Disponivel)
        {
            disparos.Add(new Disparo(
                TipoAviso.RamAlta,
                "ram",
                $"RAM acima de {_limiares.RamCriticaPercentual:0}% por pelo menos {CatalogoAvisos.DuracaoPtBr(JanelaCpuRam)}: {ram.Valor.ToString("0.0", PtBr)}% [{CatalogoAvisos.Origem(ram.Origem)}].",
                SeveridadeAviso.Atencao));
        }
    }

    private void AvaliarSsd(SnapshotSistema atual, DateTimeOffset agora, List<Disparo> disparos)
    {
        var uso = atual.Desempenho.UsoDiscoPercentual;
        var livre = atual.Desempenho.DiscoLivreGb;
        bool? ativa = null;
        if (uso.Disponivel || livre.Disponivel)
        {
            ativa = (uso.Disponivel && uso.Valor >= _limiares.UsoSsdCriticoPercentual)
                    || (livre.Disponivel && livre.Valor < LimiteSsdLivreGb);
        }

        if (ControleDe("ssd").Atualizar(ativa, agora, TimeSpan.Zero, CatalogoAvisos.RearmeCondicao) && ativa == true)
        {
            var origem = livre.Disponivel ? livre.Origem : uso.Origem;
            var textoLivre = livre.Disponivel ? $"{livre.Valor.ToString("0.0", PtBr)} GB livres" : "espaço livre indisponível";
            var textoUso = uso.Disponivel ? $", {uso.Valor.ToString("0.0", PtBr)}% usado" : string.Empty;
            disparos.Add(new Disparo(
                TipoAviso.PoucoEspacoSsd,
                "ssd",
                $"Pouco espaço no SSD: {textoLivre}{textoUso} (limite: menos de 10% livre ou menos de {LimiteSsdLivreGb:0} GB) [{CatalogoAvisos.Origem(origem)}].",
                SeveridadeAviso.Atencao));
        }
    }

    private void AvaliarSaudeBateria(SnapshotSistema atual, DateTimeOffset agora, List<Disparo> disparos)
    {
        var bateria = atual.Bateria;
        double? saude = null;
        var origem = OrigemLeituraSensor.Indisponivel;
        if (bateria.CapacidadeAtualMwh.Disponivel && bateria.CapacidadeOriginalMwh.Disponivel && bateria.CapacidadeOriginalMwh.Valor > 0)
        {
            saude = bateria.CapacidadeAtualMwh.Valor / bateria.CapacidadeOriginalMwh.Valor * 100.0;
            origem = PiorOrigem(bateria.CapacidadeAtualMwh.Origem, bateria.CapacidadeOriginalMwh.Origem);
        }
        else if (bateria.DesgastePercentual.Disponivel)
        {
            saude = 100.0 - bateria.DesgastePercentual.Valor;
            origem = bateria.DesgastePercentual.Origem;
        }

        if (saude is null)
        {
            ControleDe("saude").Atualizar(null, agora, TimeSpan.Zero, CatalogoAvisos.RearmeCondicao);
            return;
        }

        var hoje = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(agora, _fuso()).DateTime);
        var estado = _repositorio.Carregar();
        var anterior = estado.SaudeBateria.FirstOrDefault(s => s.Dia == hoje);
        if (anterior is null || Math.Abs(anterior.Percentual - saude.Value) > 0.05)
        {
            _repositorio.Atualizar(e => e with
            {
                SaudeBateria = e.SaudeBateria
                    .Where(s => s.Dia != hoje && hoje.DayNumber - s.Dia.DayNumber <= 60)
                    .Append(new SaudeBateriaDia(hoje, saude.Value, origem))
                    .OrderBy(s => s.Dia)
                    .ToArray()
            });
            estado = _repositorio.Carregar();
        }

        var janela = estado.SaudeBateria
            .Where(s => hoje.DayNumber - s.Dia.DayNumber <= 30 && s.Dia < hoje)
            .OrderBy(s => s.Dia)
            .FirstOrDefault();
        var queda = janela is null ? 0.0 : janela.Percentual - saude.Value;

        var ativa = saude.Value < LimiarSaudePercentual || queda >= QuedaSaudePontos;
        if (ControleDe("saude").Atualizar(ativa, agora, TimeSpan.Zero, CatalogoAvisos.RearmeCondicao) && ativa)
        {
            var motivo = saude.Value < LimiarSaudePercentual
                ? $"abaixo de {LimiarSaudePercentual:0}%"
                : $"queda de {queda.ToString("0.0", PtBr)} pontos em 30 dias";
            disparos.Add(new Disparo(
                TipoAviso.DegradacaoSaude,
                "saude",
                $"Saúde da bateria em {saude.Value.ToString("0.0", PtBr)}% ({motivo}) [{CatalogoAvisos.Origem(origem)}].",
                SeveridadeAviso.Atencao));
        }
    }

    private void AvaliarConsumoAnormal(SnapshotSistema atual, DateTimeOffset agora, double? baseline, List<Disparo> disparos)
    {
        var carregador = atual.Bateria.CarregadorConectado;
        if (!carregador.Disponivel)
        {
            ControleDe("consumo").Atualizar(null, agora, TimeSpan.Zero, CatalogoAvisos.RearmeCondicao);
            return;
        }

        if (carregador.Valor)
        {
            _descarga.Clear();
            ControleDe("consumo").Atualizar(false, agora, TimeSpan.Zero, CatalogoAvisos.RearmeCondicao);
            return;
        }

        var taxa = atual.Bateria.TaxaCargaDescargaWatts;
        if (taxa.Disponivel && taxa.Origem == OrigemLeituraSensor.Medido && taxa.Valor > 0)
        {
            _descarga.Add((agora, taxa.Valor));
        }

        _descarga.RemoveAll(a => agora - a.Instante > JanelaConsumoAnormal);

        bool? ativa = null;
        string? detalhe = null;
        var cobriuJanela = _descarga.Count > 0 && agora - _descarga.Min(a => a.Instante) >= JanelaConsumoAnormal;
        if (cobriuJanela && baseline is { } b && b > 0)
        {
            var media = _descarga.Average(a => a.Watts);
            ativa = media >= FatorConsumoAnormal * b;
            detalhe = $"média de {media.ToString("0.0", PtBr)} W nos últimos {CatalogoAvisos.DuracaoPtBr(JanelaConsumoAnormal)} contra {b.ToString("0.0", PtBr)} W nos últimos 7 dias";
        }

        if (ControleDe("consumo").Atualizar(ativa, agora, TimeSpan.Zero, CatalogoAvisos.RearmeCondicao) && ativa == true)
        {
            disparos.Add(new Disparo(
                TipoAviso.ConsumoAnormal,
                "consumo",
                $"Consumo anormal na bateria: {detalhe} [Estimado].",
                SeveridadeAviso.Atencao));
        }
    }

    private async Task<double?> ObterBaselineSeNecessarioAsync(SnapshotSistema atual, DateTimeOffset agora, CancellationToken cancellationToken)
    {
        if (!atual.Bateria.CarregadorConectado.Disponivel || atual.Bateria.CarregadorConectado.Valor)
        {
            return _baselineWatts;
        }

        if (_baselineCalculadaEm is { } calculada && agora - calculada < ValidadeBaseline)
        {
            return _baselineWatts;
        }

        try
        {
            var serie = await _historico.ObterSerieAsync(
                MetricaHistorico.PotenciaWatts, agora - JanelaBaseline, agora, cancellationToken).ConfigureAwait(false);
            var valores = serie.Pontos
                .Where(p => p.Valor is > 0 && p.Origem != OrigemValor.Indisponivel)
                .Select(p => p.Valor!.Value)
                .ToArray();
            _baselineWatts = valores.Length >= MinimoAmostrasBaseline ? valores.Average() : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _baselineWatts = null;
        }

        _baselineCalculadaEm = agora;
        return _baselineWatts;
    }

    private async Task EmitirAsync(Disparo disparo, DateTimeOffset agora, CancellationToken cancellationToken)
    {
        await _central.EmitirAsync(
            new AvisoSolicitado(disparo.Tipo, disparo.Chave, disparo.Texto, disparo.Severidade, agora),
            cancellationToken).ConfigureAwait(false);
    }

    private ControleCondicao ControleDe(string chave)
    {
        if (!_condicoes.TryGetValue(chave, out var controle))
        {
            controle = new ControleCondicao();
            _condicoes[chave] = controle;
        }

        return controle;
    }

    private static OrigemLeituraSensor PiorOrigem(OrigemLeituraSensor a, OrigemLeituraSensor b)
        => a == OrigemLeituraSensor.Estimado || b == OrigemLeituraSensor.Estimado
            ? OrigemLeituraSensor.Estimado
            : OrigemLeituraSensor.Medido;

    private static (double Temperatura, string Rotulo, OrigemLeituraSensor Origem)? MaiorTemperaturaDisponivel(TermicoSistema termico)
    {
        var candidatas = new List<(double Temperatura, string Rotulo, OrigemLeituraSensor Origem)>();
        if (termico.TemperaturaCpuCelsius.Disponivel)
        {
            candidatas.Add((termico.TemperaturaCpuCelsius.Valor, "CPU", termico.TemperaturaCpuCelsius.Origem));
        }

        if (termico.TemperaturaGpuCelsius.Disponivel)
        {
            candidatas.Add((termico.TemperaturaGpuCelsius.Valor, "GPU", termico.TemperaturaGpuCelsius.Origem));
        }

        if (termico.TemperaturaSsdCelsius.Disponivel)
        {
            candidatas.Add((termico.TemperaturaSsdCelsius.Valor, "SSD", termico.TemperaturaSsdCelsius.Origem));
        }

        if (termico.TemperaturaMaximaZonaAcpiCelsius.Disponivel)
        {
            candidatas.Add((termico.TemperaturaMaximaZonaAcpiCelsius.Valor, "Zona ACPI", termico.TemperaturaMaximaZonaAcpiCelsius.Origem));
        }

        return candidatas.Count == 0 ? null : candidatas.OrderByDescending(c => c.Temperatura).First();
    }

    private sealed record Disparo(TipoAviso Tipo, string Chave, string Texto, SeveridadeAviso Severidade);

    /// <summary>
    /// Condição com duração mínima e rearme. Dispara uma vez por episódio: depois de disparar, só rearma após
    /// <see cref="CatalogoAvisos.RearmeCondicao"/> contínuos de normalidade. <c>null</c> = sem leitura (mantém o estado).
    /// </summary>
    private sealed class ControleCondicao
    {
        private DateTimeOffset? _inicioAtiva;
        private DateTimeOffset? _inicioNormal;
        private bool _disparada;

        public bool Atualizar(bool? ativa, DateTimeOffset agora, TimeSpan duracaoMinima, TimeSpan rearme)
        {
            if (ativa is null)
            {
                return false;
            }

            if (ativa.Value)
            {
                _inicioNormal = null;
                _inicioAtiva ??= agora;
                if (!_disparada && agora - _inicioAtiva.Value >= duracaoMinima)
                {
                    _disparada = true;
                    return true;
                }

                return false;
            }

            _inicioAtiva = null;
            if (_disparada)
            {
                _inicioNormal ??= agora;
                if (agora - _inicioNormal.Value >= rearme)
                {
                    _disparada = false;
                    _inicioNormal = null;
                }
            }

            return false;
        }
    }
}
