using NotebookBot.Core.Telegram.Painel;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Processa callbacks autorizados: navegação do painel fixado e legado, geração/consumo/cancelamento
/// de confirmações de uso único (60s) e fallback para ações não reconhecidas.
/// </summary>
internal sealed class ProcessadorCallbacksTelegram
{
    private readonly IRelogio _relogio;
    private readonly ITransporteTelegram _transporte;
    private readonly AvaliadorExpiracaoComandos _avaliadorExpiracao;
    private readonly RoteadorComandosTelegram _roteador;
    private readonly GerenciadorConfirmacoesCallback _confirmacoesCallback;
    private readonly AutorizadorAtualizacoesTelegram _autorizador;
    private readonly ProcessadorNavegacaoPainelCallback _navegacaoPainel;
    private readonly EnviadorMidiaTelegram _enviadorMidia;
    private readonly Action<string> _emitirLogSeguro;

    public ProcessadorCallbacksTelegram(
        IRelogio relogio,
        ITransporteTelegram transporte,
        AvaliadorExpiracaoComandos avaliadorExpiracao,
        RoteadorComandosTelegram roteador,
        GerenciadorConfirmacoesCallback confirmacoesCallback,
        AutorizadorAtualizacoesTelegram autorizador,
        PainelTelegram? painel,
        Action<string> emitirLogSeguro)
    {
        _relogio = relogio;
        _transporte = transporte;
        _avaliadorExpiracao = avaliadorExpiracao;
        _roteador = roteador;
        _confirmacoesCallback = confirmacoesCallback;
        _autorizador = autorizador;
        _navegacaoPainel = new ProcessadorNavegacaoPainelCallback(relogio, transporte, avaliadorExpiracao, painel, emitirLogSeguro);
        _enviadorMidia = new EnviadorMidiaTelegram(transporte, emitirLogSeguro);
        _emitirLogSeguro = emitirLogSeguro;
    }

