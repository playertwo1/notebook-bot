namespace NotebookBot.Core.Telegram.Painel;

/// <summary>Telas do painel fixado no Telegram (N8.5, D18). Cada uma é um submenu de leitura.</summary>
public enum MenuPainelTelegram
{
    Inicio = 1,
    Energia = 2,
    Tela = 3,
    Perfis = 4,
    Apps = 5,
    Agendamentos = 6,
    Historico = 7,
    Avisos = 8,
    Status = 9,
    /// <summary>Não é uma tela: abre (ou reenvia) o painel fixado, como o comando /painel.</summary>
    Abrir = 10
}

/// <summary>Dados de callback do painel: <c>painel:&lt;menu&gt;</c>. Ações usam <c>painel:acao:&lt;acao&gt;</c> (ver router).</summary>
public static class CallbacksPainelTelegram
{
    public const string Prefixo = "painel:";

    public static string DadosDoMenu(MenuPainelTelegram menu) => Prefixo + Slug(menu);

    public static bool EhCallbackPainel(string? dados) =>
        dados is not null && dados.Trim().StartsWith(Prefixo, StringComparison.OrdinalIgnoreCase);

    /// <summary>Lê <c>painel:&lt;menu&gt;</c>. Retorna falso para ações (<c>painel:acao:</c>) e dados desconhecidos.</summary>
    public static bool TentarExtrairMenu(string? dados, out MenuPainelTelegram menu)
    {
        menu = default;
        if (!EhCallbackPainel(dados))
        {
            return false;
        }

        var slug = dados!.Trim().ToLowerInvariant()[Prefixo.Length..];
        foreach (MenuPainelTelegram candidato in Enum.GetValues<MenuPainelTelegram>())
        {
            if (Slug(candidato) == slug)
            {
                menu = candidato;
                return true;
            }
        }

        return false;
    }

    private static string Slug(MenuPainelTelegram menu) => menu switch
    {
        MenuPainelTelegram.Inicio => "inicio",
        MenuPainelTelegram.Energia => "energia",
        MenuPainelTelegram.Tela => "tela",
        MenuPainelTelegram.Perfis => "perfis",
        MenuPainelTelegram.Apps => "apps",
        MenuPainelTelegram.Agendamentos => "agendamentos",
        MenuPainelTelegram.Historico => "historico",
        MenuPainelTelegram.Avisos => "avisos",
        MenuPainelTelegram.Status => "status",
        MenuPainelTelegram.Abrir => "abrir",
        _ => "inicio"
    };
}
