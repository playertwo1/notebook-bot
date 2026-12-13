using NotebookBot.Core.Historico;

namespace NotebookBot.Core.Painel;

/// <summary>
/// Contrato N8 entre o serviço e a bandeja WPF (decisões N8.1). A bandeja nunca lê arquivos do serviço:
/// tudo o que a interface mostra vem de <see cref="PainelServicoIpc"/> e toda ação passa por
/// <see cref="SolicitacaoAcaoPainelIpc"/> no IPC autenticado.
/// </summary>
public static class ContratoPainel
{
    public const int Versao = 1;

    /// <summary>Solicitação de ação mais antiga que isto é recusada (D20).</summary>
    public static readonly TimeSpan ValidadeSolicitacao = TimeSpan.FromSeconds(60);

    /// <summary>Pontos por série enviados à bandeja (última hora, um por minuto no máximo).</summary>
    public const int MaximoPontosSerie = 60;

    /// <summary>Quantidade máxima de avisos recentes no painel.</summary>
    public const int MaximoAvisosRecentes = 20;

    // Chaves fixas de IndicadorPainel. Indicador sem leitura vem com Valor nulo e Origem Indisponivel, nunca 0.
    public const string ChaveCpu = "cpu_percentual";
    public const string ChaveCpuTemperatura = "cpu_temperatura";
    public const string ChaveCpuFrequencia = "cpu_frequencia_ghz";
    public const string ChaveRam = "ram_percentual";
    public const string ChaveRamUsadaGb = "ram_usada_gb";
    public const string ChaveRamTotalGb = "ram_total_gb";
    public const string ChaveGpu = "gpu_percentual";
    public const string ChaveGpuTemperatura = "gpu_temperatura";
    public const string ChaveBateria = "bateria_percentual";
    public const string ChaveBateriaSaude = "bateria_saude_percentual";
    public const string ChaveBateriaCiclos = "bateria_ciclos";
    public const string ChaveAutonomia = "autonomia_min";
    public const string ChavePotencia = "potencia_w";
    public const string ChaveSsdLivre = "ssd_livre_percentual";
    public const string ChaveSsdLivreGb = "ssd_livre_gb";
    public const string ChaveConsumoHojeKwh = "consumo_hoje_kwh";
    public const string ChaveCustoHoje = "custo_hoje_reais";
}

/// <summary>Estado visual do ícone da bandeja (prancha 05, D24).</summary>
public enum EstadoIconeBandeja
{
    SemContato = 0,
    Conectado = 1,
    ModoAutonomo = 2,
    Alerta = 3
}

public sealed record IndicadorPainel(
    string Chave,
    string NomePtBr,
    double? Valor,
    string Unidade,
    OrigemValor Origem,
    string? DetalhePtBr);

public sealed record PontoSeriePainel(DateTimeOffset InstanteUtc, double? Valor);

public sealed record SeriePainel(
    MetricaHistorico Metrica,
    string NomePtBr,
    string Unidade,
    IReadOnlyList<PontoSeriePainel> Pontos);

public sealed record PerfilPainel(string Id, string NomePtBr, string DescricaoPtBr, bool Ativo);

public sealed record AgendamentoPainel(
    string Id,
    string DescricaoPtBr,
    DateTimeOffset? ProximaExecucaoUtc,
    string EstadoPtBr,
    bool Cancelavel);

public sealed record AvisoRecentePainel(
    DateTimeOffset OcorridoEmUtc,
    int NumeroD4,
    string NomePtBr,
    SeveridadeAviso Severidade,
    string MensagemPtBr);

public sealed record AplicativoPainel(
    string Id,
    string NomePtBr,
    string EstadoPtBr,
    bool Favorito,
    bool PodeAbrir,
    bool PodeFechar);

public sealed record AgentePainel(string Id, string NomePtBr, string EstadoPtBr, string? CotaPtBr);

public sealed record ContagemEnergiaPainel(string AcaoPtBr, DateTimeOffset ExecutaEmUtc);

