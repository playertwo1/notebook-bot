using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Tray;

public interface IProcessoSistemaInspecionado : IDisposable
{
    int ProcessId { get; }
    string NomeProcesso { get; }
    bool Respondendo { get; }
    double? RamMb { get; }
    bool PossuiJanelaPrincipal { get; }
    bool HasExited { get; }
    bool TryObterCaminhoCompleto(out string? caminhoCompleto);
    bool TryObterSidProprietario(out string? sidProprietario);
    bool TryObterSessaoId(out int sessaoId);
    bool TryObterInicioUtc(out DateTimeOffset inicioUtc);
    bool TryObterCodigoSaida(out int codigoSaida);
    bool SolicitarFechamentoNormal();
    IProcessoSistemaInspecionado? ReterInstanciaParaMonitoramento();
}

public interface IAmbienteProcessosWindows
{
    string? ObterSidProprietarioAtual();
    int ObterSessaoAtualId();
    bool ReinicioOuDesligamentoEmAndamento();
    DateTimeOffset AgoraUtc { get; }
    void AguardarIntervalo(TimeSpan intervalo);
    Task AguardarIntervaloAsync(TimeSpan intervalo, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AguardarIntervalo(intervalo);
        return Task.CompletedTask;
    }

    IReadOnlyList<IProcessoSistemaInspecionado> ListarProcessosSistema();
    bool IniciarProcessoSemShell(string caminhoExeCanonico, string diretorioTrabalho, out int processId, out string? erro);
}

/// <summary>
/// Executor de processos na sessão interativa estritamente limitado ao catálogo autorizado (D1, D5, N5.3).
/// Exige executável local .exe configurado localmente correspondente ao ID, verifica caminho completo,
/// proprietário, sessão e instância antes de listar/fechar/reiniciar (recusando incerteza),
/// nunca usa shell ou argumentos livres, e nunca força fechamento (Kill proibido).
/// </summary>
public sealed class ExecutorProcessosAutorizadosInstancia : IDisposable
{
    public static readonly TimeSpan PrazoPadraoSaidaReinicio = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan IntervaloPollingSaida = TimeSpan.FromMilliseconds(100);
    private const uint CodigoDbgTerminateProcess = 0x40010004;
    private const uint CodigoControlCExit = 0xC000013A;
    private const uint LimiteNtstatusErro = 0xC0000000;

    private readonly IAmbienteProcessosWindows _ambiente;
    private readonly IProvedorSistemaArquivosExecutavel? _sistemaArquivos;
    private readonly TimeSpan _prazoSaidaReinicio;
    private readonly object _trava = new();
    private readonly Dictionary<ChaveInstanciaProcesso, IProcessoSistemaInspecionado> _rastreados = new();
    private readonly HashSet<ChaveInstanciaProcesso> _fechamentosVoluntariosSolicitados = [];

    private readonly record struct ChaveInstanciaProcesso(
        AplicativoSessaoAutorizado Aplicativo,
        int ProcessId,
        DateTimeOffset InicioUtc);

    public ExecutorProcessosAutorizadosInstancia(
        IAmbienteProcessosWindows? ambiente = null,
        IProvedorSistemaArquivosExecutavel? sistemaArquivos = null,
        TimeSpan? prazoSaidaReinicio = null)
    {
        _ambiente = ambiente ?? AmbienteProcessosWindowsReal.Instancia;
        _sistemaArquivos = sistemaArquivos;
        _prazoSaidaReinicio = prazoSaidaReinicio ?? PrazoPadraoSaidaReinicio;
    }

    public ResultadoExecutorSessaoWindows AbrirAplicativoAutorizado(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoExecutavelLocal)
    {
        var def = CatalogoAplicativosAutorizados.ObterDefinicao(aplicativo);
        if (def is null)
        {
            return new ResultadoExecutorSessaoWindows(false, "Aplicativo fora da lista previamente autorizada.");
        }

        var validacao = ValidadorExecutavelAutorizado.ValidarParaExecucao(aplicativo, caminhoExecutavelLocal, _sistemaArquivos);
        if (!validacao.Valido || validacao.CaminhoCanonico is null)
        {
            return new ResultadoExecutorSessaoWindows(
                false,
                validacao.MensagemErroPtBr,
                Indisponivel: true);
        }

        var diretorioTrabalho = Path.GetDirectoryName(validacao.CaminhoCanonico);
        if (string.IsNullOrWhiteSpace(diretorioTrabalho))
        {
            return new ResultadoExecutorSessaoWindows(
                false,
                $"Não foi possível determinar o diretório de trabalho para '{def.NomeExibicao}'.",
                Indisponivel: true);
        }

        if (_ambiente.IniciarProcessoSemShell(validacao.CaminhoCanonico, diretorioTrabalho, out _, out var erro))
        {
            return new ResultadoExecutorSessaoWindows(
                true,
                $"Aplicativo autorizado '{def.NomeExibicao}' iniciado diretamente na sessão do usuário.");
        }

        return new ResultadoExecutorSessaoWindows(
            false,
            $"Falha ao iniciar '{def.NomeExibicao}': {erro ?? "erro desconhecido"}");
    }

