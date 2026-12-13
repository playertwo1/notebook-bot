using NotebookBot.Core;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Painel;

namespace NotebookBot.Tray.Painel;

/// <summary>
/// Fonte sintética para o modo de captura de telas e para demonstração. Os dados são fictícios; não há
/// conexão IPC nem comando real. Nenhuma ação é enviada ao serviço.
/// </summary>
public sealed class FontePainelDemonstracao : IClientePainelBandeja
{
    private readonly IRelogio _relogio;
    private readonly bool _simularSemContato;

    public FontePainelDemonstracao(IRelogio relogio, bool simularSemContato = false)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _simularSemContato = simularSemContato;
    }

    public event Action? PainelInvalidado;

    public void SimularInvalidacao() => PainelInvalidado?.Invoke();

    public Task<PainelServicoIpc> ObterPainelAsync(CancellationToken cancellationToken) =>
        _simularSemContato
            ? throw new PainelIndisponivelException("Notebook de demonstração sem contato.")
            : Task.FromResult(Construir());

    public Task<ResultadoAcaoPainelIpc> ExecutarAcaoAsync(SolicitacaoAcaoPainelIpc solicitacao, CancellationToken cancellationToken) =>
        Task.FromResult(new ResultadoAcaoPainelIpc(
            solicitacao.IdSolicitacao,
            false,
            "Demonstração: nenhum comando foi enviado ao notebook."));

    private PainelServicoIpc Construir()
    {
        var agora = _relogio.AgoraUtc;
        return new PainelServicoIpc(
            Versao: ContratoPainel.Versao,
            GeradoEmUtc: agora,
            NomeDispositivo: "Notebook de demonstração",
            EstadoIcone: EstadoIconeBandeja.Conectado,
            ResumoEstadoPtBr: "Online · dados de demonstração",
            PerfilAtivoPtBr: "Equilibrado",
            ModoAutonomoAtivo: false,
            TelaApagada: false,
            EstadoTampaPtBr: "Aberta",
            Indicadores: Indicadores(),
            SeriesUltimaHora: Series(agora),
            Perfis:
            [
                new PerfilPainel("economico", "Econômico", "Autonomia máxima, brilho reduzido", false),
                new PerfilPainel("equilibrado", "Equilibrado", "Adapta consumo à tomada e bateria", true),
                new PerfilPainel("desempenho", "Desempenho", "Prioriza CPU e compilações", false),
                new PerfilPainel("modo-ia", "Modo IA", "Agentes ativos com tela apagada", false),
            ],
            Agendamentos:
            [
                new AgendamentoPainel("agendamento-1", "Reinício protegido de demonstração", agora.AddHours(6), "Agendado", true),
            ],
            AvisosRecentes:
            [
                new AvisoRecentePainel(agora.AddMinutes(-12), 1, "Temperatura normalizada", SeveridadeAviso.Informativo, "Valor de demonstração voltou ao normal."),
                new AvisoRecentePainel(agora.AddMinutes(-47), 2, "Bateria abaixo de 20%", SeveridadeAviso.Atencao, "Aviso de demonstração."),
                new AvisoRecentePainel(agora.AddHours(-3), 3, "Temperatura elevada", SeveridadeAviso.Critico, "Alerta crítico de demonstração."),
            ],
            Aplicativos:
            [
                new AplicativoPainel("app-1", "Aplicativo exemplo 1", "Em execução", true, false, true),
                new AplicativoPainel("app-2", "Aplicativo exemplo 2", "Fechado", false, true, false),
                new AplicativoPainel("app-3", "Aplicativo exemplo 3", "Em execução", false, false, true),
            ],
            Agentes:
            [
                new AgentePainel("agente-1", "Agente exemplo 1", "Ativo · 2h 18m", "Cota de demonstração"),
                new AgentePainel("agente-2", "Agente exemplo 2", "Aguardando aprovação", null),
            ],
            ContagemEmAndamento: new ContagemEnergiaPainel("Reinício", agora.AddSeconds(30)));
    }

    private static IReadOnlyList<IndicadorPainel> Indicadores() =>
    [
        new(ContratoPainel.ChaveCpu, "CPU", 24, "%", OrigemValor.Medido, null),
        new(ContratoPainel.ChaveCpuTemperatura, "Temperatura da CPU", 54, "°C", OrigemValor.Medido, null),
        new(ContratoPainel.ChaveCpuFrequencia, "Frequência da CPU", 3.2, "GHz", OrigemValor.Medido, null),
        new(ContratoPainel.ChaveRam, "RAM", 46, "%", OrigemValor.Medido, null),
        new(ContratoPainel.ChaveRamUsadaGb, "RAM usada", 14.7, "GB", OrigemValor.Medido, null),
        new(ContratoPainel.ChaveRamTotalGb, "RAM total", 32.0, "GB", OrigemValor.Medido, null),
        new(ContratoPainel.ChaveGpu, "GPU integrada", 8, "%", OrigemValor.Estimado, "Estimativa de demonstração"),
        new(ContratoPainel.ChaveGpuTemperatura, "Temperatura da GPU", null, "°C", OrigemValor.Indisponivel, "Sensor não reportado"),
        new(ContratoPainel.ChaveBateria, "Bateria", 82, "%", OrigemValor.Medido, null),
        new(ContratoPainel.ChaveBateriaSaude, "Saúde da bateria", 96, "%", OrigemValor.Estimado, null),
        new(ContratoPainel.ChaveBateriaCiclos, "Ciclos de carga", 148, "", OrigemValor.Medido, null),
        new(ContratoPainel.ChaveAutonomia, "Autonomia estimada", 375, "min", OrigemValor.Estimado, null),
        new(ContratoPainel.ChavePotencia, "Potência atual", 11.4, "W", OrigemValor.Estimado, null),
        new(ContratoPainel.ChaveSsdLivre, "SSD livre", 39, "%", OrigemValor.Medido, null),
        new(ContratoPainel.ChaveSsdLivreGb, "SSD livre (GB)", 390, "GB", OrigemValor.Medido, null),
        new(ContratoPainel.ChaveConsumoHojeKwh, "Consumo de hoje", 1.42, "kWh", OrigemValor.Estimado, null),
        new(ContratoPainel.ChaveCustoHoje, "Custo estimado de hoje", 1.18, "R$", OrigemValor.Estimado, "Tarifa de demonstração"),
    ];

    private static IReadOnlyList<SeriePainel> Series(DateTimeOffset agora)
    {
        return
        [
            Serie(MetricaHistorico.CpuPercentual, "CPU", "%", agora, i => 30 + 18 * Math.Sin(i * 0.31), 30),
            Serie(MetricaHistorico.RamPercentual, "RAM", "%", agora, i => 44 + 4 * Math.Sin(i * 0.17), -1),
            Serie(MetricaHistorico.GpuPercentual, "GPU", "%", agora, i => 10 + 8 * Math.Sin(i * 0.5), -1),
            Serie(MetricaHistorico.TemperaturaMaximaCelsius, "Temperatura máxima", "°C", agora, i => 56 + 6 * Math.Sin(i * 0.23), -1),
            Serie(MetricaHistorico.PotenciaWatts, "Potência", "W", agora, i => 12 + 3 * Math.Sin(i * 0.4), -1),
            Serie(MetricaHistorico.BateriaPercentual, "Bateria", "%", agora, i => 90 - i * 0.12, -1),
        ];
    }

    private static SeriePainel Serie(
        MetricaHistorico metrica,
        string nome,
        string unidade,
        DateTimeOffset agora,
        Func<int, double> valor,
        int indiceLacuna)
    {
        const int pontos = 60;
        var lista = new List<PontoSeriePainel>(pontos);
        for (var i = 0; i < pontos; i++)
        {
            double? v = i == indiceLacuna ? null : valor(i);
            lista.Add(new PontoSeriePainel(agora.AddMinutes(i - pontos), v));
        }

        return new SeriePainel(metrica, nome, unidade, lista);
    }
}
