namespace NotebookBot.Core.Automacoes;

/// <summary>
/// Contratos compartilhados do detector de atividade (N6.2). A semântica de <see cref="RelatorioAtividade"/>
/// é normativa: Ativa se houver item; Desconhecida se alguma fonte obrigatória falhou e não há item;
/// Ociosa só com todas as fontes ok e nenhum item.
/// </summary>
public enum EstadoAtividade
{
    Ociosa = 0,
    Ativa = 1,
    Desconhecida = 2
}

public enum TipoAtividade
{
    Agente = 1,
    Compilacao = 2,
    Download = 3
}

public sealed record ItemAtividade(TipoAtividade Tipo, string DescricaoPtBr);

public sealed record RelatorioAtividade(
    EstadoAtividade Estado,
    IReadOnlyList<ItemAtividade> Itens,
    IReadOnlyList<string> FontesIndisponiveisPtBr,
    IReadOnlyList<string> NaoVerificaveisPtBr,
    bool AgentesEmExecucao,
    bool? AgentesConfirmadamenteEncerrados,
    int? SegundosOciosoSessao,
    DateTimeOffset AvaliadoEmUtc);

public interface IDetectorAtividade
{
    Task<RelatorioAtividade> AvaliarAsync(CancellationToken cancellationToken = default);
}
