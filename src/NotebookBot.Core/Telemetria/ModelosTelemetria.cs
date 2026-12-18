using System.Globalization;

namespace NotebookBot.Core.Telemetria;

/// <summary>
/// Indica a confiabilidade/origem de cada campo de telemetria exibível (D8).
/// </summary>
public enum OrigemLeituraSensor
{
    Medido = 0,
    Estimado = 1,
    Indisponivel = 2
}

/// <summary>
/// Estado operacional de um coletor individual após execução com timeout e isolamento (N3.3).
/// </summary>
public enum EstadoColetor
{
    Ok = 0,
    Degradado = 1,
    Timeout = 2,
    Falha = 3
}

/// <summary>
/// Nível de detalhe da coleta de telemetria: resumido para ciclos periódicos e /status,
/// completo para /statuscompleto sob demanda.
/// </summary>
public enum ModoColetaTelemetria
{
    Resumido = 0,
    Completo = 1
}

/// <summary>
/// Wrapper genérico de campo de telemetria carregando metadado explícito Medido/Estimado/Indisponível (D8, N3.2).
/// </summary>
public sealed record ValorTelemetria<T>(
    bool Disponivel,
    T Valor,
    OrigemLeituraSensor Origem,
    string Unidade = "",
    string? Fonte = null,
    string? MotivoIndisponibilidade = null)
{
    public static ValorTelemetria<T> Medido(T valor, string unidade = "", string? fonte = null)
        => new(true, valor, OrigemLeituraSensor.Medido, unidade, fonte, null);

    public static ValorTelemetria<T> Estimado(T valor, string unidade = "", string? fonte = null)
        => new(true, valor, OrigemLeituraSensor.Estimado, unidade, fonte, null);

    public static ValorTelemetria<T> Indisponivel(string? motivo = null, string unidade = "", string? fonte = null)
        => new(false, default!, OrigemLeituraSensor.Indisponivel, unidade, fonte, motivo ?? "Sensor indisponível");

    public string ObterEtiquetaOrigem() => Origem switch
    {
        OrigemLeituraSensor.Medido => "Medido",
        OrigemLeituraSensor.Estimado => "Estimado",
        _ => "Indisponível"
    };

    public string FormatarPtBr(Func<T, string>? formatador = null)
    {
        if (!Disponivel || Origem == OrigemLeituraSensor.Indisponivel)
        {
            return string.IsNullOrWhiteSpace(MotivoIndisponibilidade)
                ? "Indisponível"
                : $"Indisponível ({MotivoIndisponibilidade})";
        }

        var textoValor = formatador is not null
            ? formatador(Valor)
            : Convert.ToString(Valor, CultureInfo.GetCultureInfo("pt-BR")) ?? string.Empty;

        var sufixoUnidade = string.IsNullOrWhiteSpace(Unidade) ? string.Empty : $" {Unidade}";
        var prefixoEstimado = Origem == OrigemLeituraSensor.Estimado ? "~" : string.Empty;
        return $"{prefixoEstimado}{textoValor}{sufixoUnidade} [{ObterEtiquetaOrigem()}]";
    }
}

public sealed record ConsumidorRam(
    string Nome,
    double MemoriaMb,
    OrigemLeituraSensor Origem = OrigemLeituraSensor.Medido);

public sealed record LeituraZonaTermica(
    string NomeZona,
    ValorTelemetria<double> TemperaturaCelsius);

public sealed record DiagnosticoColetor(
    string NomeColetor,
    EstadoColetor Estado,
    TimeSpan Duracao,
    string? Detalhe = null);

public sealed record DesempenhoSistema(
    ValorTelemetria<double> UsoCpuPercentual,
    ValorTelemetria<double> UsoGpuPercentual,
    ValorTelemetria<string> NomeGpu,
    ValorTelemetria<double> RamUsadaGb,
    ValorTelemetria<double> RamTotalGb,
    ValorTelemetria<double> UsoRamPercentual,
    ValorTelemetria<double> DiscoLivreGb,
    ValorTelemetria<double> DiscoTotalGb,
    ValorTelemetria<double> UsoDiscoPercentual,
    ValorTelemetria<string> SaudeSsd,
    ValorTelemetria<TimeSpan> TempoLigado,
    IReadOnlyList<ConsumidorRam> TopConsumidoresRam,
    ValorTelemetria<int> TotalProcessosMonitorados,
    EstadoColetor EstadoColetor = EstadoColetor.Ok)
{
    public static DesempenhoSistema Indisponivel(EstadoColetor estado = EstadoColetor.Falha, string? motivo = null) => new(
        ValorTelemetria<double>.Indisponivel(motivo, "%"),
        ValorTelemetria<double>.Indisponivel(motivo, "%"),
        ValorTelemetria<string>.Indisponivel(motivo),
        ValorTelemetria<double>.Indisponivel(motivo, "GB"),
        ValorTelemetria<double>.Indisponivel(motivo, "GB"),
        ValorTelemetria<double>.Indisponivel(motivo, "%"),
        ValorTelemetria<double>.Indisponivel(motivo, "GB"),
        ValorTelemetria<double>.Indisponivel(motivo, "GB"),
        ValorTelemetria<double>.Indisponivel(motivo, "%"),
        ValorTelemetria<string>.Indisponivel(motivo),
        ValorTelemetria<TimeSpan>.Indisponivel(motivo),
        [],
        ValorTelemetria<int>.Indisponivel(motivo),
        estado);
}

