using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Telegram;

namespace NotebookBot.Service;

/// <summary>
/// Cliente HTTP oficial da Telegram Bot API (long polling, sem servidor externo; D14, D16, N2.6).
/// Em testes automatizados, é substituído por dublê ITransporteTelegram em memória ou HttpMessageHandler fake.
/// </summary>
public sealed class TransporteTelegramBotApi : ITransporteTelegram, IDisposable
{
    private static readonly JsonSerializerOptions OpcoesJson = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;
    private readonly bool _possuiHttpClientProprio;

    public TransporteTelegramBotApi()
        : this(new HttpClient { BaseAddress = new Uri("https://api.telegram.org/") }, possuiHttpClientProprio: true)
    {
    }

    public TransporteTelegramBotApi(HttpClient httpClient, bool possuiHttpClientProprio = false)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _possuiHttpClientProprio = possuiHttpClientProprio;
    }

    public async Task<IdentidadeBotTelegram> ObterIdentidadeBotAsync(
        string tokenBot,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenBot);

        return await ExecutarComProtecaoSegredoAsync(async () =>
        {
            using var resposta = await _httpClient
                .GetAsync($"/bot{tokenBot.Trim()}/getMe", cancellationToken)
                .ConfigureAwait(false);

            resposta.EnsureSuccessStatusCode();
            var envelope = await resposta.Content
                .ReadFromJsonAsync<RespostaTelegram<BotUserDto>>(OpcoesJson, cancellationToken)
                .ConfigureAwait(false);

            if (envelope is not { Ok: true, Result: not null })
            {
                throw new InvalidOperationException("Resposta inválida da API Telegram ao consultar identidade do bot.");
            }

            return new IdentidadeBotTelegram(
                BotId: envelope.Result.Id,
                Username: envelope.Result.Username ?? "bot",
                NomeExibicao: envelope.Result.FirstName ?? "Notebook Bot");
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task EnviarMensagemAsync(
        string tokenBot,
        long chatId,
        string textoPtBr,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenBot);
        ArgumentException.ThrowIfNullOrWhiteSpace(textoPtBr);

        await ExecutarComProtecaoSegredoAsync(async () =>
        {
            using var resposta = await _httpClient.PostAsJsonAsync(
                $"/bot{tokenBot.Trim()}/sendMessage",
                new { chat_id = chatId, text = textoPtBr },
                OpcoesJson,
                cancellationToken).ConfigureAwait(false);

            resposta.EnsureSuccessStatusCode();
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task EnviarMensagemComBotoesAsync(
        string tokenBot,
        long chatId,
        string textoPtBr,
        IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenBot);
        ArgumentException.ThrowIfNullOrWhiteSpace(textoPtBr);
        ArgumentNullException.ThrowIfNull(botoesInline);

        var teclado = botoesInline
            .Select(linha => linha
                .Select(botao => new { text = botao.TextoPtBr, callback_data = botao.DadosCallback })
                .ToArray())
            .ToArray();

        await ExecutarComProtecaoSegredoAsync(async () =>
        {
            using var resposta = await _httpClient.PostAsJsonAsync(
                $"/bot{tokenBot.Trim()}/sendMessage",
                new
                {
                    chat_id = chatId,
                    text = textoPtBr,
                    reply_markup = new { inline_keyboard = teclado }
                },
                OpcoesJson,
                cancellationToken).ConfigureAwait(false);

            resposta.EnsureSuccessStatusCode();
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> EnviarMensagemComBotoesRetornandoIdAsync(
        string tokenBot,
        long chatId,
        string textoPtBr,
        IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenBot);
        ArgumentException.ThrowIfNullOrWhiteSpace(textoPtBr);
        ArgumentNullException.ThrowIfNull(botoesInline);

        var teclado = MontarTeclado(botoesInline);

        return await ExecutarComProtecaoSegredoAsync(async () =>
        {
            using var resposta = await _httpClient.PostAsJsonAsync(
                $"/bot{tokenBot.Trim()}/sendMessage",
                new { chat_id = chatId, text = textoPtBr, reply_markup = new { inline_keyboard = teclado } },
                OpcoesJson,
                cancellationToken).ConfigureAwait(false);

            resposta.EnsureSuccessStatusCode();
            var envelope = await resposta.Content
                .ReadFromJsonAsync<RespostaTelegram<MessageDto>>(OpcoesJson, cancellationToken)
                .ConfigureAwait(false);

            if (envelope is not { Ok: true, Result.MessageId: > 0 })
            {
                throw new InvalidOperationException("Resposta inválida da API Telegram ao enviar mensagem com botões.");
            }

            return envelope.Result.MessageId;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task EditarMensagemComBotoesAsync(
        string tokenBot,
        long chatId,
        long mensagemId,
        string textoPtBr,
        IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenBot);
        ArgumentException.ThrowIfNullOrWhiteSpace(textoPtBr);
        ArgumentNullException.ThrowIfNull(botoesInline);

        var teclado = MontarTeclado(botoesInline);

        await ExecutarComProtecaoSegredoAsync(async () =>
        {
            using var resposta = await _httpClient.PostAsJsonAsync(
                $"/bot{tokenBot.Trim()}/editMessageText",
                new
                {
                    chat_id = chatId,
                    message_id = mensagemId,
                    text = textoPtBr,
                    reply_markup = new { inline_keyboard = teclado }
                },
                OpcoesJson,
                cancellationToken).ConfigureAwait(false);

            if (resposta.IsSuccessStatusCode)
            {
                return true;
            }

            var descricao = await LerDescricaoErroAsync(resposta, cancellationToken).ConfigureAwait(false);
            if (descricao.Contains("message is not modified", StringComparison.OrdinalIgnoreCase))
            {
                // Mesmo conteúdo já exibido: a edição já está no estado desejado.
                return true;
            }

            if (descricao.Contains("message to edit not found", StringComparison.OrdinalIgnoreCase)
                || descricao.Contains("message to be edited not found", StringComparison.OrdinalIgnoreCase)
                || descricao.Contains("MESSAGE_ID_INVALID", StringComparison.OrdinalIgnoreCase))
            {
                throw new MensagemTelegramInexistenteException();
            }

            throw new InvalidOperationException(
                $"Telegram recusou a edição da mensagem (HTTP {(int)resposta.StatusCode}): {SanitizadorLogSeguro.SanitizarTexto(descricao, 160)}");
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task FixarMensagemAsync(
        string tokenBot,
        long chatId,
        long mensagemId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenBot);

        await ExecutarComProtecaoSegredoAsync(async () =>
        {
            using var resposta = await _httpClient.PostAsJsonAsync(
                $"/bot{tokenBot.Trim()}/pinChatMessage",
                new { chat_id = chatId, message_id = mensagemId, disable_notification = true },
                OpcoesJson,
                cancellationToken).ConfigureAwait(false);

            resposta.EnsureSuccessStatusCode();
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    private static object[][] MontarTeclado(IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline) =>
        botoesInline
            .Select(linha => linha
                .Select(botao => (object)new { text = botao.TextoPtBr, callback_data = botao.DadosCallback })
                .ToArray())
            .ToArray();

    private static async Task<string> LerDescricaoErroAsync(HttpResponseMessage resposta, CancellationToken cancellationToken)
    {
        try
        {
            var corpo = await resposta.Content.ReadFromJsonAsync<RespostaErroTelegram>(OpcoesJson, cancellationToken)
                .ConfigureAwait(false);
            return corpo?.Description ?? string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    public async Task ResponderCallbackAsync(
        string tokenBot,
        string callbackId,
        string? textoAvisoPtBr,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenBot);
        ArgumentException.ThrowIfNullOrWhiteSpace(callbackId);

        await ExecutarComProtecaoSegredoAsync(async () =>
        {
            using var resposta = await _httpClient.PostAsJsonAsync(
                $"/bot{tokenBot.Trim()}/answerCallbackQuery",
                new { callback_query_id = callbackId, text = SanitizadorLogSeguro.SanitizarTexto(textoAvisoPtBr, 200) },
                OpcoesJson,
                cancellationToken).ConfigureAwait(false);

            resposta.EnsureSuccessStatusCode();
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task EnviarFotoAsync(
        string tokenBot,
        long chatId,
        byte[] png,
        string legendaPtBr,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenBot);
        ArgumentNullException.ThrowIfNull(png);

        await ExecutarComProtecaoSegredoAsync(async () =>
        {
            using var conteudo = MontarFormularioMidia(chatId, legendaPtBr);
            using var arquivo = new ByteArrayContent(png);
            arquivo.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            conteudo.Add(arquivo, "photo", "grafico.png");

            using var resposta = await _httpClient
                .PostAsync($"/bot{tokenBot.Trim()}/sendPhoto", conteudo, cancellationToken)
                .ConfigureAwait(false);

            resposta.EnsureSuccessStatusCode();
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task EnviarDocumentoAsync(
        string tokenBot,
        long chatId,
        byte[] conteudo,
        string nomeArquivo,
        string legendaPtBr,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenBot);
        ArgumentNullException.ThrowIfNull(conteudo);
        ArgumentException.ThrowIfNullOrWhiteSpace(nomeArquivo);

        await ExecutarComProtecaoSegredoAsync(async () =>
        {
            using var formulario = MontarFormularioMidia(chatId, legendaPtBr);
            using var arquivo = new ByteArrayContent(conteudo);
            arquivo.Headers.ContentType = new MediaTypeHeaderValue(TipoMimeDocumento(nomeArquivo));
            formulario.Add(arquivo, "document", Path.GetFileName(nomeArquivo));

            using var resposta = await _httpClient
                .PostAsync($"/bot{tokenBot.Trim()}/sendDocument", formulario, cancellationToken)
                .ConfigureAwait(false);

            resposta.EnsureSuccessStatusCode();
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    private static MultipartFormDataContent MontarFormularioMidia(long chatId, string legendaPtBr)
    {
        var formulario = new MultipartFormDataContent();
        formulario.Add(new StringContent(chatId.ToString(CultureInfo.InvariantCulture)), "chat_id");
        if (!string.IsNullOrWhiteSpace(legendaPtBr))
        {
            formulario.Add(new StringContent(legendaPtBr), "caption");
        }

        return formulario;
    }

    private static string TipoMimeDocumento(string nomeArquivo) => Path.GetExtension(nomeArquivo).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".csv" => "text/csv",
        ".png" => "image/png",
        _ => "application/octet-stream"
    };

    public async Task<IReadOnlyList<AtualizacaoTelegram>> ReceberAtualizacoesAsync(
        string tokenBot,
        long offset,
        TimeSpan timeoutLongPolling,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenBot);

        var timeoutSegundos = Math.Clamp((int)Math.Ceiling(timeoutLongPolling.TotalSeconds), 1, 50);

        return await ExecutarComProtecaoSegredoAsync<IReadOnlyList<AtualizacaoTelegram>>(async () =>
        {
            using var resposta = await _httpClient.GetAsync(
                $"/bot{tokenBot.Trim()}/getUpdates?offset={offset}&timeout={timeoutSegundos}",
                cancellationToken).ConfigureAwait(false);

            resposta.EnsureSuccessStatusCode();
            var envelope = await resposta.Content
                .ReadFromJsonAsync<RespostaTelegram<List<UpdateDto>>>(OpcoesJson, cancellationToken)
                .ConfigureAwait(false);

            if (envelope is not { Ok: true, Result: not null })
            {
                return [];
            }

            var resultado = new List<AtualizacaoTelegram>(envelope.Result.Count);
            foreach (var item in envelope.Result)
            {
                if (item.Message is not null && item.Message.From is not null && item.Message.Chat is not null)
                {
                    DateTimeOffset? enviadoEmUtc = item.Message.Date > 0
                        ? DateTimeOffset.FromUnixTimeSeconds(item.Message.Date)
                        : null;

                    resultado.Add(new AtualizacaoTelegram(
                        AtualizacaoId: item.UpdateId,
                        Tipo: TipoAtualizacaoTelegram.Mensagem,
                        ChatId: item.Message.Chat.Id,
                        TipoChat: MapearTipoChat(item.Message.Chat.Type),
                        UserId: item.Message.From.Id,
                        Username: item.Message.From.Username,
                        NomeExibicao: item.Message.From.FirstName,
                        TextoMensagem: item.Message.Text,
                        CallbackId: null,
                        DadosCallback: null,
                        EnviadoEmUtc: enviadoEmUtc,
                        DataMensagemOrigemUtc: enviadoEmUtc,
                        MensagemId: item.Message.MessageId > 0 ? item.Message.MessageId : null));
                }
                else if (item.CallbackQuery is not null && item.CallbackQuery.From is not null)
                {
                    var chat = item.CallbackQuery.Message?.Chat;
                    DateTimeOffset? dataMensagemOrigemUtc = item.CallbackQuery.Message is { Date: > 0 } msg
                        ? DateTimeOffset.FromUnixTimeSeconds(msg.Date)
                        : null;

                    // Telegram Bot API não informa o instante do clique em CallbackQuery.
                    // Nunca usar Message.Date como hora do clique nem presumir clique recente com UtcNow.
                    resultado.Add(new AtualizacaoTelegram(
                        AtualizacaoId: item.UpdateId,
                        Tipo: TipoAtualizacaoTelegram.CallbackQuery,
                        ChatId: chat?.Id ?? item.CallbackQuery.From.Id,
                        TipoChat: MapearTipoChat(chat?.Type),
                        UserId: item.CallbackQuery.From.Id,
                        Username: item.CallbackQuery.From.Username,
                        NomeExibicao: item.CallbackQuery.From.FirstName,
                        TextoMensagem: null,
                        CallbackId: item.CallbackQuery.Id,
                        DadosCallback: item.CallbackQuery.Data,
                        EnviadoEmUtc: null,
                        DataMensagemOrigemUtc: dataMensagemOrigemUtc,
                        MensagemId: item.CallbackQuery.Message is { MessageId: > 0 } mensagemClicada
                            ? mensagemClicada.MessageId
                            : null));
                }
                else
                {
                    // Updates ignorados/não suportados preservam o update_id para avanço e persistência de offset.
                    resultado.Add(new AtualizacaoTelegram(
                        AtualizacaoId: item.UpdateId,
                        Tipo: TipoAtualizacaoTelegram.Ignorada,
                        ChatId: 0,
                        TipoChat: TipoChatTelegram.Grupo,
                        UserId: 0,
                        Username: null,
                        NomeExibicao: null,
                        TextoMensagem: null,
                        CallbackId: null,
                        DadosCallback: null,
                        EnviadoEmUtc: null,
                        DataMensagemOrigemUtc: null));
                }
            }

            return resultado;
        }, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_possuiHttpClientProprio)
        {
            _httpClient.Dispose();
        }
    }

    private static async Task<T> ExecutarComProtecaoSegredoAsync<T>(
        Func<Task<T>> acao,
        CancellationToken cancellationToken)
    {
        try
        {
            return await acao().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            throw new HttpRequestException(
                SanitizadorLogSeguro.SanitizarTexto(ex.Message, 240),
                null,
                ex.StatusCode);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Resposta JSON inválida da API Telegram: {SanitizadorLogSeguro.SanitizarTexto(ex.Message, 180)}");
        }
    }

    private static TipoChatTelegram MapearTipoChat(string? tipo) => (tipo ?? string.Empty).ToLowerInvariant() switch
    {
        "private" => TipoChatTelegram.Privado,
        "group" => TipoChatTelegram.Grupo,
        "supergroup" => TipoChatTelegram.Supergrupo,
        "channel" => TipoChatTelegram.Canal,
        _ => TipoChatTelegram.Grupo
    };

    private sealed record RespostaTelegram<T>(bool Ok, T? Result);
    private sealed record BotUserDto(long Id, string? Username, [property: JsonPropertyName("first_name")] string? FirstName);
    private sealed record ChatDto(long Id, string? Type);
    private sealed record UserDto(long Id, string? Username, [property: JsonPropertyName("first_name")] string? FirstName);
    private sealed record MessageDto(
        long Date,
        ChatDto? Chat,
        UserDto? From,
        string? Text,
        [property: JsonPropertyName("message_id")] long MessageId = 0);
    private sealed record CallbackQueryDto(string Id, UserDto? From, MessageDto? Message, string? Data);
    private sealed record RespostaErroTelegram(string? Description);
    private sealed record UpdateDto(
        [property: JsonPropertyName("update_id")] long UpdateId,
        MessageDto? Message,
        [property: JsonPropertyName("callback_query")] CallbackQueryDto? CallbackQuery);
}
