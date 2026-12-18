using System.Text;

namespace NotebookBot.Core.Telegram.Painel;

/// <summary>Espera o atraso pedido antes da reedição agendada. Injetável para testes sem tempo real.</summary>
public interface IAgendadorReedicaoPainel
{
    Task AguardarAsync(TimeSpan atraso, CancellationToken cancellationToken);
}

/// <summary>Agendador padrão: um único <see cref="Task.Delay(TimeSpan, CancellationToken)"/> por reedição pendente.</summary>
internal sealed class AgendadorReedicaoTaskDelay : IAgendadorReedicaoPainel
{
    public Task AguardarAsync(TimeSpan atraso, CancellationToken cancellationToken) =>
        Task.Delay(atraso, cancellationToken);
}

/// <summary>
/// Painel fixado do Telegram (N8.5, D3, D17, D18). Um único painel por conversa privada do dono, editado na mesma
/// mensagem. Não há timer periódico: a tela Início só é reeditada por comando do dono, por botão de navegação ou por
/// sinal do serviço, no máximo uma vez a cada 30 s. Sinal dentro da janela marca edição pendente e agenda UMA reedição
/// única para o fim da janela; sinais seguintes enquanto ela espera não criam outra. Sem sinal, zero edições.
/// Botões de ação nunca executam direto: geram o mesmo pedido <c>painel:acao:</c> que o gateway converte em confirmação.
/// </summary>
public sealed class PainelTelegram
{
    public static readonly TimeSpan IntervaloMinimoEdicaoInicio = TimeSpan.FromSeconds(30);
    private const int LimiteTextoTelegram = 4000;
    private const int LimiteBytesCallbackTelegram = 64;
    // "confirmar:" (10) + token hex de 8 bytes (16) + ":" (1) = 27 bytes.
    private const int OverheadBytesCallbackConfirmacao = 27;

    private readonly ITransporteTelegram _transporte;
    private readonly IRelogio _relogio;
    private readonly RoteadorComandosTelegram _roteador;
    private readonly RepositorioPainelTelegram _repositorio;
    private readonly Action<string>? _registrarLogSeguro;
    private readonly IAgendadorReedicaoPainel _agendador;
    private readonly SemaphoreSlim _trava = new(1, 1);
    private readonly CancellationTokenSource _cancelamento = new();
    private DateTimeOffset? _ultimaEdicaoInicioUtc;
    private bool _edicaoPendente;
    private bool _reedicaoAgendada;
    private bool _encerrado;
    private Task? _tarefaReedicao;
    private ContextoSinalPainel? _contextoSinal;

    /// <summary>Dados do último sinal necessários para a reedição agendada (o token fica só em memória, nunca em log).</summary>
    private sealed record ContextoSinalPainel(string Token, long ChatId, StatusVinculoTelegram Status, int Quantidade);

    public PainelTelegram(
        ITransporteTelegram transporte,
        IRelogio relogio,
        RoteadorComandosTelegram roteador,
        RepositorioPainelTelegram repositorio,
        Action<string>? registrarLogSeguro = null,
        IAgendadorReedicaoPainel? agendador = null)
    {
        _transporte = transporte ?? throw new ArgumentNullException(nameof(transporte));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _roteador = roteador ?? throw new ArgumentNullException(nameof(roteador));
        _repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        _registrarLogSeguro = registrarLogSeguro;
        _agendador = agendador ?? new AgendadorReedicaoTaskDelay();
    }

    /// <summary>Há um sinal agrupado dentro da janela cuja edição ainda não saiu (a reedição agendada a leva).</summary>
    public bool EdicaoPendente
    {
        get
        {
            return _edicaoPendente;
        }
    }

    /// <summary>
    /// Comando <c>/painel</c>: edita o painel fixado existente; se não existir mais, envia outro e o fixa.
    /// </summary>
    public async Task<string> AbrirAsync(
        string token,
        long chatId,
        StatusVinculoTelegram status,
        int quantidadeAgendamentosPreservados,
        CancellationToken cancellationToken = default)
    {
        await _trava.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await AbrirSemTravaAsync(token, chatId, status, quantidadeAgendamentosPreservados, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _trava.Release();
        }
    }

