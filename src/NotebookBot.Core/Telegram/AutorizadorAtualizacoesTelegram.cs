using System.Globalization;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Guarda de autorização (chat privado e proprietário vinculado), fluxo de vínculo sem auto-vínculo
/// e proteção durável pré-efeito por (BotId, UpdateId) para controles mutáveis.
/// </summary>
internal sealed class AutorizadorAtualizacoesTelegram
{
    private readonly IRelogio _relogio;
    private readonly ITransporteTelegram _transporte;
    private readonly GerenciadorVinculoTelegram _gerenciadorVinculo;
    private readonly IRepositorioControleUpdatesTelegram _repositorioControles;
    private readonly Action<string> _emitirLogSeguro;

    public AutorizadorAtualizacoesTelegram(
        IRelogio relogio,
        ITransporteTelegram transporte,
        GerenciadorVinculoTelegram gerenciadorVinculo,
        IRepositorioControleUpdatesTelegram repositorioControles,
        Action<string> emitirLogSeguro)
    {
        _relogio = relogio;
        _transporte = transporte;
        _gerenciadorVinculo = gerenciadorVinculo;
        _repositorioControles = repositorioControles;
        _emitirLogSeguro = emitirLogSeguro;
    }

    /// <summary>
    /// Executa os passos 1 a 3 do pipeline: bloqueio de chat não privado, fluxo de vínculo (/start ou /vincular)
    /// e verificação de proprietário vinculado. Retorna <c>null</c> quando a atualização está autorizada a prosseguir.
    /// </summary>
    public async Task<ResultadoProcessamentoAtualizacao?> ValidarAcessoOuTratarVinculoAsync(
        AtualizacaoTelegram atualizacao,
        StatusVinculoTelegram status,
        string? token,
        IReadOnlyList<AgendamentoConfirmado> agendamentosVazios,
        CancellationToken cancellationToken)
    {
        // 1. Rejeita estritamente grupos, supergrupos e canais (D10, D14, D16).
        if (atualizacao.TipoChat != TipoChatTelegram.Privado)
        {
            var tentativaGrupo = await RegistrarENotificarNaoAutorizadaAsync(
                atualizacao,
                status.ProprietarioUserId,
                token,
                $"Tentativa em chat não privado ({atualizacao.TipoChat}) pelo usuário {atualizacao.UserId} bloqueada.",
                cancellationToken).ConfigureAwait(false);

            return new ResultadoProcessamentoAtualizacao(
                Autorizada: false,
                DescartadaPorExpiracao: false,
                RespostaEnviadaPtBr: null,
                TentativaNaoAutorizada: tentativaGrupo,
                AgendamentosPreservados: agendamentosVazios);
        }

        // 2. Fluxo de vínculo (/start ou /vincular) em chat privado, sem auto-vínculo.
        if (atualizacao.Tipo == TipoAtualizacaoTelegram.Mensagem
            && TentarExtrairComandoVinculo(atualizacao.TextoMensagem, out var codigoVinculo))
        {
            return await ProcessarComandoVinculoAsync(
                atualizacao,
                codigoVinculo,
                status,
                token,
                agendamentosVazios,
                cancellationToken).ConfigureAwait(false);
        }

        // 3. Guarda de autorização: apenas proprietário vinculado em chat privado.
        if (!status.PossuiProprietarioVinculado
            || !status.ProprietarioUserId.HasValue
            || atualizacao.UserId != status.ProprietarioUserId.Value
            || atualizacao.ChatId != status.ProprietarioUserId.Value)
        {
            var motivo = status.PossuiProprietarioVinculado
                ? $"Tentativa não autorizada do usuário {atualizacao.UserId} ({atualizacao.Tipo}) rejeitada."
                : $"Contato antes do vínculo local pelo usuário {atualizacao.UserId} rejeitado.";

            var tentativa = await RegistrarENotificarNaoAutorizadaAsync(
                atualizacao,
                status.ProprietarioUserId,
                token,
                motivo,
                cancellationToken).ConfigureAwait(false);

            return new ResultadoProcessamentoAtualizacao(
                Autorizada: false,
                DescartadaPorExpiracao: false,
                RespostaEnviadaPtBr: null,
                TentativaNaoAutorizada: tentativa,
                AgendamentosPreservados: agendamentosVazios);
        }

        return null;
    }

