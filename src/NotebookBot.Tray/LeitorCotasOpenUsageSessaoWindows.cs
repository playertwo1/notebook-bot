using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Tray;

public sealed record ConfiguracaoPonteOpenUsageLocal(
    string BridgeUrl,
    int LanPort,
    bool LanFallback,
    string? HostId);

public sealed record RespostaPonteOpenUsage(
    bool Sucesso,
    int StatusHttp,
    string? CorpoJson,
    string? CodigoErro);

public interface IAmbienteOpenUsageLocal
{
    ConfiguracaoPonteOpenUsageLocal? LerConfiguracaoQuotaRouter();
    string? LerTokenPareadoCredentialManager();
    Task<RespostaPonteOpenUsage> ConsultarSnapshotHttpLoopbackAsync(Uri bridgeBaseUrl, string token, CancellationToken cancellationToken);
    Task<RespostaPonteOpenUsage> ConsultarSnapshotLanLoopbackAsync(int porta, string token, string hostId, CancellationToken cancellationToken);
}

/// <summary>
/// Leitor somente leitura das cotas do OpenUsage no contexto da sessão do proprietário (NotebookBot.Tray).
/// Segue o contrato real público do OpenUsage Windows (CompanionBridgeServer / SnapshotV1 + OpenUsage.QuotaRouter),
/// sem nunca ler dados pessoais, gravar credenciais ou inventar métricas.
/// </summary>
public sealed class LeitorCotasOpenUsageSessaoWindows
{
    private readonly IRelogio _relogio;
    private readonly IAmbienteOpenUsageLocal _ambiente;

    public LeitorCotasOpenUsageSessaoWindows(
        IRelogio relogio,
        IAmbienteOpenUsageLocal? ambiente = null)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _ambiente = ambiente ?? AmbienteOpenUsageWindowsReal.Instancia;
    }

    public ResultadoExecutorSessaoWindows ConsultarCotasOpenUsage()
    {
        try
        {
            return ConsultarCotasOpenUsageAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var resumoFalha = new ResumoCotasOpenUsage(
                Disponivel: false,
                AtualizadoEmUtc: null,
                Cotas: [],
                MensagemPtBr: $"Cotas OpenUsage indisponíveis no contexto do usuário: {SanitizadorLogSeguro.SanitizarTexto(ex.Message)}");

            return new ResultadoExecutorSessaoWindows(
                Sucesso: true,
                MensagemPtBr: resumoFalha.MensagemPtBr,
                CotasOpenUsage: resumoFalha);
        }
    }

    public async Task<ResultadoExecutorSessaoWindows> ConsultarCotasOpenUsageAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var config = _ambiente.LerConfiguracaoQuotaRouter();
            if (config is null)
            {
                return ResultadoIndisponivel(
                    "Cotas OpenUsage indisponíveis: configuração local OpenUsage.QuotaRouter (router.json) não encontrada no perfil do usuário.");
            }

            if (!TryValidarLoopback(config.BridgeUrl, out var baseUri))
            {
                return ResultadoIndisponivel(
                    "Cotas OpenUsage indisponíveis: bridgeUrl configurada não é um endereço loopback local válido.");
            }

            var token = _ambiente.LerTokenPareadoCredentialManager();
            if (string.IsNullOrWhiteSpace(token))
            {
                return ResultadoIndisponivel(
                    "Cotas OpenUsage indisponíveis: credencial pareada somente leitura (openusage:quota-router) ausente no Credential Manager do usuário.");
            }

            var resposta = await _ambiente.ConsultarSnapshotHttpLoopbackAsync(baseUri!, token, cancellationToken)
                .ConfigureAwait(false);

            if (!resposta.Sucesso
                && resposta.CodigoErro is "bridge_unavailable" or "bridge_disabled"
                && config.LanFallback
                && !string.IsNullOrWhiteSpace(config.HostId)
                && config.LanPort is >= 1024 and <= 65535)
            {
                resposta = await _ambiente.ConsultarSnapshotLanLoopbackAsync(config.LanPort, token, config.HostId!, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!resposta.Sucesso || string.IsNullOrWhiteSpace(resposta.CorpoJson))
            {
                var motivo = resposta.CodigoErro switch
                {
                    "bridge_unauthorized" => "Credencial do OpenUsage.QuotaRouter recusada pela ponte local (revogada ou inválida).",
                    "bridge_disabled" => "Ponte local do OpenUsage desativada (Settings → Android Companion).",
                    "bridge_initializing" => "Ponte local do OpenUsage ainda coletando a primeira leitura; tente novamente em instantes.",
                    "bridge_unavailable" => "Ponte local do OpenUsage indisponível (OpenUsage fechado ou porta inacessível).",
                    "bridge_too_large" => "Resposta SnapshotV1 da ponte do OpenUsage excedeu o limite seguro.",
                    _ => $"Ponte local do OpenUsage indisponível ({SanitizadorLogSeguro.SanitizarTexto(resposta.CodigoErro ?? "sem resposta")})."
                };

                return ResultadoIndisponivel(motivo);
            }

            var resumo = AnalisadorSnapshotOpenUsageV1.AnalisarJson(resposta.CorpoJson, _relogio.AgoraUtc);
            return new ResultadoExecutorSessaoWindows(
                Sucesso: true,
                MensagemPtBr: resumo.MensagemPtBr,
                CotasOpenUsage: resumo);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ResultadoIndisponivel(
                $"Cotas OpenUsage indisponíveis no contexto do usuário: {SanitizadorLogSeguro.SanitizarTexto(ex.Message)}");
        }
    }

    private static ResultadoExecutorSessaoWindows ResultadoIndisponivel(string mensagemPtBr)
    {
        var resumo = new ResumoCotasOpenUsage(
            Disponivel: false,
            AtualizadoEmUtc: null,
            Cotas: [],
            MensagemPtBr: mensagemPtBr);

        return new ResultadoExecutorSessaoWindows(
            Sucesso: true,
            MensagemPtBr: mensagemPtBr,
            CotasOpenUsage: resumo);
    }

    public static bool TryValidarLoopback(string? url, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var candidato)
            || candidato.Scheme != Uri.UriSchemeHttp)
        {
            return false;
        }

        var ehLoopback = string.Equals(candidato.Host, "localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(candidato.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));

        if (!ehLoopback)
        {
            return false;
        }

        uri = candidato;
        return true;
    }
}

