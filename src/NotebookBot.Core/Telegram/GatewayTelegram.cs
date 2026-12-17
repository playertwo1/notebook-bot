using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram.Painel;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Pipeline de entrada do gateway Telegram com guarda de autorização (D10, D14, D16),
/// vínculo local seguro sem auto-vínculo (N2.3), expiração D20 para texto (N2.5),
/// navegação em painel antigo, confirmação recente de uso único (60s) para controles por callback,
/// proteção durável pré-efeito por (BotId, UpdateId) para controles mutáveis e roteamento pt-BR (N2.6).
/// </summary>
public sealed class GatewayTelegram
{
    /// <summary>Limites do Telegram Bot API para envio de mídia.</summary>
    private const long LimiteFotoBytes = 10L * 1024 * 1024;
    private const long LimiteDocumentoBytes = 50L * 1024 * 1024;

    private readonly ICofreCredenciais _cofre;
    private readonly GerenciadorVinculoTelegram _gerenciadorVinculo;
    private readonly Action<string>? _registrarLogSeguro;
    private readonly List<AgendamentoConfirmado> _agendamentosConfirmados = [];
    private readonly object _travaAgendamentos = new();
    private readonly IFonteAgendamentosConfirmados? _fonteAgendamentosConfirmados;
    private readonly PainelTelegram? _painel;
    private readonly object _travaSinaisPainel = new();
    private Task _cadeiaSinaisPainel = Task.CompletedTask;

    private readonly AutorizadorAtualizacoesTelegram _autorizador;
    private readonly ProcessadorMensagensTextoTelegram _processadorTexto;
    private readonly ProcessadorCallbacksTelegram _processadorCallbacks;

    public GatewayTelegram(
        IRelogio relogio,
        ICofreCredenciais cofre,
        ITransporteTelegram transporte,
        GerenciadorVinculoTelegram gerenciadorVinculo,
        AvaliadorExpiracaoComandos avaliadorExpiracao,
        RoteadorComandosTelegram roteador,
        Action<string>? registrarLogSeguro = null,
        GerenciadorConfirmacoesCallback? confirmacoesCallback = null,
        IRepositorioControleUpdatesTelegram? repositorioControles = null,
        IFonteAgendamentosConfirmados? fonteAgendamentosConfirmados = null,
        RepositorioPainelTelegram? repositorioPainel = null,
        ISinalPainel? sinalPainel = null,
        IAgendadorReedicaoPainel? agendadorReedicaoPainel = null)
    {
        ArgumentNullException.ThrowIfNull(relogio);
        _cofre = cofre ?? throw new ArgumentNullException(nameof(cofre));
        ArgumentNullException.ThrowIfNull(transporte);
        _gerenciadorVinculo = gerenciadorVinculo ?? throw new ArgumentNullException(nameof(gerenciadorVinculo));
        ArgumentNullException.ThrowIfNull(avaliadorExpiracao);
        ArgumentNullException.ThrowIfNull(roteador);

        _registrarLogSeguro = registrarLogSeguro;
        _fonteAgendamentosConfirmados = fonteAgendamentosConfirmados;

        var confirmacoesEfetivas = confirmacoesCallback ?? new GerenciadorConfirmacoesCallback(relogio, avaliadorExpiracao.LimiteExpiracao);
        var repositorioControlesEfetivo = repositorioControles ?? new RepositorioControleUpdatesEmMemoria();

        if (repositorioPainel is not null)
        {
            _painel = new PainelTelegram(transporte, relogio, roteador, repositorioPainel, EmitirLogSeguro, agendadorReedicaoPainel);
            if (sinalPainel is not null)
            {
                // Sinais são agrupados e reeditam só a tela Início, nunca por timer (N8.5, D3).
                sinalPainel.Sinalizado += OnSinalPainel;
            }
        }

        _autorizador = new AutorizadorAtualizacoesTelegram(
            relogio,
            transporte,
            _gerenciadorVinculo,
            repositorioControlesEfetivo,
            EmitirLogSeguro);

        _processadorTexto = new ProcessadorMensagensTextoTelegram(
            transporte,
            avaliadorExpiracao,
            roteador,
            confirmacoesEfetivas,
            _autorizador,
            _painel,
            EmitirLogSeguro);

        _processadorCallbacks = new ProcessadorCallbacksTelegram(
            relogio,
            transporte,
            avaliadorExpiracao,
            roteador,
            confirmacoesEfetivas,
            _autorizador,
            _painel,
            EmitirLogSeguro);
    }

    public event Action<string>? LogSeguroEmitido;

    public static long LimiteBytes(TipoMidiaTelegram tipo) => tipo == TipoMidiaTelegram.Foto ? LimiteFotoBytes : LimiteDocumentoBytes;

    /// <summary>Foto acima de 10 MB ou documento acima de 50 MB não é enviado (limite do Telegram Bot API).</summary>
    public static bool ArquivoDentroDoLimite(ArquivoMidiaTelegram arquivo)
    {
        ArgumentNullException.ThrowIfNull(arquivo);
        return arquivo.Conteudo.LongLength <= LimiteBytes(arquivo.Tipo);
    }

    /// <summary>Aguarda as reedições do painel disparadas por sinal até agora (uso em testes e encerramento).</summary>
    public Task AguardarSinaisPainelAsync()
    {
        lock (_travaSinaisPainel)
        {
            return _cadeiaSinaisPainel;
        }
    }

    /// <summary>Aguarda a reedição agendada pela janela de 30 s, se houver (uso em testes).</summary>
    public Task AguardarReedicaoPainelAgendadaAsync() => _painel?.AguardarReedicaoAgendadaAsync() ?? Task.CompletedTask;

