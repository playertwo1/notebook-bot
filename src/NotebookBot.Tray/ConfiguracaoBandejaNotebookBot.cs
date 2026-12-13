using Microsoft.Extensions.DependencyInjection;
using NotebookBot.Core;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Tray;

/// <summary>
/// Configuração isolada de dependências da bandeja WPF, sem referência ao projeto Service (D13, N1.4, N1.5).
/// </summary>
public static class ConfiguracaoBandejaNotebookBot
{
    public static IServiceCollection AdicionarServicosBandeja(this IServiceCollection services)
    {
        return services.AdicionarServicosBandeja(_ => { });
    }

    public static IServiceCollection AdicionarServicosBandeja(
        this IServiceCollection services,
        Action<OpcoesIpcCliente> configurarIpc)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configurarIpc);

        var opcoesIpc = new OpcoesIpcCliente();
        configurarIpc(opcoesIpc);

        services.AddSingleton(opcoesIpc);
        services.AddSingleton(DefinicaoInicializacaoBandeja.Padrao);
        services.AddSingleton<IRelogio, RelogioSistema>();
        services.AddSingleton<AvaliadorExpiracaoComandos>();
        services.AddSingleton<IResolvedorIdentidadePipe, ResolvedorIdentidadePipeWindows>();
        services.AddSingleton<DespachanteAcoesSessaoSimulado>();
        services.AddSingleton<IDespachanteAcoesSessao>(sp => sp.GetRequiredService<DespachanteAcoesSessaoSimulado>());
        services.AddSingleton<PainelBandejaViewModel>(sp => new PainelBandejaViewModel(sp.GetRequiredService<IRelogio>()));
        services.AddSingleton<GerenciadorConexaoIpcBandeja>();
        services.AddTransient<MainWindow>();

        return services;
    }

    public static ServiceProvider ConstruirProvedorServicos()
    {
        return ConstruirProvedorServicos(_ => { });
    }

    public static ServiceProvider ConstruirProvedorServicos(Action<OpcoesIpcCliente> configurarIpc)
    {
        ArgumentNullException.ThrowIfNull(configurarIpc);

        var services = new ServiceCollection();
        services.AdicionarServicosBandeja(configurarIpc);
        return services.BuildServiceProvider();
    }
}
