using System.Security.Cryptography;
using System.Text;

namespace NotebookBot.Core.Ipc;

/// <summary>
/// Proteção criptográfica efêmera em trânsito local para segredos enviados via IPC (ECDH P-256 + HKDF-SHA256 + AES-256-GCM; D21).
/// </summary>
public static class CriptografiaTransitoIpc
{
    public const int TamanhoChaveBytes = 32;
    public const int TamanhoNonceBytes = 12;
    public const int TamanhoTagBytes = 16;
    private const int TamanhoMaximoSegredoBytes = 4096;
    private static readonly byte[] ContextoHkdf = "NotebookBot.Ipc.SegredoTransito.v1"u8.ToArray();

    public static ECDiffieHellman CriarParChavesEfemero()
    {
        return ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    }

    public static string ExportarChavePublicaBase64(ECDiffieHellman chave)
    {
        ArgumentNullException.ThrowIfNull(chave);
        return Convert.ToBase64String(chave.ExportSubjectPublicKeyInfo());
    }

    public static byte[] DerivarChaveSessao(
        ECDiffieHellman chaveLocal,
        string chavePublicaPeerBase64,
        Guid sessaoClienteId)
    {
        ArgumentNullException.ThrowIfNull(chaveLocal);
        if (string.IsNullOrWhiteSpace(chavePublicaPeerBase64))
        {
            throw new InvalidDataException("Chave pública efêmera do peer ausente para negociação IPC.");
        }

        byte[]? bytesPublicos = null;
        byte[]? segredoBruto = null;
        try
        {
            bytesPublicos = Convert.FromBase64String(chavePublicaPeerBase64.Trim());
            using var peer = ECDiffieHellman.Create();
            peer.ImportSubjectPublicKeyInfo(bytesPublicos, out var lidos);
            if (lidos != bytesPublicos.Length)
            {
                throw new InvalidDataException("Chave pública efêmera do peer IPC contém dados excedentes.");
            }

            segredoBruto = chaveLocal.DeriveRawSecretAgreement(peer.PublicKey);
            var salt = sessaoClienteId.ToByteArray();
            return HKDF.DeriveKey(
                HashAlgorithmName.SHA256,
                segredoBruto,
                TamanhoChaveBytes,
                salt,
                ContextoHkdf);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            throw new InvalidDataException("Falha ao negociar chave efêmera de proteção em trânsito IPC.", ex);
        }
        finally
        {
            if (bytesPublicos is not null)
            {
                CryptographicOperations.ZeroMemory(bytesPublicos);
            }

            if (segredoBruto is not null)
            {
                CryptographicOperations.ZeroMemory(segredoBruto);
            }
        }
    }

    public static (string NonceBase64, string DadosCifradosBase64, string TagAutenticacaoBase64) CifrarSegredo(
        byte[] chaveSessao,
        string segredo,
        Guid correlacaoId)
    {
        ValidarChaveSessao(chaveSessao);
        ArgumentException.ThrowIfNullOrWhiteSpace(segredo);

        var bytesTexto = Encoding.UTF8.GetBytes(segredo);
        if (bytesTexto.Length == 0 || bytesTexto.Length > TamanhoMaximoSegredoBytes)
        {
            CryptographicOperations.ZeroMemory(bytesTexto);
            throw new ArgumentException("O segredo informado excede o tamanho suportado para proteção IPC.", nameof(segredo));
        }

        var nonce = RandomNumberGenerator.GetBytes(TamanhoNonceBytes);
        var cifrado = new byte[bytesTexto.Length];
        var tag = new byte[TamanhoTagBytes];
        var dadosAssociados = correlacaoId.ToByteArray();

        try
        {
            using var aes = new AesGcm(chaveSessao, TamanhoTagBytes);
            aes.Encrypt(nonce, bytesTexto, cifrado, tag, dadosAssociados);
            return (
                Convert.ToBase64String(nonce),
                Convert.ToBase64String(cifrado),
                Convert.ToBase64String(tag));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytesTexto);
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(cifrado);
            CryptographicOperations.ZeroMemory(tag);
        }
    }

    public static string DecifrarSegredo(
        byte[] chaveSessao,
        string nonceBase64,
        string dadosCifradosBase64,
        string tagAutenticacaoBase64,
        Guid correlacaoId)
    {
        ValidarChaveSessao(chaveSessao);
        if (string.IsNullOrWhiteSpace(nonceBase64)
            || string.IsNullOrWhiteSpace(dadosCifradosBase64)
            || string.IsNullOrWhiteSpace(tagAutenticacaoBase64))
        {
            throw new InvalidDataException("Payload cifrado IPC incompleto.");
        }

        byte[]? nonce = null;
        byte[]? cifrado = null;
        byte[]? tag = null;
        byte[]? texto = null;

        try
        {
            nonce = Convert.FromBase64String(nonceBase64.Trim());
            cifrado = Convert.FromBase64String(dadosCifradosBase64.Trim());
            tag = Convert.FromBase64String(tagAutenticacaoBase64.Trim());

            if (nonce.Length != TamanhoNonceBytes
                || tag.Length != TamanhoTagBytes
                || cifrado.Length == 0
                || cifrado.Length > TamanhoMaximoSegredoBytes)
            {
                throw new InvalidDataException("Parâmetros criptográficos inválidos no payload protegido IPC.");
            }

            texto = new byte[cifrado.Length];
            var dadosAssociados = correlacaoId.ToByteArray();

            using var aes = new AesGcm(chaveSessao, TamanhoTagBytes);
            aes.Decrypt(nonce, cifrado, tag, texto, dadosAssociados);
            return Encoding.UTF8.GetString(texto);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            throw new InvalidDataException("Falha ao decifrar segredo protegido em trânsito IPC.", ex);
        }
        finally
        {
            if (nonce is not null)
            {
                CryptographicOperations.ZeroMemory(nonce);
            }

            if (cifrado is not null)
            {
                CryptographicOperations.ZeroMemory(cifrado);
            }

            if (tag is not null)
            {
                CryptographicOperations.ZeroMemory(tag);
            }

            if (texto is not null)
            {
                CryptographicOperations.ZeroMemory(texto);
            }
        }
    }

    public static void ZerarChave(ref byte[]? chaveSessao)
    {
        var atual = Interlocked.Exchange(ref chaveSessao, null);
        if (atual is not null)
        {
            CryptographicOperations.ZeroMemory(atual);
        }
    }

    private static void ValidarChaveSessao(byte[] chaveSessao)
    {
        ArgumentNullException.ThrowIfNull(chaveSessao);
        if (chaveSessao.Length != TamanhoChaveBytes)
        {
            throw new ArgumentException("Chave de sessão IPC com tamanho inválido.", nameof(chaveSessao));
        }
    }
}
