using System.Globalization;
using System.Text.RegularExpressions;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Automacoes;

/// <summary>
/// Interpretador puro dos argumentos de /agendar e /agendarapp (N6.4). Horários HH:mm são interpretados no fuso local
/// informado (próxima ocorrência); "em 2h30m" é relativo ao relógio injetado.
/// </summary>
public static partial class InterpretadorAgendamento
{
    public const string UsoAgendar =
        "Uso: /agendar <desligar|reiniciar|hibernar|suspender> <HH:mm | em 2h30m | quando-agentes-terminarem> [aguardar | prazo 60m | perguntar | cancelar]";

    public const string UsoAgendarApp = "Uso: /agendarapp <abrir|fechar> <app> <HH:mm | em 30m>";

    [GeneratedRegex(@"^(?:(\d{1,3})h)?(?:(\d{1,4})m)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RegexDuracao();

    [GeneratedRegex(@"^([01]?\d|2[0-3]):([0-5]\d)$", RegexOptions.CultureInvariant)]
    private static partial Regex RegexHorario();

    public static bool TentarInterpretarDuracao(string? texto, out TimeSpan duracao)
    {
        duracao = TimeSpan.Zero;
        var t = (texto ?? string.Empty).Trim();
        if (t.Length == 0)
        {
            return false;
        }

        var m = RegexDuracao().Match(t);
        if (!m.Success || (!m.Groups[1].Success && !m.Groups[2].Success))
        {
            return false;
        }

        var horas = m.Groups[1].Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        var minutos = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
        duracao = TimeSpan.FromHours(horas) + TimeSpan.FromMinutes(minutos);
        return duracao > TimeSpan.Zero;
    }

    public static bool TentarInterpretarHorarioLocal(string? texto, DateTimeOffset agoraUtc, TimeZoneInfo fuso, out DateTimeOffset alvoUtc)
    {
        alvoUtc = default;
        var m = RegexHorario().Match((texto ?? string.Empty).Trim());
        if (!m.Success)
        {
            return false;
        }

        var hora = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        var minuto = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        var local = TimeZoneInfo.ConvertTime(agoraUtc.ToUniversalTime(), fuso);
        var candidato = new DateTime(local.Year, local.Month, local.Day, hora, minuto, 0, DateTimeKind.Unspecified);
        var alvo = new DateTimeOffset(candidato, fuso.GetUtcOffset(candidato)).ToUniversalTime();
        if (alvo <= agoraUtc.ToUniversalTime())
        {
            var amanha = candidato.AddDays(1);
            alvo = new DateTimeOffset(amanha, fuso.GetUtcOffset(amanha)).ToUniversalTime();
        }

        alvoUtc = alvo;
        return true;
    }

    /// <summary>/agendar &lt;acao&gt; &lt;quando&gt; [politica]</summary>
    public static bool TentarInterpretarAgendar(
        string[] args,
        DateTimeOffset agoraUtc,
        TimeZoneInfo fuso,
        out SolicitacaoAgendamento? solicitacao,
        out string erroPtBr)
    {
        solicitacao = null;
        erroPtBr = UsoAgendar;
        if (args.Length < 2)
        {
            return false;
        }

        AcaoAgendamento acao;
        switch (args[0].Trim().ToLowerInvariant())
        {
            case "desligar": acao = AcaoAgendamento.Desligar; break;
            case "reiniciar": acao = AcaoAgendamento.Reiniciar; break;
            case "hibernar": acao = AcaoAgendamento.Hibernar; break;
            case "suspender": acao = AcaoAgendamento.Suspender; break;
            default:
                erroPtBr = $"Ação inválida '{Limitar(args[0])}'. {UsoAgendar}";
                return false;
        }

        var indice = 1;
        GatilhoAgendamento gatilho;
        DateTimeOffset? quando = null;
        var primeiro = args[1].Trim().ToLowerInvariant();
        if (primeiro is "quando-agentes-terminarem" or "quando_agentes_terminarem")
        {
            gatilho = GatilhoAgendamento.QuandoAgentesTerminarem;
            indice = 2;
        }
        else if (primeiro == "em")
        {
            if (args.Length < 3 || !TentarInterpretarDuracao(args[2], out var duracao))
            {
                erroPtBr = $"Intervalo inválido. Exemplo: em 2h30m. {UsoAgendar}";
                return false;
            }

            gatilho = GatilhoAgendamento.AposIntervalo;
            quando = agoraUtc.ToUniversalTime().Add(duracao);
            indice = 3;
        }
        else if (TentarInterpretarHorarioLocal(primeiro, agoraUtc, fuso, out var alvo))
        {
            gatilho = GatilhoAgendamento.HorarioFixo;
            quando = alvo;
            indice = 2;
        }
        else
        {
            erroPtBr = $"Horário inválido '{Limitar(args[1])}'. {UsoAgendar}";
            return false;
        }

        var politica = PoliticaAgendamento.SolicitarAutorizacao;
        TimeSpan? prazo = null;
        if (indice < args.Length)
        {
            switch (args[indice].Trim().ToLowerInvariant())
            {
                case "aguardar":
                    politica = PoliticaAgendamento.AguardarConclusao;
                    indice++;
                    break;
                case "perguntar":
                    politica = PoliticaAgendamento.SolicitarAutorizacao;
                    indice++;
                    break;
                case "cancelar":
                    politica = PoliticaAgendamento.Cancelar;
                    indice++;
                    break;
                case "prazo":
                    politica = PoliticaAgendamento.AguardarPrazoEHibernar;
                    indice++;
                    if (indice < args.Length)
                    {
                        if (!TentarInterpretarDuracao(args[indice], out var p))
                        {
                            erroPtBr = $"Prazo inválido. Exemplo: prazo 60m. {UsoAgendar}";
                            return false;
                        }

                        prazo = p;
                        indice++;
                    }

                    break;
                default:
                    erroPtBr = $"Política inválida '{Limitar(args[indice])}'. {UsoAgendar}";
                    return false;
            }
        }

        if (indice < args.Length)
        {
            erroPtBr = $"Argumentos extras ignorados por segurança; nada foi agendado. {UsoAgendar}";
            return false;
        }

        solicitacao = new SolicitacaoAgendamento(acao, null, gatilho, quando, politica, prazo);
        erroPtBr = string.Empty;
        return true;
    }

    /// <summary>/agendarapp &lt;abrir|fechar&gt; &lt;app&gt; &lt;HH:mm | em 30m | 30m&gt;</summary>
    public static bool TentarInterpretarAgendarApp(
        string[] args,
        DateTimeOffset agoraUtc,
        TimeZoneInfo fuso,
        out SolicitacaoAgendamento? solicitacao,
        out string erroPtBr)
    {
        solicitacao = null;
        erroPtBr = UsoAgendarApp;
        if (args.Length < 3)
        {
            return false;
        }

        var verbo = args[0].Trim().ToLowerInvariant();
        if (verbo is not ("abrir" or "fechar"))
        {
            return false;
        }

        if (!CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(args[1], out var app))
        {
            erroPtBr = "Aplicativo não autorizado para agendamento.";
            return false;
        }

        GatilhoAgendamento gatilho;
        DateTimeOffset alvo;
        var tokens = args[2..];
        if (tokens[0].Equals("em", StringComparison.OrdinalIgnoreCase))
        {
            if (tokens.Length != 2 || !TentarInterpretarDuracao(tokens[1], out var d))
            {
                erroPtBr = $"Intervalo inválido. {UsoAgendarApp}";
                return false;
            }

            gatilho = GatilhoAgendamento.AposIntervalo;
            alvo = agoraUtc.ToUniversalTime().Add(d);
        }
        else if (tokens.Length == 1 && TentarInterpretarHorarioLocal(tokens[0], agoraUtc, fuso, out var horario))
        {
            gatilho = GatilhoAgendamento.HorarioFixo;
            alvo = horario;
        }
        else if (tokens.Length == 1 && TentarInterpretarDuracao(tokens[0], out var dur))
        {
            gatilho = GatilhoAgendamento.AposIntervalo;
            alvo = agoraUtc.ToUniversalTime().Add(dur);
        }
        else
        {
            erroPtBr = $"Horário ou intervalo inválido. {UsoAgendarApp}";
            return false;
        }

        solicitacao = new SolicitacaoAgendamento(
            verbo == "abrir" ? AcaoAgendamento.AbrirAplicativo : AcaoAgendamento.FecharAplicativo,
            app,
            gatilho,
            alvo,
            PoliticaAgendamento.SolicitarAutorizacao,
            null);
        erroPtBr = string.Empty;
        return true;
    }

    private static string Limitar(string texto) => texto.Length <= 24 ? texto : texto[..24];
}