public sealed record BateriaSistema(
    ValorTelemetria<double> NivelPercentual,
    ValorTelemetria<bool> CarregadorConectado,
    ValorTelemetria<bool> Carregando,
    ValorTelemetria<int> Ciclos,
    ValorTelemetria<double> CapacidadeOriginalMwh,
    ValorTelemetria<double> CapacidadeAtualMwh,
    ValorTelemetria<double> CapacidadeRestanteMwh,
    ValorTelemetria<double> DesgastePercentual,
    ValorTelemetria<double> TaxaCargaDescargaWatts,
    ValorTelemetria<double> ConsumoSistemaWatts,
    ValorTelemetria<TimeSpan> TempoRestante,
    EstadoColetor EstadoColetor = EstadoColetor.Ok)
{
    public static BateriaSistema Indisponivel(EstadoColetor estado = EstadoColetor.Falha, string? motivo = null) => new(
        ValorTelemetria<double>.Indisponivel(motivo, "%"),
        ValorTelemetria<bool>.Indisponivel(motivo),
        ValorTelemetria<bool>.Indisponivel(motivo),
        ValorTelemetria<int>.Indisponivel(motivo),
        ValorTelemetria<double>.Indisponivel(motivo, "mWh"),
        ValorTelemetria<double>.Indisponivel(motivo, "mWh"),
        ValorTelemetria<double>.Indisponivel(motivo, "mWh"),
        ValorTelemetria<double>.Indisponivel(motivo, "%"),
        ValorTelemetria<double>.Indisponivel(motivo, "W"),
        ValorTelemetria<double>.Indisponivel(motivo, "W"),
        ValorTelemetria<TimeSpan>.Indisponivel(motivo),
        estado);
}

public sealed record TermicoSistema(
    ValorTelemetria<double> TemperaturaCpuCelsius,
    ValorTelemetria<double> TemperaturaGpuCelsius,
    ValorTelemetria<double> TemperaturaSsdCelsius,
    ValorTelemetria<double> TemperaturaMaximaZonaAcpiCelsius,
    IReadOnlyList<LeituraZonaTermica> ZonasTermicas,
    EstadoColetor EstadoColetor = EstadoColetor.Ok)
{
    public static TermicoSistema Indisponivel(EstadoColetor estado = EstadoColetor.Falha, string? motivo = null) => new(
        ValorTelemetria<double>.Indisponivel(motivo, "°C"),
        ValorTelemetria<double>.Indisponivel(motivo, "°C"),
        ValorTelemetria<double>.Indisponivel(motivo, "°C"),
        ValorTelemetria<double>.Indisponivel(motivo, "°C"),
        [],
        estado);
}

/// <summary>
/// Estado de rede. <see cref="IdentidadeWifiEfemera"/> é um identificador opaco, local e efêmero (derivado com chave
/// aleatória que existe só em memória no processo) usado apenas para comparar "é a mesma rede Wi-Fi?". Nunca contém nome
/// de rede/perfil, não é persistido, não é exibido em painéis nem em eventos e não serve para identificar a rede fora do processo.
/// </summary>
public sealed record RedeSistema(
    ValorTelemetria<bool> InternetDisponivel,
    ValorTelemetria<bool> WifiConectado,
    ValorTelemetria<string> IdentidadeWifiEfemera,
    ValorTelemetria<string> TipoConexao,
    ValorTelemetria<double> VelocidadeLinkMbps,
    ValorTelemetria<double> TaxaDownloadKbps,
    ValorTelemetria<double> TaxaUploadKbps,
    ValorTelemetria<int> SinalWifiPercentual,
    EstadoColetor EstadoColetor = EstadoColetor.Ok)
{
    public static RedeSistema Indisponivel(EstadoColetor estado = EstadoColetor.Falha, string? motivo = null) => new(
        ValorTelemetria<bool>.Indisponivel(motivo),
        ValorTelemetria<bool>.Indisponivel(motivo),
        ValorTelemetria<string>.Indisponivel(motivo),
        ValorTelemetria<string>.Indisponivel(motivo),
        ValorTelemetria<double>.Indisponivel(motivo, "Mbps"),
        ValorTelemetria<double>.Indisponivel(motivo, "kbps"),
        ValorTelemetria<double>.Indisponivel(motivo, "kbps"),
        ValorTelemetria<int>.Indisponivel(motivo, "%"),
        estado);
}

public sealed record SamsungSistema(
    ValorTelemetria<bool> ProtecaoBateriaAtiva,
    ValorTelemetria<int> LimiteCargaConfiguradoPercentual,
    ValorTelemetria<string> ModoDesempenhoSamsung,
    ValorTelemetria<bool> TampaFechada,
    EstadoColetor EstadoColetor = EstadoColetor.Ok)
{
    public static SamsungSistema Indisponivel(EstadoColetor estado = EstadoColetor.Degradado, string? motivo = null)
    {
        var estadoEfetivo = estado == EstadoColetor.Ok ? EstadoColetor.Degradado : estado;
        return new(
            ValorTelemetria<bool>.Indisponivel(motivo),
            ValorTelemetria<int>.Indisponivel(motivo, "%"),
            ValorTelemetria<string>.Indisponivel(motivo),
            ValorTelemetria<bool>.Indisponivel(motivo),
            estadoEfetivo);
    }
}

/// <summary>
/// Snapshot unificado de telemetria do sistema (N3.2, D1, D3, D8).
/// </summary>
public sealed record SnapshotSistema(
    DateTimeOffset ColetadoEmUtc,
    DesempenhoSistema Desempenho,
    BateriaSistema Bateria,
    TermicoSistema Termico,
    RedeSistema Rede,
    SamsungSistema Samsung,
    IReadOnlyList<DiagnosticoColetor> DiagnosticosColetores);
