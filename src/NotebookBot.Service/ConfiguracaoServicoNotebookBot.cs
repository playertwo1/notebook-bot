using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotebookBot.Core;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Service;

/// <summary>
/// Configuração isolada de injeção de dependência e inicialização do NotebookBot.Service (D13, N1.2).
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

        var opcoesIpc = new OpcoesIpcServidor();
        configurarIpc(opcoesIpc);

        services.AddSingleton(opcoesIpc);
        services.AddSingleton(ConfiguracaoInstalacaoServicoWindows.Padrao);
        services.AddSingleton<IRelogio, RelogioSistema>();
        services.AddSingleton<AvaliadorExpiracaoComandos>();
        services.AddSingleton<IResolvedorIdentidadePipe, ResolvedorIdentidadePipeWindows>();
        services.AddSingleton<ServidorIpcNamedPipe>();
        services.AddHostedService<NotebookBotWorker>();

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
