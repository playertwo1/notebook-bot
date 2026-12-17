using NotebookBot.Core.Automacoes;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Manipulador de comandos e confirmações de agendamentos protegidos (N6).
/// </summary>
internal sealed class ManipuladorComandosAgendamentosTelegram
{
    private readonly GerenciadorAgendamentosProtegidos? _gerenciadorAgendamentos;

    public ManipuladorComandosAgendamentosTelegram(GerenciadorAgendamentosProtegidos? gerenciadorAgendamentos)
    {
        _gerenciadorAgendamentos = gerenciadorAgendamentos;
    }

    public string? TentarProcessarComandoTexto(string comandoNormalizado, string[] argumentos)
    {
        return comandoNormalizado switch
        {
            "/agendarapp" => ProcessarComandoAgendarApp(argumentos),
            "/agendar" or "/autorizar" => "Esta ação exige a confirmação crítica de uso único (60 s) e só é executada pelo canal do Telegram. Nada foi alterado.",
            "/agendamentos" => _gerenciadorAgendamentos is null ? "Agendador protegido não configurado." : FormatarListaAgendamentos(somenteApps: false),
            "/cancelaragendamento" => ProcessarComandoCancelarAgendamento(argumentos),
            _ => null
        };
    }

    public async Task<string?> TentarExecutarControleConfirmadoAsync(
        string acaoNormalizada,
        StatusVinculoTelegram statusVinculo,
        CancellationToken cancellationToken)
    {
        if (acaoNormalizada.StartsWith(RoteadorComandosTelegram.PrefixoAcaoAgendar, StringComparison.Ordinal))
        {
            if (_gerenciadorAgendamentos is null) return "Agendador protegido não configurado.";
            return (await _gerenciadorAgendamentos.ConfirmarPropostaAsync(
                acaoNormalizada[RoteadorComandosTelegram.PrefixoAcaoAgendar.Length..],
                statusVinculo.ProprietarioUserId ?? 0,
                cancellationToken).ConfigureAwait(false)).MensagemPtBr;
        }

        if (acaoNormalizada.StartsWith(RoteadorComandosTelegram.PrefixoAcaoAutorizar, StringComparison.Ordinal))
        {
            if (_gerenciadorAgendamentos is null) return "Agendador protegido não configurado.";
            return (await _gerenciadorAgendamentos.AutorizarAsync(
                acaoNormalizada[RoteadorComandosTelegram.PrefixoAcaoAutorizar.Length..],
                statusVinculo.ProprietarioUserId ?? 0,
                cancellationToken).ConfigureAwait(false)).MensagemPtBr;
        }

        if (acaoNormalizada.StartsWith(RoteadorComandosTelegram.PrefixoCancelarAgendamento, StringComparison.Ordinal))
        {
            if (_gerenciadorAgendamentos is null) return "Agendador protegido não configurado.";
            return _gerenciadorAgendamentos.Cancelar(acaoNormalizada[RoteadorComandosTelegram.PrefixoCancelarAgendamento.Length..]).MensagemPtBr;
        }

        return null;
    }

    public IReadOnlyList<(string Id, string Descricao)> ListarAgendamentosCancelaveisPainel()
    {
        if (_gerenciadorAgendamentos is null) return [];
        return _gerenciadorAgendamentos.Listar()
            .Where(a => !a.EhTerminal)
            .Select(a => (a.IdCurto, _gerenciadorAgendamentos.DescreverCurto(a)))
            .ToArray();
    }

