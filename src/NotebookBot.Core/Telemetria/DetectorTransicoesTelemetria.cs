using System.Globalization;

namespace NotebookBot.Core.Telemetria;

public enum TipoEventoTelemetria
{
    CarregadorConectado = 1,
    CarregadorDesconectado = 2,
    InternetCaiu = 3,
    InternetRetornou = 4,
    WifiTrocado = 5,
    BateriaLimite20Atingido = 6,
    BateriaLimite10Atingido = 7,
    BateriaLimiteConfiguradoAtingido = 8,
    TemperaturaCritica = 9,
    CpuCritica = 10,
    RamCritica = 11,
    SsdCritico = 12
}

public sealed record EventoTransicaoTelemetria(
    TipoEventoTelemetria Tipo,
    DateTimeOffset OcorridoEmUtc,
    string DescricaoPtBr,
    OrigemLeituraSensor OrigemLeitura);

public sealed record LimiaresAlertaTelemetria(
    double TemperaturaCriticaCelsius = 90.0,
    double CpuCriticaPercentual = 90.0,
    double RamCriticaPercentual = 90.0,
    double UsoSsdCriticoPercentual = 90.0,
    int LimiteBateriaConfiguradoPadraoPercentual = 80)
{
    public static LimiaresAlertaTelemetria Padrao { get; } = new();
}

/// <summary>
/// Detector de transições de estado de hardware e rede com deduplicação por borda (N3.5, D4).
/// Não duplica eventos enquanto uma condição permanece ativa.
/// </summary>
public sealed class DetectorTransicoesTelemetria
{
    private readonly LimiaresAlertaTelemetria _limiares;
    private readonly HashSet<TipoEventoTelemetria> _condicoesAtivas = [];
    private SnapshotSistema? _anterior;
    private string? _ultimaIdentidadeWifi;

    public DetectorTransicoesTelemetria(LimiaresAlertaTelemetria? limiares = null)
    {
        _limiares = limiares ?? LimiaresAlertaTelemetria.Padrao;
    }

    public IReadOnlyList<EventoTransicaoTelemetria> Avaliar(SnapshotSistema atual)
    {
        ArgumentNullException.ThrowIfNull(atual);

        var eventos = new List<EventoTransicaoTelemetria>();
        var agora = atual.ColetadoEmUtc;
        var ptBr = CultureInfo.GetCultureInfo("pt-BR");

        if (_anterior is not null)
        {
            AvaliarCarregador(_anterior.Bateria, atual.Bateria, agora, eventos);
            AvaliarRede(_anterior.Rede, atual.Rede, agora, eventos);
        }

        AvaliarTrocaWifi(atual.Rede, agora, eventos);
        AvaliarBateriaLimites(atual, agora, ptBr, eventos);
        AvaliarRecursosCriticos(atual, agora, ptBr, eventos);

        _anterior = atual;
        return eventos;
    }

    private static void AvaliarCarregador(
        BateriaSistema anterior,
        BateriaSistema atual,
        DateTimeOffset agora,
        List<EventoTransicaoTelemetria> eventos)
    {
        if (!anterior.CarregadorConectado.Disponivel || !atual.CarregadorConectado.Disponivel)
        {
            return;
        }

        if (!anterior.CarregadorConectado.Valor && atual.CarregadorConectado.Valor)
        {
            eventos.Add(new EventoTransicaoTelemetria(
                TipoEventoTelemetria.CarregadorConectado,
                agora,
                "Carregador conectado à tomada.",
                atual.CarregadorConectado.Origem));
        }
        else if (anterior.CarregadorConectado.Valor && !atual.CarregadorConectado.Valor)
        {
            eventos.Add(new EventoTransicaoTelemetria(
                TipoEventoTelemetria.CarregadorDesconectado,
                agora,
                "Carregador desconectado (operando na bateria).",
                atual.CarregadorConectado.Origem));
        }
    }

    private static void AvaliarRede(
        RedeSistema anterior,
        RedeSistema atual,
        DateTimeOffset agora,
        List<EventoTransicaoTelemetria> eventos)
    {
        if (anterior.InternetDisponivel.Disponivel && atual.InternetDisponivel.Disponivel)
        {
            if (anterior.InternetDisponivel.Valor && !atual.InternetDisponivel.Valor)
            {
                eventos.Add(new EventoTransicaoTelemetria(
                    TipoEventoTelemetria.InternetCaiu,
                    agora,
                    "Conexão com a internet perdida.",
                    atual.InternetDisponivel.Origem));
            }
            else if (!anterior.InternetDisponivel.Valor && atual.InternetDisponivel.Valor)
            {
                eventos.Add(new EventoTransicaoTelemetria(
                    TipoEventoTelemetria.InternetRetornou,
                    agora,
                    "Conexão com a internet restabelecida.",
                    atual.InternetDisponivel.Origem));
            }
        }
    }

