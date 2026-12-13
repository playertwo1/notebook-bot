using System.Net;
using NotebookBot.Core.Painel;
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
/// Central única de avisos (N7.4, D4). Entrega "pelo menos uma vez": o aviso é gravado na outbox antes do envio e só
/// sai da fila depois do envio confirmado pelo transporte; uma falha após o envio, mas antes da remoção, pode gerar
/// um reenvio. Severidade e cooldown vêm sempre do catálogo. Cooldown deduplica só a mesma (tipo, chave): os
/// críticos usam chave por episódio, então um episódio novo nunca é suprimido. Erro permanente (400/403) tira o
/// item após 3 tentativas; erros transitórios seguem backoff exponencial por item. A outbox não segura o lock
/// durante o HTTP.
/// </summary>
public sealed class CentralAvisos : ICentralAvisos
{
    private readonly IRelogio _relogio;
    private readonly RepositorioEstadoAvisos _repositorio;
    private readonly IDestinoAvisosDono _destino;
    private readonly ITransporteTelegram _transporte;
    private readonly IRepositorioHistorico _historico;
    private readonly Action<string>? _registrarLog;
    private readonly ISinalPainel? _sinalPainel;
    private readonly SemaphoreSlim _trava = new(1, 1);
    private readonly HashSet<Guid> _emVoo = [];

    public CentralAvisos(
        IRelogio relogio,
        RepositorioEstadoAvisos repositorio,
        IDestinoAvisosDono destino,
        ITransporteTelegram transporte,
        IRepositorioHistorico historico,
        Action<string>? registrarLog = null,
        ISinalPainel? sinalPainel = null)
    {
        _sinalPainel = sinalPainel;
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        _destino = destino ?? throw new ArgumentNullException(nameof(destino));
        _transporte = transporte ?? throw new ArgumentNullException(nameof(transporte));
        _historico = historico ?? throw new ArgumentNullException(nameof(historico));
        _registrarLog = registrarLog;
    }

    private enum DesfechoEnvio { Enviado, Pendente, Descartado }

    private sealed record ResultadoTentativa(DesfechoEnvio Desfecho, string? MotivoPtBr);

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

        // Severidade sempre do catálogo: o chamador não altera a regra de críticos.
        var severidade = CatalogoAvisos.SeveridadePadrao(aviso.Tipo);
        AvisoEnfileirado item;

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
            var cooldown = CatalogoAvisos.Cooldown(severidade);
            if (ultima is not null && agora - ultima.InstanteUtc < cooldown)
            {
                var liberaEm = ultima.InstanteUtc.Add(cooldown);
                return new ResultadoEmissaoAviso(
                    StatusEmissaoAviso.SuprimidoPorCooldown,
                    $"Aviso repetido dentro do intervalo de {CatalogoAvisos.DuracaoPtBr(cooldown)}; liberado após {CatalogoAvisos.HorarioLocalPtBr(liberaEm, TimeZoneInfo.Local)}.");
            }

            item = new AvisoEnfileirado(
                Guid.NewGuid(), aviso.Tipo, aviso.Chave, aviso.MensagemPtBr, severidade,
                aviso.OcorridoEmUtc.ToUniversalTime(), agora, 0, null, null);

