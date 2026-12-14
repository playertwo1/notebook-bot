using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Painel;
using NotebookBot.Service.Painel;
using NotebookBot.Tray.Painel;
using NotebookBot.Tray.Painel.ViewModels;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>Regressões da auditoria independente do CP8 (N8). Cada item tem seu próprio grupo de testes.</summary>
public sealed class N8CorrecoesAuditoriaTests
{
    private static readonly DateTimeOffset InicioUtc = new(2026, 12, 13, 14, 32, 0, TimeSpan.Zero);

    // ---------- Item 1: ícone da bandeja sincronizado por evento, sem timer ----------

    [Fact]
    public async Task Item1_AoConectar_BuscaUmaVezEIconeFicaConectado()
    {
        var cliente = new ClienteCp8Falso(EstadoIconeBandeja.Conectado);
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), new ConfirmadorCp8Falso());
        var sincronizador = new SincronizadorIconeBandeja(contexto);

        await sincronizador.AoConectarAsync();

        Assert.Equal(1, cliente.ChamadasObter);
        Assert.Equal(EstadoIconeBandeja.Conectado, contexto.EstadoIcone);
    }

    [Fact]
    public async Task Item1_PainelInvalidado_ComJanelaEPainelCompactoFechados_BuscaUmaVezEIconeVaiParaAlerta()
    {
        var cliente = new ClienteCp8Falso(EstadoIconeBandeja.Alerta);
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), new ConfirmadorCp8Falso());
        var sincronizador = new SincronizadorIconeBandeja(contexto);

        await sincronizador.AoPainelInvalidadoAsync();

        Assert.Equal(1, cliente.ChamadasObter);
        Assert.Equal(EstadoIconeBandeja.Alerta, contexto.EstadoIcone);
    }

    [Fact]
    public async Task Item1_SemEvento_NenhumaBuscaAoLongoDoTempo()
    {
        var cliente = new ClienteCp8Falso(EstadoIconeBandeja.Conectado);
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), new ConfirmadorCp8Falso());
        _ = new SincronizadorIconeBandeja(contexto);

        await Task.Delay(TimeSpan.FromMilliseconds(150));

        Assert.Equal(0, cliente.ChamadasObter);
        Assert.Equal(EstadoIconeBandeja.SemContato, contexto.EstadoIcone);
    }

    // ---------- Item 2: suspender e hibernar pela contagem cancelável de 30 s ----------

    [Fact]
    public async Task Item2_Suspender_ContagemExecutaSuspensaoSemDesligar()
    {
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: true);
        var concluida = new TaskCompletionSource<ResultadoOperacaoEnergia>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acoes = new GerenciadorAcoesEnergia(energia, new RelogioFalso(InicioUtc), aguardarAsync: (_, _) => Task.CompletedTask);
        acoes.ContagemConcluida += (_, r) => concluida.TrySetResult(r);

        var (resultado, contagem) = await acoes.IniciarContagemRegressivaAsync(TipoAcaoEnergiaCritica.Suspender, "equilibrado", false);

        Assert.True(resultado.Sucesso);
        Assert.NotNull(contagem);
        Assert.Equal(TipoAcaoEnergiaCritica.Suspender, contagem!.Acao);
        await concluida.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, energia.SuspenderChamadas);
        Assert.Equal(0, energia.DesligarChamadas);
        Assert.Equal(0, energia.ReiniciarChamadas);
    }

    [Fact]
    public async Task Item2_Hibernar_ComHibernacaoDisponivel_ContagemExecutaHibernacaoSemDesligar()
    {
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: true);
        var concluida = new TaskCompletionSource<ResultadoOperacaoEnergia>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acoes = new GerenciadorAcoesEnergia(energia, new RelogioFalso(InicioUtc), aguardarAsync: (_, _) => Task.CompletedTask);
        acoes.ContagemConcluida += (_, r) => concluida.TrySetResult(r);

        var (resultado, _) = await acoes.IniciarContagemRegressivaAsync(TipoAcaoEnergiaCritica.Hibernar, "equilibrado", false);

        Assert.True(resultado.Sucesso);
        await concluida.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, energia.HibernarChamadas);
        Assert.Equal(0, energia.DesligarChamadas);
    }

    [Fact]
    public async Task Item2_Hibernar_IndisponivelEhRecusadaAntesDaContagem_SemDesligar()
    {
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: false);
        var aguardos = 0;
        var acoes = new GerenciadorAcoesEnergia(
            energia,
            new RelogioFalso(InicioUtc),
            aguardarAsync: (_, _) =>
            {
                Interlocked.Increment(ref aguardos);
                return Task.Delay(Timeout.Infinite);
            });

        var (resultado, contagem) = await acoes.IniciarContagemRegressivaAsync(TipoAcaoEnergiaCritica.Hibernar, "equilibrado", false);

        Assert.False(resultado.Sucesso);
        Assert.True(resultado.AvisoIndisponibilidade);
        Assert.Null(contagem);
        Assert.Null(acoes.ObterContagemPendente());
        Assert.Equal(0, aguardos);
        Assert.Equal(0, energia.HibernarChamadas);
        Assert.Equal(0, energia.DesligarChamadas);
    }

    [Fact]
    public async Task Item2_Hibernar_IndisponivelNoFimDaContagem_NaoDesliga()
    {
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: true);
        var concluida = new TaskCompletionSource<ResultadoOperacaoEnergia>(TaskCreationOptions.RunContinuationsAsynchronously);
        var liberar = new TaskCompletionSource();
        var acoes = new GerenciadorAcoesEnergia(energia, new RelogioFalso(InicioUtc), aguardarAsync: (_, _) => liberar.Task);
        acoes.ContagemConcluida += (_, r) => concluida.TrySetResult(r);

        await acoes.IniciarContagemRegressivaAsync(TipoAcaoEnergiaCritica.Hibernar, "equilibrado", false);
        energia.HibernacaoDisponivel = false;
        liberar.SetResult();

        var resultado = await concluida.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(resultado.Sucesso);
        Assert.Equal(0, energia.HibernarChamadas);
        Assert.Equal(0, energia.DesligarChamadas);
    }

    [Fact]
    public async Task Item2_Suspender_CancelamentoImpedeAExecucao()
    {
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: true);
        var acoes = new GerenciadorAcoesEnergia(
            energia,
            new RelogioFalso(InicioUtc),
            aguardarAsync: (tempo, ct) => Task.Delay(Timeout.Infinite, ct));

        var (inicio, _) = await acoes.IniciarContagemRegressivaAsync(TipoAcaoEnergiaCritica.Suspender, "equilibrado", false);
        Assert.True(inicio.Sucesso);

        var cancelamento = acoes.CancelarContagem();
        Assert.True(cancelamento.Sucesso);

        await Task.Delay(TimeSpan.FromMilliseconds(150));
        Assert.Equal(0, energia.SuspenderChamadas);
        Assert.Equal(0, energia.DesligarChamadas);
    }

    [Fact]
    public async Task Item2_PainelHibernar_EntraNaContagemSemExecutarDireto()
    {
        var relogio = new RelogioFalso(InicioUtc);
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: true);
        var acoes = new GerenciadorAcoesEnergia(energia, relogio, aguardarAsync: (_, ct) => Task.Delay(Timeout.Infinite, ct));
        var tela = new TelaCp8Falsa();
        var processador = new ProcessadorAcoesPainel(relogio, acoes, new GerenciadorPerfisEnergia(tela, energia), new AgendamentosCp8Falsos(), new AplicativosCp8Falsos(relogio), tela);

        var resultado = await processador.ProcessarAsync(new SolicitacaoAcaoPainelIpc(Guid.NewGuid(), AcaoPainel.IniciarHibernacao, null, true, InicioUtc));

        Assert.True(resultado.Sucesso);
        Assert.Equal(TipoAcaoEnergiaCritica.Hibernar, acoes.ObterContagemPendente()!.Acao);
        Assert.Equal(0, energia.HibernarChamadas);
        Assert.Equal(0, energia.DesligarChamadas);
    }

    [Fact]
    public async Task Item2_PainelSuspender_EntraNaContagemSemExecutarDireto()
    {
        var relogio = new RelogioFalso(InicioUtc);
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: true);
        var acoes = new GerenciadorAcoesEnergia(energia, relogio, aguardarAsync: (_, ct) => Task.Delay(Timeout.Infinite, ct));
        var tela = new TelaCp8Falsa();
        var processador = new ProcessadorAcoesPainel(relogio, acoes, new GerenciadorPerfisEnergia(tela, energia), new AgendamentosCp8Falsos(), new AplicativosCp8Falsos(relogio), tela);

        var resultado = await processador.ProcessarAsync(new SolicitacaoAcaoPainelIpc(Guid.NewGuid(), AcaoPainel.IniciarSuspensao, null, true, InicioUtc));

        Assert.True(resultado.Sucesso);
        Assert.Equal(TipoAcaoEnergiaCritica.Suspender, acoes.ObterContagemPendente()!.Acao);
        Assert.Equal(0, energia.SuspenderChamadas);
    }

    [Fact]
    public async Task Item2_PainelHibernarIndisponivel_RecusadaSemContagemENemDesligar()
    {
        var relogio = new RelogioFalso(InicioUtc);
        var energia = new EnergiaCp8Falsa(hibernacaoDisponivel: false);
        var acoes = new GerenciadorAcoesEnergia(energia, relogio, aguardarAsync: (_, ct) => Task.Delay(Timeout.Infinite, ct));
        var tela = new TelaCp8Falsa();
        var processador = new ProcessadorAcoesPainel(relogio, acoes, new GerenciadorPerfisEnergia(tela, energia), new AgendamentosCp8Falsos(), new AplicativosCp8Falsos(relogio), tela);

        var resultado = await processador.ProcessarAsync(new SolicitacaoAcaoPainelIpc(Guid.NewGuid(), AcaoPainel.IniciarHibernacao, null, true, InicioUtc));

        Assert.False(resultado.Sucesso);
        Assert.Null(acoes.ObterContagemPendente());
        Assert.Equal(0, energia.HibernarChamadas);
        Assert.Equal(0, energia.DesligarChamadas);
    }

    [Fact]
    public void Item2_BotaoHibernar_SoAparecQuandoOWindowsAceitaHibernacao()
    {
        var contexto = new ContextoPainel(new ClienteCp8Falso(EstadoIconeBandeja.Conectado), new RelogioFalso(InicioUtc), new ConfirmadorCp8Falso());
        var pagina = new PaginaEnergiaViewModel(contexto);

        pagina.Atualizar(PainelCp8(EstadoIconeBandeja.Conectado, [
            new IndicadorPainel(ChavesIndicadoresPainelEnergia.HibernacaoDisponivel, "Hibernação", null, "bool", OrigemValor.Indisponivel, "Indisponível.")
        ]));

        Assert.DoesNotContain(pagina.Acoes, a => a.Texto == "Hibernar");
        Assert.Contains(pagina.Acoes, a => a.Texto == "Suspender");
        Assert.Contains(pagina.Faixas, f => f.Texto.Contains("Hibernação indisponível"));

        pagina.Atualizar(PainelCp8(EstadoIconeBandeja.Conectado, [
            new IndicadorPainel(ChavesIndicadoresPainelEnergia.HibernacaoDisponivel, "Hibernação", 1, "bool", OrigemValor.Medido, "Aceita.")
        ]));

        Assert.Contains(pagina.Acoes, a => a.Texto == "Hibernar");
        Assert.DoesNotContain(pagina.Faixas, f => f.Texto.Contains("Hibernação indisponível"));
    }

    // ---------- Fakes e utilitários compartilhados ----------

    private sealed class TelaCp8Falsa : IControleTela
    {
        public Task<EstadoTela> ConsultarEstadoTelaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new EstadoTela(
                TelaApagada: false,
                SessaoBloqueada: false,
                BrilhoPercentual: null,
                TempoDesligamentoVideoAcSegundos: null,
                TempoDesligamentoVideoDcSegundos: null,
                SuspensaoInibida: false,
                MotivoInibicaoSuspensao: null,
                ModoSimulado: true));

        public Task<ResultadoOperacaoEnergia> ApagarTelaSemBloquearAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Tela apagada (falsa).", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> ReacenderTelaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Tela acesa (falsa).", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> BloquearSessaoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Sessão bloqueada (falsa).", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> AjustarBrilhoAsync(int percentual, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Brilho (falso).", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> DefinirTempoDesligamentoVideoAsync(int segundosTomada, int segundosBateria, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Tempo de vídeo (falso).", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> DefinirInibicaoSuspensaoAsync(bool inibir, string? motivo = null, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Inibição (falsa).", modoSimulado: true));
    }

    private sealed class AgendamentosCp8Falsos : IFonteAgendamentosPainel
    {
        public IReadOnlyList<AgendamentoProtegido> ListarAtivos() => [];

        public string DescreverCurto(AgendamentoProtegido agendamento) => agendamento.IdCurto;

        public ResultadoAgendamentoProtegido Cancelar(string? id)
            => ResultadoAgendamentoProtegido.Falha("Agendamento ativo não encontrado.");
    }

    private sealed class AplicativosCp8Falsos(IRelogio relogio) : IFonteAplicativosPainel
    {
        public EstadoCatalogoAplicativos ObterEstadoAtual()
            => new(
                Versao: 1,
                Aplicativos: [],
                Grupos: [],
                GrupoRestauracaoPosReinicio: null,
                Agendamentos: [],
                RestauracaoPosReinicioPendente: false,
                FechamentosVoluntariosRecentes: [],
                AtualizadoEmUtc: relogio.AgoraUtc);

        public Task<ResultadoOperacaoAplicativo> AbrirAplicativoAsync(string? identificadorApp, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok("Aberto (falso)."));

        public Task<ResultadoOperacaoAplicativo> FecharAplicativoAsync(string? identificadorApp, bool confirmacaoRecenteValida, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoAplicativo.Ok("Fechado (falso)."));

        public Task<IReadOnlyList<DiagnosticoAgente>> ConsultarAgentesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DiagnosticoAgente>>([]);
    }

    private sealed class EnergiaCp8Falsa : IControleEnergia
    {
        public EnergiaCp8Falsa(bool hibernacaoDisponivel)
        {
            HibernacaoDisponivel = hibernacaoDisponivel;
        }

        public bool HibernacaoDisponivel { get; set; }

        public int SuspenderChamadas { get; private set; }

        public int HibernarChamadas { get; private set; }

        public int ReiniciarChamadas { get; private set; }

        public int DesligarChamadas { get; private set; }

        public Task<EstadoEnergiaSistema> ConsultarEstadoEnergiaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new EstadoEnergiaSistema(
                AcaoTampaTomada: null,
                AcaoTampaBateria: null,
                EstadoTampa: EstadoTampa.Fechada,
                PlanoEnergiaAtivo: null,
                HibernacaoDisponivel: HibernacaoDisponivel,
                NaTomada: true,
                NivelBateriaPercentual: null,
                ModoSimulado: true));

        public Task<bool> ConsultarDisponibilidadeHibernacaoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(HibernacaoDisponivel);

        public Task<ResultadoOperacaoEnergia> DefinirAcaoTampaAsync(TipoAlimentacao alimentacao, AcaoTampa acao, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Tampa (falso).", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> AplicarPlanoEnergiaAsync(PlanoEnergiaBase plano, CancellationToken cancellationToken = default)
            => Task.FromResult(ResultadoOperacaoEnergia.Ok("Plano (falso).", modoSimulado: true));

        public Task<ResultadoOperacaoEnergia> SuspenderAsync(CancellationToken cancellationToken = default)
        {
            SuspenderChamadas++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Suspensão (falsa).", modoSimulado: true));
        }

        public Task<ResultadoOperacaoEnergia> HibernarAsync(CancellationToken cancellationToken = default)
        {
            HibernarChamadas++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Hibernação (falsa).", modoSimulado: true));
        }

        public Task<ResultadoOperacaoEnergia> ReiniciarAsync(CancellationToken cancellationToken = default)
        {
            ReiniciarChamadas++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Reinício (falso).", modoSimulado: true));
        }

        public Task<ResultadoOperacaoEnergia> DesligarAsync(CancellationToken cancellationToken = default)
        {
            DesligarChamadas++;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Desligamento (falso).", modoSimulado: true));
        }
    }

    private static PainelServicoIpc PainelCp8(EstadoIconeBandeja estado, IReadOnlyList<IndicadorPainel>? indicadores = null)
        => new(
            Versao: ContratoPainel.Versao,
            GeradoEmUtc: InicioUtc,
            NomeDispositivo: "Dispositivo de teste",
            EstadoIcone: estado,
            ResumoEstadoPtBr: "Resumo de teste.",
            PerfilAtivoPtBr: "Equilibrado",
            ModoAutonomoAtivo: false,
            TelaApagada: false,
            EstadoTampaPtBr: "Tampa aberta",
            Indicadores: indicadores ?? [],
            SeriesUltimaHora: [],
            Perfis: [],
            Agendamentos: [],
            AvisosRecentes: [],
            Aplicativos: [],
            Agentes: [],
            ContagemEmAndamento: null);

    private sealed class ClienteCp8Falso : IClientePainelBandeja
    {
        private readonly EstadoIconeBandeja _estado;

        public ClienteCp8Falso(EstadoIconeBandeja estado)
        {
            _estado = estado;
        }

        public int ChamadasObter { get; private set; }

        public event Action? PainelInvalidado
        {
            add { }
            remove { }
        }

        public Task<PainelServicoIpc> ObterPainelAsync(CancellationToken cancellationToken)
        {
            ChamadasObter++;
            return Task.FromResult(PainelCp8(_estado));
        }

        public Task<ResultadoAcaoPainelIpc> ExecutarAcaoAsync(SolicitacaoAcaoPainelIpc solicitacao, CancellationToken cancellationToken)
            => Task.FromResult(new ResultadoAcaoPainelIpc(solicitacao.IdSolicitacao, true, "ok"));
    }

    private sealed class ConfirmadorCp8Falso : IConfirmadorLocal
    {
        public bool Confirmar(string titulo, string mensagem) => false;
    }
}
