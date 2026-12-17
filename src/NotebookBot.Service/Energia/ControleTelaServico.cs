using NotebookBot.Core;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;
using NotebookBot.Service.Ipc;

namespace NotebookBot.Service.Energia;

/// <summary>
/// Controle de tela no serviço (Sessão 0) conectado ao canal IPC autenticado com a bandeja interativa (D6, D13).
/// Valida estritamente a resposta da bandeja e falha claramente se indisponível, sem jamais reportar sucesso fictício.
/// </summary>
public sealed class ControleTelaServico : IControleTela
{
    private readonly Func<ComandoSessaoIpc, CancellationToken, Task<EventoSessaoIpc?>>? _despacharIpcAsync;
    private readonly IRelogio _relogio;
    private readonly ISinalPainel? _sinalPainel;
    private readonly object _trava = new();

    private bool _telaApagada;
    private bool _sessaoBloqueada;
    private int? _brilhoPercentual;
    private int? _tempoVideoAcSegundos;
    private int? _tempoVideoDcSegundos;
    private bool _suspensaoInibida;
    private string? _motivoInibicao;

    public ControleTelaServico(
        IEnviadorComandosSessaoIpc enviadorSessao,
        IRelogio? relogio = null,
        ISinalPainel? sinalPainel = null)
        : this(
            async (comando, ct) => await (enviadorSessao ?? throw new ArgumentNullException(nameof(enviadorSessao)))
                .EnviarComandoSessaoAsync(comando, ct).ConfigureAwait(false),
            relogio,
            sinalPainel)
    {
    }

    public ControleTelaServico(
        Func<ComandoSessaoIpc, CancellationToken, Task<EventoSessaoIpc?>>? despacharIpcAsync = null,
        IRelogio? relogio = null,
        ISinalPainel? sinalPainel = null)
    {
        _despacharIpcAsync = despacharIpcAsync;
        _relogio = relogio ?? new RelogioSistema();
        _sinalPainel = sinalPainel;
    }

