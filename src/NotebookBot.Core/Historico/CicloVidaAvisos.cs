using NotebookBot.Core.Energia;

namespace NotebookBot.Core.Historico;

/// <summary>
/// Avisos de ciclo de vida (D4 itens 1–6 e 20). O serviço grava um heartbeat a cada 60 s e um marcador de
/// encerramento limpo ao parar. No início, sem marcador limpo depois do último heartbeat, o desligamento
/// inesperado ou travamento é INFERIDO no retorno. Não há observador externo: as mensagens dizem isso.
/// </summary>
public sealed class CicloVidaAvisos
{
    private readonly IRelogio _relogio;
    private readonly RepositorioEstadoAvisos _repositorio;
    private readonly ICentralAvisos _central;
    private readonly Func<TimeZoneInfo> _fusoHorario;

    public CicloVidaAvisos(
        IRelogio relogio,
        RepositorioEstadoAvisos repositorio,
        ICentralAvisos central,
        Func<TimeZoneInfo>? fusoHorario = null)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        _central = central ?? throw new ArgumentNullException(nameof(central));
        _fusoHorario = fusoHorario ?? (() => TimeZoneInfo.Local);
    }

    /// <summary>
    /// Início do serviço: infere desligamento inesperado (6) e, se o intervalo sem sinal foi longo, offline (20);
    /// depois avisa que o serviço está ligado (1). O estado é gravado antes dos envios para não repetir avisos.
    /// </summary>
    public async Task<IReadOnlyList<TipoAviso>> IniciarAsync(CancellationToken cancellationToken = default)
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        var estadoAnterior = _repositorio.Carregar();
        var emitidos = new List<TipoAviso>();

        _repositorio.Atualizar(e => e with
        {
            InicioSessaoUtc = agora,
            UltimoHeartbeatUtc = agora,
            EncerramentoLimpoUtc = null,
            InicioSuspensaoUtc = null
        });

        if (estadoAnterior.UltimoHeartbeatUtc is { } ultimoSinal)
        {
            var encerradoLimpo = estadoAnterior.EncerramentoLimpoUtc is { } encerramento && encerramento >= ultimoSinal;
            if (!encerradoLimpo)
            {
                var texto6 =
                    $"Desligamento inesperado ou travamento inferido no retorno: o último sinal de funcionamento foi em " +
                    $"{Horario(ultimoSinal)} e o encerramento não foi registrado. Não há observador externo: esta conclusão " +
                    "é inferida agora e não foi observada no momento da falha.";
                await EmitirAsync(TipoAviso.DesligamentoInesperadoOuTravamento, $"inesperado:{ultimoSinal:O}", texto6, SeveridadeAviso.Critico, agora, cancellationToken, emitidos).ConfigureAwait(false);

                var semSinal = agora - ultimoSinal;
                if (semSinal >= CatalogoAvisos.LimiteOffline)
                {
                    var texto20 =
                        $"Notebook offline inesperadamente por {CatalogoAvisos.DuracaoPtBr(semSinal)} (de {Horario(ultimoSinal)} " +
                        $"até {Horario(agora)}). Não há observador externo: a indisponibilidade é inferida no retorno, não observada.";
                    await EmitirAsync(TipoAviso.OfflineInesperado, $"offline:{ultimoSinal:O}", texto20, SeveridadeAviso.Atencao, agora, cancellationToken, emitidos).ConfigureAwait(false);
                }
            }
        }

        var texto1 = $"Notebook Bot iniciado em {Horario(agora)}. O tempo com o serviço ativo começa agora.";
        await EmitirAsync(TipoAviso.Ligado, $"ligado:{agora:O}", texto1, SeveridadeAviso.Informativo, agora, cancellationToken, emitidos).ConfigureAwait(false);
        return emitidos;
    }

    public void RegistrarHeartbeat()
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        _repositorio.Atualizar(e => e with { UltimoHeartbeatUtc = agora });
    }

    /// <summary>Encerramento limpo do serviço: marcador gravado só ao parar normalmente.</summary>
    public void MarcarEncerramentoLimpo()
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        _repositorio.Atualizar(e => e with { EncerramentoLimpoUtc = agora, UltimoHeartbeatUtc = agora });
    }

    /// <summary>Suspensão ou hibernação iniciada (D4 item 4). Recebe o evento de energia do serviço (abstraído).</summary>
    public async Task NotificarSuspensaoAsync(bool hibernacao, CancellationToken cancellationToken = default)
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        _repositorio.Atualizar(e => e with { InicioSuspensaoUtc = agora, UltimoHeartbeatUtc = agora });
        var tipoTexto = hibernacao ? "Hibernação" : "Suspensão";
        var texto = $"{tipoTexto} iniciada em {Horario(agora)}. Tempo com o serviço ativo: {TempoLigado(agora)}.";
        await EmitirAsync(TipoAviso.SuspensaoOuHibernacao, $"suspensao:{agora:O}", texto, SeveridadeAviso.Informativo, agora, cancellationToken, null).ConfigureAwait(false);
    }

    /// <summary>Retorno da suspensão ou hibernação (D4 item 5), com a duração quando o início foi registrado.</summary>
    public async Task NotificarRetornoAsync(CancellationToken cancellationToken = default)
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        var inicio = _repositorio.Carregar().InicioSuspensaoUtc;
        _repositorio.Atualizar(e => e with { InicioSuspensaoUtc = null, UltimoHeartbeatUtc = agora });
        var duracao = inicio is { } i ? CatalogoAvisos.DuracaoPtBr(agora - i) : "duração não registrada";
        var texto = $"Notebook retomou de suspensão ou hibernação em {Horario(agora)} (ausente por {duracao}).";
        await EmitirAsync(TipoAviso.Retorno, $"retorno:{agora:O}", texto, SeveridadeAviso.Informativo, agora, cancellationToken, null).ConfigureAwait(false);
    }

    /// <summary>Desligamento (2) ou reinício (3) agendado pela contagem regressiva, com o tempo ligado (D4).</summary>
    public async Task NotificarContagemIniciadaAsync(ContagemEnergiaPendente contagem, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contagem);
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        var tempo = TempoLigado(agora);
        var execucao = Horario(contagem.ExecutaEmUtc);
        var (tipo, texto) = contagem.Acao == TipoAcaoEnergiaCritica.Reiniciar
            ? (TipoAviso.Reiniciando, $"Reinício agendado para {execucao}. Tempo com o serviço ativo: {tempo}.")
            : (TipoAviso.Desligando, $"Desligamento agendado para {execucao}. Tempo com o serviço ativo: {tempo}.");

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
