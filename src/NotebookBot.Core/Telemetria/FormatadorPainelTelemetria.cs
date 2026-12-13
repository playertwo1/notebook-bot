using System.Globalization;
using System.Text;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Telegram;

namespace NotebookBot.Core.Telemetria;

/// <summary>
/// Formata os painéis /status (resumido) e /statuscompleto (detalhado) em pt-BR diferenciando Medido/Estimado/Indisponível (D3, D8, D18).
/// </summary>
public static class FormatadorPainelTelemetria
{
    public static string FormatarStatusResumido(
        StatusVinculoTelegram statusVinculo,
        int quantidadeAgendamentosPreservados,
        SnapshotSistema? snapshot)
    {
        var ptBr = CultureInfo.GetCultureInfo("pt-BR");
        var botTexto = string.IsNullOrWhiteSpace(statusVinculo.BotUsername)
            ? "não identificado"
            : $"@{SanitizadorLogSeguro.SanitizarTexto(statusVinculo.BotUsername, 64)}";

        var sb = new StringBuilder();
        sb.AppendLine($"{IdentidadeProduto.NomeProduto} — Estado do canal:");
        sb.AppendLine($"Bot: {botTexto} | Sessão ativa: v{statusVinculo.VersaoSessao} | Proprietário vinculado: ID {statusVinculo.ProprietarioUserId}");
        sb.AppendLine($"Regra D20: comandos > {AvaliadorExpiracaoComandos.LimiteExpiracaoPadrao.TotalSeconds:0}s são descartados | Agendamentos confirmados preservados: {quantidadeAgendamentosPreservados}");

        if (snapshot is null)
        {
            sb.Append("Telemetria: Indisponível (coletor não inicializado)");
            return sb.ToString();
        }

        sb.AppendLine($"Coleta UTC: {snapshot.ColetadoEmUtc:yyyy-MM-dd HH:mm:ss}Z");
        sb.AppendLine($"CPU: {snapshot.Desempenho.UsoCpuPercentual.FormatarPtBr(v => v.ToString("0.0", ptBr))} | RAM: {snapshot.Desempenho.UsoRamPercentual.FormatarPtBr(v => v.ToString("0.0", ptBr))}");
        sb.AppendLine($"Bateria: {snapshot.Bateria.NivelPercentual.FormatarPtBr(v => v.ToString("0", ptBr))} | Carregador: {FormatarBool(snapshot.Bateria.CarregadorConectado, "Conectado", "Desconectado")}");
        sb.AppendLine($"SSD livre: {snapshot.Desempenho.DiscoLivreGb.FormatarPtBr(v => v.ToString("0.0", ptBr))} | Temp. ACPI: {snapshot.Termico.TemperaturaMaximaZonaAcpiCelsius.FormatarPtBr(v => v.ToString("0.0", ptBr))}");
        sb.Append($"Rede: {snapshot.Rede.TipoConexao.FormatarPtBr()} | Internet: {FormatarBool(snapshot.Rede.InternetDisponivel, "Online", "Offline")}");
        return sb.ToString();
    }

