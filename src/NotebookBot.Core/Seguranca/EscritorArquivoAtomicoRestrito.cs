using System.Security.Principal;
using System.Text;

namespace NotebookBot.Core.Seguranca;

/// <summary>
/// Opções explícitas para escrita atômica de arquivo com ACL NTFS restrita.
/// </summary>
internal sealed record OpcoesEscritaAtomicaRestrita
{
    public static OpcoesEscritaAtomicaRestrita Padrao { get; } = new();

    public SecurityIdentifier? SidCriador { get; init; }

    public bool UsarWriteThrough { get; init; }

    public bool ForcarFlushEmDisco { get; init; }

    public bool AplicarAclAntesDeMover { get; init; } = true;

    public bool AplicarAclAposMover { get; init; } = true;

    public bool LimparTemporarioEmCasoDeFalha { get; init; } = true;

    public Func<string, string>? GerarCaminhoTemporario { get; init; }

    public static Func<string, string> FormatoTemporarioNoMesmoDiretorio(string prefixo, string sufixo)
    {
        ArgumentNullException.ThrowIfNull(prefixo);
        ArgumentNullException.ThrowIfNull(sufixo);

        return caminhoDestino =>
        {
            var diretorio = Path.GetDirectoryName(caminhoDestino);
            var nomeTemporario = $"{prefixo}{Guid.NewGuid():N}{sufixo}";
            return string.IsNullOrWhiteSpace(diretorio)
                ? nomeTemporario
                : Path.Combine(diretorio, nomeTemporario);
        };
    }

    internal string ResolverCaminhoTemporario(string caminhoDestino)
    {
        var caminhoTemporario = GerarCaminhoTemporario is null
            ? $"{caminhoDestino}.{Guid.NewGuid():N}.tmp"
            : GerarCaminhoTemporario(caminhoDestino);

        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoTemporario, nameof(GerarCaminhoTemporario));
        return caminhoTemporario;
    }
}

/// <summary>
/// Operações de diretório, ACL NTFS e substituição atômica usadas pelo <see cref="EscritorArquivoAtomicoRestrito"/>.
/// Em produção delega diretamente a <see cref="FabricaAclArquivosWindows"/> e <see cref="File.Move(string, string, bool)"/>.
/// </summary>
internal sealed record OperacoesSistemaArquivosEscritaAtomica(
    Action<string, SecurityIdentifier?> GarantirDiretorioRestrito,
    Action<string, SecurityIdentifier?> AplicarAclArquivoRestrito,
    Action<string, string, bool> MoverArquivo)
{
    public static OperacoesSistemaArquivosEscritaAtomica Padrao { get; } = new(
        FabricaAclArquivosWindows.GarantirDiretorioRestrito,
        FabricaAclArquivosWindows.AplicarAclArquivoRestrito,
        File.Move);
}

/// <summary>
/// Centraliza a persistência atômica em arquivo temporário com ACL NTFS restrita e substituição via <see cref="File.Move(string, string, bool)"/>.
/// </summary>
internal static class EscritorArquivoAtomicoRestrito
{
    private const int TamanhoBufferPadrao = 4096;

    public static void EscreverTexto(
        string caminhoDestino,
        string conteudo,
        OpcoesEscritaAtomicaRestrita? opcoes = null)
    {
        EscreverTexto(caminhoDestino, conteudo, opcoes, OperacoesSistemaArquivosEscritaAtomica.Padrao);
    }

    internal static void EscreverTexto(
        string caminhoDestino,
        string conteudo,
        OpcoesEscritaAtomicaRestrita? opcoes,
        OperacoesSistemaArquivosEscritaAtomica operacoes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoDestino);
        ArgumentNullException.ThrowIfNull(conteudo);
        ArgumentNullException.ThrowIfNull(operacoes);

        var opcoesEfetivas = opcoes ?? OpcoesEscritaAtomicaRestrita.Padrao;
        GarantirDiretorioPai(caminhoDestino, opcoesEfetivas, operacoes);