            _repositorio.Atualizar(e => e with
            {
                Outbox = LimitarOutbox(e.Outbox.Append(item).ToArray()),
                Emissoes = e.Emissoes
                    .Where(x => x.Chave != chaveCooldown)
                    .Append(new EmissaoAviso(chaveCooldown, agora))
                    .OrderByDescending(x => x.InstanteUtc)
                    .Take(500)
                    .ToArray()
            });
            _emVoo.Add(item.Id);
        }
        finally
        {
            _trava.Release();
        }

        var resultado = await TentarEnviarAsync(item, item.MensagemPtBr, cancellationToken).ConfigureAwait(false);
        await RegistrarHistoricoAsync(aviso, cancellationToken).ConfigureAwait(false);
        if (severidade != SeveridadeAviso.Informativo)
        {
            _sinalPainel?.Sinalizar($"Aviso {CatalogoAvisos.NomePtBr(aviso.Tipo)}.");
        }

        return resultado.Desfecho switch
        {
            DesfechoEnvio.Enviado => new ResultadoEmissaoAviso(StatusEmissaoAviso.Enviado, null),
            DesfechoEnvio.Descartado => new ResultadoEmissaoAviso(StatusEmissaoAviso.Descartado, resultado.MotivoPtBr),
            _ => new ResultadoEmissaoAviso(StatusEmissaoAviso.EnfileiradoParaReenvio, resultado.MotivoPtBr)
        };
    }

    /// <summary>
    /// Reenvia os itens da outbox que estão vencidos pelo backoff, na ordem de chegada. Antes, descarta os não críticos
    /// com mais de 24 h. Críticos vencidos saem com prefixo "[atrasado HH:mm]". Sem dono vinculado nada é enviado nem descartado.
    /// </summary>
    public async Task<int> DrenarAsync(CancellationToken cancellationToken = default)
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        List<AvisoEnfileirado> lote;

        await _trava.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DescartarNaoCriticosExpirados(agora);
            lote = _repositorio.Carregar().Outbox
                .Where(i => !_emVoo.Contains(i.Id) && (i.ProximaTentativaEmUtc is null || i.ProximaTentativaEmUtc <= agora))
                .OrderBy(i => i.EnfileiradoEmUtc)
                .ToList();
            foreach (var item in lote)
            {
                _emVoo.Add(item.Id);
            }
        }
        finally
        {
            _trava.Release();
        }

        var enviados = 0;
        try
        {
            foreach (var item in lote)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var atrasado = agora - item.OcorridoEmUtc > CatalogoAvisos.IdadeMaximaOutbox;
                var texto = atrasado
                    ? $"[atrasado {CatalogoAvisos.HorarioLocalPtBr(item.OcorridoEmUtc, TimeZoneInfo.Local)[^5..]}] {item.MensagemPtBr}"
                    : item.MensagemPtBr;
                var resultado = await TentarEnviarAsync(item, texto, cancellationToken).ConfigureAwait(false);
                if (resultado.Desfecho == DesfechoEnvio.Enviado)
                {
                    enviados++;
                }
            }
        }
        finally
        {
            await _trava.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                foreach (var item in lote)
                {
                    _emVoo.Remove(item.Id);
                }
            }
            finally
            {
                _trava.Release();
            }
        }

        return enviados;
    }

    public int TamanhoOutbox() => _repositorio.Carregar().Outbox.Length;

    /// <summary>
    /// Envia um item (sem segurar o lock durante o HTTP). Remove da outbox só após o envio confirmado; em erro
    /// permanente conta tentativas e descarta após o limite; em erro transitório agenda o próximo envio com backoff.
    /// </summary>
    private async Task<ResultadoTentativa> TentarEnviarAsync(AvisoEnfileirado item, string texto, CancellationToken cancellationToken)
    {
        try
        {
            var destino = await _destino.ObterAsync(cancellationToken).ConfigureAwait(false);
            if (destino is null)
            {
                return new ResultadoTentativa(DesfechoEnvio.Pendente, "Sem dono vinculado: o aviso foi guardado e será enviado quando houver vínculo.");
            }

            try
            {
                await _transporte.EnviarMensagemAsync(destino.TokenBot, destino.ChatId, Truncar(texto), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return await RegistrarFalhaAsync(item, ex).ConfigureAwait(false);
            }

            await _trava.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                _repositorio.Atualizar(e => e with { Outbox = e.Outbox.Where(i => i.Id != item.Id).ToArray() });
            }
            finally
            {
                _trava.Release();
            }

            return new ResultadoTentativa(DesfechoEnvio.Enviado, null);
        }
        finally
        {
            await _trava.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                _emVoo.Remove(item.Id);
            }
            finally
            {
                _trava.Release();
            }
        }
    }

    private async Task<ResultadoTentativa> RegistrarFalhaAsync(AvisoEnfileirado item, Exception ex)
    {
        var permanente = ErroPermanenteTelegram(ex, out var status);
        var agora = _relogio.AgoraUtc.ToUniversalTime();

        await _trava.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var tentativas = (_repositorio.Carregar().Outbox.FirstOrDefault(i => i.Id == item.Id)?.Tentativas ?? item.Tentativas) + 1;
            if (permanente && tentativas >= CatalogoAvisos.TentativasErroPermanente)
            {
                _repositorio.Atualizar(e => e with { Outbox = e.Outbox.Where(i => i.Id != item.Id).ToArray() });
                _registrarLog?.Invoke($"Aviso do tipo {(int)item.Tipo} descartado após {tentativas} tentativas por erro permanente do Telegram (HTTP {status}).");
                return new ResultadoTentativa(DesfechoEnvio.Descartado, "Erro permanente do Telegram; aviso descartado.");
            }

            var espera = CatalogoAvisos.Backoff(tentativas);
            var erro = $"Falha no envio ({ex.GetType().Name}); novo envio em {CatalogoAvisos.DuracaoPtBr(espera)}.";
            _repositorio.Atualizar(e => e with
            {
                Outbox = e.Outbox.Select(i => i.Id == item.Id
                    ? i with { Tentativas = tentativas, UltimoErroPtBr = erro, ProximaTentativaEmUtc = agora.Add(espera) }
                    : i).ToArray()
            });
            return new ResultadoTentativa(DesfechoEnvio.Pendente, erro);
        }
        finally
        {
            _trava.Release();
        }
    }

    /// <summary>Erro permanente: 400 (requisição recusada) ou 403 (bot bloqueado / sem permissão). Só o código HTTP é registrado.</summary>
    private static bool ErroPermanenteTelegram(Exception ex, out int status)
    {
        if (ex is HttpRequestException { StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.Forbidden } http)
        {
            status = (int)http.StatusCode!;
            return true;
        }

        status = 0;
        return false;
    }

    /// <summary>Descarta não críticos com mais de 24 h. Deve ser chamado com o lock de <see cref="_trava"/> tomado.</summary>
    private void DescartarNaoCriticosExpirados(DateTimeOffset agora)
    {
        var expirados = _repositorio.Carregar().Outbox
            .Where(i => i.Severidade != SeveridadeAviso.Critico && agora - i.OcorridoEmUtc > CatalogoAvisos.IdadeMaximaOutbox)
            .Select(i => i.Id)
            .ToHashSet();
        if (expirados.Count == 0)
        {
            return;
        }

        _repositorio.Atualizar(e => e with { Outbox = e.Outbox.Where(i => !expirados.Contains(i.Id)).ToArray() });
        _registrarLog?.Invoke($"{expirados.Count} aviso(s) não crítico(s) com mais de 24 h descartado(s) da outbox.");
    }

    /// <summary>Limite de 200 itens: descarta primeiro os não críticos mais antigos; críticos só se não houver mais nenhum.</summary>
    private AvisoEnfileirado[] LimitarOutbox(AvisoEnfileirado[] itens)
    {
        if (itens.Length <= CatalogoAvisos.LimiteOutbox)
        {
            return itens;
        }

        var excedente = itens.Length - CatalogoAvisos.LimiteOutbox;
        var descartar = itens
            .Where(i => i.Severidade != SeveridadeAviso.Critico)
            .OrderBy(i => i.EnfileiradoEmUtc)
            .Take(excedente)
            .Select(i => i.Id)
            .ToHashSet();
        var restantes = itens.Where(i => !descartar.Contains(i.Id)).ToArray();

        var ainda = restantes.Length - CatalogoAvisos.LimiteOutbox;
        if (ainda > 0)
        {
            var criticosDescartados = restantes.OrderBy(i => i.EnfileiradoEmUtc).Take(ainda).Select(i => i.Id).ToHashSet();
            restantes = restantes.Where(i => !criticosDescartados.Contains(i.Id)).ToArray();
        }

        _registrarLog?.Invoke($"Outbox de avisos acima de {CatalogoAvisos.LimiteOutbox} itens: {itens.Length - restantes.Length} descartado(s), não críticos primeiro.");
        return restantes;
    }

    private static string Truncar(string texto)
        => texto.Length <= CatalogoAvisos.LimiteCaracteresMensagem
            ? texto
            : texto[..(CatalogoAvisos.LimiteCaracteresMensagem - 1)] + "…";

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
