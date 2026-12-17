using System.Globalization;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram.Painel;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Processa comandos de texto autorizados: validação D20, /painel, histórico com mídia,
/// /tarifa, comandos mutáveis (com confirmação para ações críticas) e comandos de leitura.
/// </summary>
internal sealed class ProcessadorMensagensTextoTelegram
{
    private readonly ITransporteTelegram _transporte;
    private readonly AvaliadorExpiracaoComandos _avaliadorExpiracao;
    private readonly RoteadorComandosTelegram _roteador;
    private readonly GerenciadorConfirmacoesCallback _confirmacoesCallback;
    private readonly AutorizadorAtualizacoesTelegram _autorizador;
    private readonly EnviadorMidiaTelegram _enviadorMidia;
    private readonly PainelTelegram? _painel;
    private readonly Action<string> _emitirLogSeguro;

    public ProcessadorMensagensTextoTelegram(
        ITransporteTelegram transporte,
        AvaliadorExpiracaoComandos avaliadorExpiracao,
        RoteadorComandosTelegram roteador,
        GerenciadorConfirmacoesCallback confirmacoesCallback,
        AutorizadorAtualizacoesTelegram autorizador,
        PainelTelegram? painel,
        Action<string> emitirLogSeguro)
    {
        _transporte = transporte;
        _avaliadorExpiracao = avaliadorExpiracao;
        _roteador = roteador;
        _confirmacoesCallback = confirmacoesCallback;
        _autorizador = autorizador;
        _enviadorMidia = new EnviadorMidiaTelegram(transporte, emitirLogSeguro);
        _painel = painel;
        _emitirLogSeguro = emitirLogSeguro;
    }

