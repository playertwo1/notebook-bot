namespace NotebookBot.Core.Automacoes;

public enum EstadoAtividade { Ociosa = 0, Ativa = 1, Desconhecida = 2 }
public enum TipoAtividade { Agente = 1, Compilacao = 2, Download = 3 }

public sealed record ItemAtividade(TipoAtividade Tipo, string DescricaoPtBr);

public sealed record RelatorioAtividade(
    EstadoAtividade Estado,                 // Ativa se houver item; Desconhecida se alguma fonte obrigatória falhou e não há item; Ociosa só com todas as fontes ok e nenhum item
    IReadOnlyList<ItemAtividade> Itens,
    IReadOnlyList<string> FontesIndisponiveisPtBr,  // ex.: "sessão do usuário indisponível"
    IReadOnlyList<string> NaoVerificaveisPtBr,      // sempre contém "arquivos não salvos"
    bool AgentesEmExecucao,                 // true se algum processo dos 6 agentes de D1 está vivo
    bool? AgentesConfirmadamenteEncerrados, // true só com listagem da sessão ok e nenhum agente vivo; null se desconhecido
    int? SegundosOciosoSessao,              // null se indisponível
    DateTimeOffset AvaliadoEmUtc);

public interface IDetectorAtividade
{
    Task<RelatorioAtividade> AvaliarAsync(CancellationToken cancellationToken = default);
}