    public ResultadoExecutorSessaoWindows FecharAplicativoAutorizadoNormal(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoExecutavelLocal = null)
    {
        var def = CatalogoAplicativosAutorizados.ObterDefinicao(aplicativo);
        if (def is null)
        {
            return new ResultadoExecutorSessaoWindows(false, "Aplicativo fora da lista previamente autorizada.");
        }

        var validacao = ValidadorExecutavelAutorizado.ValidarParaExecucao(aplicativo, caminhoExecutavelLocal, _sistemaArquivos);
        if (!validacao.Valido || validacao.CaminhoCanonico is null)
        {
            return new ResultadoExecutorSessaoWindows(
                false,
                $"Recusado por segurança ao fechar '{def.NomeExibicao}': {validacao.MensagemErroPtBr}",
                Indisponivel: true);
        }

        if (!TryObterContextoSessaoSegura(out var sidAtual, out var sessaoAtual, out var erroContexto))
        {
            return new ResultadoExecutorSessaoWindows(false, erroContexto!, Indisponivel: true);
        }

        var processos = EncontrarProcessosVerificados(def, validacao.CaminhoCanonico, sidAtual!, sessaoAtual);
        if (processos.Count == 0)
        {
            return new ResultadoExecutorSessaoWindows(false, $"'{def.NomeExibicao}' não está em execução verificável na sessão.");
        }

        var solicitados = 0;
        try
        {
            foreach (var item in processos)
            {
                if (!item.Processo.PossuiJanelaPrincipal)
                {
                    continue;
                }

                if (item.Processo.SolicitarFechamentoNormal())
                {
                    solicitados++;
                    lock (_trava)
                    {
                        _fechamentosVoluntariosSolicitados.Add(item.Chave);
                    }
                }
            }
        }
        finally
        {
            foreach (var item in processos)
            {
                item.Processo.Dispose();
            }
        }

        return solicitados > 0
            ? new ResultadoExecutorSessaoWindows(true, $"Fechamento normal solicitado para '{def.NomeExibicao}' ({solicitados} janela(s)).")
            : new ResultadoExecutorSessaoWindows(false, $"Não foi possível solicitar fechamento normal de '{def.NomeExibicao}' (sem janela principal; nenhum encerramento forçado foi executado).");
    }

    public ResultadoExecutorSessaoWindows ReiniciarAplicativoAutorizado(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoExecutavelLocal)
    {
        var preparacao = PrepararFechamentoParaReinicio(aplicativo, caminhoExecutavelLocal);
        if (preparacao.ResultadoImediato is not null)
        {
            return preparacao.ResultadoImediato;
        }

        var def = preparacao.Definicao!;
        var caminhoCanonico = preparacao.CaminhoCanonico!;
        var sidAtual = preparacao.SidAtual!;
        var sessaoAtual = preparacao.SessaoAtual;
        var retidos = preparacao.Retidos!;

        try
        {
            // 2. Aguardar saída normal com prazo antes de abrir nova instância.
            var inicioEspera = _ambiente.AgoraUtc;
            var todosSairam = VerificarTodosSairam(retidos);

            while (!todosSairam && (_ambiente.AgoraUtc - inicioEspera) < _prazoSaidaReinicio)
            {
                _ambiente.AguardarIntervalo(IntervaloPollingSaida);
                todosSairam = VerificarTodosSairam(retidos);
            }

            var resultadoPosEspera = ValidarPosEsperaReinicio(def, caminhoCanonico, sidAtual, sessaoAtual, retidos, todosSairam);
            if (resultadoPosEspera is not null)
            {
                return resultadoPosEspera;
            }
        }
        finally
        {
            DisporRetidos(retidos);
        }

        return AbrirAplicativoAutorizado(aplicativo, caminhoCanonico);
    }

    public async Task<ResultadoExecutorSessaoWindows> ReiniciarAplicativoAutorizadoAsync(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoExecutavelLocal,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var preparacao = PrepararFechamentoParaReinicio(aplicativo, caminhoExecutavelLocal);
        if (preparacao.ResultadoImediato is not null)
        {
            return preparacao.ResultadoImediato;
        }

        var def = preparacao.Definicao!;
        var caminhoCanonico = preparacao.CaminhoCanonico!;
        var sidAtual = preparacao.SidAtual!;
        var sessaoAtual = preparacao.SessaoAtual;
        var retidos = preparacao.Retidos!;

        try
        {
            // 2. Aguardar saída normal assincronamente com prazo antes de abrir nova instância.
            var inicioEspera = _ambiente.AgoraUtc;
            var todosSairam = VerificarTodosSairam(retidos);

            while (!todosSairam && (_ambiente.AgoraUtc - inicioEspera) < _prazoSaidaReinicio)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await _ambiente.AguardarIntervaloAsync(IntervaloPollingSaida, cancellationToken).ConfigureAwait(false);
                todosSairam = VerificarTodosSairam(retidos);
            }

            cancellationToken.ThrowIfCancellationRequested();

            var resultadoPosEspera = ValidarPosEsperaReinicio(def, caminhoCanonico, sidAtual, sessaoAtual, retidos, todosSairam);
            if (resultadoPosEspera is not null)
            {
                return resultadoPosEspera;
            }
        }
        catch (OperationCanceledException)
        {
            RemoverMarcacaoVoluntariaNaoSaidos(retidos);
            throw;
        }
        finally
        {
            DisporRetidos(retidos);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return AbrirAplicativoAutorizado(aplicativo, caminhoCanonico);
    }

