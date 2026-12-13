namespace NotebookBot.Core.Energia;

public sealed record ResumoPreDesligamento(
    string PerfilAtivo,
    bool ModoAutonomoAtivo,
    bool NaTomada,
    int? NivelBateriaPercentual,
    string ObservacoesPtBr);

public sealed record ContagemEnergiaPendente(
    Guid Id,
    TipoAcaoEnergiaCritica Acao,
    DateTimeOffset IniciadoEmUtc,
    DateTimeOffset ExecutaEmUtc,
    ResumoPreDesligamento Resumo,
    bool Cancelado,
    bool Executado);

/// <summary>
/// Executa ações básicas de energia (suspender, hibernar, reiniciar, desligar) com contagem regressiva
/// não bloqueante de 30s cancelável e resumo pré-desligamento (N4.6, D11, D17).
/// Nunca substitui hibernação indisponível por desligamento e nunca suporta despertar remoto.
/// </summary>
public sealed class GerenciadorAcoesEnergia : IDisposable
{
    public static readonly TimeSpan PrazoContagemPadrao = TimeSpan.FromSeconds(30);

    private readonly IControleEnergia _controleEnergia;
    private readonly IRelogio _relogio;
    private readonly Func<TimeSpan, CancellationToken, Task> _aguardarAsync;
    private readonly Func<CancellationToken, Task<string>>? _obterAlertaTrabalhoAtivoAsync;
    private readonly Func<ResumoPreDesligamento, CancellationToken, Task>? _aoGerarResumoAsync;
    private readonly Func<ContagemEnergiaPendente, CancellationToken, Task>? _aoIniciarContagemAsync;
    private readonly object _trava = new();

    private ContagemEnergiaPendente? _contagemAtual;
    private CancellationTokenSource? _ctsContagemAtual;

    /// <param name="aoGerarResumoAsync">Gancho de avisos (N7.4): recebe o resumo pré-desligamento (D4 item 26). Falhas são isoladas.</param>
    /// <param name="aoIniciarContagemAsync">Gancho de avisos (N7.4): avisa desligamento/reinício agendado (D4 itens 2 e 3). Falhas são isoladas.</param>
    public GerenciadorAcoesEnergia(
        IControleEnergia controleEnergia,
        IRelogio relogio,
        Func<TimeSpan, CancellationToken, Task>? aguardarAsync = null,
        Func<CancellationToken, Task<string>>? obterAlertaTrabalhoAtivoAsync = null,
        Func<ResumoPreDesligamento, CancellationToken, Task>? aoGerarResumoAsync = null,
        Func<ContagemEnergiaPendente, CancellationToken, Task>? aoIniciarContagemAsync = null)
    {
        _controleEnergia = controleEnergia ?? throw new ArgumentNullException(nameof(controleEnergia));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _aguardarAsync = aguardarAsync ?? Task.Delay;
        _obterAlertaTrabalhoAtivoAsync = obterAlertaTrabalhoAtivoAsync;
        _aoGerarResumoAsync = aoGerarResumoAsync;
        _aoIniciarContagemAsync = aoIniciarContagemAsync;
    }

    public event Action<ContagemEnergiaPendente, ResultadoOperacaoEnergia>? ContagemConcluida;

    public ContagemEnergiaPendente? ObterContagemPendente()
    {
        lock (_trava)
        {
            return _contagemAtual;
        }
    }

    public async Task<ResumoPreDesligamento> GerarResumoPreDesligamentoAsync(
        string perfilAtivo,
        bool modoAutonomoAtivo,
        CancellationToken cancellationToken = default)
    {
        var estado = await _controleEnergia.ConsultarEstadoEnergiaAsync(cancellationToken).ConfigureAwait(false);
        var bateriaTexto = estado.NivelBateriaPercentual.HasValue ? $"{estado.NivelBateriaPercentual.Value}%" : "indisponível";
        var alimentacao = estado.NaTomada ? "na tomada" : "na bateria";
        var obs = $"Alimentação: {alimentacao}; bateria: {bateriaTexto}; perfil: {perfilAtivo}; modo autônomo: {(modoAutonomoAtivo ? "ativo" : "inativo")}.";

        if (_obterAlertaTrabalhoAtivoAsync is not null)
        {
            var alertaTrabalho = await _obterAlertaTrabalhoAtivoAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(alertaTrabalho))
            {
                obs = $"{obs} {alertaTrabalho}";
            }
        }

        var resumo = new ResumoPreDesligamento(
            PerfilAtivo: perfilAtivo,
            ModoAutonomoAtivo: modoAutonomoAtivo,
            NaTomada: estado.NaTomada,
            NivelBateriaPercentual: estado.NivelBateriaPercentual,
            ObservacoesPtBr: obs);

        if (_aoGerarResumoAsync is not null)
        {
            try
            {
                await _aoGerarResumoAsync(resumo, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // O resumo de avisos é informativo: falha nele não pode impedir a contagem de energia.
            }
        }

        return resumo;
    }

