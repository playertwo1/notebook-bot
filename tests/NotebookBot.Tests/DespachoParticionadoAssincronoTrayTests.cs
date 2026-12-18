using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Ipc;
using NotebookBot.Tray;
using Xunit;

namespace NotebookBot.Tests;

public sealed class DespachoParticionadoAssincronoTrayTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 17, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ConsultaCotasLenta_NaoBloqueiaPingPainelInvalidadoNemConsultasRapidas()
    {
        var (streamServidor, streamCliente, limpar) = await CriarParDePipesAsync();
        using var _ = limpar;

        var relogio = new RelogioFalso(BaseUtc);
        var cotasIniciadas = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var liberarCotas = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new ExecutorAssincronoControlavel(
            onConsultarCotasAsync: async ct =>
            {
                cotasIniciadas.TrySetResult();
                await liberarCotas.Task.WaitAsync(ct);
                return new ResultadoExecutorSessaoWindows(true, "Cotas lidas.");
            });

        var despachante = new DespachanteAcoesSessaoWindows(relogio, executor);
        await using var canalServidor = new CanalBidirecionalIpc(
            streamServidor,
            ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
            PoliticaTimeoutIpc.Padrao,
            (_, _) => Task.CompletedTask);
        await using var cliente = new ClienteIpcNamedPipe(
            new OpcoesIpcCliente(),
            relogio,
            new ResolvedorIdentidadeDummy(),
            despachante);

        var painelInvalidadoRecebido = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cliente.PainelInvalidado += () => painelInvalidadoRecebido.TrySetResult();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var leituraServidor = canalServidor.IniciarLeituraAsync(cts.Token);
        cliente.ConectarEmStreamParaTestes(streamCliente, cts.Token);

        var envCotas = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.ComandoSessao,
            new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ConsultarCotasOpenUsage, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
            BaseUtc);
        var tarefaCotas = canalServidor.EnviarEReceberAsync(envCotas, TimeSpan.FromSeconds(5), cts.Token);

        await cotasIniciadas.Task.WaitAsync(cts.Token);
        Assert.False(tarefaCotas.IsCompleted);

        var cronometro = Stopwatch.StartNew();

        var envPing = EnquadramentoIpc.CriarEnvelope(TipoMensagemIpc.Ping, new PingIpc(42, BaseUtc), BaseUtc);
        var tarefaPing = canalServidor.EnviarEReceberAsync(envPing, TimeSpan.FromSeconds(2), cts.Token);

        var envPainel = EnquadramentoIpc.CriarEnvelope(TipoMensagemIpc.PainelInvalidado, new { motivo = "teste" }, BaseUtc);
        await canalServidor.EnviarAsync(envPainel, cts.Token);

        var envEstado = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.ComandoSessao,
            new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ConsultarEstadoSessao, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
            BaseUtc);
        var tarefaEstado = canalServidor.EnviarEReceberAsync(envEstado, TimeSpan.FromSeconds(2), cts.Token);

        var envProcessos = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.ComandoSessao,
            new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ListarProcessosAutorizados, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
            BaseUtc);
        var tarefaProcessos = canalServidor.EnviarEReceberAsync(envProcessos, TimeSpan.FromSeconds(2), cts.Token);

        await Task.WhenAll(tarefaPing, painelInvalidadoRecebido.Task, tarefaEstado, tarefaProcessos).WaitAsync(cts.Token);
        cronometro.Stop();

        Assert.True(cronometro.ElapsedMilliseconds < 200, $"Mensagens rápidas demoraram {cronometro.ElapsedMilliseconds} ms (limite < 200 ms).");
        Assert.False(tarefaCotas.IsCompleted);
        Assert.Equal(TipoMensagemIpc.Pong, (await tarefaPing).Tipo);
        Assert.Equal(StatusExecucaoSessao.ExecutadoComSucesso, EnquadramentoIpc.DesserializarPayload<EventoSessaoIpc>(await tarefaEstado).Status);
        Assert.Equal(StatusExecucaoSessao.ExecutadoComSucesso, EnquadramentoIpc.DesserializarPayload<EventoSessaoIpc>(await tarefaProcessos).Status);

        liberarCotas.TrySetResult();
        var respostaCotas = await tarefaCotas;
        Assert.Equal(StatusExecucaoSessao.ExecutadoComSucesso, EnquadramentoIpc.DesserializarPayload<EventoSessaoIpc>(respostaCotas).Status);

        await cts.CancelAsync();
        await IgnorarCancelamento(leituraServidor);
    }

    [Fact]
    public async Task ReinicioAplicativoLento_NaoBloqueiaPingPainelInvalidadoNemConsultasRapidas()
    {
        var (streamServidor, streamCliente, limpar) = await CriarParDePipesAsync();
        using var _ = limpar;

        var relogio = new RelogioFalso(BaseUtc);
        var reinicioIniciado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var liberarReinicio = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new ExecutorAssincronoControlavel(
            onReiniciarAsync: async (_, _, ct) =>
            {
                reinicioIniciado.TrySetResult();
                await liberarReinicio.Task.WaitAsync(ct);
                return new ResultadoExecutorSessaoWindows(true, "Reiniciado.");
            });

        var despachante = new DespachanteAcoesSessaoWindows(relogio, executor);
        await using var canalServidor = new CanalBidirecionalIpc(
            streamServidor,
            ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
            PoliticaTimeoutIpc.Padrao,
            (_, _) => Task.CompletedTask);
        await using var cliente = new ClienteIpcNamedPipe(
            new OpcoesIpcCliente(),
            relogio,
            new ResolvedorIdentidadeDummy(),
            despachante);

        var painelInvalidadoRecebido = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cliente.PainelInvalidado += () => painelInvalidadoRecebido.TrySetResult();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var leituraServidor = canalServidor.IniciarLeituraAsync(cts.Token);
        cliente.ConectarEmStreamParaTestes(streamCliente, cts.Token);

        var envReinicio = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.ComandoSessao,
            new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ReiniciarAplicativoAutorizado, AplicativoSessaoAutorizado.Codex, BaseUtc),
            BaseUtc);
        var tarefaReinicio = canalServidor.EnviarEReceberAsync(envReinicio, TimeSpan.FromSeconds(5), cts.Token);

        await reinicioIniciado.Task.WaitAsync(cts.Token);

        var cronometro = Stopwatch.StartNew();

        var tarefaPing = canalServidor.EnviarEReceberAsync(
            EnquadramentoIpc.CriarEnvelope(TipoMensagemIpc.Ping, new PingIpc(7, BaseUtc), BaseUtc),
            TimeSpan.FromSeconds(2),
            cts.Token);
        await canalServidor.EnviarAsync(
            EnquadramentoIpc.CriarEnvelope(TipoMensagemIpc.PainelInvalidado, new { origem = "reinicio" }, BaseUtc),
            cts.Token);
        var tarefaEstado = canalServidor.EnviarEReceberAsync(
            EnquadramentoIpc.CriarEnvelope(
                TipoMensagemIpc.ComandoSessao,
                new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ConsultarEstadoSessao, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
                BaseUtc),
            TimeSpan.FromSeconds(2),
            cts.Token);
        var tarefaProcessos = canalServidor.EnviarEReceberAsync(
            EnquadramentoIpc.CriarEnvelope(
                TipoMensagemIpc.ComandoSessao,
                new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ListarProcessosAutorizados, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
                BaseUtc),
            TimeSpan.FromSeconds(2),
            cts.Token);

        await Task.WhenAll(tarefaPing, painelInvalidadoRecebido.Task, tarefaEstado, tarefaProcessos).WaitAsync(cts.Token);
        cronometro.Stop();

        Assert.True(cronometro.ElapsedMilliseconds < 200, $"Mensagens rápidas demoraram {cronometro.ElapsedMilliseconds} ms (limite < 200 ms).");
        Assert.False(tarefaReinicio.IsCompleted);

        liberarReinicio.TrySetResult();
        var respostaReinicio = await tarefaReinicio;
        Assert.Equal(StatusExecucaoSessao.ExecutadoComSucesso, EnquadramentoIpc.DesserializarPayload<EventoSessaoIpc>(respostaReinicio).Status);

        await cts.CancelAsync();
        await IgnorarCancelamento(leituraServidor);
    }

    [Fact]
    public async Task MutacoesNoMesmoAplicativo_ExecutamEmOrdemEstritaSemSobreposicao_EDiferentesAplicativosCorremEmParalelo()
    {
        var (streamServidor, streamCliente, limpar) = await CriarParDePipesAsync();
        using var _ = limpar;

        var relogio = new RelogioFalso(BaseUtc);
        var eventos = new ConcurrentQueue<string>();
        var fecharCodexIniciado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var liberarFecharCodex = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abrirLumenIniciado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var emExecucaoCodex = 0;
        var houveSobreposicaoCodex = false;

        var despachante = new DespachanteCallback(async (cmd, ct) =>
        {
            if (cmd.AplicativoAlvo == AplicativoSessaoAutorizado.Codex)
            {
                if (Interlocked.Increment(ref emExecucaoCodex) > 1)
                {
                    houveSobreposicaoCodex = true;
                }

                try
                {
                    if (cmd.Acao == TipoAcaoSessao.FecharAplicativoAutorizado)
                    {
                        eventos.Enqueue("inicio:fechar:codex");
                        fecharCodexIniciado.TrySetResult();
                        await liberarFecharCodex.Task.WaitAsync(ct);
                        eventos.Enqueue("fim:fechar:codex");
                    }
                    else if (cmd.Acao == TipoAcaoSessao.AbrirAplicativoAutorizado)
                    {
                        eventos.Enqueue("inicio:abrir:codex");
                        await Task.Delay(20, ct);
                        eventos.Enqueue("fim:abrir:codex");
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref emExecucaoCodex);
                }
            }
            else if (cmd.AplicativoAlvo == AplicativoSessaoAutorizado.Lumen)
            {
                abrirLumenIniciado.TrySetResult();
            }

            return new EventoSessaoIpc(
                Guid.NewGuid(),
                cmd.ComandoId,
                cmd.Acao,
                cmd.AplicativoAlvo,
                StatusExecucaoSessao.ExecutadoComSucesso,
                false,
                "ok",
                BaseUtc);
        });

        await using var canalServidor = new CanalBidirecionalIpc(
            streamServidor,
            ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
            PoliticaTimeoutIpc.Padrao,
            (_, _) => Task.CompletedTask);
        await using var cliente = new ClienteIpcNamedPipe(
            new OpcoesIpcCliente(),
            relogio,
            new ResolvedorIdentidadeDummy(),
            despachante);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var leituraServidor = canalServidor.IniciarLeituraAsync(cts.Token);
        cliente.ConectarEmStreamParaTestes(streamCliente, cts.Token);

        var envFecharCodex = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.ComandoSessao,
            new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.FecharAplicativoAutorizado, AplicativoSessaoAutorizado.Codex, BaseUtc),
            BaseUtc);
        var envAbrirCodex = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.ComandoSessao,
            new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.AbrirAplicativoAutorizado, AplicativoSessaoAutorizado.Codex, BaseUtc),
            BaseUtc);
        var envAbrirLumen = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.ComandoSessao,
            new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.AbrirAplicativoAutorizado, AplicativoSessaoAutorizado.Lumen, BaseUtc),
            BaseUtc);

        var tFecharCodex = canalServidor.EnviarEReceberAsync(envFecharCodex, TimeSpan.FromSeconds(5), cts.Token);
        await fecharCodexIniciado.Task.WaitAsync(cts.Token);

        var tAbrirCodex = canalServidor.EnviarEReceberAsync(envAbrirCodex, TimeSpan.FromSeconds(5), cts.Token);
        var tAbrirLumen = canalServidor.EnviarEReceberAsync(envAbrirLumen, TimeSpan.FromSeconds(5), cts.Token);

        // Lumen deve executar imediatamente em outra fila enquanto Codex está bloqueado em Fechar.
        await abrirLumenIniciado.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await tAbrirLumen.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(tAbrirCodex.IsCompleted);

        liberarFecharCodex.TrySetResult();
        await Task.WhenAll(tFecharCodex, tAbrirCodex).WaitAsync(cts.Token);

        Assert.False(houveSobreposicaoCodex);
        Assert.Equal(
            ["inicio:fechar:codex", "fim:fechar:codex", "inicio:abrir:codex", "fim:abrir:codex"],
            eventos.ToArray());

        await cts.CancelAsync();
        await IgnorarCancelamento(leituraServidor);
    }

    [Fact]
    public async Task ConsultasSomenteLeitura_RespeitamLimiteConcorrenciaConfigurado()
    {
        var (streamServidor, streamCliente, limpar) = await CriarParDePipesAsync();
        using var _ = limpar;

        var relogio = new RelogioFalso(BaseUtc);
        var ativas = 0;
        var picoAtivas = 0;
        var duasEmParalelo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var liberar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var despachante = new DespachanteCallback(async (cmd, ct) =>
        {
            var atual = Interlocked.Increment(ref ativas);
            int lido;
            do
            {
                lido = Volatile.Read(ref picoAtivas);
            }
            while (atual > lido && Interlocked.CompareExchange(ref picoAtivas, atual, lido) != lido);

            if (atual == 2)
            {
                duasEmParalelo.TrySetResult();
            }

            try
            {
                await liberar.Task.WaitAsync(ct);
            }
            finally
            {
                Interlocked.Decrement(ref ativas);
            }

            return new EventoSessaoIpc(
                Guid.NewGuid(),
                cmd.ComandoId,
                cmd.Acao,
                cmd.AplicativoAlvo,
                StatusExecucaoSessao.ExecutadoComSucesso,
                false,
                "ok",
                BaseUtc);
        });

        await using var canalServidor = new CanalBidirecionalIpc(
            streamServidor,
            ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
            PoliticaTimeoutIpc.Padrao,
            (_, _) => Task.CompletedTask);
        await using var cliente = new ClienteIpcNamedPipe(
            new OpcoesIpcCliente(),
            relogio,
            new ResolvedorIdentidadeDummy(),
            despachante,
            limiteConcorrenciaConsultas: 2);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var leituraServidor = canalServidor.IniciarLeituraAsync(cts.Token);
        cliente.ConectarEmStreamParaTestes(streamCliente, cts.Token);

        var tarefas = Enumerable.Range(0, 4)
            .Select(_ => canalServidor.EnviarEReceberAsync(
                EnquadramentoIpc.CriarEnvelope(
                    TipoMensagemIpc.ComandoSessao,
                    new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ConsultarEstadoSessao, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
                    BaseUtc),
                TimeSpan.FromSeconds(5),
                cts.Token))
            .ToArray();

        await duasEmParalelo.Task.WaitAsync(cts.Token);
        await Task.Delay(50, cts.Token);
        Assert.Equal(2, Volatile.Read(ref picoAtivas));

        liberar.TrySetResult();
        await Task.WhenAll(tarefas).WaitAsync(cts.Token);
        Assert.Equal(2, Volatile.Read(ref picoAtivas));

        await cts.CancelAsync();
        await IgnorarCancelamento(leituraServidor);
    }

    [Fact]
    public async Task LeitorCotasOpenUsage_ReutilizaHttpClientCompartilhadoECancelaProntamenteEmLoopbackLento()
    {
        var httpCompartilhado = AmbienteOpenUsageWindowsReal.HttpClientCompartilhado;
        Assert.Equal(Timeout.InfiniteTimeSpan, httpCompartilhado.Timeout);
        Assert.Equal(256 * 1024, httpCompartilhado.MaxResponseContentBufferSize);
        Assert.Same(httpCompartilhado, AmbienteOpenUsageWindowsReal.HttpClientCompartilhado);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var porta = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var ctsServidor = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var tarefaServidor = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(ctsServidor.Token);
            // Mantém conexão aberta sem enviar resposta para simular ponte travada.
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ctsServidor.Token);
            }
            catch (OperationCanceledException)
            {
            }
        });

        var ambiente = new AmbienteOpenUsageLoopbackRealComConfig($"http://127.0.0.1:{porta}");
        var leitor = new LeitorCotasOpenUsageSessaoWindows(new RelogioFalso(BaseUtc), ambiente);

        using var ctsChamada = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var cronometro = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => leitor.ConsultarCotasOpenUsageAsync(ctsChamada.Token));

        cronometro.Stop();
        Assert.True(cronometro.ElapsedMilliseconds < 1000, $"Cancelamento de cotas demorou {cronometro.ElapsedMilliseconds} ms.");

        await ctsServidor.CancelAsync();
        await IgnorarCancelamento(tarefaServidor);
    }

    [Fact]
    public async Task ReiniciarAplicativoAutorizadoAsync_AguardaComTaskDelayECancelaProntamenteSemThreadSleep()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const string caminhoExe = @"C:\Apps\Codex\Codex.exe";
        var fs = new SistemaArquivosFake(caminhoExe);
        var ambiente = new AmbienteProcessosAsyncFake(BaseUtc);
        var processo = new ProcessoAsyncFake(400, "Codex", caminhoExe, BaseUtc);
        ambiente.Processos.Add(processo);

        using var executor = new ExecutorProcessosAutorizadosInstancia(ambiente, fs, TimeSpan.FromSeconds(3));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));

        var cronometro = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => executor.ReiniciarAplicativoAutorizadoAsync(AplicativoSessaoAutorizado.Codex, caminhoExe, cts.Token));
        cronometro.Stop();

        Assert.True(cronometro.ElapsedMilliseconds < 1000, $"Cancelamento do reinício demorou {cronometro.ElapsedMilliseconds} ms.");
        Assert.Equal(0, ambiente.ChamadasEsperaSincrona);
        Assert.True(ambiente.ChamadasEsperaAssincrona >= 1);
        Assert.Empty(ambiente.Inicializacoes);
    }

    [Fact]
    public async Task AmbienteProcessosWindowsReal_AguardarIntervaloAsync_HonraCancelamentoSemBloquear()
    {
        var ambienteReal = new AmbienteProcessosWindowsReal(new SinalEncerramentoSessaoWindows());
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
        var cronometro = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ambienteReal.AguardarIntervaloAsync(TimeSpan.FromSeconds(5), cts.Token));

        cronometro.Stop();
        Assert.True(cronometro.ElapsedMilliseconds < 500, $"AguardarIntervaloAsync demorou {cronometro.ElapsedMilliseconds} ms ao cancelar.");
    }

    [Fact]
    public async Task DespachanteAcoesSessaoWindows_PropagaCancellationTokenParaReinicioECotas()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var executor = new ExecutorAssincronoControlavel(
            onConsultarCotasAsync: async ct =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return new ResultadoExecutorSessaoWindows(true, "ok");
            },
            onReiniciarAsync: async (_, _, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return new ResultadoExecutorSessaoWindows(true, "ok");
            });

        var despachante = new DespachanteAcoesSessaoWindows(relogio, executor);

        using (var ctsCotas = new CancellationTokenSource(TimeSpan.FromMilliseconds(80)))
        {
            var sw = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => despachante.DespacharAsync(
                    new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ConsultarCotasOpenUsage, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
                    ctsCotas.Token));
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 500, $"Cancelamento de cotas no despachante demorou {sw.ElapsedMilliseconds} ms.");
        }

        using (var ctsReinicio = new CancellationTokenSource(TimeSpan.FromMilliseconds(80)))
        {
            var sw = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => despachante.DespacharAsync(
                    new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ReiniciarAplicativoAutorizado, AplicativoSessaoAutorizado.Codex, BaseUtc),
                    ctsReinicio.Token));
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 500, $"Cancelamento de reinício no despachante demorou {sw.ElapsedMilliseconds} ms.");
        }
    }

    [Fact]
    public async Task MutacoesGlobaisTelaEEnergia_ExecutamEmOrdemEstritaSemSobreposicao()
    {
        var (streamServidor, streamCliente, limpar) = await CriarParDePipesAsync();
        using var _ = limpar;

        var relogio = new RelogioFalso(BaseUtc);
        var eventos = new ConcurrentQueue<string>();
        var apagarIniciado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var liberarApagar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var emExecucao = 0;
        var houveSobreposicao = false;

        var despachante = new DespachanteCallback(async (cmd, ct) =>
        {
            if (Interlocked.Increment(ref emExecucao) > 1)
            {
                houveSobreposicao = true;
            }

            try
            {
                if (cmd.Acao == TipoAcaoSessao.ApagarTela)
                {
                    eventos.Enqueue("inicio:apagar");
                    apagarIniciado.TrySetResult();
                    await liberarApagar.Task.WaitAsync(ct);
                    eventos.Enqueue("fim:apagar");
                }
                else if (cmd.Acao == TipoAcaoSessao.ReacenderTela)
                {
                    eventos.Enqueue("inicio:reacender");
                    await Task.Delay(20, ct);
                    eventos.Enqueue("fim:reacender");
                }
            }
            finally
            {
                Interlocked.Decrement(ref emExecucao);
            }

            return new EventoSessaoIpc(Guid.NewGuid(), cmd.ComandoId, cmd.Acao, cmd.AplicativoAlvo, StatusExecucaoSessao.ExecutadoComSucesso, false, "ok", BaseUtc);
        });

        await using var canalServidor = new CanalBidirecionalIpc(
            streamServidor,
            ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
            PoliticaTimeoutIpc.Padrao,
            (_, _) => Task.CompletedTask);
        await using var cliente = new ClienteIpcNamedPipe(new OpcoesIpcCliente(), relogio, new ResolvedorIdentidadeDummy(), despachante);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var leituraServidor = canalServidor.IniciarLeituraAsync(cts.Token);
        cliente.ConectarEmStreamParaTestes(streamCliente, cts.Token);

        var tApagar = canalServidor.EnviarEReceberAsync(
            EnquadramentoIpc.CriarEnvelope(
                TipoMensagemIpc.ComandoSessao,
                new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ApagarTela, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
                BaseUtc),
            TimeSpan.FromSeconds(5),
            cts.Token);

        await apagarIniciado.Task.WaitAsync(cts.Token);

        var tReacender = canalServidor.EnviarEReceberAsync(
            EnquadramentoIpc.CriarEnvelope(
                TipoMensagemIpc.ComandoSessao,
                new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ReacenderTela, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
                BaseUtc),
            TimeSpan.FromSeconds(5),
            cts.Token);

        await Task.Delay(50, cts.Token);
        Assert.False(tReacender.IsCompleted);

        liberarApagar.TrySetResult();
        await Task.WhenAll(tApagar, tReacender).WaitAsync(cts.Token);

        Assert.False(houveSobreposicao);
        Assert.Equal(["inicio:apagar", "fim:apagar", "inicio:reacender", "fim:reacender"], eventos.ToArray());

        await cts.CancelAsync();
        await IgnorarCancelamento(leituraServidor);
    }

    [Fact]
    public async Task DesconexaoOuDescarteDoCliente_CancelaComandosEmVooEPropagaErroInesperadoDeProtocolo()
    {
        // Parte 1: desconexão/descarte cancela comando em voo prontamente.
        {
            var (streamServidor, streamCliente, limpar) = await CriarParDePipesAsync();
            using var _ = limpar;

            var iniciado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var despachante = new DespachanteCallback(async (cmd, ct) =>
            {
                iniciado.TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                }
                catch (OperationCanceledException)
                {
                    cancelado.TrySetResult();
                    throw;
                }

                return new EventoSessaoIpc(Guid.NewGuid(), cmd.ComandoId, cmd.Acao, cmd.AplicativoAlvo, StatusExecucaoSessao.ExecutadoComSucesso, false, "ok", BaseUtc);
            });

            await using var canalServidor = new CanalBidirecionalIpc(
                streamServidor,
                ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
                PoliticaTimeoutIpc.Padrao,
                (_, _) => Task.CompletedTask);
            var cliente = new ClienteIpcNamedPipe(new OpcoesIpcCliente(), new RelogioFalso(BaseUtc), new ResolvedorIdentidadeDummy(), despachante);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var leituraServidor = canalServidor.IniciarLeituraAsync(cts.Token);
            cliente.ConectarEmStreamParaTestes(streamCliente, cts.Token);

            var env = EnquadramentoIpc.CriarEnvelope(
                TipoMensagemIpc.ComandoSessao,
                new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ConsultarCotasOpenUsage, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
                BaseUtc);
            await canalServidor.EnviarAsync(env, cts.Token);
            await iniciado.Task.WaitAsync(cts.Token);

            await cliente.DisposeAsync();
            await cancelado.Task.WaitAsync(TimeSpan.FromSeconds(1));

            await cts.CancelAsync();
            await IgnorarCancelamento(leituraServidor);
        }

        // Parte 2: erro inesperado no manipulador propaga para o ciclo de vida do canal (AguardarDesconexaoAsync).
        {
            var (streamServidor, streamCliente, limpar) = await CriarParDePipesAsync();
            using var _ = limpar;

            var despachante = new DespachanteCallback((_, _) =>
                throw new InvalidDataException("Erro simulado de protocolo no despacho."));

            await using var canalServidor = new CanalBidirecionalIpc(
                streamServidor,
                ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
                PoliticaTimeoutIpc.Padrao,
                (_, _) => Task.CompletedTask);
            await using var cliente = new ClienteIpcNamedPipe(new OpcoesIpcCliente(), new RelogioFalso(BaseUtc), new ResolvedorIdentidadeDummy(), despachante);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var leituraServidor = canalServidor.IniciarLeituraAsync(cts.Token);
            cliente.ConectarEmStreamParaTestes(streamCliente, cts.Token);

            var env = EnquadramentoIpc.CriarEnvelope(
                TipoMensagemIpc.ComandoSessao,
                new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ConsultarEstadoSessao, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
                BaseUtc);
            await canalServidor.EnviarAsync(env, cts.Token);

            var ex = await Assert.ThrowsAsync<InvalidDataException>(
                () => cliente.AguardarDesconexaoAsync(cts.Token));
            Assert.Contains("Erro simulado de protocolo", ex.Message, StringComparison.Ordinal);

            await cts.CancelAsync();
            await IgnorarCancelamento(leituraServidor);
        }
    }

    [Fact]
    public async Task BenchmarkLatencia_Stall3Segundos_DespachoParticionadoReduzLatenciaDeMaisDe3000msParaMenosDe200ms()
    {
        var stall = TimeSpan.FromMilliseconds(3100);
        var relogio = new RelogioFalso(BaseUtc);

        // 1. Antes (despacho sequencial em linha no consumidor do CanalBidirecionalIpc):
        long latenciaAntesMs;
        {
            var (streamServidor, streamCliente, limpar) = await CriarParDePipesAsync();
            using var _ = limpar;

            var stallIniciado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CanalBidirecionalIpc canalCliente = null!;
            canalCliente = new CanalBidirecionalIpc(
                streamCliente,
                ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
                PoliticaTimeoutIpc.Padrao,
                async (env, ct) =>
                {
                    if (env.Tipo == TipoMensagemIpc.ComandoSessao)
                    {
                        var cmd = EnquadramentoIpc.DesserializarPayload<ComandoSessaoIpc>(env);
                        if (cmd.Acao == TipoAcaoSessao.ConsultarCotasOpenUsage)
                        {
                            stallIniciado.TrySetResult();
                            await Task.Delay(stall, ct);
                        }

                        var resp = EnquadramentoIpc.CriarEnvelope(
                            TipoMensagemIpc.EventoSessao,
                            new EventoSessaoIpc(Guid.NewGuid(), cmd.ComandoId, cmd.Acao, cmd.AplicativoAlvo, StatusExecucaoSessao.ExecutadoComSucesso, false, "ok", BaseUtc),
                            BaseUtc,
                            correlacaoId: env.CorrelacaoId);
                        await canalCliente.EnviarAsync(resp, ct);
                    }
                });

            await using var _c = canalCliente;
            await using var canalServidor = new CanalBidirecionalIpc(
                streamServidor,
                ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
                PoliticaTimeoutIpc.Padrao,
                (_, _) => Task.CompletedTask);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var l1 = canalServidor.IniciarLeituraAsync(cts.Token);
            var l2 = canalCliente.IniciarLeituraAsync(cts.Token);

            var tLento = canalServidor.EnviarEReceberAsync(
                EnquadramentoIpc.CriarEnvelope(
                    TipoMensagemIpc.ComandoSessao,
                    new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ConsultarCotasOpenUsage, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
                    BaseUtc),
                TimeSpan.FromSeconds(10),
                cts.Token);

            await stallIniciado.Task.WaitAsync(cts.Token);

            var sw = Stopwatch.StartNew();
            var tEstado = canalServidor.EnviarEReceberAsync(
                EnquadramentoIpc.CriarEnvelope(
                    TipoMensagemIpc.ComandoSessao,
                    new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ConsultarEstadoSessao, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
                    BaseUtc),
                TimeSpan.FromSeconds(10),
                cts.Token);
            await tEstado;
            sw.Stop();
            latenciaAntesMs = sw.ElapsedMilliseconds;

            await tLento;
            await cts.CancelAsync();
            await Task.WhenAll(IgnorarCancelamento(l1), IgnorarCancelamento(l2));
        }

        // 2. Depois (ClienteIpcNamedPipe com despacho particionado + executor assíncrono):
        long latenciaDepoisMs;
        {
            var (streamServidor, streamCliente, limpar) = await CriarParDePipesAsync();
            using var _ = limpar;

            var stallIniciado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var executor = new ExecutorAssincronoControlavel(
                onConsultarCotasAsync: async ct =>
                {
                    stallIniciado.TrySetResult();
                    await Task.Delay(stall, ct);
                    return new ResultadoExecutorSessaoWindows(true, "ok");
                });
            var despachante = new DespachanteAcoesSessaoWindows(relogio, executor);

            await using var canalServidor = new CanalBidirecionalIpc(
                streamServidor,
                ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
                PoliticaTimeoutIpc.Padrao,
                (_, _) => Task.CompletedTask);
            await using var cliente = new ClienteIpcNamedPipe(
                new OpcoesIpcCliente(),
                relogio,
                new ResolvedorIdentidadeDummy(),
                despachante);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var l1 = canalServidor.IniciarLeituraAsync(cts.Token);
            cliente.ConectarEmStreamParaTestes(streamCliente, cts.Token);

            var tLento = canalServidor.EnviarEReceberAsync(
                EnquadramentoIpc.CriarEnvelope(
                    TipoMensagemIpc.ComandoSessao,
                    new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ConsultarCotasOpenUsage, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
                    BaseUtc),
                TimeSpan.FromSeconds(10),
                cts.Token);

            await stallIniciado.Task.WaitAsync(cts.Token);

            var sw = Stopwatch.StartNew();
            var tEstado = canalServidor.EnviarEReceberAsync(
                EnquadramentoIpc.CriarEnvelope(
                    TipoMensagemIpc.ComandoSessao,
                    new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ConsultarEstadoSessao, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
                    BaseUtc),
                TimeSpan.FromSeconds(10),
                cts.Token);
            var tProcessos = canalServidor.EnviarEReceberAsync(
                EnquadramentoIpc.CriarEnvelope(
                    TipoMensagemIpc.ComandoSessao,
                    new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ListarProcessosAutorizados, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
                    BaseUtc),
                TimeSpan.FromSeconds(10),
                cts.Token);
            await Task.WhenAll(tEstado, tProcessos);
            sw.Stop();
            latenciaDepoisMs = sw.ElapsedMilliseconds;

            await cts.CancelAsync();
            await IgnorarCancelamento(l1);
            await IgnorarCancelamento(tLento);
        }

        Assert.True(latenciaAntesMs >= 3000, $"Latência baseline esperada >= 3000 ms, obtida {latenciaAntesMs} ms.");
        Assert.True(latenciaDepoisMs < 200, $"Latência após particionamento esperada < 200 ms, obtida {latenciaDepoisMs} ms.");
    }

    private static async Task<(Stream Servidor, Stream Cliente, IDisposable Limpar)> CriarParDePipesAsync()
    {
        var nome = $"NotebookBot.Teste.Particionado.{Guid.NewGuid():N}";
        var servidor = new NamedPipeServerStream(nome, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var cliente = new NamedPipeClientStream(".", nome, PipeDirection.InOut, PipeOptions.Asynchronous);
        var aceitar = servidor.WaitForConnectionAsync();
        await cliente.ConnectAsync(5000);
        await aceitar;
        return (servidor, cliente, new Descartavel(servidor, cliente));
    }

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

    private sealed class Descartavel(params IDisposable[] itens) : IDisposable
    {
        public void Dispose()
        {
            foreach (var item in itens)
            {
                item.Dispose();
            }
        }
    }

    private sealed class ResolvedorIdentidadeDummy : IResolvedorIdentidadePipe
    {
        public IdentidadePeerPipe ObterIdentidadeCliente(NamedPipeServerStream servidor)
            => new("S-1-5-21-0-0-0-1001", false, 1, "Teste");

        public IdentidadePeerPipe ObterIdentidadeServidor(NamedPipeClientStream cliente)
            => new("S-1-5-18", false, 1, "Teste");
    }

    private sealed class DespachanteCallback(Func<ComandoSessaoIpc, CancellationToken, Task<EventoSessaoIpc>> callback) : IDespachanteAcoesSessao
    {
        public Task<EventoSessaoIpc> DespacharAsync(ComandoSessaoIpc comando, CancellationToken cancellationToken)
            => callback(comando, cancellationToken);
    }

    private sealed class ExecutorAssincronoControlavel(
        Func<CancellationToken, Task<ResultadoExecutorSessaoWindows>>? onConsultarCotasAsync = null,
        Func<AplicativoSessaoAutorizado, string?, CancellationToken, Task<ResultadoExecutorSessaoWindows>>? onReiniciarAsync = null)
        : IExecutorSessaoWindows
    {
        public ResultadoExecutorSessaoWindows ApagarTelaSemBloquear() => new(true, "ok");
        public ResultadoExecutorSessaoWindows ReacenderTela() => new(true, "ok");
        public ResultadoExecutorSessaoWindows BloquearSessao() => new(true, "ok");
        public ResultadoExecutorSessaoWindows AjustarBrilho(int percentual) => new(true, "ok");
        public ResultadoExecutorSessaoWindows DefinirTempoDesligamentoVideo(int segundosTomada, int segundosBateria) => new(true, "ok");
        public ResultadoExecutorSessaoWindows DefinirInibicaoSuspensao(bool inibir, string? motivo) => new(true, "ok");
        public EstadoSessaoWindowsAtual ConsultarEstadoSessao() => new(false, false, 80, 600, 300, false);

        public ResultadoExecutorSessaoWindows ListarProcessosAutorizados(
            IReadOnlyDictionary<AplicativoSessaoAutorizado, string?> caminhosExecutaveisLocais)
            => new(true, "Processos listados.", ProcessosAutorizados: []);

        public Task<ResultadoExecutorSessaoWindows> ConsultarCotasOpenUsageAsync(CancellationToken cancellationToken)
            => onConsultarCotasAsync is not null
                ? onConsultarCotasAsync(cancellationToken)
                : Task.FromResult(new ResultadoExecutorSessaoWindows(true, "ok"));

        public Task<ResultadoExecutorSessaoWindows> ReiniciarAplicativoAutorizadoAsync(
            AplicativoSessaoAutorizado aplicativo,
            string? caminhoExecutavelLocal,
            CancellationToken cancellationToken)
            => onReiniciarAsync is not null
                ? onReiniciarAsync(aplicativo, caminhoExecutavelLocal, cancellationToken)
                : Task.FromResult(new ResultadoExecutorSessaoWindows(true, "ok"));
    }

    private sealed class AmbienteOpenUsageLoopbackRealComConfig(string bridgeUrl) : IAmbienteOpenUsageLocal
    {
        public ConfiguracaoPonteOpenUsageLocal? LerConfiguracaoQuotaRouter()
            => new(bridgeUrl, 0, false, null);

        public string? LerTokenPareadoCredentialManager() => "token-teste";

        public Task<RespostaPonteOpenUsage> ConsultarSnapshotHttpLoopbackAsync(Uri bridgeBaseUrl, string token, CancellationToken cancellationToken)
            => AmbienteOpenUsageWindowsReal.Instancia.ConsultarSnapshotHttpLoopbackAsync(bridgeBaseUrl, token, cancellationToken);

        public Task<RespostaPonteOpenUsage> ConsultarSnapshotLanLoopbackAsync(int porta, string token, string hostId, CancellationToken cancellationToken)
            => AmbienteOpenUsageWindowsReal.Instancia.ConsultarSnapshotLanLoopbackAsync(porta, token, hostId, cancellationToken);
    }

    private sealed class SistemaArquivosFake(string caminhoPermitido) : IProvedorSistemaArquivosExecutavel
    {
        public bool ArquivoExiste(string caminho)
            => string.Equals(caminho, caminhoPermitido, StringComparison.OrdinalIgnoreCase);

        public bool EhArquivoRegularLocal(string caminhoCanonico, out string? destinoResolvido)
        {
            destinoResolvido = null;
            return string.Equals(caminhoCanonico, caminhoPermitido, StringComparison.OrdinalIgnoreCase);
        }

        public bool EhDriveLocal(string raizDrive) => true;
    }

    private sealed class AmbienteProcessosAsyncFake(DateTimeOffset inicioUtc) : IAmbienteProcessosWindows
    {
        public List<ProcessoAsyncFake> Processos { get; } = [];
        public List<string> Inicializacoes { get; } = [];
        public int ChamadasEsperaSincrona { get; private set; }
        public int ChamadasEsperaAssincrona { get; private set; }
        public DateTimeOffset AgoraUtc { get; private set; } = inicioUtc;

        public string? ObterSidProprietarioAtual() => "S-1-5-21-1000-2000-3000-1001";
        public int ObterSessaoAtualId() => 1;
        public bool ReinicioOuDesligamentoEmAndamento() => false;

        public void AguardarIntervalo(TimeSpan intervalo)
        {
            ChamadasEsperaSincrona++;
            AgoraUtc += intervalo;
        }

        public async Task AguardarIntervaloAsync(TimeSpan intervalo, CancellationToken cancellationToken)
        {
            ChamadasEsperaAssincrona++;
            await Task.Delay(intervalo, cancellationToken);
            AgoraUtc += intervalo;
        }

        public IReadOnlyList<IProcessoSistemaInspecionado> ListarProcessosSistema()
            => Processos.Select(p => (IProcessoSistemaInspecionado)new VisaoProcessoAsync(p)).ToArray();

        public bool IniciarProcessoSemShell(string caminhoExeCanonico, string diretorioTrabalho, out int processId, out string? erro)
        {
            Inicializacoes.Add(caminhoExeCanonico);
            processId = 9001;
            erro = null;
            return true;
        }
    }

    private sealed class ProcessoAsyncFake(int pid, string nome, string caminho, DateTimeOffset inicio)
    {
        public int Pid { get; } = pid;
        public string Nome { get; } = nome;
        public string Caminho { get; } = caminho;
        public DateTimeOffset Inicio { get; } = inicio;
        public bool Saiu { get; set; }
    }

    private sealed class VisaoProcessoAsync(ProcessoAsyncFake p) : IProcessoSistemaInspecionado
    {
        public int ProcessId => p.Pid;
        public string NomeProcesso => p.Nome;
        public bool Respondendo => true;
        public double? RamMb => 64;
        public bool PossuiJanelaPrincipal => true;
        public bool HasExited => p.Saiu;
        public bool TryObterCaminhoCompleto(out string? caminhoCompleto) { caminhoCompleto = p.Caminho; return true; }
        public bool TryObterSidProprietario(out string? sidProprietario) { sidProprietario = "S-1-5-21-1000-2000-3000-1001"; return true; }
        public bool TryObterSessaoId(out int sessaoId) { sessaoId = 1; return true; }
        public bool TryObterInicioUtc(out DateTimeOffset inicioUtc) { inicioUtc = p.Inicio; return true; }
        public bool TryObterCodigoSaida(out int codigoSaida) { codigoSaida = 0; return p.Saiu; }
        public bool SolicitarFechamentoNormal() => true;
        public IProcessoSistemaInspecionado? ReterInstanciaParaMonitoramento() => new VisaoProcessoAsync(p);
        public void Dispose() { }
    }
}
