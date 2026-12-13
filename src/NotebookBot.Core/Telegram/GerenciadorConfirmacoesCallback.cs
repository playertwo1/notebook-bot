using System.Security.Cryptography;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Telegram;

public enum StatusConsumoConfirmacaoCallback
{
    Confirmada = 0,
    Expirada = 1,
    InvalidaOuJaUtilizada = 2
}

public sealed record ConfirmacaoCallbackEmitida(
    string Token,
    string AcaoControle,
    DateTimeOffset CriadoEmUtc,
    DateTimeOffset ExpiraEmUtc);

/// <summary>
/// Gerencia confirmações recentes de uso único (validade de 60s) vinculadas a usuário, sessão e ação
/// para controles acionados via callback no Telegram (D10, D20).
/// </summary>
public sealed class GerenciadorConfirmacoesCallback
{
    private readonly IRelogio _relogio;
    private readonly TimeSpan _validade;
    private readonly object _trava = new();
    private readonly Dictionary<string, RegistroConfirmacao> _confirmacoes = new(StringComparer.Ordinal);

    public GerenciadorConfirmacoesCallback(IRelogio relogio, TimeSpan? validade = null)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        var prazo = validade ?? AvaliadorExpiracaoComandos.LimiteExpiracaoPadrao;
        if (prazo <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(validade), "A validade da confirmação deve ser positiva.");
        }

        _validade = prazo;
    }

    public ConfirmacaoCallbackEmitida GerarConfirmacao(
        long userId,
        Guid? sessaoAtivaId,
        long versaoSessao,
        string acaoControle)
    {
        if (userId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId), "O identificador do usuário deve ser positivo.");
        }

        if (string.IsNullOrWhiteSpace(acaoControle))
        {
            throw new ArgumentException("A ação de controle não pode ser vazia.", nameof(acaoControle));
        }

        var acaoNormalizada = SanitizadorLogSeguro.SanitizarTexto(acaoControle.Trim().ToLowerInvariant(), 32);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        var expira = agora.Add(_validade);

        lock (_trava)
        {
            LimparExpiradasOuConsumidasAntigas(agora);
            _confirmacoes[token] = new RegistroConfirmacao(
                Token: token,
                UserId: userId,
                SessaoAtivaId: sessaoAtivaId,
                VersaoSessao: versaoSessao,
                AcaoControle: acaoNormalizada,
                CriadoEmUtc: agora,
                ExpiraEmUtc: expira,
                Consumido: false);
        }

        return new ConfirmacaoCallbackEmitida(token, acaoNormalizada, agora, expira);
    }

    public (StatusConsumoConfirmacaoCallback Status, string? AcaoControle, TimeSpan? Atraso) TentarConsumirConfirmacao(
        string? token,
        string? acaoInformada,
        long userId,
        Guid? sessaoAtivaId,
        long versaoSessao)
    {
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(acaoInformada))
        {
            return (StatusConsumoConfirmacaoCallback.InvalidaOuJaUtilizada, null, null);
        }

        var tokenNormalizado = token.Trim().ToLowerInvariant();
        var acaoNormalizada = acaoInformada.Trim().ToLowerInvariant();
        var agora = _relogio.AgoraUtc.ToUniversalTime();

        lock (_trava)
        {
            if (!_confirmacoes.TryGetValue(tokenNormalizado, out var registro))
            {
                return (StatusConsumoConfirmacaoCallback.InvalidaOuJaUtilizada, null, null);
            }

            if (registro.Consumido)
            {
                return (StatusConsumoConfirmacaoCallback.InvalidaOuJaUtilizada, null, null);
            }

            if (registro.UserId != userId
                || registro.SessaoAtivaId != sessaoAtivaId
                || registro.VersaoSessao != versaoSessao
                || !string.Equals(registro.AcaoControle, acaoNormalizada, StringComparison.Ordinal))
            {
                return (StatusConsumoConfirmacaoCallback.InvalidaOuJaUtilizada, null, null);
            }

            if (agora > registro.ExpiraEmUtc)
            {
                _confirmacoes[tokenNormalizado] = registro with { Consumido = true };
                var atraso = agora - registro.CriadoEmUtc;
                return (StatusConsumoConfirmacaoCallback.Expirada, registro.AcaoControle, atraso);
            }

            // Uso único garantido atomicamente antes de executar o controle.
            _confirmacoes[tokenNormalizado] = registro with { Consumido = true };
            return (StatusConsumoConfirmacaoCallback.Confirmada, registro.AcaoControle, agora - registro.CriadoEmUtc);
        }
    }

    public bool CancelarConfirmacao(
        string? token,
        long userId,
        Guid? sessaoAtivaId,
        long versaoSessao)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var tokenNormalizado = token.Trim().ToLowerInvariant();
        lock (_trava)
        {
            if (!_confirmacoes.TryGetValue(tokenNormalizado, out var registro) || registro.Consumido)
            {
                return false;
            }

            if (registro.UserId != userId
                || registro.SessaoAtivaId != sessaoAtivaId
                || registro.VersaoSessao != versaoSessao)
            {
                return false;
            }

            _confirmacoes[tokenNormalizado] = registro with { Consumido = true };
            return true;
        }
    }

    private void LimparExpiradasOuConsumidasAntigas(DateTimeOffset agora)
    {
        if (_confirmacoes.Count < 64)
        {
            return;
        }

        var remover = _confirmacoes
            .Where(kv => kv.Value.Consumido || agora > kv.Value.ExpiraEmUtc.AddMinutes(5))
            .Select(kv => kv.Key)
            .ToArray();

        foreach (var chave in remover)
        {
            _confirmacoes.Remove(chave);
        }
    }

    private sealed record RegistroConfirmacao(
        string Token,
        long UserId,
        Guid? SessaoAtivaId,
        long VersaoSessao,
        string AcaoControle,
        DateTimeOffset CriadoEmUtc,
        DateTimeOffset ExpiraEmUtc,
        bool Consumido);
}
