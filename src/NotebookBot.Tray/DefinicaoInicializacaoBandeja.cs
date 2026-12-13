using NotebookBot.Core;

namespace NotebookBot.Tray;

public sealed record EspecificacaoInicializacaoLogon(
    string ChaveRegistroUsuario,
    string NomeValorRegistro,
    string LinhaComando,
    string ArgumentoInicioSilencioso);

/// <summary>
/// Especificação declarativa de inicialização da bandeja no login do usuário (N1.4, D13, D19).
/// Não grava nem altera o Registro do Windows.
/// </summary>
public sealed record DefinicaoInicializacaoBandeja
{
    public const string ChaveRunUsuarioAtual = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
    public const string NomeValorPadrao = "NotebookBotTray";
    public const string ArgumentoBandejaPadrao = "--bandeja";

    public string NomeAplicativo { get; init; } = IdentidadeProduto.NomeProduto;
    public string ChaveRegistro { get; init; } = ChaveRunUsuarioAtual;
    public string NomeValor { get; init; } = NomeValorPadrao;
    public string ArgumentoInicio { get; init; } = ArgumentoBandejaPadrao;

    public static DefinicaoInicializacaoBandeja Padrao { get; } = new();

    public EspecificacaoInicializacaoLogon GerarEspecificacao(string caminhoExecutavel)
    {
        if (string.IsNullOrWhiteSpace(caminhoExecutavel))
        {
            throw new ArgumentException("O caminho do executável da bandeja não pode estar vazio.", nameof(caminhoExecutavel));
        }

        var caminho = caminhoExecutavel.Trim();
        if (caminho.Contains('"') || caminho.Contains('\r') || caminho.Contains('\n'))
        {
            throw new ArgumentException("O caminho do executável contém caracteres inválidos.", nameof(caminhoExecutavel));
        }

        return new EspecificacaoInicializacaoLogon(
            ChaveRegistroUsuario: ChaveRegistro,
            NomeValorRegistro: NomeValor,
            LinhaComando: $"\"{caminho}\" {ArgumentoInicio}",
            ArgumentoInicioSilencioso: ArgumentoInicio);
    }
}
