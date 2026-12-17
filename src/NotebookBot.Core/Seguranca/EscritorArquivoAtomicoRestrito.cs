using System.Security.Principal;
using System.Text;

namespace NotebookBot.Core.Seguranca;

/// <summary>
/// Persiste arquivos localmente de forma atômica com ACL NTFS restrita (LocalSystem + criador/proprietário),
/// escrita durável (<see cref="FileOptions.WriteThrough"/> + <see cref="FileStream.Flush(bool)"/>) e limpeza
/// garantida de arquivo temporário em caso de falha ou cancelamento.
/// </summary>
public static class EscritorArquivoAtomicoRestrito
{
    /// <summary>
    /// Grava <paramref name="conteudo"/> em <paramref name="caminhoArquivo"/> de forma atômica e com ACL NTFS restrita.
    /// Não retém referências ao buffer fornecido pelo chamador.
    /// </summary>
    public static void GravarAtomicamente(
        string caminhoArquivo,
        ReadOnlySpan<byte> conteudo,
        SecurityIdentifier? sidCriador = null)
        => ArmazenamentoArquivoJsonAtomico.EscreverBytesAtomicamente(caminhoArquivo, conteudo, sidCriador);

    /// <summary>
    /// Grava <paramref name="conteudoUtf8"/> em UTF-8 (sem BOM) em <paramref name="caminhoArquivo"/>
    /// de forma atômica e com ACL NTFS restrita.
    /// </summary>
    public static void GravarAtomicamente(
        string caminhoArquivo,
        string conteudoUtf8,
        SecurityIdentifier? sidCriador = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoArquivo);
        ArgumentNullException.ThrowIfNull(conteudoUtf8);

        var bytes = Encoding.UTF8.GetBytes(conteudoUtf8);
        ArmazenamentoArquivoJsonAtomico.EscreverBytesAtomicamente(caminhoArquivo, bytes.AsSpan(), sidCriador);
    }

    /// <summary>
    /// Grava <paramref name="conteudo"/> em <paramref name="caminhoArquivo"/> de forma assíncrona, atômica
    /// e com ACL NTFS restrita. Não retém referências ao buffer fornecido pelo chamador.
    /// </summary>
    public static Task GravarAtomicamenteAsync(
        string caminhoArquivo,
        ReadOnlyMemory<byte> conteudo,
        SecurityIdentifier? sidCriador = null,
        CancellationToken cancellationToken = default)
        => ArmazenamentoArquivoJsonAtomico.EscreverBytesAtomicamenteAsync(
            caminhoArquivo,
            conteudo,
            sidCriador,
            cancellationToken);

    /// <summary>
    /// Grava <paramref name="conteudoUtf8"/> em UTF-8 (sem BOM) em <paramref name="caminhoArquivo"/>
    /// de forma assíncrona, atômica e com ACL NTFS restrita.
    /// </summary>
    public static Task GravarAtomicamenteAsync(
        string caminhoArquivo,
        string conteudoUtf8,
        SecurityIdentifier? sidCriador = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoArquivo);
        ArgumentNullException.ThrowIfNull(conteudoUtf8);

        var bytes = Encoding.UTF8.GetBytes(conteudoUtf8);
        return ArmazenamentoArquivoJsonAtomico.EscreverBytesAtomicamenteAsync(
            caminhoArquivo,
            bytes.AsMemory(),
            sidCriador,
            cancellationToken);
    }
}
