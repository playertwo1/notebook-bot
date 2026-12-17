using NotebookBot.Core;
using NotebookBot.Core.Energia;
using NotebookBot.Service.Energia;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// Testes regressivos antes/depois do achado CP4 em GerenciadorModosEnergia e AdaptadorEnergiaWindows:
/// leitura desconhecida / índice 3 desligar sem opção de tampa, cache divergente, preservação na renovação,
/// falhas/cancelamentos/exceções com rollback recuperável, segunda tentativa sem falso sucesso e concorrência.
/// </summary>
public sealed class N4RestauracaoModoAutonomoTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 13, 20, 0, 0, TimeSpan.Zero);

    private sealed class ControleEnergiaRegressivoFake : IControleEnergia
    {
        public AcaoTampa? AcaoTampaTomada { get; set; } = AcaoTampa.Suspender;
        public AcaoTampa? AcaoTampaBateria { get; set; } = AcaoTampa.Suspender;
        public string? MotivoTampaTomadaIndisponivel { get; set; }
        public string? MotivoTampaBateriaIndisponivel { get; set; }
        public bool HibernacaoDisponivel { get; set; }
        public bool NaTomada { get; set; } = true;
        public int? NivelBateria { get; set; } = 85;

        public Func<TipoAlimentacao, AcaoTampa, CancellationToken, Task<ResultadoOperacaoEnergia>>? AoDefinirAcaoTampaAsync { get; set; }
        public List<(TipoAlimentacao Alimentacao, AcaoTampa Acao)> HistoricoDefinicoesTampa { get; } = [];

        public Task<EstadoEnergiaSistema> ConsultarEstadoEnergiaAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new EstadoEnergiaSistema(
                AcaoTampaTomada: AcaoTampaTomada,
                AcaoTampaBateria: AcaoTampaBateria,
                EstadoTampa: EstadoTampa.Aberta,
                PlanoEnergiaAtivo: PlanoEnergiaBase.Equilibrado,
                HibernacaoDisponivel: HibernacaoDisponivel,
                NaTomada: NaTomada,
                NivelBateriaPercentual: NivelBateria,
                ModoSimulado: false,
                MotivoTampaTomadaIndisponivel: MotivoTampaTomadaIndisponivel,
                MotivoTampaBateriaIndisponivel: MotivoTampaBateriaIndisponivel));
        }

        public Task<bool> ConsultarDisponibilidadeHibernacaoAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(HibernacaoDisponivel);
        }

        public async Task<ResultadoOperacaoEnergia> DefinirAcaoTampaAsync(
            TipoAlimentacao alimentacao,
            AcaoTampa acao,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HistoricoDefinicoesTampa.Add((alimentacao, acao));

            if (AoDefinirAcaoTampaAsync is not null)
            {
                var resCustom = await AoDefinirAcaoTampaAsync(alimentacao, acao, cancellationToken).ConfigureAwait(false);
                if (resCustom.Sucesso)
                {
                    if (alimentacao == TipoAlimentacao.Tomada) AcaoTampaTomada = acao;
                    else AcaoTampaBateria = acao;
                }

                return resCustom;
            }

            if (acao == AcaoTampa.Hibernar && !HibernacaoDisponivel)
            {
                return ResultadoOperacaoEnergia.Falha(
                    "Hibernação indisponível no Windows.",
                    modoSimulado: false,
                    avisoIndisponibilidade: true);
            }

            if (alimentacao == TipoAlimentacao.Tomada) AcaoTampaTomada = acao;
            else AcaoTampaBateria = acao;

            return ResultadoOperacaoEnergia.Ok($"Tampa {alimentacao} -> {acao}.", modoSimulado: false);
        }

        public Task<ResultadoOperacaoEnergia> AplicarPlanoEnergiaAsync(PlanoEnergiaBase plano, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok($"Plano {plano}."));

        public Task<ResultadoOperacaoEnergia> SuspenderAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Suspenso."));

        public Task<ResultadoOperacaoEnergia> HibernarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(HibernacaoDisponivel
                ? ResultadoOperacaoEnergia.Ok("Hibernado.")
                : ResultadoOperacaoEnergia.Falha("Hibernação indisponível.", avisoIndisponibilidade: true));

        public Task<ResultadoOperacaoEnergia> ReiniciarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Reiniciado."));

        public Task<ResultadoOperacaoEnergia> DesligarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Desligado."));
    }

    private sealed class ControleTelaRegressivoFake : IControleTela
    {
        public bool TelaApagada { get; set; }
        public bool SuspensaoInibida { get; set; }
        public string? MotivoInibicao { get; private set; }

        public Func<CancellationToken, Task<ResultadoOperacaoEnergia>>? AoApagarTelaAsync { get; set; }
        public Func<CancellationToken, Task<ResultadoOperacaoEnergia>>? AoReacenderTelaAsync { get; set; }
        public Func<bool, string?, CancellationToken, Task<ResultadoOperacaoEnergia>>? AoDefinirInibicaoAsync { get; set; }

        public int ChamadasApagarTela { get; private set; }
        public int ChamadasReacenderTela { get; private set; }
        public int ChamadasDefinirInibicao { get; private set; }

        public Task<EstadoTela> ConsultarEstadoTelaAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new EstadoTela(
                TelaApagada: TelaApagada,
                SessaoBloqueada: false,
                BrilhoPercentual: 50,
                TempoDesligamentoVideoAcSegundos: 1800,
                TempoDesligamentoVideoDcSegundos: 600,
                SuspensaoInibida: SuspensaoInibida,
                MotivoInibicaoSuspensao: MotivoInibicao,
                ModoSimulado: false));
        }

        public async Task<ResultadoOperacaoEnergia> ApagarTelaSemBloquearAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ChamadasApagarTela++;
            if (AoApagarTelaAsync is not null)
            {
                var res = await AoApagarTelaAsync(cancellationToken).ConfigureAwait(false);
                if (res.Sucesso) TelaApagada = true;
                return res;
            }

            TelaApagada = true;
            return ResultadoOperacaoEnergia.Ok("Tela apagada.");
        }

        public async Task<ResultadoOperacaoEnergia> ReacenderTelaAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ChamadasReacenderTela++;
            if (AoReacenderTelaAsync is not null)
            {
                var res = await AoReacenderTelaAsync(cancellationToken).ConfigureAwait(false);
                if (res.Sucesso) TelaApagada = false;
                return res;
            }

            TelaApagada = false;
            return ResultadoOperacaoEnergia.Ok("Tela reacendida.");
        }

        public Task<ResultadoOperacaoEnergia> BloquearSessaoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Bloqueada."));

        public Task<ResultadoOperacaoEnergia> AjustarBrilhoAsync(int percentual, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Brilho ajustado."));

        public Task<ResultadoOperacaoEnergia> DefinirTempoDesligamentoVideoAsync(int segundosTomada, int segundosBateria, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Tempo ajustado."));

        public async Task<ResultadoOperacaoEnergia> DefinirInibicaoSuspensaoAsync(
            bool inibir,
            string? motivo = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ChamadasDefinirInibicao++;
            if (AoDefinirInibicaoAsync is not null)
            {
                var res = await AoDefinirInibicaoAsync(inibir, motivo, cancellationToken).ConfigureAwait(false);
                if (res.Sucesso)
                {
                    SuspensaoInibida = inibir;
                    MotivoInibicao = inibir ? motivo : null;
                }

                return res;
            }

            SuspensaoInibida = inibir;
            MotivoInibicao = inibir ? motivo : null;
            return ResultadoOperacaoEnergia.Ok("Inibição atualizada.");
        }
    }

    [Fact]
    public async Task RegressaoAntesDepois_LeituraDesconhecidaOuIndice3Desligar_FalhaAntesDeQualquerEfeitoSemOpcaoDesligar()
    {
        // Não acrescentar desligamento como opção de tampa.
        var opcoesTampa = Enum.GetValues<AcaoTampa>();
        Assert.Equal([AcaoTampa.ContinuarFuncionando, AcaoTampa.Suspender, AcaoTampa.Hibernar], opcoesTampa);

        // AdaptadorEnergiaWindows: índice 3 (desligar) e índices desconhecidos viram null com diagnóstico explícito;
        // índice 2 (hibernar) sem hibernação disponível também expõe diagnóstico.
        var (acao0, motivo0) = AdaptadorEnergiaWindows.InterpretarIndiceTampa(0);
        var (acao1, motivo1) = AdaptadorEnergiaWindows.InterpretarIndiceTampa(1);
        var (acao2Ok, motivo2Ok) = AdaptadorEnergiaWindows.InterpretarIndiceTampa(2, hibernacaoDisponivel: true);
        var (acao2Indisp, motivo2Indisp) = AdaptadorEnergiaWindows.InterpretarIndiceTampa(2, hibernacaoDisponivel: false);
        var (acao3, motivo3) = AdaptadorEnergiaWindows.InterpretarIndiceTampa(3);
        var (acao99, motivo99) = AdaptadorEnergiaWindows.InterpretarIndiceTampa(99);

        Assert.Equal(AcaoTampa.ContinuarFuncionando, acao0);
        Assert.Null(motivo0);
        Assert.Equal(AcaoTampa.Suspender, acao1);
        Assert.Null(motivo1);
        Assert.Equal(AcaoTampa.Hibernar, acao2Ok);
        Assert.Null(motivo2Ok);
        Assert.Equal(AcaoTampa.Hibernar, acao2Indisp);
        Assert.Contains("hibernação está indisponível", motivo2Indisp, StringComparison.OrdinalIgnoreCase);
        Assert.Null(acao3);
        Assert.Contains("desligar", motivo3, StringComparison.OrdinalIgnoreCase);
        Assert.Null(acao99);
        Assert.Contains("desconhecido", motivo99, StringComparison.OrdinalIgnoreCase);

        var relogio = new RelogioFalso(BaseUtc);
        var energia = new ControleEnergiaRegressivoFake
        {
            AcaoTampaTomada = acao3,
            AcaoTampaBateria = AcaoTampa.Suspender,
            MotivoTampaTomadaIndisponivel = motivo3
        };
        var tela = new ControleTelaRegressivoFake();
        using var modos = new GerenciadorModosEnergia(energia, tela, relogio);

        // Mesmo que o cache interno tenha valor anterior (via /tampa), leitura atual desconhecida (null) deve falhar ANTES de qualquer escrita.
        await modos.DefinirAcaoTampaExplicitaAsync(TipoAlimentacao.Bateria, AcaoTampa.Suspender);
        energia.HistoricoDefinicoesTampa.Clear();

        // Também bloqueia quando a leitura da tomada vem como null (ex.: índice 3 desligar).
        var resNullTomada = await modos.AtivarModoAutonomoAsync(TimeSpan.FromHours(1));
        Assert.False(resNullTomada.Sucesso);
        Assert.True(resNullTomada.AvisoIndisponibilidade);
        Assert.Contains("desligar", resNullTomada.MensagemPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(energia.HistoricoDefinicoesTampa);
        Assert.Equal(0, tela.ChamadasApagarTela);
        Assert.Equal(0, tela.ChamadasDefinirInibicao);
        Assert.False(modos.ObterEstadoAtual().ModoAutonomoAtivo);

        // Quando política atual é Hibernar mas hibernação está indisponível, falha antes de qualquer efeito pois não poderá restaurar.
        energia.AcaoTampaTomada = AcaoTampa.ContinuarFuncionando;
        energia.AcaoTampaBateria = AcaoTampa.Hibernar;
        energia.MotivoTampaTomadaIndisponivel = null;
        energia.HibernacaoDisponivel = false;

        var resHibIndisp = await modos.AtivarModoAutonomoAsync(TimeSpan.FromHours(1));
        Assert.False(resHibIndisp.Sucesso);
        Assert.True(resHibIndisp.AvisoIndisponibilidade);
        Assert.Empty(energia.HistoricoDefinicoesTampa);
        Assert.Equal(0, tela.ChamadasApagarTela);
        Assert.False(modos.ObterEstadoAtual().ModoAutonomoAtivo);
    }

    [Fact]
    public async Task RegressaoAntesDepois_CacheDivergente_UsaLeituraAtualNaPrimeiraAtivacao_EPreservaOriginalAoRenovar()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var energia = new ControleEnergiaRegressivoFake
        {
            AcaoTampaTomada = AcaoTampa.Suspender,
            AcaoTampaBateria = AcaoTampa.Suspender,
            HibernacaoDisponivel = true
        };
        var tela = new ControleTelaRegressivoFake();
        using var modos = new GerenciadorModosEnergia(energia, tela, relogio);

        // Popula cache interno com Suspender / Suspender.
        Assert.True((await modos.DefinirAcaoTampaExplicitaAsync(TipoAlimentacao.Tomada, AcaoTampa.Suspender)).Sucesso);
        Assert.True((await modos.DefinirAcaoTampaExplicitaAsync(TipoAlimentacao.Bateria, AcaoTampa.Suspender)).Sucesso);

        // Divergência externa no Windows: tomada mudou para ContinuarFuncionando e bateria para Hibernar.
        energia.AcaoTampaTomada = AcaoTampa.ContinuarFuncionando;
        energia.AcaoTampaBateria = AcaoTampa.Hibernar;

        // Primeira ativação deve capturar leitura atual (ContinuarFuncionando / Hibernar), ignorando cache antigo (Suspender).
        var resAtivacao = await modos.AtivarModoAutonomoAsync(TimeSpan.FromHours(2));
        Assert.True(resAtivacao.Sucesso);
        Assert.Equal(AcaoTampa.ContinuarFuncionando, energia.AcaoTampaTomada);
        Assert.Equal(AcaoTampa.ContinuarFuncionando, energia.AcaoTampaBateria);
        Assert.True(tela.TelaApagada);
        Assert.True(tela.SuspensaoInibida);

        // Renovação enquanto ativo: leitura atual agora é ContinuarFuncionando/ContinuarFuncionando e tela apagada,
        // mas deve preservar o snapshot original da primeira ativação.
        relogio.Avancar(TimeSpan.FromHours(1));
        var resRenovacao = await modos.AtivarModoAutonomoAsync(TimeSpan.FromHours(4));
        Assert.True(resRenovacao.Sucesso);
        Assert.Equal(BaseUtc.AddHours(5), modos.ObterEstadoAtual().AutonomoExpiraEmUtc);

        // Mesmo que uma segunda tentativa de renovação falhe parcialmente na inibição, modo continua ativo com snapshot original preservado.
        tela.AoDefinirInibicaoAsync = (_, _, _) => Task.FromResult(ResultadoOperacaoEnergia.Falha("Erro transitório na bandeja."));
        var resRenovacaoFalha = await modos.AtivarModoAutonomoAsync(TimeSpan.FromHours(6));
        Assert.False(resRenovacaoFalha.Sucesso);
        Assert.True(modos.ObterEstadoAtual().ModoAutonomoAtivo);
        tela.AoDefinirInibicaoAsync = null;

        // Ao sair, restaura a leitura atual da primeira ativação (ContinuarFuncionando / Hibernar), não o cache divergente (Suspender).
        var resSaida = await modos.SairModoAutonomoAsync();
        Assert.True(resSaida.Sucesso);
        Assert.Equal(AcaoTampa.ContinuarFuncionando, energia.AcaoTampaTomada);
        Assert.Equal(AcaoTampa.Hibernar, energia.AcaoTampaBateria);
        Assert.False(tela.TelaApagada);
        Assert.False(tela.SuspensaoInibida);
        Assert.False(modos.ObterEstadoAtual().RestauracaoAutonomoPendente);
    }

    [Fact]
    public async Task RegressaoAntesDepois_RollbackFalhoNaAtivacao_NaoIgnoraFalha_MantemPendenciaEPermiteSegundaTentativa()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var energia = new ControleEnergiaRegressivoFake
        {
            AcaoTampaTomada = AcaoTampa.Suspender,
            AcaoTampaBateria = AcaoTampa.Hibernar,
            HibernacaoDisponivel = true
        };
        var tela = new ControleTelaRegressivoFake
        {
            AoApagarTelaAsync = _ => Task.FromResult(ResultadoOperacaoEnergia.Falha("Bandeja desconectada.", avisoIndisponibilidade: true))
        };

        // Durante rollback da ativação, reversão da bateria falha e tomada deve continuar sendo revertida.
        energia.AoDefinirAcaoTampaAsync = (alimentacao, acao, _) =>
        {
            if (alimentacao == TipoAlimentacao.Bateria && acao == AcaoTampa.Hibernar)
            {
                return Task.FromResult(ResultadoOperacaoEnergia.Falha("Erro simulado no rollback DC."));
            }

            return Task.FromResult(ResultadoOperacaoEnergia.Ok($"Tampa {alimentacao} -> {acao}."));
        };

        using var modos = new GerenciadorModosEnergia(energia, tela, relogio);
        var resAtivacao = await modos.AtivarModoAutonomoAsync(TimeSpan.FromHours(1));

        // Não pode ignorar falha de rollback nem retornar falso sucesso na saída posterior.
        Assert.False(resAtivacao.Sucesso);
        Assert.Contains("rollback", resAtivacao.MensagemPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.False(modos.ObterEstadoAtual().ModoAutonomoAtivo);
        Assert.True(modos.ObterEstadoAtual().RestauracaoAutonomoPendente);
        Assert.Equal(AcaoTampa.Suspender, energia.AcaoTampaTomada); // Tomada foi revertida mesmo com falha no rollback de Bateria
        Assert.Equal(AcaoTampa.ContinuarFuncionando, energia.AcaoTampaBateria); // Bateria ficou pendente

        // Corrige falha no adaptador e executa segunda tentativa via SairModoAutonomoAsync.
        energia.AoDefinirAcaoTampaAsync = null;
        energia.HistoricoDefinicoesTampa.Clear();

        var resSegundaTentativa = await modos.SairModoAutonomoAsync();
        Assert.True(resSegundaTentativa.Sucesso);
        Assert.False(modos.ObterEstadoAtual().RestauracaoAutonomoPendente);
        Assert.Equal(AcaoTampa.Hibernar, energia.AcaoTampaBateria);
        // Só deve retentar o item pendente (Bateria), sem reescrever Tomada ou tela.
        Assert.Single(energia.HistoricoDefinicoesTampa);
        Assert.Equal((TipoAlimentacao.Bateria, AcaoTampa.Hibernar), energia.HistoricoDefinicoesTampa[0]);
        Assert.Equal(0, tela.ChamadasReacenderTela);

        // Terceira chamada agora sim informa que já está desativado.
        var resTerceira = await modos.SairModoAutonomoAsync();
        Assert.True(resTerceira.Sucesso);
        Assert.Contains("já está desativado", resTerceira.MensagemPtBr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RegressaoAntesDepois_FalhaParcialExcecaoECancelamentoNaSaida_MantemPendenciasEPermiteNovaTentativaSemFalsoSucesso()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var energia = new ControleEnergiaRegressivoFake
        {
            AcaoTampaTomada = AcaoTampa.Suspender,
            AcaoTampaBateria = AcaoTampa.Suspender
        };
        var tela = new ControleTelaRegressivoFake();
        using var modos = new GerenciadorModosEnergia(energia, tela, relogio);

        Assert.True((await modos.AtivarModoAutonomoAsync(TimeSpan.FromHours(2))).Sucesso);

        // 1) Primeira tentativa de saída com exceção em ReacenderTela e falha em Inibição:
        // Tomada e Bateria são restauradas, tela e inibição ficam pendentes sem falso sucesso.
        tela.AoReacenderTelaAsync = _ => throw new InvalidOperationException("Falha transitória IPC");
        tela.AoDefinirInibicaoAsync = (_, _, _) => Task.FromResult(ResultadoOperacaoEnergia.Falha("Bandeja ocupada.", avisoIndisponibilidade: true));

        var resSaida1 = await modos.SairModoAutonomoAsync();
        Assert.False(resSaida1.Sucesso);
        Assert.False(modos.ObterEstadoAtual().ModoAutonomoAtivo);
        Assert.True(modos.ObterEstadoAtual().RestauracaoAutonomoPendente);
        Assert.Equal(AcaoTampa.Suspender, energia.AcaoTampaTomada);
        Assert.Equal(AcaoTampa.Suspender, energia.AcaoTampaBateria);
        Assert.True(tela.TelaApagada);
        Assert.True(tela.SuspensaoInibida);

        // 2) Segunda tentativa é cancelada após reacender a tela, antes de liberar inibição:
        // OperationCanceledException propaga, tela foi restaurada e inibição continua pendente!
        using var cts = new CancellationTokenSource();
        tela.AoReacenderTelaAsync = _ =>
        {
            cts.Cancel();
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Tela reacendida."));
        };

        await Assert.ThrowsAsync<OperationCanceledException>(() => modos.SairModoAutonomoAsync(cts.Token));
        Assert.False(tela.TelaApagada);
        Assert.True(tela.SuspensaoInibida);
        Assert.True(modos.ObterEstadoAtual().RestauracaoAutonomoPendente);

        // 3) Terceira tentativa sem cancelamento finaliza apenas a inibição pendente.
        tela.AoDefinirInibicaoAsync = null;
        energia.HistoricoDefinicoesTampa.Clear();
        var chamadasReacenderAntes = tela.ChamadasReacenderTela;

        var resSaida3 = await modos.SairModoAutonomoAsync();
        Assert.True(resSaida3.Sucesso);
        Assert.False(tela.SuspensaoInibida);
        Assert.False(modos.ObterEstadoAtual().RestauracaoAutonomoPendente);
        Assert.Empty(energia.HistoricoDefinicoesTampa);
        Assert.Equal(chamadasReacenderAntes, tela.ChamadasReacenderTela);
    }

    [Fact]
    public async Task RegressaoAntesDepois_CancelamentoDuranteAtivacao_ExecutaRollbackSemTokenCancelado()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var energia = new ControleEnergiaRegressivoFake
        {
            AcaoTampaTomada = AcaoTampa.Suspender,
            AcaoTampaBateria = AcaoTampa.Suspender
        };
        using var cts = new CancellationTokenSource();
        var tela = new ControleTelaRegressivoFake
        {
            AoApagarTelaAsync = ct =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(ResultadoOperacaoEnergia.Ok("Tela apagada."));
            }
        };

        using var modos = new GerenciadorModosEnergia(energia, tela, relogio);
        await Assert.ThrowsAsync<OperationCanceledException>(() => modos.AtivarModoAutonomoAsync(TimeSpan.FromHours(1), cts.Token));

        Assert.False(modos.ObterEstadoAtual().ModoAutonomoAtivo);
        Assert.False(modos.ObterEstadoAtual().RestauracaoAutonomoPendente);
        Assert.Equal(AcaoTampa.Suspender, energia.AcaoTampaTomada);
        Assert.Equal(AcaoTampa.Suspender, energia.AcaoTampaBateria);
    }

    [Fact]
    public async Task RegressaoAntesDepois_ConcorrenciaEntreExpiracaoETransporte_SerializaSemSobrescreverEstadoFinal()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var energia = new ControleEnergiaRegressivoFake
        {
            AcaoTampaTomada = AcaoTampa.Suspender,
            AcaoTampaBateria = AcaoTampa.Suspender,
            HibernacaoDisponivel = true
        };
        var tela = new ControleTelaRegressivoFake();
        using var modos = new GerenciadorModosEnergia(energia, tela, relogio);

        Assert.True((await modos.AtivarModoAutonomoAsync(TimeSpan.FromHours(1))).Sucesso);
        relogio.Avancar(TimeSpan.FromHours(1));

        var entrouNaExpiracao = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var liberarExpiracao = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        energia.AoDefinirAcaoTampaAsync = async (alimentacao, acao, _) =>
        {
            if (alimentacao == TipoAlimentacao.Tomada && acao == AcaoTampa.Suspender)
            {
                entrouNaExpiracao.TrySetResult();
                await liberarExpiracao.Task.ConfigureAwait(false);
            }

            return ResultadoOperacaoEnergia.Ok($"Tampa {alimentacao} -> {acao}.");
        };

        var tarefaExpiracao = modos.AvaliarEventosModoAutonomoAsync();
        await entrouNaExpiracao.Task;

        // Dispara /transporte hibernar enquanto expiração ainda está em curso.
        var tarefaTransporte = modos.AtivarModoTransporteAsync(preferirHibernacao: true);
        await Task.Delay(30);
        Assert.False(tarefaTransporte.IsCompleted);

        liberarExpiracao.TrySetResult();

        var alertas = await tarefaExpiracao;
        var resTransporte = await tarefaTransporte;

        Assert.Single(alertas);
        Assert.True(resTransporte.Sucesso);
        var estadoFinal = modos.ObterEstadoAtual();
        Assert.False(estadoFinal.ModoAutonomoAtivo);
        Assert.True(estadoFinal.ModoTransporteAtivo);
        Assert.False(estadoFinal.RestauracaoAutonomoPendente);
        Assert.Equal(AcaoTampa.Hibernar, energia.AcaoTampaTomada);
        Assert.Equal(AcaoTampa.Hibernar, energia.AcaoTampaBateria);
        Assert.False(tela.SuspensaoInibida);
    }

    [Fact]
    public async Task RegressaoAntesDepois_ConcorrenciaTransporteAntesDaExpiracao_NaoExecutaExpiracaoAposTransporte()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var energia = new ControleEnergiaRegressivoFake
        {
            AcaoTampaTomada = AcaoTampa.Suspender,
            AcaoTampaBateria = AcaoTampa.Suspender,
            HibernacaoDisponivel = true
        };
        var tela = new ControleTelaRegressivoFake();
        using var modos = new GerenciadorModosEnergia(energia, tela, relogio);

        Assert.True((await modos.AtivarModoAutonomoAsync(TimeSpan.FromHours(1))).Sucesso);
        relogio.Avancar(TimeSpan.FromHours(1));

        var entrouNoTransporte = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var liberarTransporte = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        energia.AoDefinirAcaoTampaAsync = async (alimentacao, acao, _) =>
        {
            if (alimentacao == TipoAlimentacao.Tomada && acao == AcaoTampa.Hibernar)
            {
                entrouNoTransporte.TrySetResult();
                await liberarTransporte.Task.ConfigureAwait(false);
            }

            return ResultadoOperacaoEnergia.Ok($"Tampa {alimentacao} -> {acao}.");
        };

        var tarefaTransporte = modos.AtivarModoTransporteAsync(preferirHibernacao: true);
        await entrouNoTransporte.Task;

        var tarefaExpiracao = modos.AvaliarEventosModoAutonomoAsync();
        await Task.Delay(30);
        Assert.False(tarefaExpiracao.IsCompleted);

        liberarTransporte.TrySetResult();

        var resTransporte = await tarefaTransporte;
        var alertas = await tarefaExpiracao;

        Assert.True(resTransporte.Sucesso);
        Assert.Empty(alertas);
        var estadoFinal = modos.ObterEstadoAtual();
        Assert.False(estadoFinal.ModoAutonomoAtivo);
        Assert.True(estadoFinal.ModoTransporteAtivo);
        Assert.Equal(AcaoTampa.Hibernar, energia.AcaoTampaTomada);
        Assert.Equal(AcaoTampa.Hibernar, energia.AcaoTampaBateria);
    }

    [Fact]
    public async Task RegressaoAntesDepois_ReativacaoAposPendenciaParcial_PreservaOriginalDoItemPendenteELeAtualParaRestaurado()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var energia = new ControleEnergiaRegressivoFake
        {
            AcaoTampaTomada = AcaoTampa.Suspender,
            AcaoTampaBateria = AcaoTampa.Hibernar,
            HibernacaoDisponivel = true
        };
        var tela = new ControleTelaRegressivoFake();
        using var modos = new GerenciadorModosEnergia(energia, tela, relogio);

        Assert.True((await modos.AtivarModoAutonomoAsync(TimeSpan.FromHours(1))).Sucesso);

        // Saída parcial: Tomada restaura (Suspender), Bateria falha (fica ContinuarFuncionando com original Hibernar).
        energia.AoDefinirAcaoTampaAsync = (alimentacao, _, _) =>
        {
            if (alimentacao == TipoAlimentacao.Bateria)
            {
                return Task.FromResult(ResultadoOperacaoEnergia.Falha("Falha transitória DC."));
            }

            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Tomada restaurada."));
        };

        var resSaida = await modos.SairModoAutonomoAsync();
        Assert.False(resSaida.Sucesso);
        Assert.True(modos.ObterEstadoAtual().RestauracaoAutonomoPendente);

        // Usuário altera Tomada externamente para ContinuarFuncionando enquanto Bateria ainda está pendente.
        energia.AoDefinirAcaoTampaAsync = null;
        energia.AcaoTampaTomada = AcaoTampa.ContinuarFuncionando;

        // Nova ativação lê Tomada atual (ContinuarFuncionando) e preserva original pendente da Bateria (Hibernar).
        Assert.True((await modos.AtivarModoAutonomoAsync(TimeSpan.FromHours(2))).Sucesso);
        Assert.True((await modos.SairModoAutonomoAsync()).Sucesso);

        Assert.Equal(AcaoTampa.ContinuarFuncionando, energia.AcaoTampaTomada);
        Assert.Equal(AcaoTampa.Hibernar, energia.AcaoTampaBateria);
        Assert.False(modos.ObterEstadoAtual().RestauracaoAutonomoPendente);
    }
}
