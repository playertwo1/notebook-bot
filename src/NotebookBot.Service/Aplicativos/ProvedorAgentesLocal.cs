using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Service.Aplicativos;

/// <summary>
/// Provedor local de agentes baseado na inspeção de processos autorizados via sessão interativa.
/// Degrada explicitamente para EstadoTarefaAgente.Desconhecido quando o aplicativo não expõe
/// interface local de tarefas (N5.1, N5.5, D5).
/// </summary>
public sealed class ProvedorAgentesLocal : IProvedorAgentes
{
    private readonly IGerenciadorProcessos _processos;

    public ProvedorAgentesLocal(IGerenciadorProcessos processos)
    {
        _processos = processos ?? throw new ArgumentNullException(nameof(processos));
    }

    public async Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            // Consulta que não consome a evidência de queda reservada ao ciclo de monitoramento.
            var snapshot = await _processos.ConsultarProcessosAutorizadosAsync(cancellationToken).ConfigureAwait(false);
            return MontarDiagnosticos(
                snapshot.EmExecucao,
                sessaoDisponivel: true,
                erroSessao: null,
                snapshot.AplicativosNaoVerificaveis ?? []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return MontarDiagnosticos([], sessaoDisponivel: false, erroSessao: ex.Message, []);
        }
    }

    public Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(
        SnapshotProcessosSessao snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<DiagnosticoAgente> resultado = MontarDiagnosticos(
            snapshot.EmExecucao,
            sessaoDisponivel: true,
            erroSessao: null,
            snapshot.AplicativosNaoVerificaveis ?? []);

        return Task.FromResult(resultado);
    }

    private static List<DiagnosticoAgente> MontarDiagnosticos(
        IReadOnlyList<ProcessoAutorizadoEmExecucao> abertos,
        bool sessaoDisponivel,
        string? erroSessao,
        IReadOnlyList<AplicativoSessaoAutorizado> naoVerificaveis)
    {
        var mapa = abertos
            .GroupBy(p => p.Aplicativo)
            .ToDictionary(g => g.Key, g => g.ToArray());

        var resultado = new List<DiagnosticoAgente>();
        foreach (var def in CatalogoAplicativosAutorizados.Todos.Where(d => d.EhAgente))
        {
            resultado.Add(MontarDiagnostico(def, mapa, sessaoDisponivel, erroSessao, naoVerificaveis));
        }

        return resultado;
    }

    public async Task<DiagnosticoAgente> ConsultarAgenteAsync(
        AplicativoSessaoAutorizado aplicativo,
        CancellationToken cancellationToken = default)
    {
        var def = CatalogoAplicativosAutorizados.ObterDefinicao(aplicativo);
        if (def is null)
        {
            return new DiagnosticoAgente(
                aplicativo,
                EmExecucao: false,
                EstadoTarefa: EstadoTarefaAgente.Desconhecido,
                TarefasAtivas: null,
                TarefasConcluidas: null,
                TarefasAguardandoIntervencao: null,
                IntegracaoDisponivel: false,
                DetalhesPtBr: "Aplicativo fora do catálogo autorizado.");
        }

        IReadOnlyList<ProcessoAutorizadoEmExecucao> abertos;
        IReadOnlyList<AplicativoSessaoAutorizado> naoVerificaveis = [];
        bool sessaoDisponivel = true;
        string? erroSessao = null;

        try
        {
            // Consulta que não consome a evidência de queda reservada ao ciclo de monitoramento.
            var snapshot = await _processos.ConsultarProcessosAutorizadosAsync(cancellationToken).ConfigureAwait(false);
            abertos = snapshot.EmExecucao;
            naoVerificaveis = snapshot.AplicativosNaoVerificaveis ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            abertos = [];
            sessaoDisponivel = false;
            erroSessao = ex.Message;
        }

        var mapa = abertos
            .GroupBy(p => p.Aplicativo)
            .ToDictionary(g => g.Key, g => g.ToArray());

        return MontarDiagnostico(def, mapa, sessaoDisponivel, erroSessao, naoVerificaveis);
    }

    private static DiagnosticoAgente MontarDiagnostico(
        DefinicaoAplicativoAutorizado def,
        Dictionary<AplicativoSessaoAutorizado, ProcessoAutorizadoEmExecucao[]> mapa,
        bool sessaoDisponivel,
        string? erroSessao,
        IReadOnlyList<AplicativoSessaoAutorizado> naoVerificaveis)
    {
        if (!sessaoDisponivel)
        {
            return new DiagnosticoAgente(
                Aplicativo: def.Id,
                EmExecucao: false,
                EstadoTarefa: EstadoTarefaAgente.Desconhecido,
                TarefasAtivas: null,
                TarefasConcluidas: null,
                TarefasAguardandoIntervencao: null,
                IntegracaoDisponivel: false,
                DetalhesPtBr: $"Sessão interativa indisponível para inspecionar '{def.NomeExibicao}': {erroSessao}");
        }

        if ((!mapa.TryGetValue(def.Id, out var procsVerif) || procsVerif.Length == 0) && naoVerificaveis.Contains(def.Id))
        {
            // Sem executável configurado na bandeja: NÃO é "fechado"; estado desconhecido (fail-closed).
            return new DiagnosticoAgente(
                Aplicativo: def.Id,
                EmExecucao: false,
                EstadoTarefa: EstadoTarefaAgente.Desconhecido,
                TarefasAtivas: null,
                TarefasConcluidas: null,
                TarefasAguardandoIntervencao: null,
                IntegracaoDisponivel: false,
                DetalhesPtBr: $"Executável de '{def.NomeExibicao}' não configurado na bandeja: não foi possível verificar se está aberto (estado desconhecido).");
        }

        if (!mapa.TryGetValue(def.Id, out var procs) || procs.Length == 0)
        {
            return new DiagnosticoAgente(
                Aplicativo: def.Id,
                EmExecucao: false,
                EstadoTarefa: EstadoTarefaAgente.Ocioso,
                TarefasAtivas: 0,
                TarefasConcluidas: null,
                TarefasAguardandoIntervencao: 0,
                IntegracaoDisponivel: false,
                DetalhesPtBr: $"'{def.NomeExibicao}' não está em execução na sessão.");
        }

        var respondendo = procs.All(p => p.Respondendo);
        var ramTotal = procs.Where(p => p.RamMb.HasValue).Sum(p => p.RamMb!.Value);
        var cpuMax = procs.Where(p => p.CpuPercentual.HasValue).Select(p => p.CpuPercentual!.Value).DefaultIfEmpty().Max();
        var temCpu = procs.Any(p => p.CpuPercentual.HasValue);

        if (!respondendo)
        {
            return new DiagnosticoAgente(
                Aplicativo: def.Id,
                EmExecucao: true,
                EstadoTarefa: EstadoTarefaAgente.SemResposta,
                TarefasAtivas: null,
                TarefasConcluidas: null,
                TarefasAguardandoIntervencao: null,
                IntegracaoDisponivel: false,
                DetalhesPtBr: $"Processo de '{def.NomeExibicao}' em execução, porém sem resposta na interface Windows.",
                CpuPercentual: temCpu ? cpuMax : null,
                RamMb: ramTotal > 0 ? Math.Round(ramTotal, 1) : null,
                GpuPercentual: null);
        }

        return new DiagnosticoAgente(
            Aplicativo: def.Id,
            EmExecucao: true,
            EstadoTarefa: EstadoTarefaAgente.Desconhecido,
            TarefasAtivas: null,
            TarefasConcluidas: null,
            TarefasAguardandoIntervencao: null,
            IntegracaoDisponivel: false,
            DetalhesPtBr: $"'{def.NomeExibicao}' em execução ({procs.Length} processo(s)); integração local de tarefas não disponível (estado da tarefa desconhecido).",
            CpuPercentual: temCpu ? cpuMax : null,
            RamMb: ramTotal > 0 ? Math.Round(ramTotal, 1) : null,
            GpuPercentual: null);
    }
}
