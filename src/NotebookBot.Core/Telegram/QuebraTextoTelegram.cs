using System.Text;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Divide um texto longo em mensagens de até 4.000 caracteres, sem cortar linha no meio. Só uma linha maior que o
/// limite é partida em pedaços (caso raro, como um caminho muito longo).
/// </summary>
public static class QuebraTextoTelegram
{
    public const int LimitePadraoCaracteres = 4000;

    public static IReadOnlyList<string> Dividir(string? texto, int limite = LimitePadraoCaracteres)
    {
        if (limite <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limite), "O limite de caracteres deve ser positivo.");
        }

        if (string.IsNullOrEmpty(texto))
        {
            return [];
        }

        var partes = new List<string>();
        var atual = new StringBuilder();
        foreach (var linhaBruta in texto.Split('\n'))
        {
            var linha = linhaBruta.TrimEnd('\r');
            if (linha.Length > limite)
            {
                if (atual.Length > 0)
                {
                    partes.Add(atual.ToString());
                    atual.Clear();
                }

                for (var i = 0; i < linha.Length; i += limite)
                {
                    partes.Add(linha.Substring(i, Math.Min(limite, linha.Length - i)));
                }

                continue;
            }

            if (atual.Length > 0 && atual.Length + 1 + linha.Length > limite)
            {
                partes.Add(atual.ToString());
                atual.Clear();
            }

            if (atual.Length > 0)
            {
                atual.Append('\n');
            }

            atual.Append(linha);
        }

        if (atual.Length > 0)
        {
            partes.Add(atual.ToString());
        }

        return partes;
    }
}
