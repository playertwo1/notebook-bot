using NotebookBot.Core.Historico;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Envia respostas com texto segmentado, fotos e documentos respeitando os limites do Telegram Bot API.
/// </summary>
internal sealed class EnviadorMidiaTelegram
{
    private readonly ITransporteTelegram _transporte;
    private readonly Action<string> _emitirLogSeguro;

    public EnviadorMidiaTelegram(ITransporteTelegram transporte, Action<string> emitirLogSeguro)
    {
        _transporte = transporte;
        _emitirLogSeguro = emitirLogSeguro;
    }

    /// <summary>
    /// Envia texto (em partes de até 4.000 caracteres), fotos e documentos. Cada envio tem seu próprio try: uma falha não
    /// derruba os demais. Devolve o relato do que foi e do que não foi enviado, para a resposta registrada no log.
    /// Sem token, não finge sucesso.
    /// </summary>
    public async Task<string> EnviarRespostaMidiaAsync(
        long chatId,
        string? token,
        RespostaMidiaTelegram resposta,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return "Nada foi enviado: o token do bot não está configurado neste serviço.";
        }

        var enviados = new List<string>();
        var naoEnviados = new List<string>();

        foreach (var parte in QuebraTextoTelegram.Dividir(resposta.TextoPtBr))
        {
            try
            {
                await _transporte.EnviarMensagemAsync(token, chatId, parte, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                naoEnviados.Add("texto");
                _emitirLogSeguro($"Falha ao enviar texto do histórico ({ex.GetType().Name}).");
            }
        }

        foreach (var arquivo in resposta.Arquivos)
        {
            var eFoto = arquivo.Tipo == TipoMidiaTelegram.Foto;
            if (!GatewayTelegram.ArquivoDentroDoLimite(arquivo))
            {
                naoEnviados.Add($"{arquivo.NomeArquivo} (acima de {GatewayTelegram.LimiteBytes(arquivo.Tipo) / (1024 * 1024)} MB para {(eFoto ? "foto" : "documento")})");
                continue;
            }

            try
            {
                if (eFoto)
                {
                    await _transporte.EnviarFotoAsync(token, chatId, arquivo.Conteudo, arquivo.LegendaPtBr, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await _transporte.EnviarDocumentoAsync(token, chatId, arquivo.Conteudo, arquivo.NomeArquivo, arquivo.LegendaPtBr, cancellationToken)
                        .ConfigureAwait(false);
                }

                enviados.Add(arquivo.NomeArquivo);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                naoEnviados.Add(arquivo.NomeArquivo);
                _emitirLogSeguro($"Falha ao enviar {(eFoto ? "foto" : "documento")} do histórico ({ex.GetType().Name}).");
            }
        }

        if (naoEnviados.Count == 0)
        {
            return enviados.Count == 0 ? "Resposta enviada." : $"Enviado: {string.Join(", ", enviados)}.";
        }

        // Falha parcial: o dono recebe o que foi e o que não foi enviado.
        var relato = $"Envio parcial. Enviado: {(enviados.Count == 0 ? "nada" : string.Join(", ", enviados))}. " +
                     $"Não enviado: {string.Join("; ", naoEnviados)}.";
        try
        {
            await _transporte.EnviarMensagemAsync(token, chatId, relato, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _emitirLogSeguro($"Falha ao avisar envio parcial do histórico ({ex.GetType().Name}).");
        }

        return relato;
    }
}
