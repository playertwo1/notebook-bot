using System.Globalization;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Painel;

namespace NotebookBot.Tray.Painel;

/// <summary>Tons semânticos usados pelos estilos XAML (valor em Tag). Neutro = cor de texto padrão.</summary>
public static class Tons
{
    public const string Neutro = "Neutro";
    public const string Destaque = "Destaque";
    public const string Azul = "Azul";
    public const string Roxo = "Roxo";
    public const string Ambar = "Ambar";
    public const string Vermelho = "Vermelho";
}

/// <summary>Formatação pt-BR. Valor nulo é sempre "—", nunca zero.</summary>
public static class Formatacao
{
    public const string Traco = "—";
    public const string Indisponivel = "Indisponível";

    public static readonly CultureInfo Cultura = CultureInfo.GetCultureInfo("pt-BR");

    public static string Numero(double? valor, string formato = "0", string sufixo = "")
    {
        if (valor is null || double.IsNaN(valor.Value) || double.IsInfinity(valor.Value))
        {
            return Traco;
        }

        return valor.Value.ToString(formato, Cultura) + sufixo;
    }

    public static string Origem(OrigemValor origem) => origem switch
    {
        OrigemValor.Medido => "Medido",
        OrigemValor.Estimado => "Estimado",
        _ => Indisponivel
    };

    /// <summary>Dica do cartão: "Medido"/"Estimado", ou "Indisponível" quando não há leitura.</summary>
    public static string Dica(IndicadorPainel? indicador) =>
        indicador is null || indicador.Valor is null || indicador.Origem == OrigemValor.Indisponivel
            ? Indisponivel
            : Origem(indicador.Origem);

    public static string TomPercentual(double? valor, double atencao, double critico)
    {
        if (valor is null)
        {
            return Tons.Neutro;
        }

        return valor >= critico ? Tons.Vermelho : valor >= atencao ? Tons.Ambar : Tons.Neutro;
    }

    public static string TomBateria(double? percentual)
    {
        if (percentual is null)
        {
            return Tons.Neutro;
        }

        return percentual <= 10 ? Tons.Vermelho : percentual <= 20 ? Tons.Ambar : Tons.Destaque;
    }

    public static string TomSeveridade(SeveridadeAviso severidade) => severidade switch
    {
        SeveridadeAviso.Critico => Tons.Vermelho,
        SeveridadeAviso.Atencao => Tons.Ambar,
        _ => Tons.Azul
    };

    public static string NomeSeveridade(SeveridadeAviso severidade) => severidade switch
    {
        SeveridadeAviso.Critico => "Crítico",
        SeveridadeAviso.Atencao => "Atenção",
        _ => "Informativo"
    };

    public static string Hora(DateTimeOffset instanteUtc) => instanteUtc.ToLocalTime().ToString("HH:mm", Cultura);

    public static string DataHora(DateTimeOffset instanteUtc) => instanteUtc.ToLocalTime().ToString("dd/MM HH:mm", Cultura);

    public static string Minutos(double? minutos)
    {
        if (minutos is null)
        {
            return Traco;
        }

        var total = (int)Math.Round(minutos.Value);
        return total >= 60 ? $"{total / 60} h {total % 60:00} min" : $"{total} min";
    }

    public static string Tempo(TimeSpan intervalo)
    {
        if (intervalo.TotalMinutes < 1)
        {
            return "menos de 1 min";
        }

        return intervalo.TotalHours >= 1
            ? $"{(int)intervalo.TotalHours} h {intervalo.Minutes:00} min"
            : $"{(int)intervalo.TotalMinutes} min";
    }
}

/// <summary>Título e cor (hexadecimal) de cada estado do ícone da bandeja (prancha 05).</summary>
public static class ApresentacaoIconeBandeja
{
    public static string Titulo(EstadoIconeBandeja estado) => estado switch
    {
        EstadoIconeBandeja.Conectado => "Conectado",
        EstadoIconeBandeja.ModoAutonomo => "Modo IA / Autônomo",
        EstadoIconeBandeja.Alerta => "Alerta ativo",
        _ => "Sem contato / Erro"
    };

    public static string CorHex(EstadoIconeBandeja estado) => estado switch
    {
        EstadoIconeBandeja.Conectado => "#3EE4A8",
        EstadoIconeBandeja.ModoAutonomo => "#9B8AFF",
        EstadoIconeBandeja.Alerta => "#F5B851",
        _ => "#F26B6B"
    };
}

/// <summary>
/// Ícones do sistema (Segoe MDL2 Assets / Segoe Fluent Icons, fonte do Windows). Códigos conferidos na fonte.
/// </summary>
public static class Iconografia
{
    public const string Cpu = "";
    public const string Ram = "";
    public const string Gpu = "";
    public const string Bateria = "";

    public static string Pagina(string id) => id switch
    {
        "visao-geral" => "",
        "monitoramento" => "",
        "energia" => "",
        "aplicativos" => "",
        "perfis" => "",
        "automacoes" => "",
        "alertas" => "",
        "historico" => "",
        "tela-tampa" => "",
        "configuracoes" => "",
        _ => string.Empty
    };
}