    public async Task<PreparoControleAgendamento?> PrepararConfirmacaoAgendamentoAsync(
        string? textoCompleto,
        string comandoNormalizado,
        long usuarioId,
        CancellationToken cancellationToken)
    {
        var partes = (textoCompleto ?? string.Empty).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var args = partes.Length > 1 ? partes[1..] : [];

        var ehAgendar = comandoNormalizado == "/agendar";
        var ehAgendarApp = comandoNormalizado == "/agendarapp"
            && args.Length > 0 && args[0].Trim().ToLowerInvariant() is "abrir" or "fechar";
        var ehAutorizar = comandoNormalizado == "/autorizar";
        if (!ehAgendar && !ehAgendarApp && !ehAutorizar) return null;

        if (_gerenciadorAgendamentos is null)
        {
            return new PreparoControleAgendamento(null, "Agendador protegido não configurado.");
        }

        if (ehAutorizar)
        {
            if (args.Length != 1) return new PreparoControleAgendamento(null, "Uso: /autorizar <id>");
            var validacao = _gerenciadorAgendamentos.ValidarAutorizacao(args[0]);
            return validacao.Sucesso
                ? new PreparoControleAgendamento(
                    $"{RoteadorComandosTelegram.PrefixoAcaoAutorizar}{validacao.Agendamento!.IdCurto}",
                    $"Executar AGORA o agendamento {validacao.MensagemPtBr}")
                : new PreparoControleAgendamento(null, validacao.MensagemPtBr);
        }

        var interpretado = ehAgendar
            ? InterpretadorAgendamento.TentarInterpretarAgendar(args, _gerenciadorAgendamentos.AgoraUtc, _gerenciadorAgendamentos.FusoLocal, out var solicitacao, out var erro)
            : InterpretadorAgendamento.TentarInterpretarAgendarApp(args, _gerenciadorAgendamentos.AgoraUtc, _gerenciadorAgendamentos.FusoLocal, out solicitacao, out erro);
        if (!interpretado || solicitacao is null) return new PreparoControleAgendamento(null, erro);

        var invalido = await _gerenciadorAgendamentos.ValidarSolicitacaoAsync(solicitacao, cancellationToken).ConfigureAwait(false);
        if (invalido is not null) return new PreparoControleAgendamento(null, invalido);

        var proposta = _gerenciadorAgendamentos.RegistrarProposta(usuarioId, solicitacao);
        return new PreparoControleAgendamento($"{RoteadorComandosTelegram.PrefixoAcaoAgendar}{proposta.IdProposta}", $"Agendar: {proposta.ResumoPtBr}");
    }

    private string ProcessarComandoAgendarApp(string[] argumentos)
    {
        if (_gerenciadorAgendamentos is null) return "Agendador protegido não configurado.";
        if (argumentos.Length == 0 || argumentos[0].Equals("listar", StringComparison.OrdinalIgnoreCase)) return FormatarListaAgendamentos(somenteApps: true);

        var sub = argumentos[0].Trim().ToLowerInvariant();
        if (sub == "cancelar" && argumentos.Length == 2) return _gerenciadorAgendamentos.Cancelar(argumentos[1]).MensagemPtBr;
        if (sub == "confirmar") return "A confirmação recente do N5 foi substituída: o fechamento agendado pede autorização no horário. Use /autorizar <id>.";
        if (sub is "abrir" or "fechar") return "Criar agendamento de aplicativo exige a confirmação crítica de uso único (60 s) e só é executado pelo canal do Telegram. Nada foi alterado.";
        return "Uso: /agendarapp [listar | abrir <app> <HH:mm|em 30m> | fechar <app> <HH:mm|em 30m> | cancelar <id>]";
    }

    private string ProcessarComandoCancelarAgendamento(string[] argumentos)
    {
        if (_gerenciadorAgendamentos is null) return "Agendador protegido não configurado.";
        return argumentos.Length == 1
            ? _gerenciadorAgendamentos.Cancelar(argumentos[0]).MensagemPtBr
            : "Uso: /cancelaragendamento <id>";
    }

    private string FormatarListaAgendamentos(bool somenteApps)
    {
        var todos = _gerenciadorAgendamentos!.Listar()
            .Where(a => !somenteApps || a.Acao is AcaoAgendamento.AbrirAplicativo or AcaoAgendamento.FecharAplicativo)
            .ToArray();
        var ativos = todos.Where(a => !a.EhTerminal).ToArray();
        if (ativos.Length == 0)
        {
            return somenteApps ? "Nenhum agendamento de aplicativo ativo." : "Nenhum agendamento ativo.";
        }

        var linhas = ativos.Select(a => $"- {_gerenciadorAgendamentos.DescreverCurto(a)}");
        var recentes = todos.Where(a => a.EhTerminal)
            .OrderByDescending(a => a.Historico.Count == 0 ? a.CriadoEmUtc : a.Historico[^1].EmUtc)
            .Take(3)
            .Select(a => $"- {a.IdCurto}: {_gerenciadorAgendamentos.DescreverAcao(a)} — {GerenciadorAgendamentosProtegidos.NomeEstado(a.Estado)}")
            .ToArray();
        var texto = $"Agendamentos ativos:{Environment.NewLine}{string.Join(Environment.NewLine, linhas)}";
        return recentes.Length == 0
            ? texto
            : $"{texto}{Environment.NewLine}Recentes:{Environment.NewLine}{string.Join(Environment.NewLine, recentes)}";
    }
}