    private (
        ResultadoExecutorSessaoWindows? ResultadoImediato,
        DefinicaoAplicativoAutorizado? Definicao,
        string? CaminhoCanonico,
        string? SidAtual,
        int SessaoAtual,
        List<(ChaveInstanciaProcesso Chave, IProcessoSistemaInspecionado Handle)>? Retidos)
        PrepararFechamentoParaReinicio(
            AplicativoSessaoAutorizado aplicativo,
            string? caminhoExecutavelLocal)
    {
        var def = CatalogoAplicativosAutorizados.ObterDefinicao(aplicativo);
        if (def is null)
        {
            return (new ResultadoExecutorSessaoWindows(false, "Aplicativo fora da lista previamente autorizada."), null, null, null, 0, null);
        }

        // 1. Validar destino ANTES de fechar qualquer instância em execução.
        var validacao = ValidadorExecutavelAutorizado.ValidarParaExecucao(aplicativo, caminhoExecutavelLocal, _sistemaArquivos);
        if (!validacao.Valido || validacao.CaminhoCanonico is null)
        {
            return (new ResultadoExecutorSessaoWindows(
                false,
                $"Reinício abortado antes de fechar '{def.NomeExibicao}': {validacao.MensagemErroPtBr}",
                Indisponivel: true), null, null, null, 0, null);
        }

        if (!TryObterContextoSessaoSegura(out var sidAtual, out var sessaoAtual, out var erroContexto))
        {
            return (new ResultadoExecutorSessaoWindows(false, erroContexto!, Indisponivel: true), null, null, null, 0, null);
        }

        var processos = EncontrarProcessosVerificados(def, validacao.CaminhoCanonico, sidAtual!, sessaoAtual);
        if (processos.Count == 0)
        {
            return (new ResultadoExecutorSessaoWindows(
                false,
                $"'{def.NomeExibicao}' não está em execução verificável na sessão; nenhuma nova instância foi iniciada."), null, null, null, 0, null);
        }

        var retidos = new List<(ChaveInstanciaProcesso Chave, IProcessoSistemaInspecionado Handle)>();
        var solicitados = 0;

        try
        {
            foreach (var item in processos)
            {
                var retido = item.Processo.ReterInstanciaParaMonitoramento();
                if (retido is null)
                {
                    DisporRetidos(retidos);
                    return (new ResultadoExecutorSessaoWindows(
                        false,
                        $"Não foi possível acompanhar a instância de '{def.NomeExibicao}' para confirmar saída segura; reinício recusado sem iniciar segunda instância."), null, null, null, 0, null);
                }

                retidos.Add((item.Chave, retido));

                if (item.Processo.PossuiJanelaPrincipal && item.Processo.SolicitarFechamentoNormal())
                {
                    solicitados++;
                }
            }
        }
        finally
        {
            foreach (var item in processos)
            {
                item.Processo.Dispose();
            }
        }

        if (solicitados == 0)
        {
            DisporRetidos(retidos);
            return (new ResultadoExecutorSessaoWindows(
                false,
                $"Não foi possível solicitar fechamento normal de '{def.NomeExibicao}' (sem janela principal; nenhuma segunda instância foi iniciada)."), null, null, null, 0, null);
        }

        lock (_trava)
        {
            foreach (var (chave, _) in retidos)
            {
                _fechamentosVoluntariosSolicitados.Add(chave);
            }
        }

        return (null, def, validacao.CaminhoCanonico, sidAtual, sessaoAtual, retidos);
    }