    public async Task<(ResultadoOperacaoEnergia Resultado, ContagemEnergiaPendente? Contagem)> IniciarContagemRegressivaAsync(
        TipoAcaoEnergiaCritica acao,
        string perfilAtivo,
        bool modoAutonomoAtivo,
        CancellationToken cancellationToken = default)
    {
        if (acao is not (TipoAcaoEnergiaCritica.Desligar or TipoAcaoEnergiaCritica.Reiniciar))
        {
            return (ResultadoOperacaoEnergia.Falha("A contagem regressiva de 30s aplica-se apenas a desligar ou reiniciar."), null);
        }

        var resumo = await GerarResumoPreDesligamentoAsync(perfilAtivo, modoAutonomoAtivo, cancellationToken)
            .ConfigureAwait(false);

        var agora = _relogio.AgoraUtc.ToUniversalTime();
        var contagem = new ContagemEnergiaPendente(
            Id: Guid.NewGuid(),
            Acao: acao,
            IniciadoEmUtc: agora,
            ExecutaEmUtc: agora.Add(PrazoContagemPadrao),
            Resumo: resumo,
            Cancelado: false,
            Executado: false);

        CancellationTokenSource cts;
        lock (_trava)
        {
            if (_contagemAtual is { Cancelado: false, Executado: false })
            {
                return (ResultadoOperacaoEnergia.Falha("Já existe uma contagem regressiva de energia em andamento. Cancele-a antes de iniciar outra."), _contagemAtual);
            }

            _ctsContagemAtual?.Dispose();
            cts = new CancellationTokenSource();
            _ctsContagemAtual = cts;
            _contagemAtual = contagem;
        }

        _ = ExecutarAposPrazoNaoBloqueanteAsync(contagem.Id, cts.Token);

        if (_aoIniciarContagemAsync is not null)
        {
            try
            {
                await _aoIniciarContagemAsync(contagem, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Aviso de desligamento/reinício é secundário: a contagem já está agendada.
            }
        }

        var nomeAcao = acao == TipoAcaoEnergiaCritica.Desligar ? "Desligamento" : "Reinicialização";
        return (
            ResultadoOperacaoEnergia.Ok(
                $"{nomeAcao} agendado em {PrazoContagemPadrao.TotalSeconds:0}s (cancelável com /cancelar). Resumo: {resumo.ObservacoesPtBr}"),
            contagem);
    }

    public ResultadoOperacaoEnergia CancelarContagem(Guid? id = null)
    {
        CancellationTokenSource? ctsParaCancelar = null;
        ContagemEnergiaPendente? cancelada = null;

        lock (_trava)
        {
            if (_contagemAtual is null || _contagemAtual.Cancelado || _contagemAtual.Executado)
            {
                return ResultadoOperacaoEnergia.Falha("Não há contagem regressiva de energia pendente para cancelar.");
            }

            if (id.HasValue && _contagemAtual.Id != id.Value)
            {
                return ResultadoOperacaoEnergia.Falha("Identificador de contagem não corresponde à ação pendente.");
            }

            _contagemAtual = _contagemAtual with { Cancelado = true };
            cancelada = _contagemAtual;
            ctsParaCancelar = _ctsContagemAtual;
        }

        try
        {
            ctsParaCancelar?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        return ResultadoOperacaoEnergia.Ok($"Contagem regressiva de '{cancelada.Acao}' cancelada com segurança.");
    }

    public async Task<ResultadoOperacaoEnergia?> ProcessarContagemSeVencidaAsync(CancellationToken cancellationToken = default)
    {
        ContagemEnergiaPendente? pendente;
        lock (_trava)
        {
            pendente = _contagemAtual;
        }

        if (pendente is null || pendente.Cancelado || pendente.Executado)
        {
            return null;
        }

        if (_relogio.AgoraUtc.ToUniversalTime() < pendente.ExecutaEmUtc)
        {
            return null;
        }

        return await ConcluirContagemAsync(pendente.Id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ResultadoOperacaoEnergia> ExecutarAcaoImediataAsync(
        TipoAcaoEnergiaCritica acao,
        CancellationToken cancellationToken = default)
    {
        switch (acao)
        {
            case TipoAcaoEnergiaCritica.Suspender:
                return await _controleEnergia.SuspenderAsync(cancellationToken).ConfigureAwait(false);

            case TipoAcaoEnergiaCritica.Hibernar:
                var disponivel = await _controleEnergia.ConsultarDisponibilidadeHibernacaoAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (!disponivel)
                {
                    return ResultadoOperacaoEnergia.Falha(
                        "Hibernação indisponível no Windows (powercfg /a). Nenhuma ação foi executada e o desligamento NÃO foi usado como substituto.",
                        avisoIndisponibilidade: true);
                }

                return await _controleEnergia.HibernarAsync(cancellationToken).ConfigureAwait(false);

            default:
                return ResultadoOperacaoEnergia.Falha("Use a contagem regressiva de 30s para desligar ou reiniciar.");
        }
    }

    private async Task ExecutarAposPrazoNaoBloqueanteAsync(Guid contagemId, CancellationToken cancellationToken)
    {
        try
        {
            await _aguardarAsync(PrazoContagemPadrao, cancellationToken).ConfigureAwait(false);
            if (!cancellationToken.IsCancellationRequested)
            {
                await ConcluirContagemAsync(contagemId, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<ResultadoOperacaoEnergia?> ConcluirContagemAsync(Guid contagemId, CancellationToken cancellationToken)
    {
        ContagemEnergiaPendente? alvo;
        lock (_trava)
        {
            if (_contagemAtual is null
                || _contagemAtual.Id != contagemId
                || _contagemAtual.Cancelado
                || _contagemAtual.Executado)
            {
                return null;
            }

            _contagemAtual = _contagemAtual with { Executado = true };
            alvo = _contagemAtual;
        }

        var resultado = alvo.Acao == TipoAcaoEnergiaCritica.Desligar
            ? await _controleEnergia.DesligarAsync(cancellationToken).ConfigureAwait(false)
            : await _controleEnergia.ReiniciarAsync(cancellationToken).ConfigureAwait(false);

        ContagemConcluida?.Invoke(alvo, resultado);
        return resultado;
    }

    public void Dispose()
    {
        lock (_trava)
        {
            _ctsContagemAtual?.Dispose();
            _ctsContagemAtual = null;
        }
    }
}