    /// <summary>Encerramento do serviço: cancela a reedição do painel agendada para o fim da janela de 30 s.</summary>
    public void EncerrarPainel()
    {
        _painel?.Encerrar();
    }

    public void DefinirAgendamentosConfirmados(IEnumerable<AgendamentoConfirmado> agendamentos)
    {
        ArgumentNullException.ThrowIfNull(agendamentos);
        lock (_travaAgendamentos)
        {
            _agendamentosConfirmados.Clear();
            _agendamentosConfirmados.AddRange(agendamentos);
        }
    }

    /// <summary>
    /// Agendamentos confirmados preservados pela regra D20: os do repositório do agendador protegido (fonte injetada, estado
    /// real) mais os definidos manualmente. Uma falha de leitura da fonte nunca derruba o processamento do comando.
    /// </summary>
    public IReadOnlyList<AgendamentoConfirmado> ObterAgendamentosConfirmados()
    {
        List<AgendamentoConfirmado> lista;
        lock (_travaAgendamentos)
        {
            lista = [.. _agendamentosConfirmados];
        }

        if (_fonteAgendamentosConfirmados is not null)
        {
            try
            {
                foreach (var item in _fonteAgendamentosConfirmados.ObterAgendamentosConfirmados())
                {
                    if (!lista.Any(a => string.Equals(a.AgendamentoId, item.AgendamentoId, StringComparison.OrdinalIgnoreCase)))
                    {
                        lista.Add(item);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                EmitirLogSeguro("Falha ao ler agendamentos confirmados do repositório; usando apenas a lista em memória.");
            }
        }

        return lista;
    }

    public Task<ResultadoProcessamentoAtualizacao> ProcessarAtualizacaoAsync(
        AtualizacaoTelegram atualizacao,
        CancellationToken cancellationToken = default)
    {
        return ProcessarAtualizacaoAsync(atualizacao, botId: null, cancellationToken);
    }

    public async Task<ResultadoProcessamentoAtualizacao> ProcessarAtualizacaoAsync(
        AtualizacaoTelegram atualizacao,
        long? botId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(atualizacao);

        // Agendamentos só são lidos do repositório depois das checagens de chat privado e dono (passo 3).
        IReadOnlyList<AgendamentoConfirmado> agendamentosAtuais = [];

        // 0. Atualizações ignoradas (ex.: edited_message, my_chat_member, channel_post) não disparam ações nem alertas.
        if (atualizacao.Tipo == TipoAtualizacaoTelegram.Ignorada)
        {
            return new ResultadoProcessamentoAtualizacao(
                Autorizada: false,
                DescartadaPorExpiracao: false,
                RespostaEnviadaPtBr: null,
                TentativaNaoAutorizada: null,
                AgendamentosPreservados: agendamentosAtuais);
        }

        var token = await _cofre.ObterTokenAsync(cancellationToken).ConfigureAwait(false);
        var status = await _gerenciadorVinculo.ObterStatusAsync(cancellationToken).ConfigureAwait(false);

        var resultadoAcessoOuVinculo = await _autorizador.ValidarAcessoOuTratarVinculoAsync(
            atualizacao,
            status,
            token,
            agendamentosAtuais,
            cancellationToken).ConfigureAwait(false);
        if (resultadoAcessoOuVinculo is not null)
        {
            return resultadoAcessoOuVinculo;
        }

        agendamentosAtuais = ObterAgendamentosConfirmados();

        // 4. Fluxo de CallbackQuery: permite navegação em painel antigo; controles exigem confirmação de uso único (60s)
        // e proteção durável pré-efeito por (BotId, UpdateId).
        if (atualizacao.Tipo == TipoAtualizacaoTelegram.CallbackQuery)
        {
            return await _processadorCallbacks.ProcessarCallbackAutorizadoAsync(
                atualizacao,
                botId,
                status,
                token,
                agendamentosAtuais,
                cancellationToken).ConfigureAwait(false);
        }

        return await _processadorTexto.ProcessarMensagemTextoAutorizadaAsync(
            atualizacao,
            botId,
            status,
            token,
            agendamentosAtuais,
            cancellationToken).ConfigureAwait(false);
    }

    private void OnSinalPainel(string motivoPtBr)
    {
        lock (_travaSinaisPainel)
        {
            _cadeiaSinaisPainel = _cadeiaSinaisPainel
                .ContinueWith(_ => ReeditarPainelPorSinalAsync(), TaskScheduler.Default)
                .Unwrap();
        }
    }

    private async Task ReeditarPainelPorSinalAsync()
    {
        if (_painel is null)
        {
            return;
        }

        try
        {
            var token = await _cofre.ObterTokenAsync(CancellationToken.None).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token))
            {
                return;
            }

            var status = await _gerenciadorVinculo.ObterStatusAsync(CancellationToken.None).ConfigureAwait(false);
            if (!status.ProprietarioUserId.HasValue)
            {
                return;
            }

            var relato = await _painel.ReeditarInicioPorSinalAsync(
                token,
                status.ProprietarioUserId.Value,
                status,
                ObterAgendamentosConfirmados().Count,
                CancellationToken.None).ConfigureAwait(false);
            EmitirLogSeguro(relato);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            EmitirLogSeguro($"Falha ao reeditar o painel fixado por evento ({ex.GetType().Name}).");
        }
    }

    private void EmitirLogSeguro(string mensagem)
    {
        var sanitizada = SanitizadorLogSeguro.SanitizarTexto(mensagem);
        _registrarLogSeguro?.Invoke(sanitizada);
        LogSeguroEmitido?.Invoke(sanitizada);
    }
}