    private ResultadoExecutorSessaoWindows? ValidarPosEsperaReinicio(
        DefinicaoAplicativoAutorizado def,
        string caminhoCanonico,
        string sidAtual,
        int sessaoAtual,
        List<(ChaveInstanciaProcesso Chave, IProcessoSistemaInspecionado Handle)> retidos,
        bool todosSairam)
    {
        if (!todosSairam)
        {
            RemoverMarcacaoVoluntariaNaoSaidos(retidos);
            return new ResultadoExecutorSessaoWindows(
                false,
                $"'{def.NomeExibicao}' não encerrou dentro do prazo ({_prazoSaidaReinicio.TotalSeconds:0.#}s) ou o fechamento foi cancelado na janela; nenhuma segunda instância foi iniciada.");
        }

        // 3. Reconfirmar que nenhuma instância verificável do executável permanece aberta na sessão.
        var remanescentes = EncontrarProcessosVerificados(def, caminhoCanonico, sidAtual, sessaoAtual);
        var aindaAbertos = remanescentes.Count > 0;
        foreach (var rem in remanescentes)
        {
            rem.Processo.Dispose();
        }

        if (aindaAbertos)
        {
            return new ResultadoExecutorSessaoWindows(
                false,
                $"Ainda existe instância de '{def.NomeExibicao}' ativa na sessão; nenhuma segunda instância foi iniciada.");
        }

        return null;
    }

    public ResultadoExecutorSessaoWindows ListarProcessosAutorizados(
        IReadOnlyDictionary<AplicativoSessaoAutorizado, string?>? caminhosExecutaveisLocais = null)
    {
        if (!TryObterContextoSessaoSegura(out var sidAtual, out var sessaoAtual, out var erroContexto))
        {
            return new ResultadoExecutorSessaoWindows(false, erroContexto!, Indisponivel: true);
        }

        var saidas = ColetarSaidasProcessosRastreados();

        var caminhosValidados = new Dictionary<AplicativoSessaoAutorizado, (DefinicaoAplicativoAutorizado Def, string CaminhoCanonico)>();
        if (caminhosExecutaveisLocais is not null)
        {
            foreach (var (app, caminho) in caminhosExecutaveisLocais)
            {
                var def = CatalogoAplicativosAutorizados.ObterDefinicao(app);
                if (def is null || string.IsNullOrWhiteSpace(caminho))
                {
                    continue;
                }

                var validacao = ValidadorExecutavelAutorizado.ValidarParaExecucao(app, caminho, _sistemaArquivos);
                if (validacao.Valido && validacao.CaminhoCanonico is not null)
                {
                    caminhosValidados[app] = (def, validacao.CaminhoCanonico);
                }
            }
        }

        // Apps sem .exe configurado/validado na bandeja NÃO são "fechados": o estado deles é desconhecido.
        var naoVerificaveis = CatalogoAplicativosAutorizados.Todos
            .Select(d => d.Id)
            .Where(id => !caminhosValidados.ContainsKey(id))
            .ToArray();

        var encontrados = new List<ProcessoAutorizadoEmExecucao>();
        if (caminhosValidados.Count == 0)
        {
            return new ResultadoExecutorSessaoWindows(
                true,
                "Nenhum executável autorizado configurado localmente na bandeja (listagem por nome apenas recusada por segurança).",
                ProcessosAutorizados: encontrados,
                SaidasObservadas: saidas,
                AplicativosNaoVerificaveis: naoVerificaveis);
        }

        var todos = _ambiente.ListarProcessosSistema();
        try
        {
            foreach (var proc in todos)
            {
                try
                {
                    if (proc.HasExited)
                    {
                        continue;
                    }

                    if (!proc.TryObterSessaoId(out var sessaoProc) || sessaoProc <= 0 || sessaoProc != sessaoAtual)
                    {
                        continue;
                    }

                    if (!proc.TryObterSidProprietario(out var sidProc)
                        || !FabricaAclPipeWindows.SidsIguais(sidProc, sidAtual))
                    {
                        continue;
                    }

                    if (!proc.TryObterCaminhoCompleto(out var caminhoProc) || string.IsNullOrWhiteSpace(caminhoProc))
                    {
                        continue;
                    }

                    if (!proc.TryObterInicioUtc(out var inicioUtc))
                    {
                        continue;
                    }

                    DefinicaoAplicativoAutorizado? defCorrespondente = null;
                    foreach (var (_, item) in caminhosValidados)
                    {
                        var valProc = ValidadorExecutavelAutorizado.ValidarCaminhoProcessoEmExecucao(
                            item.Def.Id,
                            caminhoProc,
                            _sistemaArquivos);

                        if (valProc.Valido
                            && valProc.CaminhoCanonico is not null
                            && string.Equals(valProc.CaminhoCanonico, item.CaminhoCanonico, StringComparison.OrdinalIgnoreCase))
                        {
                            defCorrespondente = item.Def;
                            break;
                        }
                    }

                    if (defCorrespondente is null)
                    {
                        continue;
                    }

                    var chave = new ChaveInstanciaProcesso(defCorrespondente.Id, proc.ProcessId, inicioUtc);
                    lock (_trava)
                    {
                        if (!_rastreados.ContainsKey(chave))
                        {
                            var retido = proc.ReterInstanciaParaMonitoramento();
                            if (retido is not null)
                            {
                                _rastreados[chave] = retido;
                            }
                        }
                    }

                    encontrados.Add(new ProcessoAutorizadoEmExecucao(
                        Aplicativo: defCorrespondente.Id,
                        ProcessId: proc.ProcessId,
                        NomeProcesso: proc.NomeProcesso,
                        Respondendo: proc.Respondendo,
                        CpuPercentual: null,
                        RamMb: proc.RamMb,
                        GpuPercentual: null,
                        Observacao: "Identidade verificada (caminho canônico, SID proprietário, sessão e instância); RAM medida."));
                }
                catch
                {
                    // Incerteza recusada: processo encerrado ou acesso restrito durante a inspeção.
                }
            }
        }
        finally
        {
            foreach (var proc in todos)
            {
                proc.Dispose();
            }
        }

        return new ResultadoExecutorSessaoWindows(
            true,
            $"Processos autorizados verificados na sessão ({encontrados.Count}).",
            ProcessosAutorizados: encontrados,
            SaidasObservadas: saidas,
            AplicativosNaoVerificaveis: naoVerificaveis);
    }

