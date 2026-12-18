using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Energia;

internal sealed class PendenciasRestauracaoAutonomo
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

internal sealed record ResultadoExecucaoRestauracao(
    IReadOnlyList<string> Falhas,
    IReadOnlyList<string> Restaurados,
    IReadOnlyList<string> ObservacoesPreservadas,
    bool AlgumSimulado,
    bool AlgumIndisponivel,
    bool CanceladoPeloChamador);

/// <summary>
/// Estado interno sincronizado e persistência durável compartilhados pelos colaboradores de GerenciadorModosEnergia.
/// </summary>
internal sealed class EstadoInternoModosEnergia
{
    private readonly IRelogio _relogio;
    private readonly IRepositorioEstadoModosEnergia _repositorioEstado;

    public object Trava { get; } = new();
    public bool ModoAutonomoAtivo { get; set; }
    public bool ModoTransporteAtivo { get; set; }
    public DateTimeOffset? AutonomoIniciadoEmUtc { get; set; }
    public DateTimeOffset? AutonomoExpiraEmUtc { get; set; }
    public int NivelCriticoBateriaPercentual { get; set; } = 10;
    public bool EscolhaExplicitaTampaRegistrada { get; set; }
    public AcaoTampa? AcaoTampaTomadaAtual { get; set; }
    public AcaoTampa? AcaoTampaBateriaAtual { get; set; }
    public EstadoAnteriorModoAutonomo? EstadoAnteriorAutonomo { get; set; }
    public PendenciasRestauracaoAutonomo PendenciasRestauracao { get; } = new();
    public AcaoTampa? ValorTemporarioTampaTomada { get; set; }
    public AcaoTampa? ValorTemporarioTampaBateria { get; set; }
    public bool RecuperacaoPosReinicioPendente { get; set; }
    public bool OrigemInterruptaEstavaAtiva { get; set; }
    public string? ErroCarregamentoPersistido { get; set; }
    public bool? UltimoNaTomada { get; set; }
    public bool AlertaTampaFechadaBateriaEmitido { get; set; }
    public bool AlertaBateriaCriticaEmitido { get; set; }

