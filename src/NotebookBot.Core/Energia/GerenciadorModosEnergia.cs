using NotebookBot.Core.Ipc;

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
/// Gerencia configurações de tampa, modo /autonomo [duração] e modo /transporte (N4.1, N4.4, D6).
/// Persiste snapshot original AC/DC e respectivo plano antes da primeira escrita temporária,
/// conserva configurações atuais da tampa até escolha explícita e realiza recuperação idempotente pós-reinício
/// sem sobrescrever mudanças manuais ou planos diferentes e sem ligar a tela no boot.
/// </summary>
public sealed class GerenciadorModosEnergia : IDisposable
{
    private sealed class PendenciasRestauracaoAutonomo
    {
        public bool TampaTomada { get; set; }
        public bool TampaBateria { get; set; }
        public bool ReacenderTela { get; set; }
        public bool InibicaoSuspensao { get; set; }

        public bool PossuiAlguma => TampaTomada || TampaBateria || ReacenderTela || InibicaoSuspensao;

        public void Limpar()
        {
            TampaTomada = false;
            TampaBateria = false;
            ReacenderTela = false;
            InibicaoSuspensao = false;
        }

        public PendenciasRestauracaoDuraveis ParaDuravel() =>
            new(TampaTomada, TampaBateria, ReacenderTela, InibicaoSuspensao);
    }

    private sealed record ResultadoExecucaoRestauracao(
        IReadOnlyList<string> Falhas,
        IReadOnlyList<string> Restaurados,
        IReadOnlyList<string> ObservacoesPreservadas,
        bool AlgumSimulado,
        bool AlgumIndisponivel,
        bool CanceladoPeloChamador);

    private readonly IControleEnergia _controleEnergia;
    private readonly IControleTela _controleTela;
    private readonly IRelogio _relogio;
    private readonly IRepositorioEstadoModosEnergia _repositorioEstado;
    private readonly object _trava = new();
    private readonly SemaphoreSlim _semaforoOperacao = new(1, 1);

    private bool _modoAutonomoAtivo;
    private bool _modoTransporteAtivo;
    private DateTimeOffset? _autonomoIniciadoEmUtc;
    private DateTimeOffset? _autonomoExpiraEmUtc;
    private int _nivelCriticoBateriaPercentual = 10;
    private bool _escolhaExplicitaTampaRegistrada;
    private AcaoTampa? _acaoTampaTomadaAtual;
    private AcaoTampa? _acaoTampaBateriaAtual;
    private EstadoAnteriorModoAutonomo? _estadoAnteriorAutonomo;
    private readonly PendenciasRestauracaoAutonomo _pendenciasRestauracao = new();
    private AcaoTampa? _valorTemporarioTampaTomada;
    private AcaoTampa? _valorTemporarioTampaBateria;
    private bool _recuperacaoPosReinicioPendente;
    private bool _origemInterruptaEstavaAtiva;
    private string? _erroCarregamentoPersistido;
    private bool? _ultimoNaTomada;
    private bool _alertaTampaFechadaBateriaEmitido;
    private bool _alertaBateriaCriticaEmitido;

    public GerenciadorModosEnergia(
        IControleEnergia controleEnergia,
        IControleTela controleTela,
        IRelogio relogio,
        IRepositorioEstadoModosEnergia? repositorioEstado = null)
    {
        _controleEnergia = controleEnergia ?? throw new ArgumentNullException(nameof(controleEnergia));
        _controleTela = controleTela ?? throw new ArgumentNullException(nameof(controleTela));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _repositorioEstado = repositorioEstado ?? new RepositorioEstadoModosEnergiaEmMemoria();

        CarregarEstadoPersistidoInicial();
    }

    public void Dispose() => _semaforoOperacao.Dispose();

    public EstadoModosEnergia ObterEstadoAtual()
    {
        lock (_trava)
        {
            return new EstadoModosEnergia(
                ModoAutonomoAtivo: _modoAutonomoAtivo,
                ModoTransporteAtivo: _modoTransporteAtivo,
                AutonomoIniciadoEmUtc: _autonomoIniciadoEmUtc,
                AutonomoExpiraEmUtc: _autonomoExpiraEmUtc,
                NivelCriticoBateriaPercentual: _nivelCriticoBateriaPercentual,
                EscolhaExplicitaTampaRegistrada: _escolhaExplicitaTampaRegistrada,
                AcaoTampaTomadaAtual: _acaoTampaTomadaAtual,
                AcaoTampaBateriaAtual: _acaoTampaBateriaAtual,
                RestauracaoAutonomoPendente: _pendenciasRestauracao.PossuiAlguma || _erroCarregamentoPersistido is not null);
        }
    }

    public void DefinirNivelCriticoBateria(int percentual)
    {
        if (percentual is < 5 or > 50)
        {
            throw new ArgumentOutOfRangeException(nameof(percentual), "O nível crítico de bateria deve estar entre 5% e 50%.");
        }

        lock (_trava)
        {
            _nivelCriticoBateriaPercentual = percentual;
        }
    }

