using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

namespace NotebookBot.Core.Seguranca;

/// <summary>
/// Cofre local de credenciais usando Windows DPAPI no contexto de serviço (LocalMachine) e ACL NTFS restrita (N2.2, D10, D21).
/// </summary>
public sealed partial class CofreCredenciaisDpapi : ICofreCredenciais
{
    private static readonly byte[] EntropiaPadrao =
        Encoding.UTF8.GetBytes("NotebookBot.Service.TelegramBotToken.v1");

    private readonly string _caminhoArquivoDpapi;
    private readonly DataProtectionScope _escopoDpapi;
    private readonly SecurityIdentifier? _sidCriador;
    private readonly SemaphoreSlim _semaforo = new(1, 1);

    [SupportedOSPlatform("windows")]
    public CofreCredenciaisDpapi(
        string caminhoDiretorioCofre,
        DataProtectionScope escopoDpapi = DataProtectionScope.LocalMachine,
        SecurityIdentifier? sidCriador = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoDiretorioCofre);

        CaminhoDiretorioCofre = Path.GetFullPath(caminhoDiretorioCofre);
        _caminhoArquivoDpapi = Path.Combine(CaminhoDiretorioCofre, "telegram-token.dpapi");
        _escopoDpapi = escopoDpapi;
        _sidCriador = sidCriador;
    }

    public string CaminhoDiretorioCofre { get; }
    public string CaminhoArquivoDpapi => _caminhoArquivoDpapi;
    public DataProtectionScope EscopoDpapi => _escopoDpapi;

    public static bool ValidarFormatoTokenTelegram(string? tokenBot)
    {
        if (string.IsNullOrWhiteSpace(tokenBot))
        {
            return false;
        }

        return PadraoFormatoTokenBot().IsMatch(tokenBot.Trim());
    }

    public async Task<bool> PossuiTokenAsync(CancellationToken cancellationToken = default)
    {
        await _semaforo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return File.Exists(_caminhoArquivoDpapi) && new FileInfo(_caminhoArquivoDpapi).Length > 0;
        }
        finally
        {
            _semaforo.Release();
        }
    }

    [SupportedOSPlatform("windows")]
    public async Task SalvarTokenAsync(string tokenBot, CancellationToken cancellationToken = default)
    {
        if (!ValidarFormatoTokenTelegram(tokenBot))
        {
            throw new ArgumentException("O formato do token do bot Telegram informado é inválido.", nameof(tokenBot));
        }

        var tokenNormalizado = tokenBot.Trim();
        var bytesTexto = Encoding.UTF8.GetBytes(tokenNormalizado);
        byte[]? bytesCifrados = null;

        await _semaforo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            FabricaAclArquivosWindows.GarantirDiretorioRestrito(CaminhoDiretorioCofre, _sidCriador);

            bytesCifrados = ProtectedData.Protect(bytesTexto, EntropiaPadrao, _escopoDpapi);
            var caminhoTemporario = Path.Combine(CaminhoDiretorioCofre, $".tmp-{Guid.NewGuid():N}.dpapi");

            try
            {
                await File.WriteAllBytesAsync(caminhoTemporario, bytesCifrados, cancellationToken).ConfigureAwait(false);
                FabricaAclArquivosWindows.AplicarAclArquivoRestrito(caminhoTemporario, _sidCriador);
                File.Move(caminhoTemporario, _caminhoArquivoDpapi, overwrite: true);
                FabricaAclArquivosWindows.AplicarAclArquivoRestrito(_caminhoArquivoDpapi, _sidCriador);
            }
            finally
            {
                if (File.Exists(caminhoTemporario))
                {
                    File.Delete(caminhoTemporario);
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytesTexto);
            if (bytesCifrados is not null)
            {
                CryptographicOperations.ZeroMemory(bytesCifrados);
            }

            _semaforo.Release();
        }
    }

    [SupportedOSPlatform("windows")]
    public async Task<string?> ObterTokenAsync(CancellationToken cancellationToken = default)
    {
        await _semaforo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_caminhoArquivoDpapi))
            {
                return null;
            }

            var bytesCifrados = await File.ReadAllBytesAsync(_caminhoArquivoDpapi, cancellationToken).ConfigureAwait(false);
            if (bytesCifrados.Length == 0)
            {
                return null;
            }

            byte[]? bytesTexto = null;
            try
            {
                bytesTexto = ProtectedData.Unprotect(bytesCifrados, EntropiaPadrao, _escopoDpapi);
                return Encoding.UTF8.GetString(bytesTexto);
            }
            catch (CryptographicException ex)
            {
                throw new InvalidOperationException(
                    "Não foi possível decifrar o token do bot Telegram no cofre DPAPI local.",
                    ex);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytesCifrados);
                if (bytesTexto is not null)
                {
                    CryptographicOperations.ZeroMemory(bytesTexto);
                }
            }
        }
        finally
        {
            _semaforo.Release();
        }
    }

    public async Task RemoverTokenAsync(CancellationToken cancellationToken = default)
    {
        await _semaforo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(_caminhoArquivoDpapi))
            {
                File.Delete(_caminhoArquivoDpapi);
            }
        }
        finally
        {
            _semaforo.Release();
        }
    }

    public override string ToString() => "CofreCredenciaisDpapi([protegido])";

    [GeneratedRegex(@"^\d{5,}:[A-Za-z0-9_-]{10,}$", RegexOptions.CultureInvariant)]
    private static partial Regex PadraoFormatoTokenBot();
}
