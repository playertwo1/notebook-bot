namespace NotebookBot.Core.Energia;

public sealed record EstadoAnteriorModoAutonomo(
    AcaoTampa? AcaoTampaTomada,
    AcaoTampa? AcaoTampaBateria,
    bool TelaEstavaApagada,
    bool SuspensaoEstavaInibida,
    PlanoEnergiaBase? PlanoEnergiaOriginal = null,
    string? EsquemaEnergiaOriginalId = null);

public sealed record EstadoModosEnergia(
    bool ModoAutonomoAtivo,
    bool ModoTransporteAtivo,
    DateTimeOffset? AutonomoIniciadoEmUtc,
    DateTimeOffset? AutonomoExpiraEmUtc,
    int NivelCriticoBateriaPercentual,
    bool EscolhaExplicitaTampaRegistrada,
    AcaoTampa? AcaoTampaTomadaAtual,
    AcaoTampa? AcaoTampaBateriaAtual,
    bool RestauracaoAutonomoPendente = false);

/// <summary>
/// Fachada pública para configurações de tampa, modo /autonomo [duração] e modo /transporte (N4.1, N4.4, D6).
/// Persiste snapshot original AC/DC e respectivo plano antes da primeira escrita temporária,
/// conserva configurações atuais da tampa até escolha explícita e realiza recuperação idempotente pós-reinício
/// sem sobrescrever mudanças manuais ou planos diferentes e sem ligar a tela no boot.
/// </summary>
public sealed class GerenciadorModosEnergia : IDisposable
{
    private readonly SemaphoreSlim _semaforoOperacao = new(1, 1);
    private readonly EstadoInternoModosEnergia _estado;
    private readonly GuardaEstadoTampaETela _guarda;
    private readonly RestauradorPendenteModoAutonomo _restaurador;
    private readonly CoordenadorTransicaoModoAutonomo _coordenador;
    private readonly AvaliadorAlertasBateriaModoAutonomo _avaliadorAlertas;

    public GerenciadorModosEnergia(
        IControleEnergia controleEnergia,
        IControleTela controleTela,
        IRelogio relogio,
        IRepositorioEstadoModosEnergia? repositorioEstado = null)
    {
        ArgumentNullException.ThrowIfNull(controleEnergia);
        ArgumentNullException.ThrowIfNull(controleTela);
        ArgumentNullException.ThrowIfNull(relogio);

        _estado = new EstadoInternoModosEnergia(relogio, repositorioEstado ?? new RepositorioEstadoModosEnergiaEmMemoria());
        _guarda = new GuardaEstadoTampaETela(controleEnergia, controleTela, _estado);
        _restaurador = new RestauradorPendenteModoAutonomo(controleEnergia, controleTela, _estado);
        _coordenador = new CoordenadorTransicaoModoAutonomo(controleEnergia, controleTela, relogio, _estado, _guarda, _restaurador);
        _avaliadorAlertas = new AvaliadorAlertasBateriaModoAutonomo(controleEnergia, relogio, _estado, _restaurador, _coordenador);

        _estado.CarregarEstadoPersistidoInicial();
    }

    public void Dispose() => _semaforoOperacao.Dispose();

    public EstadoModosEnergia ObterEstadoAtual() => _estado.ObterSnapshotPublico();

    public void DefinirNivelCriticoBateria(int percentual)
    {
        if (percentual is < 5 or > 50)
        {
            throw new ArgumentOutOfRangeException(nameof(percentual), "O nível crítico de bateria deve estar entre 5% e 50%.");
        }

        lock (_estado.Trava)
        {
            _estado.NivelCriticoBateriaPercentual = percentual;
        }
    }

    public async Task<ResultadoOperacaoEnergia> RecuperarAposReinicioAsync(CancellationToken cancellationToken = default)
    {
        await _semaforoOperacao.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _restaurador.RecuperarAposReinicioInternoAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _semaforoOperacao.Release();
        }
    }

    public async Task<ResultadoOperacaoEnergia> DefinirAcaoTampaExplicitaAsync(
        TipoAlimentacao alimentacao,
        AcaoTampa acao,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(acao))
        {
            return ResultadoOperacaoEnergia.Falha("Ação de tampa inválida.");
        }

        await _semaforoOperacao.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _guarda.DefinirAcaoTampaExplicitaInternoAsync(alimentacao, acao, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _semaforoOperacao.Release();
        }
    }

    public async Task<ResultadoOperacaoEnergia> AtivarModoAutonomoAsync(
        TimeSpan? duracao = null,
        CancellationToken cancellationToken = default)
    {
        if (duracao.HasValue && duracao.Value <= TimeSpan.Zero)
        {
            return ResultadoOperacaoEnergia.Falha("A duração do modo autônomo deve ser positiva.");
        }

        await _semaforoOperacao.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _coordenador.AtivarModoAutonomoInternoAsync(duracao, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _semaforoOperacao.Release();
        }
    }

    public async Task<ResultadoOperacaoEnergia> SairModoAutonomoAsync(CancellationToken cancellationToken = default)
    {
        await _semaforoOperacao.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _coordenador.SairModoAutonomoInternoAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _semaforoOperacao.Release();
        }
    }

    public async Task<ResultadoOperacaoEnergia> AtivarModoTransporteAsync(
        bool preferirHibernacao = false,
        CancellationToken cancellationToken = default)
    {
        await _semaforoOperacao.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _guarda.AtivarModoTransporteInternoAsync(preferirHibernacao, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _semaforoOperacao.Release();
        }
    }

    public async Task<IReadOnlyList<string>> AvaliarEventosModoAutonomoAsync(CancellationToken cancellationToken = default)
    {
        await _semaforoOperacao.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _avaliadorAlertas.AvaliarEventosInternoAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _semaforoOperacao.Release();
        }
    }

    public static bool TentarInterpretarDuracao(string? texto, out TimeSpan duracao) =>
        AvaliadorAlertasBateriaModoAutonomo.TentarInterpretarDuracao(texto, out duracao);
}
