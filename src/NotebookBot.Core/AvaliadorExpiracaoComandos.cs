namespace NotebookBot.Core;

public enum StatusAvaliacaoComando
{
    Aceito = 0,
    ExpiradoDescartado = 1
}

/// <summary>
/// Resultado da avaliação da regra D20 para um comando de controle recebido.
/// </summary>
public sealed record ResultadoAvaliacaoComando(
    IdentidadeComando Comando,
    StatusAvaliacaoComando Status,
    TimeSpan Atraso,
    bool DeveNotificarExpiracao,
    string? MensagemAvisoUsuario,
    IReadOnlyList<AgendamentoConfirmado> AgendamentosPreservados)
{
    public bool Aceito => Status == StatusAvaliacaoComando.Aceito;
    public bool DescartadoPorExpiracao => Status == StatusAvaliacaoComando.ExpiradoDescartado;
}

/// <summary>
/// Avaliador puro da regra D20: comandos com atraso maior que 60 segundos são descartados com aviso,
/// enquanto agendamentos previamente confirmados são preservados.
/// </summary>
public sealed class AvaliadorExpiracaoComandos
{
    public static readonly TimeSpan LimiteExpiracaoPadrao = TimeSpan.FromSeconds(60);

    private readonly IRelogio _relogio;

    public AvaliadorExpiracaoComandos(IRelogio relogio, TimeSpan? limiteExpiracao = null)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));

        var limite = limiteExpiracao ?? LimiteExpiracaoPadrao;
        if (limite <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(limiteExpiracao), "O limite de expiração deve ser maior que zero.");
        }

        LimiteExpiracao = limite;
    }

    public TimeSpan LimiteExpiracao { get; }

    public ResultadoAvaliacaoComando AvaliarComando(
        IdentidadeComando comando,
        IReadOnlyCollection<AgendamentoConfirmado>? agendamentosConfirmados = null)
    {
        ArgumentNullException.ThrowIfNull(comando);

        var agoraUtc = _relogio.AgoraUtc.ToUniversalTime();
        var atraso = agoraUtc - comando.EnviadoEmUtc;
        var agendamentosPreservados = PreservarSnapshot(agendamentosConfirmados);

        if (atraso <= LimiteExpiracao)
        {
            return new ResultadoAvaliacaoComando(
                Comando: comando,
                Status: StatusAvaliacaoComando.Aceito,
                Atraso: atraso,
                DeveNotificarExpiracao: false,
                MensagemAvisoUsuario: null,
                AgendamentosPreservados: agendamentosPreservados);
        }

        var segundosAtraso = Math.Ceiling(atraso.TotalSeconds);
        var mensagemAviso =
            $"Comando expirado (> {LimiteExpiracao.TotalSeconds:0}s).\n" +
            $"Pedido: {comando.NomeComando} (enviado às {comando.EnviadoEmUtc.ToLocalTime():HH:mm}).\n" +
            $"Motivo: recebido com {segundosAtraso:0}s de atraso (limite de {LimiteExpiracao.TotalSeconds:0}s).\n" +
            "Nenhuma ação foi executada.\n" +
            "Agendamentos confirmados permanecem preservados.";

        return new ResultadoAvaliacaoComando(
            Comando: comando,
            Status: StatusAvaliacaoComando.ExpiradoDescartado,
            Atraso: atraso,
            DeveNotificarExpiracao: true,
            MensagemAvisoUsuario: mensagemAviso,
            AgendamentosPreservados: agendamentosPreservados);
    }

    /// <summary>
    /// Agendamentos previamente confirmados nunca são descartados pela janela de 60 segundos de comandos avulsos.
    /// </summary>
    public ResultadoAgendamentoConfirmado AvaliarAgendamentoConfirmado(AgendamentoConfirmado agendamento)
    {
        ArgumentNullException.ThrowIfNull(agendamento);

        var agoraUtc = _relogio.AgoraUtc.ToUniversalTime();
        var deveExecutar = agoraUtc >= agendamento.ExecutarEmUtc;

        return new ResultadoAgendamentoConfirmado(
            Agendamento: agendamento,
            Preservado: true,
            DeveExecutarNoPrazo: deveExecutar);
    }

    private static IReadOnlyList<AgendamentoConfirmado> PreservarSnapshot(
        IReadOnlyCollection<AgendamentoConfirmado>? agendamentosConfirmados)
    {
        if (agendamentosConfirmados is null || agendamentosConfirmados.Count == 0)
        {
            return [];
        }

        return [.. agendamentosConfirmados];
    }
}