    private List<EvidenciaSaidaProcessoAutorizado> ColetarSaidasProcessosRastreados()
    {
        var saidas = new List<EvidenciaSaidaProcessoAutorizado>();
        var agora = _ambiente.AgoraUtc;
        var desligando = _ambiente.ReinicioOuDesligamentoEmAndamento();

        lock (_trava)
        {
            foreach (var chave in _rastreados.Keys.ToArray())
            {
                var proc = _rastreados[chave];
                bool saiu;
                try
                {
                    saiu = proc.HasExited;
                }
                catch
                {
                    // Incerteza sobre estado de saída -> não classificar como queda.
                    _rastreados.Remove(chave);
                    _fechamentosVoluntariosSolicitados.Remove(chave);
                    proc.Dispose();
                    saidas.Add(new EvidenciaSaidaProcessoAutorizado(
                        chave.Aplicativo,
                        chave.ProcessId,
                        CausaSaidaProcessoAutorizado.Desconhecida,
                        null,
                        agora,
                        "Saída observada sem confirmação determinística de causa (incerteza recusada)."));
                    continue;
                }

                if (!saiu)
                {
                    continue;
                }

                var foiVoluntarioBandeja = _fechamentosVoluntariosSolicitados.Remove(chave);
                _rastreados.Remove(chave);

                int? codigoSaida = proc.TryObterCodigoSaida(out var codigo) ? codigo : null;
                proc.Dispose();

                CausaSaidaProcessoAutorizado causa;
                string resumo;

                if (foiVoluntarioBandeja)
                {
                    causa = CausaSaidaProcessoAutorizado.FechamentoNormalVoluntario;
                    resumo = "Fechamento normal solicitado pela bandeja Windows.";
                }
                else if (desligando || (codigoSaida.HasValue && unchecked((uint)codigoSaida.Value) == CodigoDbgTerminateProcess))
                {
                    causa = CausaSaidaProcessoAutorizado.Desconhecida;
                    resumo = "Encerramento durante logoff/desligamento ou sem evidência positiva de queda.";
                }
                else if (codigoSaida == 0)
                {
                    causa = CausaSaidaProcessoAutorizado.FechamentoNormalVoluntario;
                    resumo = "Fechamento local normal (código de saída 0).";
                }
                else if (codigoSaida.HasValue && EhCodigoSaidaDeFalhaFatal(codigoSaida.Value))
                {
                    causa = CausaSaidaProcessoAutorizado.QuedaInesperada;
                    resumo = $"Evidência positiva de queda inesperada (NTSTATUS de erro 0x{unchecked((uint)codigoSaida.Value):X8}).";
                }
                else
                {
                    causa = CausaSaidaProcessoAutorizado.Desconhecida;
                    resumo = "Código de saída indisponível ou indeterminado; queda não presumida.";
                }

                saidas.Add(new EvidenciaSaidaProcessoAutorizado(
                    chave.Aplicativo,
                    chave.ProcessId,
                    causa,
                    codigoSaida,
                    agora,
                    resumo));
            }
        }

        return saidas;
    }

    /// <summary>
    /// Somente códigos NTSTATUS de erro (>= 0xC0000000), exceto Ctrl+C (0xC000013A), indicam queda.
    /// Código 1 (End task/taskkill), 259 e demais valores são indeterminados: nunca reabrem.
    /// </summary>
    public static bool EhCodigoSaidaDeFalhaFatal(int codigoSaida)
    {
        var valor = unchecked((uint)codigoSaida);
        return valor >= LimiteNtstatusErro && valor != CodigoControlCExit && valor != CodigoDbgTerminateProcess;
    }

