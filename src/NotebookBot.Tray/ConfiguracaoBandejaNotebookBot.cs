using Microsoft.Extensions.DependencyInjection;
using NotebookBot.Core;

namespace NotebookBot.Tray;

/// <summary>
/// Configuração isolada de dependências da bandeja WPF, sem referência ao projeto Service (D13).
/// </summary>
public static class ConfiguracaoBandejaNotebookBot
{
    public static IServiceCollection AdicionarServicosBandeja(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<IRelogio, RelogioSistema>();
        services.AddSingleton<AvaliadorExpiracaoComandos>();
        services.AddSingleton<PainelBandejaViewModel>();
        services.AddTransient<MainWindow>();

        return services;
    }

    public static ServiceProvider ConstruirProvedorServicos()
    {
        var services = new ServiceCollection();
        services.AdicionarServicosBandeja();
        return services.BuildServiceProvider();
    }
}
