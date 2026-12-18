using NotebookBot.Core;
using NotebookBot.Core.Energia;
using Xunit;

namespace NotebookBot.Tests;

public sealed class EstadoInternoModosEnergiaTests
{
    private sealed class RelogioFixo : IRelogio
    {
        public DateTimeOffset AgoraUtc { get; set; } = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class RepositorioMemoriaRastreavel : IRepositorioEstadoModosEnergia
    {
        public List<EstadoDuravelModoAutonomo> Salvos { get; } = [];
        public Func<EstadoDuravelModoAutonomo, CancellationToken, Task>? AoSalvarAsync { get; set; }

        public EstadoDuravelModoAutonomo? CarregarSeExistir() => Salvos.LastOrDefault();

        public async Task SalvarAsync(EstadoDuravelModoAutonomo estado, CancellationToken cancellationToken = default)
        {
            if (AoSalvarAsync is not null)
            {
                await AoSalvarAsync(estado, cancellationToken).ConfigureAwait(false);
            }

            Salvos.Add(estado);
        }
    }

    private sealed class ControleEnergiaStub : IControleEnergia
    {
        public Task<EstadoEnergiaSistema> ConsultarEstadoEnergiaAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<bool> ConsultarDisponibilidadeHibernacaoAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ResultadoOperacaoEnergia> DefinirAcaoTampaAsync(TipoAlimentacao alimentacao, AcaoTampa acao, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ResultadoOperacaoEnergia> AplicarPlanoEnergiaAsync(PlanoEnergiaBase plano, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ResultadoOperacaoEnergia> SuspenderAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ResultadoOperacaoEnergia> HibernarAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ResultadoOperacaoEnergia> DesligarAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ResultadoOperacaoEnergia> ReiniciarAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class ControleTelaStub : IControleTela
    {
        public Task<EstadoTela> ConsultarEstadoTelaAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ResultadoOperacaoEnergia> ApagarTelaSemBloquearAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ResultadoOperacaoEnergia> ReacenderTelaAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ResultadoOperacaoEnergia> BloquearSessaoAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ResultadoOperacaoEnergia> AjustarBrilhoAsync(int percentual, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ResultadoOperacaoEnergia> DefinirTempoDesligamentoVideoAsync(int segundosTomada, int segundosBateria, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<ResultadoOperacaoEnergia> DefinirInibicaoSuspensaoAsync(bool inibir, string? motivoPtBr = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private static EstadoInternoModosEnergia CriarEstadoComTodasAsFlagsAtivas(
        RepositorioMemoriaRastreavel repo,
        EstadoAnteriorModoAutonomo? anterior = null)
    {
        var relogio = new RelogioFixo();
        var estado = new EstadoInternoModosEnergia(relogio, repo)
        {
            ModoAutonomoAtivo = true,
            AutonomoIniciadoEmUtc = relogio.AgoraUtc.AddMinutes(-10),
            AutonomoExpiraEmUtc = relogio.AgoraUtc.AddMinutes(50),
            RecuperacaoPosReinicioPendente = true,
            OrigemInterruptaEstavaAtiva = true,
            AlertaTampaFechadaBateriaEmitido = true,
            AlertaBateriaCriticaEmitido = true,
            EstadoAnteriorAutonomo = anterior,
            ValorTemporarioTampaTomada = AcaoTampa.ContinuarFuncionando,
            ValorTemporarioTampaBateria = AcaoTampa.ContinuarFuncionando
        };
        estado.PendenciasRestauracao.TampaTomada = true;
        estado.PendenciasRestauracao.TampaBateria = true;
        estado.PendenciasRestauracao.ReacenderTela = true;
        estado.PendenciasRestauracao.InibicaoSuspensao = true;
        return estado;
    }

    private static void AssertTodasAsSeteFlagsLimpas(EstadoInternoModosEnergia estado)
    {
        Assert.False(estado.ModoAutonomoAtivo);
        Assert.Null(estado.AutonomoIniciadoEmUtc);
        Assert.Null(estado.AutonomoExpiraEmUtc);
        Assert.False(estado.RecuperacaoPosReinicioPendente);
        Assert.False(estado.OrigemInterruptaEstavaAtiva);
        Assert.False(estado.AlertaTampaFechadaBateriaEmitido);
        Assert.False(estado.AlertaBateriaCriticaEmitido);
    }

    [Fact]
    public async Task LimparEstadoSemSnapshotAsync_LimpaTodasAsSeteFlagsPendenciasETemporariosEPersisteMelhorEsforco()
    {
        var repo = new RepositorioMemoriaRastreavel();
        var estado = CriarEstadoComTodasAsFlagsAtivas(repo);

        await estado.LimparEstadoSemSnapshotAsync();

        AssertTodasAsSeteFlagsLimpas(estado);
        Assert.False(estado.PendenciasRestauracao.PossuiAlguma);
        Assert.Null(estado.ValorTemporarioTampaTomada);
        Assert.Null(estado.ValorTemporarioTampaBateria);
        Assert.Single(repo.Salvos);
        Assert.False(repo.Salvos[0].ModoAutonomoAtivo);
        Assert.False(repo.Salvos[0].Pendencias.PossuiAlguma);
    }

    [Fact]
    public async Task DesativadorERestaurador_SemSnapshot_LimpamTodasAsSeteFlagsConsistentemente()
    {
        var repoDesativacao = new RepositorioMemoriaRastreavel();
        var estadoDesativacao = CriarEstadoComTodasAsFlagsAtivas(repoDesativacao, anterior: null);
        var restaurador1 = new RestauradorPendenteModoAutonomo(new ControleEnergiaStub(), new ControleTelaStub(), estadoDesativacao);
        var desativador = new DesativadorModoAutonomo(estadoDesativacao, restaurador1);

        var resDesativacao = await desativador.SairModoAutonomoInternoAsync(CancellationToken.None);

        Assert.False(resDesativacao.Sucesso);
        Assert.Equal("Não há snapshot anterior preservado para restaurar o modo autônomo.", resDesativacao.MensagemPtBr);
        AssertTodasAsSeteFlagsLimpas(estadoDesativacao);
        Assert.False(estadoDesativacao.PendenciasRestauracao.PossuiAlguma);
        Assert.Null(estadoDesativacao.ValorTemporarioTampaTomada);
        Assert.Null(estadoDesativacao.ValorTemporarioTampaBateria);
        Assert.Single(repoDesativacao.Salvos);

        var repoRecuperacao = new RepositorioMemoriaRastreavel();
        var estadoRecuperacao = CriarEstadoComTodasAsFlagsAtivas(repoRecuperacao, anterior: null);
        var restaurador2 = new RestauradorPendenteModoAutonomo(new ControleEnergiaStub(), new ControleTelaStub(), estadoRecuperacao);

        var resRecuperacao = await restaurador2.RecuperarAposReinicioInternoAsync(CancellationToken.None);

        Assert.False(resRecuperacao.Sucesso);
        Assert.True(resRecuperacao.AvisoIndisponibilidade);
        Assert.Equal("Registro pós-reinício sem snapshot original preservado; nenhuma política foi alterada.", resRecuperacao.MensagemPtBr);
        AssertTodasAsSeteFlagsLimpas(estadoRecuperacao);
        Assert.False(estadoRecuperacao.PendenciasRestauracao.PossuiAlguma);
        Assert.Null(estadoRecuperacao.ValorTemporarioTampaTomada);
        Assert.Null(estadoRecuperacao.ValorTemporarioTampaBateria);
        Assert.Single(repoRecuperacao.Salvos);
    }

    [Fact]
    public async Task FinalizarCicloAutonomoAsync_SemPendencias_PersisteAntesDeLimparMemoriaELimpaSnapshot()
    {
        var anterior = new EstadoAnteriorModoAutonomo(
            AcaoTampa.Suspender,
            AcaoTampa.Hibernar,
            TelaEstavaApagada: false,
            SuspensaoEstavaInibida: false,
            PlanoEnergiaOriginal: PlanoEnergiaBase.Equilibrado,
            EsquemaEnergiaOriginalId: "esquema-1");

        var repo = new RepositorioMemoriaRastreavel();
        var estado = CriarEstadoComTodasAsFlagsAtivas(repo, anterior);
        estado.PendenciasRestauracao.Limpar();

        var modoAtivoDurantePersistencia = false;
        repo.AoSalvarAsync = (_, _) =>
        {
            modoAtivoDurantePersistencia = estado.ModoAutonomoAtivo;
            return Task.CompletedTask;
        };

        var resultadoExecucao = new ResultadoExecucaoRestauracao([], ["tampa tomada"], [], false, false, CanceladoPeloChamador: false);
        var (falhasTotais, aindaTemPendencia) = await estado.FinalizarCicloAutonomoAsync(anterior, resultadoExecucao, CancellationToken.None);

        Assert.True(modoAtivoDurantePersistencia);
        Assert.Empty(falhasTotais);
        Assert.False(aindaTemPendencia);
        AssertTodasAsSeteFlagsLimpas(estado);
        Assert.Null(estado.EstadoAnteriorAutonomo);
        Assert.Null(estado.ValorTemporarioTampaTomada);
        Assert.Null(estado.ValorTemporarioTampaBateria);
        Assert.Single(repo.Salvos);
        Assert.Null(repo.Salvos[0].SnapshotOriginal);
    }

    [Fact]
    public async Task FinalizarCicloAutonomoAsync_ComPendenciasEFalhaPersistencia_PreservaSnapshotEMesclaErro()
    {
        var anterior = new EstadoAnteriorModoAutonomo(
            AcaoTampa.Suspender,
            AcaoTampa.Hibernar,
            TelaEstavaApagada: false,
            SuspensaoEstavaInibida: false,
            PlanoEnergiaOriginal: PlanoEnergiaBase.Equilibrado,
            EsquemaEnergiaOriginalId: "esquema-1");

        var repo = new RepositorioMemoriaRastreavel
        {
            AoSalvarAsync = (_, _) => throw new IOException("Disco cheio")
        };
        var estado = CriarEstadoComTodasAsFlagsAtivas(repo, anterior);
        estado.PendenciasRestauracao.Limpar();
        estado.PendenciasRestauracao.TampaBateria = true;

        var resultadoExecucao = new ResultadoExecucaoRestauracao(["tampa bateria (erro)"], [], [], false, false, CanceladoPeloChamador: false);
        var (falhasTotais, aindaTemPendencia) = await estado.FinalizarCicloAutonomoAsync(anterior, resultadoExecucao, CancellationToken.None);

        Assert.True(aindaTemPendencia);
        Assert.Equal(2, falhasTotais.Count);
        Assert.Equal("tampa bateria (erro)", falhasTotais[0]);
        Assert.Contains("falha ao persistir estado durável", falhasTotais[1]);
        AssertTodasAsSeteFlagsLimpas(estado);
        Assert.Same(anterior, estado.EstadoAnteriorAutonomo);
        Assert.Equal(AcaoTampa.ContinuarFuncionando, estado.ValorTemporarioTampaTomada);
        Assert.Equal(AcaoTampa.ContinuarFuncionando, estado.ValorTemporarioTampaBateria);
    }

    [Fact]
    public async Task FinalizarCicloAutonomoAsync_CanceladoPeloChamador_PersisteELimpaFlagsAntesDeLancar()
    {
        var anterior = new EstadoAnteriorModoAutonomo(
            AcaoTampa.Suspender,
            AcaoTampa.Hibernar,
            TelaEstavaApagada: false,
            SuspensaoEstavaInibida: false,
            PlanoEnergiaOriginal: PlanoEnergiaBase.Equilibrado,
            EsquemaEnergiaOriginalId: "esquema-1");

        var repo = new RepositorioMemoriaRastreavel();
        var estado = CriarEstadoComTodasAsFlagsAtivas(repo, anterior);
        estado.PendenciasRestauracao.Limpar();
        estado.PendenciasRestauracao.TampaBateria = true;

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var resultadoExecucao = new ResultadoExecucaoRestauracao([], [], [], false, false, CanceladoPeloChamador: true);

        var ex = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            estado.FinalizarCicloAutonomoAsync(anterior, resultadoExecucao, cts.Token));

        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.Single(repo.Salvos);
        Assert.True(repo.Salvos[0].Pendencias.TampaBateria);
        AssertTodasAsSeteFlagsLimpas(estado);
        Assert.Same(anterior, estado.EstadoAnteriorAutonomo);
    }
}
