using System.Globalization;
using NotebookBot.Core.Historico;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Manipulador de comandos de histórico (/grafico, /relatorio, /exportar), tarifa (/tarifa) e avisos (/avisos).
/// </summary>
internal sealed class ManipuladorComandosHistoricoEAvisosTelegram
{
    private readonly ComandosHistoricoTelegram? _comandosHistorico;
    private readonly ComandosAvisosTelegram? _comandosAvisos;
    private readonly ProvedorOpcoesHistorico? _provedorOpcoesHistorico;

    public ManipuladorComandosHistoricoEAvisosTelegram(
        IAnaliticoHistorico? analiticoHistorico,
        IRelogio? relogio,
        ICentralAvisos? central,
        ProvedorOpcoesHistorico? provedorOpcoesHistorico)
    {
        _comandosAvisos = central is null ? null : new ComandosAvisosTelegram(central);
        _comandosHistorico = analiticoHistorico is null
            ? null
            : new ComandosHistoricoTelegram(analiticoHistorico, relogio ?? new RelogioSistema(), () => TimeZoneInfo.Local);
        _provedorOpcoesHistorico = provedorOpcoesHistorico;
    }

    public Task<RespostaMidiaTelegram> ProcessarComandoHistoricoAsync(
        string? textoCompleto,
        string comandoNormalizado,
        CancellationToken cancellationToken)
    {
        if (_comandosHistorico is null)
        {
            return Task.FromResult(new RespostaMidiaTelegram("Histórico local não configurado neste serviço. Nada foi enviado.", []));
        }

        return _comandosHistorico.ProcessarAsync(textoCompleto, comandoNormalizado, cancellationToken);
    }

    public string ProcessarComandoAvisos(string[] argumentos) =>
        _comandosAvisos is null ? "Central de avisos não configurada." : _comandosAvisos.Processar(argumentos);

    public string DescreverHistoricoPainel()
    {
        var linhas = new List<string>
        {
            "Histórico e relatórios:",
            _comandosHistorico is not null
                ? "Histórico local: disponível."
                : "Histórico local: não configurado neste serviço."
        };

        if (_provedorOpcoesHistorico is not null)
        {
            var cultura = CultureInfo.GetCultureInfo("pt-BR");
            linhas.Add($"Tarifa atual: R$ {_provedorOpcoesHistorico.Atual.TarifaKwhReais.ToString("0.00", cultura)}/kWh (ajuste com /tarifa [valor]).");
        }

        linhas.Add("Toque em um botão abaixo para receber o relatório, gráfico PNG ou exportação direto no chat (leitura, sem confirmação).");
        linhas.Add("Outros períodos ou métricas: /relatorio, /grafico, /exportar.");
        return string.Join(Environment.NewLine, linhas);
    }

    public string ProcessarComandoTarifa(string? textoCompleto)
    {
        if (_provedorOpcoesHistorico is null)
        {
            return "Histórico local não configurado neste serviço. Nada foi alterado.";
        }

        var argumentos = (textoCompleto ?? string.Empty)
            .Trim()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .ToArray();

        var cultura = CultureInfo.GetCultureInfo("pt-BR");
        var atual = _provedorOpcoesHistorico.Atual.TarifaKwhReais;
        if (argumentos.Length == 0)
        {
            return $"Tarifa atual: R$ {atual.ToString("0.00", cultura)} por kWh (usada no custo estimado do histórico).";
        }

        if (argumentos.Length > 1 || !TentarInterpretarTarifa(argumentos[0], out var valor))
        {
            return "Uso: /tarifa [valor em reais por kWh, ex.: 0,85]";
        }

        if (valor < RepositorioConfiguracaoHistorico.TarifaMinimaReais || valor > RepositorioConfiguracaoHistorico.TarifaMaximaReais)
        {
            return "A tarifa deve estar entre 0,01 e 10,00 R$/kWh. Nada foi alterado.";
        }

        try
        {
            _provedorOpcoesHistorico.DefinirTarifa(valor);
            return $"Tarifa definida: R$ {valor.ToString("0.00", cultura)} por kWh. Gravada e válida a partir de agora.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Não foi possível gravar a tarifa agora; a tarifa anterior (R$ {atual.ToString("0.00", cultura)}/kWh) continua valendo.";
        }
    }

    private static bool TentarInterpretarTarifa(string texto, out decimal valor)
    {
        var normalizado = texto.Replace(',', '.');
        return decimal.TryParse(normalizado, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out valor);
    }
}