    private List<(ChaveInstanciaProcesso Chave, IProcessoSistemaInspecionado Processo)> EncontrarProcessosVerificados(
        DefinicaoAplicativoAutorizado def,
        string caminhoCanonicoAutorizado,
        string sidAtual,
        int sessaoAtual)
    {
        var verificados = new List<(ChaveInstanciaProcesso, IProcessoSistemaInspecionado)>();
        var todos = _ambiente.ListarProcessosSistema();

        foreach (var proc in todos)
        {
            var manter = false;
            try
            {
                if (proc.HasExited)
                {
                    continue;
                }

                if (!proc.TryObterSessaoId(out var sessaoProc) || sessaoProc <= 0 || sessaoProc != sessaoAtual)
                {
                    continue;
                }

                if (!proc.TryObterSidProprietario(out var sidProc)
                    || !FabricaAclPipeWindows.SidsIguais(sidProc, sidAtual))
                {
                    continue;
                }

                if (!proc.TryObterCaminhoCompleto(out var caminhoProc) || string.IsNullOrWhiteSpace(caminhoProc))
                {
                    continue;
                }

                var valProc = ValidadorExecutavelAutorizado.ValidarCaminhoProcessoEmExecucao(
                    def.Id,
                    caminhoProc,
                    _sistemaArquivos);

                if (!valProc.Valido
                    || valProc.CaminhoCanonico is null
                    || !string.Equals(valProc.CaminhoCanonico, caminhoCanonicoAutorizado, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!proc.TryObterInicioUtc(out var inicioUtc))
                {
                    continue;
                }

                manter = true;
                verificados.Add((new ChaveInstanciaProcesso(def.Id, proc.ProcessId, inicioUtc), proc));
            }
            catch
            {
                // Incerteza recusada.
            }
            finally
            {
                if (!manter)
                {
                    proc.Dispose();
                }
            }
        }

        return verificados;
    }

    private bool TryObterContextoSessaoSegura(out string? sidAtual, out int sessaoAtual, out string? erro)
    {
        sidAtual = _ambiente.ObterSidProprietarioAtual();
        sessaoAtual = _ambiente.ObterSessaoAtualId();

        if (string.IsNullOrWhiteSpace(sidAtual))
        {
            erro = "Incerteza recusada: não foi possível verificar o SID do proprietário da sessão atual.";
            return false;
        }

        if (sessaoAtual <= 0)
        {
            erro = "Incerteza recusada: sessão Windows não é interativa (SessionId <= 0).";
            return false;
        }

        erro = null;
        return true;
    }

    private static bool VerificarTodosSairam(List<(ChaveInstanciaProcesso Chave, IProcessoSistemaInspecionado Handle)> retidos)
    {
        foreach (var (_, handle) in retidos)
        {
            try
            {
                if (!handle.HasExited)
                {
                    return false;
                }
            }
            catch
            {
                return false;
            }
        }

        return true;
    }

    private void RemoverMarcacaoVoluntariaNaoSaidos(List<(ChaveInstanciaProcesso Chave, IProcessoSistemaInspecionado Handle)> retidos)
    {
        lock (_trava)
        {
            foreach (var (chave, handle) in retidos)
            {
                try
                {
                    if (!handle.HasExited)
                    {
                        _fechamentosVoluntariosSolicitados.Remove(chave);
                    }
                }
                catch
                {
                    _fechamentosVoluntariosSolicitados.Remove(chave);
                }
            }
        }
    }

    private static void DisporRetidos(List<(ChaveInstanciaProcesso Chave, IProcessoSistemaInspecionado Handle)> retidos)
    {
        foreach (var (_, handle) in retidos)
        {
            handle.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_trava)
        {
            foreach (var proc in _rastreados.Values)
            {
                proc.Dispose();
            }

            _rastreados.Clear();
            _fechamentosVoluntariosSolicitados.Clear();
        }
    }
}

/// <summary>
/// Fachada estática compatível para execução de processos autorizados em produção.
/// </summary>
public static class ExecutorProcessosAutorizadosWindows
{
    private static readonly ExecutorProcessosAutorizadosInstancia Padrao = new();

    public static ResultadoExecutorSessaoWindows AbrirAplicativoAutorizado(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoExecutavelLocal)
        => Padrao.AbrirAplicativoAutorizado(aplicativo, caminhoExecutavelLocal);

    public static ResultadoExecutorSessaoWindows FecharAplicativoAutorizadoNormal(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoExecutavelLocal = null)
        => Padrao.FecharAplicativoAutorizadoNormal(aplicativo, caminhoExecutavelLocal);

    public static ResultadoExecutorSessaoWindows ReiniciarAplicativoAutorizado(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoExecutavelLocal)
        => Padrao.ReiniciarAplicativoAutorizado(aplicativo, caminhoExecutavelLocal);

    public static Task<ResultadoExecutorSessaoWindows> ReiniciarAplicativoAutorizadoAsync(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoExecutavelLocal,
        CancellationToken cancellationToken)
        => Padrao.ReiniciarAplicativoAutorizadoAsync(aplicativo, caminhoExecutavelLocal, cancellationToken);

