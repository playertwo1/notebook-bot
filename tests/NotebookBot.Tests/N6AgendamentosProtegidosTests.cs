using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;
using NotebookBot.Core.Telemetria;
using NotebookBot.Service;
using NotebookBot.Service.Automacoes;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// N6.3–N6.6: agendador protegido e /inteligente (decisões N6.1) com relógio falso, detector falso, energia/processos
/// falsos e repositório em pasta temporária. Nenhum teste toca energia, tela, processo ou rede reais.
/// </summary>
public sealed class N6AgendamentosProtegidosTests
{
    private const long Dono = 123456789;
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);

    // ------------------------------------------------------------------ D12: uma política por caso

    [Fact]
    public async Task PoliticaSolicitarAutorizacao_ComTrabalhoAtivo_PedeAutorizacaoSemBotaoDeExecucao_ECancelaEm15Min()
    {
        using var ctx = new Ctx();
        ctx.Detector.Definir(Ctx.Ativo("Claude em execução"));
        var ag = await ctx.CriarEnergiaAsync(AcaoAgendamento.Desligar, TimeSpan.FromMinutes(10), PoliticaAgendamento.SolicitarAutorizacao);

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(10));
        var avisos = await ctx.CicloAsync();

        Assert.Equal(EstadoAgendamentoProtegido.AguardandoAutorizacao, ctx.Estado(ag));
        Assert.Empty(ctx.Energia.Transicoes);
        var aviso = Assert.Single(avisos);
        Assert.Contains($"/autorizar {ag.IdCurto}", aviso);
        Assert.Contains($"/cancelaragendamento {ag.IdCurto}", aviso);
        Assert.Contains("Claude em execução", aviso);
        Assert.Contains("arquivos não salvos", aviso); // não verificável sempre explícito
        Assert.Empty(ctx.Transporte.ObterMensagensComBotoes());

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(14));
        Assert.Empty(await ctx.CicloAsync());
        Assert.Equal(EstadoAgendamentoProtegido.AguardandoAutorizacao, ctx.Estado(ag));

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(2));
        var cancelado = Assert.Single(await ctx.CicloAsync());
        Assert.Contains("cancelado", cancelado);
        Assert.Equal(EstadoAgendamentoProtegido.Cancelado, ctx.Estado(ag));
        Assert.Empty(ctx.Energia.Transicoes);
        Assert.Null(ctx.Acoes.ObterContagemPendente());
    }

    [Fact]
    public async Task PoliticaAguardarConclusao_ExecutaSoApos2CiclosOciosos_EDesconhecidoNaoContaComoConcluido()
    {
        using var ctx = new Ctx();
        ctx.Detector.Definir(Ctx.Ativo("compilação em andamento"));
        var ag = await ctx.CriarEnergiaAsync(AcaoAgendamento.Desligar, TimeSpan.FromMinutes(1), PoliticaAgendamento.AguardarConclusao);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));

        await ctx.CicloAsync();
        Assert.Equal(EstadoAgendamentoProtegido.AguardandoConclusao, ctx.Estado(ag));

        ctx.Detector.Definir(Ctx.Ocioso());
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(30));
        await ctx.CicloAsync();
        Assert.Equal(EstadoAgendamentoProtegido.AguardandoConclusao, ctx.Estado(ag));
        Assert.Equal(1, ctx.Obter(ag).CiclosOciososConsecutivos);

        // Estado desconhecido zera a janela de estabilidade.
        ctx.Detector.Definir(Ctx.Desconhecido());
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(30));
        await ctx.CicloAsync();
        Assert.Equal(0, ctx.Obter(ag).CiclosOciososConsecutivos);

        ctx.Detector.Definir(Ctx.Ocioso());
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(30));
        await ctx.CicloAsync();
        Assert.Equal(EstadoAgendamentoProtegido.AguardandoConclusao, ctx.Estado(ag));
        Assert.Null(ctx.Acoes.ObterContagemPendente());

        ctx.Relogio.Avancar(TimeSpan.FromSeconds(30));
        var avisos = await ctx.CicloAsync();
        Assert.Equal(EstadoAgendamentoProtegido.Disparando, ctx.Estado(ag));
        Assert.Contains("30s", Assert.Single(avisos));
        Assert.NotNull(ctx.Acoes.ObterContagemPendente());
        Assert.Empty(ctx.Energia.Transicoes); // contagem de 30 s ainda não venceu
    }

    [Fact]
    public async Task PoliticaAguardarConclusao_Apos24hSemConclusao_CancelaComAviso()
    {
        using var ctx = new Ctx();
        ctx.Detector.Definir(Ctx.Desconhecido());
        var ag = await ctx.CriarEnergiaAsync(AcaoAgendamento.Suspender, TimeSpan.FromMinutes(1), PoliticaAgendamento.AguardarConclusao);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        await ctx.CicloAsync();
        Assert.Equal(EstadoAgendamentoProtegido.AguardandoConclusao, ctx.Estado(ag));

        for (var i = 0; i < 4; i++)
        {
            ctx.Relogio.Avancar(TimeSpan.FromHours(5));
            await ctx.CicloAsync();
        }

        Assert.Equal(EstadoAgendamentoProtegido.AguardandoConclusao, ctx.Estado(ag));
        ctx.Relogio.Avancar(TimeSpan.FromHours(5));
        var avisos = await ctx.CicloAsync();
        Assert.Equal(EstadoAgendamentoProtegido.Cancelado, ctx.Estado(ag));
        Assert.Contains("Limite de espera", Assert.Single(avisos));
        Assert.Empty(ctx.Energia.Transicoes);
    }

    [Fact]
    public async Task PoliticaAguardarPrazoEHibernar_PrazoEsgotadoHibernaNuncaDesliga_ESalvaDisparandoAntes()
    {
        using var ctx = new Ctx();
        ctx.Detector.Definir(Ctx.Ativo("Codex em execução"));
        ctx.Energia.AoHibernar = () => ctx.EstadoGravadoNaAcao = ctx.Repo.CarregarOuCriarPadrao().Agendamentos.Single().Estado;
        var ag = await ctx.CriarEnergiaAsync(
            AcaoAgendamento.Desligar, TimeSpan.FromMinutes(5), PoliticaAgendamento.AguardarPrazoEHibernar, TimeSpan.FromMinutes(30));
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(5));
        await ctx.CicloAsync();
        Assert.Equal(EstadoAgendamentoProtegido.AguardandoPrazo, ctx.Estado(ag));

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(29));
        await ctx.CicloAsync();
        Assert.Empty(ctx.Energia.Transicoes);

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(2));
        var avisos = await ctx.CicloAsync();
        Assert.Equal(["Hibernar"], ctx.Energia.Transicoes);
        Assert.DoesNotContain("Desligar", ctx.Energia.Transicoes);
        Assert.Equal(EstadoAgendamentoProtegido.Disparando, ctx.EstadoGravadoNaAcao);
        Assert.Equal(EstadoAgendamentoProtegido.Concluido, ctx.Estado(ag));
        Assert.Contains("hibernar", Assert.Single(avisos));
    }

    [Fact]
    public async Task PoliticaAguardarPrazoEHibernar_ConcluidoDentroDoPrazoExecutaAAcaoOriginal()
    {
        using var ctx = new Ctx();
        ctx.Detector.Definir(Ctx.Ativo("Orca em execução"));
        var ag = await ctx.CriarEnergiaAsync(
            AcaoAgendamento.Suspender, TimeSpan.FromMinutes(5), PoliticaAgendamento.AguardarPrazoEHibernar, TimeSpan.FromMinutes(30));
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(5));
        await ctx.CicloAsync();

        ctx.Detector.Definir(Ctx.Ocioso());
        for (var i = 0; i < 2; i++)
        {
            ctx.Relogio.Avancar(TimeSpan.FromSeconds(30));
            await ctx.CicloAsync();
        }

        Assert.Equal(["Suspender"], ctx.Energia.Transicoes);
        Assert.Equal(EstadoAgendamentoProtegido.Concluido, ctx.Estado(ag));
    }

    [Fact]
    public async Task HibernacaoIndisponivel_RecusaCriacaoDaPoliticaPrazo_ENoFimDoPrazoCancelaSemDesligar()
    {
        using var ctx = new Ctx();
        ctx.Energia.Hibernacao = false;
        var recusado = await ctx.Agendador.CriarAsync(
            new SolicitacaoAgendamento(AcaoAgendamento.Desligar, null, GatilhoAgendamento.AposIntervalo, BaseUtc.AddMinutes(5),
                PoliticaAgendamento.AguardarPrazoEHibernar, TimeSpan.FromMinutes(30)),
            Dono);
        Assert.False(recusado.Sucesso);
        Assert.Contains("Hibernação indisponível", recusado.MensagemPtBr);
        Assert.Empty(ctx.Agendador.Listar());

        // Disponível na criação, indisponível no fim do prazo: cancela com aviso e nunca desliga.
        ctx.Energia.Hibernacao = true;
        ctx.Detector.Definir(Ctx.Ativo("download em andamento"));
        var ag = await ctx.CriarEnergiaAsync(
            AcaoAgendamento.Desligar, TimeSpan.FromMinutes(5), PoliticaAgendamento.AguardarPrazoEHibernar, TimeSpan.FromMinutes(10));
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(5));
        await ctx.CicloAsync();
        ctx.Energia.Hibernacao = false;
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(11));
        var avisos = await ctx.CicloAsync();

        Assert.Equal(EstadoAgendamentoProtegido.Cancelado, ctx.Estado(ag));
        Assert.Contains("NÃO foi desligado", Assert.Single(avisos));
        Assert.Empty(ctx.Energia.Transicoes);
        Assert.Null(ctx.Acoes.ObterContagemPendente());
    }

    [Fact]
    public async Task HibernarAgendadoComHibernacaoIndisponivel_FalhaSemDesligar()
    {
        using var ctx = new Ctx();
        var ag = await ctx.CriarEnergiaAsync(AcaoAgendamento.Hibernar, TimeSpan.FromMinutes(1), PoliticaAgendamento.SolicitarAutorizacao);
        ctx.Energia.Hibernacao = false;
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        var avisos = await ctx.CicloAsync();

        Assert.Equal(EstadoAgendamentoProtegido.Falhou, ctx.Estado(ag));
        Assert.Contains("NÃO foi usado como substituto", Assert.Single(avisos));
        Assert.Empty(ctx.Energia.Transicoes);
        Assert.Null(ctx.Acoes.ObterContagemPendente());
    }

    [Fact]
    public async Task PoliticaCancelar_ComTrabalhoAtivo_CancelaEAvisa()
    {
        using var ctx = new Ctx();
        ctx.Detector.Definir(Ctx.Ativo("Antigravity em execução"));
        var ag = await ctx.CriarEnergiaAsync(AcaoAgendamento.Reiniciar, TimeSpan.FromMinutes(1), PoliticaAgendamento.Cancelar);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        var avisos = await ctx.CicloAsync();

        Assert.Equal(EstadoAgendamentoProtegido.Cancelado, ctx.Estado(ag));
        Assert.Contains("cancelad", Assert.Single(avisos));
        Assert.Empty(ctx.Energia.Transicoes);
        Assert.Null(ctx.Acoes.ObterContagemPendente());
    }

    [Fact]
    public async Task SemTrabalhoAtivo_DesligarUsaContagemDe30sCancelavel_HibernarExecutaDireto()
    {
        using var ctx = new Ctx();
        ctx.Detector.Definir(Ctx.Ocioso());
        var desligar = await ctx.CriarEnergiaAsync(AcaoAgendamento.Desligar, TimeSpan.FromMinutes(1), PoliticaAgendamento.SolicitarAutorizacao);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        await ctx.CicloAsync();

        Assert.Equal(EstadoAgendamentoProtegido.Disparando, ctx.Estado(desligar));
        var contagem = ctx.Acoes.ObterContagemPendente();
        Assert.NotNull(contagem);
        Assert.Equal(TipoAcaoEnergiaCritica.Desligar, contagem!.Acao);
        Assert.Empty(ctx.Energia.Transicoes);

        // O dono cancela a contagem (/cancelar): o agendamento termina cancelado e nada é desligado.
        ctx.Acoes.CancelarContagem();
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(31));
        var avisos = await ctx.CicloAsync();
        Assert.Equal(EstadoAgendamentoProtegido.Cancelado, ctx.Estado(desligar));
        Assert.Contains("cancelada", Assert.Single(avisos));
        Assert.Null(await ctx.Acoes.ProcessarContagemSeVencidaAsync());
        Assert.Empty(ctx.Energia.Transicoes);

        var hibernar = await ctx.CriarEnergiaAsync(AcaoAgendamento.Hibernar, TimeSpan.FromMinutes(1), PoliticaAgendamento.SolicitarAutorizacao);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        await ctx.CicloAsync();
        Assert.Equal(["Hibernar"], ctx.Energia.Transicoes);
        Assert.Equal(EstadoAgendamentoProtegido.Concluido, ctx.Estado(hibernar));
    }

    // ------------------------------------------------------------------ estado desconhecido

    [Fact]
    public async Task EstadoDesconhecido_TratadoComoAtivo_ComMensagemExplicita()
    {
        using var ctx = new Ctx();
        ctx.Detector.Definir(Ctx.Desconhecido("sessão do usuário indisponível"));
        var ag = await ctx.CriarEnergiaAsync(AcaoAgendamento.Suspender, TimeSpan.FromMinutes(1), PoliticaAgendamento.SolicitarAutorizacao);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        var avisos = await ctx.CicloAsync();

        Assert.Equal(EstadoAgendamentoProtegido.AguardandoAutorizacao, ctx.Estado(ag));
        var aviso = Assert.Single(avisos);
        Assert.Contains("não foi possível confirmar o término", aviso, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sessão do usuário indisponível", aviso);
        Assert.Empty(ctx.Energia.Transicoes);
    }

    [Fact]
    public async Task DetectorQueLancaExcecao_ViraDesconhecidoEnuncaExecuta()
    {
        using var ctx = new Ctx();
        ctx.Detector.Lancar = true;
        var ag = await ctx.CriarEnergiaAsync(AcaoAgendamento.Suspender, TimeSpan.FromMinutes(1), PoliticaAgendamento.SolicitarAutorizacao);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        await ctx.CicloAsync();

        Assert.Equal(EstadoAgendamentoProtegido.AguardandoAutorizacao, ctx.Estado(ag));
        Assert.Empty(ctx.Energia.Transicoes);
    }

    // ------------------------------------------------------------------ quando todos os agentes terminarem

    [Fact]
    public async Task QuandoAgentesTerminarem_SessaoIndisponivelNaoDisparaEAvisaUmaVez_Evidencia2CiclosDispara()
    {
        using var ctx = new Ctx();
        ctx.Detector.Definir(Ctx.Desconhecido("sessão do usuário indisponível"));
        var criado = await ctx.Agendador.CriarAsync(
            new SolicitacaoAgendamento(AcaoAgendamento.Suspender, null, GatilhoAgendamento.QuandoAgentesTerminarem, null,
                PoliticaAgendamento.SolicitarAutorizacao, null),
            Dono);
        var ag = criado.Agendamento!;

        var todos = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            ctx.Relogio.Avancar(TimeSpan.FromSeconds(30));
            todos.AddRange(await ctx.CicloAsync());
        }

        Assert.Equal(EstadoAgendamentoProtegido.Pendente, ctx.Estado(ag));
        Assert.Empty(ctx.Energia.Transicoes);
        var aviso = Assert.Single(todos); // avisa uma única vez
        Assert.Contains("não foi possível confirmar o término dos agentes", aviso);

        // Agente ainda vivo: não dispara.
        ctx.Detector.Definir(Ctx.Ativo("Claude em execução", agentesEmExecucao: true, agentesEncerrados: false));
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(30));
        await ctx.CicloAsync();
        Assert.Equal(EstadoAgendamentoProtegido.Pendente, ctx.Estado(ag));

        // Evidência positiva de que nenhum agente vive, por 2 ciclos consecutivos.
        ctx.Detector.Definir(Ctx.Ocioso(agentesEncerrados: true));
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(30));
        await ctx.CicloAsync();
        Assert.Equal(EstadoAgendamentoProtegido.Pendente, ctx.Estado(ag));
        Assert.Empty(ctx.Energia.Transicoes);

        ctx.Relogio.Avancar(TimeSpan.FromSeconds(30));
        await ctx.CicloAsync();
        Assert.Equal(["Suspender"], ctx.Energia.Transicoes);
        Assert.Equal(EstadoAgendamentoProtegido.Concluido, ctx.Estado(ag));
    }

    [Fact]
    public async Task QuandoAgentesTerminarem_AgentesEncerradosMasCompilacaoAtiva_AindaSegueAPolitica()
    {
        using var ctx = new Ctx();
        ctx.Detector.Definir(Ctx.Ativo("MSBuild em execução", agentesEmExecucao: false, agentesEncerrados: true));
        var criado = await ctx.Agendador.CriarAsync(
            new SolicitacaoAgendamento(AcaoAgendamento.Desligar, null, GatilhoAgendamento.QuandoAgentesTerminarem, null,
                PoliticaAgendamento.SolicitarAutorizacao, null),
            Dono);

        for (var i = 0; i < 2; i++)
        {
            ctx.Relogio.Avancar(TimeSpan.FromSeconds(30));
            await ctx.CicloAsync();
        }

        Assert.Equal(EstadoAgendamentoProtegido.AguardandoAutorizacao, ctx.Estado(criado.Agendamento!));
        Assert.Empty(ctx.Energia.Transicoes);
    }

    // ------------------------------------------------------------------ atraso

    [Fact]
    public async Task ExecucaoAtrasada_AteCincoMinutosExecuta_AcimaPedeDecisaoENuncaExecutaEmBloco()
    {
        using var ctx = new Ctx();
        ctx.Detector.Definir(Ctx.Ocioso());
        var dentro = await ctx.CriarEnergiaAsync(AcaoAgendamento.Suspender, TimeSpan.FromMinutes(10), PoliticaAgendamento.SolicitarAutorizacao);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(14)); // 4 min de atraso (notebook suspenso)
        await ctx.CicloAsync();
        Assert.Equal(["Suspender"], ctx.Energia.Transicoes);
        Assert.Equal(EstadoAgendamentoProtegido.Concluido, ctx.Estado(dentro));

        var fora1 = await ctx.CriarEnergiaAsync(AcaoAgendamento.Hibernar, TimeSpan.FromMinutes(10), PoliticaAgendamento.SolicitarAutorizacao);
        var fora2 = await ctx.CriarEnergiaAsync(AcaoAgendamento.Suspender, TimeSpan.FromMinutes(11), PoliticaAgendamento.SolicitarAutorizacao);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(20)); // serviço parado: 9-10 min de atraso
        var avisos = await ctx.CicloAsync();

        Assert.Equal(EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao, ctx.Estado(fora1));
        Assert.Equal(EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao, ctx.Estado(fora2));
        Assert.Equal(["Suspender"], ctx.Energia.Transicoes); // nada novo
        Assert.All(avisos, a => Assert.Contains("/autorizar", a));
        Assert.Equal(2, avisos.Count);

        // Segue sem executar nos ciclos seguintes.
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(30));
        Assert.Empty(await ctx.CicloAsync());
        Assert.Equal(["Suspender"], ctx.Energia.Transicoes);

        // O dono decide executar agora (já pós-confirmação crítica).
        var autorizado = await ctx.Agendador.AutorizarAsync(fora1.IdCurto, Dono);
        Assert.True(autorizado.Sucesso);
        Assert.Equal(["Suspender", "Hibernar"], ctx.Energia.Transicoes);
    }

    [Fact]
    public async Task EnergiaDisparaUmaPorCiclo_NuncaEmBlocoAoVoltar()
    {
        using var ctx = new Ctx();
        ctx.Detector.Definir(Ctx.Ocioso());
        await ctx.CriarEnergiaAsync(AcaoAgendamento.Suspender, TimeSpan.FromMinutes(10), PoliticaAgendamento.SolicitarAutorizacao);
        await ctx.CriarEnergiaAsync(AcaoAgendamento.Hibernar, TimeSpan.FromMinutes(10), PoliticaAgendamento.SolicitarAutorizacao);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(11));

        await ctx.CicloAsync();
        Assert.Single(ctx.Energia.Transicoes);
        await ctx.CicloAsync();
        Assert.Equal(2, ctx.Energia.Transicoes.Count);
    }

    // ------------------------------------------------------------------ reinício do serviço em "Disparando"

    [Fact]
    public async Task ReinicioDoServico_ComEstadoDisparando_NaoReexecuta_ReiniciarViraConcluidoComAvisoDeRetorno()
    {
        using var ctx = new Ctx();
        ctx.Detector.Definir(Ctx.Ocioso());
        var reiniciar = await ctx.CriarEnergiaAsync(AcaoAgendamento.Reiniciar, TimeSpan.FromMinutes(1), PoliticaAgendamento.SolicitarAutorizacao);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        await ctx.CicloAsync();
        Assert.Equal(EstadoAgendamentoProtegido.Disparando, ctx.Estado(reiniciar));

        // Windows reiniciou: novo processo do serviço sobre o mesmo repositório.
        ctx.Energia.Limpar();
        var novo = ctx.NovoAgendador();
        var avisos = await novo.RecuperarAposInicioAsync();

        Assert.Equal(EstadoAgendamentoProtegido.Concluido, ctx.Estado(reiniciar));
        Assert.Contains("Windows voltou após reinício agendado", Assert.Single(avisos));
        Assert.Empty(await novo.AvaliarCicloAsync(ctx.Relogio.AgoraUtc.AddMinutes(5)));
        Assert.Empty(ctx.Energia.Transicoes);
        Assert.Contains(ctx.Obter(reiniciar).Historico, t => t.MotivoPtBr.Contains("Windows voltou após reinício agendado"));
    }

    [Fact]
    public async Task ReinicioDoServico_ComEstadoDisparando_DemaisAcoesViramInterrompidoSemReexecutar()
    {
        using var ctx = new Ctx();
        ctx.Detector.Definir(Ctx.Ocioso());
        var desligar = await ctx.CriarEnergiaAsync(AcaoAgendamento.Desligar, TimeSpan.FromMinutes(1), PoliticaAgendamento.SolicitarAutorizacao);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        await ctx.CicloAsync();
        Assert.Equal(EstadoAgendamentoProtegido.Disparando, ctx.Estado(desligar));

        var novo = ctx.NovoAgendador();
        var avisos = await novo.RecuperarAposInicioAsync();

        Assert.Equal(EstadoAgendamentoProtegido.Interrompido, ctx.Estado(desligar));
        Assert.Contains("INTERROMPIDO", Assert.Single(avisos));
        Assert.Empty(await novo.AvaliarCicloAsync(ctx.Relogio.AgoraUtc.AddMinutes(5)));
        Assert.Empty(ctx.Energia.Transicoes);
        Assert.Null(ctx.Acoes.ObterContagemPendente() is { Executado: true } ? ctx.Acoes.ObterContagemPendente() : null);
    }

    [Fact]
    public async Task ReinicioDoServico_PendentesPermanecemEPersistidosComAclEEscritaAtomica()
    {
        using var ctx = new Ctx();
        var ag = await ctx.CriarEnergiaAsync(AcaoAgendamento.Suspender, TimeSpan.FromHours(2), PoliticaAgendamento.AguardarConclusao);

        var novo = ctx.NovoAgendador();
        var lido = Assert.Single(novo.ListarAtivos());
        Assert.Equal(ag.Id, lido.Id);
        Assert.Equal(PoliticaAgendamento.AguardarConclusao, lido.Politica);
        Assert.True(File.Exists(Path.Combine(ctx.Diretorio, RepositorioAgendamentosProtegidos.NomeArquivoPadrao)));
        Assert.Empty(Directory.GetFiles(ctx.Diretorio, "*.tmp"));
    }

    // ------------------------------------------------------------------ aplicativos

    [Fact]
    public async Task FecharAplicativoAgendado_SempreExigeAutorizacao_AbrirExecutaDireto()
    {
        using var ctx = new Ctx();
        ctx.Detector.Definir(Ctx.Ocioso());
        var abrir = (await ctx.Agendador.CriarAsync(
            new SolicitacaoAgendamento(AcaoAgendamento.AbrirAplicativo, AplicativoSessaoAutorizado.Lumen, GatilhoAgendamento.AposIntervalo,
                BaseUtc.AddMinutes(10), PoliticaAgendamento.SolicitarAutorizacao, null), Dono)).Agendamento!;
        var fechar = (await ctx.Agendador.CriarAsync(
            new SolicitacaoAgendamento(AcaoAgendamento.FecharAplicativo, AplicativoSessaoAutorizado.OpenUsage, GatilhoAgendamento.AposIntervalo,
                BaseUtc.AddMinutes(10), PoliticaAgendamento.Cancelar, null), Dono)).Agendamento!;

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(10));
        var avisos = await ctx.CicloAsync();

        Assert.Equal(EstadoAgendamentoProtegido.Concluido, ctx.Estado(abrir));
        Assert.Equal([AplicativoSessaoAutorizado.Lumen], ctx.Processos.Aberturas);
        Assert.Equal(EstadoAgendamentoProtegido.AguardandoAutorizacao, ctx.Estado(fechar)); // mesmo com política Cancelar e sistema ocioso
        Assert.Empty(ctx.Processos.Fechamentos);
        Assert.Contains(avisos, a => a.Contains($"/autorizar {fechar.IdCurto}"));

        var autorizado = await ctx.Agendador.AutorizarAsync(fechar.IdCurto, Dono);
        Assert.True(autorizado.Sucesso);
        Assert.Equal([AplicativoSessaoAutorizado.OpenUsage], ctx.Processos.Fechamentos);
        Assert.Equal(EstadoAgendamentoProtegido.Concluido, ctx.Estado(fechar));
    }

    [Fact]
    public async Task FecharAplicativoAgendado_BloqueadoPorFailClosedDoN5_NaoFecha()
    {
        using var ctx = new Ctx(estadoAgente: EstadoTarefaAgente.EmExecucao);
        var fechar = (await ctx.Agendador.CriarAsync(
            new SolicitacaoAgendamento(AcaoAgendamento.FecharAplicativo, AplicativoSessaoAutorizado.Claude, GatilhoAgendamento.AposIntervalo,
                BaseUtc.AddMinutes(1), PoliticaAgendamento.SolicitarAutorizacao, null), Dono)).Agendamento!;
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        await ctx.CicloAsync();

        var autorizado = await ctx.Agendador.AutorizarAsync(fechar.IdCurto, Dono);
        Assert.False(autorizado.Sucesso);
        Assert.Contains("mantido aberto por segurança", autorizado.MensagemPtBr);
        Assert.Empty(ctx.Processos.Fechamentos);
        Assert.Equal(EstadoAgendamentoProtegido.Falhou, ctx.Estado(fechar));
    }

    [Fact]
    public async Task AgendarAppDoTelegram_VaiParaOAgendadorProtegido_ENaoParaOAgendadorLegadoDoN5()
    {
        using var ctx = new Ctx();
        await ctx.MensagemAsync("/agendarapp abrir lumen em 30m");
        await ctx.ConfirmarUltimaAsync();

        Assert.Single(ctx.Agendador.ListarAtivos());
        Assert.Empty(ctx.Apps.ObterEstadoAtual().Agendamentos);
        var lista = await ctx.MensagemAsync("/agendarapp listar");
        Assert.Contains("abrir app Lumen", lista.RespostaEnviadaPtBr);
    }

    // ------------------------------------------------------------------ D20 e confirmação crítica pelo gateway real

    [Fact]
    public async Task D20_ComandoExpiradoNaoRemoveAgendamentoConfirmado_GatewayLeDoRepositorio()
    {
        using var ctx = new Ctx();
        var ag = await ctx.CriarEnergiaAsync(AcaoAgendamento.Suspender, TimeSpan.FromHours(2), PoliticaAgendamento.SolicitarAutorizacao);

        // Sem DefinirAgendamentosConfirmados: a fonte é o repositório.
        Assert.Single(ctx.Gateway.ObterAgendamentosConfirmados());

        var expirado = await ctx.MensagemAsync("/agendar hibernar 23:00", enviadoEmUtc: ctx.Relogio.AgoraUtc.AddSeconds(-120));
        Assert.True(expirado.DescartadaPorExpiracao);
        Assert.Contains(expirado.AgendamentosPreservados, a => a.AgendamentoId == ag.IdCurto);
        Assert.Contains("preservados", expirado.RespostaEnviadaPtBr);

        Assert.Single(ctx.Agendador.ListarAtivos());
        Assert.Equal(EstadoAgendamentoProtegido.Pendente, ctx.Estado(ag));
        Assert.Empty(ctx.Transporte.ObterMensagensComBotoes()); // comando expirado não gera confirmação

        // Confirmação expirada de um novo pedido também não afeta o confirmado.
        await ctx.MensagemAsync("/agendar hibernar 23:00");
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(61));
        var confirmacaoExpirada = await ctx.ConfirmarUltimaAsync();
        Assert.True(confirmacaoExpirada.DescartadaPorExpiracao);
        Assert.Single(ctx.Agendador.ListarAtivos());
        Assert.Equal(EstadoAgendamentoProtegido.Pendente, ctx.Estado(ag));

        var status = await ctx.MensagemAsync("/status");
        Assert.Contains("Agendamentos confirmados preservados: 1", status.RespostaEnviadaPtBr);
    }

    [Fact]
    public async Task Agendar_ExigeConfirmacaoCriticaDe60sUsoUnico_SoPersisteAposConfirmar()
    {
        using var ctx = new Ctx();
        var pedido = await ctx.MensagemAsync("/agendar desligar 22:30 prazo 45m");
        Assert.Contains("Confirmação necessária", pedido.RespostaEnviadaPtBr);
        Assert.Contains("Agendar:", pedido.RespostaEnviadaPtBr);
        Assert.Empty(ctx.Agendador.Listar()); // nada persistido antes de confirmar

        var confirmou = await ctx.ConfirmarUltimaAsync();
        var criado = Assert.Single(ctx.Agendador.ListarAtivos());
        Assert.Contains("criado", confirmou.RespostaEnviadaPtBr);
        Assert.Equal(AcaoAgendamento.Desligar, criado.Acao);
        Assert.Equal(PoliticaAgendamento.AguardarPrazoEHibernar, criado.Politica);
        Assert.Equal(TimeSpan.FromMinutes(45), criado.PrazoHibernacao);
        Assert.Equal(GatilhoAgendamento.HorarioFixo, criado.Gatilho);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 22, 30, 0, TimeSpan.Zero), criado.ExecutarEmUtc);
        Assert.Equal(Dono, criado.UsuarioId);
        Assert.Equal(6, criado.IdCurto.Length);

        // Uso único: repetir o mesmo botão não cria outro.
        var reuso = await ctx.ConfirmarUltimaAsync();
        Assert.Contains("já utilizada", reuso.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.Single(ctx.Agendador.Listar());

        // Pedido sem confirmar em 60 s: nada persiste.
        await ctx.MensagemAsync("/agendar suspender em 3h");
        ctx.Relogio.Avancar(TimeSpan.FromSeconds(61));
        await ctx.ConfirmarUltimaAsync();
        Assert.Single(ctx.Agendador.Listar());
    }

    [Fact]
    public async Task Agendar_ArgumentosInvalidosOuHibernacaoIndisponivel_NaoGeramConfirmacao()
    {
        using var ctx = new Ctx();
        foreach (var texto in new[]
        {
            "/agendar", "/agendar dormir 22:00", "/agendar desligar 25:99", "/agendar desligar em abc",
            "/agendar desligar 22:00 qualquer", "/agendar desligar 22:00 aguardar extra", "/agendar desligar 22:00 prazo 2m"
        })
        {
            var r = await ctx.MensagemAsync(texto);
            Assert.DoesNotContain("Confirmação necessária", r.RespostaEnviadaPtBr);
        }

        ctx.Energia.Hibernacao = false;
        var recusado = await ctx.MensagemAsync("/agendar desligar 22:00 prazo 60m");
        Assert.Contains("Hibernação indisponível", recusado.RespostaEnviadaPtBr);
        Assert.Empty(ctx.Transporte.ObterMensagensComBotoes());
        Assert.Empty(ctx.Agendador.Listar());
    }

    [Fact]
    public async Task Autorizar_ExigeConfirmacaoCriticaDe60s_ExpiradaNaoExecuta_UsoUnico()
    {
        using var ctx = new Ctx();
        ctx.Detector.Definir(Ctx.Ativo("Claude em execução"));
        var ag = await ctx.CriarEnergiaAsync(AcaoAgendamento.Suspender, TimeSpan.FromMinutes(1), PoliticaAgendamento.SolicitarAutorizacao);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        await ctx.CicloAsync();
        Assert.Equal(EstadoAgendamentoProtegido.AguardandoAutorizacao, ctx.Estado(ag));

        var pedido = await ctx.MensagemAsync($"/autorizar {ag.IdCurto}");
        Assert.Contains("Confirmação necessária", pedido.RespostaEnviadaPtBr);
        Assert.Empty(ctx.Energia.Transicoes); // só o comando não executa nada
        Assert.Equal(EstadoAgendamentoProtegido.AguardandoAutorizacao, ctx.Estado(ag));

        ctx.Relogio.Avancar(TimeSpan.FromSeconds(61));
        var expirada = await ctx.ConfirmarUltimaAsync();
        Assert.True(expirada.DescartadaPorExpiracao);
        Assert.Empty(ctx.Energia.Transicoes);
        Assert.Equal(EstadoAgendamentoProtegido.AguardandoAutorizacao, ctx.Estado(ag));

        await ctx.MensagemAsync($"/autorizar {ag.IdCurto}");
        var ok = await ctx.ConfirmarUltimaAsync();
        Assert.False(ok.DescartadaPorExpiracao);
        Assert.Equal(["Suspender"], ctx.Energia.Transicoes);
        Assert.Equal(EstadoAgendamentoProtegido.Concluido, ctx.Estado(ag));

        var reuso = await ctx.ConfirmarUltimaAsync();
        Assert.Contains("já utilizada", reuso.RespostaEnviadaPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.Single(ctx.Energia.Transicoes);
    }

    [Fact]
    public async Task Autorizar_AgendamentoInexistenteOuNaoAguardando_NaoGeraConfirmacao()
    {
        using var ctx = new Ctx();
        var ag = await ctx.CriarEnergiaAsync(AcaoAgendamento.Suspender, TimeSpan.FromHours(1), PoliticaAgendamento.SolicitarAutorizacao);

        var inexistente = await ctx.MensagemAsync("/autorizar zzzzzz");
        Assert.DoesNotContain("Confirmação necessária", inexistente.RespostaEnviadaPtBr);
        var pendente = await ctx.MensagemAsync($"/autorizar {ag.IdCurto}");
        Assert.DoesNotContain("Confirmação necessária", pendente.RespostaEnviadaPtBr);
        Assert.Contains("não está aguardando autorização", pendente.RespostaEnviadaPtBr);
        Assert.Empty(ctx.Transporte.ObterMensagensComBotoes());
    }

    [Fact]
    public async Task CancelarAgendamento_NaoExigeConfirmacao_ListaEAjudaAtualizadas_SemLigar()
    {
        using var ctx = new Ctx();
        var ag = await ctx.CriarEnergiaAsync(AcaoAgendamento.Suspender, TimeSpan.FromHours(1), PoliticaAgendamento.SolicitarAutorizacao);

        var lista = await ctx.MensagemAsync("/agendamentos");
        Assert.Contains(ag.IdCurto, lista.RespostaEnviadaPtBr);

        var cancelou = await ctx.MensagemAsync($"/cancelaragendamento {ag.IdCurto}");
        Assert.Contains("cancelado", cancelou.RespostaEnviadaPtBr);
        Assert.Equal(EstadoAgendamentoProtegido.Cancelado, ctx.Estado(ag));
        Assert.Empty(ctx.Transporte.ObterMensagensComBotoes());

        var outra = await ctx.MensagemAsync($"/cancelaragendamento {ag.IdCurto}");
        Assert.Contains("não encontrado", outra.RespostaEnviadaPtBr);

        var ajuda = (await ctx.MensagemAsync("/ajuda")).RespostaEnviadaPtBr!;
        Assert.Contains("/agendar <desligar|reiniciar|hibernar|suspender>", ajuda);
        Assert.Contains("/autorizar", ajuda);
        Assert.Contains("/cancelaragendamento", ajuda);
        Assert.Contains("/agendamentos", ajuda);
        Assert.DoesNotContain("/ligar", ajuda);
    }

    [Fact]
    public async Task ComandoDeTerceiro_NaoCriaNemAutorizaNada()
    {
        using var ctx = new Ctx();
        var ag = await ctx.CriarEnergiaAsync(AcaoAgendamento.Suspender, TimeSpan.FromHours(1), PoliticaAgendamento.SolicitarAutorizacao);
        var terceiro = await ctx.Gateway.ProcessarAtualizacaoAsync(
            new AtualizacaoTelegram(900, TipoAtualizacaoTelegram.Mensagem, 555, TipoChatTelegram.Privado, 555, "x", "X",
                $"/cancelaragendamento {ag.IdCurto}", null, null, ctx.Relogio.AgoraUtc), 999);
        Assert.False(terceiro.Autorizada);
        Assert.Equal(EstadoAgendamentoProtegido.Pendente, ctx.Estado(ag));
    }

    // ------------------------------------------------------------------ worker e DI real

    [Fact]
    public async Task Worker_NotificaODonoComOrientacaoDeComandos_SemBotoes_ERecuperaNoInicio()
    {
        using var ctx = new Ctx();
        ctx.Detector.Definir(Ctx.Ativo("Claude em execução"));
        var ag = await ctx.CriarEnergiaAsync(AcaoAgendamento.Desligar, TimeSpan.FromMinutes(1), PoliticaAgendamento.SolicitarAutorizacao);
        var worker = ctx.CriarWorker();

        await worker.ExecutarRecuperacaoInicialAsync(CancellationToken.None);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        await worker.ExecutarCicloAsync(CancellationToken.None);

        var msg = Assert.Single(ctx.Transporte.ObterMensagensEnviadas(), m => m.TextoPtBr.Contains("aguarda sua autorização"));
        Assert.Equal(Dono, msg.ChatId);
        Assert.Contains($"/autorizar {ag.IdCurto}", msg.TextoPtBr);
        Assert.Empty(ctx.Transporte.ObterMensagensComBotoes());
        Assert.Empty(ctx.Energia.Transicoes);
    }

    [Fact]
    public async Task DiReal_RegistraWorkerComoHostedService_ConectaGatewayAoRepositorioEUsaDetectorFailClosed()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"NotebookBot_N6_DI_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AdicionarServicosNotebookBot(op =>
            {
                op.CaminhoDiretorioDados = dir;
                op.NomePipe = $"NotebookBot.N6.{Guid.NewGuid():N}";
                op.SidProprietarioAutorizado = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
            });

            await using var provider = services.BuildServiceProvider();
            Assert.Contains(provider.GetServices<IHostedService>(), s => s is MonitorAutomacoesWorker);
            Assert.IsType<DetectorAtividadeIndisponivel>(provider.GetRequiredService<IDetectorAtividade>());
            var relatorio = await provider.GetRequiredService<IDetectorAtividade>().AvaliarAsync();
            Assert.Equal(EstadoAtividade.Desconhecida, relatorio.Estado);
            Assert.Null(relatorio.AgentesConfirmadamenteEncerrados);

            var agendador = provider.GetRequiredService<GerenciadorAgendamentosProtegidos>();
            var gateway = provider.GetRequiredService<GatewayTelegram>();
            var relogio = provider.GetRequiredService<IRelogio>();
            Assert.Empty(gateway.ObterAgendamentosConfirmados());

            var criado = await agendador.CriarAsync(
                new SolicitacaoAgendamento(AcaoAgendamento.AbrirAplicativo, AplicativoSessaoAutorizado.Lumen, GatilhoAgendamento.AposIntervalo,
                    relogio.AgoraUtc.AddHours(1), PoliticaAgendamento.SolicitarAutorizacao, null),
                Dono);
            Assert.True(criado.Sucesso);

            Assert.Single(gateway.ObterAgendamentosConfirmados());
            Assert.True(File.Exists(Path.Combine(dir, RepositorioAgendamentosProtegidos.NomeArquivoPadrao)));
            Assert.NotNull(provider.GetRequiredService<ControladorInteligente>());
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    // ------------------------------------------------------------------ interpretador de comandos

    [Theory]
    [InlineData("desligar", "22:30", null, GatilhoAgendamento.HorarioFixo, PoliticaAgendamento.SolicitarAutorizacao)]
    [InlineData("reiniciar", "em", "2h30m", GatilhoAgendamento.AposIntervalo, PoliticaAgendamento.SolicitarAutorizacao)]
    [InlineData("hibernar", "quando-agentes-terminarem", null, GatilhoAgendamento.QuandoAgentesTerminarem, PoliticaAgendamento.SolicitarAutorizacao)]
    public void Interpretador_AceitaOsTresGatilhos(string acao, string quando, string? duracao, GatilhoAgendamento gatilho, PoliticaAgendamento politica)
    {
        var args = duracao is null ? new[] { acao, quando } : [acao, quando, duracao];
        Assert.True(InterpretadorAgendamento.TentarInterpretarAgendar(args, BaseUtc, TimeZoneInfo.Utc, out var s, out _));
        Assert.Equal(gatilho, s!.Gatilho);
        Assert.Equal(politica, s.Politica);
        if (gatilho == GatilhoAgendamento.AposIntervalo)
        {
            Assert.Equal(BaseUtc.AddHours(2).AddMinutes(30), s.ExecutarEmUtc);
        }
    }

    [Fact]
    public void Interpretador_HorarioPassadoVaiParaAmanha_EFusoLocalEhRespeitado()
    {
        Assert.True(InterpretadorAgendamento.TentarInterpretarHorarioLocal("17:00", BaseUtc, TimeZoneInfo.Utc, out var amanha));
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 17, 0, 0, TimeSpan.Zero), amanha);

        var fuso = TimeZoneInfo.CreateCustomTimeZone("teste-3", TimeSpan.FromHours(-3), "teste", "teste");
        Assert.True(InterpretadorAgendamento.TentarInterpretarHorarioLocal("22:00", BaseUtc, fuso, out var local));
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 1, 0, 0, TimeSpan.Zero), local); // 22:00 em UTC-3 = 01:00Z
    }

    [Fact]
    public void Interpretador_PoliticasEPrazo()
    {
        Assert.True(InterpretadorAgendamento.TentarInterpretarAgendar(["desligar", "22:00", "prazo", "90m"], BaseUtc, TimeZoneInfo.Utc, out var a, out _));
        Assert.Equal(PoliticaAgendamento.AguardarPrazoEHibernar, a!.Politica);
        Assert.Equal(TimeSpan.FromMinutes(90), a.PrazoHibernacao);
        Assert.True(InterpretadorAgendamento.TentarInterpretarAgendar(["desligar", "22:00", "prazo"], BaseUtc, TimeZoneInfo.Utc, out var b, out _));
        Assert.Null(b!.PrazoHibernacao); // padrão de 60 min aplicado na criação
        Assert.True(InterpretadorAgendamento.TentarInterpretarAgendar(["desligar", "22:00", "aguardar"], BaseUtc, TimeZoneInfo.Utc, out var c, out _));
        Assert.Equal(PoliticaAgendamento.AguardarConclusao, c!.Politica);
        Assert.True(InterpretadorAgendamento.TentarInterpretarAgendar(["desligar", "22:00", "cancelar"], BaseUtc, TimeZoneInfo.Utc, out var d, out _));
        Assert.Equal(PoliticaAgendamento.Cancelar, d!.Politica);
    }

    // ------------------------------------------------------------------ /inteligente

    [Fact]
    public void AvaliadorInteligente_RegrasNaOrdemDoItem12_ESensorIndisponivelNaoCasa()
    {
        var av = new AvaliadorRegrasInteligente(TimeZoneInfo.Utc);
        var meiaNoite = new DateTimeOffset(2026, 12, 14, 0, 30, 0, TimeSpan.Zero);
        var tarde = new DateTimeOffset(2026, 12, 13, 15, 0, 0, TimeSpan.Zero);

        // 1 vence sobre 2 e 4.
        Assert.Equal("economico", av.Avaliar(new ContextoInteligente(meiaNoite, false, 20, 90, true, EstadoTampa.Fechada, 3600)));
        // bateria 21% não casa a regra 1; 2 casa.
        Assert.Equal("modoia", av.Avaliar(new ContextoInteligente(tarde, false, 21, null, true, EstadoTampa.Fechada, null)));
        Assert.Equal("desempenho", av.Avaliar(new ContextoInteligente(tarde, true, 100, 70, false, EstadoTampa.Aberta, null)));
        Assert.Equal("equilibrado", av.Avaliar(new ContextoInteligente(tarde, true, 100, 69.9, false, EstadoTampa.Aberta, null)));
        Assert.Equal("noturno", av.Avaliar(new ContextoInteligente(meiaNoite, true, 100, 10, false, EstadoTampa.Aberta, 900)));
        Assert.Equal("equilibrado", av.Avaliar(new ContextoInteligente(meiaNoite, true, 100, 10, false, EstadoTampa.Aberta, 899)));
        Assert.Equal("equilibrado", av.Avaliar(new ContextoInteligente(tarde, true, 100, 10, false, EstadoTampa.Aberta, 7200)));
        Assert.Equal("noturno", av.Avaliar(new ContextoInteligente(new DateTimeOffset(2026, 12, 13, 23, 0, 0, TimeSpan.Zero), null, null, null, null, EstadoTampa.Indisponivel, 1000)));
        Assert.Equal("equilibrado", av.Avaliar(new ContextoInteligente(new DateTimeOffset(2026, 12, 13, 7, 0, 0, TimeSpan.Zero), null, null, null, null, EstadoTampa.Indisponivel, 1000)));

        // Sensores indisponíveis: regras 1, 2 e 3 não casam.
        Assert.Equal("equilibrado", av.Avaliar(new ContextoInteligente(tarde, null, null, null, null, EstadoTampa.Indisponivel, null)));
        Assert.Equal("equilibrado", av.Avaliar(new ContextoInteligente(tarde, null, 5, null, true, EstadoTampa.Indisponivel, null)));
    }

    [Fact]
    public void AvaliadorInteligente_UsaOFusoInjetadoParaAHoraLocal()
    {
        var fuso = TimeZoneInfo.CreateCustomTimeZone("teste-3", TimeSpan.FromHours(-3), "teste", "teste");
        var av = new AvaliadorRegrasInteligente(fuso);
        // 02:30Z = 23:30 em UTC-3 -> noite.
        var noiteLocal = new DateTimeOffset(2026, 12, 14, 2, 30, 0, TimeSpan.Zero);
        Assert.Equal("noturno", av.Avaliar(new ContextoInteligente(noiteLocal, true, 100, 1, false, EstadoTampa.Aberta, 1000)));
        // 12:00Z = 09:00 em UTC-3 -> dia.
        var diaLocal = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal("equilibrado", av.Avaliar(new ContextoInteligente(diaLocal, true, 100, 1, false, EstadoTampa.Aberta, 1000)));
    }

    [Fact]
    public void BufferCpu_MediaSoComCoberturaDeCincoMinutos()
    {
        var buffer = new BufferCpuTelemetria();
        buffer.Registrar(BaseUtc, 90);
        buffer.Registrar(BaseUtc.AddSeconds(30), 90);
        buffer.Registrar(BaseUtc.AddSeconds(60), 90);
        Assert.Null(buffer.Media(BaseUtc.AddSeconds(60))); // 1 min de cobertura não vale como "5 min"

        for (var s = 90; s <= 300; s += 30)
        {
            buffer.Registrar(BaseUtc.AddSeconds(s), 70);
        }

        var media = buffer.Media(BaseUtc.AddSeconds(300));
        Assert.NotNull(media);
        Assert.InRange(media!.Value, 70, 90);
        buffer.Registrar(BaseUtc.AddSeconds(300), 10); // amostra repetida é ignorada
        Assert.Equal(media, buffer.Media(BaseUtc.AddSeconds(300)));
    }

    [Fact]
    public async Task Inteligente_SelecaoManualPrevaleceAteReativar_ENuncaAplicaAutomaticamenteEnquantoManual()
    {
        using var ctx = new Ctx();
        var inteligente = ctx.CriarInteligente();
        ctx.Agregador.Snapshot = Ctx.Snapshot(ctx.Relogio.AgoraUtc, naTomada: false, bateria: 15);

        // Inicialmente a seleção manual prevalece: nada é aplicado.
        var ciclo0 = await inteligente.ExecutarCicloAsync();
        Assert.Equal(ResultadoCicloInteligente.NaoAtivo, ciclo0.Resultado);
        Assert.Equal(0, ctx.Tela.Ajustes);

        // Reativa /inteligente: bateria 15% -> econômico.
        ctx.Perfis.ReativarInteligente();
        var ciclo1 = await inteligente.ExecutarCicloAsync();
        Assert.Equal(ResultadoCicloInteligente.Aplicado, ciclo1.Resultado);
        Assert.Equal("economico", ctx.Perfis.PerfilAtivoId);
        Assert.Equal(ModoPrecedenciaPerfil.InteligenteAtivo, ctx.Perfis.ModoPrecedencia);

        // O dono escolhe manualmente /desempenho: a automação para até reativar.
        await ctx.Perfis.AplicarPerfilAsync("desempenho", origemAutomatica: false);
        Assert.Equal(ModoPrecedenciaPerfil.ManualPrevalece, ctx.Perfis.ModoPrecedencia);
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(30));
        ctx.Agregador.Snapshot = Ctx.Snapshot(ctx.Relogio.AgoraUtc, naTomada: false, bateria: 10);
        var ciclo2 = await inteligente.ExecutarCicloAsync();
        Assert.Equal(ResultadoCicloInteligente.NaoAtivo, ciclo2.Resultado);
        Assert.Equal("desempenho", ctx.Perfis.PerfilAtivoId);

        // Reativado, volta a valer a primeira regra que casa.
        ctx.Perfis.ReativarInteligente();
        ctx.Agregador.Snapshot = Ctx.Snapshot(ctx.Relogio.AgoraUtc, naTomada: false, bateria: 10);
        var ciclo3 = await inteligente.ExecutarCicloAsync();
        Assert.Equal(ResultadoCicloInteligente.Aplicado, ciclo3.Resultado);
        Assert.Equal("economico", ctx.Perfis.PerfilAtivoId);
    }

    [Fact]
    public async Task Inteligente_PermanenciaMinimaDe10MinEvitaAlternancia()
    {
        using var ctx = new Ctx();
        var inteligente = ctx.CriarInteligente();
        ctx.Perfis.ReativarInteligente();
        ctx.Agregador.Snapshot = Ctx.Snapshot(ctx.Relogio.AgoraUtc, naTomada: false, bateria: 15);
        Assert.Equal(ResultadoCicloInteligente.Aplicado, (await inteligente.ExecutarCicloAsync()).Resultado);
        Assert.Equal("economico", ctx.Perfis.PerfilAtivoId);

        // 5 min depois a tomada foi conectada: a regra pediria equilibrado, mas a permanência segura a troca.
        ctx.Relogio.Avancar(TimeSpan.FromMinutes(5));
        ctx.Agregador.Snapshot = Ctx.Snapshot(ctx.Relogio.AgoraUtc, naTomada: true, bateria: 15);
        var cedo = await inteligente.ExecutarCicloAsync();
        Assert.Equal(ResultadoCicloInteligente.AguardandoPermanencia, cedo.Resultado);
        Assert.Equal("economico", ctx.Perfis.PerfilAtivoId);

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(4));
        ctx.Agregador.Snapshot = Ctx.Snapshot(ctx.Relogio.AgoraUtc, naTomada: true, bateria: 15);
        Assert.Equal(ResultadoCicloInteligente.AguardandoPermanencia, (await inteligente.ExecutarCicloAsync()).Resultado);

        ctx.Relogio.Avancar(TimeSpan.FromMinutes(1));
        ctx.Agregador.Snapshot = Ctx.Snapshot(ctx.Relogio.AgoraUtc, naTomada: true, bateria: 15);
        Assert.Equal(ResultadoCicloInteligente.Aplicado, (await inteligente.ExecutarCicloAsync()).Resultado);
        Assert.Equal("equilibrado", ctx.Perfis.PerfilAtivoId);
    }

    [Fact]
    public async Task Inteligente_SnapshotAntigoOuSensorIndisponivel_NaoCasaRegraDependente()
    {
        using var ctx = new Ctx();
        var inteligente = ctx.CriarInteligente();
        ctx.Perfis.ReativarInteligente();

        // Snapshot de 10 min atrás é ignorado: bateria baixa não é usada.
        ctx.Agregador.Snapshot = Ctx.Snapshot(ctx.Relogio.AgoraUtc.AddMinutes(-10), naTomada: false, bateria: 5);
        var r = await inteligente.ExecutarCicloAsync();
        Assert.Equal(ResultadoCicloInteligente.SemMudanca, r.Resultado);
        Assert.Equal("equilibrado", ctx.Perfis.PerfilAtivoId);

        // Detector com agentes ativos + tampa fechada -> modoia.
        ctx.Detector.Definir(Ctx.Ativo("Claude em execução", agentesEmExecucao: true, agentesEncerrados: false));
        ctx.Agregador.Snapshot = Ctx.Snapshot(ctx.Relogio.AgoraUtc, naTomada: true, bateria: 80, tampaFechada: true);
        Assert.Equal(ResultadoCicloInteligente.Aplicado, (await inteligente.ExecutarCicloAsync()).Resultado);
        Assert.Equal("modoia", ctx.Perfis.PerfilAtivoId);
    }

    // ================================================================== infraestrutura de teste

    private sealed class Ctx : IDisposable
    {
        private long _proximoUpdate = 1000;
        private readonly ICofreCredenciais _cofre = new CofreFalso();
        private readonly GerenciadorVinculoTelegram _vinculo;

        public Ctx(EstadoTarefaAgente estadoAgente = EstadoTarefaAgente.Ocioso)
        {
            Diretorio = Path.Combine(Path.GetTempPath(), $"NotebookBot_N6_{Guid.NewGuid():N}");
            Directory.CreateDirectory(Diretorio);
            Relogio = new RelogioFalso(BaseUtc);
            Energia = new EnergiaFalsa();
            Detector = new DetectorFalso(Relogio);
            Agregador = new AgregadorFalso();
            Tela = new TelaFalsa();
            Processos = new ProcessosFalsos();
            Repo = new RepositorioAgendamentosProtegidos(Diretorio, Relogio);
            Transporte = new TransporteTelegramSimulado();
            Transporte.RegistrarBot("123:token-teste", new IdentidadeBotTelegram(999, "notebook_bot_teste", "Notebook Bot Teste"));
            Perfis = new GerenciadorPerfisEnergia(Tela, Energia);
            Acoes = NovasAcoes();
            Apps = new GerenciadorAplicativosEAgentes(
                new RepositorioEstadoAplicativos(Diretorio, Relogio),
                Processos,
                new AgenteFixo(estadoAgente),
                new CotasVazias(),
                Relogio,
                new InicioFalso());
            Agendador = NovoAgendador();
            _vinculo = new GerenciadorVinculoTelegram(Relogio, _cofre, new RepositorioConfiguracaoSegura(Diretorio), Transporte);
            VincularDono();
            var roteador = new RoteadorComandosTelegram(
                gerenciadorPerfis: Perfis,
                gerenciadorAcoes: Acoes,
                gerenciadorAplicativos: Apps,
                gerenciadorAgendamentos: Agendador);
            Gateway = new GatewayTelegram(
                Relogio, _cofre, Transporte, _vinculo, new AvaliadorExpiracaoComandos(Relogio), roteador,
                fonteAgendamentosConfirmados: Agendador);
        }

        public string Diretorio { get; }
        public RelogioFalso Relogio { get; }
        public EnergiaFalsa Energia { get; }
        public DetectorFalso Detector { get; }
        public AgregadorFalso Agregador { get; }
        public TelaFalsa Tela { get; }
        public ProcessosFalsos Processos { get; }
        public RepositorioAgendamentosProtegidos Repo { get; }
        public TransporteTelegramSimulado Transporte { get; }
        public GerenciadorPerfisEnergia Perfis { get; }
        public GerenciadorAcoesEnergia Acoes { get; private set; }
        public GerenciadorAplicativosEAgentes Apps { get; }
        public GerenciadorAgendamentosProtegidos Agendador { get; private set; }
        public GatewayTelegram Gateway { get; }
        public EstadoAgendamentoProtegido? EstadoGravadoNaAcao { get; set; }

        private GerenciadorAcoesEnergia NovasAcoes()
            => new(Energia, Relogio, (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));

        /// <summary>Simula o reinício do processo do serviço: novos gerenciadores sobre o mesmo repositório em disco.</summary>
        public GerenciadorAgendamentosProtegidos NovoAgendador()
        {
            Acoes = NovasAcoes();
            Agendador = new GerenciadorAgendamentosProtegidos(
                Repo, Relogio, Detector, Acoes, Energia, Apps, fusoLocal: TimeZoneInfo.Utc);
            return Agendador;
        }

        public ControladorInteligente CriarInteligente()
            => new(Perfis, Relogio, Agregador, Detector, new AvaliadorRegrasInteligente(TimeZoneInfo.Utc), fuso: TimeZoneInfo.Utc);

        public MonitorAutomacoesWorker CriarWorker()
            => new(NullLogger<MonitorAutomacoesWorker>.Instance, Relogio, Agendador, CriarInteligente(), _cofre, Transporte, _vinculo);

        public Task<IReadOnlyList<string>> CicloAsync() => Agendador.AvaliarCicloAsync(Relogio.AgoraUtc);

        public async Task<AgendamentoProtegido> CriarEnergiaAsync(
            AcaoAgendamento acao,
            TimeSpan apos,
            PoliticaAgendamento politica,
            TimeSpan? prazo = null)
        {
            var r = await Agendador.CriarAsync(
                new SolicitacaoAgendamento(acao, null, GatilhoAgendamento.AposIntervalo, Relogio.AgoraUtc.Add(apos), politica, prazo),
                Dono);
            Assert.True(r.Sucesso, r.MensagemPtBr);
            return r.Agendamento!;
        }

        public AgendamentoProtegido Obter(AgendamentoProtegido ag) =>
            Repo.CarregarOuCriarPadrao().Agendamentos.Single(a => a.Id == ag.Id);

        public EstadoAgendamentoProtegido Estado(AgendamentoProtegido ag) => Obter(ag).Estado;

        public Task<ResultadoProcessamentoAtualizacao> MensagemAsync(string texto, DateTimeOffset? enviadoEmUtc = null)
            => Gateway.ProcessarAtualizacaoAsync(
                new AtualizacaoTelegram(++_proximoUpdate, TipoAtualizacaoTelegram.Mensagem, Dono, TipoChatTelegram.Privado, Dono,
                    "rafa", "Rafa", texto, null, null, enviadoEmUtc ?? Relogio.AgoraUtc),
                999);

        /// <summary>Clica em "Confirmar ação" do último pedido de confirmação enviado ao dono.</summary>
        public Task<ResultadoProcessamentoAtualizacao> ConfirmarUltimaAsync()
        {
            var ultimo = Transporte.ObterMensagensComBotoes().Last();
            var dados = ultimo.Botoes[0][0].DadosCallback;
            var id = ++_proximoUpdate;
            return Gateway.ProcessarAtualizacaoAsync(
                new AtualizacaoTelegram(id, TipoAtualizacaoTelegram.CallbackQuery, Dono, TipoChatTelegram.Privado, Dono,
                    "rafa", "Rafa", null, $"cb-{id}", dados, Relogio.AgoraUtc),
                999);
        }

        private void VincularDono()
        {
            var desafio = _vinculo.GerarDesafioLocal();
            var (aceito, solicitacao, _) = _vinculo.ProcessarTentativaDesafioTelegram(
                new AtualizacaoTelegram(1, TipoAtualizacaoTelegram.Mensagem, Dono, TipoChatTelegram.Privado, Dono, "rafa", "Rafa",
                    $"/vincular {desafio.CodigoTemporario}", null, null, Relogio.AgoraUtc),
                desafio.CodigoTemporario);
            Assert.True(aceito && solicitacao is not null);
            var (vinculado, _, _) = _vinculo.ConfirmarVinculoLocalAsync(solicitacao!.SolicitacaoId, Dono).GetAwaiter().GetResult();
            Assert.True(vinculado);
        }

        public void Dispose()
        {
            if (Directory.Exists(Diretorio))
            {
                Directory.Delete(Diretorio, recursive: true);
            }
        }

        // -------------------------------------------------- relatórios do detector

        public static RelatorioAtividade Ocioso(bool? agentesEncerrados = null) => new(
            EstadoAtividade.Ociosa, [], [], ["arquivos não salvos"],
            AgentesEmExecucao: false, AgentesConfirmadamenteEncerrados: agentesEncerrados ?? true,
            SegundosOciosoSessao: 1200, AvaliadoEmUtc: BaseUtc);

        public static RelatorioAtividade Ativo(string descricao, bool agentesEmExecucao = true, bool? agentesEncerrados = false) => new(
            EstadoAtividade.Ativa, [new ItemAtividade(TipoAtividade.Agente, descricao)], [], ["arquivos não salvos"],
            AgentesEmExecucao: agentesEmExecucao, AgentesConfirmadamenteEncerrados: agentesEncerrados,
            SegundosOciosoSessao: 10, AvaliadoEmUtc: BaseUtc);

        public static RelatorioAtividade Desconhecido(string fonte = "sessão do usuário indisponível") => new(
            EstadoAtividade.Desconhecida, [], [fonte], ["arquivos não salvos"],
            AgentesEmExecucao: false, AgentesConfirmadamenteEncerrados: null,
            SegundosOciosoSessao: null, AvaliadoEmUtc: BaseUtc);

        public static SnapshotSistema Snapshot(DateTimeOffset coletadoEm, bool naTomada, int bateria, bool? tampaFechada = null, double cpu = 10)
            => new(
                coletadoEm,
                DesempenhoSistema.Indisponivel() with { UsoCpuPercentual = ValorTelemetria<double>.Medido(cpu, "%") },
                BateriaSistema.Indisponivel() with
                {
                    CarregadorConectado = ValorTelemetria<bool>.Medido(naTomada),
                    NivelPercentual = ValorTelemetria<double>.Medido(bateria, "%")
                },
                TermicoSistema.Indisponivel(),
                RedeSistema.Indisponivel(),
                tampaFechada is null
                    ? SamsungSistema.Indisponivel()
                    : SamsungSistema.Indisponivel() with { TampaFechada = ValorTelemetria<bool>.Medido(tampaFechada.Value) },
                []);
    }

    // -------------------------------------------------- fakes

    private sealed class DetectorFalso(RelogioFalso relogio) : IDetectorAtividade
    {
        private RelatorioAtividade _atual = Ctx.Ocioso();
        public bool Lancar { get; set; }
        public int Consultas { get; private set; }

        public void Definir(RelatorioAtividade relatorio) => _atual = relatorio;

        public Task<RelatorioAtividade> AvaliarAsync(CancellationToken cancellationToken = default)
        {
            Consultas++;
            if (Lancar)
            {
                throw new InvalidOperationException("falha simulada do detector");
            }

            return Task.FromResult(_atual with { AvaliadoEmUtc = relogio.AgoraUtc });
        }
    }

    private sealed class AgregadorFalso : IAgregadorTelemetria
    {
        public SnapshotSistema? Snapshot { get; set; }
        public SnapshotSistema? UltimoSnapshot => Snapshot;
        public IReadOnlyList<EventoTransicaoTelemetria> HistoricoEventosRecentes => [];
        public Task<SnapshotSistema> ColetarAgoraAsync(CancellationToken cancellationToken = default) => Task.FromResult(Snapshot!);
        public Task<SnapshotSistema> ObterUltimoSnapshotOuColetarAsync(CancellationToken cancellationToken = default) => Task.FromResult(Snapshot!);
    }

    /// <summary>Energia falsa: apenas registra. Nenhuma transição real de energia ocorre.</summary>
    private sealed class EnergiaFalsa : IControleEnergia
    {
        private readonly List<string> _transicoes = [];
        public bool Hibernacao { get; set; } = true;
        public Action? AoHibernar { get; set; }
        public IReadOnlyList<string> Transicoes => [.. _transicoes];
        public void Limpar() => _transicoes.Clear();

        public Task<EstadoEnergiaSistema> ConsultarEstadoEnergiaAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new EstadoEnergiaSistema(
                AcaoTampa.ContinuarFuncionando, AcaoTampa.ContinuarFuncionando, EstadoTampa.Aberta, PlanoEnergiaBase.Equilibrado,
                Hibernacao, NaTomada: true, NivelBateriaPercentual: 80, ModoSimulado: true));

        public Task<bool> ConsultarDisponibilidadeHibernacaoAsync(CancellationToken cancellationToken = default) => Task.FromResult(Hibernacao);

        public Task<ResultadoOperacaoEnergia> DefinirAcaoTampaAsync(TipoAlimentacao alimentacao, AcaoTampa acao, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("tampa", true));

        public Task<ResultadoOperacaoEnergia> AplicarPlanoEnergiaAsync(PlanoEnergiaBase plano, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("plano", true));

        public Task<ResultadoOperacaoEnergia> SuspenderAsync(CancellationToken cancellationToken = default)
        {
            _transicoes.Add("Suspender");
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Suspensão simulada.", true));
        }

        public Task<ResultadoOperacaoEnergia> HibernarAsync(CancellationToken cancellationToken = default)
        {
            AoHibernar?.Invoke();
            _transicoes.Add("Hibernar");
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Hibernação simulada.", true));
        }

        public Task<ResultadoOperacaoEnergia> ReiniciarAsync(CancellationToken cancellationToken = default)
        {
            _transicoes.Add("Reiniciar");
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Reinício simulado.", true));
        }

        public Task<ResultadoOperacaoEnergia> DesligarAsync(CancellationToken cancellationToken = default)
        {
            _transicoes.Add("Desligar");
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Desligamento simulado.", true));
        }
    }

    private sealed class TelaFalsa : IControleTela
    {
        public int Ajustes { get; private set; }

        public Task<EstadoTela> ConsultarEstadoTelaAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new EstadoTela(false, false, 50, null, null, false, null, true));

        public Task<ResultadoOperacaoEnergia> ApagarTelaSemBloquearAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("tela", true));

        public Task<ResultadoOperacaoEnergia> ReacenderTelaAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("tela", true));

        public Task<ResultadoOperacaoEnergia> BloquearSessaoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("bloqueio", true));

        public Task<ResultadoOperacaoEnergia> AjustarBrilhoAsync(int percentual, CancellationToken cancellationToken = default)
        {
            Ajustes++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("brilho", true));
        }

        public Task<ResultadoOperacaoEnergia> DefinirTempoDesligamentoVideoAsync(int segundosTomada, int segundosBateria, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("video", true));

        public Task<ResultadoOperacaoEnergia> DefinirInibicaoSuspensaoAsync(bool inibir, string? motivo = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("inibicao", true));
    }

    private sealed class ProcessosFalsos : IGerenciadorProcessos
    {
        public List<AplicativoSessaoAutorizado> Aberturas { get; } = [];
        public List<AplicativoSessaoAutorizado> Fechamentos { get; } = [];

        public Task<IReadOnlyList<ProcessoAutorizadoEmExecucao>> ListarProcessosAutorizadosAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProcessoAutorizadoEmExecucao>>([]);

        public Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
        {
            Aberturas.Add(aplicativo);
            return Task.FromResult(ResultadoOperacaoAplicativo.Ok("aberto (simulado)", [aplicativo]));
        }

        public Task<ResultadoOperacaoAplicativo> FecharAplicativoNormalAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default)
        {
            Fechamentos.Add(aplicativo);
            return Task.FromResult(ResultadoOperacaoAplicativo.Ok("fechado (simulado)", [aplicativo]));
        }

        public Task<ResultadoOperacaoAplicativo> ReiniciarAplicativoAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoAplicativo.Ok("reiniciado (simulado)", [aplicativo]));
    }

    private sealed class AgenteFixo(EstadoTarefaAgente estado) : IProvedorAgentes
    {
        public Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DiagnosticoAgente>>([]);

        public Task<DiagnosticoAgente> ConsultarAgenteAsync(AplicativoSessaoAutorizado aplicativo, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DiagnosticoAgente(
                aplicativo, EmExecucao: estado != EstadoTarefaAgente.Ocioso, estado, 0, 0, 0, IntegracaoDisponivel: true, "fixo"));
    }

    private sealed class CotasVazias : IProvedorCotasOpenUsage
    {
        public Task<ResumoCotasOpenUsage> ConsultarCotasAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ResumoCotasOpenUsage(false, null, [], "Indisponível"));
    }

    private sealed class InicioFalso : IProvedorInicioSistema
    {
        public DateTimeOffset ObterInicioSistemaUtc() => new(2026, 12, 13, 8, 0, 0, TimeSpan.Zero);
    }

    private sealed class CofreFalso : ICofreCredenciais
    {
        public Task SalvarTokenAsync(string tokenBot, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string?> ObterTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>("123:token-teste");
        public Task<bool> PossuiTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task RemoverTokenAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