    /// <summary>
    /// Troca de Wi-Fi = a identidade opaca da rede atual difere da última rede Wi-Fi identificada, mesmo com uma queda
    /// ou leitura indisponível no meio. A mesma identidade repetida (A→B→B) não gera novo evento, e nenhum nome ou
    /// identificador da rede entra no evento (D21/privacidade).
    /// </summary>
    private void AvaliarTrocaWifi(
        RedeSistema atual,
        DateTimeOffset agora,
        List<EventoTransicaoTelemetria> eventos)
    {
        if (!atual.WifiConectado.Disponivel || !atual.WifiConectado.Valor
            || !atual.IdentidadeWifiEfemera.Disponivel
            || string.IsNullOrWhiteSpace(atual.IdentidadeWifiEfemera.Valor))
        {
            return;
        }

        var identidade = atual.IdentidadeWifiEfemera.Valor;
        var anterior = _ultimaIdentidadeWifi;
        _ultimaIdentidadeWifi = identidade;

        if (anterior is not null && !string.Equals(anterior, identidade, StringComparison.Ordinal))
        {
            eventos.Add(new EventoTransicaoTelemetria(
                TipoEventoTelemetria.WifiTrocado,
                agora,
                "Rede Wi-Fi alterada.",
                atual.IdentidadeWifiEfemera.Origem));
        }
    }

    private void AvaliarBateriaLimites(
        SnapshotSistema atual,
        DateTimeOffset agora,
        CultureInfo ptBr,
        List<EventoTransicaoTelemetria> eventos)
    {
        if (!atual.Bateria.NivelPercentual.Disponivel)
        {
            return;
        }

        var nivel = atual.Bateria.NivelPercentual.Valor;
        var emBateria = atual.Bateria.CarregadorConectado.Disponivel && !atual.Bateria.CarregadorConectado.Valor;

        AvaliarCondicaoBorda(
            TipoEventoTelemetria.BateriaLimite20Atingido,
            emBateria && nivel <= 20.0,
            !emBateria || nivel >= 23.0,
            agora,
            $"Bateria atingiu {nivel.ToString("0", ptBr)}% (limite de 20%).",
            atual.Bateria.NivelPercentual.Origem,
            eventos);

        AvaliarCondicaoBorda(
            TipoEventoTelemetria.BateriaLimite10Atingido,
            emBateria && nivel <= 10.0,
            !emBateria || nivel >= 13.0,
            agora,
            $"Bateria crítica: {nivel.ToString("0", ptBr)}% (limite de 10%).",
            atual.Bateria.NivelPercentual.Origem,
            eventos);

        var limiteConfigurado = atual.Samsung.LimiteCargaConfiguradoPercentual.Disponivel
            ? atual.Samsung.LimiteCargaConfiguradoPercentual.Valor
            : _limiares.LimiteBateriaConfiguradoPadraoPercentual;

        if (limiteConfigurado is > 0 and <= 100)
        {
            var naTomada = atual.Bateria.CarregadorConectado.Disponivel && atual.Bateria.CarregadorConectado.Valor;
            AvaliarCondicaoBorda(
                TipoEventoTelemetria.BateriaLimiteConfiguradoAtingido,
                naTomada && nivel >= limiteConfigurado,
                !naTomada || nivel <= limiteConfigurado - 3.0,
                agora,
                $"Bateria atingiu o limite configurado de carga ({limiteConfigurado}%).",
                atual.Bateria.NivelPercentual.Origem,
                eventos);
        }
    }

