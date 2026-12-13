using System.Globalization;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Core.Historico;

/// <summary>
/// Regras fixas dos 26 avisos de D4 e da N7.1: severidade, quais podem ser desativados pelo dono, cooldown e
/// duração de formatação. Valores configuráveis ficam no estado persistido; estes são os padrões.
/// </summary>
public static class CatalogoAvisos
{
    public const int TotalTipos = 26;

    public static readonly TimeSpan CooldownPadrao = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan CooldownCritico = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan RearmeCondicao = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan LimiteOffline = TimeSpan.FromMinutes(10);

    private static readonly HashSet<TipoAviso> Criticos = [TipoAviso.DesligamentoInesperadoOuTravamento, TipoAviso.BateriaCritica, TipoAviso.TemperaturaAlta];

    public static IReadOnlyList<TipoAviso> TodosTipos { get; } = Enum.GetValues<TipoAviso>();

    /// <summary>Críticos (6, 9, 13) nunca podem ser desativados pelo dono (N7.1, D4).</summary>
    public static bool EhDesativavel(TipoAviso tipo) => !Criticos.Contains(tipo);

    public static SeveridadeAviso SeveridadePadrao(TipoAviso tipo)
    {
        if (Criticos.Contains(tipo))
        {
            return SeveridadeAviso.Critico;
        }

        return tipo switch
        {
            TipoAviso.Ligado or TipoAviso.Desligando or TipoAviso.Reiniciando or TipoAviso.SuspensaoOuHibernacao
                or TipoAviso.Retorno or TipoAviso.Carregador or TipoAviso.RelatorioDiario or TipoAviso.RelatorioSemanal
                or TipoAviso.ResumoAoDesligar => SeveridadeAviso.Informativo,
            _ => SeveridadeAviso.Atencao
        };
    }

    public static TimeSpan Cooldown(SeveridadeAviso severidade)
        => severidade == SeveridadeAviso.Critico ? CooldownCritico : CooldownPadrao;

    /// <summary>Chave estável de identificação do aviso para cooldown e histórico (ex.: "D4-09|bateria").</summary>
    public static string ChaveHistorico(TipoAviso tipo, string chave) => $"D4-{(int)tipo:00}|{chave}";

    /// <summary>
    /// Parser único da chave gravada no histórico por <see cref="ChaveHistorico"/> ("D4-NN|...").
    /// Devolve false para chaves ausentes, de outro formato ou com número fora dos 26 avisos.
    /// </summary>
    public static bool TentarObterTipo(string? chaveHistorico, out TipoAviso tipo)
    {
        tipo = default;
        if (string.IsNullOrEmpty(chaveHistorico) || !chaveHistorico.StartsWith("D4-", StringComparison.Ordinal))
        {
            return false;
        }

        var fim = chaveHistorico.IndexOf('|', StringComparison.Ordinal);
        if (fim != 5 || !int.TryParse(chaveHistorico.AsSpan(3, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var numero))
        {
            return false;
        }

        if (!Enum.IsDefined(typeof(TipoAviso), numero))
        {
            return false;
        }

        tipo = (TipoAviso)numero;
        return true;
    }

    public static string Origem(OrigemLeituraSensor origem) => origem switch
    {
        OrigemLeituraSensor.Medido => "Medido",
        OrigemLeituraSensor.Estimado => "Estimado",
        _ => "Indisponível"
    };

    public static string DuracaoPtBr(TimeSpan duracao)
    {
        var ptBr = CultureInfo.GetCultureInfo("pt-BR");
        if (duracao.TotalHours >= 1)
        {
            return $"{(int)duracao.TotalHours} h {duracao.Minutes:00} min";
        }

        if (duracao.TotalMinutes >= 1)
        {
            return $"{(int)duracao.TotalMinutes} min";
        }

        return $"{Math.Max(0, (int)duracao.TotalSeconds).ToString(ptBr)} s";
    }

    public static string HorarioLocalPtBr(DateTimeOffset instante, TimeZoneInfo fuso)
        => TimeZoneInfo.ConvertTime(instante, fuso).ToString("dd/MM/yyyy HH:mm", CultureInfo.GetCultureInfo("pt-BR"));
}
