namespace NotebookBot.Service.Automacoes;

/// <summary>
/// Lista fechada e configurável de processos de compilação (decisão N6.1 item 13).
/// Outras ferramentas não entram nesta lista e o relatório as marca como não verificáveis.
/// </summary>
public sealed class OpcoesDetectorAtividade
{
    public static readonly IReadOnlyList<string> NomesCompilacaoPadrao =
    [
        "MSBuild",
        "VBCSCompiler",
        "csc",
        "cl",
        "link",
        "cargo",
        "rustc",
        "gradle"
    ];

    public static OpcoesDetectorAtividade Padrao { get; } = new(NomesCompilacaoPadrao);

    public OpcoesDetectorAtividade(IReadOnlyList<string>? nomesProcessoCompilacao = null)
    {
        var origem = nomesProcessoCompilacao ?? NomesCompilacaoPadrao;
        var distintos = new List<string>(origem.Count);
        var vistos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var nome in origem)
        {
            if (string.IsNullOrWhiteSpace(nome))
            {
                continue;
            }

            var limpo = nome.Trim();
            if (vistos.Add(limpo))
            {
                distintos.Add(limpo);
            }
        }

        if (distintos.Count == 0)
        {
            throw new ArgumentException(
                "A lista de processos de compilação não pode ficar vazia.",
                nameof(nomesProcessoCompilacao));
        }

        NomesProcessoCompilacao = distintos;
    }

    public IReadOnlyList<string> NomesProcessoCompilacao { get; }
}