    private void AvaliarRecursosCriticos(
        SnapshotSistema atual,
        DateTimeOffset agora,
        CultureInfo ptBr,
        List<EventoTransicaoTelemetria> eventos)
    {
        var tempCritica = ObterMaiorTemperaturaDisponivel(atual.Termico);
        if (tempCritica.HasValue)
        {
            AvaliarCondicaoBorda(
                TipoEventoTelemetria.TemperaturaCritica,
                tempCritica.Value.Temperatura >= _limiares.TemperaturaCriticaCelsius,
                tempCritica.Value.Temperatura <= _limiares.TemperaturaCriticaCelsius - 5.0,
                agora,
                $"Temperatura crítica detectada: {tempCritica.Value.Temperatura.ToString("0.0", ptBr)} °C ({tempCritica.Value.Rotulo}).",
                tempCritica.Value.Origem,
                eventos);
        }

        if (atual.Desempenho.UsoCpuPercentual.Disponivel)
        {
            var cpu = atual.Desempenho.UsoCpuPercentual.Valor;
            AvaliarCondicaoBorda(
                TipoEventoTelemetria.CpuCritica,
                cpu >= _limiares.CpuCriticaPercentual,
                cpu <= _limiares.CpuCriticaPercentual - 5.0,
                agora,
                $"Uso crítico de CPU: {cpu.ToString("0.0", ptBr)}%.",
                atual.Desempenho.UsoCpuPercentual.Origem,
                eventos);
        }

        if (atual.Desempenho.UsoRamPercentual.Disponivel)
        {
            var ram = atual.Desempenho.UsoRamPercentual.Valor;
            AvaliarCondicaoBorda(
                TipoEventoTelemetria.RamCritica,
                ram >= _limiares.RamCriticaPercentual,
                ram <= _limiares.RamCriticaPercentual - 5.0,
                agora,
                $"Uso crítico de RAM: {ram.ToString("0.0", ptBr)}%.",
                atual.Desempenho.UsoRamPercentual.Origem,
                eventos);
        }

        var ssdEmAlerta = atual.Desempenho.UsoDiscoPercentual.Disponivel
            && atual.Desempenho.UsoDiscoPercentual.Valor >= _limiares.UsoSsdCriticoPercentual;
        var saudeCritica = atual.Desempenho.SaudeSsd.Disponivel
            && string.Equals(atual.Desempenho.SaudeSsd.Valor, "Crítico", StringComparison.OrdinalIgnoreCase);

        if (atual.Desempenho.UsoDiscoPercentual.Disponivel || atual.Desempenho.SaudeSsd.Disponivel)
        {
            var origemSsd = atual.Desempenho.UsoDiscoPercentual.Disponivel
                ? atual.Desempenho.UsoDiscoPercentual.Origem
                : atual.Desempenho.SaudeSsd.Origem;
            var detalheSsd = saudeCritica
                ? "Saúde do SSD reportada como Crítico."
                : $"Uso crítico de SSD: {atual.Desempenho.UsoDiscoPercentual.Valor.ToString("0.0", ptBr)}%.";

            AvaliarCondicaoBorda(
                TipoEventoTelemetria.SsdCritico,
                ssdEmAlerta || saudeCritica,
                !ssdEmAlerta && !saudeCritica,
                agora,
                detalheSsd,
                origemSsd,
                eventos);
        }
    }

    private void AvaliarCondicaoBorda(
        TipoEventoTelemetria tipo,
        bool condicaoAtiva,
        bool condicaoReset,
        DateTimeOffset agora,
        string descricaoPtBr,
        OrigemLeituraSensor origem,
        List<EventoTransicaoTelemetria> eventos)
    {
        if (condicaoAtiva)
        {
            if (_condicoesAtivas.Add(tipo))
            {
                eventos.Add(new EventoTransicaoTelemetria(tipo, agora, descricaoPtBr, origem));
            }
        }
        else if (condicaoReset)
        {
            _condicoesAtivas.Remove(tipo);
        }
    }

    private static (double Temperatura, string Rotulo, OrigemLeituraSensor Origem)? ObterMaiorTemperaturaDisponivel(TermicoSistema termico)
    {
        var candidatas = new List<(double Temperatura, string Rotulo, OrigemLeituraSensor Origem)>();

        if (termico.TemperaturaCpuCelsius.Disponivel)
        {
            candidatas.Add((termico.TemperaturaCpuCelsius.Valor, "CPU", termico.TemperaturaCpuCelsius.Origem));
        }

        if (termico.TemperaturaGpuCelsius.Disponivel)
        {
            candidatas.Add((termico.TemperaturaGpuCelsius.Valor, "GPU", termico.TemperaturaGpuCelsius.Origem));
        }

        if (termico.TemperaturaSsdCelsius.Disponivel)
        {
            candidatas.Add((termico.TemperaturaSsdCelsius.Valor, "SSD", termico.TemperaturaSsdCelsius.Origem));
        }

        if (termico.TemperaturaMaximaZonaAcpiCelsius.Disponivel)
        {
            candidatas.Add((termico.TemperaturaMaximaZonaAcpiCelsius.Valor, "Zona ACPI", termico.TemperaturaMaximaZonaAcpiCelsius.Origem));
        }

        if (candidatas.Count == 0)
        {
            return null;
        }

        return candidatas.OrderByDescending(c => c.Temperatura).First();
    }
}
