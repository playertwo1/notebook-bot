using NotebookBot.Core;

namespace NotebookBot.Service;

public enum TipoInicializacaoServicoWindows
{
    AutomaticaPreLogin = 1
}

public enum AcaoRecuperacaoFalhaServico
{
    ReiniciarServico = 1
}

public sealed record PassoRecuperacaoFalha(
    int OrdemFalha,
    AcaoRecuperacaoFalhaServico Acao,
    TimeSpan Atraso);

public sealed record PoliticaRecuperacaoServicoWindows(
    TimeSpan PeriodoReset,
    bool AplicarEmFalhasNaoCrash,
    IReadOnlyList<PassoRecuperacaoFalha> Passos);

public sealed record EspecificacaoComandosScServico(
    string ComandoCriacao,
    string ComandoDescricao,
    string ComandoRecuperacao,
    string ComandoFlagFalha,
    string ComandoRemocao);

/// <summary>
/// Definição declarativa de instalação, início pré-login e recuperação após falha do Windows Service (N1.2, D13, D21).
/// Não executa comandos nem altera o Service Control Manager do host.
/// </summary>
public sealed record ConfiguracaoInstalacaoServicoWindows
{
    public string NomeServico { get; init; } = IdentidadeProduto.NomeServicoWindows;
    public string NomeExibicao { get; init; } = IdentidadeProduto.NomeProduto;
    public string Descricao { get; init; } =
        "Serviço local do Notebook Bot ativo antes do login e com sessão bloqueada, com IPC local autenticado.";
    public TipoInicializacaoServicoWindows TipoInicializacao { get; init; } = TipoInicializacaoServicoWindows.AutomaticaPreLogin;
    public string ContaExecucao { get; init; } = "LocalSystem";
    public bool OperacaoPreLogin { get; init; } = true;
    public bool AtivoComSessaoBloqueada { get; init; } = true;

    public PoliticaRecuperacaoServicoWindows PoliticaRecuperacao { get; init; } = new(
        PeriodoReset: TimeSpan.FromDays(1),
        AplicarEmFalhasNaoCrash: true,
        Passos:
        [
            new PassoRecuperacaoFalha(1, AcaoRecuperacaoFalhaServico.ReiniciarServico, TimeSpan.FromSeconds(5)),
            new PassoRecuperacaoFalha(2, AcaoRecuperacaoFalhaServico.ReiniciarServico, TimeSpan.FromSeconds(15)),
            new PassoRecuperacaoFalha(3, AcaoRecuperacaoFalhaServico.ReiniciarServico, TimeSpan.FromSeconds(60))
        ]);

    public static ConfiguracaoInstalacaoServicoWindows Padrao { get; } = new();

    public EspecificacaoComandosScServico GerarEspecificacaoComandosSc(string caminhoExecutavel)
    {
        if (string.IsNullOrWhiteSpace(caminhoExecutavel))
        {
            throw new ArgumentException("O caminho do executável do serviço não pode estar vazio.", nameof(caminhoExecutavel));
        }

        var caminho = caminhoExecutavel.Trim();
        if (caminho.Contains('"') || caminho.Contains('\r') || caminho.Contains('\n'))
        {
            throw new ArgumentException("O caminho do executável contém caracteres inválidos.", nameof(caminhoExecutavel));
        }

        var resetSegundos = (int)PoliticaRecuperacao.PeriodoReset.TotalSeconds;
        var acoes = string.Join(
            "/",
            PoliticaRecuperacao.Passos.Select(p => $"restart/{(int)p.Atraso.TotalMilliseconds}"));

        var comandoCriacao =
            $"sc.exe create \"{NomeServico}\" binPath= \"\\\"{caminho}\\\"\" start= auto obj= \"{ContaExecucao}\" DisplayName= \"{NomeExibicao}\"";
        var comandoDescricao =
            $"sc.exe description \"{NomeServico}\" \"{Descricao}\"";
        var comandoRecuperacao =
            $"sc.exe failure \"{NomeServico}\" reset= {resetSegundos} actions= {acoes}";
        var comandoFlagFalha =
            $"sc.exe failureflag \"{NomeServico}\" {(PoliticaRecuperacao.AplicarEmFalhasNaoCrash ? 1 : 0)}";
        var comandoRemocao =
            $"sc.exe delete \"{NomeServico}\"";

        return new EspecificacaoComandosScServico(
            ComandoCriacao: comandoCriacao,
            ComandoDescricao: comandoDescricao,
            ComandoRecuperacao: comandoRecuperacao,
            ComandoFlagFalha: comandoFlagFalha,
            ComandoRemocao: comandoRemocao);
    }
}
