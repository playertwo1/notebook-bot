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
    private const int TamanhoBuffer = 4096;

    /// <summary>
    /// Grava <paramref name="conteudo"/> em <paramref name="caminhoArquivo"/> de forma atômica e com ACL NTFS restrita.
    /// Não retém referências ao buffer fornecido pelo chamador.
    /// </summary>
    public static void GravarAtomicamente(
        string caminhoArquivo,
        ReadOnlySpan<byte> conteudo,
        SecurityIdentifier? sidCriador = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoArquivo);

        var caminhoCompleto = Path.GetFullPath(caminhoArquivo);
        GarantirDiretorioPaiRestrito(caminhoCompleto, sidCriador);

        var caminhoTemporario = CriarCaminhoTemporario(caminhoCompleto);
        try
        {
            using (var fluxo = new FileStream(
                caminhoTemporario,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                TamanhoBuffer,
                FileOptions.WriteThrough))
            {
                fluxo.Write(conteudo);
                fluxo.Flush(flushToDisk: true);
            }

            FabricaAclArquivosWindows.AplicarAclArquivoRestrito(caminhoTemporario, sidCriador);
            File.Move(caminhoTemporario, caminhoCompleto, overwrite: true);
            FabricaAclArquivosWindows.AplicarAclArquivoRestrito(caminhoCompleto, sidCriador);
        }
        finally
        {
            TentarRemoverTemporario(caminhoTemporario);
        }
    }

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
        GravarAtomicamente(caminhoArquivo, bytes.AsSpan(), sidCriador);
    }

    /// <summary>
    /// Grava <paramref name="conteudo"/> em <paramref name="caminhoArquivo"/> de forma assíncrona, atômica
    /// e com ACL NTFS restrita. Não retém referências ao buffer fornecido pelo chamador.
    /// </summary>
    public static async Task GravarAtomicamenteAsync(
        string caminhoArquivo,
        ReadOnlyMemory<byte> conteudo,
        SecurityIdentifier? sidCriador = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoArquivo);
        cancellationToken.ThrowIfCancellationRequested();

        var caminhoCompleto = Path.GetFullPath(caminhoArquivo);
        GarantirDiretorioPaiRestrito(caminhoCompleto, sidCriador);

        var caminhoTemporario = CriarCaminhoTemporario(caminhoCompleto);
        try
        {
            await using (var fluxo = new FileStream(
                caminhoTemporario,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                TamanhoBuffer,
                FileOptions.WriteThrough | FileOptions.Asynchronous))
            {
                await fluxo.WriteAsync(conteudo, cancellationToken).ConfigureAwait(false);
                await fluxo.FlushAsync(cancellationToken).ConfigureAwait(false);
                fluxo.Flush(flushToDisk: true);
            }

            FabricaAclArquivosWindows.AplicarAclArquivoRestrito(caminhoTemporario, sidCriador);
            File.Move(caminhoTemporario, caminhoCompleto, overwrite: true);
            FabricaAclArquivosWindows.AplicarAclArquivoRestrito(caminhoCompleto, sidCriador);
        }
        finally
        {
            TentarRemoverTemporario(caminhoTemporario);
        }
    }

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
        return GravarAtomicamenteAsync(caminhoArquivo, bytes.AsMemory(), sidCriador, cancellationToken);
    }

    private static void GarantirDiretorioPaiRestrito(string caminhoCompleto, SecurityIdentifier? sidCriador)
    {
        var diretorio = Path.GetDirectoryName(caminhoCompleto);
        if (!string.IsNullOrWhiteSpace(diretorio))
        {
            FabricaAclArquivosWindows.GarantirDiretorioRestrito(diretorio, sidCriador);
        }
    }

    private static string CriarCaminhoTemporario(string caminhoCompleto)
        => $"{caminhoCompleto}.{Guid.NewGuid():N}.tmp";

    private static void TentarRemoverTemporario(string caminhoTemporario)
    {
        try
        {
            if (File.Exists(caminhoTemporario))
            {
                File.Delete(caminhoTemporario);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
