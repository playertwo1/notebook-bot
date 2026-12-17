namespace NotebookBot.Core.Energia;

/// <summary>
/// Avalia alertas de bateria crítica, desconexão do carregador, tampa fechada na bateria
/// e expiração temporizada durante o modo autônomo.
/// </summary>
internal sealed class AvaliadorAlertasBateriaModoAutonomo
{
    private readonly IControleEnergia _controleEnergia;
    private readonly IRelogio _relogio;
    private readonly EstadoInternoModosEnergia _estado;
    private readonly RestauradorPendenteModoAutonomo _restaurador;
    private readonly CoordenadorTransicaoModoAutonomo _coordenador;

    public AvaliadorAlertasBateriaModoAutonomo(
        IControleEnergia controleEnergia,
        IRelogio relogio,
        EstadoInternoModosEnergia estado,
        RestauradorPendenteModoAutonomo restaurador,
        CoordenadorTransicaoModoAutonomo coordenador)
    {
        _controleEnergia = controleEnergia ?? throw new ArgumentNullException(nameof(controleEnergia));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _estado = estado ?? throw new ArgumentNullException(nameof(estado));
        _restaurador = restaurador ?? throw new ArgumentNullException(nameof(restaurador));
        _coordenador = coordenador ?? throw new ArgumentNullException(nameof(coordenador));
    }

    public async Task<IReadOnlyList<string>> AvaliarEventosInternoAsync(CancellationToken cancellationToken)
    {
        var alertas = new List<string>();
        DateTimeOffset? expiraEmUtc;
        bool ativo, recuperacaoPendenteDeSessaoInterrompida, alertaTampaJaEmitido, alertaBateriaJaEmitido;
        bool? ultimoNaTomada;
        int nivelCritico;

        lock (_estado.Trava)
        {
            ativo = _estado.ModoAutonomoAtivo;
            recuperacaoPendenteDeSessaoInterrompida = !ativo && _estado.RecuperacaoPosReinicioPendente && _estado.OrigemInterruptaEstavaAtiva;
            expiraEmUtc = _estado.AutonomoExpiraEmUtc;
            ultimoNaTomada = _estado.UltimoNaTomada;
            nivelCritico = _estado.NivelCriticoBateriaPercentual;
            alertaTampaJaEmitido = _estado.AlertaTampaFechadaBateriaEmitido;
            alertaBateriaJaEmitido = _estado.AlertaBateriaCriticaEmitido;
        }

        if (recuperacaoPendenteDeSessaoInterrompida)
        {
            var resRecuperacao = await _restaurador.RecuperarAposReinicioInternoAsync(cancellationToken).ConfigureAwait(false);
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
            var resSaida = await _coordenador.SairModoAutonomoInternoAsync(cancellationToken).ConfigureAwait(false);
            alertas.Add(resSaida.Sucesso
                ? "Modo autônomo expirado conforme duração configurada; configurações anteriores restauradas."
                : $"Modo autônomo expirado conforme duração configurada, com falha parcial na restauração: {resSaida.MensagemPtBr}");
            return alertas;
        }

        var estado = await _controleEnergia.ConsultarEstadoEnergiaAsync(cancellationToken).ConfigureAwait(false);
        lock (_estado.Trava)
        {
            _estado.UltimoNaTomada = estado.NaTomada;
        }

        if (ultimoNaTomada == true && !estado.NaTomada)
        {
            alertas.Add("Alerta: carregador desconectado durante o modo autônomo.");
        }

        AvaliarTampaFechadaNaBateria(estado, alertaTampaJaEmitido, alertas);
        await AvaliarBateriaCriticaAsync(estado, nivelCritico, alertaBateriaJaEmitido, alertas, cancellationToken).ConfigureAwait(false);
        return alertas;
    }

    private void AvaliarTampaFechadaNaBateria(EstadoEnergiaSistema estado, bool alertaTampaJaEmitido, List<string> alertas)
    {
        if (!estado.NaTomada && estado.EstadoTampa == EstadoTampa.Fechada && !alertaTampaJaEmitido)
        {
            lock (_estado.Trava)
            {
                _estado.AlertaTampaFechadaBateriaEmitido = true;
            }

            alertas.Add("Alerta: tampa fechada na bateria com modo autônomo ativo. Use /transporte se for transportar o notebook.");
        }
        else if (estado.EstadoTampa == EstadoTampa.Aberta || estado.NaTomada)
        {
            lock (_estado.Trava)
            {
                _estado.AlertaTampaFechadaBateriaEmitido = false;
            }
        }
    }

    private async Task AvaliarBateriaCriticaAsync(
        EstadoEnergiaSistema estado,
        int nivelCritico,
        bool alertaBateriaJaEmitido,
        List<string> alertas,
        CancellationToken cancellationToken)
    {
        if (!estado.NaTomada
            && estado.NivelBateriaPercentual.HasValue
            && estado.NivelBateriaPercentual.Value <= nivelCritico
            && !alertaBateriaJaEmitido)
        {
            lock (_estado.Trava)
            {
                _estado.AlertaBateriaCriticaEmitido = true;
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
            lock (_estado.Trava)
            {
                _estado.AlertaBateriaCriticaEmitido = false;
            }
        }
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

    public static string FormatarDuracao(TimeSpan duracao)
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