internal sealed partial class AmbienteOpenUsageWindowsReal : IAmbienteOpenUsageLocal
{
    private const int MaxResponseBytes = 256 * 1024;
    private const string TargetCredencial = "openusage:quota-router";
    private const string ProtocoloLan = "openusage-lan-v1";
    private static readonly TimeSpan TimeoutHttp = TimeSpan.FromMilliseconds(2200);
    private static readonly TimeSpan TimeoutLan = TimeSpan.FromMilliseconds(1800);
    private static readonly HttpClient ClienteHttpLoopback = CriarHttpClientCompartilhado();

    public static readonly AmbienteOpenUsageWindowsReal Instancia = new();
    internal static HttpClient HttpClientCompartilhado => ClienteHttpLoopback;

    private static HttpClient CriarHttpClientCompartilhado()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };

        try
        {
            return new HttpClient(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan,
                MaxResponseContentBufferSize = MaxResponseBytes
            };
        }
        catch
        {
            handler.Dispose();
            throw;
        }
    }

    public ConfiguracaoPonteOpenUsageLocal? LerConfiguracaoQuotaRouter()
    {
        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                return null;
            }

            var caminho = Path.Combine(localAppData, "OpenUsage.QuotaRouter", "router.json");
            if (!File.Exists(caminho))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(caminho), new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });

            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var bridgeUrl = root.TryGetProperty("bridgeUrl", out var urlEl) && urlEl.ValueKind == JsonValueKind.String
                ? urlEl.GetString() ?? "http://127.0.0.1:18736"
                : "http://127.0.0.1:18736";

            var lanPort = root.TryGetProperty("lanPort", out var portEl) && portEl.ValueKind == JsonValueKind.Number && portEl.TryGetInt32(out var p)
                ? p
                : 18737;

            var lanFallback = !root.TryGetProperty("lanFallback", out var fallEl)
                || fallEl.ValueKind != JsonValueKind.False;

            var hostId = root.TryGetProperty("hostId", out var hostEl) && hostEl.ValueKind == JsonValueKind.String
                ? hostEl.GetString()
                : null;

            return new ConfiguracaoPonteOpenUsageLocal(bridgeUrl, lanPort, lanFallback, hostId);
        }
        catch
        {
            return null;
        }
    }

    public string? LerTokenPareadoCredentialManager()
    {
        if (!CredRead(TargetCredencial, 1, 0, out var ptr))
        {
            return null;
        }

        try
        {
            var cred = Marshal.PtrToStructure<CREDENTIAL>(ptr);
            if (cred.CredentialBlob == IntPtr.Zero || cred.CredentialBlobSize == 0)
            {
                return null;
            }

            return Marshal.PtrToStringUni(cred.CredentialBlob, (int)cred.CredentialBlobSize / 2);
        }
        finally
        {
            CredFree(ptr);
        }
    }

    public async Task<RespostaPonteOpenUsage> ConsultarSnapshotHttpLoopbackAsync(
        Uri bridgeBaseUrl,
        string token,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var ctsTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ctsTimeout.CancelAfter(TimeoutHttp);

        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(bridgeBaseUrl, "/companion/v1/snapshot"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        try
        {
            using var resp = await ClienteHttpLoopback.SendAsync(
                req,
                HttpCompletionOption.ResponseHeadersRead,
                ctsTimeout.Token).ConfigureAwait(false);

            var code = (int)resp.StatusCode;
            if (code is >= 300 and < 400) return new(false, code, null, "bridge_redirect");
            if (code == 401) return new(false, code, null, "bridge_unauthorized");
            if (code == 404) return new(false, code, null, "bridge_disabled");
            if (code == 503) return new(false, code, null, "bridge_initializing");
            if (code != 200) return new(false, code, null, $"http_{code}");

            if (resp.Content.Headers.ContentLength > MaxResponseBytes)
            {
                return new(false, code, null, "bridge_too_large");
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ctsTimeout.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int lidos;
            while ((lidos = await stream.ReadAsync(chunk, ctsTimeout.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + lidos > MaxResponseBytes)
                {
                    return new(false, code, null, "bridge_too_large");
                }

                buffer.Write(chunk, 0, lidos);
            }

            return new(true, code, Encoding.UTF8.GetString(buffer.ToArray()), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or SocketException or IOException)
        {
            return new RespostaPonteOpenUsage(false, 0, null, "bridge_unavailable");
        }
    }

    public async Task<RespostaPonteOpenUsage> ConsultarSnapshotLanLoopbackAsync(
        int porta,
        string token,
        string hostId,
        CancellationToken cancellationToken)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        try
        {
            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            var msg = Encoding.UTF8.GetBytes($"{ProtocoloLan}|snapshot|{hostId}|{ts.ToString(CultureInfo.InvariantCulture)}|{nonce}");
            var mac = Convert.ToBase64String(HMACSHA256.HashData(key, msg));
            var reqBytes = JsonSerializer.SerializeToUtf8Bytes(new { op = "snapshot", v = 1, hostId, ts, nonce, mac });

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeoutLan);

            byte[] replyBytes;
            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(IPAddress.Loopback, porta, cts.Token).ConfigureAwait(false);
                await using var stream = tcp.GetStream();

                var reqHeader = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(reqHeader, (uint)reqBytes.Length);
                await stream.WriteAsync(reqHeader, cts.Token).ConfigureAwait(false);
                await stream.WriteAsync(reqBytes, cts.Token).ConfigureAwait(false);
                await stream.FlushAsync(cts.Token).ConfigureAwait(false);

                var respHeader = new byte[4];
                await stream.ReadExactlyAsync(respHeader, cts.Token).ConfigureAwait(false);
                var len = BinaryPrimitives.ReadUInt32BigEndian(respHeader);
                if (len == 0 || len > (uint)(MaxResponseBytes * 2))
                {
                    return new(false, 0, null, "bridge_too_large");
                }

                replyBytes = new byte[len];
                await stream.ReadExactlyAsync(replyBytes, cts.Token).ConfigureAwait(false);
            }

            if (JsonNode.Parse(replyBytes) is not JsonObject root)
            {
                return new(false, 0, null, "bridge_error");
            }

            if (root["ok"]?.GetValue<bool>() != true)
            {
                var err = root["error"]?.GetValue<string>() ?? "unknown";
                return err switch
                {
                    "disabled" => new(false, 404, null, "bridge_disabled"),
                    "unauthorized" => new(false, 401, null, "bridge_unauthorized"),
                    "initializing" => new(false, 503, null, "bridge_initializing"),
                    _ => new(false, 0, null, $"lan_{err}")
                };
            }

            var ivText = root["iv"]?.GetValue<string>();
            var dataText = root["data"]?.GetValue<string>();
            if (string.IsNullOrEmpty(ivText) || string.IsNullOrEmpty(dataText))
            {
                return new(false, 0, null, "bridge_error");
            }

            var iv = Convert.FromBase64String(ivText);
            var sealedData = Convert.FromBase64String(dataText);
            if (iv.Length != 12 || sealedData.Length < 16 || sealedData.Length - 16 > MaxResponseBytes)
            {
                return new(false, 0, null, "bridge_error");
            }

            var plain = new byte[sealedData.Length - 16];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(
                iv,
                sealedData.AsSpan(0, plain.Length),
                sealedData.AsSpan(plain.Length),
                plain,
                Encoding.UTF8.GetBytes($"{ProtocoloLan}|snapshot|{nonce}"));

            return new(true, 200, Encoding.UTF8.GetString(plain), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (CryptographicException)
        {
            return new(false, 401, null, "bridge_unauthorized");
        }
        catch (Exception ex) when (ex is SocketException or IOException or EndOfStreamException or OperationCanceledException or JsonException or FormatException)
        {
            return new(false, 0, null, "bridge_unavailable");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string UserName;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "CredReadW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [LibraryImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial void CredFree(IntPtr buffer);
}
