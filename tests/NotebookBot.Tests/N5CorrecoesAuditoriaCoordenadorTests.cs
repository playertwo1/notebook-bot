using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;
using NotebookBot.Service;
using NotebookBot.Service.Aplicativos;
using NotebookBot.Tray;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// Regressões das correções da auditoria CP5 (decisões do coordenador): restauração uma vez por boot, tolerância e
/// estado "Disparando" de agendamentos, evidência de queda por NTSTATUS, saídas não drenadas por consultas, bloqueio
/// fail-closed, "não configurado" distinto de "fechado", alerta de sessão uma vez, confirmação crítica para
/// "confirmacao off", expiração da marca voluntária, replay/idade no IPC da bandeja, log de rejeição por allowlist e
/// fila sequencial do canal IPC. Nenhum teste abre/lista/fecha processo real nem toca energia, tela, rede ou OpenUsage.
/// </summary>
public sealed class N5CorrecoesAuditoriaCoordenadorTests
{
    private const string SidDono = "S-1-5-21-1000000001-2000000002-3000000003-1001";
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Boot1 = new(2026, 12, 13, 8, 0, 0, TimeSpan.Zero);

    // ------------------------------------------------------------------ restauração uma vez por boot

    [Fact]
    public async Task Item1_ReinicioSoDoServico_NoMesmoBoot_NaoReabreNadaENaoMexeEmFechamentosVoluntarios()
    {
        using var ctx = new Contexto();
        ctx.Gerenciador.DefinirPoliticaAplicativo("t3code", iniciarComWindows: true);

        await ctx.Worker.ExecutarRestauracaoInicialAsync(CancellationToken.None);
        Assert.Equal([AplicativoSessaoAutorizado.T3Code], ctx.Processos.Aberturas);

        // Fechamento voluntário DO BOOT ATUAL feito depois da restauração.
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(30));
        Assert.True((await ctx.Gerenciador.FecharAplicativoAsync("claude", confirmacaoRecenteValida: true)).Sucesso);

        // "Reinício do serviço": novos objetos sobre o mesmo estado em disco e o MESMO boot.
        var processos2 = new ProcessosControlavel();
        var (_, worker2) = ctx.NovoGerenciadorEWorker(processos2);
        await worker2.ExecutarRestauracaoInicialAsync(CancellationToken.None);
        await worker2.ExecutarCicloAsync(CancellationToken.None);

