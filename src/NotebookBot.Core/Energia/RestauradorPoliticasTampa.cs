namespace NotebookBot.Core.Energia;

/// <summary>
/// Restaura políticas de tampa (tomada e bateria) somente quando a configuração atual
/// ainda pertence ao aplicativo e o plano/esquema de energia não foi alterado externamente.
/// </summary>
internal sealed class RestauradorPoliticasTampa
{
    private readonly IControleEnergia _controleEnergia;
    private readonly EstadoInternoModosEnergia _estado;

    public RestauradorPoliticasTampa(IControleEnergia controleEnergia, EstadoInternoModosEnergia estado)
    {
        _controleEnergia = controleEnergia;
        _estado = estado;
    }

    public async Task<bool> RestaurarTampasAsync(
        EstadoAnteriorModoAutonomo anterior,
        bool restaurarTomada,
        bool restaurarBateria,
        List<string> falhas,
        List<string> restaurados,
        List<string> observacoesPreservadas,
        Action<bool> registrarSimulado,
        Action<bool> registrarIndisponivel,
        CancellationToken cancellationToken)
    {
        EstadoEnergiaSistema estadoEnergiaAtual;
        try
        {
            estadoEnergiaAtual = await _controleEnergia.ConsultarEstadoEnergiaAsync(cancellationToken).ConfigureAwait(false);
            registrarSimulado(estadoEnergiaAtual.ModoSimulado);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return true;
        }
        catch (Exception ex)
        {
            registrarIndisponivel(true);
            falhas.Add($"consulta de estado de energia para restauração ({ex.GetType().Name}: {ex.Message})");
            return false;
        }

        if (GuardaEstadoTampaETela.PlanoOuEsquemaDivergente(anterior, estadoEnergiaAtual))
        {
            registrarIndisponivel(true);
            falhas.Add(
                $"plano/esquema de energia alterado (original '{GuardaEstadoTampaETela.DescreverPlano(anterior.PlanoEnergiaOriginal, anterior.EsquemaEnergiaOriginalId)}', atual '{GuardaEstadoTampaETela.DescreverPlano(estadoEnergiaAtual.PlanoEnergiaAtivo, estadoEnergiaAtual.EsquemaEnergiaAtivoId)}'); políticas da tampa não foram sobrescritas no plano diferente");
            return false;
        }

        if (restaurarTomada && anterior.AcaoTampaTomada.HasValue)
        {
            var cancelado = await RestaurarTampaSePertencerAoAppAsync(
                TipoAlimentacao.Tomada, anterior.AcaoTampaTomada.Value, estadoEnergiaAtual.AcaoTampaTomada,
                estadoEnergiaAtual.MotivoTampaTomadaIndisponivel, estadoEnergiaAtual.HibernacaoDisponivel,
                falhas, restaurados, observacoesPreservadas, registrarSimulado, registrarIndisponivel, cancellationToken).ConfigureAwait(false);
            if (cancelado) return true;
        }

        if (restaurarBateria && anterior.AcaoTampaBateria.HasValue)
        {
            var cancelado = await RestaurarTampaSePertencerAoAppAsync(
                TipoAlimentacao.Bateria, anterior.AcaoTampaBateria.Value, estadoEnergiaAtual.AcaoTampaBateria,
                estadoEnergiaAtual.MotivoTampaBateriaIndisponivel, estadoEnergiaAtual.HibernacaoDisponivel,
                falhas, restaurados, observacoesPreservadas, registrarSimulado, registrarIndisponivel, cancellationToken).ConfigureAwait(false);
            if (cancelado) return true;
        }

        return false;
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
        lock (_estado.Trava)
        {
            valorEsperadoApp = (alimentacao == TipoAlimentacao.Tomada
                ? _estado.ValorTemporarioTampaTomada
                : _estado.ValorTemporarioTampaBateria) ?? AcaoTampa.ContinuarFuncionando;
        }

        if (valorAtualSistema == valorOriginal)
        {
            _estado.LimparPendenciaTampa(alimentacao, valorOriginal);
            return false;
        }

        if (!valorAtualSistema.HasValue)
        {
            var alteracaoExternaConhecida = !string.IsNullOrWhiteSpace(motivoIndisponivelSistema)
                && (motivoIndisponivelSistema.Contains("desligar", StringComparison.OrdinalIgnoreCase)
                    || motivoIndisponivelSistema.Contains("desconhecido", StringComparison.OrdinalIgnoreCase));

            if (alteracaoExternaConhecida)
            {
                _estado.LimparPendenciaTampa(alimentacao, atualConhecido: null);
                observacoesPreservadas.Add($"{rotulo} alterada externamente; mudança preservada");
                return false;
            }

            registrarIndisponivel(true);
            falhas.Add($"{rotulo} (política atual ilegível para confirmar pertencimento ao app)");
            return false;
        }

        if (valorAtualSistema.Value != valorEsperadoApp)
        {
            _estado.LimparPendenciaTampa(alimentacao, valorAtualSistema.Value);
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
            var res = await _controleEnergia.DefinirAcaoTampaAsync(alimentacao, valorOriginal, cancellationToken).ConfigureAwait(false);
            registrarSimulado(res.ModoSimulado);
            if (res.Sucesso)
            {
                _estado.LimparPendenciaTampa(alimentacao, valorOriginal);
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
}
