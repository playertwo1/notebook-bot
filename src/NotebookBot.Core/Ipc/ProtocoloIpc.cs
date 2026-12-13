namespace NotebookBot.Core.Ipc;

/// <summary>
/// Constantes e validações do protocolo IPC local versionado (N1.1, D13).
/// </summary>
public static class ProtocoloIpc
{
    public const int VersaoAtual = 1;
    public const int VersaoMinimaSuportada = 1;
    public const string NomePipePadrao = "NotebookBot.Ipc";
    public const string ServidorLocalObrigatorio = ".";
    public const int TamanhoMinimoMensagemBytes = 1024;
    public const int TamanhoMaximoMensagemPadraoBytes = 64 * 1024;
    public const int TamanhoMaximoPermitidoBytes = 1024 * 1024;
    public const int TamanhoMaximoTextoSeguro = 512;

    public static bool EhVersaoCompativel(int versao)
    {
        return versao >= VersaoMinimaSuportada && versao <= VersaoAtual;
    }

    public static string ValidarNomePipe(string? nomePipe)
    {
        if (string.IsNullOrWhiteSpace(nomePipe))
        {
            throw new InvalidOperationException("O nome do Named Pipe IPC não pode estar vazio.");
        }

        var normalizado = nomePipe.Trim();
        if (normalizado.Contains('\\') || normalizado.Contains('/') || normalizado.Contains("..", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("O nome do Named Pipe IPC contém caracteres de caminho não permitidos.");
        }

        return normalizado;
    }

    public static int ValidarTamanhoMaximoMensagem(int tamanhoMaximoBytes)
    {
        if (tamanhoMaximoBytes < TamanhoMinimoMensagemBytes || tamanhoMaximoBytes > TamanhoMaximoPermitidoBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(tamanhoMaximoBytes),
                $"O tamanho máximo da mensagem IPC deve ficar entre {TamanhoMinimoMensagemBytes} e {TamanhoMaximoPermitidoBytes} bytes.");
        }

        return tamanhoMaximoBytes;
    }
}

/// <summary>
/// Política de timeouts curtos para conexão, handshake e operações IPC locais (D13).
/// </summary>
public sealed record PoliticaTimeoutIpc
{
    public static readonly PoliticaTimeoutIpc Padrao = new(
        TimeoutConexao: TimeSpan.FromSeconds(3),
        TimeoutHandshake: TimeSpan.FromSeconds(3),
        TimeoutLeituraEscrita: TimeSpan.FromSeconds(5),
        IntervaloPing: TimeSpan.FromSeconds(15));

    public PoliticaTimeoutIpc(
        TimeSpan TimeoutConexao,
        TimeSpan TimeoutHandshake,
        TimeSpan TimeoutLeituraEscrita,
        TimeSpan IntervaloPing)
    {
        if (TimeoutConexao <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(TimeoutConexao), "O timeout de conexão deve ser positivo.");
        }

        if (TimeoutHandshake <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(TimeoutHandshake), "O timeout de handshake deve ser positivo.");
        }

        if (TimeoutLeituraEscrita <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(TimeoutLeituraEscrita), "O timeout de leitura e escrita deve ser positivo.");
        }

        if (IntervaloPing <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(IntervaloPing), "O intervalo de ping deve ser positivo.");
        }

        this.TimeoutConexao = TimeoutConexao;
        this.TimeoutHandshake = TimeoutHandshake;
        this.TimeoutLeituraEscrita = TimeoutLeituraEscrita;
        this.IntervaloPing = IntervaloPing;
    }

    public TimeSpan TimeoutConexao { get; }
    public TimeSpan TimeoutHandshake { get; }
    public TimeSpan TimeoutLeituraEscrita { get; }
    public TimeSpan IntervaloPing { get; }
}

/// <summary>
/// Política determinística de backoff exponencial para reconexão da bandeja ao serviço (D13).
/// </summary>
public sealed record PoliticaReconexaoIpc
{
    public static readonly PoliticaReconexaoIpc Padrao = new(
        AtrasoInicial: TimeSpan.FromMilliseconds(250),
        AtrasoMaximo: TimeSpan.FromSeconds(10),
        FatorBackoff: 2.0);

    public PoliticaReconexaoIpc(
        TimeSpan AtrasoInicial,
        TimeSpan AtrasoMaximo,
        double FatorBackoff)
    {
        if (AtrasoInicial <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(AtrasoInicial), "O atraso inicial de reconexão deve ser positivo.");
        }

        if (AtrasoMaximo < AtrasoInicial)
        {
            throw new ArgumentOutOfRangeException(nameof(AtrasoMaximo), "O atraso máximo deve ser maior ou igual ao atraso inicial.");
        }

        if (double.IsNaN(FatorBackoff) || double.IsInfinity(FatorBackoff) || FatorBackoff < 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(FatorBackoff), "O fator de backoff deve ser maior ou igual a 1,0.");
        }

        this.AtrasoInicial = AtrasoInicial;
        this.AtrasoMaximo = AtrasoMaximo;
        this.FatorBackoff = FatorBackoff;
    }

    public TimeSpan AtrasoInicial { get; }
    public TimeSpan AtrasoMaximo { get; }
    public double FatorBackoff { get; }

    public TimeSpan CalcularAtraso(int tentativa)
    {
        if (tentativa <= 1)
        {
            return AtrasoInicial;
        }

        var expoente = Math.Min(tentativa - 1, 30);
        var multiplicador = Math.Pow(FatorBackoff, expoente);
        var milissegundos = AtrasoInicial.TotalMilliseconds * multiplicador;

        if (double.IsNaN(milissegundos) || double.IsInfinity(milissegundos) || milissegundos >= AtrasoMaximo.TotalMilliseconds)
        {
            return AtrasoMaximo;
        }

        return TimeSpan.FromMilliseconds(milissegundos);
    }
}
