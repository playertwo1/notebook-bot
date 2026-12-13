using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NotebookBot.Core;

namespace NotebookBot.Service;

/// <summary>
/// Configuração isolada de injeção de dependência e inicialização mínima do NotebookBot.Service (D13).
/// </summary>
public static class ConfiguracaoServicoNotebookBot
{
    public static IServiceCollection AdicionarServicosNotebookBot(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<IRelogio, RelogioSistema>();
        services.AddSingleton<AvaliadorExpiracaoComandos>();
        services.AddHostedService<NotebookBotWorker>();

        return services;
    }

    public static IHostBuilder CriarConstrutorHost(string[] args)
    {
        return Host.CreateDefaultBuilder(args)
            .UseWindowsService(options =>
            {
                options.ServiceName = IdentidadeProduto.NomeServicoWindows;
            })
            .ConfigureServices((_, services) =>
            {
                services.AdicionarServicosNotebookBot();
            });
    }
}
