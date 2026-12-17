namespace NotebookBot.Core.Energia;

/// <summary>
/// Executa restauração pendente e recuperação idempotente pós-reinício do modo autônomo,
/// sem nunca ligar a tela no boot e sem sobrescrever alterações manuais ou planos diferentes.
/// </summary>
internal sealed class RestauradorPendenteModoAutonomo
{
    private readonly IControleTela _controleTela;
    private readonly EstadoInternoModosEnergia _estado;
    private readonly RestauradorPoliticasTampa _restauradorTampas;

    public RestauradorPendenteModoAutonomo(
        IControleEnergia controleEnergia,
        IControleTela controleTela,
        EstadoInternoModosEnergia estado)
    {
        ArgumentNullException.ThrowIfNull(controleEnergia);
        _controleTela = controleTela ?? throw new ArgumentNullException(nameof(controleTela));
        _estado = estado ?? throw new ArgumentNullException(nameof(estado));
        _restauradorTampas = new RestauradorPoliticasTampa(controleEnergia, estado);
    }

    public async Task<ResultadoOperacaoEnergia> RecuperarAposReinicioInternoAsync(CancellationToken cancellationToken)
    {
        EstadoAnteriorModoAutonomo? anterior;
        bool restaurarTomada, restaurarBateria, restaurarTela, restaurarInibicao, precisaRecuperar;
        string? erroCarregamento;

        lock (_estado.Trava)
        {
            erroCarregamento = _estado.ErroCarregamentoPersistido;
            anterior = _estado.EstadoAnteriorAutonomo;
            precisaRecuperar = _estado.RecuperacaoPosReinicioPendente || _estado.PendenciasRestauracao.PossuiAlguma;
            restaurarTomada = _estado.PendenciasRestauracao.TampaTomada && anterior?.AcaoTampaTomada is not null;
            restaurarBateria = _estado.PendenciasRestauracao.TampaBateria && anterior?.AcaoTampaBateria is not null;
            restaurarTela = _estado.PendenciasRestauracao.ReacenderTela && anterior is not null && !anterior.TelaEstavaApagada;
            restaurarInibicao = _estado.PendenciasRestauracao.InibicaoSuspensao && anterior is not null;
        }

        if (erroCarregamento is not null)
        {
            lock (_estado.Trava)
            {
                _estado.RecuperacaoPosReinicioPendente = false;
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
            lock (_estado.Trava)
            {
                _estado.ModoAutonomoAtivo = false;
                _estado.AutonomoIniciadoEmUtc = null;
                _estado.AutonomoExpiraEmUtc = null;
                _estado.PendenciasRestauracao.Limpar();
                _estado.ValorTemporarioTampaTomada = null;
                _estado.ValorTemporarioTampaBateria = null;
                _estado.RecuperacaoPosReinicioPendente = false;
                _estado.OrigemInterruptaEstavaAtiva = false;
            }

            await _estado.PersistirEstadoAtualMelhorEsforcoAsync(CancellationToken.None).ConfigureAwait(false);
            return ResultadoOperacaoEnergia.Falha(
                "Registro pós-reinício sem snapshot original preservado; nenhuma política foi alterada.",
                avisoIndisponibilidade: true);
        }

        cancellationToken.ThrowIfCancellationRequested();

        var resultadoExecucao = await ExecutarRestauracaoPendenteAsync(
            anterior, restaurarTomada, restaurarBateria, restaurarTela, restaurarInibicao, modoReinicio: true, cancellationToken)
            .ConfigureAwait(false);

        var estadoParaPersistir = _estado.CriarEstadoDuravelParaFimDeCiclo(anterior);
        var erroPersistencia = await _estado.TentarSalvarEstadoDuravelAsync(estadoParaPersistir, CancellationToken.None)
            .ConfigureAwait(false);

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

    public async Task<ResultadoExecucaoRestauracao> ExecutarRestauracaoPendenteAsync(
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
            var cancelado = await _restauradorTampas.RestaurarTampasAsync(
                anterior, restaurarTomada, restaurarBateria, falhas, restaurados, observacoesPreservadas,
                r => algumSimulado |= r, r => algumIndisponivel |= r, cancellationToken).ConfigureAwait(false);
            if (cancelado)
            {
                return new ResultadoExecucaoRestauracao(falhas, restaurados, observacoesPreservadas, algumSimulado, algumIndisponivel, true);
            }
        }

        if (restaurarTela && !anterior.TelaEstavaApagada)
        {
            var cancelado = await RestaurarTelaAsync(
                modoReinicio, falhas, restaurados,
                r => algumSimulado |= r, r => algumIndisponivel |= r, cancellationToken).ConfigureAwait(false);
            if (cancelado)
            {
                return new ResultadoExecucaoRestauracao(falhas, restaurados, observacoesPreservadas, algumSimulado, algumIndisponivel, true);
            }
        }

        if (restaurarInibicao)
        {
            var cancelado = await RestaurarInibicaoAsync(
                anterior, modoReinicio, falhas, restaurados,
                r => algumSimulado |= r, r => algumIndisponivel |= r, cancellationToken).ConfigureAwait(false);
            if (cancelado)
            {
                return new ResultadoExecucaoRestauracao(falhas, restaurados, observacoesPreservadas, algumSimulado, algumIndisponivel, true);
            }
        }

        return new ResultadoExecucaoRestauracao(falhas, restaurados, observacoesPreservadas, algumSimulado, algumIndisponivel, false);
    }

    private async Task<bool> RestaurarTelaAsync(
        bool modoReinicio,
        List<string> falhas,
        List<string> restaurados,
        Action<bool> registrarSimulado,
        Action<bool> registrarIndisponivel,
        CancellationToken cancellationToken)
    {
        if (modoReinicio)
        {
            // Nunca reacende/liga a tela automaticamente durante recuperação de boot/reinício do serviço.
            lock (_estado.Trava)
            {
                _estado.PendenciasRestauracao.ReacenderTela = false;
            }

            return false;
        }

        try
        {
            var resTela = await _controleTela.ReacenderTelaAsync(cancellationToken).ConfigureAwait(false);
            registrarSimulado(resTela.ModoSimulado);
            if (resTela.Sucesso)
            {
                lock (_estado.Trava)
                {
                    _estado.PendenciasRestauracao.ReacenderTela = false;
                }

                restaurados.Add("tela");
            }
            else
            {
                registrarIndisponivel(resTela.AvisoIndisponibilidade);
                falhas.Add($"tela ({resTela.MensagemPtBr})");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return true;
        }
        catch (Exception ex)
        {
            falhas.Add($"tela ({ex.GetType().Name}: {ex.Message})");
        }

        return false;
    }

    private async Task<bool> RestaurarInibicaoAsync(
        EstadoAnteriorModoAutonomo anterior,
        bool modoReinicio,
        List<string> falhas,
        List<string> restaurados,
        Action<bool> registrarSimulado,
        Action<bool> registrarIndisponivel,
        CancellationToken cancellationToken)
    {
        try
        {
            if (modoReinicio)
            {
                var estadoTela = await _controleTela.ConsultarEstadoTelaAsync(cancellationToken).ConfigureAwait(false);
                registrarSimulado(estadoTela.ModoSimulado);

                if (anterior.SuspensaoEstavaInibida || !estadoTela.SuspensaoInibida)
                {
                    lock (_estado.Trava)
                    {
                        _estado.PendenciasRestauracao.InibicaoSuspensao = false;
                    }

                    return false;
                }
            }

            var alvo = modoReinicio ? false : anterior.SuspensaoEstavaInibida;
            var resInibicao = await _controleTela.DefinirInibicaoSuspensaoAsync(alvo, null, cancellationToken).ConfigureAwait(false);
            registrarSimulado(resInibicao.ModoSimulado);
            if (resInibicao.Sucesso)
            {
                lock (_estado.Trava)
                {
                    _estado.PendenciasRestauracao.InibicaoSuspensao = false;
                }

                restaurados.Add("inibição de suspensão");
            }
            else
            {
                registrarIndisponivel(resInibicao.AvisoIndisponibilidade);
                falhas.Add($"inibição de suspensão ({resInibicao.MensagemPtBr})");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return true;
        }
        catch (Exception ex)
        {
            falhas.Add($"inibição de suspensão ({ex.GetType().Name}: {ex.Message})");
        }

        return false;
    }
}