        Assert.Empty(processos2.Aberturas);
        Assert.Contains(AplicativoSessaoAutorizado.Claude, ctx.Repositorio.CarregarOuCriarPadrao().FechamentosVoluntariosRecentes);
    }

    [Fact]
    public async Task Item1_BootNovo_RestauraUmaVez_LimpaMarcasAnterioresEMantemAsDoBootAtual()
    {
        using var ctx = new Contexto();
        ctx.Gerenciador.DefinirPoliticaAplicativo("t3code", iniciarComWindows: true);
        ctx.Gerenciador.DefinirPoliticaAplicativo("orca", restaurarAposReinicio: true);
        await ctx.Worker.ExecutarRestauracaoInicialAsync(CancellationToken.None);
        Assert.Equal(2, ctx.Processos.Aberturas.Count);

        // Fechamento voluntário do boot 1 (será anterior ao boot 2).
        Assert.True((await ctx.Gerenciador.FecharAplicativoAsync("t3code", confirmacaoRecenteValida: true)).Sucesso);

        // Boot 2, um dia depois.
        ctx.Relogio.Avancar(TimeSpan.FromDays(1));
        ctx.Boot.Inicio = Boot1.AddDays(1);
        var processos2 = new ProcessosControlavel();
        var (gerenciador2, worker2) = ctx.NovoGerenciadorEWorker(processos2);

        await worker2.ExecutarRestauracaoInicialAsync(CancellationToken.None);
        Assert.Equal(2, processos2.Aberturas.Count);
        Assert.Contains(AplicativoSessaoAutorizado.T3Code, processos2.Aberturas); // marca antiga limpa -> restaurado
        Assert.Empty(ctx.Repositorio.CarregarOuCriarPadrao().FechamentosVoluntariosRecentes);

        // Segunda tentativa no mesmo boot: nada.
        await worker2.ExecutarRestauracaoInicialAsync(CancellationToken.None);
        await worker2.ExecutarCicloAsync(CancellationToken.None);
        Assert.Equal(2, processos2.Aberturas.Count);
        Assert.Equal(2, ctx.Textos().Count(t => t.Contains("Restauração pós-reinício concluída")));
        Assert.NotNull(gerenciador2.ObterEstadoAtual().UltimoBootRestauradoUtc);
    }

    [Fact]
    public async Task Item1_BandejaAusenteNoBoot_RestauraQuandoASessaoVolta_ComUmaUnicaNotificacao()
    {
        using var ctx = new Contexto();
        ctx.Gerenciador.DefinirPoliticaAplicativo("claude", iniciarComWindows: true);
        ctx.Processos.SessaoDisponivel = false;

        for (var i = 0; i < 4; i++)
        {
            await ctx.Worker.ExecutarCicloAsync(CancellationToken.None);
            ctx.Relogio.Avancar(TimeSpan.FromSeconds(15));
        }

        Assert.Empty(ctx.Processos.Aberturas);
        Assert.Null(ctx.Repositorio.CarregarOuCriarPadrao().UltimoBootRestauradoUtc);
        Assert.DoesNotContain(ctx.Textos(), t => t.Contains("Restauração pós-reinício"));

        ctx.Processos.SessaoDisponivel = true;
        await ctx.Worker.ExecutarCicloAsync(CancellationToken.None);
        await ctx.Worker.ExecutarCicloAsync(CancellationToken.None);

        Assert.Equal([AplicativoSessaoAutorizado.Claude], ctx.Processos.Aberturas);
        Assert.Single(ctx.Textos(), t => t.Contains("Restauração pós-reinício concluída"));
        Assert.NotNull(ctx.Repositorio.CarregarOuCriarPadrao().UltimoBootRestauradoUtc);
    }

    // ------------------------------------------------------------------ agendamentos

    [Fact]
    public async Task Item2_AgendamentoVencidoHa2Horas_NaoDisparaEAvisaUmaVez_Vencido2MinDispara()
    {
        using var ctx = new Contexto();
        await ctx.Worker.ExecutarRestauracaoInicialAsync(CancellationToken.None); // sem política: marca o boot

        var (_, antigo) = ctx.Gerenciador.AgendarAplicativoEm("claude", TipoAcaoAgendamentoAplicativo.Abrir, TimeSpan.FromMinutes(10));
        var (_, recente) = ctx.Gerenciador.AgendarAplicativoEm("orca", TipoAcaoAgendamentoAplicativo.Abrir, TimeSpan.FromMinutes(128));
        Assert.NotNull(antigo);
        Assert.NotNull(recente);

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(130)); // claude venceu há 2 h; orca há 2 min
        await ctx.Worker.ExecutarCicloAsync(CancellationToken.None);
        await ctx.Worker.ExecutarCicloAsync(CancellationToken.None);

        Assert.Equal([AplicativoSessaoAutorizado.Orca], ctx.Processos.Aberturas);
        var estado = ctx.Repositorio.CarregarOuCriarPadrao();
        var ag = estado.Agendamentos.Single(a => a.Id == antigo!.Id);
        Assert.True(ag.NaoExecutadoPorAtraso);
        Assert.True(ag.Executado);
        Assert.Single(ctx.Textos(), t => t.Contains("NÃO executado por atraso"));
    }

    [Fact]
    public async Task Item2_FalhaTransitoriaMantemPendente_ExecutaNaVolta_EAvisaAtrasoSeEstourarATolerancia()
    {
        using var ctx = new Contexto();
        await ctx.Worker.ExecutarRestauracaoInicialAsync(CancellationToken.None);

        var (_, ag1) = ctx.Gerenciador.AgendarAplicativoEm("claude", TipoAcaoAgendamentoAplicativo.Abrir, TimeSpan.FromMinutes(1));
        var (_, ag2) = ctx.Gerenciador.AgendarAplicativoEm("orca", TipoAcaoAgendamentoAplicativo.Abrir, TimeSpan.FromMinutes(1));
        ctx.Processos.SessaoDisponivel = false;
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));

        await ctx.Worker.ExecutarCicloAsync(CancellationToken.None);
        Assert.All(ctx.Repositorio.CarregarOuCriarPadrao().Agendamentos, a => Assert.False(a.Executado));

        // Sessão volta dentro da tolerância: ambos executam.
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(2));
        ctx.Processos.SessaoDisponivel = true;
        await ctx.Worker.ExecutarCicloAsync(CancellationToken.None);
        Assert.Equal(2, ctx.Processos.Aberturas.Count);
        Assert.All(ctx.Repositorio.CarregarOuCriarPadrao().Agendamentos, a => Assert.True(a.Executado && !a.NaoExecutadoPorAtraso));

        // Novo agendamento cuja falha transitória passa da tolerância -> não executado por atraso (aviso único).
        var (_, ag3) = ctx.Gerenciador.AgendarAplicativoEm("lumen", TipoAcaoAgendamentoAplicativo.Abrir, TimeSpan.FromMinutes(1));
        ctx.Processos.SessaoDisponivel = false;
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        await ctx.Worker.ExecutarCicloAsync(CancellationToken.None);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(6));
        await ctx.Worker.ExecutarCicloAsync(CancellationToken.None);
        ctx.Processos.SessaoDisponivel = true;
        await ctx.Worker.ExecutarCicloAsync(CancellationToken.None);

        Assert.Equal(2, ctx.Processos.Aberturas.Count);
        Assert.True(ctx.Repositorio.CarregarOuCriarPadrao().Agendamentos.Single(a => a.Id == ag3!.Id).NaoExecutadoPorAtraso);
        Assert.Single(ctx.Textos(), t => t.Contains("NÃO executado por atraso") && t.Contains("Última falha"));
        Assert.NotNull(ag1);
        Assert.NotNull(ag2);
    }

    [Fact]
    public async Task Item12_AgendamentoDisparando_PersistidoAntesDaAcao_NaoReexecutaAposQuedaEViraInterrompido()
    {
        using var ctx = new Contexto();
        await ctx.Worker.ExecutarRestauracaoInicialAsync(CancellationToken.None);
        var (_, ag) = ctx.Gerenciador.AgendarAplicativoEm("claude", TipoAcaoAgendamentoAplicativo.Abrir, TimeSpan.FromMinutes(1));
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));

        // O estado "Disparando" já está gravado quando a ação é chamada; simula queda do serviço na ação.
        var disparandoVisto = false;
        ctx.Processos.AoAbrir = _ =>
        {
            disparandoVisto = ctx.Repositorio.CarregarOuCriarPadrao().Agendamentos.Single(a => a.Id == ag!.Id).Disparando;
            throw new InvalidOperationException("queda simulada do serviço no meio da ação");
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.Gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync());
        Assert.True(disparandoVisto);

        // Serviço sobe de novo: não reexecuta, vira Interrompido e avisa o dono.
        var processos2 = new ProcessosControlavel();
        var (gerenciador2, worker2) = ctx.NovoGerenciadorEWorker(processos2);
        await worker2.ExecutarVerificacaoAgendamentosInterrompidosAsync(CancellationToken.None);
        await worker2.ExecutarCicloAsync(CancellationToken.None);

        Assert.Empty(processos2.Aberturas);
        var estado = gerenciador2.ObterEstadoAtual().Agendamentos.Single(a => a.Id == ag!.Id);
        Assert.True(estado.Interrompido);
        Assert.False(estado.Disparando);
        Assert.Single(ctx.Textos(), t => t.Contains("INTERROMPIDO"));
    }

    // ------------------------------------------------------------------ fail-closed (provedor e gerenciador de processos reais)

    [Fact]
    public async Task Item5_SessaoIndisponivel_BloqueiaFecharEReiniciar_ComProvedorEGerenciadorReais()
    {
        using var ctx = new Contexto();
        var sessao = new SessaoIpcFalsa { Disponivel = false };
        var gp = new GerenciadorProcessosServico(sessao.EnviarAsync, ctx.Relogio);
        var gerenciador = new GerenciadorAplicativosEAgentes(
            ctx.Repositorio, gp, new ProvedorAgentesLocal(gp), new CotasVazias(), ctx.Relogio, ctx.Boot);

        var fechar = await gerenciador.FecharAplicativoAsync("claude", confirmacaoRecenteValida: true);
        var reiniciar = await gerenciador.ReiniciarAplicativoAsync("claude", confirmacaoRecenteValida: true);
        var fecharOpenUsage = await gerenciador.FecharAplicativoAsync("openusage", confirmacaoRecenteValida: true);

        Assert.False(fechar.Sucesso);
        Assert.True(fechar.BloqueadoPorSeguranca);
        Assert.False(reiniciar.Sucesso);
        Assert.True(reiniciar.BloqueadoPorSeguranca);
        Assert.False(fecharOpenUsage.Sucesso);
        Assert.DoesNotContain(sessao.Comandos, c => c.Acao is TipoAcaoSessao.FecharAplicativoAutorizado or TipoAcaoSessao.ReiniciarAplicativoAutorizado);

        // Sessão volta com o app em execução e sem integração de tarefas: continua bloqueado (estado desconhecido).
        sessao.Disponivel = true;
        sessao.Processos = [new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Claude, 1, "Claude", true, null, 100, null)];
        var desconhecido = await gerenciador.FecharAplicativoAsync("claude", confirmacaoRecenteValida: true);
        Assert.False(desconhecido.Sucesso);
        Assert.DoesNotContain(sessao.Comandos, c => c.Acao == TipoAcaoSessao.FecharAplicativoAutorizado);
    }

    [Fact]
    public async Task Item5_SemResposta_BloqueiaFechamentoAgendado_MasConfirmacaoManualExplicitaFecha()
    {
        using var ctx = new Contexto();
        var sessao = new SessaoIpcFalsa
        {
            Processos = [new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.OpenUsage, 7, "OpenUsage", false, null, 90, null)]
        };
        var gp = new GerenciadorProcessosServico(sessao.EnviarAsync, ctx.Relogio);
        var agentes = new AgenteFixo(EstadoTarefaAgente.SemResposta);
        var gerenciador = new GerenciadorAplicativosEAgentes(ctx.Repositorio, gp, agentes, new CotasVazias(), ctx.Relogio, ctx.Boot);

        var (_, ag) = gerenciador.AgendarAplicativoEm("openusage", TipoAcaoAgendamentoAplicativo.Fechar, TimeSpan.FromMinutes(1));
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        Assert.True(gerenciador.ConfirmarAgendamentoRecente(ag!.Id).Sucesso);
        var alertas = await gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();

        Assert.Contains(alertas, a => a.Codigo == "agendamento_fechamento_bloqueado");
        Assert.DoesNotContain(sessao.Comandos, c => c.Acao == TipoAcaoSessao.FecharAplicativoAutorizado);

        var manual = await gerenciador.FecharAplicativoAsync("openusage", confirmacaoRecenteValida: true);
        Assert.True(manual.Sucesso);
        Assert.Contains(sessao.Comandos, c => c.Acao == TipoAcaoSessao.FecharAplicativoAutorizado);
    }

    // ------------------------------------------------------------------ evidência de queda

    [Theory]
    [InlineData(1, CausaSaidaProcessoAutorizado.Desconhecida)]
    [InlineData(2, CausaSaidaProcessoAutorizado.Desconhecida)]
    [InlineData(unchecked((int)0xC0000005), CausaSaidaProcessoAutorizado.QuedaInesperada)]
    [InlineData(unchecked((int)0xC0000409), CausaSaidaProcessoAutorizado.QuedaInesperada)]
    [InlineData(unchecked((int)0xC000013A), CausaSaidaProcessoAutorizado.Desconhecida)]
    [InlineData(unchecked((int)0x40010004), CausaSaidaProcessoAutorizado.Desconhecida)]
    [InlineData(0, CausaSaidaProcessoAutorizado.FechamentoNormalVoluntario)]
    public void Item3_ClassificacaoDeSaida_SoNtstatusDeErroContaComoQueda(int codigo, CausaSaidaProcessoAutorizado esperado)
    {
        var (executor, ambiente, proc, mapa) = CriarExecutorComUmProcesso(AplicativoSessaoAutorizado.Orca, @"C:\Apps\Orca\Orca.exe");
        using var _ = executor;
        Assert.Single(executor.ListarProcessosAutorizados(mapa).ProcessosAutorizados!);

        proc.EncerrarComCodigo(codigo);
        ambiente.Processos.Clear();
        var saida = Assert.Single(executor.ListarProcessosAutorizados(mapa).SaidasObservadas!);
        Assert.Equal(esperado, saida.Causa);
    }

    [Fact]
    public async Task Item3_SaidaDuranteEncerramentoDeSessao_NuncaEQueda_ECodigo1NaoReabre()
    {
        var (executor, ambiente, proc, mapa) = CriarExecutorComUmProcesso(AplicativoSessaoAutorizado.Orca, @"C:\Apps\Orca\Orca.exe");
        using var _ = executor;
        executor.ListarProcessosAutorizados(mapa);

        // Windows sinaliza logoff/desligamento: o app sai com 0xC0000005 durante o encerramento -> não é queda.
        ambiente.Encerrando = true;
        proc.EncerrarComCodigo(unchecked((int)0xC0000005));
        ambiente.Processos.Clear();
        var saida = Assert.Single(executor.ListarProcessosAutorizados(mapa).SaidasObservadas!);
        Assert.Equal(CausaSaidaProcessoAutorizado.Desconhecida, saida.Causa);

        // Ciclo do gerenciador com a evidência "código 1" e com a evidência "encerramento": nunca reabre.
        using var ctx = new Contexto();
        ctx.Gerenciador.DefinirPoliticaAplicativo("orca", monitorarRecuperacao: true);
        ctx.Processos.EmExecucao = [new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Orca, 1, "Orca", true, null, 1, null)];
        await ctx.Gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();
        ctx.Processos.EmExecucao = [];
        ctx.Processos.Saidas = [saida, new EvidenciaSaidaProcessoAutorizado(
            AplicativoSessaoAutorizado.Orca, 1, CausaSaidaProcessoAutorizado.Desconhecida, 1, ctx.Relogio.AgoraUtc, "taskkill")];
        await ctx.Gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();
        Assert.Empty(ctx.Processos.Aberturas);
    }

    [Fact]
    public void Item3_SinalDeEncerramentoDeSessao_ExpiraSeOLogoffForCancelado()
    {
        var sinal = new SinalEncerramentoSessaoWindows();
        Assert.False(sinal.EmAndamento(BaseUtc));
        sinal.Registrar(BaseUtc);
        Assert.True(sinal.EmAndamento(BaseUtc.AddSeconds(30)));
        Assert.False(sinal.EmAndamento(BaseUtc.Add(SinalEncerramentoSessaoWindows.JanelaValidade).AddSeconds(1)));
    }

    // ------------------------------------------------------------------ listagens não drenam saídas

    [Fact]
    public async Task Item4_ListagemEntreCiclos_NaoConsomeAEvidenciaDeQueda_ContadoresSobrevivemAoReinicio()
    {
        using var ctx = new Contexto();
        var tray = new SessaoIpcFalsa
        {
            Processos = [new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Orca, 1, "Orca", true, null, 1, null)]
        };
        var gp = new GerenciadorProcessosServico(tray.EnviarAsync, ctx.Relogio);
        var gerenciador = new GerenciadorAplicativosEAgentes(ctx.Repositorio, gp, new AgenteFixo(EstadoTarefaAgente.Ocioso), new CotasVazias(), ctx.Relogio, ctx.Boot);
        gerenciador.DefinirPoliticaAplicativo("orca", monitorarRecuperacao: true);

        await gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync(); // observa Orca

        // A bandeja entrega a saída (queda) UMA vez, na próxima listagem — que vem de uma consulta (/apps), não do ciclo.
        tray.Processos = [];
        tray.SaidasUmaVez = [new EvidenciaSaidaProcessoAutorizado(
            AplicativoSessaoAutorizado.Orca, 1, CausaSaidaProcessoAutorizado.QuedaInesperada, unchecked((int)0xC0000005), BaseUtc, "queda")];
        var listagem = await gerenciador.ListarProgramasAbertosAsync();
        Assert.Empty(listagem);
        _ = await new ProvedorAgentesLocal(gp).ConsultarAgentesAsync();
        _ = await gerenciador.GerarAlertaPreDesligamentoAsync();

        var alertas = await gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();
        Assert.Contains(alertas, a => a.Codigo == "app_recuperado");
        Assert.Single(tray.Comandos, c => c.Acao == TipoAcaoSessao.AbrirAplicativoAutorizado);

        // Contador de tentativas persistido: mais duas quedas, "reinício do serviço", quarta queda -> limite.
        for (var i = 0; i < 2; i++)
        {
            tray.Processos = [new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Orca, 10 + i, "Orca", true, null, 1, null)];
            await gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();
            tray.Processos = [];
            tray.SaidasUmaVez = [new EvidenciaSaidaProcessoAutorizado(
                AplicativoSessaoAutorizado.Orca, 10 + i, CausaSaidaProcessoAutorizado.QuedaInesperada, unchecked((int)0xC0000005), BaseUtc, "queda")];
            ctx.Relogio.Avancar(TimeSpan.FromSeconds(15));
            await gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();
        }

        Assert.Equal(GerenciadorAplicativosEAgentes.MaximoTentativasRecuperacao, tray.Comandos.Count(c => c.Acao == TipoAcaoSessao.AbrirAplicativoAutorizado));

        var tray2 = new SessaoIpcFalsa
        {
            Processos = [new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Orca, 20, "Orca", true, null, 1, null)]
        };
        var gp2 = new GerenciadorProcessosServico(tray2.EnviarAsync, ctx.Relogio);
        var reiniciado = new GerenciadorAplicativosEAgentes(ctx.Repositorio, gp2, new AgenteFixo(EstadoTarefaAgente.Ocioso), new CotasVazias(), ctx.Relogio, ctx.Boot);
        await reiniciado.ExecutarCicloMonitoramentoERecuperacaoAsync();
        tray2.Processos = [];
        tray2.SaidasUmaVez = [new EvidenciaSaidaProcessoAutorizado(
            AplicativoSessaoAutorizado.Orca, 20, CausaSaidaProcessoAutorizado.QuedaInesperada, unchecked((int)0xC0000005), BaseUtc, "queda")];
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(15));
        var alertasLimite = await reiniciado.ExecutarCicloMonitoramentoERecuperacaoAsync();

        Assert.Contains(alertasLimite, a => a.Codigo == "app_recuperacao_limite_atingido");
        Assert.DoesNotContain(tray2.Comandos, c => c.Acao == TipoAcaoSessao.AbrirAplicativoAutorizado);
    }

    // ------------------------------------------------------------------ "não configurado" != "fechado"

    [Fact]
    public async Task Item6_AppSemExecutavelConfigurado_NaoEFechado_NemEntraNoNenhumAplicativoAberto()
    {
        using var ctx = new Contexto();
        var tray = new SessaoIpcFalsa
        {
            Processos = [],
            NaoVerificaveis = [AplicativoSessaoAutorizado.Lumen, AplicativoSessaoAutorizado.Claude]
        };
        var gp = new GerenciadorProcessosServico(tray.EnviarAsync, ctx.Relogio);
        var gerenciador = new GerenciadorAplicativosEAgentes(ctx.Repositorio, gp, new ProvedorAgentesLocal(gp), new CotasVazias(), ctx.Relogio, ctx.Boot);
        var roteador = new RoteadorComandosTelegram(gerenciadorAplicativos: gerenciador);
        var status = StatusFalso();

        var apps = await roteador.ProcessarComandoTextoAsync("/apps", "/apps", status, 0);
        Assert.Contains("lumen (Lumen): não configurado (estado desconhecido)", apps);
        Assert.Contains("orca (Orca): fechado", apps);

        var alerta = await gerenciador.GerarAlertaPreDesligamentoAsync();
        Assert.DoesNotContain("Nenhum aplicativo autorizado aberto", alerta);
        Assert.Contains("Não foi possível verificar", alerta);
        Assert.Contains("Lumen", alerta);

        // Sessão indisponível: /apps nunca diz "fechado".
        tray.Disponivel = false;
        var appsSemSessao = await roteador.ProcessarComandoTextoAsync("/apps", "/apps", status, 0);
        Assert.DoesNotContain("fechado", appsSemSessao.Replace("sessão indisponível", string.Empty));
        Assert.Contains("desconhecido", appsSemSessao);
    }

    // ------------------------------------------------------------------ alerta de sessão uma vez

    [Fact]
    public async Task Item7_AlertaSessaoIndisponivel_EmitidoUmaVezEm10Ciclos_EResetaQuandoASessaoVolta()
    {
        using var ctx = new Contexto();
        ctx.Processos.SessaoDisponivel = false;

        var total = 0;
        for (var i = 0; i < 10; i++)
        {
            var alertas = await ctx.Gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();
            total += alertas.Count(a => a.Codigo == "sessao_indisponivel");
            ctx.Relogio.Avancar(TimeSpan.FromSeconds(15));
        }

        Assert.Equal(1, total);

        ctx.Processos.SessaoDisponivel = true;
        Assert.DoesNotContain(await ctx.Gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync(), a => a.Codigo == "sessao_indisponivel");
        ctx.Processos.SessaoDisponivel = false;
        Assert.Contains(await ctx.Gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync(), a => a.Codigo == "sessao_indisponivel");
    }

    // ------------------------------------------------------------------ confirmação crítica / marca voluntária

    [Fact]
    public async Task Item8_InicializacaoConfirmacaoOff_ExigeConfirmacaoCriticaDeUsoUnico_SemConfirmarNaoAlteraAPolitica()
    {
        using var ctx = new Contexto();

        var resposta = await ctx.EnviarMensagemAsync("/inicializacao claude confirmacao off", 1);
        Assert.Contains("Confirmação necessária", resposta.RespostaEnviadaPtBr);
        Assert.True(PoliticaClaude(ctx).ExigirConfirmacaoFechamento);

        // Chamada direta ao roteador (sem fluxo de confirmação) também não altera nada.
        var roteador = new RoteadorComandosTelegram(gerenciadorAplicativos: ctx.Gerenciador);
        var status = StatusFalso();
        var direto = await roteador.ProcessarComandoTextoAsync("/inicializacao claude confirmacao off", "/inicializacao", status, 0);
        Assert.Contains("requer confirmação crítica", direto);
        Assert.True(PoliticaClaude(ctx).ExigirConfirmacaoFechamento);

        // /fechar direto no roteador nunca executa, mesmo com a política desligada.
        ctx.Gerenciador.DefinirPoliticaAplicativo("claude", exigirConfirmacaoFechamento: false);
        var fecharDireto = await roteador.ProcessarComandoTextoAsync("/fechar claude", "/fechar", status, 0);
        Assert.Contains("Confirmação recente necessária", fecharDireto);
        Assert.Empty(ctx.Processos.Fechamentos);
        ctx.Gerenciador.DefinirPoliticaAplicativo("claude", exigirConfirmacaoFechamento: true);

        // Só o botão de confirmação (uso único) aplica a mudança.
        var botao = ctx.Transporte.ObterMensagensComBotoes()[^1].Botoes[0][0].DadosCallback;
        var confirmado = await ctx.EnviarCallbackAsync(botao, 2);
        Assert.False(PoliticaClaude(ctx).ExigirConfirmacaoFechamento);
        Assert.Contains("Política atualizada", confirmado.RespostaEnviadaPtBr);

        ctx.Gerenciador.DefinirPoliticaAplicativo("claude", exigirConfirmacaoFechamento: true);
        await ctx.EnviarCallbackAsync(botao, 3); // reutilização do token
        Assert.True(PoliticaClaude(ctx).ExigirConfirmacaoFechamento);
    }

    private static ConfiguracaoAplicativoAutorizado PoliticaClaude(Contexto ctx)
        => ctx.Gerenciador.ObterEstadoAtual().Aplicativos.Single(a => a.Aplicativo == AplicativoSessaoAutorizado.Claude);

    [Fact]
    public async Task Item9_MarcaDeFechamentoVoluntario_ExpiraSeOAppForVistoEmExecucaoDe2MinOuMaisDepois()
    {
        using var ctx = new Contexto();
        ctx.Gerenciador.DefinirPoliticaAplicativo("claude", monitorarRecuperacao: true);
        Assert.True((await ctx.Gerenciador.FecharAplicativoAsync("claude", confirmacaoRecenteValida: true)).Sucesso);
        Assert.Contains(AplicativoSessaoAutorizado.Claude, ctx.Gerenciador.ObterEstadoAtual().FechamentosVoluntariosRecentes);

        ctx.Processos.EmExecucao = [new ProcessoAutorizadoEmExecucao(AplicativoSessaoAutorizado.Claude, 5, "Claude", true, null, 1, null)];
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(30));
        await ctx.Gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();
        Assert.Contains(AplicativoSessaoAutorizado.Claude, ctx.Gerenciador.ObterEstadoAtual().FechamentosVoluntariosRecentes);

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(2)); // usuário cancelou o diálogo de salvar; o app continua aberto
        await ctx.Gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();
        var estado = ctx.Gerenciador.ObterEstadoAtual();
        Assert.DoesNotContain(AplicativoSessaoAutorizado.Claude, estado.FechamentosVoluntariosRecentes);
        Assert.Empty(estado.MarcasFechamentoVoluntario!);

        // Queda posterior volta a ser recuperável.
        ctx.Processos.EmExecucao = [];
        ctx.Processos.Saidas = [new EvidenciaSaidaProcessoAutorizado(
            AplicativoSessaoAutorizado.Claude, 5, CausaSaidaProcessoAutorizado.QuedaInesperada, unchecked((int)0xC0000005), ctx.Relogio.AgoraUtc, "queda")];
        var alertas = await ctx.Gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync();
        Assert.Contains(alertas, a => a.Codigo == "app_recuperado");
    }

    // ------------------------------------------------------------------ log de rejeição por allowlist

    [Fact]
    public async Task Item13_RejeicaoForaDaAllowlist_EmiteLogDeAvisoSanitizado_NoTelegramENoIpc()
    {
        using var ctx = new Contexto();

        var segredo = @"C:\Users\fulano\abcdefghijklmn\segredo-malicioso-para-truncar.exe";
        Assert.False((await ctx.Gerenciador.AbrirAplicativoAsync(segredo)).Sucesso);
        Assert.False((await ctx.Gerenciador.FecharAplicativoAsync("powershell", true)).Sucesso);
        Assert.False(ctx.Gerenciador.EditarFavorito("notepad.exe", true).Sucesso);
        var resposta = await ctx.EnviarMensagemAsync("/abrir calc.exe", 10);
        Assert.Contains("rejeitada", resposta.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);

        Assert.True(ctx.Logs.Count(l => l.Contains("rejeitada por allowlist")) >= 4, string.Join(" | ", ctx.Logs));
        Assert.Contains(ctx.Logs, l => l.Contains("operação 'abrir'"));
        Assert.Contains(ctx.Logs, l => l.Contains("operação 'fechar'"));
        Assert.Contains(ctx.Logs, l => l.Contains("operação 'editar_favorito'"));
        Assert.DoesNotContain(ctx.Logs, l => l.Contains("segredo"));
        Assert.DoesNotContain(ctx.Logs, l => l.Contains("para-truncar"));

        // IPC: alvo fora do catálogo no gerenciador de processos do serviço.
        var logsIpc = new List<string>();
        var gp = new GerenciadorProcessosServico(new SessaoIpcFalsa().EnviarAsync, ctx.Relogio, logsIpc.Add);
        var res = await gp.AbrirAplicativoAsync((AplicativoSessaoAutorizado)999);
        Assert.False(res.Sucesso);
        Assert.True(res.BloqueadoPorSeguranca);
        Assert.Contains(logsIpc, l => l.Contains("rejeitada por allowlist no IPC"));
    }

    // ------------------------------------------------------------------ IPC real: bandeja de ponta a ponta

    [Fact]
    public async Task Item10_IpcReal_FecharEReiniciarDePontaAPonta_ComComandoVelhoEIdRepetidoRecusados()
    {
        var diretorioDados = Path.Combine(Path.GetTempPath(), $"NotebookBot_N5_Coord_{Guid.NewGuid():N}");
        Directory.CreateDirectory(diretorioDados);
        var nomePipe = $"NotebookBot.N5.Coord.{Guid.NewGuid():N}";
        var sidAtual = WindowsIdentity.GetCurrent().User!.Value;

        try
        {
            const string caminhoClaude = @"C:\Apps\Claude\Claude.exe";
            const string caminhoOrca = @"C:\Apps\Orca\Orca.exe";
            var fs = new SistemaArquivosFalso();
            fs.Adicionar(caminhoClaude);
            fs.Adicionar(caminhoOrca);

            var inicio = DateTimeOffset.UtcNow.AddHours(-1);
            var ambiente = new AmbienteFalso();
            var claude = new ProcessoSimulado(100, "Claude", caminhoClaude, inicio);
            var orca = new ProcessoSimulado(200, "Orca", caminhoOrca, inicio) { SairAposPolls = 1 };
            ambiente.Processos.AddRange([claude, orca]);

            // "Repositório de caminhos" da bandeja: o mesmo estado em disco que o despachante lê.
            var repo = new RepositorioEstadoAplicativos(diretorioDados);
            var estado = repo.CarregarOuCriarPadrao();
            repo.Salvar(estado with
            {
                Aplicativos = estado.Aplicativos.Select(a => a.Aplicativo switch
                {
                    AplicativoSessaoAutorizado.Claude => a with { CaminhoExecutavelLocal = caminhoClaude },
                    AplicativoSessaoAutorizado.Orca => a with { CaminhoExecutavelLocal = caminhoOrca },
                    _ => a
                }).ToArray()
            });

            var services = new ServiceCollection();
            services.AddLogging();
            services.AdicionarServicosNotebookBot(op =>
            {
                op.NomePipe = nomePipe;
                op.SidProprietarioAutorizado = sidAtual;
                op.CaminhoDiretorioDados = diretorioDados;
                op.ModoSimulado = false;
            });
            await using var serviceProvider = services.BuildServiceProvider();

            var trayServices = new ServiceCollection();
            trayServices.AdicionarServicosBandeja(op =>
            {
                op.NomePipe = nomePipe;
                op.SidServidorEsperado = sidAtual;
                op.CaminhoDiretorioDados = diretorioDados;
            });
            using var instancia = new ExecutorProcessosAutorizadosInstancia(ambiente, fs, TimeSpan.FromSeconds(3));
            trayServices.AddSingleton<IExecutorSessaoWindows>(new ExecutorComInstancia(instancia));
            await using var trayProvider = trayServices.BuildServiceProvider();

            var servidorIpc = serviceProvider.GetRequiredService<ServidorIpcNamedPipe>();
            var clienteTray = trayProvider.GetRequiredService<GerenciadorConexaoIpcBandeja>();
            var conectadoTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            clienteTray.EstadoAlterado += e =>
            {
                if (e == EstadoConexaoIpcBandeja.Conectado)
                {
                    conectadoTcs.TrySetResult(true);
                }
            };
            if (clienteTray.EstadoAtual == EstadoConexaoIpcBandeja.Conectado)
            {
                conectadoTcs.TrySetResult(true);
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var taskServidor = servidorIpc.ExecutarAsync(cts.Token);
            await servidorIpc.AguardarServidorProntoAsync(cts.Token);
            var taskCliente = clienteTray.ExecutarLoopAsync(cts.Token);
            await servidorIpc.AguardarSessaoConectadaAsync(cts.Token);
            await conectadoTcs.Task.WaitAsync(cts.Token);

            var gp = serviceProvider.GetRequiredService<IGerenciadorProcessos>();

            var snapshot = await gp.ConsultarProcessosAutorizadosAsync(cts.Token);
            Assert.Equal(2, snapshot.EmExecucao.Count);
            Assert.Contains(AplicativoSessaoAutorizado.Lumen, snapshot.AplicativosNaoVerificaveis!);
            Assert.DoesNotContain(AplicativoSessaoAutorizado.Claude, snapshot.AplicativosNaoVerificaveis!);

            var fechar = await gp.FecharAplicativoNormalAsync(AplicativoSessaoAutorizado.Claude, cts.Token);
            Assert.True(fechar.Sucesso, fechar.MensagemPtBr);
            Assert.Equal(1, claude.ChamadasFechar);

            var reiniciar = await gp.ReiniciarAplicativoAsync(AplicativoSessaoAutorizado.Orca, cts.Token);
            Assert.True(reiniciar.Sucesso, reiniciar.MensagemPtBr);
            Assert.Equal(1, orca.ChamadasFechar);
            Assert.Equal(caminhoOrca, Assert.Single(ambiente.Inicializacoes));

            // Comando com mais de 60 s: recusado, nada é fechado.
            var velho = new ComandoSessaoIpc(
                Guid.NewGuid(), TipoAcaoSessao.FecharAplicativoAutorizado, AplicativoSessaoAutorizado.Claude, DateTimeOffset.UtcNow.AddSeconds(-120));
            var rVelho = await servidorIpc.EnviarComandoSessaoAsync(velho, cts.Token);
            Assert.Equal(StatusExecucaoSessao.Rejeitado, rVelho.Status);
            Assert.Equal(1, claude.ChamadasFechar);

            // ComandoId repetido (replay): o segundo é recusado.
            var id = Guid.NewGuid();
            ComandoSessaoIpc Novo() => new(id, TipoAcaoSessao.FecharAplicativoAutorizado, AplicativoSessaoAutorizado.Claude, DateTimeOffset.UtcNow);
            var primeiro = await servidorIpc.EnviarComandoSessaoAsync(Novo(), cts.Token);
            Assert.Equal(StatusExecucaoSessao.ExecutadoComSucesso, primeiro.Status);
            Assert.Equal(2, claude.ChamadasFechar);
            var repetido = await servidorIpc.EnviarComandoSessaoAsync(Novo(), cts.Token);
            Assert.Equal(StatusExecucaoSessao.Rejeitado, repetido.Status);
            Assert.Equal(2, claude.ChamadasFechar);

            cts.Cancel();
            await Task.WhenAll(taskServidor, taskCliente);
        }
        finally
        {
            if (Directory.Exists(diretorioDados))
            {
                Directory.Delete(diretorioDados, recursive: true);
            }
        }
    }

    // ------------------------------------------------------------------ canal IPC: fila sequencial

    [Fact]
    public async Task Item11_Canal_MensagensNaoCorrelacionadas_SaoTratadasEmOrdemESemSobreposicao()
    {
        var (streamA, streamB, limpar) = await CriarParDePipesAsync();
        using var _ = limpar;
        var ordem = new List<Guid>();
        var emAndamento = 0;
        var sobreposicao = false;
        var concluidas = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const int total = 8;

        await using var canalA = new CanalBidirecionalIpc(streamA, ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes, PoliticaTimeoutIpc.Padrao, async (env, ct) =>
        {
            if (Interlocked.Increment(ref emAndamento) > 1)
            {
                sobreposicao = true;
            }

            await Task.Delay(ordem.Count == 0 ? 120 : 5, ct);
            lock (ordem)
            {
                ordem.Add(env.CorrelacaoId);
                if (ordem.Count == total)
                {
                    concluidas.TrySetResult();
                }
            }

            Interlocked.Decrement(ref emAndamento);
        });
        await using var canalB = new CanalBidirecionalIpc(streamB, ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes, PoliticaTimeoutIpc.Padrao, (_, _) => Task.CompletedTask);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var leituraA = canalA.IniciarLeituraAsync(cts.Token);
        var leituraB = canalB.IniciarLeituraAsync(cts.Token);

        var enviados = new List<Guid>();
        for (var i = 0; i < total; i++)
        {
            var env = EnquadramentoIpc.CriarEnvelope(TipoMensagemIpc.Ping, new PingIpc(i, BaseUtc), BaseUtc);
            enviados.Add(env.CorrelacaoId);
            await canalB.EnviarAsync(env, cts.Token);
        }

        await concluidas.Task.WaitAsync(cts.Token);
        Assert.False(sobreposicao);
        Assert.Equal(enviados, ordem);

        cts.Cancel();
        await Task.WhenAll(IgnorarCancelamento(leituraA), IgnorarCancelamento(leituraB));
    }

    [Fact]
    public async Task Item11_Canal_EscritaCruzada_OsDoisLadosEnviandoAoMesmoTempo_NaoTravaNemPerdeMensagens()
    {
        var (streamA, streamB, limpar) = await CriarParDePipesAsync();
        using var _ = limpar;
        const int rajada = 200;
        var recebidasA = 0;
        var recebidasB = 0;
        var respostasA = 0;
        var respostasB = 0;
        var fim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CanalBidirecionalIpc canalA = null!;
        CanalBidirecionalIpc canalB = null!;

        void VerificarFim()
        {
            if (Volatile.Read(ref recebidasA) >= rajada * 2 && Volatile.Read(ref recebidasB) >= rajada * 2)
            {
                fim.TrySetResult();
            }
        }

        // O manipulador de cada lado responde escrevendo no pipe enquanto o outro lado também escreve.
        canalA = new CanalBidirecionalIpc(streamA, ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes, PoliticaTimeoutIpc.Padrao, async (_, ct) =>
        {
            Interlocked.Increment(ref recebidasA);
            if (Interlocked.Increment(ref respostasA) <= rajada)
            {
                await canalA.EnviarAsync(EnquadramentoIpc.CriarEnvelope(TipoMensagemIpc.Ping, new PingIpc(1, BaseUtc), BaseUtc), ct);
            }

            VerificarFim();
        });
        canalB = new CanalBidirecionalIpc(streamB, ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes, PoliticaTimeoutIpc.Padrao, async (_, ct) =>
        {
            Interlocked.Increment(ref recebidasB);
            if (Interlocked.Increment(ref respostasB) <= rajada)
            {
                await canalB.EnviarAsync(EnquadramentoIpc.CriarEnvelope(TipoMensagemIpc.Ping, new PingIpc(2, BaseUtc), BaseUtc), ct);
            }

            VerificarFim();
        });

        await using var _a = canalA;
        await using var _b = canalB;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var leituraA = canalA.IniciarLeituraAsync(cts.Token);
        var leituraB = canalB.IniciarLeituraAsync(cts.Token);

        var rajadaA = Task.Run(async () =>
        {
            for (var i = 0; i < rajada; i++)
            {
                await canalA.EnviarAsync(EnquadramentoIpc.CriarEnvelope(TipoMensagemIpc.Ping, new PingIpc(i, BaseUtc), BaseUtc), cts.Token);
            }
        });
        var rajadaB = Task.Run(async () =>
        {
            for (var i = 0; i < rajada; i++)
            {
                await canalB.EnviarAsync(EnquadramentoIpc.CriarEnvelope(TipoMensagemIpc.Ping, new PingIpc(i, BaseUtc), BaseUtc), cts.Token);
            }
        });

        await Task.WhenAll(rajadaA, rajadaB);
        await fim.Task.WaitAsync(cts.Token);
        Assert.Equal(rajada * 2, recebidasA);
        Assert.Equal(rajada * 2, recebidasB);

        cts.Cancel();
        await Task.WhenAll(IgnorarCancelamento(leituraA), IgnorarCancelamento(leituraB));
    }

    private static StatusVinculoTelegram StatusFalso()
        => new(true, 999, "bot", true, 123456789, "rafa", Guid.NewGuid(), 1, false, null, null);

    private static async Task IgnorarCancelamento(Task tarefa)
    {
        try
        {
            await tarefa;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }

    private static async Task<(Stream A, Stream B, IDisposable Limpar)> CriarParDePipesAsync()
    {
        var nome = $"NotebookBot.Teste.Canal.{Guid.NewGuid():N}";
        var servidor = new NamedPipeServerStream(nome, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var cliente = new NamedPipeClientStream(".", nome, PipeDirection.InOut, PipeOptions.Asynchronous);
        var aceitar = servidor.WaitForConnectionAsync();
        await cliente.ConnectAsync(5000);
        await aceitar;
        return (servidor, cliente, new Descartavel(servidor, cliente));
    }

    private sealed class Descartavel(params IDisposable[] itens) : IDisposable
    {
        public void Dispose()
        {
            foreach (var i in itens)
            {
                i.Dispose();
            }
        }
    }

    // ------------------------------------------------------------------ fakes e contexto

    private static (ExecutorProcessosAutorizadosInstancia Executor, AmbienteFalso Ambiente, ProcessoSimulado Proc, Dictionary<AplicativoSessaoAutorizado, string?> Mapa)
        CriarExecutorComUmProcesso(AplicativoSessaoAutorizado app, string caminho)
    {
        var fs = new SistemaArquivosFalso();
        fs.Adicionar(caminho);
        var ambiente = new AmbienteFalso();
        var proc = new ProcessoSimulado(300, app.ToString(), caminho, BaseUtc);
        ambiente.Processos.Add(proc);
        var executor = new ExecutorProcessosAutorizadosInstancia(ambiente, fs, TimeSpan.FromMilliseconds(50));
        return (executor, ambiente, proc, new Dictionary<AplicativoSessaoAutorizado, string?> { [app] = caminho });
    }

    private sealed class Contexto : IDisposable
    {
        public string Diretorio { get; } = Path.Combine(Path.GetTempPath(), $"NotebookBot_N5_Coord_{Guid.NewGuid():N}");
        public RelogioFalso Relogio { get; } = new(BaseUtc);
        public RepositorioEstadoAplicativos Repositorio { get; }
        public ProcessosControlavel Processos { get; } = new();
        public InicioSistemaFalso Boot { get; } = new() { Inicio = Boot1 };
        public GerenciadorAplicativosEAgentes Gerenciador { get; }
        public MonitorAplicativosAgentesWorker Worker { get; }
        public TransporteTelegramSimulado Transporte { get; } = new();
        public List<string> Logs { get; } = [];
        private readonly ICofreCredenciais _cofre = new CofreFalso("123:token-teste");
        private readonly GerenciadorVinculoTelegram _vinculo;
        private GatewayTelegram? _gateway;

        public Contexto()
        {
            Directory.CreateDirectory(Diretorio);
            Repositorio = new RepositorioEstadoAplicativos(Diretorio, Relogio);
            Transporte.RegistrarBot("123:token-teste", new IdentidadeBotTelegram(999, "notebook_bot_teste", "Notebook Bot Teste"));
            _vinculo = new GerenciadorVinculoTelegram(Relogio, _cofre, new RepositorioConfiguracaoSegura(Diretorio), Transporte);
            Gerenciador = CriarGerenciador(Processos);
            Worker = CriarWorker(Gerenciador);
            VincularProprietarioAsync().GetAwaiter().GetResult();
        }

        private GerenciadorAplicativosEAgentes CriarGerenciador(IGerenciadorProcessos processos)
            => new(Repositorio, processos, new AgenteFixo(EstadoTarefaAgente.Ocioso), new CotasVazias(), Relogio, Boot, Logs.Add);

        private MonitorAplicativosAgentesWorker CriarWorker(GerenciadorAplicativosEAgentes g)
            => new(NullLogger<MonitorAplicativosAgentesWorker>.Instance, Relogio, g, _cofre, Transporte, _vinculo);

        public (GerenciadorAplicativosEAgentes, MonitorAplicativosAgentesWorker) NovoGerenciadorEWorker(IGerenciadorProcessos processos)
        {
            var g = CriarGerenciador(processos);
            return (g, CriarWorker(g));
        }

        public IReadOnlyList<string> Textos() => Transporte.ObterMensagensEnviadas().Select(m => m.TextoPtBr).ToArray();

        public async Task VincularProprietarioAsync()
        {
            await Task.CompletedTask;
            var desafio = _vinculo.GerarDesafioLocal();
            var (aceito, solicitacao, _) = _vinculo.ProcessarTentativaDesafioTelegram(
                Atualizacao(1000, TipoAtualizacaoTelegram.Mensagem, $"/vincular {desafio.CodigoTemporario}", null),
                desafio.CodigoTemporario);
            Assert.True(aceito && solicitacao is not null);
            var (vinculado, _, _) = await _vinculo.ConfirmarVinculoLocalAsync(solicitacao!.SolicitacaoId, 123456789);
            Assert.True(vinculado);

            var roteador = new RoteadorComandosTelegram(gerenciadorAplicativos: Gerenciador);
            _gateway = new GatewayTelegram(Relogio, _cofre, Transporte, _vinculo, new AvaliadorExpiracaoComandos(Relogio), roteador);
        }

        private AtualizacaoTelegram Atualizacao(long id, TipoAtualizacaoTelegram tipo, string? texto, string? callback)
            => new(id, tipo, 123456789, TipoChatTelegram.Privado, 123456789, "rafa", "Rafa", texto,
                callback is null ? null : $"cb-{id}", callback, Relogio.AgoraUtc);

        public Task<ResultadoProcessamentoAtualizacao> EnviarMensagemAsync(string texto, long id)
            => _gateway!.ProcessarAtualizacaoAsync(Atualizacao(id, TipoAtualizacaoTelegram.Mensagem, texto, null), 999);

        public Task<ResultadoProcessamentoAtualizacao> EnviarCallbackAsync(string dados, long id)
            => _gateway!.ProcessarAtualizacaoAsync(Atualizacao(id, TipoAtualizacaoTelegram.CallbackQuery, null, dados), 999);

        public void Dispose()
        {
            if (Directory.Exists(Diretorio))
            {
                Directory.Delete(Diretorio, recursive: true);
            }
        }
    }

    private sealed class InicioSistemaFalso : IProvedorInicioSistema
    {
        public DateTimeOffset Inicio { get; set; }
        public DateTimeOffset ObterInicioSistemaUtc() => Inicio;
    }

    private sealed class CofreFalso(string token) : ICofreCredenciais
    {
        public Task SalvarTokenAsync(string t, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string?> ObterTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(token);
        public Task<bool> PossuiTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task RemoverTokenAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class CotasVazias : IProvedorCotasOpenUsage
    {
        public Task<ResumoCotasOpenUsage> ConsultarCotasAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ResumoCotasOpenUsage(false, null, [], "Indisponível"));
    }

    private sealed class AgenteFixo(EstadoTarefaAgente estado) : IProvedorAgentes
    {
        public Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DiagnosticoAgente>>([]);

        public Task<DiagnosticoAgente> ConsultarAgenteAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => Task.FromResult(new DiagnosticoAgente(
                aplicativo,
                EmExecucao: estado != EstadoTarefaAgente.Ocioso,
                estado,
                0, 0, 0,
                IntegracaoDisponivel: true,
                "fixo"));
    }

    private sealed class ProcessosControlavel : IGerenciadorProcessos
    {
        public bool SessaoDisponivel { get; set; } = true;
        public ProcessoAutorizadoEmExecucao[] EmExecucao { get; set; } = [];
        public EvidenciaSaidaProcessoAutorizado[] Saidas { get; set; } = [];
        public List<AplicativoSessaoAutorizado> Aberturas { get; } = [];
        public List<AplicativoSessaoAutorizado> Fechamentos { get; } = [];
        public Action<AplicativoSessaoAutorizado>? AoAbrir { get; set; }

        private void ExigirSessao()
        {
            if (!SessaoDisponivel)
            {
                throw new InvalidOperationException("Nenhuma bandeja interativa autenticada está conectada.");
            }
        }

        public Task<IReadOnlyList<ProcessoAutorizadoEmExecucao>> ListarProcessosAutorizadosAsync(CancellationToken cancellationToken = default)
        {
            ExigirSessao();
            return Task.FromResult<IReadOnlyList<ProcessoAutorizadoEmExecucao>>(EmExecucao);
        }

        public Task<SnapshotProcessosSessao> InspecionarProcessosAutorizadosAsync(CancellationToken cancellationToken = default)
        {
            ExigirSessao();
            var s = Saidas;
            Saidas = [];
            return Task.FromResult(new SnapshotProcessosSessao(EmExecucao, s));
        }

        public Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
        {
            if (!SessaoDisponivel)
            {
                return Task.FromResult(ResultadoOperacaoAplicativo.Falha("Bandeja indisponível.", sessaoIndisponivel: true));
            }

            AoAbrir?.Invoke(aplicativo);
            Aberturas.Add(aplicativo);
            return Task.FromResult(ResultadoOperacaoAplicativo.Ok("aberto", [aplicativo]));
        }

        public Task<ResultadoOperacaoAplicativo> FecharAplicativoNormalAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
        {
            if (!SessaoDisponivel)
            {
                return Task.FromResult(ResultadoOperacaoAplicativo.Falha("Bandeja indisponível.", sessaoIndisponivel: true));
            }

            Fechamentos.Add(aplicativo);
            return Task.FromResult(ResultadoOperacaoAplicativo.Ok("fechado", [aplicativo]));
        }

        public Task<ResultadoOperacaoAplicativo> ReiniciarAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok("reiniciado", [aplicativo]));
    }

    /// <summary>Bandeja simulada atrás do envio de comandos do GerenciadorProcessosServico (drena saídas a cada listagem).</summary>
    private sealed class SessaoIpcFalsa
    {
        public bool Disponivel { get; set; } = true;
        public ProcessoAutorizadoEmExecucao[] Processos { get; set; } = [];
        public EvidenciaSaidaProcessoAutorizado[]? SaidasUmaVez { get; set; }
        public AplicativoSessaoAutorizado[]? NaoVerificaveis { get; set; }
        public List<ComandoSessaoIpc> Comandos { get; } = [];

        public Task<EventoSessaoIpc> EnviarAsync(ComandoSessaoIpc comando, CancellationToken cancellationToken)
        {
            Comandos.Add(comando);
            if (!Disponivel)
            {
                return Task.FromResult(Evento(comando, StatusExecucaoSessao.SessaoIndisponivel, "Nenhuma bandeja interativa autenticada está conectada no momento."));
            }

            if (comando.Acao == TipoAcaoSessao.ListarProcessosAutorizados)
            {
                var saidas = SaidasUmaVez;
                SaidasUmaVez = null;
                return Task.FromResult(Evento(
                    comando, StatusExecucaoSessao.ExecutadoComSucesso, "ok",
                    processos: Processos, saidas: saidas ?? [], naoVerificaveis: NaoVerificaveis));
            }

            return Task.FromResult(Evento(comando, StatusExecucaoSessao.ExecutadoComSucesso, "ok"));
        }

        private static EventoSessaoIpc Evento(
            ComandoSessaoIpc c,
            StatusExecucaoSessao status,
            string resumo,
            IReadOnlyList<ProcessoAutorizadoEmExecucao>? processos = null,
            IReadOnlyList<EvidenciaSaidaProcessoAutorizado>? saidas = null,
            IReadOnlyList<AplicativoSessaoAutorizado>? naoVerificaveis = null)
            => new(
                Guid.NewGuid(), c.ComandoId, c.Acao, c.AplicativoAlvo, status, false, resumo, BaseUtc,
                ProcessosAutorizados: processos,
                SaidasObservadas: saidas,
                AplicativosNaoVerificaveis: naoVerificaveis);
    }

    private sealed class SistemaArquivosFalso : IProvedorSistemaArquivosExecutavel
    {
        private readonly HashSet<string> _arquivos = new(StringComparer.OrdinalIgnoreCase);
        public void Adicionar(string caminho) => _arquivos.Add(Path.GetFullPath(caminho));
        public bool ArquivoExiste(string caminhoCanonico) => _arquivos.Contains(caminhoCanonico);

        public bool EhArquivoRegularLocal(string caminhoCanonico, out string? destinoResolvido)
        {
            destinoResolvido = null;
            return _arquivos.Contains(caminhoCanonico);
        }

        public bool EhDriveLocal(string raizDrive) => !string.IsNullOrWhiteSpace(raizDrive);
    }

    private sealed class AmbienteFalso : IAmbienteProcessosWindows
    {
        public List<ProcessoSimulado> Processos { get; } = [];
        public List<string> Inicializacoes { get; } = [];
        public bool Encerrando { get; set; }
        public DateTimeOffset AgoraUtc { get; private set; } = BaseUtc;

        public string? ObterSidProprietarioAtual() => SidDono;
        public int ObterSessaoAtualId() => 1;
        public bool ReinicioOuDesligamentoEmAndamento() => Encerrando;

        public void AguardarIntervalo(TimeSpan intervalo)
        {
            AgoraUtc += intervalo;
            foreach (var p in Processos.ToArray())
            {
                p.NotificarPolling();
            }
        }

        public IReadOnlyList<IProcessoSistemaInspecionado> ListarProcessosSistema()
            => Processos.ToArray().Select(p => (IProcessoSistemaInspecionado)new Visao(p)).ToArray();

        public bool IniciarProcessoSemShell(string caminhoExeCanonico, string diretorioTrabalho, out int processId, out string? erro)
        {
            Inicializacoes.Add(caminhoExeCanonico);
            processId = 9000 + Inicializacoes.Count;
            erro = null;
            return true;
        }
    }

    private sealed class ProcessoSimulado(int pid, string nome, string caminho, DateTimeOffset inicio)
    {
        public int Pid { get; } = pid;
        public string Nome { get; } = nome;
        public string Caminho { get; } = caminho;
        public DateTimeOffset Inicio { get; } = inicio;
        public bool Saiu { get; private set; }
        public int Codigo { get; private set; }
        public int ChamadasFechar { get; private set; }
        public int? SairAposPolls { get; init; }
        private bool _fechamentoPedido;
        private int _polls;

        public void EncerrarComCodigo(int codigo)
        {
            Codigo = codigo;
            Saiu = true;
        }

        public void NotificarPolling()
        {
            if (_fechamentoPedido && !Saiu && SairAposPolls is { } n && ++_polls >= n)
            {
                EncerrarComCodigo(0);
            }
        }

        public bool PedirFechamento()
        {
            ChamadasFechar++;
            _fechamentoPedido = true;
            return true;
        }
    }

    private sealed class Visao(ProcessoSimulado p) : IProcessoSistemaInspecionado
    {
        public int ProcessId => p.Pid;
        public string NomeProcesso => p.Nome;
        public bool Respondendo => true;
        public double? RamMb => 100;
        public bool PossuiJanelaPrincipal => true;
        public bool HasExited => p.Saiu;
        public bool TryObterCaminhoCompleto(out string? caminhoCompleto) { caminhoCompleto = p.Caminho; return true; }
        public bool TryObterSidProprietario(out string? sidProprietario) { sidProprietario = SidDono; return true; }
        public bool TryObterSessaoId(out int sessaoId) { sessaoId = 1; return true; }
        public bool TryObterInicioUtc(out DateTimeOffset inicioUtc) { inicioUtc = p.Inicio; return true; }
        public bool TryObterCodigoSaida(out int codigoSaida) { codigoSaida = p.Codigo; return p.Saiu; }
        public bool SolicitarFechamentoNormal() => p.PedirFechamento();
        public IProcessoSistemaInspecionado? ReterInstanciaParaMonitoramento() => new Visao(p);
        public void Dispose() { }
    }

    private sealed class ExecutorComInstancia(ExecutorProcessosAutorizadosInstancia instancia) : IExecutorSessaoWindows
    {
        public ResultadoExecutorSessaoWindows ApagarTelaSemBloquear() => new(true, "ok");
        public ResultadoExecutorSessaoWindows ReacenderTela() => new(true, "ok");
        public ResultadoExecutorSessaoWindows BloquearSessao() => new(true, "ok");
        public ResultadoExecutorSessaoWindows AjustarBrilho(int percentual) => new(true, "ok");
        public ResultadoExecutorSessaoWindows DefinirTempoDesligamentoVideo(int segundosTomada, int segundosBateria) => new(true, "ok");
        public ResultadoExecutorSessaoWindows DefinirInibicaoSuspensao(bool inibir, string? motivo) => new(true, "ok");
        public EstadoSessaoWindowsAtual ConsultarEstadoSessao() => new(false, false, 50, 600, 300, false);

        public ResultadoExecutorSessaoWindows AbrirAplicativoAutorizado(AplicativoSessaoAutorizado aplicativo, string? caminhoExecutavelLocal)
            => instancia.AbrirAplicativoAutorizado(aplicativo, caminhoExecutavelLocal);

        public ResultadoExecutorSessaoWindows FecharAplicativoAutorizadoNormal(AplicativoSessaoAutorizado aplicativo, string? caminhoExecutavelLocal)
            => instancia.FecharAplicativoAutorizadoNormal(aplicativo, caminhoExecutavelLocal);

        public ResultadoExecutorSessaoWindows ReiniciarAplicativoAutorizado(AplicativoSessaoAutorizado aplicativo, string? caminhoExecutavelLocal)
            => instancia.ReiniciarAplicativoAutorizado(aplicativo, caminhoExecutavelLocal);

        public ResultadoExecutorSessaoWindows ListarProcessosAutorizados(IReadOnlyDictionary<AplicativoSessaoAutorizado, string?> caminhosExecutaveisLocais)
            => instancia.ListarProcessosAutorizados(caminhosExecutaveisLocais);
    }
}
