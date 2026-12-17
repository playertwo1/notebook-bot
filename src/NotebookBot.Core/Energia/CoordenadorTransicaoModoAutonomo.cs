namespace NotebookBot.Core.Energia;

/// <summary>
/// Coordena ativação, renovação, rollback e saída do modo autônomo com persistência pré-escrita.
/// </summary>
internal sealed class CoordenadorTransicaoModoAutonomo
{
    private readonly IControleEnergia _controleEnergia;
    private readonly IControleTela _controleTela;
    private readonly IRelogio _relogio;
    private readonly EstadoInternoModosEnergia _estado;
    private readonly GuardaEstadoTampaETela _guarda;
    private readonly DesativadorModoAutonomo _desativador;

    public CoordenadorTransicaoModoAutonomo(
        IControleEnergia controleEnergia,
        IControleTela controleTela,
        IRelogio relogio,
        EstadoInternoModosEnergia estado,
        GuardaEstadoTampaETela guarda,
        RestauradorPendenteModoAutonomo restaurador)
    {
        _controleEnergia = controleEnergia ?? throw new ArgumentNullException(nameof(controleEnergia));
        _controleTela = controleTela ?? throw new ArgumentNullException(nameof(controleTela));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _estado = estado ?? throw new ArgumentNullException(nameof(estado));
        _guarda = guarda ?? throw new ArgumentNullException(nameof(guarda));
        _desativador = new DesativadorModoAutonomo(estado, restaurador ?? throw new ArgumentNullException(nameof(restaurador)));
    }

    public Task<ResultadoOperacaoEnergia> SairModoAutonomoInternoAsync(CancellationToken cancellationToken) =>
        _desativador.SairModoAutonomoInternoAsync(cancellationToken);

