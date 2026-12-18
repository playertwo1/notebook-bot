using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Energia;

namespace NotebookBot.Core.Automacoes;

/// <summary>
/// Executa ações agendadas (apps e energia), trata callbacks da contagem regressiva de 30 s,
/// cancelamento, autorização explícita e recuperação após reinício do serviço.
/// </summary>
internal sealed class ExecutorAcoesAgendadas
{
    private readonly RepositorioEstadoAgendamentosInterno _estado;
    private readonly IExecutorAcoesEnergiaAgendadas _acoesEnergia;
    private readonly IControladorAplicativosAgendados _aplicativos;
    private readonly IProvedorInicioSistema? _provedorBoot;
    private readonly Func<string> _obterPerfilAtivo;
    private readonly Func<bool> _obterModoAutonomoAtivo;
    private readonly FormatadorAgendamentosProtegidos _formatador;
    private readonly Dictionary<Guid, ResultadoOperacaoEnergia> _resultadosContagem = [];

    public ExecutorAcoesAgendadas(
        RepositorioEstadoAgendamentosInterno estado,
        IExecutorAcoesEnergiaAgendadas acoesEnergia,
        IControladorAplicativosAgendados aplicativos,
        IProvedorInicioSistema? provedorBoot,
        Func<string> obterPerfilAtivo,
        Func<bool> obterModoAutonomoAtivo,
        FormatadorAgendamentosProtegidos formatador)
    {
        _estado = estado ?? throw new ArgumentNullException(nameof(estado));
        _acoesEnergia = acoesEnergia ?? throw new ArgumentNullException(nameof(acoesEnergia));
        _aplicativos = aplicativos ?? throw new ArgumentNullException(nameof(aplicativos));
        _provedorBoot = provedorBoot;
        _obterPerfilAtivo = obterPerfilAtivo ?? throw new ArgumentNullException(nameof(obterPerfilAtivo));
        _obterModoAutonomoAtivo = obterModoAutonomoAtivo ?? throw new ArgumentNullException(nameof(obterModoAutonomoAtivo));
        _formatador = formatador ?? throw new ArgumentNullException(nameof(formatador));
        _acoesEnergia.ContagemConcluida += AoContagemConcluida;
    }

    public ResultadoAgendamentoProtegido Cancelar(string? id)
    {
        var alvo = _estado.ObterPorId(id);
        if (alvo is null || alvo.EhTerminal)
        {
            return ResultadoAgendamentoProtegido.Falha("Agendamento ativo não encontrado.");
        }

        var agora = _estado.AgoraUtc;
        AgendamentoProtegido? atualizado;
        if (alvo.Estado == EstadoAgendamentoProtegido.Disparando)
        {
            var pendente = _acoesEnergia.ObterContagemPendente();
            if (alvo.ContagemEnergiaId is { } contagemId
                && pendente is { Cancelado: false, Executado: false }
                && pendente.Id == contagemId
                && _acoesEnergia.CancelarContagem(contagemId).Sucesso)
            {
                atualizado = _estado.AtualizarSe(
                    alvo.Id,
                    a => a.Estado == EstadoAgendamentoProtegido.Disparando,
                    a => RepositorioEstadoAgendamentosInterno.ComTransicao(
                        a,
                        EstadoAgendamentoProtegido.Cancelado,
                        "Cancelado pelo dono durante a contagem de 30 s.",
                        agora));
            }
            else
            {
                return ResultadoAgendamentoProtegido.Falha("O agendamento já está em execução e não pode mais ser cancelado.");
            }
        }
        else
        {
            atualizado = _estado.AtualizarSe(
                alvo.Id,
                a => a.Estado != EstadoAgendamentoProtegido.Disparando,
                a => RepositorioEstadoAgendamentosInterno.ComTransicao(
                    a,
                    EstadoAgendamentoProtegido.Cancelado,
                    "Cancelado pelo dono.",
                    agora));
        }

        if (atualizado is not null)
        {
            _estado.SinalizarPainel($"Agendamento {alvo.IdCurto} cancelado.");
        }

        return atualizado is null
            ? ResultadoAgendamentoProtegido.Falha("O agendamento já está em execução ou foi finalizado; nada foi alterado.")
            : ResultadoAgendamentoProtegido.Ok($"Agendamento {alvo.IdCurto} cancelado.", atualizado);
    }