    public async Task<ResultadoOperacaoEnergia> RecuperarAposReinicioAsync(CancellationToken cancellationToken = default)
    {
        await _semaforoOperacao.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RecuperarAposReinicioInternoAsync(cancellationToken).ConfigureAwait(false);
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
            if (acao == AcaoTampa.Hibernar)
            {
                var hibernacaoDisponivel = await _controleEnergia.ConsultarDisponibilidadeHibernacaoAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (!hibernacaoDisponivel)
                {
                    return ResultadoOperacaoEnergia.Falha(
                        "Hibernação indisponível no Windows (powercfg /a). A ação da tampa não foi alterada e não foi substituída por desligamento.",
                        avisoIndisponibilidade: true);
                }
            }

            var resultado = await _controleEnergia.DefinirAcaoTampaAsync(alimentacao, acao, cancellationToken)
                .ConfigureAwait(false);
            if (!resultado.Sucesso)
            {
                return resultado;
            }

            bool precisouPersistir;
            lock (_trava)
            {
                precisouPersistir = _modoAutonomoAtivo
                    || _pendenciasRestauracao.PossuiAlguma
                    || _recuperacaoPosReinicioPendente
                    || _erroCarregamentoPersistido is not null;

                _escolhaExplicitaTampaRegistrada = true;
                if (alimentacao == TipoAlimentacao.Tomada)
                {
                    _acaoTampaTomadaAtual = acao;
                    _pendenciasRestauracao.TampaTomada = false;
                    _valorTemporarioTampaTomada = null;
                }
                else
                {
                    _acaoTampaBateriaAtual = acao;
                    _pendenciasRestauracao.TampaBateria = false;
                    _valorTemporarioTampaBateria = null;
                }

                if (!_modoAutonomoAtivo && !_pendenciasRestauracao.PossuiAlguma)
                {
                    _estadoAnteriorAutonomo = null;
                    _recuperacaoPosReinicioPendente = false;
                    _erroCarregamentoPersistido = null;
                }
            }

            if (precisouPersistir)
            {
                await PersistirEstadoAtualMelhorEsforcoAsync(CancellationToken.None).ConfigureAwait(false);
            }

            return resultado;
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
            var estadoEnergia = await _controleEnergia.ConsultarEstadoEnergiaAsync(cancellationToken).ConfigureAwait(false);
            var estadoTela = await _controleTela.ConsultarEstadoTelaAsync(cancellationToken).ConfigureAwait(false);

            bool jaEstavaAtivo;
            EstadoAnteriorModoAutonomo? anteriorExistente;
            bool pendenciaTomadaExistente;
            bool pendenciaBateriaExistente;
            bool pendenciaTelaExistente;
            bool pendenciaInibicaoExistente;
            AcaoTampa? valorTempTomadaExistente;
            AcaoTampa? valorTempBateriaExistente;
            int nivelCritico;

            lock (_trava)
            {
                jaEstavaAtivo = _modoAutonomoAtivo;
                anteriorExistente = _estadoAnteriorAutonomo;
                pendenciaTomadaExistente = _pendenciasRestauracao.TampaTomada;
                pendenciaBateriaExistente = _pendenciasRestauracao.TampaBateria;
                pendenciaTelaExistente = _pendenciasRestauracao.ReacenderTela;
                pendenciaInibicaoExistente = _pendenciasRestauracao.InibicaoSuspensao;
                valorTempTomadaExistente = _valorTemporarioTampaTomada;
                valorTempBateriaExistente = _valorTemporarioTampaBateria;
                nivelCritico = _nivelCriticoBateriaPercentual;
            }

            // Se havia pendência residual de outro plano de energia, não mistura snapshots de planos distintos.
            if (!jaEstavaAtivo
                && anteriorExistente is not null
                && (pendenciaTomadaExistente || pendenciaBateriaExistente)
                && PlanoOuEsquemaDivergente(anteriorExistente, estadoEnergia))
            {
                pendenciaTomadaExistente = false;
                pendenciaBateriaExistente = false;
                valorTempTomadaExistente = null;
                valorTempBateriaExistente = null;
            }

            EstadoAnteriorModoAutonomo anterior;
            if (jaEstavaAtivo && anteriorExistente is not null)
            {
                // Ao renovar modo autônomo já ativo, preserva o snapshot original.
                anterior = anteriorExistente;
            }
            else
            {
                var usarSnapshotTampaPendente = (pendenciaTomadaExistente || pendenciaBateriaExistente) && anteriorExistente is not null;
                var acaoTomada = pendenciaTomadaExistente && anteriorExistente?.AcaoTampaTomada is not null
                    ? anteriorExistente.AcaoTampaTomada
                    : estadoEnergia.AcaoTampaTomada;

                var acaoBateria = pendenciaBateriaExistente && anteriorExistente?.AcaoTampaBateria is not null
                    ? anteriorExistente.AcaoTampaBateria
                    : estadoEnergia.AcaoTampaBateria;

                var telaEstavaApagada = pendenciaTelaExistente && anteriorExistente is not null
                    ? anteriorExistente.TelaEstavaApagada
                    : estadoTela.TelaApagada;

                var suspensaoEstavaInibida = pendenciaInibicaoExistente && anteriorExistente is not null
                    ? anteriorExistente.SuspensaoEstavaInibida
                    : estadoTela.SuspensaoInibida;

                var planoOriginal = usarSnapshotTampaPendente
                    ? anteriorExistente!.PlanoEnergiaOriginal
                    : estadoEnergia.PlanoEnergiaAtivo;

                var esquemaOriginal = usarSnapshotTampaPendente
                    ? anteriorExistente!.EsquemaEnergiaOriginalId
                    : estadoEnergia.EsquemaEnergiaAtivoId;

                var erroPreCondicao = await ValidarPoliticasRestauraveisAsync(
                    acaoTomada,
                    acaoBateria,
                    estadoEnergia,
                    planoOriginal,
                    esquemaOriginal,
                    cancellationToken).ConfigureAwait(false);
                if (erroPreCondicao is not null)
                {
                    return erroPreCondicao;
                }

                anterior = new EstadoAnteriorModoAutonomo(
                    AcaoTampaTomada: acaoTomada,
                    AcaoTampaBateria: acaoBateria,
                    TelaEstavaApagada: telaEstavaApagada,
                    SuspensaoEstavaInibida: suspensaoEstavaInibida,
                    PlanoEnergiaOriginal: planoOriginal,
                    EsquemaEnergiaOriginalId: esquemaOriginal);
            }

            cancellationToken.ThrowIfCancellationRequested();

            var aplicadaOuPendenteTomada = pendenciaTomadaExistente;
            var aplicadaOuPendenteBateria = pendenciaBateriaExistente;
            var aplicadaOuPendenteTela = pendenciaTelaExistente;
            var aplicadaOuPendenteInibicao = pendenciaInibicaoExistente;
            var valorTempTomada = valorTempTomadaExistente;
            var valorTempBateria = valorTempBateriaExistente;
            var algumSimulado = estadoEnergia.ModoSimulado;

            // Registro durável atômico restrito ANTES da primeira escrita temporária (recusa se falhar).
            if (!jaEstavaAtivo)
            {
                var erroPrePersistencia = await TentarPersistirPreEscritaAsync(
                    anterior,
                    new PendenciasRestauracaoDuraveis(
                        TampaTomada: true,
                        TampaBateria: aplicadaOuPendenteBateria,
                        ReacenderTela: aplicadaOuPendenteTela,
                        InibicaoSuspensao: aplicadaOuPendenteInibicao),
                    AcaoTampa.ContinuarFuncionando,
                    valorTempBateria,
                    nivelCritico,
                    cancellationToken).ConfigureAwait(false);
                if (erroPrePersistencia is not null)
                {
                    return ResultadoOperacaoEnergia.Falha(
                        $"Não foi possível ativar o modo autônomo antes de alterar o sistema: {erroPrePersistencia}",
                        algumSimulado);
                }

                valorTempTomada = AcaoTampa.ContinuarFuncionando;
                lock (_trava)
                {
                    _erroCarregamentoPersistido = null;
                }
            }

            try
            {
                var resTampaTomada = await _controleEnergia
                    .DefinirAcaoTampaAsync(TipoAlimentacao.Tomada, AcaoTampa.ContinuarFuncionando, cancellationToken)
                    .ConfigureAwait(false);
                algumSimulado |= resTampaTomada.ModoSimulado;
                if (!resTampaTomada.Sucesso)
                {
                    var alteradaTomada = await VerificarTampaAlteradaAposErroAsync(
                        TipoAlimentacao.Tomada,
                        anterior.AcaoTampaTomada,
                        aplicadaOuPendenteTomada).ConfigureAwait(false);

                    return await TratarFalhaAtivacaoAsync(
                        jaEstavaAtivo,
                        anterior,
                        alteradaTomada,
                        aplicadaOuPendenteBateria,
                        aplicadaOuPendenteTela,
                        aplicadaOuPendenteInibicao,
                        $"tampa na tomada: {resTampaTomada.MensagemPtBr}",
                        algumSimulado,
                        resTampaTomada.AvisoIndisponibilidade).ConfigureAwait(false);
                }

                aplicadaOuPendenteTomada = true;
                valorTempTomada = AcaoTampa.ContinuarFuncionando;
                lock (_trava)
                {
                    _acaoTampaTomadaAtual = AcaoTampa.ContinuarFuncionando;
                    _valorTemporarioTampaTomada = AcaoTampa.ContinuarFuncionando;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                var alteradaTomada = await VerificarTampaAlteradaAposErroAsync(
                    TipoAlimentacao.Tomada,
                    anterior.AcaoTampaTomada,
                    aplicadaOuPendenteTomada).ConfigureAwait(false);

                await TratarCancelamentoAtivacaoAsync(
                    jaEstavaAtivo,
                    anterior,
                    aplicarRollbackTomada: alteradaTomada,
                    aplicarRollbackBateria: aplicadaOuPendenteBateria,
                    aplicarRollbackTela: aplicadaOuPendenteTela,
                    aplicarRollbackInibicao: aplicadaOuPendenteInibicao).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                var alteradaTomada = await VerificarTampaAlteradaAposErroAsync(
                    TipoAlimentacao.Tomada,
                    anterior.AcaoTampaTomada,
                    aplicadaOuPendenteTomada).ConfigureAwait(false);

                return await TratarFalhaAtivacaoAsync(
                    jaEstavaAtivo,
                    anterior,
                    aplicadaOuPendenteTomada: alteradaTomada,
                    aplicadaOuPendenteBateria,
                    aplicadaOuPendenteTela,
                    aplicadaOuPendenteInibicao,
                    $"tampa na tomada ({ex.GetType().Name}: {ex.Message})",
                    algumSimulado,
                    avisoIndisponibilidade: false).ConfigureAwait(false);
            }

            if (!jaEstavaAtivo)
            {
                var erroPreBateria = await TentarPersistirPreEscritaAsync(
                    anterior,
                    new PendenciasRestauracaoDuraveis(
                        TampaTomada: aplicadaOuPendenteTomada,
                        TampaBateria: true,
                        ReacenderTela: aplicadaOuPendenteTela,
                        InibicaoSuspensao: aplicadaOuPendenteInibicao),
                    valorTempTomada,
                    AcaoTampa.ContinuarFuncionando,
                    nivelCritico,
                    cancellationToken).ConfigureAwait(false);
                if (erroPreBateria is not null)
                {
                    return await TratarFalhaAtivacaoAsync(
                        jaEstavaAtivo,
                        anterior,
                        aplicadaOuPendenteTomada,
                        aplicadaOuPendenteBateria,
                        aplicadaOuPendenteTela,
                        aplicadaOuPendenteInibicao,
                        erroPreBateria,
                        algumSimulado,
                        avisoIndisponibilidade: false).ConfigureAwait(false);
                }

                valorTempBateria = AcaoTampa.ContinuarFuncionando;
            }

            try
            {
                var resTampaBateria = await _controleEnergia
                    .DefinirAcaoTampaAsync(TipoAlimentacao.Bateria, AcaoTampa.ContinuarFuncionando, cancellationToken)
                    .ConfigureAwait(false);
                algumSimulado |= resTampaBateria.ModoSimulado;
                if (!resTampaBateria.Sucesso)
                {
                    var alteradaBateria = await VerificarTampaAlteradaAposErroAsync(
                        TipoAlimentacao.Bateria,
                        anterior.AcaoTampaBateria,
                        aplicadaOuPendenteBateria).ConfigureAwait(false);

                    return await TratarFalhaAtivacaoAsync(
                        jaEstavaAtivo,
                        anterior,
                        aplicadaOuPendenteTomada,
                        alteradaBateria,
                        aplicadaOuPendenteTela,
                        aplicadaOuPendenteInibicao,
                        $"tampa na bateria: {resTampaBateria.MensagemPtBr}",
                        algumSimulado,
                        resTampaBateria.AvisoIndisponibilidade).ConfigureAwait(false);
                }

                aplicadaOuPendenteBateria = true;
                valorTempBateria = AcaoTampa.ContinuarFuncionando;
                lock (_trava)
                {
                    _acaoTampaBateriaAtual = AcaoTampa.ContinuarFuncionando;
                    _valorTemporarioTampaBateria = AcaoTampa.ContinuarFuncionando;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                var alteradaBateria = await VerificarTampaAlteradaAposErroAsync(
                    TipoAlimentacao.Bateria,
                    anterior.AcaoTampaBateria,
                    aplicadaOuPendenteBateria).ConfigureAwait(false);

                await TratarCancelamentoAtivacaoAsync(
                    jaEstavaAtivo,
                    anterior,
                    aplicadaOuPendenteTomada,
                    aplicarRollbackBateria: alteradaBateria,
                    aplicadaOuPendenteTela,
                    aplicadaOuPendenteInibicao).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                var alteradaBateria = await VerificarTampaAlteradaAposErroAsync(
                    TipoAlimentacao.Bateria,
                    anterior.AcaoTampaBateria,
                    aplicadaOuPendenteBateria).ConfigureAwait(false);

                return await TratarFalhaAtivacaoAsync(
                    jaEstavaAtivo,
                    anterior,
                    aplicadaOuPendenteTomada,
                    aplicadaOuPendenteBateria: alteradaBateria,
                    aplicadaOuPendenteTela,
                    aplicadaOuPendenteInibicao,
                    $"tampa na bateria ({ex.GetType().Name}: {ex.Message})",
                    algumSimulado,
                    avisoIndisponibilidade: false).ConfigureAwait(false);
            }

            if (!jaEstavaAtivo && !anterior.TelaEstavaApagada)
            {
                var erroPreTela = await TentarPersistirPreEscritaAsync(
                    anterior,
                    new PendenciasRestauracaoDuraveis(
                        TampaTomada: aplicadaOuPendenteTomada,
                        TampaBateria: aplicadaOuPendenteBateria,
                        ReacenderTela: true,
                        InibicaoSuspensao: aplicadaOuPendenteInibicao),
                    valorTempTomada,
                    valorTempBateria,
                    nivelCritico,
                    cancellationToken).ConfigureAwait(false);
                if (erroPreTela is not null)
                {
                    return await TratarFalhaAtivacaoAsync(
                        jaEstavaAtivo,
                        anterior,
                        aplicadaOuPendenteTomada,
                        aplicadaOuPendenteBateria,
                        aplicadaOuPendenteTela,
                        aplicadaOuPendenteInibicao,
                        erroPreTela,
                        algumSimulado,
                        avisoIndisponibilidade: false).ConfigureAwait(false);
                }
            }

            try
            {
                var resApagarTela = await _controleTela.ApagarTelaSemBloquearAsync(cancellationToken).ConfigureAwait(false);
                algumSimulado |= resApagarTela.ModoSimulado;
                if (!resApagarTela.Sucesso)
                {
                    var alteradaTela = await VerificarTelaAlteradaAposErroAsync(
                        anterior.TelaEstavaApagada,
                        aplicadaOuPendenteTela).ConfigureAwait(false);

                    return await TratarFalhaAtivacaoAsync(
                        jaEstavaAtivo,
                        anterior,
                        aplicadaOuPendenteTomada,
                        aplicadaOuPendenteBateria,
                        alteradaTela,
                        aplicadaOuPendenteInibicao,
                        $"tela: {resApagarTela.MensagemPtBr}",
                        algumSimulado,
                        resApagarTela.AvisoIndisponibilidade).ConfigureAwait(false);
                }

                aplicadaOuPendenteTela |= !anterior.TelaEstavaApagada;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                var alteradaTela = await VerificarTelaAlteradaAposErroAsync(
                    anterior.TelaEstavaApagada,
                    aplicadaOuPendenteTela).ConfigureAwait(false);

                await TratarCancelamentoAtivacaoAsync(
                    jaEstavaAtivo,
                    anterior,
                    aplicadaOuPendenteTomada,
                    aplicadaOuPendenteBateria,
                    aplicarRollbackTela: alteradaTela,
                    aplicadaOuPendenteInibicao).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                var alteradaTela = await VerificarTelaAlteradaAposErroAsync(
                    anterior.TelaEstavaApagada,
                    aplicadaOuPendenteTela).ConfigureAwait(false);

                return await TratarFalhaAtivacaoAsync(
                    jaEstavaAtivo,
                    anterior,
                    aplicadaOuPendenteTomada,
                    aplicadaOuPendenteBateria,
                    aplicadaOuPendenteTela: alteradaTela,
                    aplicadaOuPendenteInibicao,
                    $"tela ({ex.GetType().Name}: {ex.Message})",
                    algumSimulado,
                    avisoIndisponibilidade: false).ConfigureAwait(false);
            }

            if (!jaEstavaAtivo)
            {
                var erroPreInibicao = await TentarPersistirPreEscritaAsync(
                    anterior,
                    new PendenciasRestauracaoDuraveis(
                        TampaTomada: aplicadaOuPendenteTomada,
                        TampaBateria: aplicadaOuPendenteBateria,
                        ReacenderTela: aplicadaOuPendenteTela,
                        InibicaoSuspensao: true),
                    valorTempTomada,
                    valorTempBateria,
                    nivelCritico,
                    cancellationToken).ConfigureAwait(false);
                if (erroPreInibicao is not null)
                {
                    return await TratarFalhaAtivacaoAsync(
                        jaEstavaAtivo,
                        anterior,
                        aplicadaOuPendenteTomada,
                        aplicadaOuPendenteBateria,
                        aplicadaOuPendenteTela,
                        aplicadaOuPendenteInibicao,
                        erroPreInibicao,
                        algumSimulado,
                        avisoIndisponibilidade: false).ConfigureAwait(false);
                }
            }

            try
            {
                var resInibicao = await _controleTela
                    .DefinirInibicaoSuspensaoAsync(true, "Modo autônomo ativo", cancellationToken)
                    .ConfigureAwait(false);
                algumSimulado |= resInibicao.ModoSimulado;
                if (!resInibicao.Sucesso)
                {
                    var alteradaInibicao = await VerificarInibicaoAlteradaAposErroAsync(
                        anterior.SuspensaoEstavaInibida,
                        aplicadaOuPendenteInibicao).ConfigureAwait(false);

                    return await TratarFalhaAtivacaoAsync(
                        jaEstavaAtivo,
                        anterior,
                        aplicadaOuPendenteTomada,
                        aplicadaOuPendenteBateria,
                        aplicadaOuPendenteTela,
                        alteradaInibicao,
                        $"inibição de suspensão: {resInibicao.MensagemPtBr}",
                        algumSimulado,
                        resInibicao.AvisoIndisponibilidade).ConfigureAwait(false);
                }

                aplicadaOuPendenteInibicao = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                var alteradaInibicao = await VerificarInibicaoAlteradaAposErroAsync(
                    anterior.SuspensaoEstavaInibida,
                    aplicadaOuPendenteInibicao).ConfigureAwait(false);

                await TratarCancelamentoAtivacaoAsync(
                    jaEstavaAtivo,
                    anterior,
                    aplicadaOuPendenteTomada,
                    aplicadaOuPendenteBateria,
                    aplicadaOuPendenteTela,
                    aplicarRollbackInibicao: alteradaInibicao).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                var alteradaInibicao = await VerificarInibicaoAlteradaAposErroAsync(
                    anterior.SuspensaoEstavaInibida,
                    aplicadaOuPendenteInibicao).ConfigureAwait(false);

                return await TratarFalhaAtivacaoAsync(
                    jaEstavaAtivo,
                    anterior,
                    aplicadaOuPendenteTomada,
                    aplicadaOuPendenteBateria,
                    aplicadaOuPendenteTela,
                    aplicadaOuPendenteInibicao: alteradaInibicao,
                    $"inibição de suspensão ({ex.GetType().Name}: {ex.Message})",
                    algumSimulado,
                    avisoIndisponibilidade: false).ConfigureAwait(false);
            }

            var iniciadoEmUtc = _relogio.AgoraUtc.ToUniversalTime();
            var expiraEmUtc = duracao.HasValue ? iniciadoEmUtc.Add(duracao.Value) : (DateTimeOffset?)null;
            var pendenciasFinais = new PendenciasRestauracaoDuraveis(
                TampaTomada: anterior.AcaoTampaTomada.HasValue,
                TampaBateria: anterior.AcaoTampaBateria.HasValue,
                ReacenderTela: !anterior.TelaEstavaApagada,
                InibicaoSuspensao: true);

            try
            {
                await _repositorioEstado.SalvarAsync(
                    new EstadoDuravelModoAutonomo
                    {
                        ModoAutonomoAtivo = true,
                        AutonomoIniciadoEmUtc = iniciadoEmUtc,
                        AutonomoExpiraEmUtc = expiraEmUtc,
                        NivelCriticoBateriaPercentual = nivelCritico,
                        SnapshotOriginal = anterior,
                        Pendencias = pendenciasFinais,
                        ValorTemporarioTampaTomada = AcaoTampa.ContinuarFuncionando,
                        ValorTemporarioTampaBateria = AcaoTampa.ContinuarFuncionando,
                        AtualizadoEmUtc = iniciadoEmUtc
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await TratarCancelamentoAtivacaoAsync(
                    jaEstavaAtivo,
                    anterior,
                    aplicadaOuPendenteTomada,
                    aplicadaOuPendenteBateria,
                    aplicadaOuPendenteTela,
                    aplicadaOuPendenteInibicao).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                return await TratarFalhaAtivacaoAsync(
                    jaEstavaAtivo,
                    anterior,
                    aplicadaOuPendenteTomada,
                    aplicadaOuPendenteBateria,
                    aplicadaOuPendenteTela,
                    aplicadaOuPendenteInibicao,
                    $"persistência final do modo autônomo ({ex.GetType().Name}: {ex.Message})",
                    algumSimulado,
                    avisoIndisponibilidade: false).ConfigureAwait(false);
            }

            lock (_trava)
            {
                if (!_modoAutonomoAtivo)
                {
                    _estadoAnteriorAutonomo = anterior;
                }

                _modoAutonomoAtivo = true;
                _modoTransporteAtivo = false;
                _autonomoIniciadoEmUtc = iniciadoEmUtc;
                _autonomoExpiraEmUtc = expiraEmUtc;
                _ultimoNaTomada = estadoEnergia.NaTomada;
                _alertaTampaFechadaBateriaEmitido = false;
                _alertaBateriaCriticaEmitido = false;
                _acaoTampaTomadaAtual = AcaoTampa.ContinuarFuncionando;
                _acaoTampaBateriaAtual = AcaoTampa.ContinuarFuncionando;
                _valorTemporarioTampaTomada = AcaoTampa.ContinuarFuncionando;
                _valorTemporarioTampaBateria = AcaoTampa.ContinuarFuncionando;
                _recuperacaoPosReinicioPendente = false;
                _erroCarregamentoPersistido = null;

                _pendenciasRestauracao.TampaTomada = pendenciasFinais.TampaTomada;
                _pendenciasRestauracao.TampaBateria = pendenciasFinais.TampaBateria;
                _pendenciasRestauracao.ReacenderTela = pendenciasFinais.ReacenderTela;
                _pendenciasRestauracao.InibicaoSuspensao = pendenciasFinais.InibicaoSuspensao;
            }

            var textoDuracao = duracao.HasValue ? $" por {FormatarDuracao(duracao.Value)}" : string.Empty;
            return ResultadoOperacaoEnergia.Ok(
                $"Modo autônomo ativado{textoDuracao}: tampa configurada para continuar funcionando, tela apagada sem bloquear sessão e suspensão inibida.",
                algumSimulado);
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
            return await SairModoAutonomoInternoAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _semaforoOperacao.Release();
        }
    }

    private async Task<ResultadoOperacaoEnergia> SairModoAutonomoInternoAsync(CancellationToken cancellationToken)
    {
        EstadoAnteriorModoAutonomo? anterior;
        bool estavaAtivo;
        bool restaurarTomada;
        bool restaurarBateria;
        bool restaurarTela;
        bool restaurarInibicao;
        string? erroCarregamento;

        lock (_trava)
        {
            estavaAtivo = _modoAutonomoAtivo;
            anterior = _estadoAnteriorAutonomo;
            erroCarregamento = _erroCarregamentoPersistido;

            if (!estavaAtivo && !_pendenciasRestauracao.PossuiAlguma && erroCarregamento is null)
            {
                return ResultadoOperacaoEnergia.Ok("O modo autônomo já está desativado.");
            }

            if (estavaAtivo && anterior is not null && !_pendenciasRestauracao.PossuiAlguma)
            {
                _pendenciasRestauracao.TampaTomada = anterior.AcaoTampaTomada.HasValue;
                _pendenciasRestauracao.TampaBateria = anterior.AcaoTampaBateria.HasValue;
                _pendenciasRestauracao.ReacenderTela = !anterior.TelaEstavaApagada;
                _pendenciasRestauracao.InibicaoSuspensao = true;
            }

            restaurarTomada = _pendenciasRestauracao.TampaTomada && anterior?.AcaoTampaTomada is not null;
            restaurarBateria = _pendenciasRestauracao.TampaBateria && anterior?.AcaoTampaBateria is not null;
            restaurarTela = _pendenciasRestauracao.ReacenderTela && anterior is not null && !anterior.TelaEstavaApagada;
            restaurarInibicao = _pendenciasRestauracao.InibicaoSuspensao && anterior is not null;
        }

        if (erroCarregamento is not null)
        {
            return ResultadoOperacaoEnergia.Falha(
                $"{erroCarregamento} Não foi possível restaurar com segurança sem sobrescrever políticas atuais.",
                avisoIndisponibilidade: true);
        }

        if (anterior is null)
        {
            lock (_trava)
            {
                _modoAutonomoAtivo = false;
                _autonomoIniciadoEmUtc = null;
                _autonomoExpiraEmUtc = null;
                _pendenciasRestauracao.Limpar();
                _valorTemporarioTampaTomada = null;
                _valorTemporarioTampaBateria = null;
                _recuperacaoPosReinicioPendente = false;
                _alertaTampaFechadaBateriaEmitido = false;
                _alertaBateriaCriticaEmitido = false;
            }

            await PersistirEstadoAtualMelhorEsforcoAsync(CancellationToken.None).ConfigureAwait(false);
            return ResultadoOperacaoEnergia.Falha("Não há snapshot anterior preservado para restaurar o modo autônomo.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var resultadoExecucao = await ExecutarRestauracaoPendenteAsync(
            anterior,
            restaurarTomada,
            restaurarBateria,
            restaurarTela,
            restaurarInibicao,
            modoReinicio: false,
            cancellationToken).ConfigureAwait(false);

        var estadoParaPersistir = CriarEstadoDuravelParaFimDeCiclo(anterior);
        var erroPersistencia = await TentarSalvarEstadoDuravelAsync(estadoParaPersistir, CancellationToken.None)
            .ConfigureAwait(false);

        bool aindaTemPendencia;
        lock (_trava)
        {
            _modoAutonomoAtivo = false;
            _autonomoIniciadoEmUtc = null;
            _autonomoExpiraEmUtc = null;
            _recuperacaoPosReinicioPendente = false;
            _origemInterruptaEstavaAtiva = false;
            _alertaTampaFechadaBateriaEmitido = false;
            _alertaBateriaCriticaEmitido = false;

            aindaTemPendencia = _pendenciasRestauracao.PossuiAlguma;
            if (!aindaTemPendencia)
            {
                _estadoAnteriorAutonomo = null;
                _valorTemporarioTampaTomada = null;
                _valorTemporarioTampaBateria = null;
            }
        }

        if (resultadoExecucao.CanceladoPeloChamador)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        var falhasTotais = resultadoExecucao.Falhas.ToList();
        if (erroPersistencia is not null)
        {
            falhasTotais.Add(erroPersistencia);
        }

        if (falhasTotais.Count > 0 || aindaTemPendencia)
        {
            var detalhe = falhasTotais.Count > 0
                ? string.Join("; ", falhasTotais)
                : "itens pendentes permanecem aguardando nova tentativa";
            var prefixo = estavaAtivo
                ? "Modo autônomo encerrado, porém houve falha ao restaurar"
                : "Nova tentativa de restauração do modo autônomo falhou parcialmente";

            return ResultadoOperacaoEnergia.Falha(
                $"{prefixo}: {detalhe}. Restauração pendente preservada para nova tentativa.",
                resultadoExecucao.AlgumSimulado,
                resultadoExecucao.AlgumIndisponivel);
        }

        var notaPreservacao = resultadoExecucao.ObservacoesPreservadas.Count > 0
            ? $" ({string.Join("; ", resultadoExecucao.ObservacoesPreservadas)})."
            : ".";

        return ResultadoOperacaoEnergia.Ok(
            estavaAtivo
                ? $"Modo autônomo encerrado e configurações anteriores restauradas{notaPreservacao}"
                : $"Restauração pendente do modo autônomo concluída e configurações anteriores restauradas{notaPreservacao}",
            resultadoExecucao.AlgumSimulado);
    }

    private async Task<ResultadoOperacaoEnergia> RecuperarAposReinicioInternoAsync(CancellationToken cancellationToken)
    {
        EstadoAnteriorModoAutonomo? anterior;
        bool restaurarTomada;
        bool restaurarBateria;
        bool restaurarTela;
        bool restaurarInibicao;
        bool precisaRecuperar;
        string? erroCarregamento;

        lock (_trava)
        {
            erroCarregamento = _erroCarregamentoPersistido;
            anterior = _estadoAnteriorAutonomo;
            precisaRecuperar = _recuperacaoPosReinicioPendente || _pendenciasRestauracao.PossuiAlguma;

            restaurarTomada = _pendenciasRestauracao.TampaTomada && anterior?.AcaoTampaTomada is not null;
            restaurarBateria = _pendenciasRestauracao.TampaBateria && anterior?.AcaoTampaBateria is not null;
            restaurarTela = _pendenciasRestauracao.ReacenderTela && anterior is not null && !anterior.TelaEstavaApagada;
            restaurarInibicao = _pendenciasRestauracao.InibicaoSuspensao && anterior is not null;
        }

        if (erroCarregamento is not null)
        {
            lock (_trava)
            {
                _recuperacaoPosReinicioPendente = false;
            }

            return ResultadoOperacaoEnergia.Falha(
                $"{erroCarregamento} Nenhuma alteração automática foi aplicada no reinício.",
                avisoIndisponibilidade: true);
        }

        if (!precisaRecuperar)
        {
            return ResultadoOperacaoEnergia.Ok("Nenhuma alteração temporária de energia pendente para recuperação.");
        }

        if (anterior is null)
        {
            lock (_trava)
            {
                _modoAutonomoAtivo = false;
                _autonomoIniciadoEmUtc = null;
                _autonomoExpiraEmUtc = null;
                _pendenciasRestauracao.Limpar();
                _valorTemporarioTampaTomada = null;
                _valorTemporarioTampaBateria = null;
                _recuperacaoPosReinicioPendente = false;
                _origemInterruptaEstavaAtiva = false;
            }

            await PersistirEstadoAtualMelhorEsforcoAsync(CancellationToken.None).ConfigureAwait(false);
            return ResultadoOperacaoEnergia.Falha(
                "Registro pós-reinício sem snapshot original preservado; nenhuma política foi alterada.",
                avisoIndisponibilidade: true);
        }

        cancellationToken.ThrowIfCancellationRequested();

        var resultadoExecucao = await ExecutarRestauracaoPendenteAsync(
            anterior,
            restaurarTomada,
            restaurarBateria,
            restaurarTela,
            restaurarInibicao,
            modoReinicio: true,
            cancellationToken).ConfigureAwait(false);

        var estadoParaPersistir = CriarEstadoDuravelParaFimDeCiclo(anterior);
        var erroPersistencia = await TentarSalvarEstadoDuravelAsync(estadoParaPersistir, CancellationToken.None)
            .ConfigureAwait(false);

        bool aindaTemPendencia;
        lock (_trava)
        {
            _modoAutonomoAtivo = false;
            _autonomoIniciadoEmUtc = null;
            _autonomoExpiraEmUtc = null;
            _recuperacaoPosReinicioPendente = false;
            _origemInterruptaEstavaAtiva = false;
            _alertaTampaFechadaBateriaEmitido = false;
            _alertaBateriaCriticaEmitido = false;

            aindaTemPendencia = _pendenciasRestauracao.PossuiAlguma;
            if (!aindaTemPendencia)
            {
                _estadoAnteriorAutonomo = null;
                _valorTemporarioTampaTomada = null;
                _valorTemporarioTampaBateria = null;
            }
        }

        if (resultadoExecucao.CanceladoPeloChamador)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        var falhasTotais = resultadoExecucao.Falhas.ToList();
        if (erroPersistencia is not null)
        {
            falhasTotais.Add(erroPersistencia);
        }

        if (falhasTotais.Count > 0 || aindaTemPendencia)
        {
            var detalhe = falhasTotais.Count > 0
                ? string.Join("; ", falhasTotais)
                : "pendências permanecem preservadas para tentativa posterior";
            return ResultadoOperacaoEnergia.Falha(
                $"Recuperação pós-reinício do modo autônomo com pendência/aviso: {detalhe}.",
                resultadoExecucao.AlgumSimulado,
                resultadoExecucao.AlgumIndisponivel);
        }

        var partes = new List<string>();
        if (resultadoExecucao.Restaurados.Count > 0)
        {
            partes.Add($"restaurado: {string.Join(", ", resultadoExecucao.Restaurados)}");
        }

        if (resultadoExecucao.ObservacoesPreservadas.Count > 0)
        {
            partes.Add(string.Join("; ", resultadoExecucao.ObservacoesPreservadas));
        }

        var resumo = partes.Count > 0
            ? $"Recuperação pós-reinício concluída ({string.Join("; ", partes)}; tela e comandos críticos não repetidos no boot)."
            : "Recuperação pós-reinício concluída sem alterações pendentes no sistema.";

        return ResultadoOperacaoEnergia.Ok(resumo, resultadoExecucao.AlgumSimulado);
    }

    public async Task<ResultadoOperacaoEnergia> AtivarModoTransporteAsync(
        bool preferirHibernacao = false,
        CancellationToken cancellationToken = default)
    {
        await _semaforoOperacao.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var acaoAlvo = AcaoTampa.Suspender;
            var avisoHibernacao = string.Empty;

            if (preferirHibernacao)
            {
                var hibernacaoDisponivel = await _controleEnergia.ConsultarDisponibilidadeHibernacaoAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (hibernacaoDisponivel)
                {
                    acaoAlvo = AcaoTampa.Hibernar;
                }
                else
                {
                    avisoHibernacao = " Aviso: hibernação indisponível no Windows; aplicada suspensão ao fechar a tampa (sem desligar).";
                }
            }

            var resTomada = await _controleEnergia.DefinirAcaoTampaAsync(TipoAlimentacao.Tomada, acaoAlvo, cancellationToken)
                .ConfigureAwait(false);
            if (!resTomada.Sucesso)
            {
                return ResultadoOperacaoEnergia.Falha(
                    $"Não foi possível ativar o modo transporte (tampa na tomada): {resTomada.MensagemPtBr}",
                    resTomada.ModoSimulado,
                    resTomada.AvisoIndisponibilidade);
            }

            bool tinhaEstadoPersistido;
            lock (_trava)
            {
                tinhaEstadoPersistido = _modoAutonomoAtivo
                    || _pendenciasRestauracao.PossuiAlguma
                    || _recuperacaoPosReinicioPendente
                    || _erroCarregamentoPersistido is not null;

                _acaoTampaTomadaAtual = acaoAlvo;
                _pendenciasRestauracao.TampaTomada = false;
                _valorTemporarioTampaTomada = null;
            }

            var resBateria = await _controleEnergia.DefinirAcaoTampaAsync(TipoAlimentacao.Bateria, acaoAlvo, cancellationToken)
                .ConfigureAwait(false);
            if (!resBateria.Sucesso)
            {
                if (tinhaEstadoPersistido)
                {
                    await PersistirEstadoAtualMelhorEsforcoAsync(CancellationToken.None).ConfigureAwait(false);
                }

                return ResultadoOperacaoEnergia.Falha(
                    $"Não foi possível ativar o modo transporte (tampa na bateria): {resBateria.MensagemPtBr}",
                    resBateria.ModoSimulado,
                    resBateria.AvisoIndisponibilidade);
            }

            lock (_trava)
            {
                _acaoTampaBateriaAtual = acaoAlvo;
                _pendenciasRestauracao.TampaBateria = false;
                _valorTemporarioTampaBateria = null;
            }

            var resInibicao = await _controleTela.DefinirInibicaoSuspensaoAsync(false, null, cancellationToken)
                .ConfigureAwait(false);
            if (!resInibicao.Sucesso)
            {
                if (tinhaEstadoPersistido)
                {
                    await PersistirEstadoAtualMelhorEsforcoAsync(CancellationToken.None).ConfigureAwait(false);
                }

                return ResultadoOperacaoEnergia.Falha(
                    $"Tampa configurada para {acaoAlvo}, porém não foi possível liberar a inibição de suspensão na sessão: {resInibicao.MensagemPtBr}",
                    resInibicao.ModoSimulado,
                    resInibicao.AvisoIndisponibilidade);
            }

            lock (_trava)
            {
                _modoAutonomoAtivo = false;
                _autonomoIniciadoEmUtc = null;
                _autonomoExpiraEmUtc = null;
                _estadoAnteriorAutonomo = null;
                _pendenciasRestauracao.Limpar();
                _valorTemporarioTampaTomada = null;
                _valorTemporarioTampaBateria = null;
                _recuperacaoPosReinicioPendente = false;
                _origemInterruptaEstavaAtiva = false;
                _erroCarregamentoPersistido = null;
                _modoTransporteAtivo = true;
                _alertaTampaFechadaBateriaEmitido = false;
                _alertaBateriaCriticaEmitido = false;
                _escolhaExplicitaTampaRegistrada = true;
                _acaoTampaTomadaAtual = acaoAlvo;
                _acaoTampaBateriaAtual = acaoAlvo;
            }

            if (tinhaEstadoPersistido)
            {
                var erroPersistencia = await PersistirEstadoAtualComErroAsync(CancellationToken.None).ConfigureAwait(false);
                if (erroPersistencia is not null)
                {
                    return ResultadoOperacaoEnergia.Falha(
                        $"Modo transporte ativado, porém houve falha ao atualizar o registro durável local ({erroPersistencia}).",
                        resTomada.ModoSimulado || resInibicao.ModoSimulado,
                        avisoIndisponibilidade: !string.IsNullOrEmpty(avisoHibernacao));
                }
            }

            var textoAcao = acaoAlvo == AcaoTampa.Hibernar ? "hibernar" : "suspender";
            return ResultadoOperacaoEnergia.Ok(
                $"Modo transporte ativado: modo autônomo desativado e tampa configurada para {textoAcao} ao fechar.{avisoHibernacao}",
                resTomada.ModoSimulado || resInibicao.ModoSimulado,
                avisoIndisponibilidade: !string.IsNullOrEmpty(avisoHibernacao));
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
            return await AvaliarEventosModoAutonomoInternoAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _semaforoOperacao.Release();
        }
    }

    private async Task<IReadOnlyList<string>> AvaliarEventosModoAutonomoInternoAsync(CancellationToken cancellationToken)
    {
        var alertas = new List<string>();
        DateTimeOffset? expiraEmUtc;
        bool ativo;
        bool recuperacaoPendenteDeSessaoInterrompida;
        bool? ultimoNaTomada;
        int nivelCritico;
        bool alertaTampaJaEmitido;
        bool alertaBateriaJaEmitido;

        lock (_trava)
        {
            ativo = _modoAutonomoAtivo;
            recuperacaoPendenteDeSessaoInterrompida = !ativo && _recuperacaoPosReinicioPendente && _origemInterruptaEstavaAtiva;
            expiraEmUtc = _autonomoExpiraEmUtc;
            ultimoNaTomada = _ultimoNaTomada;
            nivelCritico = _nivelCriticoBateriaPercentual;
            alertaTampaJaEmitido = _alertaTampaFechadaBateriaEmitido;
            alertaBateriaJaEmitido = _alertaBateriaCriticaEmitido;
        }

        if (recuperacaoPendenteDeSessaoInterrompida)
        {
            var resRecuperacao = await RecuperarAposReinicioInternoAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(resRecuperacao.MensagemPtBr))
            {
                alertas.Add(resRecuperacao.MensagemPtBr);
            }

            return alertas;
        }

        if (!ativo)
        {
            return alertas;
        }

        var agora = _relogio.AgoraUtc.ToUniversalTime();
        if (expiraEmUtc.HasValue && agora >= expiraEmUtc.Value)
        {
            var resSaida = await SairModoAutonomoInternoAsync(cancellationToken).ConfigureAwait(false);
            alertas.Add(resSaida.Sucesso
                ? "Modo autônomo expirado conforme duração configurada; configurações anteriores restauradas."
                : $"Modo autônomo expirado conforme duração configurada, com falha parcial na restauração: {resSaida.MensagemPtBr}");
            return alertas;
        }

        var estado = await _controleEnergia.ConsultarEstadoEnergiaAsync(cancellationToken).ConfigureAwait(false);
        lock (_trava)
        {
            _ultimoNaTomada = estado.NaTomada;
        }

        if (ultimoNaTomada == true && !estado.NaTomada)
        {
            alertas.Add("Alerta: carregador desconectado durante o modo autônomo.");
        }

        if (!estado.NaTomada && estado.EstadoTampa == EstadoTampa.Fechada && !alertaTampaJaEmitido)
        {
            lock (_trava)
            {
                _alertaTampaFechadaBateriaEmitido = true;
            }

            alertas.Add("Alerta: tampa fechada na bateria com modo autônomo ativo. Use /transporte se for transportar o notebook.");
        }
        else if (estado.EstadoTampa == EstadoTampa.Aberta || estado.NaTomada)
        {
            lock (_trava)
            {
                _alertaTampaFechadaBateriaEmitido = false;
            }
        }

        if (!estado.NaTomada
            && estado.NivelBateriaPercentual.HasValue
            && estado.NivelBateriaPercentual.Value <= nivelCritico
            && !alertaBateriaJaEmitido)
        {
            lock (_trava)
            {
                _alertaBateriaCriticaEmitido = true;
            }

            if (estado.HibernacaoDisponivel)
            {
                var resHib = await _controleEnergia.HibernarAsync(cancellationToken).ConfigureAwait(false);
                alertas.Add(resHib.Sucesso
                    ? $"Bateria crítica ({estado.NivelBateriaPercentual.Value}% <= {nivelCritico}%): hibernação acionada pelo modo autônomo."
                    : $"Bateria crítica ({estado.NivelBateriaPercentual.Value}%): falha ao hibernar ({resHib.MensagemPtBr}).");
            }
            else
            {
                alertas.Add(
                    $"Alerta crítico: bateria em {estado.NivelBateriaPercentual.Value}% (<= {nivelCritico}%) no modo autônomo, porém a hibernação está indisponível no Windows. Desligamento NÃO foi acionado automaticamente.");
            }
        }
        else if (estado.NaTomada
                 || (estado.NivelBateriaPercentual.HasValue && estado.NivelBateriaPercentual.Value > nivelCritico))
        {
            lock (_trava)
            {
                _alertaBateriaCriticaEmitido = false;
            }
        }

        return alertas;
    }

    private async Task<ResultadoOperacaoEnergia?> ValidarPoliticasRestauraveisAsync(
        AcaoTampa? acaoTomada,
        AcaoTampa? acaoBateria,
        EstadoEnergiaSistema estadoEnergia,
        PlanoEnergiaBase? planoOriginal,
        string? esquemaOriginal,
        CancellationToken cancellationToken)
    {
        var problemas = new List<string>();
        var avisoIndisponibilidade = false;

        if (!planoOriginal.HasValue && string.IsNullOrWhiteSpace(esquemaOriginal))
        {
            avisoIndisponibilidade = true;
            problemas.Add("plano/esquema de energia ativo desconhecido");
        }

        if (!acaoTomada.HasValue)
        {
            avisoIndisponibilidade = true;
            var detalhe = string.IsNullOrWhiteSpace(estadoEnergia.MotivoTampaTomadaIndisponivel)
                ? "política atual da tampa na tomada é desconhecida ou não restaurável"
                : estadoEnergia.MotivoTampaTomadaIndisponivel;
            problemas.Add($"tomada: {detalhe}");
        }
        else if (!Enum.IsDefined(acaoTomada.Value))
        {
            avisoIndisponibilidade = true;
            problemas.Add($"tomada: ação '{acaoTomada.Value}' não é restaurável");
        }

        if (!acaoBateria.HasValue)
        {
            avisoIndisponibilidade = true;
            var detalhe = string.IsNullOrWhiteSpace(estadoEnergia.MotivoTampaBateriaIndisponivel)
                ? "política atual da tampa na bateria é desconhecida ou não restaurável"
                : estadoEnergia.MotivoTampaBateriaIndisponivel;
            problemas.Add($"bateria: {detalhe}");
        }
        else if (!Enum.IsDefined(acaoBateria.Value))
        {
            avisoIndisponibilidade = true;
            problemas.Add($"bateria: ação '{acaoBateria.Value}' não é restaurável");
        }

        if (acaoTomada == AcaoTampa.Hibernar || acaoBateria == AcaoTampa.Hibernar)
        {
            var hibernacaoDisponivel = estadoEnergia.HibernacaoDisponivel
                && await _controleEnergia.ConsultarDisponibilidadeHibernacaoAsync(cancellationToken).ConfigureAwait(false);
            if (!hibernacaoDisponivel)
            {
                avisoIndisponibilidade = true;
                problemas.Add("política atual usa hibernação, mas a hibernação está indisponível para restauração");
            }
        }

        if (problemas.Count == 0)
        {
            return null;
        }

        return ResultadoOperacaoEnergia.Falha(
            $"Não foi possível ativar o modo autônomo antes de alterar o sistema porque não é possível ler ou restaurar ambas as políticas atuais da tampa ({string.Join("; ", problemas)}).",
            estadoEnergia.ModoSimulado,
            avisoIndisponibilidade);
    }

    private async Task<ResultadoOperacaoEnergia> TratarFalhaAtivacaoAsync(
        bool jaEstavaAtivo,
        EstadoAnteriorModoAutonomo anterior,
        bool aplicadaOuPendenteTomada,
        bool aplicadaOuPendenteBateria,
        bool aplicadaOuPendenteTela,
        bool aplicadaOuPendenteInibicao,
        string motivoAtivacao,
        bool algumSimulado,
        bool avisoIndisponibilidade)
    {
        if (jaEstavaAtivo)
        {
            return ResultadoOperacaoEnergia.Falha(
                $"Não foi possível renovar o modo autônomo ({motivoAtivacao}). O modo autônomo permanece ativo com o snapshot original preservado.",
                algumSimulado,
                avisoIndisponibilidade);
        }

        var (falhasRollback, simRollback, indispRollback) = await ReverterConfiguracoesAtivacaoAsync(
            anterior,
            aplicadaOuPendenteTomada,
            aplicadaOuPendenteBateria,
            aplicadaOuPendenteTela,
            aplicadaOuPendenteInibicao).ConfigureAwait(false);

        algumSimulado |= simRollback;
        avisoIndisponibilidade |= indispRollback;

        if (falhasRollback.Count > 0)
        {
            return ResultadoOperacaoEnergia.Falha(
                $"Não foi possível ativar o modo autônomo ({motivoAtivacao}) e houve falha no rollback: {string.Join("; ", falhasRollback)}. Restauração pendente preservada para nova tentativa.",
                algumSimulado,
                avisoIndisponibilidade);
        }

        return ResultadoOperacaoEnergia.Falha(
            $"Não foi possível ativar o modo autônomo ({motivoAtivacao}).",
            algumSimulado,
            avisoIndisponibilidade);
    }

    private async Task TratarCancelamentoAtivacaoAsync(
        bool jaEstavaAtivo,
        EstadoAnteriorModoAutonomo anterior,
        bool aplicarRollbackTomada,
        bool aplicarRollbackBateria,
        bool aplicarRollbackTela,
        bool aplicarRollbackInibicao)
    {
        if (jaEstavaAtivo)
        {
            return;
        }

        await ReverterConfiguracoesAtivacaoAsync(
            anterior,
            aplicarRollbackTomada,
            aplicarRollbackBateria,
            aplicarRollbackTela,
            aplicarRollbackInibicao).ConfigureAwait(false);
    }

    private async Task<(IReadOnlyList<string> FalhasRollback, bool AlgumSimulado, bool AlgumIndisponivel)>
        ReverterConfiguracoesAtivacaoAsync(
            EstadoAnteriorModoAutonomo anterior,
            bool reverterTomada,
            bool reverterBateria,
            bool reverterTela,
            bool reverterInibicao)
    {
        lock (_trava)
        {
            if (reverterTomada && anterior.AcaoTampaTomada.HasValue)
            {
                _pendenciasRestauracao.TampaTomada = true;
                _valorTemporarioTampaTomada ??= AcaoTampa.ContinuarFuncionando;
            }
            else if (!_pendenciasRestauracao.TampaTomada)
            {
                _valorTemporarioTampaTomada = null;
            }

            if (reverterBateria && anterior.AcaoTampaBateria.HasValue)
            {
                _pendenciasRestauracao.TampaBateria = true;
                _valorTemporarioTampaBateria ??= AcaoTampa.ContinuarFuncionando;
            }
            else if (!_pendenciasRestauracao.TampaBateria)
            {
                _valorTemporarioTampaBateria = null;
            }

            if (reverterTela && !anterior.TelaEstavaApagada)
            {
                _pendenciasRestauracao.ReacenderTela = true;
            }

            if (reverterInibicao)
            {
                _pendenciasRestauracao.InibicaoSuspensao = true;
            }

            if (_pendenciasRestauracao.PossuiAlguma)
            {
                _estadoAnteriorAutonomo = anterior;
            }
        }

        var resultadoExecucao = await ExecutarRestauracaoPendenteAsync(
            anterior,
            restaurarTomada: reverterTomada && anterior.AcaoTampaTomada.HasValue,
            restaurarBateria: reverterBateria && anterior.AcaoTampaBateria.HasValue,
            restaurarTela: reverterTela && !anterior.TelaEstavaApagada,
            restaurarInibicao: reverterInibicao,
            modoReinicio: false,
            CancellationToken.None).ConfigureAwait(false);

        lock (_trava)
        {
            _recuperacaoPosReinicioPendente = false;
            if (!_pendenciasRestauracao.PossuiAlguma && !_modoAutonomoAtivo)
            {
                _estadoAnteriorAutonomo = null;
                _valorTemporarioTampaTomada = null;
                _valorTemporarioTampaBateria = null;
            }
        }

        var erroPersistencia = await PersistirEstadoAtualComErroAsync(CancellationToken.None).ConfigureAwait(false);
        var falhas = resultadoExecucao.Falhas.ToList();
        if (erroPersistencia is not null)
        {
            falhas.Add(erroPersistencia);
        }

        return (falhas, resultadoExecucao.AlgumSimulado, resultadoExecucao.AlgumIndisponivel);
    }

    private async Task<ResultadoExecucaoRestauracao> ExecutarRestauracaoPendenteAsync(
        EstadoAnteriorModoAutonomo anterior,
        bool restaurarTomada,
        bool restaurarBateria,
        bool restaurarTela,
        bool restaurarInibicao,
        bool modoReinicio,
        CancellationToken cancellationToken)
    {
        var falhas = new List<string>();
        var restaurados = new List<string>();
        var observacoesPreservadas = new List<string>();
        var algumSimulado = false;
        var algumIndisponivel = false;

        if (restaurarTomada || restaurarBateria)
        {
            EstadoEnergiaSistema? estadoEnergiaAtual = null;
            try
            {
                estadoEnergiaAtual = await _controleEnergia.ConsultarEstadoEnergiaAsync(cancellationToken)
                    .ConfigureAwait(false);
                algumSimulado |= estadoEnergiaAtual.ModoSimulado;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new ResultadoExecucaoRestauracao(
                    falhas,
                    restaurados,
                    observacoesPreservadas,
                    algumSimulado,
                    algumIndisponivel,
                    CanceladoPeloChamador: true);
            }
            catch (Exception ex)
            {
                algumIndisponivel = true;
                falhas.Add($"consulta de estado de energia para restauração ({ex.GetType().Name}: {ex.Message})");
            }

            if (estadoEnergiaAtual is not null)
            {
                if (PlanoOuEsquemaDivergente(anterior, estadoEnergiaAtual))
                {
                    algumIndisponivel = true;
                    falhas.Add(
                        $"plano/esquema de energia alterado (original '{DescreverPlano(anterior.PlanoEnergiaOriginal, anterior.EsquemaEnergiaOriginalId)}', atual '{DescreverPlano(estadoEnergiaAtual.PlanoEnergiaAtivo, estadoEnergiaAtual.EsquemaEnergiaAtivoId)}'); políticas da tampa não foram sobrescritas no plano diferente");
                }
                else
                {
                    if (restaurarTomada && anterior.AcaoTampaTomada.HasValue)
                    {
                        var cancelado = await RestaurarTampaSePertencerAoAppAsync(
                            TipoAlimentacao.Tomada,
                            anterior.AcaoTampaTomada.Value,
                            estadoEnergiaAtual.AcaoTampaTomada,
                            estadoEnergiaAtual.MotivoTampaTomadaIndisponivel,
                            estadoEnergiaAtual.HibernacaoDisponivel,
                            falhas,
                            restaurados,
                            observacoesPreservadas,
                            r => algumSimulado |= r,
                            r => algumIndisponivel |= r,
                            cancellationToken).ConfigureAwait(false);
                        if (cancelado)
                        {
                            return new ResultadoExecucaoRestauracao(
                                falhas,
                                restaurados,
                                observacoesPreservadas,
                                algumSimulado,
                                algumIndisponivel,
                                CanceladoPeloChamador: true);
                        }
                    }

                    if (restaurarBateria && anterior.AcaoTampaBateria.HasValue)
                    {
                        var cancelado = await RestaurarTampaSePertencerAoAppAsync(
                            TipoAlimentacao.Bateria,
                            anterior.AcaoTampaBateria.Value,
                            estadoEnergiaAtual.AcaoTampaBateria,
                            estadoEnergiaAtual.MotivoTampaBateriaIndisponivel,
                            estadoEnergiaAtual.HibernacaoDisponivel,
                            falhas,
                            restaurados,
                            observacoesPreservadas,
                            r => algumSimulado |= r,
                            r => algumIndisponivel |= r,
                            cancellationToken).ConfigureAwait(false);
                        if (cancelado)
                        {
                            return new ResultadoExecucaoRestauracao(
                                falhas,
                                restaurados,
                                observacoesPreservadas,
                                algumSimulado,
                                algumIndisponivel,
                                CanceladoPeloChamador: true);
                        }
                    }
                }
            }
        }

        if (restaurarTela && !anterior.TelaEstavaApagada)
        {
            if (modoReinicio)
            {
                // Nunca reacende/liga a tela automaticamente durante recuperação de boot/reinício do serviço.
                lock (_trava)
                {
                    _pendenciasRestauracao.ReacenderTela = false;
                }
            }
            else
            {
                try
                {
                    var resTela = await _controleTela.ReacenderTelaAsync(cancellationToken).ConfigureAwait(false);
                    algumSimulado |= resTela.ModoSimulado;
                    if (resTela.Sucesso)
                    {
                        lock (_trava)
                        {
                            _pendenciasRestauracao.ReacenderTela = false;
                        }

                        restaurados.Add("tela");
                    }
                    else
                    {
                        algumIndisponivel |= resTela.AvisoIndisponibilidade;
                        falhas.Add($"tela ({resTela.MensagemPtBr})");
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return new ResultadoExecucaoRestauracao(
                        falhas,
                        restaurados,
                        observacoesPreservadas,
                        algumSimulado,
                        algumIndisponivel,
                        CanceladoPeloChamador: true);
                }
                catch (Exception ex)
                {
                    falhas.Add($"tela ({ex.GetType().Name}: {ex.Message})");
                }
            }
        }

        if (restaurarInibicao)
        {
            if (modoReinicio)
            {
                try
                {
                    var estadoTela = await _controleTela.ConsultarEstadoTelaAsync(cancellationToken).ConfigureAwait(false);
                    algumSimulado |= estadoTela.ModoSimulado;

                    if (anterior.SuspensaoEstavaInibida || !estadoTela.SuspensaoInibida)
                    {
                        lock (_trava)
                        {
                            _pendenciasRestauracao.InibicaoSuspensao = false;
                        }
                    }
                    else
                    {
                        var resInibicao = await _controleTela
                            .DefinirInibicaoSuspensaoAsync(false, null, cancellationToken)
                            .ConfigureAwait(false);
                        algumSimulado |= resInibicao.ModoSimulado;
                        if (resInibicao.Sucesso)
                        {
                            lock (_trava)
                            {
                                _pendenciasRestauracao.InibicaoSuspensao = false;
                            }

                            restaurados.Add("inibição de suspensão");
                        }
                        else
                        {
                            algumIndisponivel |= resInibicao.AvisoIndisponibilidade;
                            falhas.Add($"inibição de suspensão ({resInibicao.MensagemPtBr})");
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return new ResultadoExecucaoRestauracao(
                        falhas,
                        restaurados,
                        observacoesPreservadas,
                        algumSimulado,
                        algumIndisponivel,
                        CanceladoPeloChamador: true);
                }
                catch (Exception ex)
                {
                    falhas.Add($"inibição de suspensão ({ex.GetType().Name}: {ex.Message})");
                }
            }
            else
            {
                try
                {
                    var resInibicao = await _controleTela
                        .DefinirInibicaoSuspensaoAsync(anterior.SuspensaoEstavaInibida, null, cancellationToken)
                        .ConfigureAwait(false);
                    algumSimulado |= resInibicao.ModoSimulado;
                    if (resInibicao.Sucesso)
                    {
                        lock (_trava)
                        {
                            _pendenciasRestauracao.InibicaoSuspensao = false;
                        }

                        restaurados.Add("inibição de suspensão");
                    }
                    else
                    {
                        algumIndisponivel |= resInibicao.AvisoIndisponibilidade;
                        falhas.Add($"inibição de suspensão ({resInibicao.MensagemPtBr})");
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return new ResultadoExecucaoRestauracao(
                        falhas,
                        restaurados,
                        observacoesPreservadas,
                        algumSimulado,
                        algumIndisponivel,
                        CanceladoPeloChamador: true);
                }
                catch (Exception ex)
                {
                    falhas.Add($"inibição de suspensão ({ex.GetType().Name}: {ex.Message})");
                }
            }
        }

        return new ResultadoExecucaoRestauracao(
            falhas,
            restaurados,
            observacoesPreservadas,
            algumSimulado,
            algumIndisponivel,
            CanceladoPeloChamador: false);
    }

    private async Task<bool> RestaurarTampaSePertencerAoAppAsync(
        TipoAlimentacao alimentacao,
        AcaoTampa valorOriginal,
        AcaoTampa? valorAtualSistema,
        string? motivoIndisponivelSistema,
        bool hibernacaoDisponivel,
        List<string> falhas,
        List<string> restaurados,
        List<string> observacoesPreservadas,
        Action<bool> registrarSimulado,
        Action<bool> registrarIndisponivel,
        CancellationToken cancellationToken)
    {
        var rotulo = alimentacao == TipoAlimentacao.Tomada ? "tampa tomada" : "tampa bateria";
        AcaoTampa valorEsperadoApp;
        lock (_trava)
        {
            valorEsperadoApp = (alimentacao == TipoAlimentacao.Tomada
                ? _valorTemporarioTampaTomada
                : _valorTemporarioTampaBateria) ?? AcaoTampa.ContinuarFuncionando;
        }

        if (valorAtualSistema == valorOriginal)
        {
            LimparPendenciaTampa(alimentacao, valorOriginal);
            return false;
        }

        if (!valorAtualSistema.HasValue)
        {
            var alteracaoExternaConhecida = !string.IsNullOrWhiteSpace(motivoIndisponivelSistema)
                && (motivoIndisponivelSistema.Contains("desligar", StringComparison.OrdinalIgnoreCase)
                    || motivoIndisponivelSistema.Contains("desconhecido", StringComparison.OrdinalIgnoreCase));

            if (alteracaoExternaConhecida)
            {
                LimparPendenciaTampa(alimentacao, atualConhecido: null);
                observacoesPreservadas.Add($"{rotulo} alterada externamente; mudança preservada");
                return false;
            }

            registrarIndisponivel(true);
            falhas.Add($"{rotulo} (política atual ilegível para confirmar pertencimento ao app)");
            return false;
        }

        if (valorAtualSistema.Value != valorEsperadoApp)
        {
            LimparPendenciaTampa(alimentacao, valorAtualSistema.Value);
            observacoesPreservadas.Add($"{rotulo} alterada manualmente para '{valorAtualSistema.Value}'; mudança preservada");
            return false;
        }

        if (valorOriginal == AcaoTampa.Hibernar && !hibernacaoDisponivel)
        {
            registrarIndisponivel(true);
            falhas.Add($"{rotulo} (política original 'Hibernar' não restaurável porque a hibernação está indisponível)");
            return false;
        }

        try
        {
            var res = await _controleEnergia
                .DefinirAcaoTampaAsync(alimentacao, valorOriginal, cancellationToken)
                .ConfigureAwait(false);
            registrarSimulado(res.ModoSimulado);
            if (res.Sucesso)
            {
                LimparPendenciaTampa(alimentacao, valorOriginal);
                restaurados.Add(rotulo);
            }
            else
            {
                registrarIndisponivel(res.AvisoIndisponibilidade);
                falhas.Add($"{rotulo} ({res.MensagemPtBr})");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return true;
        }
        catch (Exception ex)
        {
            falhas.Add($"{rotulo} ({ex.GetType().Name}: {ex.Message})");
        }

        return false;
    }

    private void LimparPendenciaTampa(TipoAlimentacao alimentacao, AcaoTampa? atualConhecido)
    {
        lock (_trava)
        {
            if (alimentacao == TipoAlimentacao.Tomada)
            {
                _pendenciasRestauracao.TampaTomada = false;
                _valorTemporarioTampaTomada = null;
                if (atualConhecido.HasValue)
                {
                    _acaoTampaTomadaAtual = atualConhecido.Value;
                }
            }
            else
            {
                _pendenciasRestauracao.TampaBateria = false;
                _valorTemporarioTampaBateria = null;
                if (atualConhecido.HasValue)
                {
                    _acaoTampaBateriaAtual = atualConhecido.Value;
                }
            }
        }
    }

    private async Task<bool> VerificarTampaAlteradaAposErroAsync(
        TipoAlimentacao alimentacao,
        AcaoTampa? valorOriginal,
        bool pendenciaAnterior)
    {
        if (pendenciaAnterior)
        {
            return true;
        }

        try
        {
            var estado = await _controleEnergia.ConsultarEstadoEnergiaAsync(CancellationToken.None).ConfigureAwait(false);
            var atual = alimentacao == TipoAlimentacao.Tomada ? estado.AcaoTampaTomada : estado.AcaoTampaBateria;
            if (!atual.HasValue || !valorOriginal.HasValue)
            {
                return true;
            }

            return atual.Value != valorOriginal.Value;
        }
        catch
        {
            return true;
        }
    }

    private async Task<bool> VerificarTelaAlteradaAposErroAsync(bool telaEstavaApagada, bool pendenciaAnterior)
    {
        if (pendenciaAnterior)
        {
            return true;
        }

        if (telaEstavaApagada)
        {
            return false;
        }

        try
        {
            var estado = await _controleTela.ConsultarEstadoTelaAsync(CancellationToken.None).ConfigureAwait(false);
            return estado.TelaApagada;
        }
        catch
        {
            return true;
        }
    }

    private async Task<bool> VerificarInibicaoAlteradaAposErroAsync(bool suspensaoEstavaInibida, bool pendenciaAnterior)
    {
        if (pendenciaAnterior)
        {
            return true;
        }

        try
        {
            var estado = await _controleTela.ConsultarEstadoTelaAsync(CancellationToken.None).ConfigureAwait(false);
            return estado.SuspensaoInibida && !suspensaoEstavaInibida;
        }
        catch
        {
            return true;
        }
    }

    private async Task<string?> TentarPersistirPreEscritaAsync(
        EstadoAnteriorModoAutonomo anterior,
        PendenciasRestauracaoDuraveis pendencias,
        AcaoTampa? valorTempTomada,
        AcaoTampa? valorTempBateria,
        int nivelCritico,
        CancellationToken cancellationToken)
    {
        try
        {
            await _repositorioEstado.SalvarAsync(
                new EstadoDuravelModoAutonomo
                {
                    ModoAutonomoAtivo = false,
                    AutonomoIniciadoEmUtc = null,
                    AutonomoExpiraEmUtc = null,
                    NivelCriticoBateriaPercentual = nivelCritico,
                    SnapshotOriginal = anterior,
                    Pendencias = pendencias,
                    ValorTemporarioTampaTomada = valorTempTomada,
                    ValorTemporarioTampaBateria = valorTempBateria,
                    AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
                },
                cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"falha ao persistir registro durável pré-escrita ({ex.GetType().Name}: {SanitizadorLogSeguro.SanitizarTexto(ex.Message, 160)})";
        }
    }

    private async Task PersistirEstadoAtualMelhorEsforcoAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _repositorioEstado.SalvarAsync(CriarEstadoDuravelAtual(), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Melhor esforço quando chamado em caminho secundário já tratado.
        }
    }

    private async Task<string?> PersistirEstadoAtualComErroAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _repositorioEstado.SalvarAsync(CriarEstadoDuravelAtual(), cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return $"falha ao persistir estado durável ({ex.GetType().Name}: {SanitizadorLogSeguro.SanitizarTexto(ex.Message, 160)})";
        }
    }

    private EstadoDuravelModoAutonomo CriarEstadoDuravelParaFimDeCiclo(EstadoAnteriorModoAutonomo anterior)
    {
        lock (_trava)
        {
            var pendencias = _pendenciasRestauracao.ParaDuravel();
            return new EstadoDuravelModoAutonomo
            {
                ModoAutonomoAtivo = false,
                AutonomoIniciadoEmUtc = null,
                AutonomoExpiraEmUtc = null,
                NivelCriticoBateriaPercentual = _nivelCriticoBateriaPercentual,
                SnapshotOriginal = pendencias.PossuiAlguma ? anterior : null,
                Pendencias = pendencias,
                ValorTemporarioTampaTomada = pendencias.TampaTomada ? _valorTemporarioTampaTomada : null,
                ValorTemporarioTampaBateria = pendencias.TampaBateria ? _valorTemporarioTampaBateria : null,
                AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
            };
        }
    }

    private async Task<string?> TentarSalvarEstadoDuravelAsync(
        EstadoDuravelModoAutonomo estado,
        CancellationToken cancellationToken)
    {
        try
        {
            await _repositorioEstado.SalvarAsync(estado, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return $"falha ao persistir estado durável ({ex.GetType().Name}: {SanitizadorLogSeguro.SanitizarTexto(ex.Message, 160)})";
        }
    }

    private EstadoDuravelModoAutonomo CriarEstadoDuravelAtual()
    {
        lock (_trava)
        {
            return new EstadoDuravelModoAutonomo
            {
                ModoAutonomoAtivo = _modoAutonomoAtivo,
                AutonomoIniciadoEmUtc = _autonomoIniciadoEmUtc,
                AutonomoExpiraEmUtc = _autonomoExpiraEmUtc,
                NivelCriticoBateriaPercentual = _nivelCriticoBateriaPercentual,
                SnapshotOriginal = _estadoAnteriorAutonomo,
                Pendencias = _pendenciasRestauracao.ParaDuravel(),
                ValorTemporarioTampaTomada = _valorTemporarioTampaTomada,
                ValorTemporarioTampaBateria = _valorTemporarioTampaBateria,
                AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
            };
        }
    }

    private void CarregarEstadoPersistidoInicial()
    {
        try
        {
            var persistido = _repositorioEstado.CarregarSeExistir();
            if (persistido is null)
            {
                return;
            }

            if (persistido.NivelCriticoBateriaPercentual is >= 5 and <= 50)
            {
                _nivelCriticoBateriaPercentual = persistido.NivelCriticoBateriaPercentual;
            }

            var possuiPendencias = persistido.Pendencias.PossuiAlguma;
            if (persistido.ModoAutonomoAtivo && persistido.SnapshotOriginal is not null)
            {
                _pendenciasRestauracao.TampaTomada = persistido.Pendencias.TampaTomada || persistido.SnapshotOriginal.AcaoTampaTomada.HasValue;
                _pendenciasRestauracao.TampaBateria = persistido.Pendencias.TampaBateria || persistido.SnapshotOriginal.AcaoTampaBateria.HasValue;
                _pendenciasRestauracao.ReacenderTela = persistido.Pendencias.ReacenderTela || !persistido.SnapshotOriginal.TelaEstavaApagada;
                _pendenciasRestauracao.InibicaoSuspensao = persistido.Pendencias.InibicaoSuspensao;
                _origemInterruptaEstavaAtiva = true;
                possuiPendencias = _pendenciasRestauracao.PossuiAlguma;
            }
            else if (possuiPendencias)
            {
                _pendenciasRestauracao.TampaTomada = persistido.Pendencias.TampaTomada;
                _pendenciasRestauracao.TampaBateria = persistido.Pendencias.TampaBateria;
                _pendenciasRestauracao.ReacenderTela = persistido.Pendencias.ReacenderTela;
                _pendenciasRestauracao.InibicaoSuspensao = persistido.Pendencias.InibicaoSuspensao;
            }

            if (possuiPendencias || persistido.ModoAutonomoAtivo)
            {
                _estadoAnteriorAutonomo = persistido.SnapshotOriginal;
                _valorTemporarioTampaTomada = persistido.ValorTemporarioTampaTomada ?? AcaoTampa.ContinuarFuncionando;
                _valorTemporarioTampaBateria = persistido.ValorTemporarioTampaBateria ?? AcaoTampa.ContinuarFuncionando;
                _recuperacaoPosReinicioPendente = true;
            }
        }
        catch (Exception ex)
        {
            _erroCarregamentoPersistido =
                $"Falha ao carregar registro durável de modos de energia ({ex.GetType().Name}: {SanitizadorLogSeguro.SanitizarTexto(ex.Message, 160)}).";
            _recuperacaoPosReinicioPendente = true;
        }
    }

    private static bool PlanoOuEsquemaDivergente(
        EstadoAnteriorModoAutonomo anterior,
        EstadoEnergiaSistema estadoAtual)
    {
        if (!string.IsNullOrWhiteSpace(anterior.EsquemaEnergiaOriginalId))
        {
            if (string.IsNullOrWhiteSpace(estadoAtual.EsquemaEnergiaAtivoId)
                || !string.Equals(anterior.EsquemaEnergiaOriginalId, estadoAtual.EsquemaEnergiaAtivoId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return anterior.PlanoEnergiaOriginal != estadoAtual.PlanoEnergiaAtivo;
    }

    private static string DescreverPlano(PlanoEnergiaBase? plano, string? esquemaId)
    {
        if (plano.HasValue && !string.IsNullOrWhiteSpace(esquemaId))
        {
            return $"{plano.Value} ({esquemaId})";
        }

        if (plano.HasValue)
        {
            return plano.Value.ToString();
        }

        if (!string.IsNullOrWhiteSpace(esquemaId))
        {
            return esquemaId;
        }

        return "desconhecido";
    }

    public static bool TentarInterpretarDuracao(string? texto, out TimeSpan duracao)
    {
        duracao = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(texto))
        {
            return false;
        }

        var normalizado = texto.Trim().ToLowerInvariant();
        if (normalizado.EndsWith('h') && int.TryParse(normalizado[..^1], out var horas) && horas > 0)
        {
            duracao = TimeSpan.FromHours(horas);
            return true;
        }

        if (normalizado.EndsWith('m') && int.TryParse(normalizado[..^1], out var minutos) && minutos > 0)
        {
            duracao = TimeSpan.FromMinutes(minutos);
            return true;
        }

        if (TimeSpan.TryParse(normalizado, out var ts) && ts > TimeSpan.Zero)
        {
            duracao = ts;
            return true;
        }

        return false;
    }

    private static string FormatarDuracao(TimeSpan duracao)
    {
        if (duracao.TotalHours >= 1 && duracao.Minutes == 0)
        {
            return $"{(int)duracao.TotalHours}h";
        }

        if (duracao.TotalMinutes >= 1)
        {
            return $"{(int)duracao.TotalMinutes}m";
        }

        return $"{(int)duracao.TotalSeconds}s";
    }
}
