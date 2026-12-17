using System.Collections.Concurrent;
using System.Globalization;
using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Painel;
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
    private readonly IRelogio _relogio;
    private readonly ICofreCredenciais _cofre;
    private readonly ITransporteTelegram _transporte;
    private readonly GerenciadorVinculoTelegram _gerenciadorVinculo;
    private readonly AvaliadorExpiracaoComandos _avaliadorExpiracao;
    private readonly RoteadorComandosTelegram _roteador;
    private readonly GerenciadorConfirmacoesCallback _confirmacoesCallback;
    private readonly IRepositorioControleUpdatesTelegram _repositorioControles;
    private readonly Action<string>? _registrarLogSeguro;
    private readonly List<AgendamentoConfirmado> _agendamentosConfirmados = [];
    private readonly object _travaAgendamentos = new();
    private readonly IFonteAgendamentosConfirmados? _fonteAgendamentosConfirmados;
    private readonly PainelTelegram? _painel;
    private readonly object _travaSinaisPainel = new();
    private Task _cadeiaSinaisPainel = Task.CompletedTask;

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
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _cofre = cofre ?? throw new ArgumentNullException(nameof(cofre));
        _transporte = transporte ?? throw new ArgumentNullException(nameof(transporte));
        _gerenciadorVinculo = gerenciadorVinculo ?? throw new ArgumentNullException(nameof(gerenciadorVinculo));
        _avaliadorExpiracao = avaliadorExpiracao ?? throw new ArgumentNullException(nameof(avaliadorExpiracao));
        _roteador = roteador ?? throw new ArgumentNullException(nameof(roteador));
        _registrarLogSeguro = registrarLogSeguro;
        _confirmacoesCallback = confirmacoesCallback ?? new GerenciadorConfirmacoesCallback(_relogio, _avaliadorExpiracao.LimiteExpiracao);
        _repositorioControles = repositorioControles ?? new RepositorioControleUpdatesEmMemoria();
        _fonteAgendamentosConfirmados = fonteAgendamentosConfirmados;

        if (repositorioPainel is not null)
        {
            _painel = new PainelTelegram(_transporte, _relogio, _roteador, repositorioPainel, EmitirLogSeguro, agendadorReedicaoPainel);
            if (sinalPainel is not null)
            {
                // Sinais são agrupados e reeditam só a tela Início, nunca por timer (N8.5, D3).
                sinalPainel.Sinalizado += OnSinalPainel;
            }
        }
    }

    public event Action<string>? LogSeguroEmitido;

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
                AgendamentosPreservados: agendamentosAtuais);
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
                agendamentosAtuais,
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
                AgendamentosPreservados: agendamentosAtuais);
        }

        agendamentosAtuais = ObterAgendamentosConfirmados();

        // 4. Fluxo de CallbackQuery: permite navegação em painel antigo; controles exigem confirmação de uso único (60s)
        // e proteção durável pré-efeito por (BotId, UpdateId).
        // Callbacks chegam sem EnviadoEmUtc, porque o Telegram não informa o horário do clique. Por isso a expiração D20
        // de botões é garantida pela confirmação de uso único de 60 s (ações do painel e controles), e não pelo relógio.
        // Navegação de painel é leitura e segue aceita; quando um horário explícito existir, ele é checado como antes.
        if (atualizacao.Tipo == TipoAtualizacaoTelegram.CallbackQuery)
        {
            return await ProcessarCallbackAutorizadoAsync(
                atualizacao,
                botId,
                status,
                token,
                agendamentosAtuais,
                cancellationToken).ConfigureAwait(false);
        }

        // 5. Avaliação D20 normal para comandos de texto (> 60s ou sem timestamp confiável descartados com aviso).
        var nomeComando = ExtrairNomeParaD20(atualizacao);
        if (!atualizacao.EnviadoEmUtc.HasValue)
        {
            const string avisoSemData =
                "Não foi possível confirmar o horário de envio do comando; ação descartada pela regra D20. Agendamentos confirmados permanecem preservados.";

            await EnviarRespostaMensagemAsync(atualizacao.ChatId, token, avisoSemData, cancellationToken)
                .ConfigureAwait(false);

            EmitirLogSeguro($"Comando Telegram '{SanitizadorLogSeguro.SanitizarTexto(nomeComando, 64)}' descartado pela regra D20 por ausência de timestamp.");

            return new ResultadoProcessamentoAtualizacao(
                Autorizada: true,
                DescartadaPorExpiracao: true,
                RespostaEnviadaPtBr: avisoSemData,
                TentativaNaoAutorizada: null,
                AgendamentosPreservados: agendamentosAtuais);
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

            await EnviarRespostaMensagemAsync(atualizacao.ChatId, token, aviso, cancellationToken)
                .ConfigureAwait(false);

            EmitirLogSeguro($"Comando Telegram '{SanitizadorLogSeguro.SanitizarTexto(nomeComando, 64)}' descartado pela regra D20 (atraso {avaliacaoD20.Atraso.TotalSeconds:0.0}s).");

            return new ResultadoProcessamentoAtualizacao(
                Autorizada: true,
                DescartadaPorExpiracao: true,
                RespostaEnviadaPtBr: aviso,
                TentativaNaoAutorizada: null,
                AgendamentosPreservados: avaliacaoD20.AgendamentosPreservados);
        }

        var comandoNormalizado = ExtrairComandoNormalizado(atualizacao.TextoMensagem);

        // N8.5: /painel envia (ou edita) o painel fixado da conversa privada do dono.
        if (comandoNormalizado == "/painel")
        {
            var relatoPainel = _painel is null
                ? "Painel não configurado neste serviço. Nada foi enviado."
                : string.IsNullOrWhiteSpace(token)
                    ? "Nada foi enviado: o token do bot não está configurado neste serviço."
                    : await _painel.AbrirAsync(token, atualizacao.ChatId, status, avaliacaoD20.AgendamentosPreservados.Count, cancellationToken)
                        .ConfigureAwait(false);

            return new ResultadoProcessamentoAtualizacao(
                Autorizada: true,
                DescartadaPorExpiracao: false,
                RespostaEnviadaPtBr: relatoPainel,
                TentativaNaoAutorizada: null,
                AgendamentosPreservados: avaliacaoD20.AgendamentosPreservados);
        }

        // N7.6: leitura do histórico (gráficos, relatório e exportação) passa pelas mesmas guardas acima e responde com mídia.
        if (RoteadorComandosTelegram.EhComandoHistorico(comandoNormalizado))
        {
            var respostaMidia = await _roteador.ProcessarComandoHistoricoAsync(
                atualizacao.TextoMensagem,
                comandoNormalizado,
                cancellationToken).ConfigureAwait(false);

            var relatoEnvio = await EnviarRespostaMidiaAsync(atualizacao.ChatId, token, respostaMidia, cancellationToken)
                .ConfigureAwait(false);

            return new ResultadoProcessamentoAtualizacao(
                Autorizada: true,
                DescartadaPorExpiracao: false,
                RespostaEnviadaPtBr: relatoEnvio,
                TentativaNaoAutorizada: null,
                AgendamentosPreservados: avaliacaoD20.AgendamentosPreservados);
        }

        // /tarifa: passa pelas mesmas guardas (dono, privado, 60 s) e responde como texto simples.
        if (RoteadorComandosTelegram.EhComandoTarifa(comandoNormalizado))
        {
            var textoTarifa = _roteador.ProcessarComandoTarifa(atualizacao.TextoMensagem);
            var relatoTarifa = await EnviarRespostaMidiaAsync(
                    atualizacao.ChatId, token, new RespostaMidiaTelegram(textoTarifa, []), cancellationToken)
                .ConfigureAwait(false);

            return new ResultadoProcessamentoAtualizacao(
                Autorizada: true,
                DescartadaPorExpiracao: false,
                RespostaEnviadaPtBr: relatoTarifa,
                TentativaNaoAutorizada: null,
                AgendamentosPreservados: avaliacaoD20.AgendamentosPreservados);
        }

        if (RoteadorComandosTelegram.EhComandoTextoMutavel(comandoNormalizado))
        {
            return await ExecutarControleMutavelComProtecaoAsync(
                atualizacao,
                botId,
                status,
                token,
                RoteadorComandosTelegram.ObterNomeComandoSeguroParaLog(atualizacao.TextoMensagem),
                avaliacaoD20.AgendamentosPreservados,
                async () =>
                {
                    string? acaoCritica = null;
                    string? avisoAgendamento = null;
                    var preparoAgendamento = await _roteador.PrepararConfirmacaoAgendamentoAsync(
                        atualizacao.TextoMensagem,
                        comandoNormalizado,
                        atualizacao.UserId,
                        cancellationToken).ConfigureAwait(false);
                    if (preparoAgendamento is not null)
                    {
                        if (preparoAgendamento.AcaoControle is null)
                        {
                            await EnviarRespostaMensagemAsync(atualizacao.ChatId, token, preparoAgendamento.MensagemPtBr, cancellationToken)
                                .ConfigureAwait(false);
                            return new ResultadoProcessamentoAtualizacao(
                                Autorizada: true,
                                DescartadaPorExpiracao: false,
                                RespostaEnviadaPtBr: preparoAgendamento.MensagemPtBr,
                                TentativaNaoAutorizada: null,
                                AgendamentosPreservados: avaliacaoD20.AgendamentosPreservados);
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
                        var confirmacao = _confirmacoesCallback.GerarConfirmacao(
                            atualizacao.UserId,
                            status.SessaoAtivaId,
                            status.VersaoSessao,
                            acaoCritica);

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
                                new BotaoInlineTelegram(
                                    "Confirmar ação",
                                    $"{RoteadorComandosTelegram.PrefixoConfirmacaoCallback}{confirmacao.Token}:{confirmacao.AcaoControle}"),
                                new BotaoInlineTelegram(
                                    "Cancelar",
                                    $"{RoteadorComandosTelegram.PrefixoCancelamentoCallback}{confirmacao.Token}")
                            ]
                        ];

                        if (!string.IsNullOrWhiteSpace(token))
                        {
                            await _transporte.EnviarMensagemComBotoesAsync(
                                token,
                                atualizacao.ChatId,
                                textoConfirmacao,
                                botoes,
                                cancellationToken).ConfigureAwait(false);
                        }

                        return new ResultadoProcessamentoAtualizacao(
                            Autorizada: true,
                            DescartadaPorExpiracao: false,
                            RespostaEnviadaPtBr: textoConfirmacao,
                            TentativaNaoAutorizada: null,
                            AgendamentosPreservados: avaliacaoD20.AgendamentosPreservados);
                    }

                    var respostaMutavel = await _roteador.ProcessarComandoTextoAsync(
                        atualizacao.TextoMensagem,
                        comandoNormalizado,
                        status,
                        avaliacaoD20.AgendamentosPreservados.Count,
                        cancellationToken).ConfigureAwait(false);

                    await EnviarRespostaMensagemAsync(atualizacao.ChatId, token, respostaMutavel, cancellationToken)
                        .ConfigureAwait(false);

                    return new ResultadoProcessamentoAtualizacao(
                        Autorizada: true,
                        DescartadaPorExpiracao: false,
                        RespostaEnviadaPtBr: respostaMutavel,
                        TentativaNaoAutorizada: null,
                        AgendamentosPreservados: avaliacaoD20.AgendamentosPreservados);
                },
                cancellationToken).ConfigureAwait(false);
        }

        var respostaTexto = await _roteador.ProcessarComandoAsync(
            comandoNormalizado,
            status,
            avaliacaoD20.AgendamentosPreservados.Count,
            cancellationToken).ConfigureAwait(false);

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

        return new ResultadoProcessamentoAtualizacao(
            Autorizada: true,
            DescartadaPorExpiracao: false,
            RespostaEnviadaPtBr: respostaTexto,
            TentativaNaoAutorizada: null,
            AgendamentosPreservados: avaliacaoD20.AgendamentosPreservados);
    }

    private async Task<ResultadoProcessamentoAtualizacao> ProcessarCallbackAutorizadoAsync(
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

        // Botões do painel fixado (N8.5): navegação é leitura e edita a mesma mensagem; ações seguem para a confirmação.
        if (CallbacksPainelTelegram.EhCallbackPainel(atualizacao.DadosCallback)
            && !RoteadorComandosTelegram.TentarExtrairAcaoPainelCallback(atualizacao.DadosCallback, out _))
        {
            return await ProcessarNavegacaoPainelAsync(atualizacao, token, status, agendamentosAtuais, cancellationToken)
                .ConfigureAwait(false);
        }

        // Navegação em painel antigo é sempre permitida para o proprietário autenticado.
        if (RoteadorComandosTelegram.EhCallbackNavegacaoPainel(atualizacao.DadosCallback))
        {
            var respostaNav = await _roteador.ProcessarCallbackAsync(
                atualizacao.DadosCallback,
                status,
                agendamentosAtuais.Count,
                cancellationToken).ConfigureAwait(false);

            await ResponderCallbackEMensagemAsync(
                atualizacao,
                token,
                "Painel atualizado.",
                respostaNav,
                cancellationToken).ConfigureAwait(false);

            return new ResultadoProcessamentoAtualizacao(
                Autorizada: true,
                DescartadaPorExpiracao: false,
                RespostaEnviadaPtBr: respostaNav,
                TentativaNaoAutorizada: null,
                AgendamentosPreservados: agendamentosAtuais);
        }

        // Nunca presumir clique recente: se um timestamp explícito veio expirado (> 60s), descarta antes de prosseguir.
        if (atualizacao.EnviadoEmUtc.HasValue)
        {
            var atrasoExplicito = _relogio.AgoraUtc.ToUniversalTime() - atualizacao.EnviadoEmUtc.Value.ToUniversalTime();
            if (atrasoExplicito > _avaliadorExpiracao.LimiteExpiracao)
            {
                const string avisoExpirado =
                    "Ação de botão expirada (> 60s) e descartada. Agendamentos confirmados permanecem preservados.";

                await ResponderCallbackEMensagemAsync(
                    atualizacao,
                    token,
                    "Ação expirada (> 60s).",
                    avisoExpirado,
                    cancellationToken).ConfigureAwait(false);

                EmitirLogSeguro($"Callback Telegram '{RoteadorComandosTelegram.ObterCategoriaSeguraCallback(atualizacao.DadosCallback)}' descartado por expiração ({atrasoExplicito.TotalSeconds:0.0}s).");

                return new ResultadoProcessamentoAtualizacao(
                    Autorizada: true,
                    DescartadaPorExpiracao: true,
                    RespostaEnviadaPtBr: avisoExpirado,
                    TentativaNaoAutorizada: null,
                    AgendamentosPreservados: agendamentosAtuais);
            }
        }

        // Controles por callback NUNCA executam diretamente: exigem confirmação recente de uso único (60s)
        // vinculada a usuário, sessão e ação, além de proteção durável pré-efeito por (BotId, UpdateId).
        if (RoteadorComandosTelegram.TentarExtrairAcaoDeControleCallback(atualizacao.DadosCallback, out var acaoControle))
        {
            var tipoControleSeguro = $"callback:controle:{RoteadorComandosTelegram.ObterNomeAcaoSeguraParaLog(acaoControle)}";
            return await ExecutarControleMutavelComProtecaoAsync(
                atualizacao,
                botId,
                status,
                token,
                tipoControleSeguro,
                agendamentosAtuais,
                async () =>
                {
                    var confirmacao = _confirmacoesCallback.GerarConfirmacao(
                        atualizacao.UserId,
                        status.SessaoAtivaId,
                        status.VersaoSessao,
                        acaoControle);

                    var rotuloAcao = RoteadorComandosTelegram.ObterRotuloAcaoControlePtBr(acaoControle);
                    var textoConfirmacao =
                        $"Confirmação necessária para '{rotuloAcao}'. " +
                        $"Clique em Confirmar em até {_avaliadorExpiracao.LimiteExpiracao.TotalSeconds:0}s (uso único, sessão v{status.VersaoSessao}).";

                    IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoes =
                    [
                        [
                            new BotaoInlineTelegram(
                                "Confirmar ação",
                                $"{RoteadorComandosTelegram.PrefixoConfirmacaoCallback}{confirmacao.Token}:{confirmacao.AcaoControle}"),
                            new BotaoInlineTelegram(
                                "Cancelar",
                                $"{RoteadorComandosTelegram.PrefixoCancelamentoCallback}{confirmacao.Token}")
                        ]
                    ];

                    if (!string.IsNullOrWhiteSpace(token))
                    {
                        if (!string.IsNullOrWhiteSpace(atualizacao.CallbackId))
                        {
                            await _transporte.ResponderCallbackAsync(
                                token,
                                atualizacao.CallbackId,
                                "Confirmação necessária (válida por 60s).",
                                cancellationToken).ConfigureAwait(false);
                        }

                        await _transporte.EnviarMensagemComBotoesAsync(
                            token,
                            atualizacao.ChatId,
                            textoConfirmacao,
                            botoes,
                            cancellationToken).ConfigureAwait(false);
                    }

                    return new ResultadoProcessamentoAtualizacao(
                        Autorizada: true,
                        DescartadaPorExpiracao: false,
                        RespostaEnviadaPtBr: textoConfirmacao,
                        TentativaNaoAutorizada: null,
                        AgendamentosPreservados: agendamentosAtuais);
                },
                cancellationToken).ConfigureAwait(false);
        }

        // Confirmação de uso único vinculada a usuário/sessão/ação (validade 60s medida pelo relógio local).
        if (RoteadorComandosTelegram.TentarExtrairConfirmacaoCallback(
            atualizacao.DadosCallback,
            out var tokenConfirmacao,
            out var acaoConfirmada))
        {
            return await ExecutarControleMutavelComProtecaoAsync(
                atualizacao,
                botId,
                status,
                token,
                "callback:confirmacao",
                agendamentosAtuais,
                async () =>
                {
                    var (statusConfirmacao, acaoValidada, atraso) = _confirmacoesCallback.TentarConsumirConfirmacao(
                        tokenConfirmacao,
                        acaoConfirmada,
                        atualizacao.UserId,
                        status.SessaoAtivaId,
                        status.VersaoSessao);

                    if (statusConfirmacao == StatusConsumoConfirmacaoCallback.Expirada)
                    {
                        var segundos = atraso.HasValue ? Math.Ceiling(atraso.Value.TotalSeconds) : 61;
                        var avisoExpirado =
                            $"Confirmação de controle expirada ({segundos:0}s > {_avaliadorExpiracao.LimiteExpiracao.TotalSeconds:0}s) e descartada. " +
                            "Solicite a ação novamente. Agendamentos confirmados permanecem preservados.";

                        await ResponderCallbackEMensagemAsync(
                            atualizacao,
                            token,
                            "Confirmação expirada (> 60s).",
                            avisoExpirado,
                            cancellationToken).ConfigureAwait(false);

                        EmitirLogSeguro($"Confirmação de callback '{RoteadorComandosTelegram.ObterNomeAcaoSeguraParaLog(acaoValidada)}' expirada após {segundos:0}s.");

                        return new ResultadoProcessamentoAtualizacao(
                            Autorizada: true,
                            DescartadaPorExpiracao: true,
                            RespostaEnviadaPtBr: avisoExpirado,
                            TentativaNaoAutorizada: null,
                            AgendamentosPreservados: agendamentosAtuais);
                    }

                    if (statusConfirmacao != StatusConsumoConfirmacaoCallback.Confirmada || acaoValidada is null)
                    {
                        const string avisoInvalido =
                            "Confirmação inválida, já utilizada ou incompatível com a sessão/ação atual. Solicite a ação novamente.";

                        await ResponderCallbackEMensagemAsync(
                            atualizacao,
                            token,
                            "Confirmação inválida ou já utilizada.",
                            avisoInvalido,
                            cancellationToken).ConfigureAwait(false);

                        return new ResultadoProcessamentoAtualizacao(
                            Autorizada: true,
                            DescartadaPorExpiracao: false,
                            RespostaEnviadaPtBr: avisoInvalido,
                            TentativaNaoAutorizada: null,
                            AgendamentosPreservados: agendamentosAtuais);
                    }

                    var resultadoControle = await _roteador.ExecutarControleConfirmadoAsync(
                        acaoValidada,
                        status,
                        agendamentosAtuais.Count,
                        cancellationToken).ConfigureAwait(false);

                    await ResponderCallbackEMensagemAsync(
                        atualizacao,
                        token,
                        "Controle confirmado.",
                        resultadoControle,
                        cancellationToken).ConfigureAwait(false);

                    EmitirLogSeguro($"Controle por callback '{RoteadorComandosTelegram.ObterNomeAcaoSeguraParaLog(acaoValidada)}' confirmado e processado.");

                    return new ResultadoProcessamentoAtualizacao(
                        Autorizada: true,
                        DescartadaPorExpiracao: false,
                        RespostaEnviadaPtBr: resultadoControle,
                        TentativaNaoAutorizada: null,
                        AgendamentosPreservados: agendamentosAtuais);
                },
                cancellationToken).ConfigureAwait(false);
        }

        if (RoteadorComandosTelegram.TentarExtrairCancelamentoCallback(atualizacao.DadosCallback, out var tokenCancelamento))
        {
            return await ExecutarControleMutavelComProtecaoAsync(
                atualizacao,
                botId,
                status,
                token,
                "callback:cancelamento",
                agendamentosAtuais,
                async () =>
                {
                    var cancelado = _confirmacoesCallback.CancelarConfirmacao(
                        tokenCancelamento,
                        atualizacao.UserId,
                        status.SessaoAtivaId,
                        status.VersaoSessao);

                    var msgCancelamento = cancelado
                        ? "Solicitação de controle cancelada."
                        : "Nenhuma confirmação pendente correspondente para cancelar.";

                    await ResponderCallbackEMensagemAsync(
                        atualizacao,
                        token,
                        cancelado ? "Cancelado." : "Nada para cancelar.",
                        msgCancelamento,
                        cancellationToken).ConfigureAwait(false);

                    return new ResultadoProcessamentoAtualizacao(
                        Autorizada: true,
                        DescartadaPorExpiracao: false,
                        RespostaEnviadaPtBr: msgCancelamento,
                        TentativaNaoAutorizada: null,
                        AgendamentosPreservados: agendamentosAtuais);
                },
                cancellationToken).ConfigureAwait(false);
        }

        var respostaDesconhecida = _roteador.ProcessarCallback(
            atualizacao.DadosCallback,
            status,
            agendamentosAtuais.Count);

        await ResponderCallbackEMensagemAsync(
            atualizacao,
            token,
            "Ação não reconhecida.",
            respostaDesconhecida,
            cancellationToken).ConfigureAwait(false);

        return new ResultadoProcessamentoAtualizacao(
            Autorizada: true,
            DescartadaPorExpiracao: false,
            RespostaEnviadaPtBr: respostaDesconhecida,
            TentativaNaoAutorizada: null,
            AgendamentosPreservados: agendamentosAtuais);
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
                var avisoExpirado = MontarAvisoBotaoExpirado(atualizacao, atraso);
                await ResponderCallbackAsync(atualizacao, token, "Ação expirada (> 60s).", cancellationToken).ConfigureAwait(false);
                await EnviarRespostaMensagemAsync(atualizacao.ChatId, token, avisoExpirado, cancellationToken).ConfigureAwait(false);
                EmitirLogSeguro($"Callback de mídia do painel descartado por expiração ({atraso.TotalSeconds:0.0}s).");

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

        var relatoEnvio = await EnviarRespostaMidiaAsync(atualizacao.ChatId, token, respostaMidia, cancellationToken)
            .ConfigureAwait(false);

        await ResponderCallbackAsync(atualizacao, token, "Histórico enviado.", cancellationToken).ConfigureAwait(false);

        return new ResultadoProcessamentoAtualizacao(
            Autorizada: true,
            DescartadaPorExpiracao: false,
            RespostaEnviadaPtBr: relatoEnvio,
            TentativaNaoAutorizada: null,
            AgendamentosPreservados: agendamentosAtuais);
    }

    private async Task<ResultadoProcessamentoAtualizacao> ProcessarNavegacaoPainelAsync(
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
                await EnviarRespostaMensagemAsync(atualizacao.ChatId, token, avisoExpirado, cancellationToken).ConfigureAwait(false);
                EmitirLogSeguro($"Callback do painel descartado por expiração ({atraso.TotalSeconds:0.0}s).");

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

    private async Task ResponderCallbackAsync(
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

        EmitirLogSeguro(aceito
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

        EmitirLogSeguro($"Tentativa Telegram não autorizada bloqueada (UserId={atualizacao.UserId}, Chat={atualizacao.TipoChat}, Tipo={atualizacao.Tipo}).");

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

    private async Task EnviarRespostaMensagemAsync(
        long chatId,
        string? token,
        string mensagemPtBr,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        await _transporte.EnviarMensagemAsync(token, chatId, mensagemPtBr, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Limites do Telegram Bot API para envio de mídia.</summary>
    private const long LimiteFotoBytes = 10L * 1024 * 1024;
    private const long LimiteDocumentoBytes = 50L * 1024 * 1024;

    public static long LimiteBytes(TipoMidiaTelegram tipo) => tipo == TipoMidiaTelegram.Foto ? LimiteFotoBytes : LimiteDocumentoBytes;

    /// <summary>Foto acima de 10 MB ou documento acima de 50 MB não é enviado (limite do Telegram Bot API).</summary>
    public static bool ArquivoDentroDoLimite(ArquivoMidiaTelegram arquivo)
    {
        ArgumentNullException.ThrowIfNull(arquivo);
        return arquivo.Conteudo.LongLength <= LimiteBytes(arquivo.Tipo);
    }

    /// <summary>
    /// Envia texto (em partes de até 4.000 caracteres), fotos e documentos. Cada envio tem seu próprio try: uma falha não
    /// derruba os demais. Devolve o relato do que foi e do que não foi enviado, para a resposta registrada no log.
    /// Sem token, não finge sucesso.
    /// </summary>
    private async Task<string> EnviarRespostaMidiaAsync(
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
                EmitirLogSeguro($"Falha ao enviar texto do histórico ({ex.GetType().Name}).");
            }
        }

        foreach (var arquivo in resposta.Arquivos)
        {
            var eFoto = arquivo.Tipo == TipoMidiaTelegram.Foto;
            if (!ArquivoDentroDoLimite(arquivo))
            {
                naoEnviados.Add($"{arquivo.NomeArquivo} (acima de {LimiteBytes(arquivo.Tipo) / (1024 * 1024)} MB para {(eFoto ? "foto" : "documento")})");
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
                EmitirLogSeguro($"Falha ao enviar {(eFoto ? "foto" : "documento")} do histórico ({ex.GetType().Name}).");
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
            EmitirLogSeguro($"Falha ao avisar envio parcial do histórico ({ex.GetType().Name}).");
        }

        return relato;
    }

    private async Task ResponderCallbackEMensagemAsync(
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

    private static string ExtrairComandoNormalizado(string? textoMensagem)
    {
        if (string.IsNullOrWhiteSpace(textoMensagem))
        {
            return string.Empty;
        }

        var primeiroToken = textoMensagem.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)[0];
        return NormalizarCabecalhoComando(primeiroToken);
    }

    private static string NormalizarCabecalhoComando(string token)
    {
        var semBot = token.Split('@', 2)[0];
        return semBot.Trim().ToLowerInvariant();
    }

    private async Task<ResultadoProcessamentoAtualizacao> ExecutarControleMutavelComProtecaoAsync(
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

            EmitirLogSeguro(
                $"Retomada com resultado incerto para atualização {atualizacao.AtualizacaoId} (BotId={botIdEfetivo.Value}, Tipo={tipoControleSeguro}): controle mutável não reexecutado.");

            await EnviarRespostaMensagemAsync(atualizacao.ChatId, token, avisoIncerto, cancellationToken)
                .ConfigureAwait(false);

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
            EmitirLogSeguro(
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

    private static string ExtrairNomeParaD20(AtualizacaoTelegram atualizacao)
    {
        if (atualizacao.Tipo == TipoAtualizacaoTelegram.CallbackQuery)
        {
            return RoteadorComandosTelegram.ObterCategoriaSeguraCallback(atualizacao.DadosCallback);
        }

        return RoteadorComandosTelegram.ObterNomeComandoSeguroParaLog(atualizacao.TextoMensagem);
    }

    private void EmitirLogSeguro(string mensagem)
    {
        var sanitizada = SanitizadorLogSeguro.SanitizarTexto(mensagem);
        _registrarLogSeguro?.Invoke(sanitizada);
        LogSeguroEmitido?.Invoke(sanitizada);
    }

    private sealed class RepositorioControleUpdatesEmMemoria : IRepositorioControleUpdatesTelegram
    {
        private readonly ConcurrentDictionary<(long BotId, long UpdateId), RegistroControleUpdateTelegram> _registros = new();

        public Task<DecisaoInicioControleUpdate> TentarIniciarControleAsync(
            long botId,
            long updateId,
            string tipoControleSeguro,
            DateTimeOffset agoraUtc,
            CancellationToken cancellationToken = default)
        {
            var chave = (botId, updateId);
            var utc = agoraUtc.ToUniversalTime();

            if (_registros.TryGetValue(chave, out var existente))
            {
                if (existente.Status == StatusExecucaoControleUpdate.Concluido)
                {
                    return Task.FromResult(DecisaoInicioControleUpdate.BloquearJaConcluido);
                }

                if (existente.Status == StatusExecucaoControleUpdate.EmAndamento)
                {
                    _registros[chave] = existente with
                    {
                        Status = StatusExecucaoControleUpdate.ResultadoIncertoSemReexecucao,
                        AtualizadoEmUtc = utc
                    };
                }

                return Task.FromResult(DecisaoInicioControleUpdate.BloquearResultadoIncerto);
            }

            _registros[chave] = new RegistroControleUpdateTelegram(
                BotId: botId,
                UpdateId: updateId,
                TipoControleSeguro: tipoControleSeguro,
                Status: StatusExecucaoControleUpdate.EmAndamento,
                IniciadoEmUtc: utc,
                AtualizadoEmUtc: utc);

            return Task.FromResult(DecisaoInicioControleUpdate.PermitirExecucao);
        }

        public Task MarcarControleConcluidoAsync(
            long botId,
            long updateId,
            DateTimeOffset agoraUtc,
            CancellationToken cancellationToken = default)
        {
            var chave = (botId, updateId);
            if (_registros.TryGetValue(chave, out var existente))
            {
                _registros[chave] = existente with
                {
                    Status = StatusExecucaoControleUpdate.Concluido,
                    AtualizadoEmUtc = agoraUtc.ToUniversalTime()
                };
            }

            return Task.CompletedTask;
        }

        public Task<RegistroControleUpdateTelegram?> ObterRegistroAsync(
            long botId,
            long updateId,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_registros.TryGetValue((botId, updateId), out var reg) ? reg : null);
        }
    }
}
