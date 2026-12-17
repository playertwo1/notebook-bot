using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Ipc;
using NotebookBot.Service.Ipc;

namespace NotebookBot.Service.Aplicativos;

/// <summary>
/// Implementação de produção no serviço para gerenciar processos autorizados na sessão interativa
/// através do canal IPC autenticado com a bandeja (D5, D13, N5.3).
/// A bandeja entrega as saídas observadas (evidência de queda) uma única vez por listagem; para que consultas
/// (/apps, bloqueios, pré-desligamento, restauração) não as consumam, o serviço as acumula aqui até o ciclo de
/// monitoramento (InspecionarProcessosAutorizadosAsync) consumi-las.
/// </summary>
public sealed class GerenciadorProcessosServico : IGerenciadorProcessos
{
    private readonly Func<ComandoSessaoIpc, CancellationToken, Task<EventoSessaoIpc>> _enviarComandoSessaoAsync;
    private readonly IRelogio _relogio;
    private readonly Action<string>? _registrarLogSeguro;
    private readonly object _trava = new();
    private readonly List<EvidenciaSaidaProcessoAutorizado> _saidasPendentes = [];

    public GerenciadorProcessosServico(
        IEnviadorComandosSessaoIpc enviadorSessao,
        IRelogio relogio,
        Action<string>? registrarLogSeguro = null)
        : this(
            (enviadorSessao ?? throw new ArgumentNullException(nameof(enviadorSessao))).EnviarComandoSessaoAsync,
            relogio,
            registrarLogSeguro)
    {
    }

    public GerenciadorProcessosServico(
        Func<ComandoSessaoIpc, CancellationToken, Task<EventoSessaoIpc>> enviarComandoSessaoAsync,
        IRelogio relogio,
        Action<string>? registrarLogSeguro = null)
    {
        _enviarComandoSessaoAsync = enviarComandoSessaoAsync ?? throw new ArgumentNullException(nameof(enviarComandoSessaoAsync));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _registrarLogSeguro = registrarLogSeguro;
    }

    public async Task<IReadOnlyList<ProcessoAutorizadoEmExecucao>> ListarProcessosAutorizadosAsync(
        CancellationToken cancellationToken = default)
    {
        var snapshot = await ConsultarProcessosAutorizadosAsync(cancellationToken).ConfigureAwait(false);
        return snapshot.EmExecucao;
    }

    public async Task<SnapshotProcessosSessao> ConsultarProcessosAutorizadosAsync(
        CancellationToken cancellationToken = default)
    {
        var (processos, naoVerificaveis) = await ListarNaSessaoAcumulandoSaidasAsync(cancellationToken).ConfigureAwait(false);
        return new SnapshotProcessosSessao(processos, [], naoVerificaveis);
    }

    public async Task<SnapshotProcessosSessao> InspecionarProcessosAutorizadosAsync(
        CancellationToken cancellationToken = default)
    {
        var (processos, naoVerificaveis) = await ListarNaSessaoAcumulandoSaidasAsync(cancellationToken).ConfigureAwait(false);
        EvidenciaSaidaProcessoAutorizado[] saidas;
        lock (_trava)
        {
            saidas = [.. _saidasPendentes];
            _saidasPendentes.Clear();
        }

        return new SnapshotProcessosSessao(processos, saidas, naoVerificaveis);
    }

    private async Task<(IReadOnlyList<ProcessoAutorizadoEmExecucao> Processos, IReadOnlyList<AplicativoSessaoAutorizado> NaoVerificaveis)>
        ListarNaSessaoAcumulandoSaidasAsync(CancellationToken cancellationToken)
    {
        var comando = new ComandoSessaoIpc(
            ComandoId: Guid.NewGuid(),
            Acao: TipoAcaoSessao.ListarProcessosAutorizados,
            AplicativoAlvo: AplicativoSessaoAutorizado.Nenhum,
            SolicitadoEmUtc: _relogio.AgoraUtc);

        var evento = await _enviarComandoSessaoAsync(comando, cancellationToken).ConfigureAwait(false);
        if (evento.Status is StatusExecucaoSessao.SessaoIndisponivel or StatusExecucaoSessao.FalhaExecucao or StatusExecucaoSessao.Rejeitado)
        {
            throw new InvalidOperationException(evento.ResumoSeguro);
        }

        if (evento.SaidasObservadas is { Count: > 0 } novas)
        {
            lock (_trava)
            {
                _saidasPendentes.AddRange(novas);
            }
        }

        return (evento.ProcessosAutorizados ?? [], evento.AplicativosNaoVerificaveis ?? []);
    }

    public Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(
        AplicativoSessaoAutorizado aplicativo,
        CancellationToken cancellationToken = default)
        => EnviarAcaoAplicativoAsync(TipoAcaoSessao.AbrirAplicativoAutorizado, aplicativo, cancellationToken);

    public Task<ResultadoOperacaoAplicativo> FecharAplicativoNormalAsync(
        AplicativoSessaoAutorizado aplicativo,
        CancellationToken cancellationToken = default)
        => EnviarAcaoAplicativoAsync(TipoAcaoSessao.FecharAplicativoAutorizado, aplicativo, cancellationToken);

    public Task<ResultadoOperacaoAplicativo> ReiniciarAplicativoAsync(
        AplicativoSessaoAutorizado aplicativo,
        CancellationToken cancellationToken = default)
        => EnviarAcaoAplicativoAsync(TipoAcaoSessao.ReiniciarAplicativoAutorizado, aplicativo, cancellationToken);

    private async Task<ResultadoOperacaoAplicativo> EnviarAcaoAplicativoAsync(
        TipoAcaoSessao acao,
        AplicativoSessaoAutorizado aplicativo,
        CancellationToken cancellationToken)
    {
        if (aplicativo == AplicativoSessaoAutorizado.Nenhum || !Enum.IsDefined(aplicativo))
        {
            _registrarLogSeguro?.Invoke(SanitizadorLogSeguro.SanitizarTexto(
                $"Tentativa rejeitada por allowlist no IPC: ação '{acao}' com aplicativo fora da lista autorizada (valor={(int)aplicativo})."));
            return ResultadoOperacaoAplicativo.Falha("Aplicativo fora da lista previamente autorizada.", bloqueadoPorSeguranca: true);
        }

        var comando = new ComandoSessaoIpc(
            ComandoId: Guid.NewGuid(),
            Acao: acao,
            AplicativoAlvo: aplicativo,
            SolicitadoEmUtc: _relogio.AgoraUtc);

        EventoSessaoIpc evento;
        try
        {
            evento = await _enviarComandoSessaoAsync(comando, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ResultadoOperacaoAplicativo.Falha(
                $"Sessão interativa indisponível: {SanitizadorLogSeguro.SanitizarTexto(ex.Message)}",
                sessaoIndisponivel: true);
        }

        var sucesso = evento.Status is StatusExecucaoSessao.ExecutadoComSucesso or StatusExecucaoSessao.SimuladoComSucesso;
        return new ResultadoOperacaoAplicativo(
            Sucesso: sucesso,
            MensagemPtBr: evento.ResumoSeguro,
            BloqueadoPorSeguranca: evento.Status == StatusExecucaoSessao.Rejeitado,
            AplicativosAfetados: sucesso ? [aplicativo] : null,
            SessaoIndisponivel: evento.Status == StatusExecucaoSessao.SessaoIndisponivel);
    }
}