    public async Task<ResultadoProcessamentoAtualizacao> ExecutarControleMutavelComProtecaoAsync(
        AtualizacaoTelegram atualizacao,
        long? botId,
        StatusVinculoTelegram status,
        string? token,
        string tipoControleSeguro,
        IReadOnlyList<AgendamentoConfirmado> agendamentosAtuais,
        Func<Task<ResultadoProcessamentoAtualizacao>> executarEfeitoAsync,
        CancellationToken cancellationToken)
    {
        var botIdEfetivo = botId ?? status.BotId;
        if ((!botIdEfetivo.HasValue || botIdEfetivo.Value <= 0) && !string.IsNullOrWhiteSpace(token))
        {
            var identidade = await _transporte.ObterIdentidadeBotAsync(token, cancellationToken).ConfigureAwait(false);
            botIdEfetivo = identidade.BotId;
        }

        if (!botIdEfetivo.HasValue || botIdEfetivo.Value <= 0)
        {
            throw new InvalidOperationException(
                "Não foi possível identificar o BotId para proteção durável do controle mutável (falha fechada).");
        }

        var decisao = await _repositorioControles.TentarIniciarControleAsync(
            botIdEfetivo.Value,
            atualizacao.AtualizacaoId,
            tipoControleSeguro,
            _relogio.AgoraUtc,
            cancellationToken).ConfigureAwait(false);

        if (decisao == DecisaoInicioControleUpdate.BloquearResultadoIncerto)
        {
            const string avisoIncerto =
                "Retomada após falha: este controle já teve execução iniciada com resultado incerto e não foi reexecutado por segurança. Solicite novamente se necessário.";

            _emitirLogSeguro(
                $"Retomada com resultado incerto para atualização {atualizacao.AtualizacaoId} (BotId={botIdEfetivo.Value}, Tipo={tipoControleSeguro}): controle mutável não reexecutado.");

            if (!string.IsNullOrWhiteSpace(token))
            {
                await _transporte.EnviarMensagemAsync(token, atualizacao.ChatId, avisoIncerto, cancellationToken)
                    .ConfigureAwait(false);
            }

            return new ResultadoProcessamentoAtualizacao(
                Autorizada: true,
                DescartadaPorExpiracao: false,
                RespostaEnviadaPtBr: avisoIncerto,
                TentativaNaoAutorizada: null,
                AgendamentosPreservados: agendamentosAtuais,
                RetomadoSemReexecutar: true,
                ResultadoIncerto: true);
        }

        if (decisao == DecisaoInicioControleUpdate.BloquearJaConcluido)
        {
            _emitirLogSeguro(
                $"Atualização {atualizacao.AtualizacaoId} (BotId={botIdEfetivo.Value}, Tipo={tipoControleSeguro}) já concluída anteriormente: controle mutável não reexecutado.");

            return new ResultadoProcessamentoAtualizacao(
                Autorizada: true,
                DescartadaPorExpiracao: false,
                RespostaEnviadaPtBr: null,
                TentativaNaoAutorizada: null,
                AgendamentosPreservados: agendamentosAtuais,
                RetomadoSemReexecutar: true,
                ResultadoIncerto: false);
        }

        var resultado = await executarEfeitoAsync().ConfigureAwait(false);

        await _repositorioControles.MarcarControleConcluidoAsync(
            botIdEfetivo.Value,
            atualizacao.AtualizacaoId,
            _relogio.AgoraUtc,
            CancellationToken.None).ConfigureAwait(false);

        return resultado;
    }

    internal static string NormalizarCabecalhoComando(string token)
    {
        var semBot = token.Split('@', 2)[0];
        return semBot.Trim().ToLowerInvariant();
    }