    public async Task<ResultadoProcessamentoAtualizacao> ProcessarCallbackAutorizadoAsync(
        AtualizacaoTelegram atualizacao,
        long? botId,
        StatusVinculoTelegram status,
        string? token,
        IReadOnlyList<AgendamentoConfirmado> agendamentosAtuais,
        CancellationToken cancellationToken)
    {
        // Atalhos de leitura do painel Histórico (painel:midia:*): sem confirmação, usando o mesmo pipeline de /relatorio, /grafico e /exportar.
        if (RoteadorComandosTelegram.TentarExtrairMidiaPainelCallback(
            atualizacao.DadosCallback,
            out var textoMidiaPainel,
            out var comandoMidiaPainel))
        {
            return await ProcessarMidiaPainelAsync(
                atualizacao,
                token,
                textoMidiaPainel,
                comandoMidiaPainel,
                agendamentosAtuais,
                cancellationToken).ConfigureAwait(false);
        }

        // Cancelamento imediato de contagem regressiva de energia (sem segunda confirmação, como /cancelar).
        if (RoteadorComandosTelegram.TentarExtrairCancelarContagemCallback(atualizacao.DadosCallback, out var origemPainel))
        {
            var expiradoContagem = await VerificarExpiracaoExplicitaAsync(atualizacao, token, agendamentosAtuais, cancellationToken).ConfigureAwait(false);
            if (expiradoContagem is not null)
            {
                return expiradoContagem;
            }

            return await ProcessarCancelarContagemEnergiaAsync(
                atualizacao, botId, status, token, origemPainel, agendamentosAtuais, cancellationToken).ConfigureAwait(false);
        }

        // Botões do painel fixado (N8.5): navegação é leitura e edita a mesma mensagem; ações seguem para a confirmação.
        if (CallbacksPainelTelegram.EhCallbackPainel(atualizacao.DadosCallback)
            && !RoteadorComandosTelegram.TentarExtrairAcaoPainelCallback(atualizacao.DadosCallback, out _))
        {
            return await _navegacaoPainel.ProcessarNavegacaoPainelAsync(atualizacao, token, status, agendamentosAtuais, cancellationToken)
                .ConfigureAwait(false);
        }

        // Navegação em painel antigo é sempre permitida para o proprietário autenticado.
        if (RoteadorComandosTelegram.EhCallbackNavegacaoPainel(atualizacao.DadosCallback))
        {
            var respostaNav = await _roteador.ProcessarCallbackAsync(
                atualizacao.DadosCallback, status, agendamentosAtuais.Count, cancellationToken).ConfigureAwait(false);

            await _navegacaoPainel.ResponderCallbackEMensagemAsync(atualizacao, token, "Painel atualizado.", respostaNav, cancellationToken)
                .ConfigureAwait(false);

            return new ResultadoProcessamentoAtualizacao(true, false, respostaNav, null, agendamentosAtuais);
        }

        var expirado = await VerificarExpiracaoExplicitaAsync(atualizacao, token, agendamentosAtuais, cancellationToken).ConfigureAwait(false);
        if (expirado is not null)
        {
            return expirado;
        }

        // Controles por callback NUNCA executam diretamente: exigem confirmação recente de uso único (60s).
        if (RoteadorComandosTelegram.TentarExtrairAcaoDeControleCallback(atualizacao.DadosCallback, out var acaoControle))
        {
            return await ProcessarSolicitacaoControleCallbackAsync(
                atualizacao, botId, status, token, acaoControle, agendamentosAtuais, cancellationToken).ConfigureAwait(false);
        }

        if (RoteadorComandosTelegram.TentarExtrairConfirmacaoCallback(atualizacao.DadosCallback, out var tokenConfirmacao, out var acaoConfirmada))
        {
            return await ProcessarConfirmacaoCallbackAsync(
                atualizacao, botId, status, token, tokenConfirmacao, acaoConfirmada, agendamentosAtuais, cancellationToken).ConfigureAwait(false);
        }

        if (RoteadorComandosTelegram.TentarExtrairCancelamentoCallback(atualizacao.DadosCallback, out var tokenCancelamento))
        {
            return await ProcessarCancelamentoCallbackAsync(
                atualizacao, botId, status, token, tokenCancelamento, agendamentosAtuais, cancellationToken).ConfigureAwait(false);
        }

        var respostaDesconhecida = _roteador.ProcessarCallback(atualizacao.DadosCallback, status, agendamentosAtuais.Count);
        await _navegacaoPainel.ResponderCallbackEMensagemAsync(atualizacao, token, "Ação não reconhecida.", respostaDesconhecida, cancellationToken)
            .ConfigureAwait(false);

        return new ResultadoProcessamentoAtualizacao(true, false, respostaDesconhecida, null, agendamentosAtuais);
    }

