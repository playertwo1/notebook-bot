using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using NotebookBot.Core;
using NotebookBot.Core.Ipc;
using NotebookBot.Service;
using NotebookBot.Tray;
using Xunit;

namespace NotebookBot.Tests;

public sealed class IpcIntegracaoSegurancaTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 13, 15, 0, 0, TimeSpan.Zero);

    private static string CriarNomePipeIsolado() => $"NotebookBot.Test.{Guid.NewGuid():N}";

    [Fact]
    public async Task HandshakeEBidirecional_PipeIsoladoWindowsReal_ExecutaPingEstadoEAcoesSimuladas()
    {
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var nomePipe = CriarNomePipeIsolado();
        var relogio = new RelogioFalso(BaseUtc);
        var loggerProvider = new ProvedorLogEmMemoria();
        using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(loggerProvider));

        var servidor = new ServidorIpcNamedPipe(
            new OpcoesIpcServidor
            {
                NomePipe = nomePipe,
                SidProprietarioAutorizado = sidAtual,
                PoliticaTimeout = new PoliticaTimeoutIpc(
                    TimeoutConexao: TimeSpan.FromSeconds(2),
                    TimeoutHandshake: TimeSpan.FromSeconds(2),
                    TimeoutLeituraEscrita: TimeSpan.FromSeconds(2),
                    IntervaloPing: TimeSpan.FromSeconds(10))
            },
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            loggerFactory.CreateLogger<ServidorIpcNamedPipe>());

        var despachante = new DespachanteAcoesSessaoSimulado(relogio);
        var viewModel = new PainelBandejaViewModel(relogio);
        despachante.EventoGerado += viewModel.AtualizarEventoSessao;

        await using var cliente = new ClienteIpcNamedPipe(
            new OpcoesIpcCliente
            {
                NomePipe = nomePipe,
                SidServidorEsperado = sidAtual
            },
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            despachante);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var tarefaServidor = servidor.ExecutarAsync(cts.Token);

        try
        {
            await servidor.AguardarServidorProntoAsync(cts.Token);
            await cliente.ConectarAsync(cts.Token);
            await servidor.AguardarSessaoConectadaAsync(cts.Token);

            Assert.True(cliente.EstaConectado);
            Assert.Equal(ProtocoloIpc.VersaoAtual, cliente.VersaoNegociada);
            Assert.True(servidor.SessaoInterativaConectada);

            // Cliente -> Servidor: Ping/Pong e EstadoServico
            var pong = await cliente.EnviarPingAsync(cts.Token);
            Assert.Equal(1, pong.Sequencia);

            var estado = await cliente.SolicitarEstadoServicoAsync(cts.Token);
            Assert.Equal(EstadoOperacionalServico.Ativo, estado.EstadoOperacional);
            Assert.True(estado.SessaoInterativaConectada);
            Assert.True(estado.ModoSimulado);
            Assert.Equal(ProtocoloIpc.VersaoAtual, estado.VersaoProtocoloAtiva);

            // Servidor -> Cliente (bidirecional): comandos tipados simulados de sessão
            var eventoTela = await servidor.EnviarComandoSessaoAsync(
                new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ApagarTela, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
                cts.Token);

            Assert.Equal(StatusExecucaoSessao.SimuladoComSucesso, eventoTela.Status);
            Assert.True(eventoTela.ModoSimulado);
            Assert.True(despachante.TelaApagadaSimulada);

            var eventoApp = await servidor.EnviarComandoSessaoAsync(
                new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.AbrirAplicativoAutorizado, AplicativoSessaoAutorizado.T3Code, BaseUtc),
                cts.Token);

            Assert.Equal(StatusExecucaoSessao.SimuladoComSucesso, eventoApp.Status);
            Assert.Contains(AplicativoSessaoAutorizado.T3Code, despachante.ObterAplicativosAbertosSimulados());
            Assert.Contains("T3Code", viewModel.ResumoUltimoEventoSessao, StringComparison.Ordinal);

            // Verifica que logs não expõem o SID bruto completo nem credenciais
            var logs = loggerProvider.ObterMensagens();
            Assert.NotEmpty(logs);
            Assert.All(logs, msg => Assert.DoesNotContain(sidAtual, msg, StringComparison.Ordinal));
        }
        finally
        {
            await cliente.DisposeAsync();
            await cts.CancelAsync();
            await tarefaServidor;
        }
    }

    [Fact]
    public async Task ConfiguracaoAusente_ServidorEClienteFalhamFechadosSemAbrirPipe()
    {
        var relogio = new RelogioFalso(BaseUtc);
        using var loggerFactory = LoggerFactory.Create(_ => { });

        var opcoesServidorSemSid = new OpcoesIpcServidor { NomePipe = CriarNomePipeIsolado() };
        Assert.False(opcoesServidorSemSid.EstaConfigurado);

        var servidor = new ServidorIpcNamedPipe(
            opcoesServidorSemSid,
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            loggerFactory.CreateLogger<ServidorIpcNamedPipe>());

        await Assert.ThrowsAsync<InvalidOperationException>(() => servidor.ExecutarAsync(CancellationToken.None));
        Assert.Equal(EstadoOperacionalServico.BloqueadoConfiguracao, servidor.EstadoOperacional);

        // Worker também falha fechado quando configuração está ausente (não abre pipe algum)
        var worker = new NotebookBotWorker(
            loggerFactory.CreateLogger<NotebookBotWorker>(),
            relogio,
            opcoesServidorSemSid,
            servidor);

        using var ctsWorker = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await worker.StartAsync(ctsWorker.Token);
        await Task.Delay(50, CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        // Cliente sem SidServidorEsperado falha fechado
        var opcoesClienteSemSid = new OpcoesIpcCliente { NomePipe = CriarNomePipeIsolado() };
        Assert.False(opcoesClienteSemSid.EstaConfigurado);

        var viewModel = new PainelBandejaViewModel(relogio);
        var despachante = new DespachanteAcoesSessaoSimulado(relogio);
        await using var cliente = new ClienteIpcNamedPipe(
            opcoesClienteSemSid,
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            despachante);

        await Assert.ThrowsAsync<InvalidOperationException>(() => cliente.ConectarAsync(CancellationToken.None));

        // Cliente apontando para servidor remoto falha fechado
        var opcoesRemotas = new OpcoesIpcCliente
        {
            NomeServidor = "192.168.1.50",
            NomePipe = CriarNomePipeIsolado(),
            SidServidorEsperado = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value
        };
        Assert.False(opcoesRemotas.EstaConfigurado);

        await using var gerenciador = new GerenciadorConexaoIpcBandeja(
            opcoesClienteSemSid,
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            despachante,
            viewModel);

        await gerenciador.ExecutarLoopAsync(CancellationToken.None);
        Assert.Equal(EstadoConexaoIpcBandeja.BloqueadoConfiguracao, gerenciador.EstadoAtual);
        Assert.Equal(EstadoConexaoIpcBandeja.BloqueadoConfiguracao, viewModel.EstadoConexaoIpc);
    }

    [Fact]
    public async Task VersaoIncompativel_ServidorRejeitaHandshakeIncompativel()
    {
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var nomePipe = CriarNomePipeIsolado();
        var relogio = new RelogioFalso(BaseUtc);
        using var loggerFactory = LoggerFactory.Create(_ => { });

        var servidor = new ServidorIpcNamedPipe(
            new OpcoesIpcServidor
            {
                NomePipe = nomePipe,
                SidProprietarioAutorizado = sidAtual
            },
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            loggerFactory.CreateLogger<ServidorIpcNamedPipe>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var tarefaServidor = servidor.ExecutarAsync(cts.Token);

        try
        {
            await servidor.AguardarServidorProntoAsync(cts.Token);

            await using var pipeBruto = new NamedPipeClientStream(".", nomePipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipeBruto.ConnectAsync(2000, cts.Token);

            var handshakeIncompativel = EnquadramentoIpc.CriarEnvelope(
                TipoMensagemIpc.Handshake,
                new HandshakeIpc(
                    VersaoMinimaSuportada: 99,
                    VersaoMaximaSuportada: 100,
                    OrigemCliente: "ClienteFuturo",
                    SessaoClienteId: Guid.NewGuid()),
                BaseUtc,
                versaoProtocolo: 99);

            await EnquadramentoIpc.EscreverEnvelopeAsync(
                pipeBruto,
                handshakeIncompativel,
                ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
                TimeSpan.FromSeconds(2),
                cts.Token);

            var resposta = await EnquadramentoIpc.LerEnvelopeAsync(
                pipeBruto,
                ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
                TimeSpan.FromSeconds(2),
                cts.Token);

            Assert.NotNull(resposta);
            Assert.Equal(TipoMensagemIpc.RespostaHandshake, resposta!.Tipo);
            var payload = EnquadramentoIpc.DesserializarPayload<RespostaHandshakeIpc>(resposta);
            Assert.False(payload.Aceito);
            Assert.Equal("versao_incompativel", payload.CodigoResultado);
            Assert.False(servidor.SessaoInterativaConectada);
            Assert.True(servidor.TotalConexoesRejeitadas >= 1);
        }
        finally
        {
            await cts.CancelAsync();
            await tarefaServidor;
        }
    }

    [Fact]
    public async Task LimiteTamanhoETimeoutHandshake_ServidorRejeitaESegueOperacional()
    {
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var nomePipe = CriarNomePipeIsolado();
        var relogio = new RelogioFalso(BaseUtc);
        using var loggerFactory = LoggerFactory.Create(_ => { });

        var servidor = new ServidorIpcNamedPipe(
            new OpcoesIpcServidor
            {
                NomePipe = nomePipe,
                SidProprietarioAutorizado = sidAtual,
                TamanhoMaximoMensagemBytes = 2048,
                PoliticaTimeout = new PoliticaTimeoutIpc(
                    TimeoutConexao: TimeSpan.FromSeconds(2),
                    TimeoutHandshake: TimeSpan.FromMilliseconds(150),
                    TimeoutLeituraEscrita: TimeSpan.FromSeconds(2),
                    IntervaloPing: TimeSpan.FromSeconds(10))
            },
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            loggerFactory.CreateLogger<ServidorIpcNamedPipe>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var tarefaServidor = servidor.ExecutarAsync(cts.Token);

        try
        {
            await servidor.AguardarServidorProntoAsync(cts.Token);

            // 1) Quadro acima do tamanho permitido (sem alocar payload)
            await using (var pipeGigante = new NamedPipeClientStream(".", nomePipe, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await pipeGigante.ConnectAsync(2000, cts.Token);
                await pipeGigante.WriteAsync(BitConverter.GetBytes(10_000_000), cts.Token);
                await pipeGigante.FlushAsync(cts.Token);

                var resposta = await EnquadramentoIpc.LerEnvelopeAsync(pipeGigante, 2048, TimeSpan.FromSeconds(2), cts.Token);
                Assert.Null(resposta);
            }

            // 2) Cliente ocioso que estoura TimeoutHandshake
            await using (var pipeLento = new NamedPipeClientStream(".", nomePipe, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await pipeLento.ConnectAsync(2000, cts.Token);
                var resposta = await EnquadramentoIpc.LerEnvelopeAsync(pipeLento, 2048, TimeSpan.FromSeconds(2), cts.Token);
                Assert.Null(resposta);
            }

            Assert.True(servidor.TotalConexoesRejeitadas >= 2);

            // 3) Cliente legítimo continua conectando normalmente após rejeições
            await using var clienteValido = new ClienteIpcNamedPipe(
                new OpcoesIpcCliente
                {
                    NomePipe = nomePipe,
                    SidServidorEsperado = sidAtual,
                    TamanhoMaximoMensagemBytes = 2048
                },
                relogio,
                new ResolvedorIdentidadePipeWindows(),
                new DespachanteAcoesSessaoSimulado(relogio));

            await clienteValido.ConectarAsync(cts.Token);
            Assert.True(clienteValido.EstaConectado);
        }
        finally
        {
            await cts.CancelAsync();
            await tarefaServidor;
        }
    }

    [Fact]
    public async Task IdentidadeSintetica_ClienteNaoAutorizadoRejeitadoMesmoComSidForjadoNoPayload()
    {
        var sidAutorizado = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        const string sidInvasorSintetico = "S-1-5-21-999999999-111111111-222222222-1001";
        var nomePipe = CriarNomePipeIsolado();
        var relogio = new RelogioFalso(BaseUtc);
        using var loggerFactory = LoggerFactory.Create(_ => { });

        var resolvedorSintetico = new ResolvedorIdentidadePipeSintetico(
            aoResolverCliente: _ => new IdentidadePeerPipe(
                SidUsuario: sidInvasorSintetico,
                EhAcessoRemoto: false,
                ProcessoId: 4321,
                OrigemVerificacao: "IdentidadeSinteticaTeste"),
            aoResolverServidor: _ => new IdentidadePeerPipe(
                SidUsuario: sidAutorizado,
                EhAcessoRemoto: false,
                ProcessoId: 1234,
                OrigemVerificacao: "IdentidadeSinteticaTeste"));

        var servidor = new ServidorIpcNamedPipe(
            new OpcoesIpcServidor
            {
                NomePipe = nomePipe,
                SidProprietarioAutorizado = sidAutorizado
            },
            relogio,
            resolvedorSintetico,
            loggerFactory.CreateLogger<ServidorIpcNamedPipe>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var tarefaServidor = servidor.ExecutarAsync(cts.Token);

        try
        {
            await servidor.AguardarServidorProntoAsync(cts.Token);

            await using var pipeCliente = new NamedPipeClientStream(".", nomePipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipeCliente.ConnectAsync(2000, cts.Token);

            // Payload forjado tentando reivindicar o SID autorizado dentro do JSON
            var payloadForjado = JsonSerializer.SerializeToElement(new
            {
                versaoMinimaSuportada = 1,
                versaoMaximaSuportada = 1,
                origemCliente = "Impostor",
                sessaoClienteId = Guid.NewGuid(),
                sidProprietario = sidAutorizado,
                sidUsuario = sidAutorizado
            }, EnquadramentoIpc.OpcoesJson);

            var envelopeForjado = new EnvelopeIpc(
                VersaoProtocolo: ProtocoloIpc.VersaoAtual,
                Tipo: TipoMensagemIpc.Handshake,
                CorrelacaoId: Guid.NewGuid(),
                EnviadoEmUtc: BaseUtc,
                Payload: payloadForjado);

            try
            {
                await EnquadramentoIpc.EscreverEnvelopeAsync(
                    pipeCliente,
                    envelopeForjado,
                    ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
                    TimeSpan.FromSeconds(1),
                    cts.Token);

                var resposta = await EnquadramentoIpc.LerEnvelopeAsync(
                    pipeCliente,
                    ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
                    TimeSpan.FromSeconds(1),
                    cts.Token);

                Assert.Null(resposta);
            }
            catch (IOException)
            {
                // Servidor fechou o pipe imediatamente após validar o SID real do SO.
            }

            Assert.False(servidor.SessaoInterativaConectada);
            Assert.True(servidor.TotalConexoesRejeitadas >= 1);
        }
        finally
        {
            await cts.CancelAsync();
            await tarefaServidor;
        }
    }

    [Fact]
    public async Task IdentidadeSintetica_AcessoRemotoRejeitadoMesmoComSidDoProprietario()
    {
        var sidAutorizado = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var nomePipe = CriarNomePipeIsolado();
        var relogio = new RelogioFalso(BaseUtc);
        using var loggerFactory = LoggerFactory.Create(_ => { });

        var resolvedorRemoto = new ResolvedorIdentidadePipeSintetico(
            aoResolverCliente: _ => new IdentidadePeerPipe(
                SidUsuario: sidAutorizado,
                EhAcessoRemoto: true,
                ProcessoId: null,
                OrigemVerificacao: "IdentidadeSinteticaRemota"),
            aoResolverServidor: _ => new IdentidadePeerPipe(
                SidUsuario: sidAutorizado,
                EhAcessoRemoto: false,
                ProcessoId: 1234,
                OrigemVerificacao: "IdentidadeSinteticaTeste"));

        var servidor = new ServidorIpcNamedPipe(
            new OpcoesIpcServidor
            {
                NomePipe = nomePipe,
                SidProprietarioAutorizado = sidAutorizado
            },
            relogio,
            resolvedorRemoto,
            loggerFactory.CreateLogger<ServidorIpcNamedPipe>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var tarefaServidor = servidor.ExecutarAsync(cts.Token);

        try
        {
            await servidor.AguardarServidorProntoAsync(cts.Token);

            await using var cliente = new ClienteIpcNamedPipe(
                new OpcoesIpcCliente
                {
                    NomePipe = nomePipe,
                    SidServidorEsperado = sidAutorizado
                },
                relogio,
                resolvedorRemoto,
                new DespachanteAcoesSessaoSimulado(relogio));

            await Assert.ThrowsAnyAsync<Exception>(() => cliente.ConectarAsync(cts.Token));
            Assert.False(servidor.SessaoInterativaConectada);
            Assert.True(servidor.TotalConexoesRejeitadas >= 1);
        }
        finally
        {
            await cts.CancelAsync();
            await tarefaServidor;
        }
    }

    [Fact]
    public async Task IdentidadeSintetica_ServidorImpostorRejeitadoPeloClienteAntesDoHandshake()
    {
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        const string sidImpostorSintetico = "S-1-5-21-888888888-333333333-444444444-1002";
        var nomePipe = CriarNomePipeIsolado();
        var relogio = new RelogioFalso(BaseUtc);
        using var loggerFactory = LoggerFactory.Create(_ => { });

        // Servidor real com pipe isolado para testar a rejeição pelo cliente antes de enviar handshake
        var servidor = new ServidorIpcNamedPipe(
            new OpcoesIpcServidor
            {
                NomePipe = nomePipe,
                SidProprietarioAutorizado = sidAtual
            },
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            loggerFactory.CreateLogger<ServidorIpcNamedPipe>());

        var resolvedorImpostor = new ResolvedorIdentidadePipeSintetico(
            aoResolverCliente: _ => new IdentidadePeerPipe(sidAtual, false, 1, "Teste"),
            aoResolverServidor: _ => new IdentidadePeerPipe(
                SidUsuario: sidImpostorSintetico,
                EhAcessoRemoto: false,
                ProcessoId: 7777,
                OrigemVerificacao: "IdentidadeSinteticaServidorImpostor"));

        var viewModel = new PainelBandejaViewModel(relogio);
        var despachante = new DespachanteAcoesSessaoSimulado(relogio);

        await using var gerenciador = new GerenciadorConexaoIpcBandeja(
            new OpcoesIpcCliente
            {
                NomePipe = nomePipe,
                SidServidorEsperado = sidAtual
            },
            relogio,
            resolvedorImpostor,
            despachante,
            viewModel);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var tarefaServidor = servidor.ExecutarAsync(cts.Token);

        try
        {
            await servidor.AguardarServidorProntoAsync(cts.Token);
            await gerenciador.ExecutarLoopAsync(cts.Token);

            Assert.Equal(EstadoConexaoIpcBandeja.RejeitadoSeguranca, gerenciador.EstadoAtual);
            Assert.Equal(EstadoConexaoIpcBandeja.RejeitadoSeguranca, viewModel.EstadoConexaoIpc);
            Assert.False(servidor.SessaoInterativaConectada);
        }
        finally
        {
            await cts.CancelAsync();
            await tarefaServidor;
        }
    }

    [Fact]
    public async Task ReconexaoAutomatica_AposReinicioSimuladoDoServidor_BandejaReconectaERecebeNovoComando()
    {
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var nomePipe = CriarNomePipeIsolado();
        var relogio = new RelogioFalso(BaseUtc);
        using var loggerFactory = LoggerFactory.Create(_ => { });

        var opcoesServidor = new OpcoesIpcServidor
        {
            NomePipe = nomePipe,
            SidProprietarioAutorizado = sidAtual,
            PoliticaTimeout = new PoliticaTimeoutIpc(
                TimeoutConexao: TimeSpan.FromMilliseconds(500),
                TimeoutHandshake: TimeSpan.FromSeconds(2),
                TimeoutLeituraEscrita: TimeSpan.FromSeconds(2),
                IntervaloPing: TimeSpan.FromSeconds(10))
        };

        var opcoesCliente = new OpcoesIpcCliente
        {
            NomePipe = nomePipe,
            SidServidorEsperado = sidAtual,
            PoliticaTimeout = new PoliticaTimeoutIpc(
                TimeoutConexao: TimeSpan.FromMilliseconds(300),
                TimeoutHandshake: TimeSpan.FromSeconds(2),
                TimeoutLeituraEscrita: TimeSpan.FromSeconds(2),
                IntervaloPing: TimeSpan.FromSeconds(10)),
            PoliticaReconexao = new PoliticaReconexaoIpc(
                AtrasoInicial: TimeSpan.FromMilliseconds(50),
                AtrasoMaximo: TimeSpan.FromMilliseconds(150),
                FatorBackoff: 1.5)
        };

        var viewModel = new PainelBandejaViewModel(relogio);
        var despachante = new DespachanteAcoesSessaoSimulado(relogio);
        await using var gerenciador = new GerenciadorConexaoIpcBandeja(
            opcoesCliente,
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            despachante,
            viewModel);

        var conectadoPrimeiraVez = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entrouEmReconexao = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconectadoSegundaVez = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var jaDesconectouUmaVez = false;

        gerenciador.EstadoAlterado += estado =>
        {
            if (estado == EstadoConexaoIpcBandeja.Conectado)
            {
                if (!jaDesconectouUmaVez)
                {
                    conectadoPrimeiraVez.TrySetResult(true);
                }
                else
                {
                    reconectadoSegundaVez.TrySetResult(true);
                }
            }
            else if (estado == EstadoConexaoIpcBandeja.Reconectando && conectadoPrimeiraVez.Task.IsCompleted)
            {
                jaDesconectouUmaVez = true;
                entrouEmReconexao.TrySetResult(true);
            }
        };

        using var ctsGeral = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var ctsServidor1 = CancellationTokenSource.CreateLinkedTokenSource(ctsGeral.Token);

        var servidor1 = new ServidorIpcNamedPipe(
            opcoesServidor,
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            loggerFactory.CreateLogger<ServidorIpcNamedPipe>());

        var tarefaServidor1 = servidor1.ExecutarAsync(ctsServidor1.Token);
        await servidor1.AguardarServidorProntoAsync(ctsGeral.Token);

        var tarefaGerenciador = gerenciador.ExecutarLoopAsync(ctsGeral.Token);

        try
        {
            await conectadoPrimeiraVez.Task.WaitAsync(ctsGeral.Token);
            Assert.Equal(EstadoConexaoIpcBandeja.Conectado, viewModel.EstadoConexaoIpc);

            // Simula reinício do serviço: encerra servidor 1
            await ctsServidor1.CancelAsync();
            await tarefaServidor1;

            await entrouEmReconexao.Task.WaitAsync(ctsGeral.Token);
            Assert.True(gerenciador.TentativasReconexao >= 1);

            // Sobe servidor 2 no mesmo pipe isolado
            using var ctsServidor2 = CancellationTokenSource.CreateLinkedTokenSource(ctsGeral.Token);
            var servidor2 = new ServidorIpcNamedPipe(
                opcoesServidor,
                relogio,
                new ResolvedorIdentidadePipeWindows(),
                loggerFactory.CreateLogger<ServidorIpcNamedPipe>());

            var tarefaServidor2 = servidor2.ExecutarAsync(ctsServidor2.Token);
            try
            {
                await servidor2.AguardarServidorProntoAsync(ctsGeral.Token);
                await reconectadoSegundaVez.Task.WaitAsync(ctsGeral.Token);
                await servidor2.AguardarSessaoConectadaAsync(ctsGeral.Token);

                var evento = await servidor2.EnviarComandoSessaoAsync(
                    new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ReacenderTela, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
                    ctsGeral.Token);

                Assert.Equal(StatusExecucaoSessao.SimuladoComSucesso, evento.Status);
                Assert.True(evento.ModoSimulado);
            }
            finally
            {
                await ctsServidor2.CancelAsync();
                await tarefaServidor2;
            }
        }
        finally
        {
            await ctsGeral.CancelAsync();
            await tarefaGerenciador;
        }
    }

    [Fact]
    public async Task PipeReal_KernelAclNegaRedeEExpoeProprietarioReal()
    {
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual();
        var nomePipe = CriarNomePipeIsolado();
        var relogio = new RelogioFalso(BaseUtc);
        using var loggerFactory = LoggerFactory.Create(_ => { });

        var servidor = new ServidorIpcNamedPipe(
            new OpcoesIpcServidor
            {
                NomePipe = nomePipe,
                SidProprietarioAutorizado = sidAtual.Value
            },
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            loggerFactory.CreateLogger<ServidorIpcNamedPipe>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var tarefaServidor = servidor.ExecutarAsync(cts.Token);

        try
        {
            await servidor.AguardarServidorProntoAsync(cts.Token);

            await using var pipeClient = new NamedPipeClientStream(
                ".",
                nomePipe,
                FabricaAclPipeWindows.DireitosMinimosCliente,
                PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification,
                HandleInheritability.None);

            await pipeClient.ConnectAsync(2000, cts.Token);

            var segurancaKernel = pipeClient.GetAccessControl();
            var proprietario = segurancaKernel.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            Assert.Equal(sidAtual, proprietario);

            var regras = segurancaKernel.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
                .Cast<PipeAccessRule>()
                .ToArray();

            var networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
            var everyoneSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
            var authUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);

            Assert.Contains(regras, r => r.IdentityReference.Equals(networkSid) && r.AccessControlType == AccessControlType.Deny);
            Assert.DoesNotContain(regras, r => r.IdentityReference.Equals(everyoneSid));
            Assert.DoesNotContain(regras, r => r.IdentityReference.Equals(authUsersSid));
        }
        finally
        {
            await cts.CancelAsync();
            await tarefaServidor;
        }
    }

    [Fact]
    public async Task VersaoIncompativel_ClienteRecebeErroDeVersaoSemReconectarIndefinidamente()
    {
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var nomePipe = CriarNomePipeIsolado();
        var relogio = new RelogioFalso(BaseUtc);
        var acl = FabricaAclPipeWindows.CriarAclServidor(FabricaAclPipeWindows.ObterSidUsuarioAtual());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Servidor simulado respondendo com versão incompatível no handshake
        var tarefaServidorSimulado = Task.Run(async () =>
        {
            await using var pipeServer = NamedPipeServerStreamAcl.Create(
                nomePipe,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                0,
                0,
                acl,
                HandleInheritability.None,
                0);

            await pipeServer.WaitForConnectionAsync(cts.Token);
            var req = await EnquadramentoIpc.LerEnvelopeAsync(
                pipeServer,
                ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
                TimeSpan.FromSeconds(2),
                cts.Token);

            Assert.NotNull(req);

            var recusa = EnquadramentoIpc.CriarEnvelope(
                TipoMensagemIpc.RespostaHandshake,
                new RespostaHandshakeIpc(false, 0, "versao_incompativel", "Versão incompatível."),
                BaseUtc,
                correlacaoId: req!.CorrelacaoId);

            await EnquadramentoIpc.EscreverEnvelopeAsync(
                pipeServer,
                recusa,
                ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
                TimeSpan.FromSeconds(2),
                cts.Token);
        }, cts.Token);

        var viewModel = new PainelBandejaViewModel(relogio);
        await using var gerenciador = new GerenciadorConexaoIpcBandeja(
            new OpcoesIpcCliente
            {
                NomePipe = nomePipe,
                SidServidorEsperado = sidAtual
            },
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            new DespachanteAcoesSessaoSimulado(relogio),
            viewModel);

        await gerenciador.ExecutarLoopAsync(cts.Token);
        await tarefaServidorSimulado;

        Assert.Equal(EstadoConexaoIpcBandeja.VersaoIncompativel, gerenciador.EstadoAtual);
        Assert.Equal(EstadoConexaoIpcBandeja.VersaoIncompativel, viewModel.EstadoConexaoIpc);
    }

    [Fact]
    public async Task ClienteAnonimoReal_ServidorRejeitaPorFalhaNaIdentidadeDoSO()
    {
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var nomePipe = CriarNomePipeIsolado();
        var relogio = new RelogioFalso(BaseUtc);
        using var loggerFactory = LoggerFactory.Create(_ => { });

        var servidor = new ServidorIpcNamedPipe(
            new OpcoesIpcServidor
            {
                NomePipe = nomePipe,
                SidProprietarioAutorizado = sidAtual
            },
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            loggerFactory.CreateLogger<ServidorIpcNamedPipe>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var tarefaServidor = servidor.ExecutarAsync(cts.Token);

        try
        {
            await servidor.AguardarServidorProntoAsync(cts.Token);

            await using var pipeAnonimo = new NamedPipeClientStream(
                ".",
                nomePipe,
                PipeDirection.InOut,
                PipeOptions.Asynchronous,
                TokenImpersonationLevel.Anonymous,
                HandleInheritability.None);

            await pipeAnonimo.ConnectAsync(2000, cts.Token);

            var handshake = EnquadramentoIpc.CriarEnvelope(
                TipoMensagemIpc.Handshake,
                new HandshakeIpc(1, 1, "Anonimo", Guid.NewGuid()),
                BaseUtc);

            await EnquadramentoIpc.EscreverEnvelopeAsync(
                pipeAnonimo,
                handshake,
                ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
                TimeSpan.FromSeconds(2),
                cts.Token);

            var resposta = await EnquadramentoIpc.LerEnvelopeAsync(
                pipeAnonimo,
                ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
                TimeSpan.FromSeconds(2),
                cts.Token);

            Assert.Null(resposta);
            Assert.False(servidor.SessaoInterativaConectada);
            Assert.True(servidor.TotalConexoesRejeitadas >= 1);
        }
        finally
        {
            await cts.CancelAsync();
            await tarefaServidor;
        }
    }

    [Fact]
    public async Task CancelamentoEmVoo_EncerraServidorEClienteSemTravamento()
    {
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var nomePipe = CriarNomePipeIsolado();
        var relogio = new RelogioFalso(BaseUtc);
        using var loggerFactory = LoggerFactory.Create(_ => { });

        var servidor = new ServidorIpcNamedPipe(
            new OpcoesIpcServidor
            {
                NomePipe = nomePipe,
                SidProprietarioAutorizado = sidAtual
            },
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            loggerFactory.CreateLogger<ServidorIpcNamedPipe>());

        var viewModel = new PainelBandejaViewModel(relogio);
        await using var gerenciador = new GerenciadorConexaoIpcBandeja(
            new OpcoesIpcCliente
            {
                NomePipe = nomePipe,
                SidServidorEsperado = sidAtual
            },
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            new DespachanteAcoesSessaoSimulado(relogio),
            viewModel);

        var conectado = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        gerenciador.EstadoAlterado += estado =>
        {
            if (estado == EstadoConexaoIpcBandeja.Conectado)
            {
                conectado.TrySetResult(true);
            }
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var tarefaServidor = servidor.ExecutarAsync(cts.Token);
        await servidor.AguardarServidorProntoAsync(cts.Token);

        var tarefaGerenciador = gerenciador.ExecutarLoopAsync(cts.Token);
        await conectado.Task.WaitAsync(cts.Token);

        await cts.CancelAsync();

        await Task.WhenAll(tarefaServidor, tarefaGerenciador).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(servidor.SessaoInterativaConectada);
        Assert.Equal(EstadoOperacionalServico.Encerrando, servidor.EstadoOperacional);
    }

    [Fact]
    public async Task Servidor_QuadroInvalidoEPayloadInvalidoPosHandshake_LimpaPipeEAtendeNovaConexaoSemVazamento()
    {
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var nomePipe = CriarNomePipeIsolado();
        var relogio = new RelogioFalso(BaseUtc);
        using var loggerFactory = LoggerFactory.Create(_ => { });

        var servidor = new ServidorIpcNamedPipe(
            new OpcoesIpcServidor
            {
                NomePipe = nomePipe,
                SidProprietarioAutorizado = sidAtual,
                NumeroMaximoInstanciasPipe = 1,
                TamanhoMaximoMensagemBytes = 2048,
                PoliticaTimeout = new PoliticaTimeoutIpc(
                    TimeoutConexao: TimeSpan.FromSeconds(2),
                    TimeoutHandshake: TimeSpan.FromSeconds(2),
                    TimeoutLeituraEscrita: TimeSpan.FromSeconds(2),
                    IntervaloPing: TimeSpan.FromSeconds(10))
            },
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            loggerFactory.CreateLogger<ServidorIpcNamedPipe>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var tarefaServidor = servidor.ExecutarAsync(cts.Token);

        try
        {
            await servidor.AguardarServidorProntoAsync(cts.Token);

            // 1) Handshake com payload malformado (deve rejeitar como InvalidDataException e liberar slot único).
            await using (var pipeHandshakeMalformado = new NamedPipeClientStream(".", nomePipe, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await pipeHandshakeMalformado.ConnectAsync(2000, cts.Token);
                var payloadInvalido = JsonSerializer.SerializeToElement("nao-eh-objeto-handshake", EnquadramentoIpc.OpcoesJson);
                var envelope = new EnvelopeIpc(ProtocoloIpc.VersaoAtual, TipoMensagemIpc.Handshake, Guid.NewGuid(), BaseUtc, payloadInvalido);
                await EnquadramentoIpc.EscreverEnvelopeAsync(pipeHandshakeMalformado, envelope, 2048, TimeSpan.FromSeconds(2), cts.Token);

                var resposta = await LerAteEofOuIoAsync(pipeHandshakeMalformado, 2048, cts.Token);
                Assert.Null(resposta);
            }

            // 2) Após handshake válido, cliente envia quadro inválido (JSON corrompido).
            await using (var pipeQuadroInvalido = new NamedPipeClientStream(".", nomePipe, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await pipeQuadroInvalido.ConnectAsync(2000, cts.Token);
                await RealizarHandshakeValidoAsync(pipeQuadroInvalido, 2048, cts.Token);
                await servidor.AguardarSessaoConectadaAsync(cts.Token);

                var bytesCorrompidos = Encoding.UTF8.GetBytes("{json-corrompido");
                await pipeQuadroInvalido.WriteAsync(BitConverter.GetBytes(bytesCorrompidos.Length), cts.Token);
                await pipeQuadroInvalido.WriteAsync(bytesCorrompidos, cts.Token);
                await pipeQuadroInvalido.FlushAsync(cts.Token);

                var resposta = await LerAteEofOuIoAsync(pipeQuadroInvalido, 2048, cts.Token);
                Assert.Null(resposta);
            }

            // 3) Após handshake válido, cliente envia envelope válido com payload malformado (Ping com string).
            await using (var pipePayloadMalformado = new NamedPipeClientStream(".", nomePipe, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await pipePayloadMalformado.ConnectAsync(2000, cts.Token);
                await RealizarHandshakeValidoAsync(pipePayloadMalformado, 2048, cts.Token);
                await servidor.AguardarSessaoConectadaAsync(cts.Token);

                var payloadInvalido = JsonSerializer.SerializeToElement(new { sequencia = "invalido" }, EnquadramentoIpc.OpcoesJson);
                var pingInvalido = new EnvelopeIpc(ProtocoloIpc.VersaoAtual, TipoMensagemIpc.Ping, Guid.NewGuid(), BaseUtc, payloadInvalido);
                await EnquadramentoIpc.EscreverEnvelopeAsync(pipePayloadMalformado, pingInvalido, 2048, TimeSpan.FromSeconds(2), cts.Token);

                var resposta = await LerAteEofOuIoAsync(pipePayloadMalformado, 2048, cts.Token);
                Assert.Null(resposta);
            }

            // 4) Nova conexão legítima no único slot disponível funciona normalmente e sem vazamento.
            var despachante = new DespachanteAcoesSessaoSimulado(relogio);
            await using var clienteValido = new ClienteIpcNamedPipe(
                new OpcoesIpcCliente
                {
                    NomePipe = nomePipe,
                    SidServidorEsperado = sidAtual,
                    TamanhoMaximoMensagemBytes = 2048
                },
                relogio,
                new ResolvedorIdentidadePipeWindows(),
                despachante);

            await clienteValido.ConectarAsync(cts.Token);
            await servidor.AguardarSessaoConectadaAsync(cts.Token);

            var pong = await clienteValido.EnviarPingAsync(cts.Token);
            Assert.Equal(1, pong.Sequencia);

            var evento = await servidor.EnviarComandoSessaoAsync(
                new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ApagarTela, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
                cts.Token);
            Assert.Equal(StatusExecucaoSessao.SimuladoComSucesso, evento.Status);
            Assert.True(despachante.TelaApagadaSimulada);
        }
        finally
        {
            await cts.CancelAsync();
            await tarefaServidor;
        }
    }

    [Fact]
    public async Task ClienteEBandeja_QuadroInvalidoEPayloadInvalidoPosHandshake_DescartaPipeEReconectaSemVazamento()
    {
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual();
        var nomePipe = CriarNomePipeIsolado();
        var relogio = new RelogioFalso(BaseUtc);
        var acl = FabricaAclPipeWindows.CriarAclServidor(sidAtual);
        using var loggerFactory = LoggerFactory.Create(_ => { });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var servidor1Pronto = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var servidor2Pronto = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var tarefaServidoresSinteticos = Task.Run(async () =>
        {
            // Sessão sintética 1: aceita handshake e EstadoServico, depois envia quadro inválido pós-handshake.
            await using (var pipe1 = NamedPipeServerStreamAcl.Create(
                nomePipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, acl, HandleInheritability.None, 0))
            {
                servidor1Pronto.TrySetResult(true);
                await pipe1.WaitForConnectionAsync(cts.Token);
                await AceitarHandshakeEEstadoInicialAsync(pipe1, cts.Token);

                var lixo = Encoding.UTF8.GetBytes("{quadro-invalido-pos-handshake");
                await pipe1.WriteAsync(BitConverter.GetBytes(lixo.Length), cts.Token);
                await pipe1.WriteAsync(lixo, cts.Token);
                await pipe1.FlushAsync(cts.Token);
            }

            // Sessão sintética 2: aceita handshake e EstadoServico, depois envia ComandoSessao com payload malformado.
            await using (var pipe2 = NamedPipeServerStreamAcl.Create(
                nomePipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, acl, HandleInheritability.None, 0))
            {
                servidor2Pronto.TrySetResult(true);
                await pipe2.WaitForConnectionAsync(cts.Token);
                await AceitarHandshakeEEstadoInicialAsync(pipe2, cts.Token);

                var payloadMalformado = JsonSerializer.SerializeToElement("payload-comando-malformado", EnquadramentoIpc.OpcoesJson);
                var comandoMalformado = new EnvelopeIpc(ProtocoloIpc.VersaoAtual, TipoMensagemIpc.ComandoSessao, Guid.NewGuid(), BaseUtc, payloadMalformado);
                await EnquadramentoIpc.EscreverEnvelopeAsync(
                    pipe2,
                    comandoMalformado,
                    ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
                    TimeSpan.FromSeconds(2),
                    cts.Token);
            }
        }, cts.Token);

        var viewModel = new PainelBandejaViewModel(relogio);
        var despachante = new DespachanteAcoesSessaoSimulado(relogio);
        await using var gerenciador = new GerenciadorConexaoIpcBandeja(
            new OpcoesIpcCliente
            {
                NomePipe = nomePipe,
                SidServidorEsperado = sidAtual.Value,
                PoliticaTimeout = new PoliticaTimeoutIpc(
                    TimeoutConexao: TimeSpan.FromMilliseconds(300),
                    TimeoutHandshake: TimeSpan.FromSeconds(2),
                    TimeoutLeituraEscrita: TimeSpan.FromSeconds(2),
                    IntervaloPing: TimeSpan.FromSeconds(10)),
                PoliticaReconexao = new PoliticaReconexaoIpc(
                    AtrasoInicial: TimeSpan.FromMilliseconds(40),
                    AtrasoMaximo: TimeSpan.FromMilliseconds(100),
                    FatorBackoff: 1.5)
            },
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            despachante,
            viewModel);

        var conectadoReal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sinteticosConcluidos = false;
        gerenciador.EstadoAlterado += estado =>
        {
            if (Volatile.Read(ref sinteticosConcluidos) && estado == EstadoConexaoIpcBandeja.Conectado)
            {
                conectadoReal.TrySetResult(true);
            }
        };

        await servidor1Pronto.Task.WaitAsync(cts.Token);
        var tarefaGerenciador = gerenciador.ExecutarLoopAsync(cts.Token);

        try
        {
            await tarefaServidoresSinteticos.WaitAsync(cts.Token);
            Volatile.Write(ref sinteticosConcluidos, true);

            // Sobe servidor real em pipe de instância única após as 2 desconexões por dados inválidos.
            var servidorReal = new ServidorIpcNamedPipe(
                new OpcoesIpcServidor
                {
                    NomePipe = nomePipe,
                    SidProprietarioAutorizado = sidAtual.Value,
                    NumeroMaximoInstanciasPipe = 1
                },
                relogio,
                new ResolvedorIdentidadePipeWindows(),
                loggerFactory.CreateLogger<ServidorIpcNamedPipe>());

            using var ctsServidorReal = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            var tarefaServidorReal = servidorReal.ExecutarAsync(ctsServidorReal.Token);

            try
            {
                await servidorReal.AguardarServidorProntoAsync(cts.Token);
                await conectadoReal.Task.WaitAsync(cts.Token);
                await servidorReal.AguardarSessaoConectadaAsync(cts.Token);

                Assert.True(gerenciador.TentativasReconexao >= 2);
                var evento = await servidorReal.EnviarComandoSessaoAsync(
                    new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ReacenderTela, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
                    cts.Token);

                Assert.Equal(StatusExecucaoSessao.SimuladoComSucesso, evento.Status);
                Assert.True(evento.ModoSimulado);
            }
            finally
            {
                await ctsServidorReal.CancelAsync();
                await tarefaServidorReal;
            }
        }
        finally
        {
            await cts.CancelAsync();
            await tarefaGerenciador;
        }
    }

    [Fact]
    public async Task ClienteEBandeja_FalhaInesperadaNoDespachante_DescartaPipeENaoEngoleExcecao()
    {
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var nomePipe = CriarNomePipeIsolado();
        var relogio = new RelogioFalso(BaseUtc);
        using var loggerFactory = LoggerFactory.Create(_ => { });

        var servidor = new ServidorIpcNamedPipe(
            new OpcoesIpcServidor
            {
                NomePipe = nomePipe,
                SidProprietarioAutorizado = sidAtual,
                NumeroMaximoInstanciasPipe = 1
            },
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            loggerFactory.CreateLogger<ServidorIpcNamedPipe>());

        var viewModel = new PainelBandejaViewModel(relogio);
        var despachanteComBug = new DespachanteFalhaInesperada();
        await using var gerenciador = new GerenciadorConexaoIpcBandeja(
            new OpcoesIpcCliente
            {
                NomePipe = nomePipe,
                SidServidorEsperado = sidAtual
            },
            relogio,
            new ResolvedorIdentidadePipeWindows(),
            despachanteComBug,
            viewModel);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var tarefaServidor = servidor.ExecutarAsync(cts.Token);
        await servidor.AguardarServidorProntoAsync(cts.Token);

        var tarefaGerenciador = gerenciador.ExecutarLoopAsync(cts.Token);

        try
        {
            await servidor.AguardarSessaoConectadaAsync(cts.Token);

            var resposta = await servidor.EnviarComandoSessaoAsync(
                new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ConsultarEstadoSessao, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
                cts.Token);
            Assert.Equal(StatusExecucaoSessao.SessaoIndisponivel, resposta.Status);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => tarefaGerenciador.WaitAsync(cts.Token));
            Assert.Contains("Falha inesperada", ex.Message, StringComparison.Ordinal);

            // Garante que o pipe do cliente foi descartado mesmo com falha inesperada (permite nova conexão no slot único).
            await using var clienteNovo = new ClienteIpcNamedPipe(
                new OpcoesIpcCliente
                {
                    NomePipe = nomePipe,
                    SidServidorEsperado = sidAtual
                },
                relogio,
                new ResolvedorIdentidadePipeWindows(),
                new DespachanteAcoesSessaoSimulado(relogio));

            await clienteNovo.ConectarAsync(cts.Token);
            Assert.True(clienteNovo.EstaConectado);
        }
        finally
        {
            await cts.CancelAsync();
            await tarefaServidor;
        }
    }

    private static async Task RealizarHandshakeValidoAsync(NamedPipeClientStream pipe, int tamanhoMaximoBytes, CancellationToken ct)
    {
        var handshake = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.Handshake,
            new HandshakeIpc(1, 1, "TesteSintetico", Guid.NewGuid()),
            BaseUtc);
        await EnquadramentoIpc.EscreverEnvelopeAsync(pipe, handshake, tamanhoMaximoBytes, TimeSpan.FromSeconds(2), ct);

        var resposta = await EnquadramentoIpc.LerEnvelopeAsync(pipe, tamanhoMaximoBytes, TimeSpan.FromSeconds(2), ct);
        Assert.NotNull(resposta);
        Assert.Equal(TipoMensagemIpc.RespostaHandshake, resposta!.Tipo);
    }

    private static async Task AceitarHandshakeEEstadoInicialAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        var reqHandshake = await EnquadramentoIpc.LerEnvelopeAsync(
            pipe, ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes, TimeSpan.FromSeconds(2), ct);
        Assert.NotNull(reqHandshake);

        var ack = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.RespostaHandshake,
            new RespostaHandshakeIpc(true, ProtocoloIpc.VersaoAtual, "ok", "Sessão sintética."),
            BaseUtc,
            correlacaoId: reqHandshake!.CorrelacaoId);
        await EnquadramentoIpc.EscreverEnvelopeAsync(
            pipe, ack, ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes, TimeSpan.FromSeconds(2), ct);

        var reqEstado = await EnquadramentoIpc.LerEnvelopeAsync(
            pipe, ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes, TimeSpan.FromSeconds(2), ct);
        Assert.NotNull(reqEstado);
        Assert.Equal(TipoMensagemIpc.SolicitarEstadoServico, reqEstado!.Tipo);

        var estado = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.EstadoServico,
            new EstadoServicoIpc(
                EstadoOperacionalServico.Ativo,
                BaseUtc,
                BaseUtc,
                true,
                true,
                ProtocoloIpc.VersaoAtual,
                "Servidor sintético."),
            BaseUtc,
            correlacaoId: reqEstado.CorrelacaoId);
        await EnquadramentoIpc.EscreverEnvelopeAsync(
            pipe, estado, ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes, TimeSpan.FromSeconds(2), ct);
    }

    private static async Task<EnvelopeIpc?> LerAteEofOuIoAsync(Stream stream, int tamanhoMaximoBytes, CancellationToken ct)
    {
        try
        {
            return await EnquadramentoIpc.LerEnvelopeAsync(stream, tamanhoMaximoBytes, TimeSpan.FromSeconds(2), ct);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private sealed class DespachanteFalhaInesperada : IDespachanteAcoesSessao
    {
        public Task<EventoSessaoIpc> DespacharAsync(ComandoSessaoIpc comando, CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("Falha inesperada no despachante.");
        }
    }

    private sealed class ResolvedorIdentidadePipeSintetico : IResolvedorIdentidadePipe
    {
        private readonly Func<NamedPipeServerStream, IdentidadePeerPipe> _aoResolverCliente;
        private readonly Func<NamedPipeClientStream, IdentidadePeerPipe> _aoResolverServidor;

        public ResolvedorIdentidadePipeSintetico(
            Func<NamedPipeServerStream, IdentidadePeerPipe> aoResolverCliente,
            Func<NamedPipeClientStream, IdentidadePeerPipe> aoResolverServidor)
        {
            _aoResolverCliente = aoResolverCliente;
            _aoResolverServidor = aoResolverServidor;
        }

        public IdentidadePeerPipe ObterIdentidadeCliente(NamedPipeServerStream servidor) => _aoResolverCliente(servidor);
        public IdentidadePeerPipe ObterIdentidadeServidor(NamedPipeClientStream cliente) => _aoResolverServidor(cliente);
    }

    private sealed class ProvedorLogEmMemoria : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _mensagens = new();

        public ILogger CreateLogger(string categoryName) => new LoggerEmMemoria(_mensagens);
        public IReadOnlyList<string> ObterMensagens() => [.. _mensagens];
        public void Dispose() { }

        private sealed class LoggerEmMemoria(ConcurrentQueue<string> mensagens) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                mensagens.Enqueue(formatter(state, exception));
            }
        }
    }
}