        var caminhoTemporario = opcoesEfetivas.ResolverCaminhoTemporario(caminhoDestino);
        try
        {
            if (opcoesEfetivas.UsarWriteThrough || opcoesEfetivas.ForcarFlushEmDisco)
            {
                var bytes = Encoding.UTF8.GetBytes(conteudo);
                EscreverBytesComFluxo(caminhoTemporario, bytes, opcoesEfetivas);
            }
            else
            {
                File.WriteAllText(caminhoTemporario, conteudo);
            }

            FinalizarSubstituicaoAtomica(caminhoTemporario, caminhoDestino, opcoesEfetivas, operacoes);
        }
        finally
        {
            if (opcoesEfetivas.LimparTemporarioEmCasoDeFalha && File.Exists(caminhoTemporario))
            {
                File.Delete(caminhoTemporario);
            }
        }
    }

    public static void EscreverBytes(
        string caminhoDestino,
        byte[] conteudo,
        OpcoesEscritaAtomicaRestrita? opcoes = null)
    {
        EscreverBytes(caminhoDestino, conteudo, opcoes, OperacoesSistemaArquivosEscritaAtomica.Padrao);
    }

    internal static void EscreverBytes(
        string caminhoDestino,
        byte[] conteudo,
        OpcoesEscritaAtomicaRestrita? opcoes,
        OperacoesSistemaArquivosEscritaAtomica operacoes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoDestino);
        ArgumentNullException.ThrowIfNull(conteudo);
        ArgumentNullException.ThrowIfNull(operacoes);

        var opcoesEfetivas = opcoes ?? OpcoesEscritaAtomicaRestrita.Padrao;
        GarantirDiretorioPai(caminhoDestino, opcoesEfetivas, operacoes);

        var caminhoTemporario = opcoesEfetivas.ResolverCaminhoTemporario(caminhoDestino);
        try
        {
            if (opcoesEfetivas.UsarWriteThrough || opcoesEfetivas.ForcarFlushEmDisco)
            {
                EscreverBytesComFluxo(caminhoTemporario, conteudo, opcoesEfetivas);
            }
            else
            {
                File.WriteAllBytes(caminhoTemporario, conteudo);
            }

            FinalizarSubstituicaoAtomica(caminhoTemporario, caminhoDestino, opcoesEfetivas, operacoes);
        }
        finally
        {
            if (opcoesEfetivas.LimparTemporarioEmCasoDeFalha && File.Exists(caminhoTemporario))
            {
                File.Delete(caminhoTemporario);
            }
        }
    }

    public static Task EscreverTextoAsync(
        string caminhoDestino,
        string conteudo,
        OpcoesEscritaAtomicaRestrita? opcoes = null,
        CancellationToken cancellationToken = default)
    {
        return EscreverTextoAsync(
            caminhoDestino,
            conteudo,
            opcoes,
            OperacoesSistemaArquivosEscritaAtomica.Padrao,
            cancellationToken);
    }

    internal static async Task EscreverTextoAsync(
        string caminhoDestino,
        string conteudo,
        OpcoesEscritaAtomicaRestrita? opcoes,
        OperacoesSistemaArquivosEscritaAtomica operacoes,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoDestino);
        ArgumentNullException.ThrowIfNull(conteudo);
        ArgumentNullException.ThrowIfNull(operacoes);

        var opcoesEfetivas = opcoes ?? OpcoesEscritaAtomicaRestrita.Padrao;
        GarantirDiretorioPai(caminhoDestino, opcoesEfetivas, operacoes);

        var caminhoTemporario = opcoesEfetivas.ResolverCaminhoTemporario(caminhoDestino);
        try
        {
            if (opcoesEfetivas.UsarWriteThrough || opcoesEfetivas.ForcarFlushEmDisco)
            {
                var bytes = Encoding.UTF8.GetBytes(conteudo);
                await EscreverBytesComFluxoAsync(caminhoTemporario, bytes, opcoesEfetivas, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await File.WriteAllTextAsync(caminhoTemporario, conteudo, cancellationToken)
                    .ConfigureAwait(false);
            }

            FinalizarSubstituicaoAtomica(caminhoTemporario, caminhoDestino, opcoesEfetivas, operacoes);
        }
        finally
        {
            if (opcoesEfetivas.LimparTemporarioEmCasoDeFalha && File.Exists(caminhoTemporario))
            {
                File.Delete(caminhoTemporario);
            }
        }
    }

    public static Task EscreverBytesAsync(
        string caminhoDestino,
        byte[] conteudo,
        OpcoesEscritaAtomicaRestrita? opcoes = null,
        CancellationToken cancellationToken = default)
    {
        return EscreverBytesAsync(
            caminhoDestino,
            conteudo,
            opcoes,
            OperacoesSistemaArquivosEscritaAtomica.Padrao,
            cancellationToken);
    }

    internal static async Task EscreverBytesAsync(
        string caminhoDestino,
        byte[] conteudo,
        OpcoesEscritaAtomicaRestrita? opcoes,
        OperacoesSistemaArquivosEscritaAtomica operacoes,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoDestino);
        ArgumentNullException.ThrowIfNull(conteudo);
        ArgumentNullException.ThrowIfNull(operacoes);

        var opcoesEfetivas = opcoes ?? OpcoesEscritaAtomicaRestrita.Padrao;
        GarantirDiretorioPai(caminhoDestino, opcoesEfetivas, operacoes);

        var caminhoTemporario = opcoesEfetivas.ResolverCaminhoTemporario(caminhoDestino);
        try
        {
            if (opcoesEfetivas.UsarWriteThrough || opcoesEfetivas.ForcarFlushEmDisco)
            {
                await EscreverBytesComFluxoAsync(caminhoTemporario, conteudo, opcoesEfetivas, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await File.WriteAllBytesAsync(caminhoTemporario, conteudo, cancellationToken)
                    .ConfigureAwait(false);
            }

            FinalizarSubstituicaoAtomica(caminhoTemporario, caminhoDestino, opcoesEfetivas, operacoes);
        }
        finally
        {
            if (opcoesEfetivas.LimparTemporarioEmCasoDeFalha && File.Exists(caminhoTemporario))
            {
                File.Delete(caminhoTemporario);
            }
        }
    }

    private static void GarantirDiretorioPai(
        string caminhoDestino,
        OpcoesEscritaAtomicaRestrita opcoes,
        OperacoesSistemaArquivosEscritaAtomica operacoes)
    {
        var diretorio = Path.GetDirectoryName(caminhoDestino);
        if (!string.IsNullOrWhiteSpace(diretorio))
        {
            operacoes.GarantirDiretorioRestrito(diretorio, opcoes.SidCriador);
        }
    }

    private static void EscreverBytesComFluxo(
        string caminhoTemporario,
        byte[] bytes,
        OpcoesEscritaAtomicaRestrita opcoes)
    {
        var opcoesArquivo = opcoes.UsarWriteThrough ? FileOptions.WriteThrough : FileOptions.None;
        using var fluxo = new FileStream(
            caminhoTemporario,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            TamanhoBufferPadrao,
            opcoesArquivo);

        fluxo.Write(bytes, 0, bytes.Length);
        if (opcoes.ForcarFlushEmDisco)
        {
            fluxo.Flush(flushToDisk: true);
        }
    }

    private static async Task EscreverBytesComFluxoAsync(
        string caminhoTemporario,
        byte[] bytes,
        OpcoesEscritaAtomicaRestrita opcoes,
        CancellationToken cancellationToken)
    {
        var opcoesArquivo = FileOptions.Asynchronous
            | (opcoes.UsarWriteThrough ? FileOptions.WriteThrough : FileOptions.None);

        await using var fluxo = new FileStream(
            caminhoTemporario,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            TamanhoBufferPadrao,
            opcoesArquivo);

        await fluxo.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await fluxo.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (opcoes.ForcarFlushEmDisco)
        {
            fluxo.Flush(flushToDisk: true);
        }
    }

    private static void FinalizarSubstituicaoAtomica(
        string caminhoTemporario,
        string caminhoDestino,
        OpcoesEscritaAtomicaRestrita opcoes,
        OperacoesSistemaArquivosEscritaAtomica operacoes)
    {
        if (opcoes.AplicarAclAntesDeMover)
        {
            operacoes.AplicarAclArquivoRestrito(caminhoTemporario, opcoes.SidCriador);
        }

        operacoes.MoverArquivo(caminhoTemporario, caminhoDestino, true);

        if (opcoes.AplicarAclAposMover)
        {
            operacoes.AplicarAclArquivoRestrito(caminhoDestino, opcoes.SidCriador);
        }
    }
}
