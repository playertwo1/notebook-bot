using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Ipc;
using NotebookBot.Service.Ipc;

namespace NotebookBot.Service.Automacoes;

/// <summary>
/// Detector de trabalho em andamento (N6.2). Agentes pela listagem autorizada da sessão, compilações pela lista
/// fechada de processos do sistema, downloads e ociosidade pela bandeja. Fonte indisponível nunca vira ociosidade.
/// </summary>
public sealed class DetectorAtividadeServico : IDetectorAtividade
{
    public const string ArquivosNaoSalvos = "arquivos não salvos";
    public const string OutrasFerramentasCompilacao = "outras ferramentas de compilação fora da lista configurada";
    public const string SessaoIndisponivel = "sessão do usuário indisponível";
    public const string ProcessosSistemaIndisponiveis = "listagem de processos do sistema indisponível";
    public const string AtividadeSessaoIndisponivel = "consulta de atividade da sessão indisponível";
    public const string AgentesIncompletos = "não foi possível verificar todos os agentes da sessão";
    public const string TerminoNaoConfirmado = "não foi possível confirmar o término";

    private readonly IGerenciadorProcessos _processos;
    private readonly IListadorNomesProcessosSistema _listadorProcessosSistema;
    private readonly Func<ComandoSessaoIpc, CancellationToken, Task<EventoSessaoIpc>> _enviarComandoSessaoAsync;
    private readonly IRelogio _relogio;
    private readonly OpcoesDetectorAtividade _opcoes;
    private readonly HashSet<string> _compiladores;

    public DetectorAtividadeServico(
        IGerenciadorProcessos processos,
        IListadorNomesProcessosSistema listadorProcessosSistema,
        IEnviadorComandosSessaoIpc enviadorSessao,
        IRelogio relogio,
        OpcoesDetectorAtividade? opcoes = null)
        : this(
            processos,
            listadorProcessosSistema,
            (enviadorSessao ?? throw new ArgumentNullException(nameof(enviadorSessao))).EnviarComandoSessaoAsync,
            relogio,
            opcoes)
    {
    }

