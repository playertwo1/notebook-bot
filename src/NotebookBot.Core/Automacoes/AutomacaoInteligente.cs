using NotebookBot.Core.Energia;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Core.Automacoes;

/// <summary>Entradas das regras do /inteligente (N6.5). Sensor indisponível = null (ou Indisponivel) e a regra que depende dele não casa.</summary>
public sealed record ContextoInteligente(
    DateTimeOffset AgoraLocal,
    bool? NaTomada,
    int? BateriaPercentual,
    double? CpuMedia5MinPercentual,
    bool? AgentesAtivos,
    EstadoTampa Tampa,
    int? SegundosOcioso);

/// <summary>
/// Avaliador puro das regras do /inteligente (decisões N6.1 item 12), em ordem, primeira que casar:
/// 1) na bateria e bateria ≤ 20% → economico; 2) agentes ativos e tampa fechada → modoia;
/// 3) na tomada e CPU média ≥ 70% por 5 min → desempenho; 4) entre 23:00 e 07:00 e ocioso ≥ 15 min → noturno;
/// 5) nenhum → equilibrado, mas SÓ com tomada e bateria conhecidas (sem isso devolve null: manter o perfil atual).
/// O fuso é injetado e lido a cada avaliação: a hora é sempre convertida para o fuso vigente.
/// </summary>
public sealed class AvaliadorRegrasInteligente
{
    public const int LimiteBateriaBaixaPercentual = 20;
    public const double LimiteCpuAltaPercentual = 70;
    public static readonly TimeSpan OciosidadeNoturna = TimeSpan.FromMinutes(15);
    public const int HoraInicioNoturno = 23;
    public const int HoraFimNoturno = 7;

    private readonly Func<TimeZoneInfo> _obterFuso;

    public AvaliadorRegrasInteligente(TimeZoneInfo? fuso = null)
        : this(fuso is null ? FusoLocalAtual.Obter : () => fuso)
    {
    }

    public AvaliadorRegrasInteligente(Func<TimeZoneInfo> obterFuso)
    {
        _obterFuso = obterFuso ?? throw new ArgumentNullException(nameof(obterFuso));
    }

    /// <summary>Perfil alvo, ou null quando nenhuma regra casa e os sensores não permitem afirmar "equilibrado".</summary>
    public string? Avaliar(ContextoInteligente contexto)
    {
        ArgumentNullException.ThrowIfNull(contexto);

        if (contexto.NaTomada == false && contexto.BateriaPercentual is <= LimiteBateriaBaixaPercentual)
        {
            return "economico";
        }

        if (contexto.AgentesAtivos == true && contexto.Tampa == EstadoTampa.Fechada)
        {
            return "modoia";
        }

        if (contexto.NaTomada == true && contexto.CpuMedia5MinPercentual is >= LimiteCpuAltaPercentual)
        {
            return "desempenho";
        }

        var hora = TimeZoneInfo.ConvertTime(contexto.AgoraLocal, _obterFuso()).Hour;
        var noite = hora >= HoraInicioNoturno || hora < HoraFimNoturno;
        if (noite && contexto.SegundosOcioso is { } ocioso && ocioso >= OciosidadeNoturna.TotalSeconds)
        {
            return "noturno";
        }

        return contexto.NaTomada is not null && contexto.BateriaPercentual is not null ? "equilibrado" : null;
    }
}

/// <summary>Fuso local lido a cada uso (o cache do .NET é limpo para refletir mudança de fuso/horário de verão).</summary>
public static class FusoLocalAtual
{
    public static TimeZoneInfo Obter()
    {
        TimeZoneInfo.ClearCachedData();
        return TimeZoneInfo.Local;
    }
}

/// <summary>Buffer em memória de amostras de CPU para a média de 5 min (nada é persistido).</summary>
public sealed class BufferCpuTelemetria
{
    public static readonly TimeSpan Janela = TimeSpan.FromMinutes(5);
    /// <summary>Cobertura mínima da janela para a média valer ("CPU ≥ 70% por 5 min" não pode ser inferida de 1 amostra).</summary>
    public static readonly TimeSpan CoberturaMinima = TimeSpan.FromMinutes(4.5);
    public const int MinimoAmostras = 3;

