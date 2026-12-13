using System.Globalization;
using ScottPlot;

namespace NotebookBot.Core.Historico;

/// <summary>
/// Gera PNG local de uma série do histórico com ScottPlot (N7.6, D8). Pontos Indisponivel viram lacuna
/// (nunca zero) e a legenda separa os pontos Medido dos Estimado.
/// </summary>
public sealed class RenderizadorGraficos
{
    public const int LarguraPadrao = 1000;
    public const int AlturaPadrao = 500;

    private static readonly Color CorMedido = new("1F77B4");
    private static readonly Color CorEstimado = new("FF7F0E");

    public byte[] RenderizarPng(
        SerieHistorico serie,
        TimeZoneInfo fusoLocal,
        int largura = LarguraPadrao,
        int altura = AlturaPadrao)
    {
        ArgumentNullException.ThrowIfNull(serie);
        ArgumentNullException.ThrowIfNull(fusoLocal);
        if (largura <= 0 || altura <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(largura), "Dimensões do gráfico devem ser positivas.");
        }

        var pontos = serie.Pontos ?? [];
        var temDados = pontos.Any(p => p.Valor.HasValue && p.Origem != OrigemValor.Indisponivel);
        var plot = new Plot();

        plot.Title(temDados
            ? $"{serie.NomePtBr} ({serie.Unidade})"
            : $"{serie.NomePtBr} ({serie.Unidade}) - sem dados no período");
        plot.YLabel(serie.Unidade);
        plot.XLabel("Hora local");
        plot.Axes.DateTimeTicksBottom();

        if (temDados)
        {
            var xs = pontos.Select(p => ConverterParaEixoX(p.InstanteUtc, fusoLocal)).ToArray();
            AdicionarSerieOrigem(plot, xs, pontos, OrigemValor.Medido, "Medido", CorMedido);
            AdicionarSerieOrigem(plot, xs, pontos, OrigemValor.Estimado, "Estimado", CorEstimado);
            plot.ShowLegend();
        }

        return plot.GetImageBytes(largura, altura, ImageFormat.Png);
    }

    /// <summary>
    /// Pontos de outra origem e pontos Indisponivel/ausentes são NaN: o ScottPlot não desenha esses trechos,
    /// deixando uma lacuna visível em vez de um zero.
    /// </summary>
    private static void AdicionarSerieOrigem(
        Plot plot,
        double[] xs,
        IReadOnlyList<PontoSerie> pontos,
        OrigemValor origem,
        string rotulo,
        Color cor)
    {
        if (!pontos.Any(p => p.Origem == origem && p.Valor.HasValue))
        {
            return;
        }

        var ys = pontos
            .Select(p => p.Origem == origem && p.Valor.HasValue ? p.Valor!.Value : double.NaN)
            .ToArray();

        var dispersao = plot.Add.Scatter(xs, ys);
        dispersao.LegendText = rotulo;
        dispersao.Color = cor;
        dispersao.MarkerSize = 4;
    }

    private static double ConverterParaEixoX(DateTimeOffset instanteUtc, TimeZoneInfo fusoLocal)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(instanteUtc.UtcDateTime, fusoLocal);
        return local.ToOADate();
    }

    /// <summary>Rótulo pt-BR da origem, usado em legendas, CSV e PDF.</summary>
    public static string RotuloOrigem(OrigemValor origem) => origem switch
    {
        OrigemValor.Medido => "Medido",
        OrigemValor.Estimado => "Estimado",
        _ => "Indisponível"
    };

    /// <summary>
    /// Número em pt-BR com até 4 casas. Valor diferente de zero nunca aparece como "0": abaixo de 0,0001 vira "&lt; 0,0001".
    /// </summary>
    internal static string FormatarNumero(double valor, string formato = "0.####")
    {
        if (valor > 0 && valor < 0.0001)
        {
            return "< 0,0001";
        }

        if (valor < 0 && valor > -0.0001)
        {
            return "> -0,0001";
        }

        return valor.ToString(formato, CultureInfo.GetCultureInfo("pt-BR"));
    }
}
