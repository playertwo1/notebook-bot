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
        => TentarInterpretarHorarioLocal(texto, agoraUtc, fuso, out alvoUtc, out _, out _);

    /// <summary>
    /// HH:mm local (próxima ocorrência). Horário inexistente (início do horário de verão) é recusado com
    /// <paramref name="mensagemPtBr"/>; ambíguo (fim do horário de verão) usa a primeira ocorrência e informa isso.
    /// Retorna false com <paramref name="formatoValido"/> = false se o texto não é HH:mm.
    /// </summary>
    public static bool TentarInterpretarHorarioLocal(
        string? texto,
        DateTimeOffset agoraUtc,
        TimeZoneInfo fuso,
        out DateTimeOffset alvoUtc,
        out string? mensagemPtBr,
        out bool formatoValido)
    {
        alvoUtc = default;
        mensagemPtBr = null;
        formatoValido = false;
        var m = RegexHorario().Match((texto ?? string.Empty).Trim());
        if (!m.Success)
        {
            return false;
        }

        formatoValido = true;
        var hora = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        var minuto = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        var local = TimeZoneInfo.ConvertTime(agoraUtc.ToUniversalTime(), fuso);
        var candidato = new DateTime(local.Year, local.Month, local.Day, hora, minuto, 0, DateTimeKind.Unspecified);

        for (var tentativa = 0; tentativa < 2; tentativa++)
        {
            if (fuso.IsInvalidTime(candidato))
            {
                mensagemPtBr = $"O horário {hora:00}:{minuto:00} não existe em {candidato:dd/MM} (início do horário de verão). Escolha outro horário.";
                return false;
            }

            string? aviso = null;
            TimeSpan offset;
            if (fuso.IsAmbiguousTime(candidato))
            {
                offset = fuso.GetAmbiguousTimeOffsets(candidato).Max();
                aviso = $"O horário {hora:00}:{minuto:00} ocorre duas vezes em {candidato:dd/MM} (fim do horário de verão): usando a primeira ocorrência.";
            }
            else
            {
                offset = fuso.GetUtcOffset(candidato);
            }

            var alvo = new DateTimeOffset(candidato, offset).ToUniversalTime();
            if (alvo > agoraUtc.ToUniversalTime())
            {
                alvoUtc = alvo;
                mensagemPtBr = aviso;
                return true;
            }

            candidato = candidato.AddDays(1);
        }

        mensagemPtBr = "Não foi possível calcular o próximo horário.";
        return false;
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
        string? avisoHorario = null;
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
        else if (TentarInterpretarHorarioLocal(primeiro, agoraUtc, fuso, out var alvo, out var msgHorario, out var formatoOk))
        {
            gatilho = GatilhoAgendamento.HorarioFixo;
            quando = alvo;
            avisoHorario = msgHorario;
            indice = 2;
        }
        else if (formatoOk)
        {
            erroPtBr = msgHorario ?? UsoAgendar;
            return false;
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

        solicitacao = new SolicitacaoAgendamento(acao, null, gatilho, quando, politica, prazo, avisoHorario);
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
        string? avisoHorarioApp = null;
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
        else if (tokens.Length == 1
                 && TentarInterpretarHorarioLocal(tokens[0], agoraUtc, fuso, out var horario, out var msgApp, out _))
        {
            gatilho = GatilhoAgendamento.HorarioFixo;
            alvo = horario;
            avisoHorarioApp = msgApp;
        }
        else if (tokens.Length == 1 && HorarioFormatoValidoMasInexistente(tokens[0], out var erroHorarioApp, agoraUtc, fuso))
        {
            erroPtBr = erroHorarioApp;
            return false;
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
            null,
            avisoHorarioApp);
        erroPtBr = string.Empty;
        return true;
    }

    /// <summary>Verdadeiro se o texto é HH:mm válido mas o horário não existe (retorna a mensagem).</summary>
    private static bool HorarioFormatoValidoMasInexistente(string texto, out string erro, DateTimeOffset agoraUtc, TimeZoneInfo fuso)
    {
        _ = TentarInterpretarHorarioLocal(texto, agoraUtc, fuso, out _, out var msg, out var formato);
        erro = msg ?? string.Empty;
        return formato && !string.IsNullOrEmpty(erro);
    }

    private static string Limitar(string texto) => texto.Length <= 24 ? texto : texto[..24];
}
