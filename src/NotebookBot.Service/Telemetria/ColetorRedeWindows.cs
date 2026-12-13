using System.Globalization;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using NotebookBot.Core;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Service.Telemetria;

/// <summary>
/// Coletor Windows local de rede/Wi-Fi sem dependência de rede externa (D21, N3.3).
/// A rede Wi-Fi é representada só por uma identidade opaca e efêmera (HMAC-SHA256 do SSID com chave aleatória que
/// vive apenas na memória deste coletor): serve para detectar troca de rede, não revela nome/perfil/BSSID, não é
/// persistida nem exibida e muda a cada reinício do processo.
/// </summary>
public sealed class ColetorRedeWindows : IColetorRede
{
    private const string FonteWlan = "WLAN API";

    private readonly object _trava = new();
    private readonly byte[] _chaveIdentidade = RandomNumberGenerator.GetBytes(32);
    private readonly IRelogio _relogio;
    private readonly ILeitorInterfacesRede _leitorInterfaces;
    private readonly ILeitorWlan _leitorWlan;
    private long? _ultimoBytesRecebidos;
    private long? _ultimoBytesEnviados;
    private DateTimeOffset? _ultimaAmostraUtc;

    public ColetorRedeWindows(
        IRelogio? relogio = null,
        ILeitorInterfacesRede? leitorInterfaces = null,
        ILeitorWlan? leitorWlan = null)
    {
        _relogio = relogio ?? new RelogioSistema();
        _leitorInterfaces = leitorInterfaces ?? new LeitorInterfacesRedeWindows();
        _leitorWlan = leitorWlan ?? new LeitorWlanWindows();
    }

    public Task<RedeSistema> ColetarAsync(CancellationToken cancellationToken)
    {
        return Task.Run(() => ColetarInterno(cancellationToken), cancellationToken);
    }

