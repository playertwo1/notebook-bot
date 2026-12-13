using System.Security.Cryptography;
using System.Text;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Gerencia o vínculo local seguro (desafio 128 bits de uso único com validade de 5 min,
/// confirmação local explícita em WPF, troca de proprietário somente local e rotação de token; N2.1, N2.3, D10, D21).
/// </summary>
public sealed class GerenciadorVinculoTelegram
{
    public static readonly TimeSpan ValidadeDesafio = TimeSpan.FromMinutes(5);
    private const string AlfabetoBase32 = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    private readonly IRelogio _relogio;
    private readonly ICofreCredenciais _cofre;
    private readonly RepositorioConfiguracaoSegura _repositorio;
    private readonly ITransporteTelegram _transporte;
    private readonly object _trava = new();

    private DesafioInterno? _desafioAtivo;
    private SolicitacaoVinculoPendente? _solicitacaoPendente;
    private ConfiguracaoSegurancaPersistida _configuracao;

    public GerenciadorVinculoTelegram(
        IRelogio relogio,
        ICofreCredenciais cofre,
        RepositorioConfiguracaoSegura repositorio,
        ITransporteTelegram transporte)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _cofre = cofre ?? throw new ArgumentNullException(nameof(cofre));
        _repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        _transporte = transporte ?? throw new ArgumentNullException(nameof(transporte));

        _configuracao = _repositorio.CarregarSeExistir() ?? new ConfiguracaoSegurancaPersistida();
    }

    public event Action? TokenAtualizado;

    public long? ProprietarioUserIdAtual
    {
        get
        {
            lock (_trava)
            {
                return _configuracao.ProprietarioTelegramUserId;
            }
        }
    }

    public Guid? SessaoAtivaId
    {
        get
        {
            lock (_trava)
            {
                return _configuracao.SessaoAtivaId;
            }
        }
    }

    public long VersaoSessao
    {
        get
        {
            lock (_trava)
            {
                return _configuracao.VersaoSessao;
            }
        }
    }

    public IReadOnlyList<EventoAuditoriaSeguranca> HistoricoEventos
    {
        get
        {
            lock (_trava)
            {
                return _configuracao.HistoricoEventos;
            }
        }
    }

    /// <summary>
    /// Gera desafio criptográfico de 128 bits, uso único e validade de 5 minutos.
    /// Só pode ser acionado localmente (via WPF/IPC). Invalida desafios e pendências anteriores.
    /// </summary>
    public DesafioVinculoGerado GerarDesafioLocal(bool ehTrocaProprietario = false)
    {
        var agora = _relogio.AgoraUtc;
        var expiraEm = agora.Add(ValidadeDesafio);

        var bytesAleatorios = RandomNumberGenerator.GetBytes(16); // 128 bits
        string codigoFormatado;
        string codigoNormalizado;
        try
        {
            codigoNormalizado = CodificarBase32(bytesAleatorios);
            codigoFormatado = FormatarCodigoLegivel(codigoNormalizado);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytesAleatorios);
        }

        lock (_trava)
        {
            var jaTemProprietario = _configuracao.ProprietarioTelegramUserId.HasValue;
            var trocaEfetiva = ehTrocaProprietario || jaTemProprietario;

            // Invalida desafio anterior e solicitação pendente anterior.
            _desafioAtivo = new DesafioInterno(
                CodigoNormalizado: codigoNormalizado,
                CriadoEmUtc: agora,
                ExpiraEmUtc: expiraEm,
                EhTrocaProprietario: trocaEfetiva,
                Consumido: false);

            _solicitacaoPendente = null;

            return new DesafioVinculoGerado(
                CodigoTemporario: codigoFormatado,
                CriadoEmUtc: agora,
                ExpiraEmUtc: expiraEm,
                EhTrocaProprietario: trocaEfetiva);
        }
    }

    /// <summary>
    /// Processa código enviado via Telegram em chat privado. Nunca auto-vincula: apenas registra pendência
    /// para confirmação local explícita na interface WPF (N2.3, D10, D21).
    /// </summary>
    public (bool AceitoParaConfirmacaoLocal, SolicitacaoVinculoPendente? Solicitacao, string MensagemTelegramPtBr)
        ProcessarTentativaDesafioTelegram(AtualizacaoTelegram atualizacao, string? codigoInformado)
    {
        ArgumentNullException.ThrowIfNull(atualizacao);

        if (atualizacao.TipoChat != TipoChatTelegram.Privado)
        {
            return (false, null, "O vínculo só pode ser solicitado em conversa privada com o bot.");
        }

        if (string.IsNullOrWhiteSpace(codigoInformado))
        {
            return (false, null,
                "Nenhum vínculo automático é permitido. Gere um código temporário no aplicativo Windows do Notebook Bot e envie /vincular <codigo>.");
        }

        var normalizadoInformado = NormalizarCodigo(codigoInformado);
        var agora = _relogio.AgoraUtc;

        lock (_trava)
        {
            if (_desafioAtivo is null || _desafioAtivo.Consumido || agora > _desafioAtivo.ExpiraEmUtc)
            {
                return (false, null, "Código de vínculo inválido ou expirado. Gere um novo código no aplicativo Windows.");
            }

            if (!CompararTempoConstante(_desafioAtivo.CodigoNormalizado, normalizadoInformado))
            {
                return (false, null, "Código de vínculo inválido ou expirado. Gere um novo código no aplicativo Windows.");
            }

            // Uso único: consome o desafio imediatamente após validação bem-sucedida.
            _desafioAtivo = _desafioAtivo with { Consumido = true };

            var solicitacao = new SolicitacaoVinculoPendente(
                SolicitacaoId: Guid.NewGuid(),
                UserId: atualizacao.UserId,
                Username: string.IsNullOrWhiteSpace(atualizacao.Username)
                    ? null
                    : SanitizadorLogSeguro.SanitizarTexto(atualizacao.Username, 64),
                NomeExibicao: string.IsNullOrWhiteSpace(atualizacao.NomeExibicao)
                    ? null
                    : SanitizadorLogSeguro.SanitizarTexto(atualizacao.NomeExibicao, 80),
                SolicitadoEmUtc: agora,
                ExpiraEmUtc: agora.Add(ValidadeDesafio),
                EhTrocaProprietario: _desafioAtivo.EhTrocaProprietario);

            _solicitacaoPendente = solicitacao;

            return (true, solicitacao,
                $"Código validado para o ID {atualizacao.UserId}. Aguardando confirmação local explícita no aplicativo Windows do Notebook Bot.");
        }
    }

    /// <summary>
    /// Confirma explicitamente na interface local WPF o UserId pendente.
    /// Em troca de proprietário, invalida desafios e sessões anteriores (N2.1, N2.3).
    /// </summary>
    public async Task<(bool Sucesso, string MensagemPtBr, long? ProprietarioAnteriorUserId)> ConfirmarVinculoLocalAsync(
        Guid solicitacaoId,
        long userIdEsperado,
        CancellationToken cancellationToken = default)
    {
        SolicitacaoVinculoPendente? pendente;
        long? proprietarioAnterior;
        ConfiguracaoSegurancaPersistida novaConfiguracao;

        lock (_trava)
        {
            pendente = _solicitacaoPendente;
            if (pendente is null || pendente.SolicitacaoId != solicitacaoId)
            {
                return (false, "Nenhuma solicitação de vínculo correspondente está pendente.", null);
            }

            if (_relogio.AgoraUtc > pendente.ExpiraEmUtc)
            {
                _solicitacaoPendente = null;
                return (false, "A solicitação de vínculo expirou. Gere um novo código local.", null);
            }

            if (pendente.UserId != userIdEsperado)
            {
                return (false, "O ID informado não confere com a solicitação pendente.", null);
            }

            proprietarioAnterior = _configuracao.ProprietarioTelegramUserId;

            // Invalida desafios e sessões anteriores gerando nova SessaoAtivaId e incrementando VersaoSessao.
            _desafioAtivo = null;
            _solicitacaoPendente = null;

            var agora = _relogio.AgoraUtc;
            var tipoEvento = proprietarioAnterior.HasValue ? "troca_proprietario_confirmada" : "vinculo_confirmado";
            var resumoEvento = proprietarioAnterior.HasValue
                ? $"Proprietário substituído localmente para ID {pendente.UserId}; desafios e sessões anteriores invalidados."
                : $"Proprietário vinculado localmente (ID {pendente.UserId}).";

            var novoHistorico = AcrescentarEvento(_configuracao.HistoricoEventos, new EventoAuditoriaSeguranca(
                Guid.NewGuid(),
                agora,
                tipoEvento,
                resumoEvento));

            novaConfiguracao = _configuracao with
            {
                ProprietarioTelegramUserId = pendente.UserId,
                ProprietarioTelegramUsername = pendente.Username,
                ProprietarioVinculadoEmUtc = agora,
                SessaoAtivaId = Guid.NewGuid(),
                VersaoSessao = _configuracao.VersaoSessao + 1,
                HistoricoEventos = novoHistorico
            };
        }

        await _repositorio.SalvarAsync(novaConfiguracao, cancellationToken).ConfigureAwait(false);

        lock (_trava)
        {
            _configuracao = novaConfiguracao;
        }

        var token = await _cofre.ObterTokenAsync(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(token))
        {
            await _transporte.EnviarMensagemAsync(
                token,
                pendente.UserId,
                "Vínculo confirmado no aplicativo Windows do Notebook Bot. Canal privado autorizado.",
                cancellationToken).ConfigureAwait(false);
        }

        return (true, $"Vínculo confirmado para o ID {pendente.UserId}.", proprietarioAnterior);
    }

    public (bool Sucesso, string MensagemPtBr) RejeitarVinculoLocal(Guid solicitacaoId)
    {
        lock (_trava)
        {
            if (_solicitacaoPendente is null || _solicitacaoPendente.SolicitacaoId != solicitacaoId)
            {
                return (false, "Nenhuma solicitação de vínculo pendente para rejeitar.");
            }

            var rejeitadoId = _solicitacaoPendente.UserId;
            _solicitacaoPendente = null;
            _desafioAtivo = null;

            var novoHistorico = AcrescentarEvento(_configuracao.HistoricoEventos, new EventoAuditoriaSeguranca(
                Guid.NewGuid(),
                _relogio.AgoraUtc,
                "vinculo_rejeitado_localmente",
                $"Solicitação de vínculo rejeitada localmente para ID {rejeitadoId}."));

            _configuracao = _configuracao with { HistoricoEventos = novoHistorico };
            return (true, $"Solicitação do ID {rejeitadoId} rejeitada localmente.");
        }
    }

    /// <summary>
    /// Rotaciona o token do bot localmente via DPAPI, validando a identidade do bot e preservando histórico e vínculo (N2.1, N2.2).
    /// </summary>
    public async Task<ResultadoRotacaoToken> RotacionarTokenLocalAsync(
        string novoTokenBot,
        CancellationToken cancellationToken = default)
    {
        if (!CofreCredenciaisDpapi.ValidarFormatoTokenTelegram(novoTokenBot))
        {
            return new ResultadoRotacaoToken(
                Sucesso: false,
                IdentidadeBot: null,
                MensagemSeguraPtBr: "Formato de token do bot Telegram inválido.");
        }

        IdentidadeBotTelegram identidade;
        try
        {
            identidade = await _transporte.ObterIdentidadeBotAsync(novoTokenBot.Trim(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ResultadoRotacaoToken(
                Sucesso: false,
                IdentidadeBot: null,
                MensagemSeguraPtBr: $"Falha ao validar identidade do bot: {SanitizadorLogSeguro.SanitizarTexto(ex.Message, 160)}");
        }

        long? botIdAtual;
        lock (_trava)
        {
            botIdAtual = _configuracao.BotId;
        }

        if (botIdAtual.HasValue && botIdAtual.Value != identidade.BotId)
        {
            return new ResultadoRotacaoToken(
                Sucesso: false,
                IdentidadeBot: identidade,
                MensagemSeguraPtBr: "Rotação recusada: o token informado pertence a outro bot (BotId divergente).");
        }

        await _cofre.SalvarTokenAsync(novoTokenBot.Trim(), cancellationToken).ConfigureAwait(false);

        ConfiguracaoSegurancaPersistida novaConfiguracao;
        lock (_trava)
        {
            var tipoEvento = botIdAtual.HasValue ? "token_rotacionado" : "token_configurado";
            var resumo = $"Token protegido por DPAPI atualizado para o bot @{SanitizadorLogSeguro.SanitizarTexto(identidade.Username, 64)} (BotId {identidade.BotId}), histórico preservado.";
            var historico = AcrescentarEvento(_configuracao.HistoricoEventos, new EventoAuditoriaSeguranca(
                Guid.NewGuid(),
                _relogio.AgoraUtc,
                tipoEvento,
                resumo));

            novaConfiguracao = _configuracao with
            {
                BotId = identidade.BotId,
                BotUsername = SanitizadorLogSeguro.SanitizarTexto(identidade.Username, 64),
                HistoricoEventos = historico
            };
        }

        await _repositorio.SalvarAsync(novaConfiguracao, cancellationToken).ConfigureAwait(false);

        lock (_trava)
        {
            _configuracao = novaConfiguracao;
        }

        TokenAtualizado?.Invoke();

        return new ResultadoRotacaoToken(
            Sucesso: true,
            IdentidadeBot: identidade,
            MensagemSeguraPtBr: $"Token atualizado com proteção DPAPI para @{SanitizadorLogSeguro.SanitizarTexto(identidade.Username, 64)}.");
    }

    public async Task RegistrarTentativaNaoAutorizadaAsync(
        TentativaNaoAutorizadaTelegram tentativa,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tentativa);

        ConfiguracaoSegurancaPersistida novaConfiguracao;
        lock (_trava)
        {
            var historico = AcrescentarEvento(_configuracao.HistoricoEventos, new EventoAuditoriaSeguranca(
                Guid.NewGuid(),
                tentativa.OcorridoEmUtc,
                "tentativa_nao_autorizada",
                SanitizadorLogSeguro.SanitizarTexto(tentativa.ResumoSeguro)));

            novaConfiguracao = _configuracao with { HistoricoEventos = historico };
            _configuracao = novaConfiguracao;
        }

        await _repositorio.SalvarAsync(novaConfiguracao, cancellationToken).ConfigureAwait(false);
    }

    public async Task<StatusVinculoTelegram> ObterStatusAsync(CancellationToken cancellationToken = default)
    {
        var possuiToken = await _cofre.PossuiTokenAsync(cancellationToken).ConfigureAwait(false);
        var agora = _relogio.AgoraUtc;

        lock (_trava)
        {
            if (_desafioAtivo is not null && (_desafioAtivo.Consumido || agora > _desafioAtivo.ExpiraEmUtc))
            {
                _desafioAtivo = null;
            }

            if (_solicitacaoPendente is not null && agora > _solicitacaoPendente.ExpiraEmUtc)
            {
                _solicitacaoPendente = null;
            }

            return new StatusVinculoTelegram(
                PossuiTokenConfigurado: possuiToken,
                BotId: _configuracao.BotId,
                BotUsername: _configuracao.BotUsername,
                PossuiProprietarioVinculado: _configuracao.ProprietarioTelegramUserId.HasValue,
                ProprietarioUserId: _configuracao.ProprietarioTelegramUserId,
                ProprietarioUsername: _configuracao.ProprietarioTelegramUsername,
                SessaoAtivaId: _configuracao.SessaoAtivaId,
                VersaoSessao: _configuracao.VersaoSessao,
                PossuiDesafioAtivo: _desafioAtivo is { Consumido: false },
                DesafioExpiraEmUtc: _desafioAtivo?.ExpiraEmUtc,
                SolicitacaoPendente: _solicitacaoPendente);
        }
    }

    private static IReadOnlyList<EventoAuditoriaSeguranca> AcrescentarEvento(
        IReadOnlyList<EventoAuditoriaSeguranca> atual,
        EventoAuditoriaSeguranca novo)
    {
        var lista = atual.ToList();
        lista.Add(novo);
        if (lista.Count > 100)
        {
            lista.RemoveRange(0, lista.Count - 100);
        }

        return lista;
    }

    private static string CodificarBase32(byte[] dados)
    {
        var sb = new StringBuilder((dados.Length * 8 + 4) / 5);
        var buffer = 0;
        var bitsNoBuffer = 0;

        foreach (var b in dados)
        {
            buffer = (buffer << 8) | b;
            bitsNoBuffer += 8;

            while (bitsNoBuffer >= 5)
            {
                var indice = (buffer >> (bitsNoBuffer - 5)) & 0x1F;
                sb.Append(AlfabetoBase32[indice]);
                bitsNoBuffer -= 5;
            }
        }

        if (bitsNoBuffer > 0)
        {
            var indice = (buffer << (5 - bitsNoBuffer)) & 0x1F;
            sb.Append(AlfabetoBase32[indice]);
        }

        return sb.ToString();
    }

    private static string FormatarCodigoLegivel(string codigoBase32)
    {
        var sb = new StringBuilder(codigoBase32.Length + 8);
        for (var i = 0; i < codigoBase32.Length; i++)
        {
            if (i > 0 && i % 4 == 0)
            {
                sb.Append('-');
            }

            sb.Append(codigoBase32[i]);
        }

        return sb.ToString();
    }

    private static string NormalizarCodigo(string codigo)
    {
        var sb = new StringBuilder(codigo.Length);
        foreach (var c in codigo.Trim())
        {
            if (c != '-' && !char.IsWhiteSpace(c))
            {
                sb.Append(char.ToUpperInvariant(c));
            }
        }

        return sb.ToString();
    }

    private static bool CompararTempoConstante(string esperado, string informado)
    {
        var bytesEsperado = Encoding.UTF8.GetBytes(esperado);
        var bytesInformado = Encoding.UTF8.GetBytes(informado);

        if (bytesEsperado.Length != bytesInformado.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(bytesEsperado, bytesInformado);
    }

    private sealed record DesafioInterno(
        string CodigoNormalizado,
        DateTimeOffset CriadoEmUtc,
        DateTimeOffset ExpiraEmUtc,
        bool EhTrocaProprietario,
        bool Consumido);
}
