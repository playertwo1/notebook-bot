using System.Security.Principal;
using System.Text.Json;

namespace NotebookBot.Core.Seguranca;

/// <summary>
/// Centraliza a persistência atômica em disco para arquivos JSON e binários sensíveis em <c>NotebookBot.Core</c>:
/// garante ACL NTFS restrita no diretório, grava em arquivo temporário com <see cref="FileOptions.WriteThrough"/> e
/// <see cref="FileStream.Flush(bool)"/> (<c>flushToDisk: true</c>), aplica ACL restrita antes e depois de
/// <see cref="File.Move(string, string, bool)"/> e remove temporários residuais em <c>finally</c>.
/// Também oferece limpeza de temporários órfãos e quarentena de arquivos corrompidos.
/// </summary>
public static class ArmazenamentoArquivoJsonAtomico
{
    private const int TamanhoBufferPadrao = 4096;

    /// <summary>
    /// Grava bytes de forma atômica em <paramref name="caminhoArquivo"/> com ACL NTFS restrita e flush em disco.
    /// </summary>
    public static void EscreverBytesAtomicamente(
        string caminhoArquivo,
        ReadOnlySpan<byte> conteudo,
        SecurityIdentifier? sidCriador = null)
        => EscreverBytesAtomicamente(caminhoArquivo, conteudo, sidCriador, OperacoesPersistenciaAtomica.Padrao);

    /// <summary>
    /// Grava bytes de forma assíncrona e atômica em <paramref name="caminhoArquivo"/> com ACL NTFS restrita e flush em disco.
    /// </summary>
    public static Task EscreverBytesAtomicamenteAsync(
        string caminhoArquivo,
        ReadOnlyMemory<byte> conteudo,
        SecurityIdentifier? sidCriador = null,
        CancellationToken cancellationToken = default)
        => EscreverBytesAtomicamenteAsync(caminhoArquivo, conteudo, sidCriador, OperacoesPersistenciaAtomica.Padrao, cancellationToken);

    /// <summary>
    /// Serializa <paramref name="valor"/> em JSON UTF-8 e grava de forma atômica em <paramref name="caminhoArquivo"/>.
    /// </summary>
    public static void EscreverJsonAtomicamente<T>(
        string caminhoArquivo,
        T valor,
        JsonSerializerOptions? opcoesJson = null,
        SecurityIdentifier? sidCriador = null)
    {
        ArgumentNullException.ThrowIfNull(valor);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(valor, opcoesJson);
        EscreverBytesAtomicamente(caminhoArquivo, bytes, sidCriador);
    }

