using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;

namespace NotebookBot.Core.Historico;

/// <summary>Destino de um aviso: token do bot e a conversa privada do dono vinculado (chat = ID do dono).</summary>
public sealed record DestinoAvisoDono(string TokenBot, long ChatId);

/// <summary>Fonte do destino dos avisos. Sem dono vinculado devolve null e nenhum aviso sai do notebook.</summary>
public interface IDestinoAvisosDono
{
    Task<DestinoAvisoDono?> ObterAsync(CancellationToken cancellationToken = default);
}

/// <summary>Destino real: dono vinculado por ID no vínculo local (N2.1). Sem token ou sem dono, não há destino.</summary>
public sealed class DestinoAvisosDonoVinculado : IDestinoAvisosDono
{
    private readonly ICofreCredenciais _cofre;
    private readonly GerenciadorVinculoTelegram _vinculo;

    public DestinoAvisosDonoVinculado(ICofreCredenciais cofre, GerenciadorVinculoTelegram vinculo)
    {
        _cofre = cofre ?? throw new ArgumentNullException(nameof(cofre));
        _vinculo = vinculo ?? throw new ArgumentNullException(nameof(vinculo));
    }

    public async Task<DestinoAvisoDono?> ObterAsync(CancellationToken cancellationToken = default)
    {
        var token = await _cofre.ObterTokenAsync(cancellationToken).ConfigureAwait(false);
        var status = await _vinculo.ObterStatusAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token) || !status.PossuiProprietarioVinculado || !status.ProprietarioUserId.HasValue)
        {
            return null;
        }

        return new DestinoAvisoDono(token, status.ProprietarioUserId.Value);
    }
}

/// <summary>
/// Central única de avisos (N7.4, D4): aplica desativação pelo dono, cooldown por (tipo, chave), persiste o aviso
/// antes de enviar (outbox), reenvia no próximo ciclo se o Telegram falhar e registra cada aviso aceito no histórico.
/// Os avisos só vão ao dono vinculado, em conversa privada.
/// </summary>
public sealed class CentralAvisos : ICentralAvisos
{
    private readonly IRelogio _relogio;
    private readonly RepositorioEstadoAvisos _repositorio;
    private readonly IDestinoAvisosDono _destino;
    private readonly ITransporteTelegram _transporte;
    private readonly IRepositorioHistorico _historico;
    private readonly SemaphoreSlim _trava = new(1, 1);

