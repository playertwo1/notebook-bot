namespace NotebookBot.Core;

/// <summary>
/// Abstração determinística de relógio em UTC para regras temporais e testes isolados.
/// </summary>
public interface IRelogio
{
    DateTimeOffset AgoraUtc { get; }
}

/// <summary>
/// Implementação padrão do relógio baseada no horário UTC do sistema.
/// </summary>
public sealed class RelogioSistema : IRelogio
{
    public DateTimeOffset AgoraUtc => DateTimeOffset.UtcNow;
}
