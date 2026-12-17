using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Ipc;
using NotebookBot.Service.Ipc;

namespace NotebookBot.Service.Aplicativos;

/// <summary>
/// Consulta somente leitura de cotas do OpenUsage executada no contexto da sessão do proprietário via IPC (N5.1, N5.5, D5).
/// O serviço Windows (LocalSystem) nunca lê %LOCALAPPDATA% próprio nem supõe quota-snapshot.json inexistente;
/// degrada explicitamente sem inventar dados quando a sessão ou a ponte local do OpenUsage estiver indisponível.
/// </summary>
public sealed class ProvedorCotasOpenUsageLocal : IProvedorCotasOpenUsage
{
    private readonly IRelogio _relogio;
    private readonly Func<ComandoSessaoIpc, CancellationToken, Task<EventoSessaoIpc>>? _enviarComandoSessaoAsync;
    private readonly string? _caminhoSnapshotV1Fixture;

    public ProvedorCotasOpenUsageLocal(
        IRelogio relogio,
        IEnviadorComandosSessaoIpc enviadorSessao)
        : this(
            relogio,
            (enviadorSessao ?? throw new ArgumentNullException(nameof(enviadorSessao))).EnviarComandoSessaoAsync)
    {
    }

    public ProvedorCotasOpenUsageLocal(
        IRelogio relogio,
        Func<ComandoSessaoIpc, CancellationToken, Task<EventoSessaoIpc>> enviarComandoSessaoAsync)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _enviarComandoSessaoAsync = enviarComandoSessaoAsync ?? throw new ArgumentNullException(nameof(enviarComandoSessaoAsync));
    }

    public ProvedorCotasOpenUsageLocal(IRelogio relogio, string? caminhoSnapshotV1Fixture = null)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _caminhoSnapshotV1Fixture = caminhoSnapshotV1Fixture;
    }

    public async Task<ResumoCotasOpenUsage> ConsultarCotasAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.IsNullOrWhiteSpace(_caminhoSnapshotV1Fixture))
        {
            return ConsultarFixtureSnapshotV1(_caminhoSnapshotV1Fixture);
        }

        if (_enviarComandoSessaoAsync is null)
        {
            return new ResumoCotasOpenUsage(
                Disponivel: false,
                AtualizadoEmUtc: null,
                Cotas: [],
                MensagemPtBr: "Cotas OpenUsage indisponíveis: nenhum canal com a sessão do proprietário configurado no provedor.");
        }

        try
        {
            var comando = new ComandoSessaoIpc(
                ComandoId: Guid.NewGuid(),
                Acao: TipoAcaoSessao.ConsultarCotasOpenUsage,
                AplicativoAlvo: AplicativoSessaoAutorizado.Nenhum,
                SolicitadoEmUtc: _relogio.AgoraUtc);

            var evento = await _enviarComandoSessaoAsync(comando, cancellationToken).ConfigureAwait(false);
            if (evento.CotasOpenUsage is not null)
            {
                return evento.CotasOpenUsage;
            }

            if (evento.Status is StatusExecucaoSessao.SessaoIndisponivel or StatusExecucaoSessao.FalhaExecucao or StatusExecucaoSessao.Rejeitado)
            {
                return new ResumoCotasOpenUsage(
                    Disponivel: false,
                    AtualizadoEmUtc: null,
                    Cotas: [],
                    MensagemPtBr: $"Cotas OpenUsage indisponíveis no momento: {evento.ResumoSeguro}");
            }

            return new ResumoCotasOpenUsage(
                Disponivel: false,
                AtualizadoEmUtc: null,
                Cotas: [],
                MensagemPtBr: "Cotas OpenUsage indisponíveis: a sessão do proprietário não retornou leitura estruturada.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ResumoCotasOpenUsage(
                Disponivel: false,
                AtualizadoEmUtc: null,
                Cotas: [],
                MensagemPtBr: $"Cotas OpenUsage indisponíveis ao consultar sessão do proprietário: {SanitizadorLogSeguro.SanitizarTexto(ex.Message)}");
        }
    }

    private ResumoCotasOpenUsage ConsultarFixtureSnapshotV1(string caminho)
    {
        if (!File.Exists(caminho))
        {
            return new ResumoCotasOpenUsage(
                Disponivel: false,
                AtualizadoEmUtc: null,
                Cotas: [],
                MensagemPtBr: "OpenUsage local indisponível ou sem snapshot SnapshotV1 local publicado (degradação explícita).");
        }

        try
        {
            var json = File.ReadAllText(caminho);
            return AnalisadorSnapshotOpenUsageV1.AnalisarJson(json, _relogio.AgoraUtc);
        }
        catch (Exception ex)
        {
            return new ResumoCotasOpenUsage(
                Disponivel: false,
                AtualizadoEmUtc: null,
                Cotas: [],
                MensagemPtBr: $"Falha ao ler SnapshotV1 do OpenUsage: {SanitizadorLogSeguro.SanitizarTexto(ex.Message)}");
        }
    }
}
