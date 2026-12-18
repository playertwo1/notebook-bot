using NotebookBot.Core;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;

namespace NotebookBot.Service.Painel;

/// <summary>
/// Valida e executa as ações pedidas pela janela do painel (N8.1 itens 3 e D20). Energia só entra pela contagem
/// cancelável de 30 s do gerenciador; nada de energia é executado direto daqui.
/// </summary>
public sealed class ProcessadorAcoesPainel
{
    /// <summary>Solicitação com data mais antiga que isto é recusada (D20).</summary>
    public static readonly TimeSpan JanelaPassado = ContratoPainel.ValidadeSolicitacao;

    /// <summary>Tolerância para relógio do lado da bandeja adiantado.</summary>
    public static readonly TimeSpan ToleranciaFuturo = TimeSpan.FromSeconds(5);

    /// <summary>Por quanto tempo um IdSolicitacao fica registrado contra repetição.</summary>
    public static readonly TimeSpan ValidadeAntiReplay = TimeSpan.FromMinutes(2);

    private readonly IRelogio _relogio;
    private readonly GerenciadorAcoesEnergia _acoesEnergia;
    private readonly GerenciadorPerfisEnergia _perfis;
    private readonly IFonteAgendamentosPainel _agendamentos;
    private readonly IFonteAplicativosPainel _aplicativos;
    private readonly IControleTela _controleTela;
    private readonly Func<bool> _obterModoAutonomoAtivo;
    private readonly ISinalPainel? _sinalPainel;
    private readonly object _trava = new();
    private readonly Dictionary<Guid, DateTimeOffset> _idsRegistrados = new();