    private readonly object _trava = new();
    private readonly List<(DateTimeOffset Instante, double Cpu)> _amostras = [];

    public void Registrar(DateTimeOffset coletadoEmUtc, double cpuPercentual)
    {
        lock (_trava)
        {
            if (_amostras.Count > 0 && _amostras[^1].Instante >= coletadoEmUtc)
            {
                return; // amostra repetida (mesmo snapshot)
            }

            _amostras.Add((coletadoEmUtc, cpuPercentual));
            var corte = coletadoEmUtc - Janela - TimeSpan.FromMinutes(1);
            _amostras.RemoveAll(a => a.Instante < corte);
        }
    }

    /// <summary>Média das amostras dos últimos 5 min; null se a cobertura/quantidade for insuficiente.</summary>
    public double? Media(DateTimeOffset agoraUtc)
    {
        lock (_trava)
        {
            var inicio = agoraUtc - Janela;
            var dentro = _amostras.Where(a => a.Instante >= inicio && a.Instante <= agoraUtc).ToArray();
            if (dentro.Length < MinimoAmostras || dentro[^1].Instante - dentro[0].Instante < CoberturaMinima)
            {
                return null;
            }

            return dentro.Average(a => a.Cpu);
        }
    }
}

public enum ResultadoCicloInteligente
{
    NaoAtivo = 0,
    SemMudanca = 1,
    AguardandoPermanencia = 2,
    Aplicado = 3,
    FalhaAoAplicar = 4
}

public sealed record RelatorioCicloInteligente(
    ResultadoCicloInteligente Resultado,
    string? PerfilAlvo,
    string MensagemPtBr);

/// <summary>
/// Aplica o resultado das regras do /inteligente (N6.5): só age quando <see cref="GerenciadorPerfisEnergia"/> está com
/// /inteligente em precedência (seleção manual prevalece); respeita a permanência mínima de 10 min entre trocas.
/// </summary>
public sealed class ControladorInteligente
{
    public static readonly TimeSpan PermanenciaMinimaPadrao = TimeSpan.FromMinutes(10);
    /// <summary>Snapshots mais velhos que isto são ignorados (sensor tratado como indisponível).</summary>
    public static readonly TimeSpan IdadeMaximaSnapshot = TimeSpan.FromMinutes(3);

    private readonly GerenciadorPerfisEnergia _perfis;
    private readonly IRelogio _relogio;
    private readonly IAgregadorTelemetria? _agregador;
    private readonly IDetectorAtividade _detector;
    private readonly AvaliadorRegrasInteligente _avaliador;
    private readonly TimeSpan _permanencia;
    private readonly Func<TimeZoneInfo> _obterFuso;
    private readonly BufferCpuTelemetria _bufferCpu = new();
    private DateTimeOffset? _ultimaTentativaUtc;
    private bool _estavaAtivo;

    public ControladorInteligente(
        GerenciadorPerfisEnergia perfis,
        IRelogio relogio,
        IAgregadorTelemetria? agregador,
        IDetectorAtividade detector,
        AvaliadorRegrasInteligente? avaliador = null,
        TimeSpan? permanenciaMinima = null,
        TimeZoneInfo? fuso = null,
        Func<TimeZoneInfo>? obterFuso = null)
    {
        _perfis = perfis ?? throw new ArgumentNullException(nameof(perfis));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _agregador = agregador;
        _detector = detector ?? throw new ArgumentNullException(nameof(detector));
        _obterFuso = obterFuso ?? (fuso is null ? FusoLocalAtual.Obter : () => fuso);
        _avaliador = avaliador ?? new AvaliadorRegrasInteligente(_obterFuso);
        _permanencia = permanenciaMinima ?? PermanenciaMinimaPadrao;
    }

    public async Task<RelatorioCicloInteligente> ExecutarCicloAsync(CancellationToken cancellationToken = default)
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();

        // A média de CPU é alimentada sempre, para estar pronta quando o /inteligente for reativado.
        var snapshot = _agregador?.UltimoSnapshot;
        if (snapshot is not null && snapshot.Desempenho.UsoCpuPercentual is { Disponivel: true, Origem: not OrigemLeituraSensor.Indisponivel } cpu)
        {
            _bufferCpu.Registrar(snapshot.ColetadoEmUtc.ToUniversalTime(), cpu.Valor);
        }