    private RedeSistema ColetarInterno(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var ativa = _leitorInterfaces.ObterInterfaceAtiva(cancellationToken);

            if (ativa is null)
            {
                return new RedeSistema(
                    ValorTelemetria<bool>.Medido(false, string.Empty, "NetworkInterface"),
                    ValorTelemetria<bool>.Medido(false, string.Empty, "NetworkInterface"),
                    ValorTelemetria<string>.Indisponivel("Sem interface ativa"),
                    ValorTelemetria<string>.Medido("Desconectado", string.Empty, "NetworkInterface"),
                    ValorTelemetria<double>.Indisponivel("Sem interface ativa", "Mbps"),
                    ValorTelemetria<double>.Indisponivel("Sem interface ativa", "kbps"),
                    ValorTelemetria<double>.Indisponivel("Sem interface ativa", "kbps"),
                    ValorTelemetria<int>.Indisponivel("Sem interface ativa", "%"),
                    EstadoColetor.Ok);
            }

            var ehWifi = ativa.Tipo == NetworkInterfaceType.Wireless80211;
            var tipo = ehWifi ? "Wi-Fi" : ativa.Tipo == NetworkInterfaceType.Ethernet ? "Ethernet" : ativa.Tipo.ToString();
            var velocidadeMbps = ativa.VelocidadeBitsPorSegundo > 0
                ? ValorTelemetria<double>.Medido(Math.Round(ativa.VelocidadeBitsPorSegundo / 1_000_000d, 1), "Mbps", "NetworkInterface")
                : ValorTelemetria<double>.Indisponivel("Velocidade de link não reportada", "Mbps");

            var (downKbps, upKbps) = CalcularTaxas(ativa.BytesRecebidos, ativa.BytesEnviados, _relogio.AgoraUtc);

            var (identidade, sinal, estado) = ehWifi
                ? LerWifi(cancellationToken)
                : (
                    ValorTelemetria<string>.Indisponivel("Conexão ativa não é Wi-Fi"),
                    ValorTelemetria<int>.Indisponivel("Conexão ativa não é Wi-Fi", "%"),
                    EstadoColetor.Ok);

            return new RedeSistema(
                ValorTelemetria<bool>.Estimado(ativa.PossuiGateway, string.Empty, "GatewayLocal"),
                ValorTelemetria<bool>.Medido(ehWifi, string.Empty, "NetworkInterface"),
                identidade,
                ValorTelemetria<string>.Medido(tipo, string.Empty, "NetworkInterface"),
                velocidadeMbps,
                downKbps,
                upKbps,
                sinal,
                estado);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return RedeSistema.Indisponivel(EstadoColetor.Falha, "Falha ao consultar interfaces de rede");
        }
    }

    private (ValorTelemetria<string> Identidade, ValorTelemetria<int> Sinal, EstadoColetor Estado) LerWifi(
        CancellationToken cancellationToken)
    {
        LeituraWlan leitura;
        try
        {
            leitura = _leitorWlan.Ler(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            leitura = LeituraWlan.Indisponivel("Falha ao consultar a WLAN API");
        }

        if (leitura.Status == StatusLeituraWlan.Conectado && leitura.SsidBruto is { Length: > 0 } ssid)
        {
            var identidade = DerivarIdentidadeOpaca(ssid);
            var sinal = leitura.SinalPercentual is >= 0 and <= 100
                ? ValorTelemetria<int>.Medido(leitura.SinalPercentual.Value, "%", FonteWlan)
                : ValorTelemetria<int>.Indisponivel("Sinal Wi-Fi não reportado", "%");

            return (ValorTelemetria<string>.Medido(identidade, string.Empty, FonteWlan), sinal, EstadoColetor.Ok);
        }

        if (leitura.SsidBruto is { } descartado)
        {
            CryptographicOperations.ZeroMemory(descartado);
        }

        var motivo = leitura.Status switch
        {
            StatusLeituraWlan.AcessoNegado => "Acesso negado pela WLAN API",
            StatusLeituraWlan.SemConexao => "Wi-Fi sem conexão ativa",
            _ => "WLAN API indisponível"
        };

        return (
            ValorTelemetria<string>.Indisponivel(motivo),
            ValorTelemetria<int>.Indisponivel(motivo, "%"),
            EstadoColetor.Degradado);
    }

    private string DerivarIdentidadeOpaca(byte[] ssid)
    {
        try
        {
            var hash = HMACSHA256.HashData(_chaveIdentidade, ssid);
            return "wifi-" + Convert.ToHexString(hash, 0, 8).ToLower(CultureInfo.InvariantCulture);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ssid);
        }
    }

    private (ValorTelemetria<double> Down, ValorTelemetria<double> Up) CalcularTaxas(
        long bytesRecebidos,
        long bytesEnviados,
        DateTimeOffset agoraUtc)
    {
        lock (_trava)
        {
            var anteriorRec = _ultimoBytesRecebidos;
            var anteriorEnv = _ultimoBytesEnviados;
            var anteriorTempo = _ultimaAmostraUtc;

            _ultimoBytesRecebidos = bytesRecebidos;
            _ultimoBytesEnviados = bytesEnviados;
            _ultimaAmostraUtc = agoraUtc;

            if (!anteriorRec.HasValue || !anteriorEnv.HasValue || !anteriorTempo.HasValue)
            {
                return (
                    ValorTelemetria<double>.Indisponivel("Aguardando segunda amostra", "kbps"),
                    ValorTelemetria<double>.Indisponivel("Aguardando segunda amostra", "kbps"));
            }

            var segundos = (agoraUtc - anteriorTempo.Value).TotalSeconds;
            if (segundos <= 0.1)
            {
                return (
                    ValorTelemetria<double>.Indisponivel("Intervalo insuficiente", "kbps"),
                    ValorTelemetria<double>.Indisponivel("Intervalo insuficiente", "kbps"));
            }

            var down = Math.Max(0, ((bytesRecebidos - anteriorRec.Value) * 8.0 / 1000.0) / segundos);
            var up = Math.Max(0, ((bytesEnviados - anteriorEnv.Value) * 8.0 / 1000.0) / segundos);

            return (
                ValorTelemetria<double>.Medido(Math.Round(down, 1), "kbps", "IPv4Statistics"),
                ValorTelemetria<double>.Medido(Math.Round(up, 1), "kbps", "IPv4Statistics"));
        }
    }
}