    public ProcessadorAcoesPainel(
        IRelogio relogio,
        GerenciadorAcoesEnergia acoesEnergia,
        GerenciadorPerfisEnergia perfis,
        IFonteAgendamentosPainel agendamentos,
        IFonteAplicativosPainel aplicativos,
        IControleTela controleTela,
        Func<bool>? obterModoAutonomoAtivo = null,
        ISinalPainel? sinalPainel = null)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _acoesEnergia = acoesEnergia ?? throw new ArgumentNullException(nameof(acoesEnergia));
        _perfis = perfis ?? throw new ArgumentNullException(nameof(perfis));
        _agendamentos = agendamentos ?? throw new ArgumentNullException(nameof(agendamentos));
        _aplicativos = aplicativos ?? throw new ArgumentNullException(nameof(aplicativos));
        _controleTela = controleTela ?? throw new ArgumentNullException(nameof(controleTela));
        _obterModoAutonomoAtivo = obterModoAutonomoAtivo ?? (() => false);
        _sinalPainel = sinalPainel;
    }

    public async Task<ResultadoAcaoPainelIpc> ProcessarAsync(
        SolicitacaoAcaoPainelIpc solicitacao,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(solicitacao);
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        var id = solicitacao.IdSolicitacao;

        if (id == Guid.Empty)
        {
            return Falha(id, "A solicitação não tem identificador; nada foi feito.");
        }

        var solicitadoEm = solicitacao.SolicitadoEmUtc.ToUniversalTime();
        if (solicitadoEm < agora.Subtract(JanelaPassado) || solicitadoEm > agora.Add(ToleranciaFuturo))
        {
            return Falha(id, "A solicitação expirou ou tem horário inválido. Repita a ação pela janela do painel.");
        }

        lock (_trava)
        {
            var expirados = _idsRegistrados.Where(p => agora - p.Value > ValidadeAntiReplay).Select(p => p.Key).ToArray();
            foreach (var expirado in expirados)
            {
                _idsRegistrados.Remove(expirado);
            }

            if (_idsRegistrados.ContainsKey(id))
            {
                return Falha(id, "Solicitação repetida recusada; a ação já foi processada.");
            }

            _idsRegistrados[id] = agora;
        }

        if (ExigeConfirmacaoLocal(solicitacao.Acao) && !solicitacao.ConfirmadoLocalmente)
        {
            return Falha(id, "Esta ação exige confirmação na janela do painel. Nada foi executado.");
        }

        try
        {
            return await ExecutarAsync(solicitacao, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Falha(id, $"Não foi possível concluir a ação ({ex.GetType().Name}). Verifique o serviço antes de tentar de novo.");
        }
    }

    private async Task<ResultadoAcaoPainelIpc> ExecutarAsync(SolicitacaoAcaoPainelIpc solicitacao, CancellationToken cancellationToken)
    {
        var id = solicitacao.IdSolicitacao;
        switch (solicitacao.Acao)
        {
            case AcaoPainel.ApagarTela:
            {
                var resultado = await _controleTela.ApagarTelaSemBloquearAsync(cancellationToken).ConfigureAwait(false);
                return Converter(id, resultado.Sucesso, resultado.MensagemPtBr);
            }

            case AcaoPainel.AplicarPerfil:
            {
                var resultado = await _perfis
                    .AplicarPerfilAsync(solicitacao.Argumento ?? string.Empty, origemAutomatica: false, cancellationToken)
                    .ConfigureAwait(false);
                return Converter(id, resultado.Sucesso, resultado.MensagemPtBr);
            }

            case AcaoPainel.CancelarAgendamento:
            {
                var resultado = _agendamentos.Cancelar(solicitacao.Argumento);
                return Converter(id, resultado.Sucesso, resultado.MensagemPtBr);
            }

            case AcaoPainel.IniciarDesligamento:
                return await IniciarContagemAsync(id, TipoAcaoEnergiaCritica.Desligar, cancellationToken).ConfigureAwait(false);

            case AcaoPainel.IniciarReinicio:
                return await IniciarContagemAsync(id, TipoAcaoEnergiaCritica.Reiniciar, cancellationToken).ConfigureAwait(false);

            case AcaoPainel.IniciarHibernacao:
                return await IniciarContagemAsync(id, TipoAcaoEnergiaCritica.Hibernar, cancellationToken).ConfigureAwait(false);

            case AcaoPainel.IniciarSuspensao:
                return await IniciarContagemAsync(id, TipoAcaoEnergiaCritica.Suspender, cancellationToken).ConfigureAwait(false);

            case AcaoPainel.CancelarContagem:
            {
                var resultado = _acoesEnergia.CancelarContagem();
                return Converter(id, resultado.Sucesso, resultado.MensagemPtBr);
            }

            case AcaoPainel.AbrirAplicativo:
            {
                var resultado = await _aplicativos.AbrirAplicativoAsync(solicitacao.Argumento, cancellationToken).ConfigureAwait(false);
                _sinalPainel?.Sinalizar("Estado de aplicativo alterado.");
                return Converter(id, resultado.Sucesso, resultado.MensagemPtBr);
            }

            case AcaoPainel.FecharAplicativo:
            {
                // A confirmação local já foi exigida acima; ela substitui a confirmação recente do Telegram.
                var resultado = await _aplicativos
                    .FecharAplicativoAsync(solicitacao.Argumento, confirmacaoRecenteValida: true, cancellationToken)
                    .ConfigureAwait(false);
                _sinalPainel?.Sinalizar("Estado de aplicativo alterado.");
                return Converter(id, resultado.Sucesso, resultado.MensagemPtBr);
            }

            default:
                return Falha(id, "Ação do painel não reconhecida.");
        }
    }

    private async Task<ResultadoAcaoPainelIpc> IniciarContagemAsync(
        Guid id,
        TipoAcaoEnergiaCritica acao,
        CancellationToken cancellationToken)
    {
        var (resultado, _) = await _acoesEnergia
            .IniciarContagemRegressivaAsync(acao, _perfis.PerfilAtivoId, _obterModoAutonomoAtivo(), cancellationToken)
            .ConfigureAwait(false);
        return Converter(id, resultado.Sucesso, resultado.MensagemPtBr);
    }

    private static bool ExigeConfirmacaoLocal(AcaoPainel acao)
        => acao is AcaoPainel.IniciarDesligamento
            or AcaoPainel.IniciarReinicio
            or AcaoPainel.IniciarHibernacao
            or AcaoPainel.IniciarSuspensao
            or AcaoPainel.FecharAplicativo;

    private static ResultadoAcaoPainelIpc Converter(Guid id, bool sucesso, string mensagemPtBr)
        => new(id, sucesso, SanitizadorLogSeguro.SanitizarTexto(mensagemPtBr, 400));

    private static ResultadoAcaoPainelIpc Falha(Guid id, string mensagemPtBr)
        => new(id, false, mensagemPtBr);
}
