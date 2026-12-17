namespace NotebookBot.Core.Energia;

internal sealed class ContextoAtivacaoModoAutonomo
{
    public bool JaEstavaAtivo { get; init; }
    public required EstadoAnteriorModoAutonomo Anterior { get; init; }
    public required EstadoEnergiaSistema EstadoEnergia { get; init; }
    public int NivelCritico { get; init; }
    public bool AplicadaOuPendenteTomada { get; set; }
    public bool AplicadaOuPendenteBateria { get; set; }
    public bool AplicadaOuPendenteTela { get; set; }
    public bool AplicadaOuPendenteInibicao { get; set; }
    public AcaoTampa? ValorTempTomada { get; set; }
    public AcaoTampa? ValorTempBateria { get; set; }
    public bool AlgumSimulado { get; set; }
}

/// <summary>
/// Executa o encerramento do modo autônomo, rollback de ativação parcial e restauração de pendências remanescentes.
/// </summary>
internal sealed class DesativadorModoAutonomo
{
    private readonly EstadoInternoModosEnergia _estado;
    private readonly RestauradorPendenteModoAutonomo _restaurador;

    public DesativadorModoAutonomo(
        EstadoInternoModosEnergia estado,
        RestauradorPendenteModoAutonomo restaurador)
    {
        _estado = estado;
        _restaurador = restaurador;
    }