    public EstadoInternoModosEnergia(IRelogio relogio, IRepositorioEstadoModosEnergia repositorioEstado)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _repositorioEstado = repositorioEstado ?? throw new ArgumentNullException(nameof(repositorioEstado));
    }

    public EstadoModosEnergia ObterSnapshotPublico()
    {
        lock (Trava)
        {
            return new EstadoModosEnergia(
                ModoAutonomoAtivo: ModoAutonomoAtivo,
                ModoTransporteAtivo: ModoTransporteAtivo,
                AutonomoIniciadoEmUtc: AutonomoIniciadoEmUtc,
                AutonomoExpiraEmUtc: AutonomoExpiraEmUtc,
                NivelCriticoBateriaPercentual: NivelCriticoBateriaPercentual,
                EscolhaExplicitaTampaRegistrada: EscolhaExplicitaTampaRegistrada,
                AcaoTampaTomadaAtual: AcaoTampaTomadaAtual,
                AcaoTampaBateriaAtual: AcaoTampaBateriaAtual,
                RestauracaoAutonomoPendente: PendenciasRestauracao.PossuiAlguma || ErroCarregamentoPersistido is not null);
        }
    }

    public void LimparPendenciaTampa(TipoAlimentacao alimentacao, AcaoTampa? atualConhecido)
    {
        lock (Trava)
        {
            if (alimentacao == TipoAlimentacao.Tomada)
            {
                PendenciasRestauracao.TampaTomada = false;
                ValorTemporarioTampaTomada = null;
                if (atualConhecido.HasValue)
                {
                    AcaoTampaTomadaAtual = atualConhecido.Value;
                }
            }
            else
            {
                PendenciasRestauracao.TampaBateria = false;
                ValorTemporarioTampaBateria = null;
                if (atualConhecido.HasValue)
                {
                    AcaoTampaBateriaAtual = atualConhecido.Value;
                }
            }
        }
    }

    public void CarregarEstadoPersistidoInicial()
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
                NivelCriticoBateriaPercentual = persistido.NivelCriticoBateriaPercentual;
            }

            var possuiPendencias = persistido.Pendencias.PossuiAlguma;
            if (persistido.ModoAutonomoAtivo && persistido.SnapshotOriginal is not null)
            {
                PendenciasRestauracao.TampaTomada = persistido.Pendencias.TampaTomada || persistido.SnapshotOriginal.AcaoTampaTomada.HasValue;
                PendenciasRestauracao.TampaBateria = persistido.Pendencias.TampaBateria || persistido.SnapshotOriginal.AcaoTampaBateria.HasValue;
                PendenciasRestauracao.ReacenderTela = persistido.Pendencias.ReacenderTela || !persistido.SnapshotOriginal.TelaEstavaApagada;
                PendenciasRestauracao.InibicaoSuspensao = persistido.Pendencias.InibicaoSuspensao;
                OrigemInterruptaEstavaAtiva = true;
                possuiPendencias = PendenciasRestauracao.PossuiAlguma;
            }
            else if (possuiPendencias)
            {
                PendenciasRestauracao.TampaTomada = persistido.Pendencias.TampaTomada;
                PendenciasRestauracao.TampaBateria = persistido.Pendencias.TampaBateria;
                PendenciasRestauracao.ReacenderTela = persistido.Pendencias.ReacenderTela;
                PendenciasRestauracao.InibicaoSuspensao = persistido.Pendencias.InibicaoSuspensao;
            }

            if (possuiPendencias || persistido.ModoAutonomoAtivo)
            {
                EstadoAnteriorAutonomo = persistido.SnapshotOriginal;
                ValorTemporarioTampaTomada = persistido.ValorTemporarioTampaTomada ?? AcaoTampa.ContinuarFuncionando;
                ValorTemporarioTampaBateria = persistido.ValorTemporarioTampaBateria ?? AcaoTampa.ContinuarFuncionando;
                RecuperacaoPosReinicioPendente = true;
            }
        }
        catch (Exception ex)
        {
            ErroCarregamentoPersistido =
                $"Falha ao carregar registro durável de modos de energia ({ex.GetType().Name}: {SanitizadorLogSeguro.SanitizarTexto(ex.Message, 160)}).";
            RecuperacaoPosReinicioPendente = true;
        }
    }

    public async Task<string?> TentarPersistirPreEscritaAsync(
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

    public Task SalvarEstadoDuravelDiretoAsync(EstadoDuravelModoAutonomo estado, CancellationToken cancellationToken) =>
        _repositorioEstado.SalvarAsync(estado, cancellationToken);

    public async Task PersistirEstadoAtualMelhorEsforcoAsync(CancellationToken cancellationToken)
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

    public Task<string?> PersistirEstadoAtualComErroAsync(CancellationToken cancellationToken) =>
        TentarSalvarEstadoDuravelAsync(CriarEstadoDuravelAtual(), cancellationToken);

    public Task LimparEstadoSemSnapshotAsync()
    {
        lock (Trava)
        {
            LimparFlagsModoAutonomoSemTrava();
            PendenciasRestauracao.Limpar();
            ValorTemporarioTampaTomada = null;
            ValorTemporarioTampaBateria = null;
        }

        return PersistirEstadoAtualMelhorEsforcoAsync(CancellationToken.None);
    }

    public async Task<(List<string> FalhasTotais, bool AindaTemPendencia)> FinalizarCicloAutonomoAsync(
        EstadoAnteriorModoAutonomo anterior,
        ResultadoExecucaoRestauracao resultadoExecucao,
        CancellationToken cancellationToken)
    {
        var estadoParaPersistir = CriarEstadoDuravelParaFimDeCiclo(anterior);
        var erroPersistencia = await TentarSalvarEstadoDuravelAsync(estadoParaPersistir, CancellationToken.None).ConfigureAwait(false);

        bool aindaTemPendencia;
        lock (Trava)
        {
            LimparFlagsModoAutonomoSemTrava();

            aindaTemPendencia = PendenciasRestauracao.PossuiAlguma;
            if (!aindaTemPendencia)
            {
                EstadoAnteriorAutonomo = null;
                ValorTemporarioTampaTomada = null;
                ValorTemporarioTampaBateria = null;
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

        return (falhasTotais, aindaTemPendencia);
    }

    private void LimparFlagsModoAutonomoSemTrava()
    {
        ModoAutonomoAtivo = false;
        AutonomoIniciadoEmUtc = null;
        AutonomoExpiraEmUtc = null;
        RecuperacaoPosReinicioPendente = false;
        OrigemInterruptaEstavaAtiva = false;
        AlertaTampaFechadaBateriaEmitido = false;
        AlertaBateriaCriticaEmitido = false;
    }

    public EstadoDuravelModoAutonomo CriarEstadoDuravelParaFimDeCiclo(EstadoAnteriorModoAutonomo anterior)
    {
        lock (Trava)
        {
            var pendencias = PendenciasRestauracao.ParaDuravel();
            return new EstadoDuravelModoAutonomo
            {
                ModoAutonomoAtivo = false,
                AutonomoIniciadoEmUtc = null,
                AutonomoExpiraEmUtc = null,
                NivelCriticoBateriaPercentual = NivelCriticoBateriaPercentual,
                SnapshotOriginal = pendencias.PossuiAlguma ? anterior : null,
                Pendencias = pendencias,
                ValorTemporarioTampaTomada = pendencias.TampaTomada ? ValorTemporarioTampaTomada : null,
                ValorTemporarioTampaBateria = pendencias.TampaBateria ? ValorTemporarioTampaBateria : null,
                AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
            };
        }
    }

    public async Task<string?> TentarSalvarEstadoDuravelAsync(EstadoDuravelModoAutonomo estado, CancellationToken cancellationToken)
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

    public EstadoDuravelModoAutonomo CriarEstadoDuravelAtual()
    {
        lock (Trava)
        {
            return new EstadoDuravelModoAutonomo
            {
                ModoAutonomoAtivo = ModoAutonomoAtivo,
                AutonomoIniciadoEmUtc = AutonomoIniciadoEmUtc,
                AutonomoExpiraEmUtc = AutonomoExpiraEmUtc,
                NivelCriticoBateriaPercentual = NivelCriticoBateriaPercentual,
                SnapshotOriginal = EstadoAnteriorAutonomo,
                Pendencias = PendenciasRestauracao.ParaDuravel(),
                ValorTemporarioTampaTomada = ValorTemporarioTampaTomada,
                ValorTemporarioTampaBateria = ValorTemporarioTampaBateria,
                AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
            };
        }
    }
}