    public async Task<ResultadoProcessamentoAtualizacao> ProcessarMensagemTextoAutorizadaAsync(
        AtualizacaoTelegram atualizacao,
        long? botId,
        StatusVinculoTelegram status,
        string? token,
        IReadOnlyList<AgendamentoConfirmado> agendamentosAtuais,
        CancellationToken cancellationToken)
    {
        var (descartado, agendamentosPreservados) = await AvaliarExpiracaoD20Async(
            atualizacao, token, agendamentosAtuais, cancellationToken).ConfigureAwait(false);
        if (descartado is not null)
        {
            return descartado;
        }

        var comandoNormalizado = ExtrairComandoNormalizado(atualizacao.TextoMensagem);

        var resultadoEspecial = await TentarProcessarComandoEspecialAsync(
            atualizacao, status, token, comandoNormalizado, agendamentosPreservados, cancellationToken).ConfigureAwait(false);
        if (resultadoEspecial is not null)
        {
            return resultadoEspecial;
        }

        if (RoteadorComandosTelegram.EhComandoTextoMutavel(comandoNormalizado))
        {
            return await ProcessarComandoTextoMutavelAsync(
                atualizacao, botId, status, token, comandoNormalizado, agendamentosPreservados, cancellationToken).ConfigureAwait(false);
        }

        return await ProcessarComandoLeituraAsync(
            atualizacao, status, token, comandoNormalizado, agendamentosPreservados, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ResultadoProcessamentoAtualizacao?> TentarProcessarComandoEspecialAsync(
        AtualizacaoTelegram atualizacao,
        StatusVinculoTelegram status,
        string? token,
        string comandoNormalizado,
        IReadOnlyList<AgendamentoConfirmado> agendamentosPreservados,
        CancellationToken cancellationToken)
    {
        // N8.5: /painel envia (ou edita) o painel fixado da conversa privada do dono.
        if (comandoNormalizado == "/painel")
        {
            var relatoPainel = _painel is null
                ? "Painel não configurado neste serviço. Nada foi enviado."
                : string.IsNullOrWhiteSpace(token)
                    ? "Nada foi enviado: o token do bot não está configurado neste serviço."
                    : await _painel.AbrirAsync(token, atualizacao.ChatId, status, agendamentosPreservados.Count, cancellationToken)
                        .ConfigureAwait(false);

            return CriarResultadoAutorizado(relatoPainel, agendamentosPreservados);
        }

        // N7.6: leitura do histórico (gráficos, relatório e exportação) passa pelas mesmas guardas acima e responde com mídia.
        if (RoteadorComandosTelegram.EhComandoHistorico(comandoNormalizado))
        {
            var respostaMidia = await _roteador.ProcessarComandoHistoricoAsync(
                atualizacao.TextoMensagem, comandoNormalizado, cancellationToken).ConfigureAwait(false);

            var relatoEnvio = await _enviadorMidia.EnviarRespostaMidiaAsync(
                atualizacao.ChatId, token, respostaMidia, cancellationToken).ConfigureAwait(false);

            return CriarResultadoAutorizado(relatoEnvio, agendamentosPreservados);
        }

        // /tarifa: passa pelas mesmas guardas (dono, privado, 60 s) e responde como texto simples.
        if (RoteadorComandosTelegram.EhComandoTarifa(comandoNormalizado))
        {
            var textoTarifa = _roteador.ProcessarComandoTarifa(atualizacao.TextoMensagem);
            var relatoTarifa = await _enviadorMidia.EnviarRespostaMidiaAsync(
                atualizacao.ChatId, token, new RespostaMidiaTelegram(textoTarifa, []), cancellationToken).ConfigureAwait(false);

            return CriarResultadoAutorizado(relatoTarifa, agendamentosPreservados);
        }

        return null;
    }

    private async Task<ResultadoProcessamentoAtualizacao> ProcessarComandoLeituraAsync(
        AtualizacaoTelegram atualizacao,
        StatusVinculoTelegram status,
        string? token,
        string comandoNormalizado,
        IReadOnlyList<AgendamentoConfirmado> agendamentosPreservados,
        CancellationToken cancellationToken)
    {
        var respostaTexto = await _roteador.ProcessarComandoAsync(
            comandoNormalizado, status, agendamentosPreservados.Count, cancellationToken).ConfigureAwait(false);

        if (comandoNormalizado == "/status" && _painel is not null && !string.IsNullOrWhiteSpace(token))
        {
            await _painel.EnviarResumoStatusComBotoesAsync(token, atualizacao.ChatId, respostaTexto, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            await EnviarRespostaMensagemAsync(atualizacao.ChatId, token, respostaTexto, cancellationToken)
                .ConfigureAwait(false);
        }

        return CriarResultadoAutorizado(respostaTexto, agendamentosPreservados);
    }

    private async Task<(ResultadoProcessamentoAtualizacao? Descartado, IReadOnlyList<AgendamentoConfirmado> AgendamentosPreservados)> AvaliarExpiracaoD20Async(
        AtualizacaoTelegram atualizacao,
        string? token,
        IReadOnlyList<AgendamentoConfirmado> agendamentosAtuais,
        CancellationToken cancellationToken)
    {
        var nomeComando = ExtrairNomeParaD20(atualizacao);
        if (!atualizacao.EnviadoEmUtc.HasValue)
        {
            const string avisoSemData =
                "Não foi possível confirmar o horário de envio do comando; ação descartada pela regra D20. Agendamentos confirmados permanecem preservados.";

            await EnviarRespostaMensagemAsync(atualizacao.ChatId, token, avisoSemData, cancellationToken).ConfigureAwait(false);
            _emitirLogSeguro($"Comando Telegram '{SanitizadorLogSeguro.SanitizarTexto(nomeComando, 64)}' descartado pela regra D20 por ausência de timestamp.");

            return (new ResultadoProcessamentoAtualizacao(true, true, avisoSemData, null, agendamentosAtuais), agendamentosAtuais);
        }

        var identidadeComando = new IdentidadeComando(
            atualizacao.AtualizacaoId.ToString(CultureInfo.InvariantCulture),
            nomeComando,
            atualizacao.UserId,
            atualizacao.EnviadoEmUtc.Value);

        var avaliacaoD20 = _avaliadorExpiracao.AvaliarComando(identidadeComando, agendamentosAtuais);
        if (avaliacaoD20.DescartadoPorExpiracao)
        {
            var aviso = avaliacaoD20.MensagemAvisoUsuario
                ?? "Comando expirado (> 60s) e descartado. Agendamentos confirmados permanecem preservados.";

            await EnviarRespostaMensagemAsync(atualizacao.ChatId, token, aviso, cancellationToken).ConfigureAwait(false);
            _emitirLogSeguro($"Comando Telegram '{SanitizadorLogSeguro.SanitizarTexto(nomeComando, 64)}' descartado pela regra D20 (atraso {avaliacaoD20.Atraso.TotalSeconds:0.0}s).");

            return (new ResultadoProcessamentoAtualizacao(true, true, aviso, null, avaliacaoD20.AgendamentosPreservados), avaliacaoD20.AgendamentosPreservados);
        }

        return (null, avaliacaoD20.AgendamentosPreservados);
    }

    private Task<ResultadoProcessamentoAtualizacao> ProcessarComandoTextoMutavelAsync(
        AtualizacaoTelegram atualizacao,
        long? botId,
        StatusVinculoTelegram status,
        string? token,
        string comandoNormalizado,
        IReadOnlyList<AgendamentoConfirmado> agendamentosPreservados,
        CancellationToken cancellationToken)
    {
        return _autorizador.ExecutarControleMutavelComProtecaoAsync(
            atualizacao,
            botId,
            status,
            token,
            RoteadorComandosTelegram.ObterNomeComandoSeguroParaLog(atualizacao.TextoMensagem),
            agendamentosPreservados,
            async () =>
            {
                string? acaoCritica = null;
                string? avisoAgendamento = null;
                var preparoAgendamento = await _roteador.PrepararConfirmacaoAgendamentoAsync(
                    atualizacao.TextoMensagem, comandoNormalizado, atualizacao.UserId, cancellationToken).ConfigureAwait(false);

                if (preparoAgendamento is not null)
                {
                    if (preparoAgendamento.AcaoControle is null)
                    {
                        await EnviarRespostaMensagemAsync(atualizacao.ChatId, token, preparoAgendamento.MensagemPtBr, cancellationToken)
                            .ConfigureAwait(false);
                        return CriarResultadoAutorizado(preparoAgendamento.MensagemPtBr, agendamentosPreservados);
                    }

                    acaoCritica = preparoAgendamento.AcaoControle;
                    avisoAgendamento = preparoAgendamento.MensagemPtBr;
                }
                else if (RoteadorComandosTelegram.TentarObterAcaoCriticaPorTextoCompleto(atualizacao.TextoMensagem, comandoNormalizado, out var acaoPorTexto))
                {
                    acaoCritica = acaoPorTexto;
                }

                if (acaoCritica is not null)
                {
                    return await EnviarSolicitacaoConfirmacaoTextoAsync(
                        atualizacao, status, token, acaoCritica, avisoAgendamento, agendamentosPreservados, cancellationToken)
                        .ConfigureAwait(false);
                }

                var respostaMutavel = await _roteador.ProcessarComandoTextoAsync(
                    atualizacao.TextoMensagem, comandoNormalizado, status, agendamentosPreservados.Count, cancellationToken)
                    .ConfigureAwait(false);

                await EnviarRespostaMensagemAsync(atualizacao.ChatId, token, respostaMutavel, cancellationToken).ConfigureAwait(false);
                return CriarResultadoAutorizado(respostaMutavel, agendamentosPreservados);
            },
            cancellationToken);
    }

    private async Task<ResultadoProcessamentoAtualizacao> EnviarSolicitacaoConfirmacaoTextoAsync(
        AtualizacaoTelegram atualizacao,
        StatusVinculoTelegram status,
        string? token,
        string acaoCritica,
        string? avisoAgendamento,
        IReadOnlyList<AgendamentoConfirmado> agendamentosPreservados,
        CancellationToken cancellationToken)
    {
        var confirmacao = _confirmacoesCallback.GerarConfirmacao(
            atualizacao.UserId, status.SessaoAtivaId, status.VersaoSessao, acaoCritica);

        var rotuloAcao = RoteadorComandosTelegram.ObterRotuloAcaoControlePtBr(acaoCritica);
        var avisoContextual = avisoAgendamento
            ?? await _roteador.ObterAvisoContextualConfirmacaoAsync(acaoCritica, cancellationToken).ConfigureAwait(false);
        var sufixoAviso = string.IsNullOrWhiteSpace(avisoContextual) ? string.Empty : $" {avisoContextual}";
        var textoConfirmacao =
            $"Confirmação necessária para '{rotuloAcao}'.{sufixoAviso} " +
            $"Clique em Confirmar em até {_avaliadorExpiracao.LimiteExpiracao.TotalSeconds:0}s (uso único, sessão v{status.VersaoSessao}).";

        IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoes =
        [
            [
                new BotaoInlineTelegram("Confirmar ação", $"{RoteadorComandosTelegram.PrefixoConfirmacaoCallback}{confirmacao.Token}:{confirmacao.AcaoControle}"),
                new BotaoInlineTelegram("Cancelar", $"{RoteadorComandosTelegram.PrefixoCancelamentoCallback}{confirmacao.Token}")
            ]
        ];

        if (!string.IsNullOrWhiteSpace(token))
        {
            await _transporte.EnviarMensagemComBotoesAsync(token, atualizacao.ChatId, textoConfirmacao, botoes, cancellationToken)
                .ConfigureAwait(false);
        }

        return CriarResultadoAutorizado(textoConfirmacao, agendamentosPreservados);
    }

    private async Task EnviarRespostaMensagemAsync(long chatId, string? token, string mensagemPtBr, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(token))
        {
            await _transporte.EnviarMensagemAsync(token, chatId, mensagemPtBr, cancellationToken).ConfigureAwait(false);
        }
    }

    private static ResultadoProcessamentoAtualizacao CriarResultadoAutorizado(
        string respostaPtBr, IReadOnlyList<AgendamentoConfirmado> agendamentosPreservados) =>
        new(Autorizada: true, DescartadaPorExpiracao: false, RespostaEnviadaPtBr: respostaPtBr, TentativaNaoAutorizada: null, AgendamentosPreservados: agendamentosPreservados);

    private static string ExtrairComandoNormalizado(string? textoMensagem)
    {
        if (string.IsNullOrWhiteSpace(textoMensagem))
        {
            return string.Empty;
        }

        var primeiroToken = textoMensagem.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)[0];
        return AutorizadorAtualizacoesTelegram.NormalizarCabecalhoComando(primeiroToken);
    }

    private static string ExtrairNomeParaD20(AtualizacaoTelegram atualizacao) =>
        atualizacao.Tipo == TipoAtualizacaoTelegram.CallbackQuery
            ? RoteadorComandosTelegram.ObterCategoriaSeguraCallback(atualizacao.DadosCallback)
            : RoteadorComandosTelegram.ObterNomeComandoSeguroParaLog(atualizacao.TextoMensagem);
}