    public ResultadoAgendamentoProtegido ValidarAutorizacao(string? id)
    {
        var alvo = _estado.ObterPorId(id);
        if (alvo is null || alvo.EhTerminal)
        {
            return ResultadoAgendamentoProtegido.Falha("Agendamento ativo não encontrado.");
        }

        if (alvo.Estado is not (EstadoAgendamentoProtegido.AguardandoAutorizacao or EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao))
        {
            return ResultadoAgendamentoProtegido.Falha(
                $"O agendamento {alvo.IdCurto} não está aguardando autorização (estado: {FormatadorAgendamentosProtegidos.NomeEstado(alvo.Estado)}).");
        }

        return ResultadoAgendamentoProtegido.Ok($"{_formatador.DescreverCurto(alvo)}.", alvo);
    }

    public async Task<ResultadoAgendamentoProtegido> AutorizarAsync(
        string? id,
        long usuarioId,
        CancellationToken cancellationToken = default)
    {
        await _estado.Ciclo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var validacao = ValidarAutorizacao(id);
            if (!validacao.Sucesso)
            {
                return validacao;
            }

            var alvo = validacao.Agendamento!;
            if (alvo.UsuarioId != usuarioId)
            {
                return ResultadoAgendamentoProtegido.Falha("Somente o dono que criou o agendamento pode autorizá-lo.");
            }

            var aviso = await ExecutarAsync(alvo, _estado.AgoraUtc, "Autorizado explicitamente pelo dono.", null, cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrEmpty(aviso))
            {
                return ResultadoAgendamentoProtegido.Falha(
                    "O agendamento mudou de estado ou já existe outra ação de energia em andamento; nada foi executado.");
            }

            var atual = _estado.ObterPorId(alvo.IdCurto);
            var sucesso = atual is not null
                && (atual.Estado is EstadoAgendamentoProtegido.Concluido or EstadoAgendamentoProtegido.Disparando);
            return sucesso
                ? ResultadoAgendamentoProtegido.Ok(aviso, atual)
                : ResultadoAgendamentoProtegido.Falha(aviso);
        }
        finally
        {
            _estado.Ciclo.Release();
        }
    }

    public async Task<IReadOnlyList<string>> RecuperarAposInicioAsync(CancellationToken cancellationToken = default)
    {
        await _estado.Ciclo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var avisos = new List<string>();
            var agora = _estado.AgoraUtc;
            DateTimeOffset? inicioBoot = null;
            try
            {
                inicioBoot = _provedorBoot?.ObterInicioSistemaUtc();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                inicioBoot = null;
            }

            foreach (var ag in _estado.ListarAtivos())
            {
                if (ag.Estado != EstadoAgendamentoProtegido.Disparando)
                {
                    if (ag.CiclosOciososConsecutivos != 0)
                    {
                        var estadoAtual = ag.Estado;
                        _estado.AtualizarSe(ag.Id, a => a.Estado == estadoAtual, a => a with { CiclosOciososConsecutivos = 0 });
                    }

                    continue;
                }

                var disparadoEm = ag.DisparadoEmUtc
                    ?? ag.Historico.LastOrDefault(h => h.Estado == EstadoAgendamentoProtegido.Disparando)?.EmUtc
                    ?? ag.ConfirmadoEmUtc;
                var bootNovo = inicioBoot is { } boot && boot > disparadoEm;

                if (bootNovo && ag.Acao == AcaoAgendamento.Reiniciar)
                {
                    Concluir(
                        ag,
                        agora,
                        GerenciadorAgendamentosProtegidos.AvisoRetornoReinicio,
                        avisos,
                        $"{GerenciadorAgendamentosProtegidos.AvisoRetornoReinicio} (agendamento {ag.IdCurto}). Nada será reexecutado.");
                }
                else if (bootNovo && ag.Acao == AcaoAgendamento.Desligar)
                {
                    Concluir(
                        ag,
                        agora,
                        GerenciadorAgendamentosProtegidos.AvisoRetornoDesligamento,
                        avisos,
                        $"Agendamento {ag.IdCurto}: {GerenciadorAgendamentosProtegidos.AvisoRetornoDesligamento}. Nada será reexecutado.");
                }
                else
                {
                    var motivo = bootNovo
                        ? "O Windows foi religado/reiniciado depois do disparo, mas esta ação não deixa evidência de conclusão; o resultado é incerto e a ação NÃO será reexecutada."
                        : "Somente o serviço reiniciou durante a execução (o Windows não reiniciou desde o disparo); o resultado é incerto e a ação NÃO será reexecutada.";
                    var atualizado = _estado.AtualizarSe(
                        ag.Id,
                        a => a.Estado == EstadoAgendamentoProtegido.Disparando,
                        a => RepositorioEstadoAgendamentosInterno.ComTransicao(
                            a with { UltimoAvisoPtBr = motivo },
                            EstadoAgendamentoProtegido.Interrompido,
                            motivo,
                            agora));
                    if (atualizado is not null)
                    {
                        _estado.Avisar(
                            avisos,
                            $"Agendamento {ag.IdCurto} ({FormatadorAgendamentosProtegidos.DescreverAcao(ag)}) INTERROMPIDO: {motivo} Verifique o estado do notebook.");
                    }
                }
            }

            return avisos;
        }
        finally
        {
            _estado.Ciclo.Release();
        }
    }

    public async Task<string> ExecutarAsync(
        AgendamentoProtegido ag,
        DateTimeOffset agora,
        string motivo,
        AvaliadorCicloAgendamentos.ContextoCiclo? ctx,
        CancellationToken ct,
        AcaoAgendamento? acaoEfetiva = null)
    {
        var acao = acaoEfetiva ?? ag.Acao;
        var ehEnergia = acao is AcaoAgendamento.Desligar or AcaoAgendamento.Reiniciar
            or AcaoAgendamento.Hibernar or AcaoAgendamento.Suspender;

        if (ehEnergia)
        {
            // Um único disparo de energia por ciclo; nunca em bloco ao voltar de uma suspensão (item 8).
            var contagemAtiva = _acoesEnergia.ObterContagemPendente() is { Cancelado: false, Executado: false };
            if ((ctx is not null && ctx.EnergiaDisparada) || contagemAtiva)
            {
                return string.Empty; // permanece no estado atual e tenta no próximo ciclo
            }
        }

        var estadoEsperado = ag.Estado;
        var disparado = _estado.AtualizarSe(
            ag.Id,
            a => a.Estado == estadoEsperado,
            a => RepositorioEstadoAgendamentosInterno.ComTransicao(
                a with { DisparadoEmUtc = agora },
                EstadoAgendamentoProtegido.Disparando,
                motivo,
                agora));
        if (disparado is null)
        {
            return string.Empty; // cancelado ou alterado durante a espera: nada é executado
        }

        if (ehEnergia)
        {
            ctx?.MarcarEnergiaDisparada();
        }

        ag = disparado;
        var rotulo = $"Agendamento {ag.IdCurto} ({FormatadorAgendamentosProtegidos.DescreverAcao(ag, acao)})";

        try
        {
            switch (acao)
            {
                case AcaoAgendamento.AbrirAplicativo:
                {
                    var slug = CatalogoAplicativosAutorizados.ObterDefinicao(ag.Aplicativo!.Value)!.Slug;
                    var res = await _aplicativos.AbrirAplicativoAsync(slug, ct).ConfigureAwait(false);
                    if (!res.Sucesso && res.SessaoIndisponivel && ag.ExecutarEmUtc is { } alvo
                        && agora - alvo <= GerenciadorAgendamentosProtegidos.ToleranciaAtraso)
                    {
                        _estado.AtualizarSe(
                            ag.Id,
                            a => a.Estado == EstadoAgendamentoProtegido.Disparando,
                            a => RepositorioEstadoAgendamentosInterno.ComTransicao(
                                a,
                                EstadoAgendamentoProtegido.Pendente,
                                "Sessão indisponível; nova tentativa no próximo ciclo (dentro da tolerância).",
                                agora));
                        return string.Empty;
                    }

                    return Finalizar(ag, agora, res.Sucesso, res.MensagemPtBr, rotulo);
                }

                case AcaoAgendamento.FecharAplicativo:
                {
                    var slug = CatalogoAplicativosAutorizados.ObterDefinicao(ag.Aplicativo!.Value)!.Slug;
                    var res = await _aplicativos.FecharAplicativoAsync(slug, confirmacaoRecenteValida: true, ct).ConfigureAwait(false);
                    return Finalizar(ag, agora, res.Sucesso, res.MensagemPtBr, rotulo);
                }

                case AcaoAgendamento.Hibernar:
                case AcaoAgendamento.Suspender:
                {
                    // O resultado só chega quando a chamada retorna (após a retomada); registra Concluido/Falhou aqui.
                    var tipo = acao == AcaoAgendamento.Hibernar ? TipoAcaoEnergiaCritica.Hibernar : TipoAcaoEnergiaCritica.Suspender;
                    var res = await _acoesEnergia.ExecutarAcaoImediataAsync(tipo, ct).ConfigureAwait(false);
                    return Finalizar(ag, _estado.AgoraUtc, res.Sucesso, res.MensagemPtBr, rotulo);
                }

                default:
                {
                    var tipo = acao == AcaoAgendamento.Desligar ? TipoAcaoEnergiaCritica.Desligar : TipoAcaoEnergiaCritica.Reiniciar;
                    var (res, contagem) = await _acoesEnergia.IniciarContagemRegressivaAsync(
                        tipo, _obterPerfilAtivo(), _obterModoAutonomoAtivo(), ct).ConfigureAwait(false);
                    if (!res.Sucesso || contagem is null)
                    {
                        return Finalizar(ag, agora, false, res.MensagemPtBr, rotulo);
                    }

                    // Mantém "Disparando" (o Windows pode reiniciar/desligar); o resultado real da contagem é aplicado por ID.
                    _estado.AtualizarSe(
                        ag.Id,
                        a => a.Estado == EstadoAgendamentoProtegido.Disparando,
                        a => a with { ContagemEnergiaId = contagem.Id, UltimoAvisoPtBr = res.MensagemPtBr });
                    var falhaImediata = AplicarResultadoContagem(contagem.Id); // contagem que já terminou antes de gravarmos o ID
                    return falhaImediata ?? $"{rotulo}: {res.MensagemPtBr}";
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var m = $"Falha inesperada ao executar ({ex.GetType().Name}); o resultado é incerto e a ação não será repetida.";
            _estado.AtualizarSe(
                ag.Id,
                a => a.Estado == EstadoAgendamentoProtegido.Disparando,
                a => RepositorioEstadoAgendamentosInterno.ComTransicao(
                    a with { UltimoAvisoPtBr = m },
                    EstadoAgendamentoProtegido.Falhou,
                    m,
                    agora));
            return $"{rotulo} FALHOU: {m}";
        }
    }

    public string? AplicarResultadoContagem(Guid contagemId)
    {
        ResultadoOperacaoEnergia? resultado;
        lock (_estado.Trava)
        {
            if (!_resultadosContagem.TryGetValue(contagemId, out resultado) || resultado.Sucesso)
            {
                return null;
            }
        }

        var ag = _estado.ListarAtivos().FirstOrDefault(a => a.ContagemEnergiaId == contagemId && a.Estado == EstadoAgendamentoProtegido.Disparando);
        if (ag is null)
        {
            return null;
        }

        var m = $"A contagem de 30 s terminou, mas a ação falhou: {resultado.MensagemPtBr}";
        var atualizado = _estado.AtualizarSe(
            ag.Id,
            a => a.Estado == EstadoAgendamentoProtegido.Disparando && a.ContagemEnergiaId == contagemId,
            a => RepositorioEstadoAgendamentosInterno.ComTransicao(
                a with { UltimoAvisoPtBr = m },
                EstadoAgendamentoProtegido.Falhou,
                m,
                _estado.AgoraUtc));
        if (atualizado is null)
        {
            return null;
        }

        var texto = $"Agendamento {ag.IdCurto} ({FormatadorAgendamentosProtegidos.DescreverAcao(ag)}) FALHOU: {m}";
        _estado.Enfileirar(texto);
        return texto;
    }

    public bool TemResultadoContagem(Guid contagemId)
    {
        lock (_estado.Trava)
        {
            return _resultadosContagem.ContainsKey(contagemId);
        }
    }

    private void AoContagemConcluida(ContagemEnergiaPendente contagem, ResultadoOperacaoEnergia resultado)
    {
        try
        {
            lock (_estado.Trava)
            {
                _resultadosContagem[contagem.Id] = resultado;
            }

            AplicarResultadoContagem(contagem.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Nunca propaga para a tarefa da contagem; o ciclo reaplica o resultado.
        }
    }

    private void Concluir(AgendamentoProtegido ag, DateTimeOffset agora, string motivo, List<string> avisos, string aviso)
    {
        var atualizado = _estado.AtualizarSe(
            ag.Id,
            a => a.Estado == EstadoAgendamentoProtegido.Disparando,
            a => RepositorioEstadoAgendamentosInterno.ComTransicao(
                a with { UltimoAvisoPtBr = motivo },
                EstadoAgendamentoProtegido.Concluido,
                motivo,
                agora));
        if (atualizado is not null)
        {
            _estado.Avisar(avisos, aviso);
        }
    }

    private string Finalizar(AgendamentoProtegido ag, DateTimeOffset agora, bool sucesso, string mensagem, string rotulo)
    {
        _estado.AtualizarSe(
            ag.Id,
            a => a.Estado == EstadoAgendamentoProtegido.Disparando,
            a => RepositorioEstadoAgendamentosInterno.ComTransicao(
                a with { UltimoAvisoPtBr = mensagem },
                sucesso ? EstadoAgendamentoProtegido.Concluido : EstadoAgendamentoProtegido.Falhou,
                mensagem,
                agora));
        return sucesso ? $"{rotulo} concluído: {mensagem}" : $"{rotulo} FALHOU: {mensagem}";
    }
}
