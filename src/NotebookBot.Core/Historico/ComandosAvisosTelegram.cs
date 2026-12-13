namespace NotebookBot.Core.Historico;

/// <summary>
/// Comando /avisos no Telegram (N7.4, D4): lista os 26 avisos com número, nome e estado, e liga ou desliga os não
/// críticos. Os críticos (6, 9 e 13) recusam a desativação com mensagem clara. O gateway já aplica dono, conversa
/// privada e o prazo de 60 s antes de chegar aqui.
/// </summary>
public sealed class ComandosAvisosTelegram
{
    public const string Uso = "Uso: /avisos | /avisos off <n> | /avisos on <n> (n = 1 a 26)";

    private readonly ICentralAvisos _central;

    public ComandosAvisosTelegram(ICentralAvisos central)
    {
        _central = central ?? throw new ArgumentNullException(nameof(central));
    }

    /// <summary>Processa os argumentos do comando (sem o próprio "/avisos").</summary>
    public string Processar(string[] argumentos)
    {
        ArgumentNullException.ThrowIfNull(argumentos);
        if (argumentos.Length == 0)
        {
            return Listar();
        }

        if (argumentos.Length != 2 || argumentos[0].ToLowerInvariant() is not ("off" or "on"))
        {
            return Uso;
        }

        if (!int.TryParse(argumentos[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var numero)
            || numero < 1 || numero > CatalogoAvisos.TotalTipos)
        {
            return Uso;
        }

        var tipo = (TipoAviso)numero;
        var nome = CatalogoAvisos.NomePtBr(tipo);
        var ativar = argumentos[0].ToLowerInvariant() == "on";

        if (!ativar && !CatalogoAvisos.EhDesativavel(tipo))
        {
            return $"O aviso {numero:00} ({nome}) é crítico e não pode ser desativado. Os críticos são 6, 9 e 13.";
        }

        _central.DefinirAtivo(tipo, ativar);
        return ativar
            ? $"Aviso {numero:00} ({nome}) ativado."
            : $"Aviso {numero:00} ({nome}) desativado. Use /avisos on {numero} para reativar.";
    }

    private string Listar()
    {
        var linhas = new List<string> { "Avisos do Notebook Bot (26 tipos de D4):" };
        foreach (var tipo in CatalogoAvisos.TodosTipos)
        {
            var numero = (int)tipo;
            var estado = _central.EstaAtivo(tipo) ? "ativo" : "desativado";
            var critico = CatalogoAvisos.EhDesativavel(tipo) ? string.Empty : " (crítico)";
            linhas.Add($"{numero:00} {CatalogoAvisos.NomePtBr(tipo)}{critico} — {estado}");
        }

        linhas.Add("Use /avisos off <n> ou /avisos on <n>. Os críticos 6, 9 e 13 não podem ser desativados.");
        return string.Join(Environment.NewLine, linhas);
    }
}
