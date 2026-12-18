using System.Globalization;
using NotebookBot.Core.Telegram.Painel;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Trata navegação de botões do painel fixado e respostas auxiliares de callback/aviso de botão expirado.
/// </summary>
internal sealed class ProcessadorNavegacaoPainelCallback
{
    private readonly IRelogio _relogio;
    private readonly ITransporteTelegram _transporte;
    private readonly AvaliadorExpiracaoComandos _avaliadorExpiracao;
    private readonly PainelTelegram? _painel;
    private readonly Action<string> _emitirLogSeguro;

    public ProcessadorNavegacaoPainelCallback(
        IRelogio relogio,
        ITransporteTelegram transporte,
        AvaliadorExpiracaoComandos avaliadorExpiracao,
        PainelTelegram? painel,
        Action<string> emitirLogSeguro)
    {
        _relogio = relogio;
        _transporte = transporte;
        _avaliadorExpiracao = avaliadorExpiracao;
        _painel = painel;
        _emitirLogSeguro = emitirLogSeguro;
    }

    public async Task<ResultadoProcessamentoAtualizacao> ProcessarNavegacaoPainelAsync(
        AtualizacaoTelegram atualizacao,
        string? token,
        StatusVinculoTelegram status,
        IReadOnlyList<AgendamentoConfirmado> agendamentosAtuais,
        CancellationToken cancellationToken)
    {
        // Mesma regra D20 dos demais callbacks: um clique com horário explícito vencido não executa nada.
        if (atualizacao.EnviadoEmUtc.HasValue)
        {
            var atraso = _relogio.AgoraUtc.ToUniversalTime() - atualizacao.EnviadoEmUtc.Value.ToUniversalTime();
            if (atraso > _avaliadorExpiracao.LimiteExpiracao)
            {
                var avisoExpirado = MontarAvisoBotaoExpirado(atualizacao, atraso);
                await ResponderCallbackAsync(atualizacao, token, "Ação expirada (> 60s).", cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(token))
                {
                    await _transporte.EnviarMensagemAsync(token, atualizacao.ChatId, avisoExpirado, cancellationToken)
                        .ConfigureAwait(false);
                }

                _emitirLogSeguro($"Callback do painel descartado por expiração ({atraso.TotalSeconds:0.0}s).");

                return new ResultadoProcessamentoAtualizacao(
                    Autorizada: true,
                    DescartadaPorExpiracao: true,
                    RespostaEnviadaPtBr: avisoExpirado,
                    TentativaNaoAutorizada: null,
                    AgendamentosPreservados: agendamentosAtuais);
            }
        }

        string texto;
        if (!CallbacksPainelTelegram.TentarExtrairMenu(atualizacao.DadosCallback, out var menu))
        {
            texto = "Ação de botão não reconhecida na versão atual.";
            await ResponderCallbackAsync(atualizacao, token, "Ação não reconhecida.", cancellationToken).ConfigureAwait(false);
        }
        else if (_painel is null || string.IsNullOrWhiteSpace(token))
        {
            texto = "Painel não configurado neste serviço. Nada foi alterado.";
            await ResponderCallbackAsync(atualizacao, token, "Painel indisponível.", cancellationToken).ConfigureAwait(false);
        }
        else
        {
            texto = await _painel.NavegarAsync(
                token,
                atualizacao.ChatId,
                atualizacao.MensagemId,
                menu,
                status,
                agendamentosAtuais.Count,
                cancellationToken).ConfigureAwait(false);
            await ResponderCallbackAsync(atualizacao, token, "Painel atualizado.", cancellationToken).ConfigureAwait(false);
        }

        return new ResultadoProcessamentoAtualizacao(
            Autorizada: true,
            DescartadaPorExpiracao: false,
            RespostaEnviadaPtBr: texto,
            TentativaNaoAutorizada: null,
            AgendamentosPreservados: agendamentosAtuais);
    }