    public async Task<ResultadoOperacaoEnergia> AtivarModoAutonomoInternoAsync(
        TimeSpan? duracao,
        CancellationToken cancellationToken)
    {
        var (ctx, erroInicial) = await PrepararContextoAtivacaoAsync(cancellationToken).ConfigureAwait(false);
        if (erroInicial is not null || ctx is null)
        {
            return erroInicial!;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var erroEtapa = await AplicarTampaAsync(ctx, TipoAlimentacao.Tomada, cancellationToken).ConfigureAwait(false)
            ?? await AplicarTampaAsync(ctx, TipoAlimentacao.Bateria, cancellationToken).ConfigureAwait(false)
            ?? await AplicarApagarTelaAsync(ctx, cancellationToken).ConfigureAwait(false)
            ?? await AplicarInibicaoSuspensaoAsync(ctx, cancellationToken).ConfigureAwait(false);
        if (erroEtapa is not null)
        {
            return erroEtapa;
        }

        return await FinalizarAtivacaoAsync(ctx, duracao, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(ContextoAtivacaoModoAutonomo? Contexto, ResultadoOperacaoEnergia? Erro)> PrepararContextoAtivacaoAsync(
        CancellationToken cancellationToken)
    {
        var estadoEnergia = await _controleEnergia.ConsultarEstadoEnergiaAsync(cancellationToken).ConfigureAwait(false);
        var estadoTela = await _controleTela.ConsultarEstadoTelaAsync(cancellationToken).ConfigureAwait(false);

        bool jaEstavaAtivo, pendTomada, pendBateria, pendTela, pendInibicao;
        EstadoAnteriorModoAutonomo? anteriorExistente;
        AcaoTampa? valorTempTomada, valorTempBateria;
        int nivelCritico;

        lock (_estado.Trava)
        {
            jaEstavaAtivo = _estado.ModoAutonomoAtivo;
            anteriorExistente = _estado.EstadoAnteriorAutonomo;
            pendTomada = _estado.PendenciasRestauracao.TampaTomada;
            pendBateria = _estado.PendenciasRestauracao.TampaBateria;
            pendTela = _estado.PendenciasRestauracao.ReacenderTela;
            pendInibicao = _estado.PendenciasRestauracao.InibicaoSuspensao;
            valorTempTomada = _estado.ValorTemporarioTampaTomada;
            valorTempBateria = _estado.ValorTemporarioTampaBateria;
            nivelCritico = _estado.NivelCriticoBateriaPercentual;
        }

        if (!jaEstavaAtivo && anteriorExistente is not null && (pendTomada || pendBateria)
            && GuardaEstadoTampaETela.PlanoOuEsquemaDivergente(anteriorExistente, estadoEnergia))
        {
            pendTomada = false;
            pendBateria = false;
            valorTempTomada = null;
            valorTempBateria = null;
        }

        EstadoAnteriorModoAutonomo anterior;
        if (jaEstavaAtivo && anteriorExistente is not null)
        {
            anterior = anteriorExistente;
        }
        else
        {
            var usarSnapshotTampaPendente = (pendTomada || pendBateria) && anteriorExistente is not null;
            var acaoTomada = pendTomada && anteriorExistente?.AcaoTampaTomada is not null ? anteriorExistente.AcaoTampaTomada : estadoEnergia.AcaoTampaTomada;
            var acaoBateria = pendBateria && anteriorExistente?.AcaoTampaBateria is not null ? anteriorExistente.AcaoTampaBateria : estadoEnergia.AcaoTampaBateria;
            var telaApagada = pendTela && anteriorExistente is not null ? anteriorExistente.TelaEstavaApagada : estadoTela.TelaApagada;
            var suspInibida = pendInibicao && anteriorExistente is not null ? anteriorExistente.SuspensaoEstavaInibida : estadoTela.SuspensaoInibida;
            var planoOriginal = usarSnapshotTampaPendente ? anteriorExistente!.PlanoEnergiaOriginal : estadoEnergia.PlanoEnergiaAtivo;
            var esquemaOriginal = usarSnapshotTampaPendente ? anteriorExistente!.EsquemaEnergiaOriginalId : estadoEnergia.EsquemaEnergiaAtivoId;

            var erroPreCondicao = await _guarda.ValidarPoliticasRestauraveisAsync(
                acaoTomada, acaoBateria, estadoEnergia, planoOriginal, esquemaOriginal, cancellationToken).ConfigureAwait(false);
            if (erroPreCondicao is not null)
            {
                return (null, erroPreCondicao);
            }

            anterior = new EstadoAnteriorModoAutonomo(acaoTomada, acaoBateria, telaApagada, suspInibida, planoOriginal, esquemaOriginal);
        }

        return (new ContextoAtivacaoModoAutonomo
        {
            JaEstavaAtivo = jaEstavaAtivo,
            Anterior = anterior,
            EstadoEnergia = estadoEnergia,
            NivelCritico = nivelCritico,
            AplicadaOuPendenteTomada = pendTomada,
            AplicadaOuPendenteBateria = pendBateria,
            AplicadaOuPendenteTela = pendTela,
            AplicadaOuPendenteInibicao = pendInibicao,
            ValorTempTomada = valorTempTomada,
            ValorTempBateria = valorTempBateria,
            AlgumSimulado = estadoEnergia.ModoSimulado
        }, null);
    }

    private async Task<ResultadoOperacaoEnergia?> AplicarTampaAsync(
        ContextoAtivacaoModoAutonomo ctx, TipoAlimentacao alimentacao, CancellationToken cancellationToken)
    {
        var ehTomada = alimentacao == TipoAlimentacao.Tomada;
        var rotulo = ehTomada ? "tampa na tomada" : "tampa na bateria";
        var valorOriginal = ehTomada ? ctx.Anterior.AcaoTampaTomada : ctx.Anterior.AcaoTampaBateria;

        if (!ctx.JaEstavaAtivo)
        {
            var pendencias = new PendenciasRestauracaoDuraveis(
                ehTomada || ctx.AplicadaOuPendenteTomada,
                !ehTomada || ctx.AplicadaOuPendenteBateria,
                ctx.AplicadaOuPendenteTela,
                ctx.AplicadaOuPendenteInibicao);
            var erroPre = await _estado.TentarPersistirPreEscritaAsync(
                ctx.Anterior,
                pendencias,
                ehTomada ? AcaoTampa.ContinuarFuncionando : ctx.ValorTempTomada,
                ehTomada ? ctx.ValorTempBateria : AcaoTampa.ContinuarFuncionando,
                ctx.NivelCritico,
                cancellationToken).ConfigureAwait(false);
            if (erroPre is not null)
            {
                return ehTomada
                    ? ResultadoOperacaoEnergia.Falha($"Não foi possível ativar o modo autônomo antes de alterar o sistema: {erroPre}", ctx.AlgumSimulado)
                    : await TratarFalhaAtivacaoAsync(ctx, erroPre, false).ConfigureAwait(false);
            }

            if (ehTomada)
            {
                ctx.ValorTempTomada = AcaoTampa.ContinuarFuncionando;
                lock (_estado.Trava) { _estado.ErroCarregamentoPersistido = null; }
            }
            else
            {
                ctx.ValorTempBateria = AcaoTampa.ContinuarFuncionando;
            }
        }

        try
        {
            var res = await _controleEnergia.DefinirAcaoTampaAsync(alimentacao, AcaoTampa.ContinuarFuncionando, cancellationToken).ConfigureAwait(false);
            ctx.AlgumSimulado |= res.ModoSimulado;
            if (!res.Sucesso)
            {
                await AtualizarPendenciaTampaAposErroAsync(ctx, alimentacao, valorOriginal).ConfigureAwait(false);
                return await TratarFalhaAtivacaoAsync(ctx, $"{rotulo}: {res.MensagemPtBr}", res.AvisoIndisponibilidade).ConfigureAwait(false);
            }

            lock (_estado.Trava)
            {
                if (ehTomada)
                {
                    ctx.AplicadaOuPendenteTomada = true;
                    ctx.ValorTempTomada = AcaoTampa.ContinuarFuncionando;
                    _estado.AcaoTampaTomadaAtual = AcaoTampa.ContinuarFuncionando;
                    _estado.ValorTemporarioTampaTomada = AcaoTampa.ContinuarFuncionando;
                }
                else
                {
                    ctx.AplicadaOuPendenteBateria = true;
                    ctx.ValorTempBateria = AcaoTampa.ContinuarFuncionando;
                    _estado.AcaoTampaBateriaAtual = AcaoTampa.ContinuarFuncionando;
                    _estado.ValorTemporarioTampaBateria = AcaoTampa.ContinuarFuncionando;
                }
            }

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await AtualizarPendenciaTampaAposErroAsync(ctx, alimentacao, valorOriginal).ConfigureAwait(false);
            await TratarCancelamentoAtivacaoAsync(ctx).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await AtualizarPendenciaTampaAposErroAsync(ctx, alimentacao, valorOriginal).ConfigureAwait(false);
            return await TratarFalhaAtivacaoAsync(ctx, $"{rotulo} ({ex.GetType().Name}: {ex.Message})", false).ConfigureAwait(false);
        }
    }

    private async Task AtualizarPendenciaTampaAposErroAsync(ContextoAtivacaoModoAutonomo ctx, TipoAlimentacao alimentacao, AcaoTampa? valorOriginal)
    {
        if (alimentacao == TipoAlimentacao.Tomada)
        {
            ctx.AplicadaOuPendenteTomada = await _guarda.VerificarTampaAlteradaAposErroAsync(alimentacao, valorOriginal, ctx.AplicadaOuPendenteTomada).ConfigureAwait(false);
        }
        else
        {
            ctx.AplicadaOuPendenteBateria = await _guarda.VerificarTampaAlteradaAposErroAsync(alimentacao, valorOriginal, ctx.AplicadaOuPendenteBateria).ConfigureAwait(false);
        }
    }

    private async Task<ResultadoOperacaoEnergia?> AplicarApagarTelaAsync(ContextoAtivacaoModoAutonomo ctx, CancellationToken cancellationToken)
    {
        if (!ctx.JaEstavaAtivo && !ctx.Anterior.TelaEstavaApagada)
        {
            var erroPre = await _estado.TentarPersistirPreEscritaAsync(
                ctx.Anterior,
                new PendenciasRestauracaoDuraveis(ctx.AplicadaOuPendenteTomada, ctx.AplicadaOuPendenteBateria, true, ctx.AplicadaOuPendenteInibicao),
                ctx.ValorTempTomada, ctx.ValorTempBateria, ctx.NivelCritico, cancellationToken).ConfigureAwait(false);
            if (erroPre is not null)
            {
                return await TratarFalhaAtivacaoAsync(ctx, erroPre, false).ConfigureAwait(false);
            }
        }

        try
        {
            var res = await _controleTela.ApagarTelaSemBloquearAsync(cancellationToken).ConfigureAwait(false);
            ctx.AlgumSimulado |= res.ModoSimulado;
            if (!res.Sucesso)
            {
                ctx.AplicadaOuPendenteTela = await _guarda.VerificarTelaAlteradaAposErroAsync(ctx.Anterior.TelaEstavaApagada, ctx.AplicadaOuPendenteTela).ConfigureAwait(false);
                return await TratarFalhaAtivacaoAsync(ctx, $"tela: {res.MensagemPtBr}", res.AvisoIndisponibilidade).ConfigureAwait(false);
            }

            ctx.AplicadaOuPendenteTela |= !ctx.Anterior.TelaEstavaApagada;
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ctx.AplicadaOuPendenteTela = await _guarda.VerificarTelaAlteradaAposErroAsync(ctx.Anterior.TelaEstavaApagada, ctx.AplicadaOuPendenteTela).ConfigureAwait(false);
            await TratarCancelamentoAtivacaoAsync(ctx).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            ctx.AplicadaOuPendenteTela = await _guarda.VerificarTelaAlteradaAposErroAsync(ctx.Anterior.TelaEstavaApagada, ctx.AplicadaOuPendenteTela).ConfigureAwait(false);
            return await TratarFalhaAtivacaoAsync(ctx, $"tela ({ex.GetType().Name}: {ex.Message})", false).ConfigureAwait(false);
        }
    }

    private async Task<ResultadoOperacaoEnergia?> AplicarInibicaoSuspensaoAsync(ContextoAtivacaoModoAutonomo ctx, CancellationToken cancellationToken)
    {
        if (!ctx.JaEstavaAtivo)
        {
            var erroPre = await _estado.TentarPersistirPreEscritaAsync(
                ctx.Anterior,
                new PendenciasRestauracaoDuraveis(ctx.AplicadaOuPendenteTomada, ctx.AplicadaOuPendenteBateria, ctx.AplicadaOuPendenteTela, true),
                ctx.ValorTempTomada, ctx.ValorTempBateria, ctx.NivelCritico, cancellationToken).ConfigureAwait(false);
            if (erroPre is not null)
            {
                return await TratarFalhaAtivacaoAsync(ctx, erroPre, false).ConfigureAwait(false);
            }
        }

        try
        {
            var res = await _controleTela.DefinirInibicaoSuspensaoAsync(true, "Modo autônomo ativo", cancellationToken).ConfigureAwait(false);
            ctx.AlgumSimulado |= res.ModoSimulado;
            if (!res.Sucesso)
            {
                ctx.AplicadaOuPendenteInibicao = await _guarda.VerificarInibicaoAlteradaAposErroAsync(ctx.Anterior.SuspensaoEstavaInibida, ctx.AplicadaOuPendenteInibicao).ConfigureAwait(false);
                return await TratarFalhaAtivacaoAsync(ctx, $"inibição de suspensão: {res.MensagemPtBr}", res.AvisoIndisponibilidade).ConfigureAwait(false);
            }

            ctx.AplicadaOuPendenteInibicao = true;
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ctx.AplicadaOuPendenteInibicao = await _guarda.VerificarInibicaoAlteradaAposErroAsync(ctx.Anterior.SuspensaoEstavaInibida, ctx.AplicadaOuPendenteInibicao).ConfigureAwait(false);
            await TratarCancelamentoAtivacaoAsync(ctx).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            ctx.AplicadaOuPendenteInibicao = await _guarda.VerificarInibicaoAlteradaAposErroAsync(ctx.Anterior.SuspensaoEstavaInibida, ctx.AplicadaOuPendenteInibicao).ConfigureAwait(false);
            return await TratarFalhaAtivacaoAsync(ctx, $"inibição de suspensão ({ex.GetType().Name}: {ex.Message})", false).ConfigureAwait(false);
        }
    }

    private async Task<ResultadoOperacaoEnergia> FinalizarAtivacaoAsync(
        ContextoAtivacaoModoAutonomo ctx, TimeSpan? duracao, CancellationToken cancellationToken)
    {
        var iniciadoEmUtc = _relogio.AgoraUtc.ToUniversalTime();
        var expiraEmUtc = duracao.HasValue ? iniciadoEmUtc.Add(duracao.Value) : (DateTimeOffset?)null;
        var pendenciasFinais = new PendenciasRestauracaoDuraveis(
            ctx.Anterior.AcaoTampaTomada.HasValue, ctx.Anterior.AcaoTampaBateria.HasValue, !ctx.Anterior.TelaEstavaApagada, true);

        try
        {
            await _estado.SalvarEstadoDuravelDiretoAsync(
                new EstadoDuravelModoAutonomo
                {
                    ModoAutonomoAtivo = true,
                    AutonomoIniciadoEmUtc = iniciadoEmUtc,
                    AutonomoExpiraEmUtc = expiraEmUtc,
                    NivelCriticoBateriaPercentual = ctx.NivelCritico,
                    SnapshotOriginal = ctx.Anterior,
                    Pendencias = pendenciasFinais,
                    ValorTemporarioTampaTomada = AcaoTampa.ContinuarFuncionando,
                    ValorTemporarioTampaBateria = AcaoTampa.ContinuarFuncionando,
                    AtualizadoEmUtc = iniciadoEmUtc
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await TratarCancelamentoAtivacaoAsync(ctx).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            return await TratarFalhaAtivacaoAsync(ctx, $"persistência final do modo autônomo ({ex.GetType().Name}: {ex.Message})", false).ConfigureAwait(false);
        }

        lock (_estado.Trava)
        {
            if (!_estado.ModoAutonomoAtivo) _estado.EstadoAnteriorAutonomo = ctx.Anterior;
            _estado.ModoAutonomoAtivo = true;
            _estado.ModoTransporteAtivo = false;
            _estado.AutonomoIniciadoEmUtc = iniciadoEmUtc;
            _estado.AutonomoExpiraEmUtc = expiraEmUtc;
            _estado.UltimoNaTomada = ctx.EstadoEnergia.NaTomada;
            _estado.AlertaTampaFechadaBateriaEmitido = false;
            _estado.AlertaBateriaCriticaEmitido = false;
            _estado.AcaoTampaTomadaAtual = AcaoTampa.ContinuarFuncionando;
            _estado.AcaoTampaBateriaAtual = AcaoTampa.ContinuarFuncionando;
            _estado.ValorTemporarioTampaTomada = AcaoTampa.ContinuarFuncionando;
            _estado.ValorTemporarioTampaBateria = AcaoTampa.ContinuarFuncionando;
            _estado.RecuperacaoPosReinicioPendente = false;
            _estado.ErroCarregamentoPersistido = null;
            _estado.PendenciasRestauracao.TampaTomada = pendenciasFinais.TampaTomada;
            _estado.PendenciasRestauracao.TampaBateria = pendenciasFinais.TampaBateria;
            _estado.PendenciasRestauracao.ReacenderTela = pendenciasFinais.ReacenderTela;
            _estado.PendenciasRestauracao.InibicaoSuspensao = pendenciasFinais.InibicaoSuspensao;
        }

        var textoDuracao = duracao.HasValue ? $" por {AvaliadorAlertasBateriaModoAutonomo.FormatarDuracao(duracao.Value)}" : string.Empty;
        return ResultadoOperacaoEnergia.Ok(
            $"Modo autônomo ativado{textoDuracao}: tampa configurada para continuar funcionando, tela apagada sem bloquear sessão e suspensão inibida.",
            ctx.AlgumSimulado);
    }

    private Task<ResultadoOperacaoEnergia> TratarFalhaAtivacaoAsync(
        ContextoAtivacaoModoAutonomo ctx, string motivoAtivacao, bool avisoIndisponibilidade) =>
        _desativador.TratarFalhaAtivacaoAsync(ctx, motivoAtivacao, avisoIndisponibilidade);

    private Task TratarCancelamentoAtivacaoAsync(ContextoAtivacaoModoAutonomo ctx) =>
        _desativador.TratarCancelamentoAtivacaoAsync(ctx);
}
