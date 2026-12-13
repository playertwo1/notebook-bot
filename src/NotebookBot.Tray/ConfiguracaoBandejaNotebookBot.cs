using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;
using NotebookBot.Core.Seguranca;
using NotebookBot.Tray.Painel;
using NotebookBot.Tray.Painel.ViewModels;
using NotebookBot.Tray.Temas;

namespace NotebookBot.Tray;

/// <summary>
/// Configuração isolada de dependências da bandeja WPF, sem referência ao projeto Service (D13, N1.4, N1.5, N2.2).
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

        var diretorioDados = string.IsNullOrWhiteSpace(opcoesIpc.CaminhoDiretorioDados)
            ? RepositorioConfiguracaoSegura.ObterDiretorioDadosBandejaPadrao()
            : opcoesIpc.CaminhoDiretorioDados;

        var repositorioBandeja = new RepositorioConfiguracaoSegura(diretorioDados);
        if (string.IsNullOrWhiteSpace(opcoesIpc.SidServidorEsperado))
        {
            var configuracaoPersistida = repositorioBandeja.CarregarSeExistir();
            if (!string.IsNullOrWhiteSpace(configuracaoPersistida?.SidServidorEsperado))
            {
                opcoesIpc.SidServidorEsperado = configuracaoPersistida.SidServidorEsperado;
            }
        }

        services.AddSingleton(opcoesIpc);
        services.AddSingleton(repositorioBandeja);
        services.AddSingleton<IRepositorioEstadoAplicativos>(sp =>
            new RepositorioEstadoAplicativos(diretorioDados, sp.GetRequiredService<IRelogio>()));
        services.AddSingleton<ConfiguradorCaminhosExecutaveisLocais>();
        services.AddSingleton(DefinicaoInicializacaoBandeja.Padrao);
        services.AddSingleton<IRelogio, RelogioSistema>();
        services.AddSingleton<AvaliadorExpiracaoComandos>();
        services.AddSingleton<IResolvedorIdentidadePipe, ResolvedorIdentidadePipeWindows>();
        services.AddSingleton<IExecutorSessaoWindows, ExecutorSessaoWindows>();
        services.AddSingleton<DespachanteAcoesSessaoWindows>();
        services.AddSingleton<IDespachanteAcoesSessao>(sp => sp.GetRequiredService<DespachanteAcoesSessaoWindows>());
        services.AddSingleton<PainelBandejaViewModel>(sp => new PainelBandejaViewModel(
            sp.GetRequiredService<IRelogio>(),
            sp.GetRequiredService<ConfiguradorCaminhosExecutaveisLocais>()));
        services.AddSingleton<GerenciadorConexaoIpcBandeja>();
        services.AddSingleton<IClientePainelBandeja, ClientePainelBandejaIpc>();
        services.AddTransient<MainWindow>();

        // Painel N8: cliente IPC real é registrado pela camada IPC; sem ele, a interface mostra "sem conexão".
        services.TryAddSingleton<IClientePainelBandeja, ClientePainelBandejaIndisponivel>();
        services.AddSingleton<ITemporizadorPainel, TemporizadorPainelWpf>();
        services.AddSingleton<IConfirmadorLocal, ConfirmadorLocalWpf>();
        services.AddSingleton(_ => new GerenciadorTemas(
            GerenciadorTemas.CaminhoPadrao,
            Application.Current?.Resources.MergedDictionaries));
        services.AddSingleton(sp => new ContextoPainel(
            sp.GetRequiredService<IClientePainelBandeja>(),
            sp.GetRequiredService<IRelogio>(),
            sp.GetRequiredService<IConfirmadorLocal>(),
            null,
            acao => Application.Current.Dispatcher.BeginInvoke(acao)));
        services.AddSingleton<JanelaPrincipalViewModel>(sp => new JanelaPrincipalViewModel(
            sp.GetRequiredService<ContextoPainel>(),
            sp.GetRequiredService<ITemporizadorPainel>(),
            sp.GetRequiredService<GerenciadorTemas>(),
            sp.GetRequiredService<PainelBandejaViewModel>(),
            sp.GetRequiredService<GerenciadorConexaoIpcBandeja>()));
        services.AddSingleton<PainelCompactoViewModel>(sp => new PainelCompactoViewModel(
            sp.GetRequiredService<ContextoPainel>()));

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
