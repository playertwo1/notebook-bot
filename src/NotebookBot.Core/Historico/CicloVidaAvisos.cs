using NotebookBot.Core.Energia;

namespace NotebookBot.Core.Historico;

/// <summary>
/// Avisos de ciclo de vida (D4 itens 1–6 e 20). O serviço grava um heartbeat a cada 60 s (arquivo próprio) e um marcador
/// de encerramento limpo ao parar ou antes de um desligamento/reinício que ele mesmo pediu. No início, sem marcador
/// limpo depois do último heartbeat, o desligamento inesperado ou travamento é INFERIDO no retorno. Não há observador
/// externo: as mensagens dizem isso. Chaves dos avisos 1, 6 e 20 são estáveis por tipo, para o cooldown conter um loop de falha.
/// </summary>
public sealed class CicloVidaAvisos
{
    private readonly IRelogio _relogio;
    private readonly RepositorioEstadoAvisos _repositorio;
    private readonly RepositorioHeartbeatAvisos _heartbeat;
    private readonly ICentralAvisos _central;
    private readonly Func<TimeZoneInfo> _fusoHorario;

    public CicloVidaAvisos(
        IRelogio relogio,
        RepositorioEstadoAvisos repositorio,
        RepositorioHeartbeatAvisos heartbeat,
        ICentralAvisos central,
        Func<TimeZoneInfo>? fusoHorario = null)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        _heartbeat = heartbeat ?? throw new ArgumentNullException(nameof(heartbeat));
        _central = central ?? throw new ArgumentNullException(nameof(central));
        _fusoHorario = fusoHorario ?? (() => TimeZoneInfo.Local);
    }

    /// <summary>
    /// Início do serviço: avisa reinício por quarentena (23), infere desligamento inesperado (6) e, se o intervalo sem sinal
    /// foi longo, offline (20). O novo estado só é gravado depois de emitir (ou enfileirar) esses avisos; depois avisa que o serviço está ligado (1).
    /// </summary>
    public async Task<IReadOnlyList<TipoAviso>> IniciarAsync(CancellationToken cancellationToken = default)
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        var estadoAnterior = _repositorio.Carregar();
        var heartbeatAnterior = _heartbeat.Carregar();
        var emitidos = new List<TipoAviso>();

        if (estadoAnterior.ReinicioPorQuarentenaPendente)
        {
            const string texto23 = "Estado de avisos reiniciado: outbox, cooldowns e tipos desativados foram perdidos.";
            await EmitirAsync(TipoAviso.ConfirmacaoAberturaApp, "estado-reiniciado", texto23, SeveridadeAviso.Atencao, agora, cancellationToken, emitidos).ConfigureAwait(false);
            _repositorio.Atualizar(e => e with { ReinicioPorQuarentenaPendente = false });
        }

        if (heartbeatAnterior.UltimoSinalUtc is { } ultimoSinal)
        {
            var encerradoLimpo = heartbeatAnterior.EncerramentoLimpoUtc is { } encerramento && encerramento >= ultimoSinal;
            if (!encerradoLimpo)
            {
                var texto6 =
                    $"Desligamento inesperado ou travamento inferido no retorno: o último sinal de funcionamento foi em " +
                    $"{Horario(ultimoSinal)} e o encerramento não foi registrado. Não há observador externo: esta conclusão " +
                    "é inferida agora e não foi observada no momento da falha.";
                await EmitirAsync(TipoAviso.DesligamentoInesperadoOuTravamento, "inesperado", texto6, SeveridadeAviso.Critico, agora, cancellationToken, emitidos).ConfigureAwait(false);

                var semSinal = agora - ultimoSinal;
                if (semSinal >= CatalogoAvisos.LimiteOffline)
                {
                    var texto20 =
                        $"Notebook offline inesperadamente por {CatalogoAvisos.DuracaoPtBr(semSinal)} (de {Horario(ultimoSinal)} " +
                        $"até {Horario(agora)}). Não há observador externo: a indisponibilidade é inferida no retorno, não observada.";
                    await EmitirAsync(TipoAviso.OfflineInesperado, "offline", texto20, SeveridadeAviso.Atencao, agora, cancellationToken, emitidos).ConfigureAwait(false);
                }
            }
        }

        // Só depois de emitir (ou enfileirar) 6 e 20 o novo ciclo passa a valer, para um crash não apagar o sinal anterior.
        _heartbeat.Gravar(new HeartbeatAvisos(agora, null));
        _repositorio.Atualizar(e => e with { InicioSessaoUtc = agora, InicioSuspensaoUtc = null, PrimeiroInicioUtc = e.PrimeiroInicioUtc ?? agora });

        var texto1 = $"Notebook Bot iniciado em {Horario(agora)}. O tempo com o serviço ativo começa agora.";
        await EmitirAsync(TipoAviso.Ligado, "ligado", texto1, SeveridadeAviso.Informativo, agora, cancellationToken, emitidos).ConfigureAwait(false);
        return emitidos;
    }

    public void RegistrarHeartbeat()
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        var atual = _heartbeat.Carregar();
        _heartbeat.Gravar(atual with { UltimoSinalUtc = agora });
    }

    /// <summary>
    /// Encerramento limpo: marcador gravado ao parar normalmente e imediatamente antes de o próprio bot executar
    /// um desligamento ou reinício pedido (D4 item 6, sem falso positivo).
    /// </summary>
    public void MarcarEncerramentoLimpo()
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        _heartbeat.Gravar(new HeartbeatAvisos(agora, agora));
    }

    /// <summary>Suspensão ou hibernação (D4 item 4). O Windows não distingue as duas no evento de energia: o texto diz "suspenso ou hibernado".</summary>
    public async Task NotificarSuspensaoAsync(CancellationToken cancellationToken = default)
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        _repositorio.Atualizar(e => e with { InicioSuspensaoUtc = agora });
        var atual = _heartbeat.Carregar();
        _heartbeat.Gravar(atual with { UltimoSinalUtc = agora });

        var texto = $"Notebook suspenso ou hibernado em {Horario(agora)}. Tempo com o serviço ativo: {TempoLigado(agora)}.";
        await EmitirAsync(TipoAviso.SuspensaoOuHibernacao, $"suspensao:{agora:O}", texto, SeveridadeAviso.Informativo, agora, cancellationToken, null).ConfigureAwait(false);
    }

    /// <summary>Retorno da suspensão ou hibernação (D4 item 5), com o tempo suspenso quando o início foi registrado.</summary>
    public async Task NotificarRetornoAsync(CancellationToken cancellationToken = default)
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        var inicio = _repositorio.Carregar().InicioSuspensaoUtc;
        _repositorio.Atualizar(e => e with { InicioSuspensaoUtc = null });
        var atual = _heartbeat.Carregar();
        _heartbeat.Gravar(atual with { UltimoSinalUtc = agora });

        var tempoSuspenso = inicio is { } i ? CatalogoAvisos.DuracaoPtBr(agora - i) : "não registrado (início perdido no reinício do serviço)";
        var texto = $"Notebook retomou de suspensão ou hibernação em {Horario(agora)}. Tempo suspenso: {tempoSuspenso}.";
        await EmitirAsync(TipoAviso.Retorno, $"retorno:{agora:O}", texto, SeveridadeAviso.Informativo, agora, cancellationToken, null).ConfigureAwait(false);
    }

    /// <summary>
    /// Desligamento (2) ou reinício (3), emitido só quando a ação vai executar (contagem concluída sem cancelamento).
    /// A contagem recusada ou cancelada não chega aqui.
    /// </summary>
    public async Task NotificarContagemExecutadaAsync(ContagemEnergiaPendente contagem, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contagem);
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        var tempo = TempoLigado(agora);
        var (tipo, texto) = contagem.Acao == TipoAcaoEnergiaCritica.Reiniciar
            ? (TipoAviso.Reiniciando, $"O notebook será reiniciado agora (contagem concluída sem cancelamento). Tempo com o serviço ativo: {tempo}.")
            : (TipoAviso.Desligando, $"O notebook será desligado agora (contagem concluída sem cancelamento). Tempo com o serviço ativo: {tempo}.");

        await EmitirAsync(tipo, $"contagem:{contagem.Id:N}", texto, SeveridadeAviso.Informativo, agora, cancellationToken, null).ConfigureAwait(false);
    }

    private async Task EmitirAsync(
        TipoAviso tipo,
        string chave,
        string texto,
        SeveridadeAviso severidade,
        DateTimeOffset agora,
        CancellationToken cancellationToken,
        List<TipoAviso>? emitidos)
    {
        var resultado = await _central.EmitirAsync(
            new AvisoSolicitado(tipo, chave, texto, severidade, agora),
            cancellationToken).ConfigureAwait(false);

        if (resultado.Status is StatusEmissaoAviso.Enviado or StatusEmissaoAviso.EnfileiradoParaReenvio)
        {
            emitidos?.Add(tipo);
        }
    }

    private string Horario(DateTimeOffset instante) => CatalogoAvisos.HorarioLocalPtBr(instante, _fusoHorario());

    private string TempoLigado(DateTimeOffset agora)
    {
        var inicio = _repositorio.Carregar().InicioSessaoUtc;
        return inicio is { } i ? CatalogoAvisos.DuracaoPtBr(agora - i) : "indisponível";
    }
}
