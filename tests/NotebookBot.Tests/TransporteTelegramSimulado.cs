using System.Collections.Concurrent;
using NotebookBot.Core.Telegram;

namespace NotebookBot.Tests;

/// <summary>
/// Dublê em memória de ITransporteTelegram para testes N2.7 sem rede real nem tokens reais.
/// </summary>
internal sealed class TransporteTelegramSimulado : ITransporteTelegram
{
    private readonly ConcurrentDictionary<string, IdentidadeBotTelegram> _identidadesPorToken = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<(string Token, long ChatId, string TextoPtBr)> _mensagensEnviadas = new();
    private readonly ConcurrentQueue<(string Token, long ChatId, string TextoPtBr, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> Botoes)> _mensagensComBotoes = new();
    private readonly ConcurrentQueue<(string Token, string CallbackId, string? TextoAvisoPtBr)> _callbacksRespondidos = new();
    private readonly ConcurrentQueue<(string Token, long ChatId, byte[] Png, string LegendaPtBr)> _fotosEnviadas = new();
    private readonly ConcurrentQueue<(string Token, long ChatId, byte[] Conteudo, string NomeArquivo, string LegendaPtBr)> _documentosEnviados = new();
    private readonly ConcurrentQueue<(string Token, long ChatId, long MensagemId, string TextoPtBr, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> Botoes)> _edicoes = new();
    private readonly ConcurrentQueue<(string Token, long ChatId, long MensagemId)> _fixacoes = new();
    private readonly ConcurrentQueue<(long ChatId, long MensagemId, string TextoPtBr, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> Botoes)> _envios = new();
    private readonly ConcurrentDictionary<(long ChatId, long MensagemId), string> _mensagensExistentes = new();
    private long _proximoMensagemId = 1000;

    public void RegistrarBot(string tokenSintetico, IdentidadeBotTelegram identidade)
    {
        _identidadesPorToken[tokenSintetico] = identidade;
    }

    public IReadOnlyList<(string Token, long ChatId, string TextoPtBr)> ObterMensagensEnviadas() =>
        [.. _mensagensEnviadas];

    public IReadOnlyList<(string Token, long ChatId, string TextoPtBr, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> Botoes)> ObterMensagensComBotoes() =>
        [.. _mensagensComBotoes];

    public IReadOnlyList<(string Token, string CallbackId, string? TextoAvisoPtBr)> ObterCallbacksRespondidos() =>
        [.. _callbacksRespondidos];

    public Task<IdentidadeBotTelegram> ObterIdentidadeBotAsync(
        string tokenBot,
        CancellationToken cancellationToken = default)
    {
        if (_identidadesPorToken.TryGetValue(tokenBot, out var identidade))
        {
            return Task.FromResult(identidade);
        }

        throw new InvalidOperationException("Token sintético não reconhecido pelo transporte simulado.");
    }

    public Task EnviarMensagemAsync(
        string tokenBot,
        long chatId,
        string textoPtBr,
        CancellationToken cancellationToken = default)
    {
        _mensagensEnviadas.Enqueue((tokenBot, chatId, textoPtBr));
        return Task.CompletedTask;
    }

    public Task EnviarMensagemComBotoesAsync(
        string tokenBot,
        long chatId,
        string textoPtBr,
        IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline,
        CancellationToken cancellationToken = default)
    {
        _mensagensEnviadas.Enqueue((tokenBot, chatId, textoPtBr));
        _mensagensComBotoes.Enqueue((tokenBot, chatId, textoPtBr, botoesInline));
        return Task.CompletedTask;
    }

    /// <summary>Edições registradas (inclusive as que o Telegram aceitaria como "não modificada").</summary>
    public IReadOnlyList<(string Token, long ChatId, long MensagemId, string TextoPtBr, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> Botoes)> ObterEdicoes() =>
        [.. _edicoes];

    public IReadOnlyList<(string Token, long ChatId, long MensagemId)> ObterFixacoes() => [.. _fixacoes];