    /// <summary>
    /// Botão de navegação: mostra a tela pedida editando a mesma mensagem clicada (leitura, sem confirmação).
    /// Sem mensagem de origem ou com mensagem apagada, cai no comportamento de <see cref="AbrirAsync"/>.
    /// </summary>
    public async Task<string> NavegarAsync(
        string token,
        long chatId,
        long? mensagemId,
        MenuPainelTelegram menu,
        StatusVinculoTelegram status,
        int quantidadeAgendamentosPreservados,
        CancellationToken cancellationToken = default)
    {
        if (menu == MenuPainelTelegram.Abrir)
        {
            return await AbrirAsync(token, chatId, status, quantidadeAgendamentosPreservados, cancellationToken).ConfigureAwait(false);
        }

        await _trava.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (mensagemId is null or <= 0)
            {
                return await AbrirSemTravaAsync(token, chatId, status, quantidadeAgendamentosPreservados, cancellationToken)
                    .ConfigureAwait(false);
            }

            var (texto, botoes) = await MontarAsync(menu, chatId, status, quantidadeAgendamentosPreservados, cancellationToken)
                .ConfigureAwait(false);

            try
            {
                await _transporte.EditarMensagemComBotoesAsync(token, chatId, mensagemId.Value, texto, botoes, cancellationToken)
                    .ConfigureAwait(false);
                var mensagemPainelFixado = await _repositorio.ObterMensagemIdAsync(chatId, cancellationToken)
                    .ConfigureAwait(false);
                if (mensagemPainelFixado == mensagemId.Value)
                {
                    await _repositorio.DefinirMenuAsync(chatId, menu, cancellationToken).ConfigureAwait(false);
                }

                return "Painel atualizado.";
            }
            catch (MensagemTelegramInexistenteException)
            {
                return await AbrirSemTravaAsync(token, chatId, status, quantidadeAgendamentosPreservados, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            _trava.Release();
        }
    }

    /// <summary>
    /// Aguarda a reedição agendada pela janela de 30 s, se houver (uso em testes e encerramento).
    /// </summary>
    public Task AguardarReedicaoAgendadaAsync() => _tarefaReedicao ?? Task.CompletedTask;

    /// <summary>
    /// Encerramento: cancela a reedição agendada e impede novos agendamentos. Não envia nada.
    /// </summary>
    public void Encerrar()
    {
        _encerrado = true;
        _cancelamento.Cancel();
    }

    /// <summary>
    /// Reedição por sinal do serviço. Sem painel fixado para o chat, não faz nada. Dentro de 30 s da última edição da
    /// tela Início, marca edição pendente e agenda uma única reedição para o fim da janela. Retorna um relato curto.
    /// </summary>
    public async Task<string> ReeditarInicioPorSinalAsync(
        string token,
        long chatId,
        StatusVinculoTelegram status,
        int quantidadeAgendamentosPreservados,
        CancellationToken cancellationToken = default)
    {
        await _trava.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var mensagemId = await _repositorio.ObterMensagemIdAsync(chatId, cancellationToken).ConfigureAwait(false);
            if (mensagemId is null)
            {
                return "Sem painel fixado: sinal ignorado.";
            }

            _contextoSinal = new ContextoSinalPainel(token, chatId, status, quantidadeAgendamentosPreservados);
            var agora = _relogio.AgoraUtc.ToUniversalTime();
            if (_ultimaEdicaoInicioUtc is { } ultima && agora - ultima < IntervaloMinimoEdicaoInicio)
            {
                _edicaoPendente = true;
                if (_reedicaoAgendada || _encerrado)
                {
                    return "Sinal agrupado dentro de 30 s; edição pendente.";
                }

                var atraso = ultima + IntervaloMinimoEdicaoInicio - agora;
                _reedicaoAgendada = true;
                _tarefaReedicao = ReeditarNoFimDaJanelaAsync(atraso, _cancelamento.Token);
                return "Sinal agrupado dentro de 30 s; reedição agendada para o fim da janela.";
            }

            // Reedita a tela que o dono deixou aberta (Início se não houver registro), com dados atuais.
            var menu = await _repositorio.ObterMenuAsync(chatId, cancellationToken).ConfigureAwait(false);
            var (texto, botoes) = await MontarAsync(menu, chatId, status, quantidadeAgendamentosPreservados, cancellationToken)
                .ConfigureAwait(false);

            _edicaoPendente = false;
            try
            {
                await _transporte.EditarMensagemComBotoesAsync(token, chatId, mensagemId.Value, texto, botoes, cancellationToken)
                    .ConfigureAwait(false);
                _ultimaEdicaoInicioUtc = agora;
                return "Painel atualizado por evento.";
            }
            catch (MensagemTelegramInexistenteException)
            {
                await AbrirSemTravaAsync(token, chatId, status, quantidadeAgendamentosPreservados, cancellationToken)
                    .ConfigureAwait(false);
                _ultimaEdicaoInicioUtc = agora;
                return "Painel fixado apagado; outro enviado e fixado.";
            }
        }
        finally
        {
            _trava.Release();
        }
    }