    private async Task<ResultadoProcessamentoAtualizacao?> VerificarExpiracaoExplicitaAsync(
        AtualizacaoTelegram atualizacao,
        string? token,
        IReadOnlyList<AgendamentoConfirmado> agendamentosAtuais,
        CancellationToken cancellationToken)
    {
        if (!atualizacao.EnviadoEmUtc.HasValue)
        {
            return null;
        }

        var atrasoExplicito = _relogio.AgoraUtc.ToUniversalTime() - atualizacao.EnviadoEmUtc.Value.ToUniversalTime();
        if (atrasoExplicito <= _avaliadorExpiracao.LimiteExpiracao)
        {
            return null;
        }

        const string avisoExpirado =
            "Ação de botão expirada (> 60s) e descartada. Agendamentos confirmados permanecem preservados.";

        var ehPromptConfirmacao = RoteadorComandosTelegram.TentarExtrairConfirmacaoCallback(atualizacao.DadosCallback, out _, out _)
            || RoteadorComandosTelegram.TentarExtrairCancelamentoCallback(atualizacao.DadosCallback, out _);

        if (ehPromptConfirmacao)
        {
            await _navegacaoPainel.ResponderCallbackEEditarMensagemAsync(
                atualizacao, token, "Ação expirada (> 60s).", avisoExpirado, [], cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _navegacaoPainel.ResponderCallbackEMensagemAsync(
                atualizacao, token, "Ação expirada (> 60s).", avisoExpirado, cancellationToken).ConfigureAwait(false);
        }

        _emitirLogSeguro($"Callback Telegram '{RoteadorComandosTelegram.ObterCategoriaSeguraCallback(atualizacao.DadosCallback)}' descartado por expiração ({atrasoExplicito.TotalSeconds:0.0}s).");
        return new ResultadoProcessamentoAtualizacao(true, true, avisoExpirado, null, agendamentosAtuais);
    }

    private Task<ResultadoProcessamentoAtualizacao> ProcessarCancelarContagemEnergiaAsync(
        AtualizacaoTelegram atualizacao,
        long? botId,
        StatusVinculoTelegram status,
        string? token,
        bool origemPainel,
        IReadOnlyList<AgendamentoConfirmado> agendamentosAtuais,
        CancellationToken cancellationToken)
    {
        return _autorizador.ExecutarControleMutavelComProtecaoAsync(
            atualizacao,
            botId,
            status,
            token,
            "callback:cancelar_contagem",
            agendamentosAtuais,
            async () =>
            {
                var (cancelada, mensagemCancelamento) = _roteador.CancelarContagemEnergia();

                if (origemPainel)
                {
                    var atualizado = await _navegacaoPainel.AtualizarMenuPainelAsync(
                        atualizacao,
                        token,
                        MenuPainelTelegram.Energia,
                        status,
                        agendamentosAtuais,
                        mensagemCancelamento,
                        cancellationToken).ConfigureAwait(false);

                    if (!atualizado)
                    {
                        await _navegacaoPainel.ResponderCallbackEEditarMensagemAsync(
                            atualizacao,
                            token,
                            cancelada ? "Contagem cancelada." : "Nenhuma contagem ativa.",
                            mensagemCancelamento,
                            [],
                            cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    await _navegacaoPainel.ResponderCallbackEEditarMensagemAsync(
                        atualizacao,
                        token,
                        cancelada ? "Contagem cancelada." : "Nenhuma contagem ativa.",
                        mensagemCancelamento,
                        [],
                        cancellationToken).ConfigureAwait(false);
                }

                _emitirLogSeguro("Cancelamento de contagem de energia solicitado por botão inline processado.");
                return new ResultadoProcessamentoAtualizacao(true, false, mensagemCancelamento, null, agendamentosAtuais);
            },
            cancellationToken);
    }

    private Task<ResultadoProcessamentoAtualizacao> ProcessarSolicitacaoControleCallbackAsync(
        AtualizacaoTelegram atualizacao,
        long? botId,
        StatusVinculoTelegram status,
        string? token,
        string acaoControle,
        IReadOnlyList<AgendamentoConfirmado> agendamentosAtuais,
        CancellationToken cancellationToken)
    {
        var tipoControleSeguro = $"callback:controle:{RoteadorComandosTelegram.ObterNomeAcaoSeguraParaLog(acaoControle)}";
        return _autorizador.ExecutarControleMutavelComProtecaoAsync(
            atualizacao,
            botId,
            status,
            token,
            tipoControleSeguro,
            agendamentosAtuais,
            async () =>
            {
                var confirmacao = _confirmacoesCallback.GerarConfirmacao(
                    atualizacao.UserId, status.SessaoAtivaId, status.VersaoSessao, acaoControle);

                var rotuloAcao = RoteadorComandosTelegram.ObterRotuloAcaoControlePtBr(acaoControle);
                var avisoContextual = await _roteador.ObterAvisoContextualConfirmacaoAsync(acaoControle, cancellationToken)
                    .ConfigureAwait(false);
                var sufixoAviso = string.IsNullOrWhiteSpace(avisoContextual) ? string.Empty : $" {avisoContextual}";
                var textoConfirmacao = PainelTelegram.Limitar(
                    $"Confirmação necessária para '{rotuloAcao}'.{sufixoAviso} " +
                    $"Clique em Confirmar em até {_avaliadorExpiracao.LimiteExpiracao.TotalSeconds:0}s (uso único, sessão v{status.VersaoSessao}).");

                IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoes =
                [
                    [
                        new BotaoInlineTelegram("Confirmar ação", $"{RoteadorComandosTelegram.PrefixoConfirmacaoCallback}{confirmacao.Token}:{confirmacao.AcaoControle}"),
                        new BotaoInlineTelegram("Cancelar", $"{RoteadorComandosTelegram.PrefixoCancelamentoCallback}{confirmacao.Token}")
                    ]
                ];

                if (!string.IsNullOrWhiteSpace(token))
                {
                    await _navegacaoPainel.ResponderCallbackAsync(atualizacao, token, "Confirmação necessária (válida por 60s).", cancellationToken)
                        .ConfigureAwait(false);
                    await _transporte.EnviarMensagemComBotoesAsync(token, atualizacao.ChatId, textoConfirmacao, botoes, cancellationToken)
                        .ConfigureAwait(false);
                }

                return new ResultadoProcessamentoAtualizacao(true, false, textoConfirmacao, null, agendamentosAtuais);
            },
            cancellationToken);
    }

    private Task<ResultadoProcessamentoAtualizacao> ProcessarConfirmacaoCallbackAsync(
        AtualizacaoTelegram atualizacao,
        long? botId,
        StatusVinculoTelegram status,
        string? token,
        string tokenConfirmacao,
        string acaoConfirmada,
        IReadOnlyList<AgendamentoConfirmado> agendamentosAtuais,
        CancellationToken cancellationToken)
    {
        return _autorizador.ExecutarControleMutavelComProtecaoAsync(
            atualizacao,
            botId,
            status,
            token,
            "callback:confirmacao",
            agendamentosAtuais,
            async () =>
            {
                var (statusConfirmacao, acaoValidada, atraso) = _confirmacoesCallback.TentarConsumirConfirmacao(
                    tokenConfirmacao, acaoConfirmada, atualizacao.UserId, status.SessaoAtivaId, status.VersaoSessao);

                if (statusConfirmacao == StatusConsumoConfirmacaoCallback.Expirada)
                {
                    var segundos = atraso.HasValue ? Math.Ceiling(atraso.Value.TotalSeconds) : 61;
                    var avisoExpirado =
                        $"Confirmação de controle expirada ({segundos:0}s > {_avaliadorExpiracao.LimiteExpiracao.TotalSeconds:0}s) e descartada. " +
                        "Solicite a ação novamente. Agendamentos confirmados permanecem preservados.";

                    await _navegacaoPainel.ResponderCallbackEEditarMensagemAsync(
                        atualizacao, token, "Confirmação expirada (> 60s).", avisoExpirado, [], cancellationToken)
                        .ConfigureAwait(false);
                    _emitirLogSeguro($"Confirmação de callback '{RoteadorComandosTelegram.ObterNomeAcaoSeguraParaLog(acaoValidada)}' expirada após {segundos:0}s.");

                    return new ResultadoProcessamentoAtualizacao(true, true, avisoExpirado, null, agendamentosAtuais);
                }

                if (statusConfirmacao != StatusConsumoConfirmacaoCallback.Confirmada || acaoValidada is null)
                {
                    const string avisoInvalido =
                        "Confirmação inválida, já utilizada ou incompatível com a sessão/ação atual. Solicite a ação novamente.";

                    await _navegacaoPainel.ResponderCallbackEEditarMensagemAsync(
                        atualizacao, token, "Confirmação inválida ou já utilizada.", avisoInvalido, [], cancellationToken)
                        .ConfigureAwait(false);

                    return new ResultadoProcessamentoAtualizacao(true, false, avisoInvalido, null, agendamentosAtuais);
                }

                var resultadoControle = await _roteador.ExecutarControleConfirmadoAsync(
                    acaoValidada, status, agendamentosAtuais.Count, cancellationToken).ConfigureAwait(false);

                var ehContagemEnergiaAtiva = acaoValidada is "desligar_sistema" or "reiniciar_sistema"
                    && _roteador.PossuiContagemEnergiaAtiva();
                IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesResultado = ehContagemEnergiaAtiva
                    ? [[new BotaoInlineTelegram("⛔ Cancelar contagem", RoteadorComandosTelegram.CallbackCancelarContagem)]]
                    : [];

                await _navegacaoPainel.ResponderCallbackEEditarMensagemAsync(
                    atualizacao, token, "Controle confirmado.", resultadoControle, botoesResultado, cancellationToken)
                    .ConfigureAwait(false);
                _emitirLogSeguro($"Controle por callback '{RoteadorComandosTelegram.ObterNomeAcaoSeguraParaLog(acaoValidada)}' confirmado e processado.");

                return new ResultadoProcessamentoAtualizacao(true, false, resultadoControle, null, agendamentosAtuais);
            },
            cancellationToken);
    }

    private Task<ResultadoProcessamentoAtualizacao> ProcessarCancelamentoCallbackAsync(
        AtualizacaoTelegram atualizacao,
        long? botId,
        StatusVinculoTelegram status,
        string? token,
        string tokenCancelamento,
        IReadOnlyList<AgendamentoConfirmado> agendamentosAtuais,
        CancellationToken cancellationToken)
    {
        return _autorizador.ExecutarControleMutavelComProtecaoAsync(
            atualizacao,
            botId,
            status,
            token,
            "callback:cancelamento",
            agendamentosAtuais,
            async () =>
            {
                var cancelado = _confirmacoesCallback.CancelarConfirmacao(
                    tokenCancelamento, atualizacao.UserId, status.SessaoAtivaId, status.VersaoSessao);

                var msgCancelamento = cancelado
                    ? "Solicitação de controle cancelada."
                    : "Nenhuma confirmação pendente correspondente para cancelar.";

                await _navegacaoPainel.ResponderCallbackEEditarMensagemAsync(
                    atualizacao, token, cancelado ? "Cancelado." : "Nada para cancelar.", msgCancelamento, [], cancellationToken)
                    .ConfigureAwait(false);

                return new ResultadoProcessamentoAtualizacao(true, false, msgCancelamento, null, agendamentosAtuais);
            },
            cancellationToken);
    }

    private async Task<ResultadoProcessamentoAtualizacao> ProcessarMidiaPainelAsync(
        AtualizacaoTelegram atualizacao,
        string? token,
        string textoCompleto,
        string comandoNormalizado,
        IReadOnlyList<AgendamentoConfirmado> agendamentosAtuais,
        CancellationToken cancellationToken)
    {
        if (atualizacao.EnviadoEmUtc.HasValue)
        {
            var atraso = _relogio.AgoraUtc.ToUniversalTime() - atualizacao.EnviadoEmUtc.Value.ToUniversalTime();
            if (atraso > _avaliadorExpiracao.LimiteExpiracao)
            {
                var avisoExpirado =
                    $"Solicitação por botão expirada ({atraso.TotalSeconds:0}s > {_avaliadorExpiracao.LimiteExpiracao.TotalSeconds:0}s) e descartada. " +
                    "Toque no botão novamente para executar com a sessão atual.";
                await _navegacaoPainel.ResponderCallbackEMensagemAsync(atualizacao, token, "Ação expirada (> 60s).", avisoExpirado, cancellationToken)
                    .ConfigureAwait(false);
                _emitirLogSeguro($"Callback de mídia do painel descartado por expiração ({atraso.TotalSeconds:0.0}s).");

                return new ResultadoProcessamentoAtualizacao(
                    Autorizada: true,
                    DescartadaPorExpiracao: true,
                    RespostaEnviadaPtBr: avisoExpirado,
                    TentativaNaoAutorizada: null,
                    AgendamentosPreservados: agendamentosAtuais);
            }
        }

        var respostaMidia = await _roteador.ProcessarComandoHistoricoAsync(
            textoCompleto,
            comandoNormalizado,
            cancellationToken).ConfigureAwait(false);

        var relatoEnvio = await _enviadorMidia.EnviarRespostaMidiaAsync(atualizacao.ChatId, token, respostaMidia, cancellationToken)
            .ConfigureAwait(false);

        await _navegacaoPainel.ResponderCallbackAsync(atualizacao, token, "Histórico enviado.", cancellationToken)
            .ConfigureAwait(false);

        return new ResultadoProcessamentoAtualizacao(
            Autorizada: true,
            DescartadaPorExpiracao: false,
            RespostaEnviadaPtBr: relatoEnvio,
            TentativaNaoAutorizada: null,
            AgendamentosPreservados: agendamentosAtuais);
    }
}