    private async Task<ResultadoProcessamentoAtualizacao> ProcessarComandoVinculoAsync(
        AtualizacaoTelegram atualizacao,
        string? codigoVinculo,
        StatusVinculoTelegram status,
        string? token,
        IReadOnlyList<AgendamentoConfirmado> agendamentosAtuais,
        CancellationToken cancellationToken)
    {
        var ehProprietarioAtual = status.PossuiProprietarioVinculado
            && status.ProprietarioUserId == atualizacao.UserId;

        if (string.IsNullOrWhiteSpace(codigoVinculo))
        {
            if (status.PossuiProprietarioVinculado && !ehProprietarioAtual)
            {
                var tentativaSemCodigo = await RegistrarENotificarNaoAutorizadaAsync(
                    atualizacao,
                    status.ProprietarioUserId,
                    token,
                    $"Terceiro (ID {atualizacao.UserId}) enviou /start sem código válido.",
                    cancellationToken).ConfigureAwait(false);

                return new ResultadoProcessamentoAtualizacao(
                    Autorizada: false,
                    DescartadaPorExpiracao: false,
                    RespostaEnviadaPtBr: null,
                    TentativaNaoAutorizada: tentativaSemCodigo,
                    AgendamentosPreservados: agendamentosAtuais);
            }

            var (_, _, msgSemAutoVinculo) = _gerenciadorVinculo.ProcessarTentativaDesafioTelegram(atualizacao, null);
            if (!string.IsNullOrWhiteSpace(token))
            {
                await _transporte.EnviarMensagemAsync(token, atualizacao.ChatId, msgSemAutoVinculo, cancellationToken)
                    .ConfigureAwait(false);
            }

            return new ResultadoProcessamentoAtualizacao(
                Autorizada: ehProprietarioAtual,
                DescartadaPorExpiracao: false,
                RespostaEnviadaPtBr: msgSemAutoVinculo,
                TentativaNaoAutorizada: null,
                AgendamentosPreservados: agendamentosAtuais);
        }

        var (aceito, _, mensagemVinculo) = _gerenciadorVinculo.ProcessarTentativaDesafioTelegram(atualizacao, codigoVinculo);
        if (!aceito && status.PossuiProprietarioVinculado && !ehProprietarioAtual)
        {
            var tentativaCodigoInvalido = await RegistrarENotificarNaoAutorizadaAsync(
                atualizacao,
                status.ProprietarioUserId,
                token,
                $"Terceiro (ID {atualizacao.UserId}) tentou pareamento com código inválido ou expirado.",
                cancellationToken).ConfigureAwait(false);

            return new ResultadoProcessamentoAtualizacao(
                Autorizada: false,
                DescartadaPorExpiracao: false,
                RespostaEnviadaPtBr: null,
                TentativaNaoAutorizada: tentativaCodigoInvalido,
                AgendamentosPreservados: agendamentosAtuais);
        }

        _emitirLogSeguro(aceito
            ? $"Solicitação de pareamento validada para confirmação local (UserId={atualizacao.UserId}, UpdateId={atualizacao.AtualizacaoId})."
            : $"Tentativa de pareamento rejeitada (UserId={atualizacao.UserId}, UpdateId={atualizacao.AtualizacaoId}).");

        if (!string.IsNullOrWhiteSpace(token))
        {
            await _transporte.EnviarMensagemAsync(token, atualizacao.ChatId, mensagemVinculo, cancellationToken)
                .ConfigureAwait(false);
        }

        return new ResultadoProcessamentoAtualizacao(
            Autorizada: aceito || ehProprietarioAtual,
            DescartadaPorExpiracao: false,
            RespostaEnviadaPtBr: mensagemVinculo,
            TentativaNaoAutorizada: null,
            AgendamentosPreservados: agendamentosAtuais);
    }

    private async Task<TentativaNaoAutorizadaTelegram> RegistrarENotificarNaoAutorizadaAsync(
        AtualizacaoTelegram atualizacao,
        long? proprietarioUserId,
        string? token,
        string resumoSeguro,
        CancellationToken cancellationToken)
    {
        var tentativa = new TentativaNaoAutorizadaTelegram(
            OcorridoEmUtc: _relogio.AgoraUtc,
            UserId: atualizacao.UserId,
            ChatId: atualizacao.ChatId,
            TipoChat: atualizacao.TipoChat,
            TipoAtualizacao: atualizacao.Tipo,
            ResumoSeguro: SanitizadorLogSeguro.SanitizarTexto(resumoSeguro));

        await _gerenciadorVinculo.RegistrarTentativaNaoAutorizadaAsync(tentativa, cancellationToken)
            .ConfigureAwait(false);

        _emitirLogSeguro($"Tentativa Telegram não autorizada bloqueada (UserId={atualizacao.UserId}, Chat={atualizacao.TipoChat}, Tipo={atualizacao.Tipo}).");

        if (proprietarioUserId.HasValue && !string.IsNullOrWhiteSpace(token))
        {
            var pedido = atualizacao.Tipo == TipoAtualizacaoTelegram.CallbackQuery
                ? "um botão"
                : RoteadorComandosTelegram.ObterNomeComandoSeguroParaLog(atualizacao.TextoMensagem);
            pedido = pedido.StartsWith('/') ? pedido : "uma mensagem";
            var alertaDono =
                $"Alerta de segurança ({IdentidadeProduto.NomeProduto}): tentativa de acesso bloqueada.\n" +
                $"Um usuário não autorizado tentou {pedido}.\n" +
                $"ID remetente: {MascararIdRemetente(atualizacao.UserId)} (não é o proprietário)\n" +
                "Ação: comando ignorado e tentativa registrada.";

            await _transporte.EnviarMensagemAsync(token, proprietarioUserId.Value, alertaDono, cancellationToken)
                .ConfigureAwait(false);
        }

        return tentativa;
    }

    private static string MascararIdRemetente(long userId)
    {
        var texto = userId.ToString(CultureInfo.InvariantCulture);
        return texto.Length <= 6 ? texto : $"{texto[..4]}••••{texto[^2..]}";
    }

    private static bool TentarExtrairComandoVinculo(string? textoMensagem, out string? codigo)
    {
        codigo = null;
        if (string.IsNullOrWhiteSpace(textoMensagem))
        {
            return false;
        }

        var partes = textoMensagem.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (partes.Length == 0)
        {
            return false;
        }

        var comandoBase = NormalizarCabecalhoComando(partes[0]);
        if (comandoBase is not ("/start" or "/vincular"))
        {
            return false;
        }

        codigo = partes.Length > 1 ? partes[1] : null;
        return true;
    }
}