    public CentralAvisos(
        IRelogio relogio,
        RepositorioEstadoAvisos repositorio,
        IDestinoAvisosDono destino,
        ITransporteTelegram transporte,
        IRepositorioHistorico historico)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        _destino = destino ?? throw new ArgumentNullException(nameof(destino));
        _transporte = transporte ?? throw new ArgumentNullException(nameof(transporte));
        _historico = historico ?? throw new ArgumentNullException(nameof(historico));
    }

    public bool EstaAtivo(TipoAviso tipo) => !_repositorio.Carregar().Desativados.Contains(tipo);

    /// <summary>
    /// Ativa ou desativa um tipo. Críticos (6, 9, 13) não podem ser desativados: devolve false e nada muda.
    /// </summary>
    public bool DefinirAtivo(TipoAviso tipo, bool ativo)
    {
        if (!ativo && !CatalogoAvisos.EhDesativavel(tipo))
        {
            return false;
        }

        _trava.Wait();
        try
        {
            _repositorio.Atualizar(e =>
            {
                var restantes = e.Desativados.Where(t => t != tipo).ToArray();
                return e with { Desativados = ativo ? restantes : restantes.Append(tipo).ToArray() };
            });
            return true;
        }
        finally
        {
            _trava.Release();
        }
    }

    public async Task<ResultadoEmissaoAviso> EmitirAsync(AvisoSolicitado aviso, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(aviso);
        if (string.IsNullOrWhiteSpace(aviso.MensagemPtBr))
        {
            throw new ArgumentException("A mensagem do aviso não pode ser vazia.", nameof(aviso));
        }

        await _trava.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var estado = _repositorio.Carregar();
            if (CatalogoAvisos.EhDesativavel(aviso.Tipo) && estado.Desativados.Contains(aviso.Tipo))
            {
                return new ResultadoEmissaoAviso(StatusEmissaoAviso.DesativadoPeloDono, "Tipo de aviso desativado pelo dono.");
            }

            var agora = _relogio.AgoraUtc.ToUniversalTime();
            var chaveCooldown = $"{(int)aviso.Tipo}|{aviso.Chave}";
            var ultima = estado.Emissoes.FirstOrDefault(e => e.Chave == chaveCooldown);
            var cooldown = CatalogoAvisos.Cooldown(aviso.Severidade);
            if (ultima is not null && agora - ultima.InstanteUtc < cooldown)
            {
                var liberaEm = ultima.InstanteUtc.Add(cooldown);
                return new ResultadoEmissaoAviso(
                    StatusEmissaoAviso.SuprimidoPorCooldown,
                    $"Aviso repetido dentro do intervalo de {CatalogoAvisos.DuracaoPtBr(cooldown)}; liberado após {CatalogoAvisos.HorarioLocalPtBr(liberaEm, TimeZoneInfo.Local)}.");
            }

            var item = new AvisoEnfileirado(
                Guid.NewGuid(), aviso.Tipo, aviso.Chave, aviso.MensagemPtBr, aviso.Severidade,
                aviso.OcorridoEmUtc.ToUniversalTime(), agora, 0, null);

            _repositorio.Atualizar(e => e with
            {
                Outbox = e.Outbox.Append(item).ToArray(),
                Emissoes = e.Emissoes
                    .Where(x => x.Chave != chaveCooldown)
                    .Append(new EmissaoAviso(chaveCooldown, agora))
                    .OrderByDescending(x => x.InstanteUtc)
                    .Take(500)
                    .ToArray()
            });

            var motivo = await TentarEnviarAsync(item, cancellationToken).ConfigureAwait(false);
            await RegistrarHistoricoAsync(aviso, cancellationToken).ConfigureAwait(false);

            if (motivo is null)
            {
                return new ResultadoEmissaoAviso(StatusEmissaoAviso.Enviado, null);
            }

            return new ResultadoEmissaoAviso(StatusEmissaoAviso.EnfileiradoParaReenvio, motivo);
        }
        finally
        {
            _trava.Release();
        }
    }

    /// <summary>
    /// Reenvia a outbox pendente na ordem de chegada. Só remove um aviso depois do envio confirmado pelo transporte.
    /// Sem dono vinculado nada é enviado e nada é descartado.
    /// </summary>
    public async Task<int> DrenarAsync(CancellationToken cancellationToken = default)
    {
        await _trava.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var enviados = 0;
            foreach (var item in _repositorio.Carregar().Outbox.OrderBy(i => i.EnfileiradoEmUtc))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var falha = await TentarEnviarAsync(item, cancellationToken).ConfigureAwait(false);
                if (falha is null)
                {
                    enviados++;
                }
            }

            return enviados;
        }
        finally
        {
            _trava.Release();
        }
    }

    public int TamanhoOutbox() => _repositorio.Carregar().Outbox.Length;

    /// <summary>
    /// Envia um item da outbox. Devolve null quando enviado e removido; devolve o motivo quando permaneceu pendente.
    /// </summary>
    private async Task<string?> TentarEnviarAsync(AvisoEnfileirado item, CancellationToken cancellationToken)
    {
        var destino = await _destino.ObterAsync(cancellationToken).ConfigureAwait(false);
        if (destino is null)
        {
            return "Sem dono vinculado: o aviso foi guardado e será enviado quando houver vínculo.";
        }

        try
        {
            await _transporte.EnviarMensagemAsync(destino.TokenBot, destino.ChatId, item.MensagemPtBr, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var erro = $"Falha no envio ({ex.GetType().Name}); novo envio no próximo ciclo.";
            _repositorio.Atualizar(e => e with
            {
                Outbox = e.Outbox.Select(i => i.Id == item.Id
                    ? i with { Tentativas = i.Tentativas + 1, UltimoErroPtBr = erro }
                    : i).ToArray()
            });
            return erro;
        }

        _repositorio.Atualizar(e => e with { Outbox = e.Outbox.Where(i => i.Id != item.Id).ToArray() });
        return null;
    }

    private async Task RegistrarHistoricoAsync(AvisoSolicitado aviso, CancellationToken cancellationToken)
    {
        try
        {
            await _historico.RegistrarEventoAsync(
                new EventoHistorico(
                    aviso.OcorridoEmUtc.ToUniversalTime(),
                    "aviso",
                    aviso.MensagemPtBr,
                    CatalogoAvisos.ChaveHistorico(aviso.Tipo, aviso.Chave)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // O histórico é secundário: falha de gravação não pode impedir o envio nem a outbox.
        }
    }
}
