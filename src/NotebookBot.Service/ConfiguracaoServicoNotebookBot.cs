using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Energia;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telemetria;
using NotebookBot.Core.Telegram;
using NotebookBot.Core.Telegram.Painel;
using NotebookBot.Service.Aplicativos;
using NotebookBot.Service.Automacoes;
using NotebookBot.Service.Avisos;
using NotebookBot.Service.Energia;
using NotebookBot.Service.Historico;
using NotebookBot.Service.Ipc;
using NotebookBot.Service.Painel;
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
        services.AddSingleton(new RepositorioPainelTelegram(diretorioDados));
        services.AddSingleton<IRepositorioEstadoModosEnergia>(sp => sp.GetRequiredService<RepositorioEstadoModosEnergia>());
        services.AddSingleton<IRepositorioEstadoAplicativos>(sp =>
            new RepositorioEstadoAplicativos(diretorioDados, sp.GetRequiredService<IRelogio>()));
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
        // N8.1 item 4: sinais de mudança do painel (produtores ligados abaixo; o despachante IPC assina).
        services.AddSingleton<ISinalPainel, SinalPainel>();
        // Barramento leve que desacopla o canal ativo da sessão IPC do servidor Named Pipe, evitando ciclos de DI.
        services.AddSingleton<BarramentoComandosSessaoIpc>();
        services.AddSingleton<IEnviadorComandosSessaoIpc>(sp => sp.GetRequiredService<BarramentoComandosSessaoIpc>());
        services.AddSingleton<IRegistroCanalSessaoIpc>(sp => sp.GetRequiredService<BarramentoComandosSessaoIpc>());
        services.AddSingleton<IControleTela>(sp =>
            new ControleTelaServico(
                sp.GetRequiredService<IEnviadorComandosSessaoIpc>(),
                sp.GetRequiredService<IRelogio>(),
                sp.GetRequiredService<ISinalPainel>()));
        services.AddSingleton<IControleEnergia, ControleEnergiaServico>();
        services.AddSingleton<GerenciadorModosEnergia>();
        services.AddSingleton<GerenciadorPerfisEnergia>();
        services.AddSingleton<GerenciadorAcoesEnergia>(sp =>
            new GerenciadorAcoesEnergia(
                sp.GetRequiredService<IControleEnergia>(),
                sp.GetRequiredService<IRelogio>(),
                aguardarAsync: null,
                obterAlertaTrabalhoAtivoAsync: ct =>
                    sp.GetRequiredService<GerenciadorAplicativosEAgentes>().GerarAlertaPreDesligamentoAsync(ct),
                aoExecutarContagemAsync: (contagem, ct) => AvisarExecucaoEnergiaAsync(sp, contagem, ct),
                sinalPainel: sp.GetRequiredService<ISinalPainel>()));
        services.AddSingleton<IGerenciadorProcessos>(sp =>
        {
            var logger = sp.GetService<ILoggerFactory>()?.CreateLogger("NotebookBot.Service.Aplicativos.Processos");
            return new GerenciadorProcessosServico(
                sp.GetRequiredService<IEnviadorComandosSessaoIpc>(),
                sp.GetRequiredService<IRelogio>(),
                mensagem => logger?.LogWarning("{Mensagem}", mensagem));
        });
        services.AddSingleton(OpcoesDetectorAtividade.Padrao);
        services.AddSingleton<IListadorNomesProcessosSistema, ListadorNomesProcessosSistemaWindows>();
        services.AddSingleton<IDetectorAtividade>(sp =>
            new DetectorAtividadeServico(
                sp.GetRequiredService<IGerenciadorProcessos>(),
                sp.GetRequiredService<IListadorNomesProcessosSistema>(),
                sp.GetRequiredService<IEnviadorComandosSessaoIpc>(),
                sp.GetRequiredService<IRelogio>(),
                sp.GetRequiredService<OpcoesDetectorAtividade>()));
        services.AddSingleton<IProvedorAgentes, ProvedorAgentesLocal>();
        services.AddSingleton<IProvedorCotasOpenUsage>(sp =>
            new ProvedorCotasOpenUsageLocal(
                sp.GetRequiredService<IRelogio>(),
                sp.GetRequiredService<IEnviadorComandosSessaoIpc>()));
        services.AddSingleton<IProvedorInicioSistema, ProvedorInicioSistemaWindows>();
        services.AddSingleton<GerenciadorAplicativosEAgentes>(sp =>
        {
            var logger = sp.GetService<ILoggerFactory>()?.CreateLogger("NotebookBot.Service.Aplicativos.Gerenciador");
            return new GerenciadorAplicativosEAgentes(
                sp.GetRequiredService<IRepositorioEstadoAplicativos>(),
                sp.GetRequiredService<IGerenciadorProcessos>(),
                sp.GetRequiredService<IProvedorAgentes>(),
                sp.GetRequiredService<IProvedorCotasOpenUsage>(),
                sp.GetRequiredService<IRelogio>(),
                sp.GetRequiredService<IProvedorInicioSistema>(),
                mensagem => logger?.LogWarning("{Mensagem}", mensagem));
        });
        // N6: agendador protegido e /inteligente. TryAdd: a implementação real do detector (parte A) prevalece;
        // sem ela, o detector fail-closed informa "desconhecido" e nenhuma ação protegida é executada sem autorização.
        services.TryAddSingleton<IDetectorAtividade, DetectorAtividadeIndisponivel>();
        services.AddSingleton<IRepositorioAgendamentosProtegidos>(sp =>
            new RepositorioAgendamentosProtegidos(diretorioDados, sp.GetRequiredService<IRelogio>()));
        services.AddSingleton<GerenciadorAgendamentosProtegidos>(sp =>
        {
            var perfis = sp.GetRequiredService<GerenciadorPerfisEnergia>();
            var modos = sp.GetRequiredService<GerenciadorModosEnergia>();
            return new GerenciadorAgendamentosProtegidos(
                sp.GetRequiredService<IRepositorioAgendamentosProtegidos>(),
                sp.GetRequiredService<IRelogio>(),
                sp.GetRequiredService<IDetectorAtividade>(),
                sp.GetRequiredService<GerenciadorAcoesEnergia>(),
                sp.GetRequiredService<IControleEnergia>(),
                sp.GetRequiredService<GerenciadorAplicativosEAgentes>(),
                () => perfis.PerfilAtivoId,
                () => modos.ObterEstadoAtual().ModoAutonomoAtivo,
                provedorBoot: sp.GetService<IProvedorInicioSistema>(),
                sinalPainel: sp.GetRequiredService<ISinalPainel>());
        });
        services.AddSingleton<IFonteAgendamentosConfirmados>(sp => sp.GetRequiredService<GerenciadorAgendamentosProtegidos>());
        services.AddSingleton<ControladorInteligente>(sp =>
            new ControladorInteligente(
                sp.GetRequiredService<GerenciadorPerfisEnergia>(),
                sp.GetRequiredService<IRelogio>(),
                sp.GetRequiredService<IAgregadorTelemetria>(),
                sp.GetRequiredService<IDetectorAtividade>()));
        // N7: histórico local em SQLite, analítico e amostrador de 60 s com manutenção diária (N7.1, N7.2, N7.3, N7.5).
        // Configuração do histórico (tarifa, retenção e intervalo) vem de config-historico.json; sem arquivo, usa os padrões.
        services.AddSingleton(sp => new ProvedorOpcoesHistorico(RepositorioConfiguracaoHistorico.Carregar(diretorioDados), diretorioDados));
        services.AddSingleton(sp => sp.GetRequiredService<ProvedorOpcoesHistorico>().Atual);
        services.AddSingleton<IRepositorioHistorico>(sp =>
        {
            var logger = sp.GetService<ILoggerFactory>()?.CreateLogger("NotebookBot.Service.Historico");
            return new RepositorioHistoricoSqlite(
                diretorioDados,
                () => TimeZoneInfo.Local,
                sp.GetRequiredService<OpcoesHistorico>(),
                sp.GetRequiredService<IRelogio>(),
                mensagem => logger?.LogWarning("{Mensagem}", mensagem));
        });
        services.AddSingleton<IAnaliticoHistorico>(sp =>
            new AnaliticoHistorico(
                sp.GetRequiredService<IRepositorioHistorico>(),
                sp.GetRequiredService<IRelogio>(),
                () => TimeZoneInfo.Local,
                () => sp.GetRequiredService<IAgregadorTelemetria>().UltimoSnapshot,
                sp.GetRequiredService<OpcoesHistorico>(),
                sp.GetRequiredService<ProvedorOpcoesHistorico>()));
        // N7.4: central de avisos, motor de telemetria, ciclo de vida e relatórios. Usa o histórico SQLite e o analítico
        // registrados acima.
        services.AddSingleton(sp => new RepositorioEstadoAvisos(diretorioDados, sp.GetRequiredService<IRelogio>(), RegistradorLogAvisos(sp)));
        services.AddSingleton(new RepositorioHeartbeatAvisos(diretorioDados));
        services.AddSingleton<IDestinoAvisosDono, DestinoAvisosDonoVinculado>();
        services.AddSingleton(sp => new CentralAvisos(
            sp.GetRequiredService<IRelogio>(),
            sp.GetRequiredService<RepositorioEstadoAvisos>(),
            sp.GetRequiredService<IDestinoAvisosDono>(),
            sp.GetRequiredService<ITransporteTelegram>(),
            sp.GetRequiredService<IRepositorioHistorico>(),
            RegistradorLogAvisos(sp),
            sp.GetRequiredService<ISinalPainel>()));
        services.AddSingleton<ICentralAvisos>(sp => sp.GetRequiredService<CentralAvisos>());
        services.AddSingleton(sp => new MotorAvisosTelemetria(
            sp.GetRequiredService<IRelogio>(),
            sp.GetRequiredService<ICentralAvisos>(),
            sp.GetRequiredService<IRepositorioHistorico>(),
            sp.GetRequiredService<RepositorioEstadoAvisos>(),
            sp.GetRequiredService<OpcoesColetaTelemetria>().Limiares,
            () => TimeZoneInfo.Local,
            RegistradorLogAvisos(sp)));
        services.AddSingleton(sp => new CicloVidaAvisos(
            sp.GetRequiredService<IRelogio>(),
            sp.GetRequiredService<RepositorioEstadoAvisos>(),
            sp.GetRequiredService<RepositorioHeartbeatAvisos>(),
            sp.GetRequiredService<ICentralAvisos>()));
        services.AddSingleton(sp => new RelatoriosAvisos(
            sp.GetRequiredService<IRelogio>(),
            sp.GetRequiredService<RepositorioEstadoAvisos>(),
            sp.GetRequiredService<ICentralAvisos>(),
            sp.GetRequiredService<IAnaliticoHistorico>()));
        RegistrarFonteEventosEnergia(services);
        services.AddSingleton<AvaliadorExpiracaoComandos>();
        services.AddSingleton<GerenciadorConfirmacoesCallback>();
        services.AddSingleton<RoteadorComandosTelegram>();
        services.AddSingleton<GerenciadorVinculoTelegram>();
        services.AddSingleton<GatewayTelegram>();
        services.AddSingleton<IResolvedorIdentidadePipe, ResolvedorIdentidadePipeWindows>();
        services.AddSingleton<IFonteAgendamentosPainel>(sp => sp.GetRequiredService<GerenciadorAgendamentosProtegidos>());
        services.AddSingleton<IFonteAplicativosPainel>(sp => sp.GetRequiredService<GerenciadorAplicativosEAgentes>());
        services.AddSingleton(sp => new MontadorPainelServico(
            sp.GetRequiredService<IRelogio>(),
            () => sp.GetRequiredService<IAgregadorTelemetria>().UltimoSnapshot,
            sp.GetRequiredService<IRepositorioHistorico>(),
            sp.GetRequiredService<IAnaliticoHistorico>(),
            sp.GetRequiredService<GerenciadorPerfisEnergia>(),
            sp.GetRequiredService<IFonteAgendamentosPainel>(),
            sp.GetRequiredService<IFonteAplicativosPainel>(),
            () => sp.GetRequiredService<GerenciadorModosEnergia>().ObterEstadoAtual(),
            sp.GetRequiredService<IControleTela>(),
            sp.GetRequiredService<IControleEnergia>(),
            sp.GetRequiredService<GerenciadorAcoesEnergia>(),
            registrarLog: RegistradorLogPainel(sp)));
        services.AddSingleton(sp => new ProcessadorAcoesPainel(
            sp.GetRequiredService<IRelogio>(),
            sp.GetRequiredService<GerenciadorAcoesEnergia>(),
            sp.GetRequiredService<GerenciadorPerfisEnergia>(),
            sp.GetRequiredService<IFonteAgendamentosPainel>(),
            sp.GetRequiredService<IFonteAplicativosPainel>(),
            sp.GetRequiredService<IControleTela>(),
            () => sp.GetRequiredService<GerenciadorModosEnergia>().ObterEstadoAtual().ModoAutonomoAtivo));
        services.AddSingleton<IDespachanteRequisicoesPainel, DespachanteRequisicoesPainel>();
        services.AddSingleton(sp => new ServidorIpcNamedPipe(
            sp.GetRequiredService<OpcoesIpcServidor>(),
            sp.GetRequiredService<IRelogio>(),
            sp.GetRequiredService<IResolvedorIdentidadePipe>(),
            sp.GetRequiredService<ILogger<ServidorIpcNamedPipe>>(),
            sp.GetRequiredService<IEnviadorComandosSessaoIpc>(),
            sp.GetRequiredService<IRegistroCanalSessaoIpc>(),
            sp.GetRequiredService<IDespachanteRequisicoesPainel>()));
        services.AddHostedService<NotebookBotWorker>();
        services.AddHostedService<TelegramPollingWorker>();
        services.AddHostedService<ColetorTelemetriaWorker>();
        services.AddHostedService<AmostradorHistoricoWorker>();
        services.AddHostedService<MonitorModosEnergiaWorker>();
        services.AddHostedService<MonitorAplicativosAgentesWorker>();
        services.AddHostedService<MonitorAutomacoesWorker>();
        services.AddHostedService<CicloVidaAvisosWorker>();
        services.AddHostedService<EventosEnergiaAvisosWorker>();

        return services;
    }

    /// <summary>
    /// Eventos de energia (avisos 4 e 5): no serviço Windows o lifetime recebe o PBT do SCM; em console não há fonte.
    /// </summary>
    private static void RegistrarFonteEventosEnergia(IServiceCollection services)
    {
        if (OperatingSystem.IsWindows() && !Environment.UserInteractive)
        {
            services.AddSingleton<LifetimeServicoComEnergia>();
            services.Replace(ServiceDescriptor.Singleton<IHostLifetime>(sp => sp.GetRequiredService<LifetimeServicoComEnergia>()));
            services.AddSingleton<IFonteEventosEnergiaSistema>(sp => sp.GetRequiredService<LifetimeServicoComEnergia>());
        }
        else
        {
            services.AddSingleton<IFonteEventosEnergiaSistema, FonteEventosEnergiaNula>();
        }
    }

    /// <summary>Avisos de energia no momento da execução real (contagem concluída): encerramento limpo primeiro, depois avisos 2/3 e 26.</summary>
    private static async Task AvisarExecucaoEnergiaAsync(IServiceProvider sp, ContagemEnergiaPendente contagem, CancellationToken cancellationToken)
    {
        // Marcador de encerramento limpo antes do desligar/reiniciar pedido pelo próprio bot (D4 item 6).
        sp.GetRequiredService<CicloVidaAvisos>().MarcarEncerramentoLimpo();
        await sp.GetRequiredService<CicloVidaAvisos>().NotificarContagemExecutadaAsync(contagem, cancellationToken).ConfigureAwait(false);
        await sp.GetRequiredService<RelatoriosAvisos>().EmitirResumoAoDesligarAsync(contagem.Resumo, cancellationToken).ConfigureAwait(false);
    }

    private static Action<string>? RegistradorLogPainel(IServiceProvider sp)
    {
        var logger = sp.GetService<ILoggerFactory>()?.CreateLogger("NotebookBot.Service.Painel");
        return logger is null ? null : mensagem => logger.LogWarning("{Mensagem}", mensagem);
    }

    private static Action<string>? RegistradorLogAvisos(IServiceProvider sp)
    {
        var logger = sp.GetService<ILoggerFactory>()?.CreateLogger("NotebookBot.Service.Avisos");
        return logger is null ? null : mensagem => logger.LogWarning("{Mensagem}", mensagem);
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
