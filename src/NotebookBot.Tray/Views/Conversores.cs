using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace NotebookBot.Tray.Views;

/// <summary>Visível quando o valor não é nulo e não é texto vazio.</summary>
public sealed class ConversorNaoNuloVisibilidade : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is null || (value is string texto && texto.Length == 0) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Visível quando a coleção tem pelo menos um item (minigráfico só aparece com dados).</summary>
public sealed class ConversorTemItens : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is System.Collections.IEnumerable lista && lista.GetEnumerator().MoveNext()
            ? Visibility.Visible
            : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Visível quando o valor booleano é falso (inverso do BooleanToVisibility).</summary>
public sealed class ConversorVisibilidadeInversa : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Inverte um valor booleano (ex.: desabilitar entrada enquanto uma operação está em andamento).</summary>
public sealed class ConversorBooleanoInverso : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not true;
}

/// <summary>Retorna "Selecionado" quando o texto vinculado coincide com o parâmetro (usado por EstiloBotaoSelecionavel).</summary>
public sealed class ConversorIgualdadeTexto : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.Ordinal)
            ? "Selecionado"
            : string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Seleciona um Style compartilhado conforme um valor booleano (ex.: EstiloBotaoPerigo vs EstiloBotao).</summary>
public sealed class ConversorEstiloCondicional : IValueConverter
{
    public Style? EstiloVerdadeiro { get; set; }

    public Style? EstiloFalso { get; set; }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? EstiloVerdadeiro : EstiloFalso;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