    public static string FormatarStatusCompleto(
        StatusVinculoTelegram statusVinculo,
        int quantidadeAgendamentosPreservados,
        SnapshotSistema? snapshot)
    {
        var ptBr = CultureInfo.GetCultureInfo("pt-BR");
        var sb = new StringBuilder();
        sb.AppendLine($"{IdentidadeProduto.NomeProduto} — /statuscompleto");
        sb.AppendLine($"Sessão v{statusVinculo.VersaoSessao} | Agendamentos preservados: {quantidadeAgendamentosPreservados}");

        if (snapshot is null)
        {
            sb.Append("Telemetria: Indisponível (coletor não inicializado)");
            return sb.ToString();
        }

        sb.AppendLine($"Coleta UTC: {snapshot.ColetadoEmUtc:yyyy-MM-dd HH:mm:ss}Z");
        sb.AppendLine();
        sb.AppendLine("Desempenho:");
        sb.AppendLine($"- CPU: {snapshot.Desempenho.UsoCpuPercentual.FormatarPtBr(v => v.ToString("0.0", ptBr))}");
        sb.AppendLine($"- GPU: {snapshot.Desempenho.UsoGpuPercentual.FormatarPtBr(v => v.ToString("0.0", ptBr))} ({snapshot.Desempenho.NomeGpu.FormatarPtBr()})");
        sb.AppendLine($"- RAM: {snapshot.Desempenho.RamUsadaGb.FormatarPtBr(v => v.ToString("0.0", ptBr))} / {snapshot.Desempenho.RamTotalGb.FormatarPtBr(v => v.ToString("0.0", ptBr))} ({snapshot.Desempenho.UsoRamPercentual.FormatarPtBr(v => v.ToString("0.0", ptBr))})");
        sb.AppendLine($"- SSD livre/total: {snapshot.Desempenho.DiscoLivreGb.FormatarPtBr(v => v.ToString("0.0", ptBr))} / {snapshot.Desempenho.DiscoTotalGb.FormatarPtBr(v => v.ToString("0.0", ptBr))} ({snapshot.Desempenho.UsoDiscoPercentual.FormatarPtBr(v => v.ToString("0.0", ptBr))})");
        sb.AppendLine($"- Saúde SSD: {snapshot.Desempenho.SaudeSsd.FormatarPtBr()}");
        sb.AppendLine($"- Tempo ligado: {snapshot.Desempenho.TempoLigado.FormatarPtBr(t => $"{(int)t.TotalHours}h {t.Minutes:00}m")}");

        if (snapshot.Desempenho.TopConsumidoresRam.Count > 0)
        {
            sb.AppendLine("- Top consumidores RAM:");
            foreach (var proc in snapshot.Desempenho.TopConsumidoresRam)
            {
                var origem = proc.Origem == OrigemLeituraSensor.Estimado ? "Estimado" : "Medido";
                sb.AppendLine($"  • {SanitizadorLogSeguro.SanitizarTexto(proc.Nome, 40)}: {proc.MemoriaMb.ToString("0.0", ptBr)} MB [{origem}]");
            }
        }
        else
        {
            sb.AppendLine("- Top consumidores RAM: Indisponível");
        }

        sb.AppendLine();
        sb.AppendLine("Bateria e Energia:");
        sb.AppendLine($"- Nível: {snapshot.Bateria.NivelPercentual.FormatarPtBr(v => v.ToString("0", ptBr))} | Carregador: {FormatarBool(snapshot.Bateria.CarregadorConectado, "Conectado", "Desconectado")}");
        sb.AppendLine($"- Ciclos: {snapshot.Bateria.Ciclos.FormatarPtBr()} | Desgaste: {snapshot.Bateria.DesgastePercentual.FormatarPtBr(v => v.ToString("0.0", ptBr))}");
        sb.AppendLine($"- Capacidade original/atual: {snapshot.Bateria.CapacidadeOriginalMwh.FormatarPtBr(v => v.ToString("0", ptBr))} / {snapshot.Bateria.CapacidadeAtualMwh.FormatarPtBr(v => v.ToString("0", ptBr))}");
        sb.AppendLine($"- Taxa carga/descarga: {snapshot.Bateria.TaxaCargaDescargaWatts.FormatarPtBr(v => v.ToString("0.00", ptBr))} | Sistema: {snapshot.Bateria.ConsumoSistemaWatts.FormatarPtBr(v => v.ToString("0.00", ptBr))}");
        sb.AppendLine($"- Tempo restante: {snapshot.Bateria.TempoRestante.FormatarPtBr(t => $"{(int)t.TotalHours}h {t.Minutes:00}m")}");

        sb.AppendLine();
        sb.AppendLine("Térmico:");
        sb.AppendLine($"- CPU: {snapshot.Termico.TemperaturaCpuCelsius.FormatarPtBr(v => v.ToString("0.0", ptBr))}");
        sb.AppendLine($"- GPU: {snapshot.Termico.TemperaturaGpuCelsius.FormatarPtBr(v => v.ToString("0.0", ptBr))}");
        sb.AppendLine($"- SSD: {snapshot.Termico.TemperaturaSsdCelsius.FormatarPtBr(v => v.ToString("0.0", ptBr))}");
        sb.AppendLine($"- Zona ACPI máx.: {snapshot.Termico.TemperaturaMaximaZonaAcpiCelsius.FormatarPtBr(v => v.ToString("0.0", ptBr))}");

        sb.AppendLine();
        sb.AppendLine("Rede e Samsung:");
        sb.AppendLine($"- Internet: {FormatarBool(snapshot.Rede.InternetDisponivel, "Online", "Offline")} | Tipo: {snapshot.Rede.TipoConexao.FormatarPtBr()}");
        sb.AppendLine($"- Wi-Fi: {FormatarBool(snapshot.Rede.WifiConectado, "Conectado", "Desconectado")} | Link: {snapshot.Rede.VelocidadeLinkMbps.FormatarPtBr(v => v.ToString("0", ptBr))}");
        sb.AppendLine($"- Tráfego (down/up): {snapshot.Rede.TaxaDownloadKbps.FormatarPtBr(v => v.ToString("0.0", ptBr))} / {snapshot.Rede.TaxaUploadKbps.FormatarPtBr(v => v.ToString("0.0", ptBr))}");
        sb.AppendLine($"- Samsung proteção bateria: {FormatarBool(snapshot.Samsung.ProtecaoBateriaAtiva, "Ativa", "Inativa")} | Limite: {snapshot.Samsung.LimiteCargaConfiguradoPercentual.FormatarPtBr()}");

        sb.AppendLine();
        sb.Append("Coletores: ");
        sb.Append(string.Join(", ", snapshot.DiagnosticosColetores.Select(d => $"{d.NomeColetor}={d.Estado}")));

        return sb.ToString();
    }

    private static string FormatarBool(ValorTelemetria<bool> campo, string textoTrue, string textoFalse)
    {
        return campo.FormatarPtBr(v => v ? textoTrue : textoFalse);
    }
}