    public DetectorAtividadeServico(
        IGerenciadorProcessos processos,
        IListadorNomesProcessosSistema listadorProcessosSistema,
        Func<ComandoSessaoIpc, CancellationToken, Task<EventoSessaoIpc>> enviarComandoSessaoAsync,
        IRelogio relogio,
        OpcoesDetectorAtividade? opcoes = null)
    {
        _processos = processos ?? throw new ArgumentNullException(nameof(processos));
        _listadorProcessosSistema = listadorProcessosSistema ?? throw new ArgumentNullException(nameof(listadorProcessosSistema));
        _enviarComandoSessaoAsync = enviarComandoSessaoAsync ?? throw new ArgumentNullException(nameof(enviarComandoSessaoAsync));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _opcoes = opcoes ?? OpcoesDetectorAtividade.Padrao;
        _compiladores = new HashSet<string>(_opcoes.NomesProcessoCompilacao, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<RelatorioAtividade> AvaliarAsync(CancellationToken cancellationToken = default)
    {
        var itens = new List<ItemAtividade>();
        var fontes = new List<string>();

        var (agentesEmExecucao, agentesEncerrados) = await AvaliarAgentesAsync(itens, fontes, cancellationToken)
            .ConfigureAwait(false);
        AvaliarCompilacoes(itens, fontes);
        var segundosOcioso = await AvaliarSessaoAsync(itens, fontes, cancellationToken).ConfigureAwait(false);

        EstadoAtividade estado;
        if (itens.Count > 0)
        {
            estado = EstadoAtividade.Ativa;
        }
        else if (fontes.Count > 0)
        {
            estado = EstadoAtividade.Desconhecida;
            fontes.Add(TerminoNaoConfirmado);
        }
        else
        {
            estado = EstadoAtividade.Ociosa;
        }

        return new RelatorioAtividade(
            Estado: estado,
            Itens: itens,
            FontesIndisponiveisPtBr: fontes,
            NaoVerificaveisPtBr: [ArquivosNaoSalvos, OutrasFerramentasCompilacao],
            AgentesEmExecucao: agentesEmExecucao,
            AgentesConfirmadamenteEncerrados: agentesEncerrados,
            SegundosOciosoSessao: segundosOcioso,
            AvaliadoEmUtc: _relogio.AgoraUtc);
    }

    private async Task<(bool EmExecucao, bool? ConfirmadamenteEncerrados)> AvaliarAgentesAsync(
        List<ItemAtividade> itens,
        List<string> fontes,
        CancellationToken cancellationToken)
    {
        SnapshotProcessosSessao snapshot;
        try
        {
            snapshot = await _processos.ConsultarProcessosAutorizadosAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            fontes.Add(SessaoIndisponivel);
            return (false, null);
        }

        var vivos = new HashSet<AplicativoSessaoAutorizado>();
        foreach (var processo in snapshot.EmExecucao)
        {
            if (CatalogoAplicativosAutorizados.EhAgente(processo.Aplicativo))
            {
                vivos.Add(processo.Aplicativo);
            }
        }

        foreach (var definicao in CatalogoAplicativosAutorizados.Todos)
        {
            if (definicao.EhAgente && vivos.Contains(definicao.Id))
            {
                itens.Add(new ItemAtividade(TipoAtividade.Agente, $"{definicao.NomeExibicao} em execução"));
            }
        }

        var incompletos = false;
        if (snapshot.AplicativosNaoVerificaveis is not null)
        {
            foreach (var aplicativo in snapshot.AplicativosNaoVerificaveis)
            {
                if (CatalogoAplicativosAutorizados.EhAgente(aplicativo))
                {
                    incompletos = true;
                    break;
                }
            }
        }

        if (incompletos)
        {
            fontes.Add(AgentesIncompletos);
            return (vivos.Count > 0, null);
        }

        return (vivos.Count > 0, vivos.Count == 0);
    }

    private void AvaliarCompilacoes(List<ItemAtividade> itens, List<string> fontes)
    {
        IReadOnlyList<string> nomes;
        try
        {
            nomes = _listadorProcessosSistema.ListarNomes();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            fontes.Add(ProcessosSistemaIndisponiveis);
            return;
        }

        var vistos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var nome in nomes)
        {
            if (!string.IsNullOrWhiteSpace(nome) && _compiladores.Contains(nome))
            {
                vistos.Add(nome);
            }
        }

        foreach (var configurado in _opcoes.NomesProcessoCompilacao)
        {
            if (vistos.Contains(configurado))
            {
                itens.Add(new ItemAtividade(TipoAtividade.Compilacao, $"{configurado} em execução"));
            }
        }
    }

    private async Task<int?> AvaliarSessaoAsync(
        List<ItemAtividade> itens,
        List<string> fontes,
        CancellationToken cancellationToken)
    {
        EventoSessaoIpc evento;
        try
        {
            var comando = new ComandoSessaoIpc(
                ComandoId: Guid.NewGuid(),
                Acao: TipoAcaoSessao.ConsultarAtividadeSessao,
                AplicativoAlvo: AplicativoSessaoAutorizado.Nenhum,
                SolicitadoEmUtc: _relogio.AgoraUtc);
            evento = await _enviarComandoSessaoAsync(comando, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            fontes.Add(AtividadeSessaoIndisponivel);
            return null;
        }

        // SimuladoComSucesso não mede o host. Sem segundos de ociosidade também não dá para confirmar.
        if (evento.Acao != TipoAcaoSessao.ConsultarAtividadeSessao
            || evento.Status != StatusExecucaoSessao.ExecutadoComSucesso
            || evento.SegundosOcioso is not int segundos
            || evento.DownloadsParciaisRecentes < 0)
        {
            fontes.Add(AtividadeSessaoIndisponivel);
            return null;
        }

        if (evento.DownloadsParciaisRecentes > 0)
        {
            var descricao = evento.DownloadsParciaisRecentes == 1
                ? "download parcial recente na pasta Downloads"
                : $"{evento.DownloadsParciaisRecentes} downloads parciais recentes na pasta Downloads";
            itens.Add(new ItemAtividade(TipoAtividade.Download, descricao));
        }

        return segundos;
    }
}