    public async Task<EstadoTela> ConsultarEstadoTelaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_despacharIpcAsync is not null)
        {
            var comando = CriarComando(TipoAcaoSessao.ConsultarEstadoSessao);
            var (sucesso, evento, _) = await DespacharEValidarAsync(comando, cancellationToken).ConfigureAwait(false);
            if (sucesso && evento is not null)
            {
                lock (_trava)
                {
                    if (evento.TelaApagada.HasValue) _telaApagada = evento.TelaApagada.Value;
                    if (evento.SessaoBloqueada.HasValue) _sessaoBloqueada = evento.SessaoBloqueada.Value;
                    if (evento.BrilhoPercentual.HasValue) _brilhoPercentual = evento.BrilhoPercentual.Value;
                    if (evento.TempoVideoAcSegundos.HasValue) _tempoVideoAcSegundos = evento.TempoVideoAcSegundos.Value;
                    if (evento.TempoVideoDcSegundos.HasValue) _tempoVideoDcSegundos = evento.TempoVideoDcSegundos.Value;
                    if (evento.SuspensaoInibida.HasValue) _suspensaoInibida = evento.SuspensaoInibida.Value;

                    return new EstadoTela(
                        TelaApagada: _telaApagada,
                        SessaoBloqueada: _sessaoBloqueada,
                        BrilhoPercentual: _brilhoPercentual,
                        TempoDesligamentoVideoAcSegundos: _tempoVideoAcSegundos,
                        TempoDesligamentoVideoDcSegundos: _tempoVideoDcSegundos,
                        SuspensaoInibida: _suspensaoInibida,
                        MotivoInibicaoSuspensao: _motivoInibicao,
                        ModoSimulado: evento.ModoSimulado);
                }
            }
        }

        lock (_trava)
        {
            return new EstadoTela(
                TelaApagada: _telaApagada,
                SessaoBloqueada: _sessaoBloqueada,
                BrilhoPercentual: _brilhoPercentual,
                TempoDesligamentoVideoAcSegundos: _tempoVideoAcSegundos,
                TempoDesligamentoVideoDcSegundos: _tempoVideoDcSegundos,
                SuspensaoInibida: _suspensaoInibida,
                MotivoInibicaoSuspensao: _motivoInibicao,
                ModoSimulado: false);
        }
    }

    public async Task<ResultadoOperacaoEnergia> ApagarTelaSemBloquearAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var comando = CriarComando(TipoAcaoSessao.ApagarTela);
        var (sucesso, evento, erro) = await DespacharEValidarAsync(comando, cancellationToken).ConfigureAwait(false);
        if (!sucesso || evento is null)
        {
            return erro!;
        }

        lock (_trava)
        {
            _telaApagada = evento.TelaApagada ?? true;
        }

        _sinalPainel?.Sinalizar("Tela apagada.");
        return ResultadoOperacaoEnergia.Ok(evento.ResumoSeguro, modoSimulado: evento.ModoSimulado);
    }

    public async Task<ResultadoOperacaoEnergia> ReacenderTelaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var comando = CriarComando(TipoAcaoSessao.ReacenderTela);
        var (sucesso, evento, erro) = await DespacharEValidarAsync(comando, cancellationToken).ConfigureAwait(false);
        if (!sucesso || evento is null)
        {
            return erro!;
        }

        lock (_trava)
        {
            _telaApagada = evento.TelaApagada ?? false;
        }

        _sinalPainel?.Sinalizar("Tela reacesa.");
        return ResultadoOperacaoEnergia.Ok(evento.ResumoSeguro, modoSimulado: evento.ModoSimulado);
    }

    public async Task<ResultadoOperacaoEnergia> BloquearSessaoAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var comando = CriarComando(TipoAcaoSessao.BloquearSessao);
        var (sucesso, evento, erro) = await DespacharEValidarAsync(comando, cancellationToken).ConfigureAwait(false);
        if (!sucesso || evento is null)
        {
            return erro!;
        }

        lock (_trava)
        {
            _sessaoBloqueada = evento.SessaoBloqueada ?? true;
        }

        return ResultadoOperacaoEnergia.Ok(evento.ResumoSeguro, modoSimulado: evento.ModoSimulado);
    }

    public async Task<ResultadoOperacaoEnergia> AjustarBrilhoAsync(int percentual, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (percentual is < 0 or > 100)
        {
            return ResultadoOperacaoEnergia.Falha("O brilho deve estar entre 0% e 100%.", modoSimulado: false);
        }

        var comando = CriarComando(TipoAcaoSessao.AjustarBrilho, parametroNumerico: percentual);
        var (sucesso, evento, erro) = await DespacharEValidarAsync(comando, cancellationToken).ConfigureAwait(false);
        if (!sucesso || evento is null)
        {
            return erro!;
        }

        lock (_trava)
        {
            _brilhoPercentual = evento.BrilhoPercentual ?? percentual;
        }

        return ResultadoOperacaoEnergia.Ok(evento.ResumoSeguro, modoSimulado: evento.ModoSimulado);
    }

    public async Task<ResultadoOperacaoEnergia> DefinirTempoDesligamentoVideoAsync(
        int segundosTomada,
        int segundosBateria,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (segundosTomada < 0 || segundosBateria < 0)
        {
            return ResultadoOperacaoEnergia.Falha("O tempo de desligamento do vídeo não pode ser negativo.", modoSimulado: false);
        }

        var comando = CriarComando(
            TipoAcaoSessao.DefinirTempoVideo,
            parametroNumerico: segundosTomada,
            parametroSecundario: segundosBateria);
        var (sucesso, evento, erro) = await DespacharEValidarAsync(comando, cancellationToken).ConfigureAwait(false);
        if (!sucesso || evento is null)
        {
            return erro!;
        }

        lock (_trava)
        {
            _tempoVideoAcSegundos = evento.TempoVideoAcSegundos ?? segundosTomada;
            _tempoVideoDcSegundos = evento.TempoVideoDcSegundos ?? segundosBateria;
        }

        return ResultadoOperacaoEnergia.Ok(evento.ResumoSeguro, modoSimulado: evento.ModoSimulado);
    }

    public async Task<ResultadoOperacaoEnergia> DefinirInibicaoSuspensaoAsync(
        bool inibir,
        string? motivo = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var acao = inibir ? TipoAcaoSessao.InibirSuspensao : TipoAcaoSessao.PermitirSuspensao;
        var comando = CriarComando(acao);
        var (sucesso, evento, erro) = await DespacharEValidarAsync(comando, cancellationToken).ConfigureAwait(false);
        if (!sucesso || evento is null)
        {
            return erro!;
        }

        lock (_trava)
        {
            _suspensaoInibida = evento.SuspensaoInibida ?? inibir;
            _motivoInibicao = _suspensaoInibida ? motivo : null;
        }

        return ResultadoOperacaoEnergia.Ok(evento.ResumoSeguro, modoSimulado: evento.ModoSimulado);
    }

    private ComandoSessaoIpc CriarComando(
        TipoAcaoSessao acao,
        int? parametroNumerico = null,
        int? parametroSecundario = null) =>
        new(
            ComandoId: Guid.NewGuid(),
            Acao: acao,
            AplicativoAlvo: AplicativoSessaoAutorizado.Nenhum,
            SolicitadoEmUtc: _relogio.AgoraUtc,
            ParametroNumerico: parametroNumerico,
            ParametroSecundario: parametroSecundario);

    private async Task<(bool Sucesso, EventoSessaoIpc? Evento, ResultadoOperacaoEnergia? Erro)> DespacharEValidarAsync(
        ComandoSessaoIpc comando,
        CancellationToken cancellationToken)
    {
        if (_despacharIpcAsync is null)
        {
            return (
                false,
                null,
                ResultadoOperacaoEnergia.Falha(
                    "Canal IPC com a bandeja interativa não configurado.",
                    modoSimulado: false,
                    avisoIndisponibilidade: true));
        }

        EventoSessaoIpc? evento;
        try
        {
            evento = await _despacharIpcAsync(comando, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidDataException or ObjectDisposedException)
        {
            return (
                false,
                null,
                ResultadoOperacaoEnergia.Falha(
                    $"Falha na comunicação IPC com a bandeja: {SanitizadorLogSeguro.SanitizarTexto(ex.Message)}",
                    modoSimulado: false,
                    avisoIndisponibilidade: true));
        }

        if (evento is null)
        {
            return (
                false,
                null,
                ResultadoOperacaoEnergia.Falha(
                    "Bandeja interativa não retornou confirmação da operação.",
                    modoSimulado: false,
                    avisoIndisponibilidade: true));
        }

        if (evento.ComandoIdCorrelacionado != comando.ComandoId || evento.Acao != comando.Acao)
        {
            return (
                false,
                null,
                ResultadoOperacaoEnergia.Falha(
                    "Resposta IPC dessincronizada ou incompatível com o comando enviado.",
                    modoSimulado: evento.ModoSimulado));
        }

        if (evento.Status is StatusExecucaoSessao.ExecutadoComSucesso or StatusExecucaoSessao.SimuladoComSucesso)
        {
            return (true, evento, null);
        }

        var indisponivel = evento.Status == StatusExecucaoSessao.SessaoIndisponivel;
        var mensagem = string.IsNullOrWhiteSpace(evento.ResumoSeguro)
            ? $"Falha na sessão interativa ({evento.Status})."
            : evento.ResumoSeguro;

        return (
            false,
            null,
            ResultadoOperacaoEnergia.Falha(mensagem, modoSimulado: evento.ModoSimulado, avisoIndisponibilidade: indisponivel));
    }
}