    public static ResultadoExecutorSessaoWindows ListarProcessosAutorizados(
        IReadOnlyDictionary<AplicativoSessaoAutorizado, string?>? caminhosExecutaveisLocais = null)
        => Padrao.ListarProcessosAutorizados(caminhosExecutaveisLocais);
}

internal sealed class AmbienteProcessosWindowsReal : IAmbienteProcessosWindows
{
    public static readonly AmbienteProcessosWindowsReal Instancia = new();

    public DateTimeOffset AgoraUtc => DateTimeOffset.UtcNow;

    public string? ObterSidProprietarioAtual()
    {
        try
        {
            using var identidade = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            return identidade.User?.Value;
        }
        catch
        {
            return null;
        }
    }

    public int ObterSessaoAtualId()
    {
        try
        {
            using var atual = Process.GetCurrentProcess();
            return atual.SessionId;
        }
        catch
        {
            return -1;
        }
    }

    public bool ReinicioOuDesligamentoEmAndamento()
    {
        SinalEncerramentoSessaoWindows.Instancia.IniciarAssinatura();
        return SinalEncerramentoSessaoWindows.Instancia.EmAndamento(AgoraUtc);
    }

    public void AguardarIntervalo(TimeSpan intervalo)
    {
        if (intervalo > TimeSpan.Zero)
        {
            Thread.Sleep(intervalo);
        }
    }

    public Task AguardarIntervaloAsync(TimeSpan intervalo, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return intervalo > TimeSpan.Zero
            ? Task.Delay(intervalo, cancellationToken)
            : Task.CompletedTask;
    }

    public IReadOnlyList<IProcessoSistemaInspecionado> ListarProcessosSistema()
    {
        var processos = Process.GetProcesses();
        var lista = new List<IProcessoSistemaInspecionado>(processos.Length);
        foreach (var proc in processos)
        {
            lista.Add(new ProcessoSistemaReal(proc));
        }

        return lista;
    }

    public bool IniciarProcessoSemShell(string caminhoExeCanonico, string diretorioTrabalho, out int processId, out string? erro)
    {
        processId = 0;
        erro = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = caminhoExeCanonico,
                Arguments = string.Empty,
                WorkingDirectory = diretorioTrabalho,
                UseShellExecute = false,
                CreateNoWindow = false
            };

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                erro = "O sistema operacional não retornou identificador de processo.";
                return false;
            }

            processId = proc.Id;
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            erro = ex.Message;
            return false;
        }
    }
}

