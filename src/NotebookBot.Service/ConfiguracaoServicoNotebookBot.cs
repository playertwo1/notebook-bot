using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotebookBot.Core;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telemetria;
using NotebookBot.Core.Telegram;
using NotebookBot.Service.Energia;
using NotebookBot.Service.Telemetria;

namespace NotebookBot.Service;

/// <summary>
/// Configuração isolada de injeção de dependência e inicialização do NotebookBot.Service (D13, N1.2, N2.2).
/// </summary>
public static class ConfiguracaoServicoNotebookBot
{
    public static IServiceCollection AdicionarServicosNotebookBot(this IServiceCollection services)
    {
        return services.AdicionarServicosNotebookBot(_ => { });
    }

    public static IServiceCollection AdicionarServicosNotebookBot(
        this IServiceCollection services,
        Action<OpcoesIpcServidor> configurarIpc)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configurarIpc);

        var opcoesIpc = new OpcoesIpcServidor { ModoSimulado = false };
        configurarIpc(opcoesIpc);

        var diretorioDados = string.IsNullOrWhiteSpace(opcoesIpc.CaminhoDiretorioDados)
            ? RepositorioConfiguracaoSegura.ObterDiretorioDadosServicoPadrao()
            : opcoesIpc.CaminhoDiretorioDados;

        var repositorioSeguranca = new RepositorioConfiguracaoSegura(diretorioDados);
        if (string.IsNullOrWhiteSpace(opcoesIpc.SidProprietarioAutorizado))
        {
            var configuracaoPersistida = repositorioSeguranca.CarregarSeExistir();
            if (!string.IsNullOrWhiteSpace(configuracaoPersistida?.SidProprietarioAutorizado))
            {
                opcoesIpc.SidProprietarioAutorizado = configuracaoPersistida.SidProprietarioAutorizado;
            }
        }

        services.AddSingleton(opcoesIpc);
        services.AddSingleton(OpcoesPollingTelegram.Padrao);
        services.AddSingleton(ConfiguracaoInstalacaoServicoWindows.Padrao);
        services.AddSingleton(repositorioSeguranca);
        services.AddSingleton(new RepositorioOffsetsTelegram(diretorioDados));
        services.AddSingleton<IRepositorioOffsetsTelegram>(sp => sp.GetRequiredService<RepositorioOffsetsTelegram>());
        services.AddSingleton(new RepositorioControleUpdatesTelegram(diretorioDados));
        services.AddSingleton<IRepositorioControleUpdatesTelegram>(sp => sp.GetRequiredService<RepositorioControleUpdatesTelegram>());
        services.AddSingleton(new RepositorioEstadoModosEnergia(diretorioDados));
        services.AddSingleton<IRepositorioEstadoModosEnergia>(sp => sp.GetRequiredService<RepositorioEstadoModosEnergia>());
        services.AddSingleton<ICofreCredenciais>(_ =>
            new CofreCredenciaisDpapi(diretorioDados, DataProtectionScope.LocalMachine));
        services.AddSingleton<ITransporteTelegram>(sp =>
        {
            var httpClient = sp.GetService<HttpClient>();
            if (httpClient is not null)
            {
                return new TransporteTelegramBotApi(httpClient, possuiHttpClientProprio: false);
            }

            var httpHandler = sp.GetService<HttpMessageHandler>();
            if (httpHandler is not null)
            {
                return new TransporteTelegramBotApi(
                    new HttpClient(httpHandler) { BaseAddress = new Uri("https://api.telegram.org/") },
                    possuiHttpClientProprio: true);
            }

            return new TransporteTelegramBotApi();
        });
        services.AddSingleton<IRelogio, RelogioSistema>();
        services.AddSingleton(OpcoesColetaTelemetria.Padrao);
        services.AddSingleton<IColetorDesempenho, ColetorDesempenhoWindows>();
        services.AddSingleton<IColetorBateria, ColetorBateriaWindows>();
        services.AddSingleton<IColetorTermico, ColetorTermicoWindows>();
        services.AddSingleton<IColetorRede, ColetorRedeWindows>();
        services.AddSingleton<IColetorSamsung, ColetorSamsungWindows>();
        services.AddSingleton<IAgregadorTelemetria>(sp =>
        {
            var opcoesColeta = sp.GetRequiredService<OpcoesColetaTelemetria>();
            return new AgregadorTelemetria(
                sp.GetRequiredService<IRelogio>(),
                sp.GetRequiredService<IColetorDesempenho>(),
                sp.GetRequiredService<IColetorBateria>(),
                sp.GetRequiredService<IColetorTermico>(),
                sp.GetRequiredService<IColetorRede>(),
                sp.GetRequiredService<IColetorSamsung>(),
                opcoesColeta.TimeoutPorColetor,
                opcoesColeta.Limiares);
        });
        services.AddSingleton(OpcoesMonitoramentoEnergia.Padrao);
        services.AddSingleton<IAdaptadorEnergiaWindows>(_ => new AdaptadorEnergiaWindows());
        services.AddSingleton<IControleTela>(sp =>
        {
            var servidorIpc = sp.GetRequiredService<ServidorIpcNamedPipe>();
            var relogio = sp.GetRequiredService<IRelogio>();
            return new ControleTelaServico(
                async (comando, ct) => await servidorIpc.EnviarComandoSessaoAsync(comando, ct).ConfigureAwait(false),
                relogio);
        });
        services.AddSingleton<IControleEnergia, ControleEnergiaServico>();
        services.AddSingleton<GerenciadorModosEnergia>();
        services.AddSingleton<GerenciadorPerfisEnergia>();
        services.AddSingleton<GerenciadorAcoesEnergia>();
        services.AddSingleton<AvaliadorExpiracaoComandos>();
        services.AddSingleton<GerenciadorConfirmacoesCallback>();
        services.AddSingleton<RoteadorComandosTelegram>();
        services.AddSingleton<GerenciadorVinculoTelegram>();
        services.AddSingleton<GatewayTelegram>();
        services.AddSingleton<IResolvedorIdentidadePipe, ResolvedorIdentidadePipeWindows>();
        services.AddSingleton<ServidorIpcNamedPipe>();
        services.AddHostedService<NotebookBotWorker>();
        services.AddHostedService<TelegramPollingWorker>();
        services.AddHostedService<ColetorTelemetriaWorker>();
        services.AddHostedService<MonitorModosEnergiaWorker>();

        return services;
    }

    public static IHostBuilder CriarConstrutorHost(string[] args, Action<OpcoesIpcServidor>? configurarIpc = null)
    {
        return Host.CreateDefaultBuilder(args)
            .UseWindowsService(options =>
            {
                options.ServiceName = IdentidadeProduto.NomeServicoWindows;
            })
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddSimpleConsole(options =>
                {
                    options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ ";
                    options.UseUtcTimestamp = true;
                    options.SingleLine = true;
                });
            })
            .ConfigureServices((_, services) =>
            {
                if (configurarIpc is null)
                {
                    services.AdicionarServicosNotebookBot();
                }
                else
                {
                    services.AdicionarServicosNotebookBot(configurarIpc);
                }
            });
    }
}