    /// <summary>
    /// Reedição única da tela Início no fim da janela de 30 s. Cancelada no encerramento; falha de edição vira log
    /// seguro (sem token) e não derruba nada.
    /// </summary>
    private async Task ReeditarNoFimDaJanelaAsync(TimeSpan atraso, CancellationToken cancellationToken)
    {
        try
        {
            await _agendador.AguardarAsync(atraso, cancellationToken).ConfigureAwait(false);
            await _trava.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _reedicaoAgendada = false;
                if (!_edicaoPendente || _contextoSinal is not { } contexto)
                {
                    return;
                }

                var mensagemId = await _repositorio.ObterMensagemIdAsync(contexto.ChatId, cancellationToken).ConfigureAwait(false);
                if (mensagemId is null)
                {
                    _edicaoPendente = false;
                    return;
                }

                var menu = await _repositorio.ObterMenuAsync(contexto.ChatId, cancellationToken).ConfigureAwait(false);
                var (texto, botoes) = await MontarAsync(menu, contexto.ChatId, contexto.Status, contexto.Quantidade, cancellationToken)
                    .ConfigureAwait(false);

                try
                {
                    await _transporte.EditarMensagemComBotoesAsync(contexto.Token, contexto.ChatId, mensagemId.Value, texto, botoes, cancellationToken)
                        .ConfigureAwait(false);
                    _ultimaEdicaoInicioUtc = _relogio.AgoraUtc.ToUniversalTime();
                    _edicaoPendente = false;
                    _registrarLogSeguro?.Invoke("Painel fixado reeditado no fim da janela de 30 s.");
                }
                catch (MensagemTelegramInexistenteException)
                {
                    await AbrirSemTravaAsync(contexto.Token, contexto.ChatId, contexto.Status, contexto.Quantidade, cancellationToken)
                        .ConfigureAwait(false);
                    _registrarLogSeguro?.Invoke("Painel fixado apagado; outro enviado e fixado no fim da janela de 30 s.");
                }
            }
            finally
            {
                _trava.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Encerramento: a reedição agendada é descartada sem editar nada.
        }
        catch (Exception ex)
        {
            _registrarLogSeguro?.Invoke($"Falha ao reeditar o painel fixado no fim da janela ({ex.GetType().Name}).");
        }
    }

