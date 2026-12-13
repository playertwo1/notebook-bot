namespace NotebookBot.Core.Historico;

/// <summary>
/// Valores iniciais do histórico local (N7.1). Todos configuráveis; a persistência da configuração fica com a parte de avisos.
/// </summary>
public sealed record OpcoesHistorico(
    TimeSpan IntervaloAmostragem,
    int DiasRetencaoDetalhada,
    decimal TarifaKwhReais,
    TimeSpan IntervaloMaximoIntegracao)
{
    public static OpcoesHistorico Padrao { get; } = new(
        IntervaloAmostragem: TimeSpan.FromSeconds(60),
        DiasRetencaoDetalhada: 90,
        TarifaKwhReais: 0.80m,
        IntervaloMaximoIntegracao: TimeSpan.FromMinutes(2));
}
