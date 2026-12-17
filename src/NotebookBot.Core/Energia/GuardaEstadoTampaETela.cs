namespace NotebookBot.Core.Energia;

/// <summary>
/// Guardas de estado da tampa, tela, plano de energia e modo transporte.
/// </summary>
internal sealed class GuardaEstadoTampaETela
{
    private readonly IControleEnergia _controleEnergia;
    private readonly IControleTela _controleTela;
    private readonly EstadoInternoModosEnergia _estado;

    public GuardaEstadoTampaETela(
        IControleEnergia controleEnergia,
        IControleTela controleTela,
        EstadoInternoModosEnergia estado)
    {
        _controleEnergia = controleEnergia ?? throw new ArgumentNullException(nameof(controleEnergia));
        _controleTela = controleTela ?? throw new ArgumentNullException(nameof(controleTela));
        _estado = estado ?? throw new ArgumentNullException(nameof(estado));
    }

    public async Task<ResultadoOperacaoEnergia> DefinirAcaoTampaExplicitaInternoAsync(
        TipoAlimentacao alimentacao,
        AcaoTampa acao,
        CancellationToken cancellationToken)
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
        lock (_estado.Trava)
        {
            precisouPersistir = _estado.ModoAutonomoAtivo
                || _estado.PendenciasRestauracao.PossuiAlguma
                || _estado.RecuperacaoPosReinicioPendente
                || _estado.ErroCarregamentoPersistido is not null;

            _estado.EscolhaExplicitaTampaRegistrada = true;
            if (alimentacao == TipoAlimentacao.Tomada)
            {
                _estado.AcaoTampaTomadaAtual = acao;
                _estado.PendenciasRestauracao.TampaTomada = false;
                _estado.ValorTemporarioTampaTomada = null;
            }
            else
            {
                _estado.AcaoTampaBateriaAtual = acao;
                _estado.PendenciasRestauracao.TampaBateria = false;
                _estado.ValorTemporarioTampaBateria = null;
            }

            if (!_estado.ModoAutonomoAtivo && !_estado.PendenciasRestauracao.PossuiAlguma)
            {
                _estado.EstadoAnteriorAutonomo = null;
                _estado.RecuperacaoPosReinicioPendente = false;
                _estado.ErroCarregamentoPersistido = null;
            }
        }

        if (precisouPersistir)
        {
            await _estado.PersistirEstadoAtualMelhorEsforcoAsync(CancellationToken.None).ConfigureAwait(false);
        }

        return resultado;
    }

    public async Task<ResultadoOperacaoEnergia> AtivarModoTransporteInternoAsync(
        bool preferirHibernacao,
        CancellationToken cancellationToken)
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
        lock (_estado.Trava)
        {
            tinhaEstadoPersistido = _estado.ModoAutonomoAtivo
                || _estado.PendenciasRestauracao.PossuiAlguma
                || _estado.RecuperacaoPosReinicioPendente
                || _estado.ErroCarregamentoPersistido is not null;

            _estado.AcaoTampaTomadaAtual = acaoAlvo;
            _estado.PendenciasRestauracao.TampaTomada = false;
            _estado.ValorTemporarioTampaTomada = null;
        }

        var resBateria = await _controleEnergia.DefinirAcaoTampaAsync(TipoAlimentacao.Bateria, acaoAlvo, cancellationToken)
            .ConfigureAwait(false);
        if (!resBateria.Sucesso)
        {
            if (tinhaEstadoPersistido)
            {
                await _estado.PersistirEstadoAtualMelhorEsforcoAsync(CancellationToken.None).ConfigureAwait(false);
            }

            return ResultadoOperacaoEnergia.Falha(
                $"Não foi possível ativar o modo transporte (tampa na bateria): {resBateria.MensagemPtBr}",
                resBateria.ModoSimulado,
                resBateria.AvisoIndisponibilidade);
        }

        lock (_estado.Trava)
        {
            _estado.AcaoTampaBateriaAtual = acaoAlvo;
            _estado.PendenciasRestauracao.TampaBateria = false;
            _estado.ValorTemporarioTampaBateria = null;
        }

        var resInibicao = await _controleTela.DefinirInibicaoSuspensaoAsync(false, null, cancellationToken)
            .ConfigureAwait(false);
        if (!resInibicao.Sucesso)
        {
            if (tinhaEstadoPersistido)
            {
                await _estado.PersistirEstadoAtualMelhorEsforcoAsync(CancellationToken.None).ConfigureAwait(false);
            }

            return ResultadoOperacaoEnergia.Falha(
                $"Tampa configurada para {acaoAlvo}, porém não foi possível liberar a inibição de suspensão na sessão: {resInibicao.MensagemPtBr}",
                resInibicao.ModoSimulado,
                resInibicao.AvisoIndisponibilidade);
        }

        lock (_estado.Trava)
        {
            _estado.ModoAutonomoAtivo = false;
            _estado.AutonomoIniciadoEmUtc = null;
            _estado.AutonomoExpiraEmUtc = null;
            _estado.EstadoAnteriorAutonomo = null;
            _estado.PendenciasRestauracao.Limpar();
            _estado.ValorTemporarioTampaTomada = null;
            _estado.ValorTemporarioTampaBateria = null;
            _estado.RecuperacaoPosReinicioPendente = false;
            _estado.OrigemInterruptaEstavaAtiva = false;
            _estado.ErroCarregamentoPersistido = null;
            _estado.ModoTransporteAtivo = true;
            _estado.AlertaTampaFechadaBateriaEmitido = false;
            _estado.AlertaBateriaCriticaEmitido = false;
            _estado.EscolhaExplicitaTampaRegistrada = true;
            _estado.AcaoTampaTomadaAtual = acaoAlvo;
            _estado.AcaoTampaBateriaAtual = acaoAlvo;
        }

        if (tinhaEstadoPersistido)
        {
            var erroPersistencia = await _estado.PersistirEstadoAtualComErroAsync(CancellationToken.None).ConfigureAwait(false);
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

    public async Task<ResultadoOperacaoEnergia?> ValidarPoliticasRestauraveisAsync(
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

    public async Task<bool> VerificarTampaAlteradaAposErroAsync(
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

    public async Task<bool> VerificarTelaAlteradaAposErroAsync(bool telaEstavaApagada, bool pendenciaAnterior)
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

    public async Task<bool> VerificarInibicaoAlteradaAposErroAsync(bool suspensaoEstavaInibida, bool pendenciaAnterior)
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

    public static bool PlanoOuEsquemaDivergente(EstadoAnteriorModoAutonomo anterior, EstadoEnergiaSistema estadoAtual)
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

    public static string DescreverPlano(PlanoEnergiaBase? plano, string? esquemaId)
    {
        if (plano.HasValue && !string.IsNullOrWhiteSpace(esquemaId))
        {
            return $"{plano.Value} ({esquemaId})";
        }

        if (plano.HasValue)
        {
            return plano.Value.ToString();
        }

        return !string.IsNullOrWhiteSpace(esquemaId) ? esquemaId : "desconhecido";
    }
}