    public async Task<ResultadoOperacaoEnergia> SairModoAutonomoInternoAsync(CancellationToken cancellationToken)
    {
        EstadoAnteriorModoAutonomo? anterior;
        bool estavaAtivo, restaurarTomada, restaurarBateria, restaurarTela, restaurarInibicao;
        string? erroCarregamento;

        lock (_estado.Trava)
        {
            estavaAtivo = _estado.ModoAutonomoAtivo;
            anterior = _estado.EstadoAnteriorAutonomo;
            erroCarregamento = _estado.ErroCarregamentoPersistido;

            if (!estavaAtivo && !_estado.PendenciasRestauracao.PossuiAlguma && erroCarregamento is null)
            {
                return ResultadoOperacaoEnergia.Ok("O modo autônomo já está desativado.");
            }

            if (estavaAtivo && anterior is not null && !_estado.PendenciasRestauracao.PossuiAlguma)
            {
                _estado.PendenciasRestauracao.TampaTomada = anterior.AcaoTampaTomada.HasValue;
                _estado.PendenciasRestauracao.TampaBateria = anterior.AcaoTampaBateria.HasValue;
                _estado.PendenciasRestauracao.ReacenderTela = !anterior.TelaEstavaApagada;
                _estado.PendenciasRestauracao.InibicaoSuspensao = true;
            }

            restaurarTomada = _estado.PendenciasRestauracao.TampaTomada && anterior?.AcaoTampaTomada is not null;
            restaurarBateria = _estado.PendenciasRestauracao.TampaBateria && anterior?.AcaoTampaBateria is not null;
            restaurarTela = _estado.PendenciasRestauracao.ReacenderTela && anterior is not null && !anterior.TelaEstavaApagada;
            restaurarInibicao = _estado.PendenciasRestauracao.InibicaoSuspensao && anterior is not null;
        }

        if (erroCarregamento is not null)
        {
            return ResultadoOperacaoEnergia.Falha(
                $"{erroCarregamento} Não foi possível restaurar com segurança sem sobrescrever políticas atuais.",
                avisoIndisponibilidade: true);
        }

        if (anterior is null)
        {
            lock (_estado.Trava)
            {
                _estado.ModoAutonomoAtivo = false;
                _estado.AutonomoIniciadoEmUtc = null;
                _estado.AutonomoExpiraEmUtc = null;
                _estado.PendenciasRestauracao.Limpar();
                _estado.ValorTemporarioTampaTomada = null;
                _estado.ValorTemporarioTampaBateria = null;
                _estado.RecuperacaoPosReinicioPendente = false;
                _estado.AlertaTampaFechadaBateriaEmitido = false;
                _estado.AlertaBateriaCriticaEmitido = false;
            }

            await _estado.PersistirEstadoAtualMelhorEsforcoAsync(CancellationToken.None).ConfigureAwait(false);
            return ResultadoOperacaoEnergia.Falha("Não há snapshot anterior preservado para restaurar o modo autônomo.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var resultadoExecucao = await _restaurador.ExecutarRestauracaoPendenteAsync(
            anterior, restaurarTomada, restaurarBateria, restaurarTela, restaurarInibicao, modoReinicio: false, cancellationToken).ConfigureAwait(false);

        var estadoParaPersistir = _estado.CriarEstadoDuravelParaFimDeCiclo(anterior);
        var erroPersistencia = await _estado.TentarSalvarEstadoDuravelAsync(estadoParaPersistir, CancellationToken.None).ConfigureAwait(false);

        bool aindaTemPendencia;
        lock (_estado.Trava)
        {
            _estado.ModoAutonomoAtivo = false;
            _estado.AutonomoIniciadoEmUtc = null;
            _estado.AutonomoExpiraEmUtc = null;
            _estado.RecuperacaoPosReinicioPendente = false;
            _estado.OrigemInterruptaEstavaAtiva = false;
            _estado.AlertaTampaFechadaBateriaEmitido = false;
            _estado.AlertaBateriaCriticaEmitido = false;

            aindaTemPendencia = _estado.PendenciasRestauracao.PossuiAlguma;
            if (!aindaTemPendencia)
            {
                _estado.EstadoAnteriorAutonomo = null;
                _estado.ValorTemporarioTampaTomada = null;
                _estado.ValorTemporarioTampaBateria = null;
            }
        }

        if (resultadoExecucao.CanceladoPeloChamador)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        var falhasTotais = resultadoExecucao.Falhas.ToList();
        if (erroPersistencia is not null) falhasTotais.Add(erroPersistencia);

        if (falhasTotais.Count > 0 || aindaTemPendencia)
        {
            var detalhe = falhasTotais.Count > 0 ? string.Join("; ", falhasTotais) : "itens pendentes permanecem aguardando nova tentativa";
            var prefixo = estavaAtivo ? "Modo autônomo encerrado, porém houve falha ao restaurar" : "Nova tentativa de restauração do modo autônomo falhou parcialmente";
            return ResultadoOperacaoEnergia.Falha(
                $"{prefixo}: {detalhe}. Restauração pendente preservada para nova tentativa.",
                resultadoExecucao.AlgumSimulado, resultadoExecucao.AlgumIndisponivel);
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

    public async Task<ResultadoOperacaoEnergia> TratarFalhaAtivacaoAsync(
        ContextoAtivacaoModoAutonomo ctx, string motivoAtivacao, bool avisoIndisponibilidade)
    {
        if (ctx.JaEstavaAtivo)
        {
            return ResultadoOperacaoEnergia.Falha(
                $"Não foi possível renovar o modo autônomo ({motivoAtivacao}). O modo autônomo permanece ativo com o snapshot original preservado.",
                ctx.AlgumSimulado, avisoIndisponibilidade);
        }

        var (falhasRollback, simRollback, indispRollback) = await ReverterConfiguracoesAtivacaoAsync(ctx).ConfigureAwait(false);
        var algumSimulado = ctx.AlgumSimulado | simRollback;
        avisoIndisponibilidade |= indispRollback;

        if (falhasRollback.Count > 0)
        {
            return ResultadoOperacaoEnergia.Falha(
                $"Não foi possível ativar o modo autônomo ({motivoAtivacao}) e houve falha no rollback: {string.Join("; ", falhasRollback)}. Restauração pendente preservada para nova tentativa.",
                algumSimulado, avisoIndisponibilidade);
        }

        return ResultadoOperacaoEnergia.Falha($"Não foi possível ativar o modo autônomo ({motivoAtivacao}).", algumSimulado, avisoIndisponibilidade);
    }

    public async Task TratarCancelamentoAtivacaoAsync(ContextoAtivacaoModoAutonomo ctx)
    {
        if (!ctx.JaEstavaAtivo)
        {
            await ReverterConfiguracoesAtivacaoAsync(ctx).ConfigureAwait(false);
        }
    }

    private async Task<(IReadOnlyList<string> FalhasRollback, bool AlgumSimulado, bool AlgumIndisponivel)>
        ReverterConfiguracoesAtivacaoAsync(ContextoAtivacaoModoAutonomo ctx)
    {
        lock (_estado.Trava)
        {
            if (ctx.AplicadaOuPendenteTomada && ctx.Anterior.AcaoTampaTomada.HasValue)
            {
                _estado.PendenciasRestauracao.TampaTomada = true;
                _estado.ValorTemporarioTampaTomada ??= AcaoTampa.ContinuarFuncionando;
            }
            else if (!_estado.PendenciasRestauracao.TampaTomada)
            {
                _estado.ValorTemporarioTampaTomada = null;
            }

            if (ctx.AplicadaOuPendenteBateria && ctx.Anterior.AcaoTampaBateria.HasValue)
            {
                _estado.PendenciasRestauracao.TampaBateria = true;
                _estado.ValorTemporarioTampaBateria ??= AcaoTampa.ContinuarFuncionando;
            }
            else if (!_estado.PendenciasRestauracao.TampaBateria)
            {
                _estado.ValorTemporarioTampaBateria = null;
            }

            if (ctx.AplicadaOuPendenteTela && !ctx.Anterior.TelaEstavaApagada) _estado.PendenciasRestauracao.ReacenderTela = true;
            if (ctx.AplicadaOuPendenteInibicao) _estado.PendenciasRestauracao.InibicaoSuspensao = true;
            if (_estado.PendenciasRestauracao.PossuiAlguma) _estado.EstadoAnteriorAutonomo = ctx.Anterior;
        }

        var resultadoExecucao = await _restaurador.ExecutarRestauracaoPendenteAsync(
            ctx.Anterior,
            restaurarTomada: ctx.AplicadaOuPendenteTomada && ctx.Anterior.AcaoTampaTomada.HasValue,
            restaurarBateria: ctx.AplicadaOuPendenteBateria && ctx.Anterior.AcaoTampaBateria.HasValue,
            restaurarTela: ctx.AplicadaOuPendenteTela && !ctx.Anterior.TelaEstavaApagada,
            restaurarInibicao: ctx.AplicadaOuPendenteInibicao,
            modoReinicio: false,
            CancellationToken.None).ConfigureAwait(false);

        lock (_estado.Trava)
        {
            _estado.RecuperacaoPosReinicioPendente = false;
            if (!_estado.PendenciasRestauracao.PossuiAlguma && !_estado.ModoAutonomoAtivo)
            {
                _estado.EstadoAnteriorAutonomo = null;
                _estado.ValorTemporarioTampaTomada = null;
                _estado.ValorTemporarioTampaBateria = null;
            }
        }

        var erroPersistencia = await _estado.PersistirEstadoAtualComErroAsync(CancellationToken.None).ConfigureAwait(false);
        var falhas = resultadoExecucao.Falhas.ToList();
        if (erroPersistencia is not null) falhas.Add(erroPersistencia);
        return (falhas, resultadoExecucao.AlgumSimulado, resultadoExecucao.AlgumIndisponivel);
    }
}