    /// <summary>
    /// Serializa <paramref name="valor"/> em JSON UTF-8 e grava de forma assíncrona e atômica em <paramref name="caminhoArquivo"/>.
    /// </summary>
    public static Task EscreverJsonAtomicamenteAsync<T>(
        string caminhoArquivo,
        T valor,
        JsonSerializerOptions? opcoesJson = null,
        SecurityIdentifier? sidCriador = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoArquivo);
        ArgumentNullException.ThrowIfNull(valor);
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(valor, opcoesJson);
        return EscreverBytesAtomicamenteAsync(caminhoArquivo, bytes, sidCriador, cancellationToken);
    }

    /// <summary>
    /// Remove arquivos temporários órfãos (<c>{nomeArquivo}.*.tmp</c>) deixados no diretório de <paramref name="caminhoArquivo"/>.
    /// </summary>
    public static int LimparTemporariosOrfaos(string caminhoArquivo)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoArquivo);

        var diretorio = Path.GetDirectoryName(caminhoArquivo);
        var nomeArquivo = Path.GetFileName(caminhoArquivo);
        if (string.IsNullOrWhiteSpace(diretorio)
            || string.IsNullOrWhiteSpace(nomeArquivo)
            || !Directory.Exists(diretorio))
        {
            return 0;
        }

        var removidos = 0;
        foreach (var temporario in Directory.EnumerateFiles(diretorio, $"{nomeArquivo}.*.tmp"))
        {
            try
            {
                File.Delete(temporario);
                removidos++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return removidos;
    }

    /// <summary>
    /// Move <paramref name="caminhoArquivo"/> para quarentena com carimbo UTC (<c>{nome}.corrompido-yyyyMMddHHmmss{ext}</c>),
    /// evitando colisões de nome e podando arquivos excedentes quando <paramref name="maximoQuarentenas"/> é informado.
    /// </summary>
    /// <returns>O caminho do arquivo movido para quarentena, ou <see langword="null"/> se o arquivo de origem não existir.</returns>
    public static string? QuarentenarArquivoCorrompido(
        string caminhoArquivo,
        DateTimeOffset instanteUtc,
        int? maximoQuarentenas = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoArquivo);

        if (maximoQuarentenas is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maximoQuarentenas),
                "O limite de retenção de quarentenas deve ser positivo.");
        }

        if (!File.Exists(caminhoArquivo))
        {
            return null;
        }

        var diretorio = Path.GetDirectoryName(caminhoArquivo);
        if (string.IsNullOrWhiteSpace(diretorio))
        {
            diretorio = ".";
        }

        var nomeSemExtensao = Path.GetFileNameWithoutExtension(caminhoArquivo);
        var extensao = Path.GetExtension(caminhoArquivo);
        var utc = instanteUtc.ToUniversalTime();
        var baseNome = $"{nomeSemExtensao}.corrompido-{utc:yyyyMMddHHmmss}";
        var destino = Path.Combine(diretorio, $"{baseNome}{extensao}");
        for (var i = 1; File.Exists(destino); i++)
        {
            destino = Path.Combine(diretorio, $"{baseNome}-{i}{extensao}");
        }

        File.Move(caminhoArquivo, destino);

        if (maximoQuarentenas is { } limite)
        {
            PodarQuarentenas(diretorio, $"{nomeSemExtensao}.corrompido-*{extensao}", limite);
        }

        return destino;
    }

    internal static void EscreverBytesAtomicamente(
        string caminhoArquivo,
        ReadOnlySpan<byte> conteudo,
        SecurityIdentifier? sidCriador,
        OperacoesPersistenciaAtomica operacoes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoArquivo);
        ArgumentNullException.ThrowIfNull(operacoes);

        var caminhoCompleto = Path.GetFullPath(caminhoArquivo);
        var diretorio = Path.GetDirectoryName(caminhoCompleto);
        if (!string.IsNullOrWhiteSpace(diretorio))
        {
            operacoes.GarantirDiretorioRestrito(diretorio, sidCriador);
        }

        var caminhoTemporario = $"{caminhoCompleto}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fluxo = new FileStream(
                caminhoTemporario,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                TamanhoBufferPadrao,
                FileOptions.WriteThrough))
            {
                operacoes.EscreverFluxo(fluxo, conteudo);
                fluxo.Flush(flushToDisk: true);
            }

            operacoes.AplicarAclArquivoRestrito(caminhoTemporario, sidCriador);
            operacoes.MoverArquivo(caminhoTemporario, caminhoCompleto);
            operacoes.AplicarAclArquivoRestrito(caminhoCompleto, sidCriador);
        }
        finally
        {
            TentarExcluirTemporario(caminhoTemporario);
        }
    }

    internal static async Task EscreverBytesAtomicamenteAsync(
        string caminhoArquivo,
        ReadOnlyMemory<byte> conteudo,
        SecurityIdentifier? sidCriador,
        OperacoesPersistenciaAtomica operacoes,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoArquivo);
        ArgumentNullException.ThrowIfNull(operacoes);
        cancellationToken.ThrowIfCancellationRequested();

        var caminhoCompleto = Path.GetFullPath(caminhoArquivo);
        var diretorio = Path.GetDirectoryName(caminhoCompleto);
        if (!string.IsNullOrWhiteSpace(diretorio))
        {
            operacoes.GarantirDiretorioRestrito(diretorio, sidCriador);
        }

        var caminhoTemporario = $"{caminhoCompleto}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var fluxo = new FileStream(
                caminhoTemporario,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                TamanhoBufferPadrao,
                FileOptions.WriteThrough | FileOptions.Asynchronous))
            {
                await operacoes.EscreverFluxoAsync(fluxo, conteudo, cancellationToken).ConfigureAwait(false);
                await fluxo.FlushAsync(cancellationToken).ConfigureAwait(false);
                fluxo.Flush(flushToDisk: true);
            }

            operacoes.AplicarAclArquivoRestrito(caminhoTemporario, sidCriador);
            operacoes.MoverArquivo(caminhoTemporario, caminhoCompleto);
            operacoes.AplicarAclArquivoRestrito(caminhoCompleto, sidCriador);
        }
        finally
        {
            TentarExcluirTemporario(caminhoTemporario);
        }
    }

    private static void PodarQuarentenas(string diretorio, string padraoBusca, int maximoQuarentenas)
    {
        var arquivos = Directory.EnumerateFiles(diretorio, padraoBusca)
            .Select(f => new FileInfo(f))
            .OrderByDescending(f => f.CreationTimeUtc)
            .ThenByDescending(f => f.Name, StringComparer.Ordinal)
            .Skip(maximoQuarentenas);

        foreach (var antigo in arquivos)
        {
            try
            {
                antigo.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static void TentarExcluirTemporario(string caminhoTemporario)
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

    internal delegate void EscreverFluxoDelegate(FileStream fluxo, ReadOnlySpan<byte> conteudo);

    internal delegate void AcaoAclDelegate(string caminho, SecurityIdentifier? sidCriador);

    internal sealed record OperacoesPersistenciaAtomica(
        AcaoAclDelegate GarantirDiretorioRestrito,
        AcaoAclDelegate AplicarAclArquivoRestrito,
        Action<string, string> MoverArquivo,
        EscreverFluxoDelegate EscreverFluxo,
        Func<FileStream, ReadOnlyMemory<byte>, CancellationToken, ValueTask> EscreverFluxoAsync)
    {
        public static OperacoesPersistenciaAtomica Padrao { get; } = new(
            FabricaAclArquivosWindows.GarantirDiretorioRestrito,
            FabricaAclArquivosWindows.AplicarAclArquivoRestrito,
            static (origem, destino) => File.Move(origem, destino, overwrite: true),
            static (fluxo, dados) => fluxo.Write(dados),
            static (fluxo, dados, ct) => fluxo.WriteAsync(dados, ct));
    }
}