    public async Task ResponderCallbackAsync(
        AtualizacaoTelegram atualizacao,
        string? token,
        string textoAvisoPtBr,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(atualizacao.CallbackId))
        {
            return;
        }

        await _transporte.ResponderCallbackAsync(token, atualizacao.CallbackId, textoAvisoPtBr, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task ResponderCallbackEMensagemAsync(
        AtualizacaoTelegram atualizacao,
        string? token,
        string textoAvisoCallbackPtBr,
        string mensagemPtBr,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(atualizacao.CallbackId))
        {
            await _transporte.ResponderCallbackAsync(
                token,
                atualizacao.CallbackId,
                textoAvisoCallbackPtBr,
                cancellationToken).ConfigureAwait(false);
        }

        await _transporte.EnviarMensagemAsync(token, atualizacao.ChatId, mensagemPtBr, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task ResponderCallbackEEditarMensagemAsync(
        AtualizacaoTelegram atualizacao,
        string? token,
        string textoAvisoCallbackPtBr,
        string mensagemPtBr,
        IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>>? botoesInline = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(atualizacao.CallbackId))
        {
            await _transporte.ResponderCallbackAsync(
                token,
                atualizacao.CallbackId,
                textoAvisoCallbackPtBr,
                cancellationToken).ConfigureAwait(false);
        }

        var textoLimitado = PainelTelegram.Limitar(mensagemPtBr);
        var botoes = botoesInline ?? [];

        if (atualizacao.MensagemId is > 0)
        {
            try
            {
                await _transporte.EditarMensagemComBotoesAsync(
                    token,
                    atualizacao.ChatId,
                    atualizacao.MensagemId.Value,
                    textoLimitado,
                    botoes,
                    cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (MensagemTelegramInexistenteException)
            {
                _emitirLogSeguro("Mensagem de confirmação não existe mais no chat; enviando resultado em nova mensagem.");
            }
        }

        if (botoes.Count > 0)
        {
            await _transporte.EnviarMensagemComBotoesAsync(
                token,
                atualizacao.ChatId,
                textoLimitado,
                botoes,
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _transporte.EnviarMensagemAsync(
                token,
                atualizacao.ChatId,
                textoLimitado,
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<bool> AtualizarMenuPainelAsync(
        AtualizacaoTelegram atualizacao,
        string? token,
        MenuPainelTelegram menu,
        StatusVinculoTelegram status,
        IReadOnlyList<AgendamentoConfirmado> agendamentosAtuais,
        string textoAvisoCallbackPtBr,
        CancellationToken cancellationToken = default)
    {
        if (_painel is null || string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        await _painel.NavegarAsync(
            token,
            atualizacao.ChatId,
            atualizacao.MensagemId,
            menu,
            status,
            agendamentosAtuais.Count,
            cancellationToken).ConfigureAwait(false);

        await ResponderCallbackAsync(atualizacao, token, textoAvisoCallbackPtBr, cancellationToken)
            .ConfigureAwait(false);
        return true;
    }

    private static string MontarAvisoBotaoExpirado(AtualizacaoTelegram atualizacao, TimeSpan atraso)
    {
        var pedido = RoteadorComandosTelegram.ObterCategoriaSeguraCallback(atualizacao.DadosCallback) switch
        {
            var controle when controle.StartsWith("callback:controle:", StringComparison.Ordinal) =>
                RoteadorComandosTelegram.ObterRotuloAcaoControlePtBr(controle["callback:controle:".Length..]),
            _ => "botão do painel"
        };
        var enviado = atualizacao.EnviadoEmUtc!.Value.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        return "Comando expirado (> 60s).\n" +
               $"Pedido: {pedido} (enviado às {enviado}).\n" +
               $"Motivo: recebido com {Math.Ceiling(atraso.TotalSeconds):0}s de atraso (limite de 60s).\n" +
               "Nenhuma ação foi executada.\n" +
               "Agendamentos confirmados permanecem preservados.";
    }
}