/// <summary>Fotografia única e versionada do serviço para a bandeja (decisão N8.1 item 3).</summary>
public sealed record PainelServicoIpc(
    int Versao,
    DateTimeOffset GeradoEmUtc,
    string NomeDispositivo,
    EstadoIconeBandeja EstadoIcone,
    string ResumoEstadoPtBr,
    string PerfilAtivoPtBr,
    bool ModoAutonomoAtivo,
    bool TelaApagada,
    string EstadoTampaPtBr,
    IReadOnlyList<IndicadorPainel> Indicadores,
    IReadOnlyList<SeriePainel> SeriesUltimaHora,
    IReadOnlyList<PerfilPainel> Perfis,
    IReadOnlyList<AgendamentoPainel> Agendamentos,
    IReadOnlyList<AvisoRecentePainel> AvisosRecentes,
    IReadOnlyList<AplicativoPainel> Aplicativos,
    IReadOnlyList<AgentePainel> Agentes,
    ContagemEnergiaPainel? ContagemEmAndamento);

public enum AcaoPainel
{
    ApagarTela = 1,
    AplicarPerfil = 2,
    CancelarAgendamento = 3,
    IniciarDesligamento = 4,
    IniciarReinicio = 5,
    IniciarHibernacao = 6,
    IniciarSuspensao = 7,
    CancelarContagem = 8,
    AbrirAplicativo = 9,
    FecharAplicativo = 10
}

/// <summary>
/// Ação pedida pela janela. Desligar, reiniciar, hibernar, suspender e fechar aplicativo exigem
/// <see cref="ConfirmadoLocalmente"/> verdadeiro (diálogo de confirmação na janela); as de energia usam a
/// contagem cancelável de 30 s do serviço. <see cref="Argumento"/> carrega o id do perfil, do agendamento ou do app.
/// </summary>
public sealed record SolicitacaoAcaoPainelIpc(
    Guid IdSolicitacao,
    AcaoPainel Acao,
    string? Argumento,
    bool ConfirmadoLocalmente,
    DateTimeOffset SolicitadoEmUtc);

public sealed record ResultadoAcaoPainelIpc(Guid IdSolicitacao, bool Sucesso, string MensagemPtBr);

/// <summary>
/// Sinal, dentro do serviço, de que algo relevante para os painéis mudou (aviso de atenção ou crítico, perfil,
/// agendamento, contagem de energia, tela, tampa). Produtores chamam <see cref="Sinalizar"/>; o servidor IPC
/// repassa <c>PainelInvalidado</c> à bandeja e o painel fixado do Telegram se reedita. Nunca é disparado por timer.
/// </summary>
public interface ISinalPainel
{
    event Action<string>? Sinalizado;

    void Sinalizar(string motivoPtBr);
}

public sealed class SinalPainel : ISinalPainel
{
    public event Action<string>? Sinalizado;

    public void Sinalizar(string motivoPtBr)
    {
        var assinantes = Sinalizado;
        if (assinantes is null)
        {
            return;
        }

        // Um assinante com falha não impede os demais nem o produtor.
        foreach (var assinante in assinantes.GetInvocationList().Cast<Action<string>>())
        {
            try
            {
                assinante(motivoPtBr);
            }
            catch (Exception)
            {
            }
        }
    }
}

/// <summary>
/// O que a interface WPF consome. Implementado pelo cliente IPC real da bandeja e por fontes falsas nos testes
/// e no modo de demonstração. <see cref="PainelInvalidado"/> é disparado quando o serviço avisa que algo
/// relevante mudou; a interface só busca de novo se estiver visível (D3, D19).
/// </summary>
public interface IClientePainelBandeja
{
    Task<PainelServicoIpc> ObterPainelAsync(CancellationToken cancellationToken);

    Task<ResultadoAcaoPainelIpc> ExecutarAcaoAsync(SolicitacaoAcaoPainelIpc solicitacao, CancellationToken cancellationToken);

    event Action? PainelInvalidado;
}
