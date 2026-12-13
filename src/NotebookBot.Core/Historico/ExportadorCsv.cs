using System.Text;

namespace NotebookBot.Core.Historico;

/// <summary>
/// CSV do relatório (N7.6, D8): UTF-8 com BOM, separador ';', vírgula decimal, cabeçalho pt-BR e coluna origem.
/// Uma linha por indicador e por ponto de série. Valor Indisponivel fica vazio e rotulado, nunca 0.
/// </summary>
public sealed class ExportadorCsv
{
    public static readonly string[] Cabecalho =
        ["Tipo", "Nome", "Data e hora", "Valor", "Unidade", "origem", "Observação"];

    private static readonly Encoding CodificacaoComBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    public byte[] Exportar(RelatorioPeriodo relatorio, TimeZoneInfo fusoLocal)
    {
        ArgumentNullException.ThrowIfNull(relatorio);
        ArgumentNullException.ThrowIfNull(fusoLocal);

        var linhas = new List<string> { string.Join(';', Cabecalho) };

        foreach (var indicador in relatorio.Indicadores)
        {
            var indisponivel = !indicador.Valor.HasValue;
            linhas.Add(MontarLinha(
                "Indicador",
                indicador.NomePtBr,
                string.Empty,
                indicador.Valor,
                indicador.Unidade,
                indisponivel ? OrigemValor.Indisponivel : indicador.Origem,
                indisponivel ? indicador.ObservacaoPtBr ?? "Sem dado no período." : indicador.ObservacaoPtBr ?? string.Empty));
        }

        foreach (var serie in relatorio.Series)
        {
            foreach (var ponto in serie.Pontos)
            {
                var indisponivel = !ponto.Valor.HasValue || ponto.Origem == OrigemValor.Indisponivel;
                linhas.Add(MontarLinha(
                    "Série",
                    serie.NomePtBr,
                    FormatarInstante(ponto.InstanteUtc, fusoLocal),
                    indisponivel ? null : ponto.Valor,
                    serie.Unidade,
                    indisponivel ? OrigemValor.Indisponivel : ponto.Origem,
                    indisponivel ? "Sem dado neste instante." : string.Empty));
            }
        }

        var texto = string.Join("\r\n", linhas) + "\r\n";
        var conteudo = CodificacaoComBom.GetBytes(texto);
        var bom = CodificacaoComBom.GetPreamble();
        var resultado = new byte[bom.Length + conteudo.Length];
        Buffer.BlockCopy(bom, 0, resultado, 0, bom.Length);
        Buffer.BlockCopy(conteudo, 0, resultado, bom.Length, conteudo.Length);
        return resultado;
    }

    private static string MontarLinha(
        string tipo,
        string nome,
        string dataHora,
        double? valor,
        string unidade,
        OrigemValor origem,
        string observacao)
    {
        var campoValor = valor.HasValue ? RenderizadorGraficos.FormatarNumero(valor.Value) : string.Empty;
        return string.Join(';',
        [
            Escapar(tipo),
            Escapar(nome),
            Escapar(dataHora),
            Escapar(campoValor),
            Escapar(unidade),
            Escapar(RenderizadorGraficos.RotuloOrigem(origem)),
            Escapar(observacao)
        ]);
    }

    private static string FormatarInstante(DateTimeOffset instanteUtc, TimeZoneInfo fusoLocal)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(instanteUtc.UtcDateTime, fusoLocal);
        return local.ToString("dd/MM/yyyy HH:mm:ss", System.Globalization.CultureInfo.GetCultureInfo("pt-BR"));
    }

    private static string Escapar(string? campo)
    {
        var texto = campo ?? string.Empty;
        if (texto.IndexOfAny([';', '"', '\r', '\n']) < 0)
        {
            return texto;
        }

        return "\"" + texto.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}
