namespace NotebookBot.Core.Painel;

/// <summary>
/// Chaves de indicadores de energia que a janela usa para decidir quais ações mostrar (CP8 item 2).
/// Ficam fora de <see cref="ContratoPainel"/> para não alterar o contrato existente.
/// </summary>
public static class ChavesIndicadoresPainelEnergia
{
    /// <summary>1 quando o Windows aceita hibernação (powercfg /a); sem leitura, origem Indisponível.</summary>
    public const string HibernacaoDisponivel = "hibernacao_disponivel";
}