    /// <summary>Resumo do <c>/status</c> com os botões "Detalhes" e "Abrir painel" (leitura e abertura apenas).</summary>
    public async Task EnviarResumoStatusComBotoesAsync(
        string token,
        long chatId,
        string textoResumo,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> botoes =
        [
            [
                new BotaoInlineTelegram("Detalhes", CallbacksPainelTelegram.DadosDoMenu(MenuPainelTelegram.Status)),
                new BotaoInlineTelegram("Abrir painel", CallbacksPainelTelegram.DadosDoMenu(MenuPainelTelegram.Abrir))
            ]
        ];

        await _transporte.EnviarMensagemComBotoesAsync(token, chatId, Limitar(textoResumo), botoes, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<string> AbrirSemTravaAsync(
        string token,
        long chatId,
        StatusVinculoTelegram status,
        int quantidadeAgendamentosPreservados,
        CancellationToken cancellationToken)
    {
        var (texto, botoes) = await MontarAsync(MenuPainelTelegram.Inicio, chatId, status, quantidadeAgendamentosPreservados, cancellationToken)
            .ConfigureAwait(false);

        var mensagemId = await _repositorio.ObterMensagemIdAsync(chatId, cancellationToken).ConfigureAwait(false);
        if (mensagemId is { } existente)
        {
            try
            {
                await _transporte.EditarMensagemComBotoesAsync(token, chatId, existente, texto, botoes, cancellationToken)
                    .ConfigureAwait(false);
                _ultimaEdicaoInicioUtc = _relogio.AgoraUtc.ToUniversalTime();
                _edicaoPendente = false;
                await _repositorio.DefinirMenuAsync(chatId, MenuPainelTelegram.Inicio, cancellationToken).ConfigureAwait(false);
                return "Painel atualizado.";
            }
            catch (MensagemTelegramInexistenteException)
            {
                _registrarLogSeguro?.Invoke("Painel fixado não existe mais no chat; enviando outro e fixando.");
            }
        }

        var novoId = await _transporte.EnviarMensagemComBotoesRetornandoIdAsync(token, chatId, texto, botoes, cancellationToken)
            .ConfigureAwait(false);
        await _repositorio.DefinirMensagemIdAsync(chatId, novoId, cancellationToken).ConfigureAwait(false);
        await _repositorio.DefinirMenuAsync(chatId, MenuPainelTelegram.Inicio, cancellationToken).ConfigureAwait(false);
        _ultimaEdicaoInicioUtc = _relogio.AgoraUtc.ToUniversalTime();
        _edicaoPendente = false;

        try
        {
            await _transporte.FixarMensagemAsync(token, chatId, novoId, cancellationToken).ConfigureAwait(false);
            return "Painel enviado e fixado.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _registrarLogSeguro?.Invoke($"Painel enviado, mas não foi possível fixar ({ex.GetType().Name}).");
            return "Painel enviado, mas não foi possível fixá-lo. Verifique se o bot pode fixar mensagens.";
        }
    }

    /// <summary>Texto e botões de uma tela. Texto vem das mesmas fontes do roteador; nada aqui executa ação.</summary>
    private async Task<(string Texto, IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> Botoes)> MontarAsync(
        MenuPainelTelegram menu,
        long chatId,
        StatusVinculoTelegram status,
        int quantidadeAgendamentosPreservados,
        CancellationToken cancellationToken)
    {
        bool? hibernacaoDisponivel = null;
        IReadOnlyList<AcaoAplicativoPainel>? acoesApps = null;
        string texto;

        switch (menu)
        {
            case MenuPainelTelegram.Energia:
                hibernacaoDisponivel = await _roteador.ConsultarHibernacaoDisponivelPainelAsync(cancellationToken).ConfigureAwait(false);
                texto = _roteador.DescreverEnergiaPainel(hibernacaoDisponivel);
                break;

            case MenuPainelTelegram.Tela:
                texto = _roteador.DescreverTelaPainel();
                break;

            case MenuPainelTelegram.Perfis:
                texto = await _roteador.ProcessarComandoTextoAsync("/perfis", "/perfis", status, quantidadeAgendamentosPreservados, cancellationToken).ConfigureAwait(false);
                break;

            case MenuPainelTelegram.Apps:
                (texto, acoesApps) = await _roteador.MontarAppsPainelAsync(cancellationToken).ConfigureAwait(false);
                break;

            case MenuPainelTelegram.Agendamentos:
                texto = await _roteador.ProcessarComandoTextoAsync("/agendamentos", "/agendamentos", status, quantidadeAgendamentosPreservados, cancellationToken).ConfigureAwait(false);
                break;

            case MenuPainelTelegram.Historico:
                texto = _roteador.DescreverHistoricoPainel();
                break;

            case MenuPainelTelegram.Avisos:
                texto = await _roteador.ProcessarComandoTextoAsync("/avisos", "/avisos", status, quantidadeAgendamentosPreservados, cancellationToken).ConfigureAwait(false);
                break;

            case MenuPainelTelegram.Status:
                texto = await _roteador.ProcessarComandoAsync("/statuscompleto", status, quantidadeAgendamentosPreservados, cancellationToken).ConfigureAwait(false);
                break;

            default:
                texto = await _roteador.ProcessarComandoAsync("/status", status, quantidadeAgendamentosPreservados, cancellationToken).ConfigureAwait(false);
                break;
        }

        var linhas = MontarBotoes(menu, hibernacaoDisponivel, acoesApps, out var algumPerfilOmitido);
        if (menu == MenuPainelTelegram.Perfis && algumPerfilOmitido)
        {
            texto = $"{texto}{Environment.NewLine}Obs.: perfis com identificador muito longo não têm botão no painel; aplique-os por texto com /perfis aplicar <id>.";
        }

        return (Limitar(texto), linhas);
    }

    private IReadOnlyList<IReadOnlyList<BotaoInlineTelegram>> MontarBotoes(
        MenuPainelTelegram menu,
        bool? hibernacaoDisponivel,
        IReadOnlyList<AcaoAplicativoPainel>? acoesApps,
        out bool algumPerfilOmitido)
    {
        algumPerfilOmitido = false;
        var linhas = new List<IReadOnlyList<BotaoInlineTelegram>>();
        switch (menu)
        {
            case MenuPainelTelegram.Inicio:
                linhas.Add(Par(
                    Botao("Energia", MenuPainelTelegram.Energia),
                    Botao("Tela e tampa", MenuPainelTelegram.Tela)));
                linhas.Add(Par(
                    Botao("Perfis", MenuPainelTelegram.Perfis),
                    Botao("Apps e agentes", MenuPainelTelegram.Apps)));
                linhas.Add(Par(
                    Botao("Agendamentos", MenuPainelTelegram.Agendamentos),
                    Botao("Histórico e relatórios", MenuPainelTelegram.Historico)));
                linhas.Add(Par(
                    Botao("Avisos", MenuPainelTelegram.Avisos),
                    Botao("Status completo", MenuPainelTelegram.Status)));
                linhas.Add([Botao("🔄 Atualizar", MenuPainelTelegram.Inicio)]);
                return linhas;

            case MenuPainelTelegram.Energia:
                if (_roteador.PossuiContagemEnergiaAtiva())
                {
                    linhas.Add([new BotaoInlineTelegram("⛔ Cancelar contagem", RoteadorComandosTelegram.CallbackCancelarContagemPainel)]);
                }

                // Energia: as ações usam o mesmo controle: já confirmado de uso único (60 s).
                linhas.Add(Par(
                    new BotaoInlineTelegram("Desligar", $"{RoteadorComandosTelegram.PrefixoControleCallback}desligar_sistema"),
                    new BotaoInlineTelegram("Reiniciar", $"{RoteadorComandosTelegram.PrefixoControleCallback}reiniciar_sistema")));
                if (hibernacaoDisponivel == true)
                {
                    linhas.Add(Par(
                        new BotaoInlineTelegram("Suspender", $"{RoteadorComandosTelegram.PrefixoControleCallback}suspender_sistema"),
                        new BotaoInlineTelegram("Hibernar", $"{RoteadorComandosTelegram.PrefixoControleCallback}hibernar_sistema")));
                }
                else
                {
                    linhas.Add([new BotaoInlineTelegram("Suspender", $"{RoteadorComandosTelegram.PrefixoControleCallback}suspender_sistema")]);
                }
                break;

            case MenuPainelTelegram.Tela:
                linhas.Add(Par(
                    new BotaoInlineTelegram("Apagar tela", $"{RoteadorComandosTelegram.PrefixoControleCallback}apagar_tela"),
                    new BotaoInlineTelegram("Reacender tela", $"{RoteadorComandosTelegram.PrefixoControleCallback}reacender_tela")));
                var botaoAutonomo = _roteador.ModoAutonomoAtivoPainel()
                    ? new BotaoInlineTelegram("Sair do autônomo", $"{RoteadorComandosTelegram.PrefixoAcaoPainel}{RoteadorComandosTelegram.AcaoAutonomoSair}")
                    : new BotaoInlineTelegram("Ativar autônomo", $"{RoteadorComandosTelegram.PrefixoAcaoPainel}{RoteadorComandosTelegram.AcaoAutonomoAtivar}");
                linhas.Add(Par(
                    new BotaoInlineTelegram("Bloquear sessão", $"{RoteadorComandosTelegram.PrefixoControleCallback}bloquear_sessao"),
                    botaoAutonomo));
                linhas.Add(Par(
                    new BotaoInlineTelegram("Tomada: continuar", $"{RoteadorComandosTelegram.PrefixoAcaoPainel}{RoteadorComandosTelegram.AcaoTampaTomadaContinuar}"),
                    new BotaoInlineTelegram("Tomada: suspender", $"{RoteadorComandosTelegram.PrefixoAcaoPainel}{RoteadorComandosTelegram.AcaoTampaTomadaSuspender}")));
                linhas.Add(Par(
                    new BotaoInlineTelegram("Bateria: suspender", $"{RoteadorComandosTelegram.PrefixoAcaoPainel}{RoteadorComandosTelegram.AcaoTampaBateriaSuspender}"),
                    new BotaoInlineTelegram("Bateria: continuar", $"{RoteadorComandosTelegram.PrefixoAcaoPainel}{RoteadorComandosTelegram.AcaoTampaBateriaContinuar}")));
                break;

            case MenuPainelTelegram.Perfis:
                var perfis = new List<BotaoInlineTelegram>();
                foreach (var p in _roteador.ListarPerfisPainel())
                {
                    var acao = $"{RoteadorComandosTelegram.PrefixoAplicarPerfil}{p.Id}";
                    var dadosCallback = $"{RoteadorComandosTelegram.PrefixoAcaoPainel}{acao}";
                    if (!PerfilCabeNoBotaoPainel(acao, dadosCallback))
                    {
                        algumPerfilOmitido = true;
                        continue;
                    }

                    perfis.Add(new BotaoInlineTelegram($"Aplicar {p.Nome}", dadosCallback));
                }
                AdicionarEmPares(linhas, perfis);
                break;

            case MenuPainelTelegram.Apps:
                var botoesApps = new List<BotaoInlineTelegram>();
                foreach (var app in acoesApps ?? [])
                {
                    if (app.PodeFechar)
                    {
                        botoesApps.Add(new BotaoInlineTelegram(
                            $"Fechar {app.NomeExibicao}",
                            $"{RoteadorComandosTelegram.PrefixoAcaoPainel}fechar_app_{app.Slug}"));
                    }
                    else if (app.PodeAbrir)
                    {
                        botoesApps.Add(new BotaoInlineTelegram(
                            $"Abrir {app.NomeExibicao}",
                            $"{RoteadorComandosTelegram.PrefixoAcaoPainel}{RoteadorComandosTelegram.PrefixoAbrirApp}{app.Slug}"));
                    }
                }
                AdicionarEmPares(linhas, botoesApps);
                break;

            case MenuPainelTelegram.Agendamentos:
                foreach (var agendamento in _roteador.ListarAgendamentosCancelaveisPainel())
                {
                    var rotulo = FormatarRotuloCancelarAgendamento(agendamento.Id, agendamento.Descricao);
                    linhas.Add([new BotaoInlineTelegram(
                        rotulo,
                        $"{RoteadorComandosTelegram.PrefixoAcaoPainel}{RoteadorComandosTelegram.PrefixoCancelarAgendamento}{agendamento.Id}")]);
                }
                break;

            case MenuPainelTelegram.Historico:
                linhas.Add(Par(
                    new BotaoInlineTelegram("Relatório hoje", $"{RoteadorComandosTelegram.PrefixoMidiaPainel}relatorio_hoje"),
                    new BotaoInlineTelegram("Relatório 7d", $"{RoteadorComandosTelegram.PrefixoMidiaPainel}relatorio_7d")));
                linhas.Add(Par(
                    new BotaoInlineTelegram("Gráfico CPU hoje", $"{RoteadorComandosTelegram.PrefixoMidiaPainel}grafico_cpu_hoje"),
                    new BotaoInlineTelegram("Gráfico Bateria hoje", $"{RoteadorComandosTelegram.PrefixoMidiaPainel}grafico_bateria_hoje")));
                linhas.Add(Par(
                    new BotaoInlineTelegram("Exportar PDF 7d", $"{RoteadorComandosTelegram.PrefixoMidiaPainel}exportar_pdf_7d"),
                    new BotaoInlineTelegram("Exportar CSV 7d", $"{RoteadorComandosTelegram.PrefixoMidiaPainel}exportar_csv_7d")));
                break;
        }

        // Rodapé: voltar ao Início e atualizar a própria tela (leitura).
        linhas.Add(Par(
            Botao("⬅ Voltar", MenuPainelTelegram.Inicio),
            Botao("🔄 Atualizar", menu)));
        return linhas;
    }

    private static bool PerfilCabeNoBotaoPainel(string acao, string dadosCallback) =>
        CatalogoComandosTelegram.EhAcaoPainelConfirmavel(acao)
        && Encoding.UTF8.GetByteCount(dadosCallback) <= LimiteBytesCallbackTelegram
        && OverheadBytesCallbackConfirmacao + Encoding.UTF8.GetByteCount(acao) <= LimiteBytesCallbackTelegram;

    private static BotaoInlineTelegram Botao(string texto, MenuPainelTelegram menu) =>
        new(texto, CallbacksPainelTelegram.DadosDoMenu(menu));

    private static IReadOnlyList<BotaoInlineTelegram> Par(BotaoInlineTelegram a, BotaoInlineTelegram b) => [a, b];

    private static void AdicionarEmPares(List<IReadOnlyList<BotaoInlineTelegram>> linhas, List<BotaoInlineTelegram> botoes)
    {
        for (var i = 0; i < botoes.Count; i += 2)
        {
            if (i + 1 < botoes.Count)
            {
                linhas.Add(Par(botoes[i], botoes[i + 1]));
            }
            else
            {
                linhas.Add(new List<BotaoInlineTelegram> { botoes[i] });
            }
        }
    }

    private const int LimiteDescricaoBotaoAgendamento = 38;
    public const string AvisoTruncamentoPtBr = "\n… (texto truncado pelo limite de 4.000 caracteres do Telegram)";

    private static string FormatarRotuloCancelarAgendamento(string id, string? descricao)
    {
        var texto = (descricao ?? string.Empty).ReplaceLineEndings(" ").Trim();
        var prefixoId = $"{id}:";
        if (texto.StartsWith(prefixoId, StringComparison.OrdinalIgnoreCase))
        {
            texto = texto[prefixoId.Length..].Trim();
        }

        if (string.IsNullOrWhiteSpace(texto))
        {
            texto = id;
        }
        else if (texto.Length > LimiteDescricaoBotaoAgendamento)
        {
            texto = texto[..(LimiteDescricaoBotaoAgendamento - 1)].TrimEnd() + "…";
        }

        return $"Cancelar: {texto}";
    }

    /// <summary>Corta no limite de mensagem do Telegram reservando espaço para o aviso de truncamento.</summary>
    public static string Limitar(string? texto)
    {
        var bruto = texto ?? string.Empty;
        if (bruto.Length <= LimiteTextoTelegram)
        {
            return bruto;
        }

        var limiteConteudo = LimiteTextoTelegram - AvisoTruncamentoPtBr.Length;
        return bruto[..limiteConteudo].TrimEnd() + AvisoTruncamentoPtBr;
    }
}
