namespace NotebookBot.Core;

/// <summary>
/// Representa um agendamento previamente confirmado pelo usuário (D11, D12, D20).
/// </summary>
public sealed record AgendamentoConfirmado
{
    public AgendamentoConfirmado(
        string agendamentoId,
        string nomeComando,
        long usuarioId,
        DateTimeOffset confirmadoEmUtc,
        DateTimeOffset executarEmUtc)
    {
        if (string.IsNullOrWhiteSpace(agendamentoId))
        {
            throw new ArgumentException("O identificador do agendamento não pode ser vazio.", nameof(agendamentoId));
        }

        if (string.IsNullOrWhiteSpace(nomeComando))
        {
            throw new ArgumentException("O nome do comando agendado não pode ser vazio.", nameof(nomeComando));
        }

        if (usuarioId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(usuarioId), "O identificador numérico do usuário deve ser positivo.");
        }

        AgendamentoId = agendamentoId.Trim();
        NomeComando = nomeComando.Trim();
        UsuarioId = usuarioId;
        ConfirmadoEmUtc = confirmadoEmUtc.ToUniversalTime();
        ExecutarEmUtc = executarEmUtc.ToUniversalTime();
    }

    public string AgendamentoId { get; }
    public string NomeComando { get; }
    public long UsuarioId { get; }
    public DateTimeOffset ConfirmadoEmUtc { get; }
    public DateTimeOffset ExecutarEmUtc { get; }
}

/// <summary>
/// Resultado da verificação de preservação e prontidão de um agendamento confirmado.
/// </summary>
public sealed record ResultadoAgendamentoConfirmado(
    AgendamentoConfirmado Agendamento,
    bool Preservado,
    bool DeveExecutarNoPrazo);
