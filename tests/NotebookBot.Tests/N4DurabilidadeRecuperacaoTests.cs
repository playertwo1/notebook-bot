using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NotebookBot.Core;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;
using NotebookBot.Core.Telemetria;
using NotebookBot.Service;
using NotebookBot.Service.Energia;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>
/// Testes regressivos antes/depois para durabilidade pré-escrita, gravação parcial de esquema/índice
/// e recuperação idempotente pós-reinício no módulo N4 (sem tocar energia, tela, registro, UI, SCM ou Telegram reais).
/// </summary>
public sealed class N4DurabilidadeRecuperacaoTests : IDisposable
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 13, 21, 0, 0, TimeSpan.Zero);
    private static readonly Guid GuidEsquemaA = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid GuidEsquemaB = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

    private readonly string _diretorioTemporario;

    public N4DurabilidadeRecuperacaoTests()
    {
        _diretorioTemporario = Path.Combine(Path.GetTempPath(), $"nb-n4-dur-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_diretorioTemporario);
    }

    public void Dispose()
    {
        if (Directory.Exists(_diretorioTemporario))
        {
            Directory.Delete(_diretorioTemporario, recursive: true);
        }
    }

    private sealed class BackendEnergiaFake : IBackendEnergiaWindows
    {
        public Guid EsquemaAtivo { get; set; } = GuidEsquemaA;
        public Dictionary<Guid, uint> IndicesAc { get; } = new() { [GuidEsquemaA] = 1, [GuidEsquemaB] = 1 };
        public Dictionary<Guid, uint> IndicesDc { get; } = new() { [GuidEsquemaA] = 1, [GuidEsquemaB] = 2 };
        public bool HibernacaoDisponivel { get; set; } = true;
        public bool NaTomada { get; set; } = true;
        public int? NivelBateria { get; set; } = 90;
        public Guid OverlayEfetivo { get; set; } = Guid.Empty;

        public uint StatusAtivarEsquema { get; set; }
        public Func<TipoAlimentacao, Guid, uint, uint>? AoGravarIndice { get; set; }
        public List<(TipoAlimentacao Alimentacao, Guid Esquema, uint Valor)> HistoricoGravacoes { get; } = [];

        public (bool NaTomada, int? NivelBateria) LerAlimentacaoEBateria() => (NaTomada, NivelBateria);

        public bool ConsultarDisponibilidadeHibernacao() => HibernacaoDisponivel;

        public uint ObterEsquemaAtivo(out Guid esquema)
        {
            esquema = EsquemaAtivo;
            return 0;
        }

        public uint LerIndiceTampa(TipoAlimentacao alimentacao, Guid esquema, out uint valor)
        {
            var mapa = alimentacao == TipoAlimentacao.Tomada ? IndicesAc : IndicesDc;
            return mapa.TryGetValue(esquema, out valor) ? 0u : 2u;
        }

        public uint GravarIndiceTampa(TipoAlimentacao alimentacao, Guid esquema, uint valor)
        {
            HistoricoGravacoes.Add((alimentacao, esquema, valor));
            if (AoGravarIndice is not null)
            {
                var custom = AoGravarIndice(alimentacao, esquema, valor);
                if (custom != 0)
                {
                    return custom;
                }
            }

            var mapa = alimentacao == TipoAlimentacao.Tomada ? IndicesAc : IndicesDc;
            mapa[esquema] = valor;
            return 0;
        }

        public uint AtivarEsquema(Guid esquema)
        {
            if (StatusAtivarEsquema != 0)
            {
                return StatusAtivarEsquema;
            }

            EsquemaAtivo = esquema;
            return 0;
        }

        public IReadOnlySet<Guid> EnumerarEsquemasInstalados() => IndicesAc.Keys.ToHashSet();

        public bool TryObterOverlayEfetivo(out Guid overlay)
        {
            overlay = OverlayEfetivo;
            return true;
        }

        public bool TryAtivarOverlay(Guid overlay, out uint status)
        {
            OverlayEfetivo = overlay;
            status = 0;
            return true;
        }

        public ResultadoOperacaoEnergia Suspender() => ResultadoOperacaoEnergia.Ok("Fake suspenso.");
        public ResultadoOperacaoEnergia Hibernar() => ResultadoOperacaoEnergia.Ok("Fake hibernado.");
        public ResultadoOperacaoEnergia Reiniciar() => ResultadoOperacaoEnergia.Ok("Fake reiniciado.");
        public ResultadoOperacaoEnergia Desligar() => ResultadoOperacaoEnergia.Ok("Fake desligado.");
    }

    private sealed class AdaptadorEnergiaPersistenteFake : IAdaptadorEnergiaWindows
    {
        public AcaoTampa? AcaoTampaTomada { get; set; } = AcaoTampa.Suspender;
        public AcaoTampa? AcaoTampaBateria { get; set; } = AcaoTampa.Suspender;
        public PlanoEnergiaBase? PlanoAtivo { get; set; } = PlanoEnergiaBase.Equilibrado;
        public string? EsquemaAtivoId { get; set; } = GuidEsquemaA.ToString("D");
        public bool HibernacaoDisponivel { get; set; } = true;
        public bool NaTomada { get; set; } = true;
        public int? NivelBateria { get; set; } = 85;
        public string? MotivoTomadaIndisponivel { get; set; }
        public string? MotivoBateriaIndisponivel { get; set; }

        public Func<TipoAlimentacao, AcaoTampa, ResultadoOperacaoEnergia>? AoDefinirTampa { get; set; }
        public List<(TipoAlimentacao Alimentacao, AcaoTampa Acao)> HistoricoDefinicoesTampa { get; } = [];
        public int ChamadasCriticas { get; private set; }

        public EstadoEnergiaSistema ConsultarEstadoEnergia() => new(
            AcaoTampaTomada: AcaoTampaTomada,
            AcaoTampaBateria: AcaoTampaBateria,
            EstadoTampa: EstadoTampa.Aberta,
            PlanoEnergiaAtivo: PlanoAtivo,
            HibernacaoDisponivel: HibernacaoDisponivel,
            NaTomada: NaTomada,
            NivelBateriaPercentual: NivelBateria,
            ModoSimulado: false,
            MotivoTampaTomadaIndisponivel: MotivoTomadaIndisponivel,
            MotivoTampaBateriaIndisponivel: MotivoBateriaIndisponivel,
            EsquemaEnergiaAtivoId: EsquemaAtivoId);

        public bool ConsultarDisponibilidadeHibernacao() => HibernacaoDisponivel;

        public ResultadoOperacaoEnergia DefinirAcaoTampa(TipoAlimentacao alimentacao, AcaoTampa acao)
        {
            HistoricoDefinicoesTampa.Add((alimentacao, acao));
            if (AoDefinirTampa is not null)
            {
                var res = AoDefinirTampa(alimentacao, acao);
                if (res.Sucesso)
                {
                    if (alimentacao == TipoAlimentacao.Tomada) AcaoTampaTomada = acao;
                    else AcaoTampaBateria = acao;
                }

                return res;
            }

            if (acao == AcaoTampa.Hibernar && !HibernacaoDisponivel)
            {
                return ResultadoOperacaoEnergia.Falha("Hibernação indisponível.", avisoIndisponibilidade: true);
            }

            if (alimentacao == TipoAlimentacao.Tomada) AcaoTampaTomada = acao;
            else AcaoTampaBateria = acao;
            return ResultadoOperacaoEnergia.Ok($"Tampa {alimentacao} -> {acao}.");
        }

        public ResultadoOperacaoEnergia AplicarPlanoEnergia(PlanoEnergiaBase plano)
        {
            PlanoAtivo = plano;
            return ResultadoOperacaoEnergia.Ok($"Plano {plano}.");
        }

        public ResultadoOperacaoEnergia Suspender() { ChamadasCriticas++; return ResultadoOperacaoEnergia.Ok("Suspenso."); }
        public ResultadoOperacaoEnergia Hibernar() { ChamadasCriticas++; return ResultadoOperacaoEnergia.Ok("Hibernado."); }
        public ResultadoOperacaoEnergia Reiniciar() { ChamadasCriticas++; return ResultadoOperacaoEnergia.Ok("Reiniciado."); }
        public ResultadoOperacaoEnergia Desligar() { ChamadasCriticas++; return ResultadoOperacaoEnergia.Ok("Desligado."); }
    }

    private sealed class ControleTelaRastreavelFake : IControleTela
    {
        public bool TelaApagada { get; set; }
        public bool SuspensaoInibida { get; set; }
        public int ChamadasApagarTela { get; private set; }
        public int ChamadasReacenderTela { get; private set; }
        public int ChamadasDefinirInibicao { get; private set; }

        public Task<EstadoTela> ConsultarEstadoTelaAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new EstadoTela(TelaApagada, false, 50, 1800, 600, SuspensaoInibida, null, false));

        public Task<ResultadoOperacaoEnergia> ApagarTelaSemBloquearAsync(CancellationToken cancellationToken = default)
        {
            ChamadasApagarTela++;
            TelaApagada = true;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Tela apagada."));
        }

        public Task<ResultadoOperacaoEnergia> ReacenderTelaAsync(CancellationToken cancellationToken = default)
        {
            ChamadasReacenderTela++;
            TelaApagada = false;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Tela reacendida."));
        }

        public Task<ResultadoOperacaoEnergia> BloquearSessaoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Bloqueada."));

        public Task<ResultadoOperacaoEnergia> AjustarBrilhoAsync(int percentual, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Brilho ajustado."));

        public Task<ResultadoOperacaoEnergia> DefinirTempoDesligamentoVideoAsync(int segundosTomada, int segundosBateria, CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoOperacaoEnergia.Ok("Tempo ajustado."));

        public Task<ResultadoOperacaoEnergia> DefinirInibicaoSuspensaoAsync(bool inibir, string? motivo = null, CancellationToken cancellationToken = default)
        {
            ChamadasDefinirInibicao++;
            SuspensaoInibida = inibir;
            return Task.FromResult(ResultadoOperacaoEnergia.Ok("Inibição atualizada."));
        }
    }

    private sealed class RepositorioFalhaControlada : IRepositorioEstadoModosEnergia
    {
        private readonly IRepositorioEstadoModosEnergia _interno;
        public Func<int, EstadoDuravelModoAutonomo, Exception?>? AoSalvar { get; set; }
        public int ChamadasSalvar { get; private set; }

        public RepositorioFalhaControlada(IRepositorioEstadoModosEnergia interno)
        {
            _interno = interno;
        }

        public EstadoDuravelModoAutonomo? CarregarSeExistir() => _interno.CarregarSeExistir();

        public Task SalvarAsync(EstadoDuravelModoAutonomo estado, CancellationToken cancellationToken = default)
        {
            ChamadasSalvar++;
            var ex = AoSalvar?.Invoke(ChamadasSalvar, estado);
            if (ex is not null)
            {
                return Task.FromException(ex);
            }

            return _interno.SalvarAsync(estado, cancellationToken);
        }
    }

    private sealed class CofreMemoriaFake : ICofreCredenciais
    {
        private string? _token;
        public Task<bool> PossuiTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(!string.IsNullOrWhiteSpace(_token));
        public Task SalvarTokenAsync(string token, CancellationToken cancellationToken = default) { _token = token; return Task.CompletedTask; }
        public Task<string?> ObterTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult(_token);
        public Task RemoverTokenAsync(CancellationToken cancellationToken = default) { _token = null; return Task.CompletedTask; }
    }

    private sealed class ColetorDesempenhoFixo : IColetorDesempenho
    {
        public Task<DesempenhoSistema> ColetarAsync(CancellationToken cancellationToken) =>
            Task.FromResult(N3TelemetriaESensoresTests.CriarDesempenhoSintetico());
    }

    private sealed class ColetorBateriaFixo : IColetorBateria
    {
        public Task<BateriaSistema> ColetarAsync(CancellationToken cancellationToken) =>
            Task.FromResult(N3TelemetriaESensoresTests.CriarBateriaSintetica());
    }

    private sealed class ColetorTermicoFixo : IColetorTermico
    {
        public Task<TermicoSistema> ColetarAsync(CancellationToken cancellationToken) =>
            Task.FromResult(N3TelemetriaESensoresTests.CriarTermicoSintetico());
    }

    private sealed class ColetorRedeFixo : IColetorRede
    {
        public Task<RedeSistema> ColetarAsync(CancellationToken cancellationToken) =>
            Task.FromResult(N3TelemetriaESensoresTests.CriarRedeSintetica());
    }

    private sealed class ColetorSamsungFixo : IColetorSamsung
    {
        public Task<SamsungSistema> ColetarAsync(CancellationToken cancellationToken) =>
            Task.FromResult(SamsungSistema.Indisponivel(EstadoColetor.Degradado, "Fake"));
    }

    [Fact]
    public async Task RegressaoAntesDepois_PersistenciaFalhaAntesDaPrimeiraEscrita_RecusaSemAlterarSistema()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var adaptador = new AdaptadorEnergiaPersistenteFake
        {
            AcaoTampaTomada = AcaoTampa.Suspender,
            AcaoTampaBateria = AcaoTampa.Hibernar,
            HibernacaoDisponivel = true
        };
        var energia = new ControleEnergiaServico(adaptador);
        var tela = new ControleTelaRastreavelFake();
        var repoReal = new RepositorioEstadoModosEnergia(Path.Combine(_diretorioTemporario, "falha-pre"));
        var repoFalho = new RepositorioFalhaControlada(repoReal)
        {
            AoSalvar = (_, _) => new IOException("Disco protegido ou cheio.")
        };

        using var modos = new GerenciadorModosEnergia(energia, tela, relogio, repoFalho);
        var res = await modos.AtivarModoAutonomoAsync(TimeSpan.FromHours(1));

        // Recusa antes de qualquer escrita temporária no sistema.
        Assert.False(res.Sucesso);
        Assert.Contains("persistir", res.MensagemPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(adaptador.HistoricoDefinicoesTampa);
        Assert.Equal(0, tela.ChamadasApagarTela);
        Assert.Equal(0, tela.ChamadasDefinirInibicao);
        Assert.Equal(AcaoTampa.Suspender, adaptador.AcaoTampaTomada);
        Assert.Equal(AcaoTampa.Hibernar, adaptador.AcaoTampaBateria);
        Assert.False(modos.ObterEstadoAtual().ModoAutonomoAtivo);
        Assert.False(modos.ObterEstadoAtual().RestauracaoAutonomoPendente);
        Assert.False(File.Exists(repoReal.CaminhoArquivo));

        // Falha de persistência na etapa 2 (após Tomada já escrita) faz rollback limpo de Tomada.
        var repoFalhaEtapa2 = new RepositorioFalhaControlada(new RepositorioEstadoModosEnergia(Path.Combine(_diretorioTemporario, "falha-etapa2")))
        {
            AoSalvar = (chamada, _) => chamada == 2 ? new IOException("Erro transitório na segunda gravação.") : null
        };
        using var modos2 = new GerenciadorModosEnergia(energia, tela, relogio, repoFalhaEtapa2);
        var res2 = await modos2.AtivarModoAutonomoAsync(TimeSpan.FromHours(1));

        Assert.False(res2.Sucesso);
        Assert.Equal(AcaoTampa.Suspender, adaptador.AcaoTampaTomada);
        Assert.Equal(AcaoTampa.Hibernar, adaptador.AcaoTampaBateria);
    }

    [Fact]
    public void RegressaoAntesDepois_AdaptadorEnergiaWindows_GravacaoParcialSeguidaDeErroAtivarEsquema_ReverteIndiceERelataFalha()
    {
        var backend = new BackendEnergiaFake
        {
            EsquemaAtivo = GuidEsquemaA,
            StatusAtivarEsquema = 5 // ERROR_ACCESS_DENIED ao ativar esquema após gravar índice
        };
        backend.IndicesAc[GuidEsquemaA] = 1; // Suspender

        var adaptador = new AdaptadorEnergiaWindows(backend);

        // 1) Falha ao ativar esquema após PowerWriteACValueIndex -> adaptador reverte índice AC para 1 (Suspender).
        var resRevertido = adaptador.DefinirAcaoTampa(TipoAlimentacao.Tomada, AcaoTampa.ContinuarFuncionando);
        Assert.False(resRevertido.Sucesso);
        Assert.Contains("revertido", resRevertido.MensagemPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1u, backend.IndicesAc[GuidEsquemaA]);
        Assert.Equal(2, backend.HistoricoGravacoes.Count);

        // 2) Se a reversão também falhar -> relata explicitamente que política permaneceu alterada.
        backend.AoGravarIndice = (_, _, valor) => valor == 1u ? 19u : 0u;
        var resSemReverter = adaptador.DefinirAcaoTampa(TipoAlimentacao.Tomada, AcaoTampa.ContinuarFuncionando);
        Assert.False(resSemReverter.Sucesso);
        Assert.Contains("permaneceu alterada", resSemReverter.MensagemPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0u, backend.IndicesAc[GuidEsquemaA]);

        // 3) ConsultarEstadoEnergia expõe EsquemaEnergiaAtivoId e PlanoEnergiaAtivo.
        var estado = adaptador.ConsultarEstadoEnergia();
        Assert.Equal(GuidEsquemaA.ToString("D"), estado.EsquemaEnergiaAtivoId);
        Assert.Equal(PlanoEnergiaBase.Equilibrado, estado.PlanoEnergiaAtivo);
    }

    [Fact]
    public async Task RegressaoAntesDepois_ErroAposEscritaParcialNoGerenciador_DetectaReverteEPreservaPendenciaDuravel()
    {
        var dir = Path.Combine(_diretorioTemporario, "parcial-erro");
        var repo = new RepositorioEstadoModosEnergia(dir);
        var relogio = new RelogioFalso(BaseUtc);
        var adaptador = new AdaptadorEnergiaPersistenteFake
        {
            AcaoTampaTomada = AcaoTampa.Suspender,
            AcaoTampaBateria = AcaoTampa.Hibernar,
            HibernacaoDisponivel = true
        };
        var tela = new ControleTelaRastreavelFake();

        // Simula gravação parcial seguida de erro na etapa Tomada (escreveu ContinuarFuncionando e retornou falha).
        adaptador.AoDefinirTampa = (alim, acao) =>
        {
            if (alim == TipoAlimentacao.Tomada && acao == AcaoTampa.ContinuarFuncionando)
            {
                adaptador.AcaoTampaTomada = AcaoTampa.ContinuarFuncionando;
                return ResultadoOperacaoEnergia.Falha("PowerSetActiveScheme falhou após gravar índice AC.");
            }

            return ResultadoOperacaoEnergia.Ok("Rollback ok.");
        };

        using (var modos1 = new GerenciadorModosEnergia(new ControleEnergiaServico(adaptador), tela, relogio, repo))
        {
            var res = await modos1.AtivarModoAutonomoAsync(TimeSpan.FromHours(1));
            Assert.False(res.Sucesso);
            // Rollback detectou a gravação parcial e reverteu Tomada para Suspender.
            Assert.Equal(AcaoTampa.Suspender, adaptador.AcaoTampaTomada);
            Assert.False(modos1.ObterEstadoAtual().RestauracaoAutonomoPendente);
        }

        // Agora simula gravação parcial em Bateria seguida de exceção e falha no rollback -> pendência fica durável em disco.
        adaptador.AoDefinirTampa = (alim, acao) =>
        {
            if (alim == TipoAlimentacao.Bateria && acao == AcaoTampa.ContinuarFuncionando)
            {
                adaptador.AcaoTampaBateria = AcaoTampa.ContinuarFuncionando;
                throw new InvalidOperationException("Falha após escrita parcial DC");
            }

            if (alim == TipoAlimentacao.Bateria && acao == AcaoTampa.Hibernar)
            {
                return ResultadoOperacaoEnergia.Falha("Falha transitória ao reverter DC.");
            }

            return ResultadoOperacaoEnergia.Ok("OK");
        };

        using (var modos2 = new GerenciadorModosEnergia(new ControleEnergiaServico(adaptador), tela, relogio, repo))
        {
            var res2 = await modos2.AtivarModoAutonomoAsync(TimeSpan.FromHours(1));
            Assert.False(res2.Sucesso);
            Assert.True(modos2.ObterEstadoAtual().RestauracaoAutonomoPendente);
            Assert.Equal(AcaoTampa.Suspender, adaptador.AcaoTampaTomada);
            Assert.Equal(AcaoTampa.ContinuarFuncionando, adaptador.AcaoTampaBateria);
        }

        // Recria gerenciador após reinício com adaptador saudável -> recupera apenas Bateria pendente.
        adaptador.AoDefinirTampa = null;
        adaptador.HistoricoDefinicoesTampa.Clear();

        using var modos3 = new GerenciadorModosEnergia(new ControleEnergiaServico(adaptador), tela, relogio, repo);
        Assert.True(modos3.ObterEstadoAtual().RestauracaoAutonomoPendente);
        var resRec = await modos3.RecuperarAposReinicioAsync();

        Assert.True(resRec.Sucesso);
        Assert.False(modos3.ObterEstadoAtual().RestauracaoAutonomoPendente);
        Assert.Equal(AcaoTampa.Hibernar, adaptador.AcaoTampaBateria);
        Assert.Single(adaptador.HistoricoDefinicoesTampa);
        Assert.Equal((TipoAlimentacao.Bateria, AcaoTampa.Hibernar), adaptador.HistoricoDefinicoesTampa[0]);
    }

    [Fact]
    public async Task RegressaoAntesDepois_InterrupcaoSemSair_RecriarServicoEWorker_RecuperaIdempotenteSemLigarTelaOuComandosCriticos()
    {
        var dir = Path.Combine(_diretorioTemporario, "restart-di");
        var relogio = new RelogioFalso(BaseUtc);
        var adaptador = new AdaptadorEnergiaPersistenteFake
        {
            AcaoTampaTomada = AcaoTampa.Suspender,
            AcaoTampaBateria = AcaoTampa.Hibernar,
            PlanoAtivo = PlanoEnergiaBase.Equilibrado,
            EsquemaAtivoId = GuidEsquemaA.ToString("D"),
            HibernacaoDisponivel = true
        };
        var tela1 = new ControleTelaRastreavelFake();
        var transporte = new TransporteTelegramSimulado();

        // Instância 1 do serviço (via composição DI real) ativa /autonomo e é encerrada abruptamente sem sair.
        var services1 = CriarServicosComFake(dir, relogio, adaptador, tela1, transporte);
        await using (var provider1 = services1.BuildServiceProvider())
        {
            var modos1 = provider1.GetRequiredService<GerenciadorModosEnergia>();
            var resAtivar = await modos1.AtivarModoAutonomoAsync(TimeSpan.FromHours(2));
            Assert.True(resAtivar.Sucesso);
            Assert.Equal(AcaoTampa.ContinuarFuncionando, adaptador.AcaoTampaTomada);
            Assert.Equal(AcaoTampa.ContinuarFuncionando, adaptador.AcaoTampaBateria);
            Assert.True(tela1.TelaApagada);
            Assert.True(tela1.SuspensaoInibida);

            var repo = provider1.GetRequiredService<RepositorioEstadoModosEnergia>();
            Assert.True(File.Exists(repo.CaminhoArquivo));
            ValidarAclRestrita(new DirectoryInfo(dir).GetAccessControl());
            ValidarAclRestrita(new FileInfo(repo.CaminhoArquivo).GetAccessControl());

            var gravado = repo.CarregarSeExistir();
            Assert.NotNull(gravado);
            Assert.True(gravado!.ModoAutonomoAtivo);
            Assert.Equal(AcaoTampa.Suspender, gravado.SnapshotOriginal?.AcaoTampaTomada);
            Assert.Equal(AcaoTampa.Hibernar, gravado.SnapshotOriginal?.AcaoTampaBateria);
            Assert.Equal(PlanoEnergiaBase.Equilibrado, gravado.SnapshotOriginal?.PlanoEnergiaOriginal);
            Assert.Equal(GuidEsquemaA.ToString("D"), gravado.SnapshotOriginal?.EsquemaEnergiaOriginalId);
        }

        // Instância 2 do serviço (pós-reinício/boot): não liga tela no boot e não repete comandos críticos.
        adaptador.HistoricoDefinicoesTampa.Clear();
        var tela2 = new ControleTelaRastreavelFake { TelaApagada = false, SuspensaoInibida = false };
        var services2 = CriarServicosComFake(dir, relogio, adaptador, tela2, transporte);

        await using var provider2 = services2.BuildServiceProvider();
        var modos2 = provider2.GetRequiredService<GerenciadorModosEnergia>();
        Assert.False(modos2.ObterEstadoAtual().ModoAutonomoAtivo);
        Assert.True(modos2.ObterEstadoAtual().RestauracaoAutonomoPendente);

        var worker2 = provider2.GetServices<IHostedService>().OfType<MonitorModosEnergiaWorker>().Single();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await worker2.StartAsync(cts.Token);

        await AguardarCondicaoAsync(() => !modos2.ObterEstadoAtual().RestauracaoAutonomoPendente, TimeSpan.FromSeconds(3));
        await worker2.StopAsync(CancellationToken.None);

        Assert.Equal(AcaoTampa.Suspender, adaptador.AcaoTampaTomada);
        Assert.Equal(AcaoTampa.Hibernar, adaptador.AcaoTampaBateria);
        Assert.Equal(0, tela2.ChamadasReacenderTela); // Nunca liga a tela no boot!
        Assert.Equal(0, adaptador.ChamadasCriticas);   // Nunca repete comandos críticos no boot!
        Assert.False(modos2.ObterEstadoAtual().ModoAutonomoAtivo);
        Assert.False(modos2.ObterEstadoAtual().RestauracaoAutonomoPendente);

        // Idempotência: segunda chamada de recuperação não reescreve políticas no sistema.
        adaptador.HistoricoDefinicoesTampa.Clear();
        var resSegunda = await modos2.RecuperarAposReinicioAsync();
        Assert.True(resSegunda.Sucesso);
        Assert.Empty(adaptador.HistoricoDefinicoesTampa);
    }

    [Fact]
    public async Task RegressaoAntesDepois_MudancaManualECancelamento_NaoSobrescreveMudancaManualEPreservaRestante()
    {
        var dir = Path.Combine(_diretorioTemporario, "manual-cancelamento");
        var repo = new RepositorioEstadoModosEnergia(dir);
        var relogio = new RelogioFalso(BaseUtc);
        var adaptador = new AdaptadorEnergiaPersistenteFake
        {
            AcaoTampaTomada = AcaoTampa.Suspender,
            AcaoTampaBateria = AcaoTampa.Suspender,
            HibernacaoDisponivel = true
        };
        var tela = new ControleTelaRastreavelFake();

        using (var modos1 = new GerenciadorModosEnergia(new ControleEnergiaServico(adaptador), tela, relogio, repo))
        {
            Assert.True((await modos1.AtivarModoAutonomoAsync(TimeSpan.FromHours(1))).Sucesso);
        }

        // Usuário altera manualmente Tomada para Hibernar no Windows enquanto Bateria continua ContinuarFuncionando (do app).
        adaptador.AcaoTampaTomada = AcaoTampa.Hibernar;
        adaptador.HistoricoDefinicoesTampa.Clear();

        using (var modos2 = new GerenciadorModosEnergia(new ControleEnergiaServico(adaptador), tela, relogio, repo))
        {
            var resRec = await modos2.RecuperarAposReinicioAsync();
            Assert.True(resRec.Sucesso);
            Assert.Contains("preservada", resRec.MensagemPtBr, StringComparison.OrdinalIgnoreCase);

            // Tomada manual não foi sobrescrita; apenas Bateria pertencente ao app foi restaurada.
            Assert.Equal(AcaoTampa.Hibernar, adaptador.AcaoTampaTomada);
            Assert.Equal(AcaoTampa.Suspender, adaptador.AcaoTampaBateria);
            Assert.Single(adaptador.HistoricoDefinicoesTampa);
            Assert.Equal((TipoAlimentacao.Bateria, AcaoTampa.Suspender), adaptador.HistoricoDefinicoesTampa[0]);
            Assert.False(modos2.ObterEstadoAtual().RestauracaoAutonomoPendente);
        }

        // Cancelamento no meio da saída após restaurar Tomada preserva Bateria pendente no disco para próxima instância.
        adaptador.AcaoTampaTomada = AcaoTampa.Suspender;
        adaptador.AcaoTampaBateria = AcaoTampa.Suspender;
        using var cts = new CancellationTokenSource();

        using (var modos3 = new GerenciadorModosEnergia(new ControleEnergiaServico(adaptador), tela, relogio, repo))
        {
            Assert.True((await modos3.AtivarModoAutonomoAsync(TimeSpan.FromHours(1))).Sucesso);

            adaptador.AoDefinirTampa = (alim, acao) =>
            {
                if (alim == TipoAlimentacao.Tomada && acao == AcaoTampa.Suspender)
                {
                    cts.Cancel();
                }

                return ResultadoOperacaoEnergia.Ok("OK");
            };

            await Assert.ThrowsAsync<OperationCanceledException>(() => modos3.SairModoAutonomoAsync(cts.Token));
            Assert.Equal(AcaoTampa.Suspender, adaptador.AcaoTampaTomada);
            Assert.Equal(AcaoTampa.ContinuarFuncionando, adaptador.AcaoTampaBateria);
            Assert.True(modos3.ObterEstadoAtual().RestauracaoAutonomoPendente);
        }

        adaptador.AoDefinirTampa = null;
        adaptador.HistoricoDefinicoesTampa.Clear();
        using var modos4 = new GerenciadorModosEnergia(new ControleEnergiaServico(adaptador), tela, relogio, repo);
        Assert.True((await modos4.RecuperarAposReinicioAsync()).Sucesso);
        Assert.Equal(AcaoTampa.Suspender, adaptador.AcaoTampaBateria);
        Assert.Single(adaptador.HistoricoDefinicoesTampa);
        Assert.Equal((TipoAlimentacao.Bateria, AcaoTampa.Suspender), adaptador.HistoricoDefinicoesTampa[0]);
    }

    [Fact]
    public async Task RegressaoAntesDepois_PlanoOuEsquemaAlterado_NaoSobrescrevePlanoDiferenteEAvisaNaoRestauravel()
    {
        var dir = Path.Combine(_diretorioTemporario, "plano-alterado");
        var repo = new RepositorioEstadoModosEnergia(dir);
        var relogio = new RelogioFalso(BaseUtc);
        var adaptador = new AdaptadorEnergiaPersistenteFake
        {
            AcaoTampaTomada = AcaoTampa.Suspender,
            AcaoTampaBateria = AcaoTampa.Suspender,
            PlanoAtivo = PlanoEnergiaBase.Equilibrado,
            EsquemaAtivoId = GuidEsquemaA.ToString("D")
        };
        var tela = new ControleTelaRastreavelFake();

        using (var modos1 = new GerenciadorModosEnergia(new ControleEnergiaServico(adaptador), tela, relogio, repo))
        {
            Assert.True((await modos1.AtivarModoAutonomoAsync(TimeSpan.FromHours(1))).Sucesso);
        }

        // Sistema troca para plano diferente (Desempenho / EsquemaB) com políticas próprias.
        adaptador.PlanoAtivo = PlanoEnergiaBase.Desempenho;
        adaptador.EsquemaAtivoId = GuidEsquemaB.ToString("D");
        adaptador.AcaoTampaTomada = AcaoTampa.ContinuarFuncionando;
        adaptador.AcaoTampaBateria = AcaoTampa.Hibernar;
        adaptador.HistoricoDefinicoesTampa.Clear();

        using var modos2 = new GerenciadorModosEnergia(new ControleEnergiaServico(adaptador), tela, relogio, repo);
        var resRec = await modos2.RecuperarAposReinicioAsync();

        Assert.False(resRec.Sucesso);
        Assert.True(resRec.AvisoIndisponibilidade);
        Assert.Contains("plano", resRec.MensagemPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(adaptador.HistoricoDefinicoesTampa);
        Assert.Equal(AcaoTampa.ContinuarFuncionando, adaptador.AcaoTampaTomada);
        Assert.Equal(AcaoTampa.Hibernar, adaptador.AcaoTampaBateria);
        Assert.True(modos2.ObterEstadoAtual().RestauracaoAutonomoPendente);

        // Segunda tentativa no mesmo plano diferente continua idempotente (zero escritas).
        var resRec2 = await modos2.RecuperarAposReinicioAsync();
        Assert.False(resRec2.Sucesso);
        Assert.Empty(adaptador.HistoricoDefinicoesTampa);

        // Ao retornar ao plano original (Equilibrado / EsquemaA), restaura com segurança.
        adaptador.PlanoAtivo = PlanoEnergiaBase.Equilibrado;
        adaptador.EsquemaAtivoId = GuidEsquemaA.ToString("D");
        adaptador.AcaoTampaTomada = AcaoTampa.ContinuarFuncionando;
        adaptador.AcaoTampaBateria = AcaoTampa.ContinuarFuncionando;

        var resSaida = await modos2.SairModoAutonomoAsync();
        Assert.True(resSaida.Sucesso);
        Assert.Equal(AcaoTampa.Suspender, adaptador.AcaoTampaTomada);
        Assert.Equal(AcaoTampa.Suspender, adaptador.AcaoTampaBateria);
        Assert.False(modos2.ObterEstadoAtual().RestauracaoAutonomoPendente);
    }

    [Fact]
    public async Task RegressaoAntesDepois_OriginalHibernarComHibernacaoDesabilitadaNoReinicio_NaoSubstituiPorDesligamentoEPreservaPendencia()
    {
        var dir = Path.Combine(_diretorioTemporario, "hibernacao-indisp");
        var repo = new RepositorioEstadoModosEnergia(dir);
        var relogio = new RelogioFalso(BaseUtc);
        var adaptador = new AdaptadorEnergiaPersistenteFake
        {
            AcaoTampaTomada = AcaoTampa.Suspender,
            AcaoTampaBateria = AcaoTampa.Hibernar,
            HibernacaoDisponivel = true
        };
        var tela = new ControleTelaRastreavelFake();

        using (var modos1 = new GerenciadorModosEnergia(new ControleEnergiaServico(adaptador), tela, relogio, repo))
        {
            Assert.True((await modos1.AtivarModoAutonomoAsync(TimeSpan.FromHours(1))).Sucesso);
        }

        // Após reinício, hibernação ficou indisponível no Windows.
        adaptador.HibernacaoDisponivel = false;

        using var modos2 = new GerenciadorModosEnergia(new ControleEnergiaServico(adaptador), tela, relogio, repo);
        var resRec = await modos2.RecuperarAposReinicioAsync();

        Assert.False(resRec.Sucesso);
        Assert.True(resRec.AvisoIndisponibilidade);
        Assert.Contains("hibernação está indisponível", resRec.MensagemPtBr, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(AcaoTampa.Suspender, adaptador.AcaoTampaTomada);
        Assert.Equal(AcaoTampa.ContinuarFuncionando, adaptador.AcaoTampaBateria);
        Assert.Equal(0, adaptador.ChamadasCriticas);
        Assert.True(modos2.ObterEstadoAtual().RestauracaoAutonomoPendente);
    }

    [Fact]
    public async Task RegressaoAntesDepois_IntegracaoExpiracaoTransporteERegistroCorrompido()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var adaptador = new AdaptadorEnergiaPersistenteFake
        {
            AcaoTampaTomada = AcaoTampa.Suspender,
            AcaoTampaBateria = AcaoTampa.Suspender
        };
        var tela = new ControleTelaRastreavelFake();

        // 1. Expiração limpa persistência durável.
        var dirExp = Path.Combine(_diretorioTemporario, "expiracao");
        var repoExp = new RepositorioEstadoModosEnergia(dirExp);
        using (var modos1 = new GerenciadorModosEnergia(new ControleEnergiaServico(adaptador), tela, relogio, repoExp))
        {
            Assert.True((await modos1.AtivarModoAutonomoAsync(TimeSpan.FromMinutes(30))).Sucesso);
            relogio.Avancar(TimeSpan.FromMinutes(30));
            var alertas = await modos1.AvaliarEventosModoAutonomoAsync();
            Assert.Single(alertas);
        }

        using (var modos1Recriado = new GerenciadorModosEnergia(new ControleEnergiaServico(adaptador), tela, relogio, repoExp))
        {
            Assert.False(modos1Recriado.ObterEstadoAtual().RestauracaoAutonomoPendente);
        }

        // 2. /transporte após interrupção limpa pendência antiga e não reverte tampa após novo reinício.
        var dirTransp = Path.Combine(_diretorioTemporario, "transporte");
        var repoTransp = new RepositorioEstadoModosEnergia(dirTransp);
        using (var modos2 = new GerenciadorModosEnergia(new ControleEnergiaServico(adaptador), tela, relogio, repoTransp))
        {
            Assert.True((await modos2.AtivarModoAutonomoAsync(TimeSpan.FromHours(1))).Sucesso);
        }

        using (var modos2Pos = new GerenciadorModosEnergia(new ControleEnergiaServico(adaptador), tela, relogio, repoTransp))
        {
            Assert.True(modos2Pos.ObterEstadoAtual().RestauracaoAutonomoPendente);
            var resTransp = await modos2Pos.AtivarModoTransporteAsync(preferirHibernacao: true);
            Assert.True(resTransp.Sucesso);
            Assert.Equal(AcaoTampa.Hibernar, adaptador.AcaoTampaTomada);
            Assert.Equal(AcaoTampa.Hibernar, adaptador.AcaoTampaBateria);
            Assert.False(modos2Pos.ObterEstadoAtual().RestauracaoAutonomoPendente);
        }

        adaptador.HistoricoDefinicoesTampa.Clear();
        using (var modos2Depois = new GerenciadorModosEnergia(new ControleEnergiaServico(adaptador), tela, relogio, repoTransp))
        {
            Assert.False(modos2Depois.ObterEstadoAtual().RestauracaoAutonomoPendente);
            Assert.True((await modos2Depois.RecuperarAposReinicioAsync()).Sucesso);
            Assert.Empty(adaptador.HistoricoDefinicoesTampa);
        }

        // 3. Registro corrompido não derruba inicialização e avisa honestamente na recuperação.
        var dirCorrompido = Path.Combine(_diretorioTemporario, "corrompido");
        Directory.CreateDirectory(dirCorrompido);
        var repoCorrompido = new RepositorioEstadoModosEnergia(dirCorrompido);
        await File.WriteAllTextAsync(repoCorrompido.CaminhoArquivo, "{json-invalido");

        using var modosCorrompido = new GerenciadorModosEnergia(new ControleEnergiaServico(adaptador), tela, relogio, repoCorrompido);
        Assert.True(modosCorrompido.ObterEstadoAtual().RestauracaoAutonomoPendente);
        var resCorrompido = await modosCorrompido.RecuperarAposReinicioAsync();
        Assert.False(resCorrompido.Sucesso);
        Assert.True(resCorrompido.AvisoIndisponibilidade);
        Assert.Empty(adaptador.HistoricoDefinicoesTampa);
    }

    private static ServiceCollection CriarServicosComFake(
        string diretorioDados,
        IRelogio relogio,
        IAdaptadorEnergiaWindows adaptador,
        IControleTela controleTela,
        ITransporteTelegram transporte)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AdicionarServicosNotebookBot(opcoes =>
        {
            opcoes.CaminhoDiretorioDados = diretorioDados;
            opcoes.NomePipe = $"NotebookBot.DurTest.{Guid.NewGuid():N}";
            opcoes.SidProprietarioAutorizado = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        });

        services.AddSingleton(relogio);
        services.AddSingleton<ICofreCredenciais>(new CofreMemoriaFake());
        services.AddSingleton(transporte);
        services.AddSingleton(adaptador);
        services.AddSingleton(controleTela);
        services.AddSingleton(new OpcoesMonitoramentoEnergia(TimeSpan.FromMilliseconds(25)));
        services.AddSingleton<IColetorDesempenho>(new ColetorDesempenhoFixo());
        services.AddSingleton<IColetorBateria>(new ColetorBateriaFixo());
        services.AddSingleton<IColetorTermico>(new ColetorTermicoFixo());
        services.AddSingleton<IColetorRede>(new ColetorRedeFixo());
        services.AddSingleton<IColetorSamsung>(new ColetorSamsungFixo());
        return services;
    }

    private static void ValidarAclRestrita(FileSystemSecurity acl)
    {
        Assert.True(acl.AreAccessRulesProtected);
        var regras = acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToArray();

        Assert.NotEmpty(regras);

        var sidSystem = FabricaAclPipeWindows.ObterSidLocalSystem();
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual();
        var sidTodos = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var sidUsuarios = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var sidAutenticados = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);

        foreach (var regra in regras)
        {
            var sid = (SecurityIdentifier)regra.IdentityReference;
            Assert.NotEqual(sidTodos, sid);
            Assert.NotEqual(sidUsuarios, sid);
            Assert.NotEqual(sidAutenticados, sid);
            Assert.True(sid.Equals(sidSystem) || sid.Equals(sidAtual));
        }
    }

    private static async Task AguardarCondicaoAsync(Func<bool> condicao, TimeSpan limite)
    {
        var inicio = DateTime.UtcNow;
        while (!condicao())
        {
            if (DateTime.UtcNow - inicio > limite)
            {
                throw new TimeoutException("Condição esperada pelo teste não foi atingida dentro do prazo.");
            }

            await Task.Delay(15);
        }
    }
}
