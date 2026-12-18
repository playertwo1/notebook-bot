namespace NotebookBot.Tray.Painel;

/// <summary>
/// Calcula posição e altura máxima do painel compacto dentro da área de trabalho disponível,
/// mantendo o rodapé acima da barra de tarefas quando o conteúdo cresce.
/// </summary>
public static class PosicionamentoPainelCompacto
{
    public const double MargemPadrao = 12;

    public static (double Left, double Top, double MaxHeight) Calcular(
        double areaEsquerda,
        double areaTopo,
        double areaDireita,
        double areaFundo,
        double larguraAtual,
        double alturaAtual,
        double margem = MargemPadrao)
    {
        var larguraArea = Math.Max(1, areaDireita - areaEsquerda);
        var alturaArea = Math.Max(1, areaFundo - areaTopo);
        var margemHorizontal = larguraArea > margem * 2 ? margem : 0;
        var margemVertical = alturaArea > margem * 2 ? margem : 0;

        var alturaMaxima = Math.Max(1, alturaArea - (margemVertical * 2));
        var larguraEfetiva = Math.Max(0, larguraAtual);
        var alturaEfetiva = Math.Min(Math.Max(0, alturaAtual), alturaMaxima);

        var left = Math.Max(areaEsquerda + margemHorizontal, areaDireita - larguraEfetiva - margemHorizontal);
        var top = Math.Max(areaTopo + margemVertical, areaFundo - alturaEfetiva - margemVertical);
        return (left, top, alturaMaxima);
    }
}