internal sealed class ProcessoSistemaReal : IProcessoSistemaInspecionado
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x00100000;
    private const uint TokenQuery = 0x0008;
    private const uint WaitObject0 = 0x00000000;

    private readonly Process _processo;
    private SafeProcessHandle? _handle;
    private bool _disposed;

    public ProcessoSistemaReal(Process processo)
    {
        _processo = processo;
        ProcessId = processo.Id;
        NomeProcesso = SafeLerNome(processo);
        _handle = OpenProcess(ProcessQueryLimitedInformation | Synchronize, false, (uint)ProcessId);
        if (_handle.IsInvalid)
        {
            _handle.Dispose();
            _handle = null;
        }
    }

    public int ProcessId { get; }
    public string NomeProcesso { get; }

    public bool Respondendo
    {
        get
        {
            try { return _processo.Responding; }
            catch { return false; }
        }
    }

    public double? RamMb
    {
        get
        {
            try { return Math.Round(_processo.WorkingSet64 / (1024.0 * 1024.0), 1); }
            catch { return null; }
        }
    }

    public bool PossuiJanelaPrincipal
    {
        get
        {
            try { return _processo.MainWindowHandle != IntPtr.Zero; }
            catch { return false; }
        }
    }

    public bool HasExited
    {
        get
        {
            if (_handle is not null && !_handle.IsInvalid && !_handle.IsClosed)
            {
                return WaitForSingleObject(_handle, 0) == WaitObject0;
            }

            return _processo.HasExited;
        }
    }

    public bool TryObterCaminhoCompleto(out string? caminhoCompleto)
    {
        caminhoCompleto = null;
        if (_handle is null || _handle.IsInvalid || _handle.IsClosed)
        {
            return false;
        }

        var buffer = new char[1024];
        var size = (uint)buffer.Length;
        if (!QueryFullProcessImageNameW(_handle, 0, buffer, ref size) || size == 0)
        {
            return false;
        }

        caminhoCompleto = new string(buffer, 0, (int)size);
        return true;
    }

    public bool TryObterSidProprietario(out string? sidProprietario)
    {
        sidProprietario = null;
        if (_handle is null || _handle.IsInvalid || _handle.IsClosed)
        {
            return false;
        }

        if (!NativosEnergiaWindows.OpenProcessToken(_handle, TokenQuery, out var tokenHandle))
        {
            return false;
        }

        using (tokenHandle)
        {
            _ = GetTokenInformation(tokenHandle, 1 /* TokenUser */, IntPtr.Zero, 0, out var tamanho);
            if (tamanho == 0)
            {
                return false;
            }

            var buffer = Marshal.AllocHGlobal((int)tamanho);
            try
            {
                if (!GetTokenInformation(tokenHandle, 1, buffer, tamanho, out _))
                {
                    return false;
                }

                var sidPtr = Marshal.ReadIntPtr(buffer);
                if (sidPtr == IntPtr.Zero)
                {
                    return false;
                }

                sidProprietario = new SecurityIdentifier(sidPtr).Value;
                return !string.IsNullOrWhiteSpace(sidProprietario);
            }
            catch
            {
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    public bool TryObterSessaoId(out int sessaoId)
    {
        sessaoId = -1;
        if (!ProcessIdToSessionId((uint)ProcessId, out var sid))
        {
            return false;
        }

        sessaoId = unchecked((int)sid);
        return true;
    }

    public bool TryObterInicioUtc(out DateTimeOffset inicioUtc)
    {
        inicioUtc = default;
        if (_handle is null || _handle.IsInvalid || _handle.IsClosed)
        {
            return false;
        }

        if (!GetProcessTimes(_handle, out var creation, out _, out _, out _))
        {
            return false;
        }

        var fileTime = ((long)creation.dwHighDateTime << 32) | (uint)creation.dwLowDateTime;
        inicioUtc = DateTimeOffset.FromFileTime(fileTime).ToUniversalTime();
        return true;
    }

    public bool TryObterCodigoSaida(out int codigoSaida)
    {
        codigoSaida = 0;
        if (_handle is null || _handle.IsInvalid || _handle.IsClosed)
        {
            return false;
        }

        if (!GetExitCodeProcess(_handle, out var raw))
        {
            return false;
        }

        codigoSaida = unchecked((int)raw);
        return true;
    }

    public bool SolicitarFechamentoNormal()
    {
        try
        {
            return _processo.MainWindowHandle != IntPtr.Zero && _processo.CloseMainWindow();
        }
        catch
        {
            return false;
        }
    }

    public IProcessoSistemaInspecionado? ReterInstanciaParaMonitoramento()
    {
        if (_handle is null || _handle.IsInvalid || _handle.IsClosed)
        {
            return null;
        }

        try
        {
            var procCopia = Process.GetProcessById(ProcessId);
            var retido = new ProcessoSistemaReal(procCopia);
            if (retido._handle is null
                || !TryObterInicioUtc(out var inicioOrig)
                || !retido.TryObterInicioUtc(out var inicioNovo)
                || inicioOrig != inicioNovo)
            {
                retido.Dispose();
                return null;
            }

            return retido;
        }
        catch
        {
            return null;
        }
    }

    private static string SafeLerNome(Process proc)
    {
        try { return proc.ProcessName; }
        catch { return string.Empty; }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _handle?.Dispose();
        _handle = null;
        _processo.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeProcessHandle OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(
        SafeProcessHandle hProcess,
        out FileTime lpCreationTime,
        out FileTime lpExitTime,
        out FileTime lpKernelTime,
        out FileTime lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WaitForSingleObject(SafeProcessHandle hHandle, uint dwMilliseconds);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        SafeAccessTokenHandle tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);
}

/// <summary>
/// Sinal de encerramento de sessão do Windows (logoff/desligamento/reinício) recebido pela bandeja via
/// SystemEvents.SessionEnding/SessionEnded. Saídas de processos observadas durante o encerramento nunca são quedas.
/// Se o logoff for cancelado, o sinal expira após a janela de validade.
/// </summary>
public sealed class SinalEncerramentoSessaoWindows
{
    public static readonly TimeSpan JanelaValidade = TimeSpan.FromMinutes(2);
    public static readonly SinalEncerramentoSessaoWindows Instancia = new();

    private readonly object _trava = new();
    private DateTimeOffset? _registradoEmUtc;
    private bool _assinado;

    public void Registrar(DateTimeOffset agoraUtc)
    {
        lock (_trava)
        {
            _registradoEmUtc = agoraUtc;
        }
    }

    public bool EmAndamento(DateTimeOffset agoraUtc)
    {
        lock (_trava)
        {
            return _registradoEmUtc is { } t && (agoraUtc - t) <= JanelaValidade;
        }
    }

    /// <summary>Assina os eventos reais do Windows (idempotente).</summary>
    public void IniciarAssinatura()
    {
        lock (_trava)
        {
            if (_assinado)
            {
                return;
            }

            _assinado = true;
        }

        try
        {
            Microsoft.Win32.SystemEvents.SessionEnding += (_, _) => Registrar(DateTimeOffset.UtcNow);
            Microsoft.Win32.SystemEvents.SessionEnded += (_, _) => Registrar(DateTimeOffset.UtcNow);
        }
        catch
        {
            // Sem assinatura, a classificação segue conservadora: apenas NTSTATUS de erro contam como queda.
        }
    }
}
