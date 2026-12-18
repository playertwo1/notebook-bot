using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Ipc;
using NotebookBot.Tray;
using Xunit;

namespace NotebookBot.Tests;

public sealed class CicloVidaProcessosBandejaTests
{
    private const string SidTeste = "S-1-5-21-100-200-300-1001";
    private const string CaminhoOrca = @"C:\Apps\Orca\Orca.exe";
    private static readonly DateTimeOffset BaseUtc = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ProvedorServicosBandeja_RegistraSingletonsEDespoeExecutorESinalNoEncerramento()
    {
        var diretorioTemp = Path.Combine(Path.GetTempPath(), "nb-di-lifecycle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(diretorioTemp);
        try
        {
            var provider = ConfiguracaoBandejaNotebookBot.ConstruirProvedorServicos(op =>
                op.CaminhoDiretorioDados = diretorioTemp);

            var sinal1 = provider.GetRequiredService<SinalEncerramentoSessaoWindows>();
            var sinal2 = provider.GetRequiredService<SinalEncerramentoSessaoWindows>();
            var ambiente1 = provider.GetRequiredService<IAmbienteProcessosWindows>();
            var ambiente2 = provider.GetRequiredService<IAmbienteProcessosWindows>();
            var executorInstancia1 = provider.GetRequiredService<ExecutorProcessosAutorizadosInstancia>();
            var executorInstancia2 = provider.GetRequiredService<ExecutorProcessosAutorizadosInstancia>();
            var executorSessao = provider.GetRequiredService<IExecutorSessaoWindows>();

            Assert.Same(sinal1, sinal2);
            Assert.Same(ambiente1, ambiente2);
            Assert.Equal("AmbienteProcessosWindowsReal", ambiente1.GetType().Name);
            Assert.Same(executorInstancia1, executorInstancia2);
            Assert.IsType<ExecutorSessaoWindows>(executorSessao);

            var campoSinalAmbiente = ambiente1.GetType()
                .GetField("_sinalEncerramentoSessao", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(campoSinalAmbiente);
            Assert.Same(sinal1, campoSinalAmbiente.GetValue(ambiente1));

            var campoExecutorSessao = typeof(ExecutorSessaoWindows)
                .GetField("_executorProcessos", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(campoExecutorSessao);
            Assert.Same(executorInstancia1, campoExecutorSessao.GetValue(executorSessao));

            var campoDisposedSinal = typeof(SinalEncerramentoSessaoWindows)
                .GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(campoDisposedSinal);
            Assert.False((bool)campoDisposedSinal.GetValue(sinal1)!);

            await provider.DisposeAsync();

            Assert.True((bool)campoDisposedSinal.GetValue(sinal1)!);
        }
        finally
        {
            if (Directory.Exists(diretorioTemp))
            {
                Directory.Delete(diretorioTemp, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ProvedorServicosBandeja_DisposeAsyncDescartaHandlesRetidosEmExecutorProcessos()
    {
        var diretorioTemp = Path.Combine(Path.GetTempPath(), "nb-di-handles-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(diretorioTemp);
        try
        {
            var processoRetido = new ProcessoRastreavelFake(4242, "Orca", CaminhoOrca, SidTeste, 1, BaseUtc);
            var ambiente = new AmbienteProcessosSimplesFake(SidTeste, 1, BaseUtc, processoRetido);
            var fs = new SistemaArquivosSimplesFake(CaminhoOrca);

            var services = new ServiceCollection();
            services.AdicionarServicosBandeja(op => op.CaminhoDiretorioDados = diretorioTemp);
            services.AddSingleton<IAmbienteProcessosWindows>(ambiente);
            services.AddSingleton(sp => new ExecutorProcessosAutorizadosInstancia(
                sp.GetRequiredService<IAmbienteProcessosWindows>(),
                fs));

            var provider = services.BuildServiceProvider();
            var executorSessao = provider.GetRequiredService<IExecutorSessaoWindows>();

            var listagem = executorSessao.ListarProcessosAutorizados(
                new Dictionary<AplicativoSessaoAutorizado, string?>
                {
                    [AplicativoSessaoAutorizado.Orca] = CaminhoOrca
                });

            Assert.True(listagem.Sucesso);
            Assert.Single(listagem.ProcessosAutorizados!);
            Assert.Equal(1, processoRetido.InstanciasRetidasAtivas);

            await provider.DisposeAsync();

            Assert.Equal(0, processoRetido.InstanciasRetidasAtivas);
        }
        finally
        {
            if (Directory.Exists(diretorioTemp))
            {
                Directory.Delete(diretorioTemp, recursive: true);
            }
        }
    }

    [Fact]
    public void SinalEncerramentoSessaoWindows_ArmazenaDelegatesNomeadosEDisposeEhIdempotente()
    {
        var campos = typeof(SinalEncerramentoSessaoWindows)
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic);

        Assert.Contains(campos, f => f.FieldType == typeof(SessionEndingEventHandler));
        Assert.Contains(campos, f => f.FieldType == typeof(SessionEndedEventHandler));

        var sinal = new SinalEncerramentoSessaoWindows();
        sinal.IniciarAssinatura();
        sinal.Dispose();
        sinal.Dispose();

        // Após Dispose(), chamar IniciarAssinatura() novamente não deve re-assinar.
        sinal.IniciarAssinatura();
        var campoAssinado = typeof(SinalEncerramentoSessaoWindows)
            .GetField("_assinado", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(campoAssinado);
        Assert.False((bool)campoAssinado.GetValue(sinal)!);
    }

    [Fact]
    public void ExecutorSessaoWindows_DelegaTodosOsSeisMetodosDeProcessosAutorizadosParaInstanciaInjetada()
    {
        var processo = new ProcessoRastreavelFake(5150, "Orca", CaminhoOrca, SidTeste, 1, BaseUtc)
        {
            SairAoFechar = true
        };
        var ambiente = new AmbienteProcessosSimplesFake(SidTeste, 1, BaseUtc, processo);
        var fs = new SistemaArquivosSimplesFake(CaminhoOrca);

        using var instancia = new ExecutorProcessosAutorizadosInstancia(ambiente, fs, TimeSpan.FromMilliseconds(50));
        using var executorSessao = new ExecutorSessaoWindows(instancia);

        var rAbrir = executorSessao.AbrirAplicativoAutorizado(AplicativoSessaoAutorizado.Orca, CaminhoOrca);
        Assert.True(rAbrir.Sucesso);
        Assert.Single(ambiente.Inicializacoes);

        var rListarSemMapa = executorSessao.ListarProcessosAutorizados();
        Assert.True(rListarSemMapa.Sucesso);
        Assert.Empty(rListarSemMapa.ProcessosAutorizados!);

        var rListarComMapa = executorSessao.ListarProcessosAutorizados(
            new Dictionary<AplicativoSessaoAutorizado, string?> { [AplicativoSessaoAutorizado.Orca] = CaminhoOrca });
        Assert.True(rListarComMapa.Sucesso);
        Assert.Single(rListarComMapa.ProcessosAutorizados!);

        var rFecharSemCaminho = executorSessao.FecharAplicativoAutorizadoNormal(AplicativoSessaoAutorizado.Orca);
        Assert.False(rFecharSemCaminho.Sucesso);
        Assert.True(rFecharSemCaminho.Indisponivel);

        var rFecharComCaminho = executorSessao.FecharAplicativoAutorizadoNormal(AplicativoSessaoAutorizado.Orca, CaminhoOrca);
        Assert.True(rFecharComCaminho.Sucesso);
        Assert.Equal(1, processo.ChamadasFecharNormal);

        // Reabre estado simulado para testar ReiniciarAplicativoAutorizado.
        processo.ReiniciarEstadoVivo();
        var rReiniciar = executorSessao.ReiniciarAplicativoAutorizado(AplicativoSessaoAutorizado.Orca, CaminhoOrca);
        Assert.True(rReiniciar.Sucesso);
        Assert.Equal(2, ambiente.Inicializacoes.Count);
    }

    private sealed class SistemaArquivosSimplesFake(params string[] caminhosValidos) : IProvedorSistemaArquivosExecutavel
    {
        private readonly HashSet<string> _caminhos = new(
            caminhosValidos.Select(Path.GetFullPath),
            StringComparer.OrdinalIgnoreCase);

        public bool ArquivoExiste(string caminhoCanonico) => _caminhos.Contains(caminhoCanonico);

        public bool EhArquivoRegularLocal(string caminhoCanonico, out string? destinoResolvido)
        {
            destinoResolvido = null;
            return _caminhos.Contains(caminhoCanonico);
        }

        public bool EhDriveLocal(string raizDrive) => !string.IsNullOrWhiteSpace(raizDrive);
    }

    private sealed class AmbienteProcessosSimplesFake(
        string sidAtual,
        int sessaoAtualId,
        DateTimeOffset agoraUtc,
        params ProcessoRastreavelFake[] processos) : IAmbienteProcessosWindows
    {
        public List<(string Caminho, string Diretorio)> Inicializacoes { get; } = [];
        public DateTimeOffset AgoraUtc { get; private set; } = agoraUtc;

        public string? ObterSidProprietarioAtual() => sidAtual;
        public int ObterSessaoAtualId() => sessaoAtualId;
        public bool ReinicioOuDesligamentoEmAndamento() => false;

        public void AguardarIntervalo(TimeSpan intervalo)
        {
            AgoraUtc = AgoraUtc.Add(intervalo);
        }

        public IReadOnlyList<IProcessoSistemaInspecionado> ListarProcessosSistema()
            => processos.Select(p => p.CriarVisao(retida: false)).ToArray();

        public bool IniciarProcessoSemShell(string caminhoExeCanonico, string diretorioTrabalho, out int processId, out string? erro)
        {
            Inicializacoes.Add((caminhoExeCanonico, diretorioTrabalho));
            processId = 8000 + Inicializacoes.Count;
            erro = null;
            return true;
        }
    }

    private sealed class ProcessoRastreavelFake(
        int pid,
        string nome,
        string caminho,
        string sid,
        int sessaoId,
        DateTimeOffset inicioUtc)
    {
        public int ProcessId { get; } = pid;
        public string NomeProcesso { get; } = nome;
        public string Caminho { get; } = caminho;
        public string Sid { get; } = sid;
        public int SessaoId { get; } = sessaoId;
        public DateTimeOffset InicioUtc { get; } = inicioUtc;
        public int ChamadasFecharNormal { get; private set; }
        public int InstanciasRetidasAtivas { get; private set; }
        public bool SairAoFechar { get; init; }
        public bool HasExited { get; private set; }

        public void ReiniciarEstadoVivo() => HasExited = false;

        public IProcessoSistemaInspecionado CriarVisao(bool retida)
        {
            if (retida)
            {
                InstanciasRetidasAtivas++;
            }

            return new Visao(this, retida);
        }

        private sealed class Visao(ProcessoRastreavelFake dono, bool retida) : IProcessoSistemaInspecionado
        {
            private bool _disposed;

            public int ProcessId => dono.ProcessId;
            public string NomeProcesso => dono.NomeProcesso;
            public bool Respondendo => true;
            public double? RamMb => 42.0;
            public bool PossuiJanelaPrincipal => true;
            public bool HasExited => dono.HasExited;

            public bool TryObterCaminhoCompleto(out string? caminhoCompleto)
            {
                caminhoCompleto = dono.Caminho;
                return true;
            }

            public bool TryObterSidProprietario(out string? sidProprietario)
            {
                sidProprietario = dono.Sid;
                return true;
            }

            public bool TryObterSessaoId(out int sId)
            {
                sId = dono.SessaoId;
                return true;
            }

            public bool TryObterInicioUtc(out DateTimeOffset inicio)
            {
                inicio = dono.InicioUtc;
                return true;
            }

            public bool TryObterCodigoSaida(out int codigoSaida)
            {
                codigoSaida = 0;
                return dono.HasExited;
            }

            public bool SolicitarFechamentoNormal()
            {
                dono.ChamadasFecharNormal++;
                if (dono.SairAoFechar)
                {
                    dono.HasExited = true;
                }

                return true;
            }

            public IProcessoSistemaInspecionado? ReterInstanciaParaMonitoramento()
                => dono.CriarVisao(retida: true);

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                if (retida)
                {
                    dono.InstanciasRetidasAtivas--;
                }
            }
        }
    }
}