        if (_perfis.ModoPrecedencia != ModoPrecedenciaPerfil.InteligenteAtivo)
        {
            _estavaAtivo = false;
            return new RelatorioCicloInteligente(
                ResultadoCicloInteligente.NaoAtivo,
                null,
                "Seleção manual prevalece: /inteligente não está em precedência.");
        }

        if (!_estavaAtivo)
        {
            _estavaAtivo = true;
            _ultimaTentativaUtc = null;
        }

        var relatorio = await ConsultarDetectorAsync(cancellationToken).ConfigureAwait(false);
        var contexto = ConstruirContexto(agora, snapshot, relatorio);
        var alvo = _avaliador.Avaliar(contexto);

        if (alvo is null)
        {
            return new RelatorioCicloInteligente(
                ResultadoCicloInteligente.SemMudanca,
                null,
                "Nenhuma regra casou e tomada/bateria não são conhecidas: perfil atual mantido.");
        }

        if (string.Equals(alvo, _perfis.PerfilAtivoId, StringComparison.OrdinalIgnoreCase))
        {
            return new RelatorioCicloInteligente(ResultadoCicloInteligente.SemMudanca, alvo, $"Perfil '{alvo}' já está ativo.");
        }

        if (_ultimaTentativaUtc is { } ultima && agora - ultima < _permanencia)
        {
            return new RelatorioCicloInteligente(
                ResultadoCicloInteligente.AguardandoPermanencia,
                alvo,
                $"Permanência mínima de {_permanencia.TotalMinutes:0} min: troca para '{alvo}' adiada.");
        }

        _ultimaTentativaUtc = agora;
        var resultado = await _perfis.AplicarPerfilAsync(alvo, origemAutomatica: true, cancellationToken).ConfigureAwait(false);
        return new RelatorioCicloInteligente(
            resultado.Sucesso ? ResultadoCicloInteligente.Aplicado : ResultadoCicloInteligente.FalhaAoAplicar,
            alvo,
            resultado.MensagemPtBr);
    }

    private async Task<RelatorioAtividade?> ConsultarDetectorAsync(CancellationToken ct)
    {
        try
        {
            return await _detector.AvaliarAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private ContextoInteligente ConstruirContexto(DateTimeOffset agora, SnapshotSistema? snapshot, RelatorioAtividade? relatorio)
    {
        var recente = snapshot is not null && agora - snapshot.ColetadoEmUtc.ToUniversalTime() <= IdadeMaximaSnapshot;

        bool? naTomada = null;
        int? bateria = null;
        var tampa = EstadoTampa.Indisponivel;
        if (recente)
        {
            var b = snapshot!.Bateria;
            if (b.CarregadorConectado is { Disponivel: true, Origem: not OrigemLeituraSensor.Indisponivel })
            {
                naTomada = b.CarregadorConectado.Valor;
            }

            if (b.NivelPercentual is { Disponivel: true, Origem: not OrigemLeituraSensor.Indisponivel })
            {
                bateria = (int)Math.Round(b.NivelPercentual.Valor, MidpointRounding.AwayFromZero);
            }

            if (snapshot.Samsung.TampaFechada is { Disponivel: true, Origem: not OrigemLeituraSensor.Indisponivel })
            {
                tampa = snapshot.Samsung.TampaFechada.Valor ? EstadoTampa.Fechada : EstadoTampa.Aberta;
            }
        }

        bool? agentesAtivos = null;
        int? ocioso = null;
        if (relatorio is not null)
        {
            if (relatorio.AgentesEmExecucao)
            {
                agentesAtivos = true;
            }
            else if (relatorio.AgentesConfirmadamenteEncerrados == true)
            {
                agentesAtivos = false;
            }

            ocioso = relatorio.SegundosOciosoSessao;
        }

        return new ContextoInteligente(
            TimeZoneInfo.ConvertTime(agora, _obterFuso()),
            naTomada,
            bateria,
            recente ? _bufferCpu.Media(agora) : null,
            agentesAtivos,
            tampa,
            ocioso);
    }
}
