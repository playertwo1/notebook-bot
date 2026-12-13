using System.Text.RegularExpressions;

namespace NotebookBot.Core.Ipc;

/// <summary>
/// Sanitiza mensagens de log e resumos IPC para evitar vazamento de credenciais, segredos ou quebras de linha (D21).
/// </summary>
public static partial class SanitizadorLogSeguro
{
    public static string SanitizarTexto(string? texto, int tamanhoMaximo = ProtocoloIpc.TamanhoMaximoTextoSeguro)
    {
        if (string.IsNullOrWhiteSpace(texto))
        {
            return string.Empty;
        }

        if (tamanhoMaximo <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tamanhoMaximo), "O tamanho máximo deve ser positivo.");
        }

        var limpo = texto
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('\0', ' ')
            .Trim();

        limpo = PadraoTokenBotTelegram().Replace(limpo, "[segredo-omitido]");
        limpo = PadraoBearer().Replace(limpo, "Bearer [segredo-omitido]");
        limpo = PadraoChaveValorSensivel().Replace(limpo, "$1=[segredo-omitido]");

        if (limpo.Length > tamanhoMaximo)
        {
            return $"{limpo[..(tamanhoMaximo - 3)]}...";
        }

        return limpo;
    }

    public static string MascararSid(string? sid)
    {
        if (string.IsNullOrWhiteSpace(sid))
        {
            return "[sid-ausente]";
        }

        var normalizado = sid.Trim();
        var ultimoHifen = normalizado.LastIndexOf('-');
        if (ultimoHifen <= 0 || ultimoHifen >= normalizado.Length - 1)
        {
            return "[sid-mascarado]";
        }

        var sufixo = normalizado[(ultimoHifen + 1)..];
        var sufixoVisivel = sufixo.Length <= 4 ? sufixo : $"*{sufixo[^4..]}";
        return $"S-...-{sufixoVisivel}";
    }

    [GeneratedRegex(@"(?:(?<=bot)|(?<![A-Za-z0-9]))\d{5,}:[A-Za-z0-9_-]{10,}(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant)]
    private static partial Regex PadraoTokenBotTelegram();

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PadraoBearer();

    [GeneratedRegex(@"\b(token|secret|segredo|password|senha|apikey|api_key)\s*[:=]\s*\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PadraoChaveValorSensivel();
}
