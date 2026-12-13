namespace NotebookBot.Core;

/// <summary>
/// Identidade imutável de um comando de controle recebido pelo Notebook Bot.
/// </summary>
public sealed record IdentidadeComando
{
    public IdentidadeComando(
        string comandoId,
        string nomeComando,
        long usuarioId,
        DateTimeOffset enviadoEmUtc)
    {
        if (string.IsNullOrWhiteSpace(comandoId))
        {
            throw new ArgumentException("O identificador do comando não pode ser vazio.", nameof(comandoId));
        }

        if (string.IsNullOrWhiteSpace(nomeComando))
        {
            throw new ArgumentException("O nome do comando não pode ser vazio.", nameof(nomeComando));
        }

        if (usuarioId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(usuarioId), "O identificador numérico do usuário deve ser positivo.");
        }

        ComandoId = comandoId.Trim();
        NomeComando = nomeComando.Trim();
        UsuarioId = usuarioId;
        EnviadoEmUtc = enviadoEmUtc.ToUniversalTime();
    }

    public string ComandoId { get; }
    public string NomeComando { get; }
    public long UsuarioId { get; }
    public DateTimeOffset EnviadoEmUtc { get; }
}