    /// <summary>Mensagens enviadas com botões que devolveram id (painel fixado).</summary>
    public IReadOnlyList<(long ChatId, long MensagemId, string TextoPtBr, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> Botoes)> ObterEnviosComId() =>
        [.. _envios];

    /// <summary>Simula o usuário apagando uma mensagem do chat: a próxima edição dela falha como no Telegram.</summary>
    public void RemoverMensagem(long chatId, long mensagemId)
    {
        _mensagensExistentes.TryRemove((chatId, mensagemId), out _);
    }

    /// <summary>Registra uma mensagem existente (ex.: prompt de confirmação) para permitir edição in-place nos testes.</summary>
    public void RegistrarMensagemExistente(long chatId, long mensagemId, string texto = "")
    {
        _mensagensExistentes[(chatId, mensagemId)] = texto;
    }

    public bool MensagemExiste(long chatId, long mensagemId) => _mensagensExistentes.ContainsKey((chatId, mensagemId));

    public Task<long> EnviarMensagemComBotoesRetornandoIdAsync(
        string tokenBot,
        long chatId,
        string textoPtBr,
        IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline,
        CancellationToken cancellationToken = default)
    {
        var id = Interlocked.Increment(ref _proximoMensagemId);
        _mensagensExistentes[(chatId, id)] = textoPtBr;
        _mensagensEnviadas.Enqueue((tokenBot, chatId, textoPtBr));
        _envios.Enqueue((chatId, id, textoPtBr, botoesInline));
        return Task.FromResult(id);
    }

    public Task EditarMensagemComBotoesAsync(
        string tokenBot,
        long chatId,
        long mensagemId,
        string textoPtBr,
        IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoesInline,
        CancellationToken cancellationToken = default)
    {
        _edicoes.Enqueue((tokenBot, chatId, mensagemId, textoPtBr, botoesInline));
        if (!_mensagensExistentes.ContainsKey((chatId, mensagemId)))
        {
            throw new MensagemTelegramInexistenteException();
        }

        _mensagensExistentes[(chatId, mensagemId)] = textoPtBr;
        return Task.CompletedTask;
    }

    public Task FixarMensagemAsync(
        string tokenBot,
        long chatId,
        long mensagemId,
        CancellationToken cancellationToken = default)
    {
        _fixacoes.Enqueue((tokenBot, chatId, mensagemId));
        return Task.CompletedTask;
    }

    public Task ResponderCallbackAsync(
        string tokenBot,
        string callbackId,
        string? textoAvisoPtBr,
        CancellationToken cancellationToken = default)
    {
        _callbacksRespondidos.Enqueue((tokenBot, callbackId, textoAvisoPtBr));
        return Task.CompletedTask;
    }

    public IReadOnlyList<(string Token, long ChatId, byte[] Png, string LegendaPtBr)> ObterFotosEnviadas() =>
        [.. _fotosEnviadas];

    public IReadOnlyList<(string Token, long ChatId, byte[] Conteudo, string NomeArquivo, string LegendaPtBr)> ObterDocumentosEnviados() =>
        [.. _documentosEnviados];

    public Task EnviarFotoAsync(
        string tokenBot,
        long chatId,
        byte[] png,
        string legendaPtBr,
        CancellationToken cancellationToken = default)
    {
        _fotosEnviadas.Enqueue((tokenBot, chatId, png, legendaPtBr));
        return Task.CompletedTask;
    }

    public Task EnviarDocumentoAsync(
        string tokenBot,
        long chatId,
        byte[] conteudo,
        string nomeArquivo,
        string legendaPtBr,
        CancellationToken cancellationToken = default)
    {
        _documentosEnviados.Enqueue((tokenBot, chatId, conteudo, nomeArquivo, legendaPtBr));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<AtualizacaoTelegram>> ReceberAtualizacoesAsync(
        string tokenBot,
        long offset,
        TimeSpan timeoutLongPolling,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<AtualizacaoTelegram>>([]);
    }
}
