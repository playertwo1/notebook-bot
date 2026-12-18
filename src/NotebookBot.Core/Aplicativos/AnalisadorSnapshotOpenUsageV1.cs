using System.Globalization;
using System.Text.Json;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Aplicativos;

/// <summary>
/// Analisador somente leitura do contrato real SnapshotV1 publicado pela ponte local do OpenUsage Windows
/// (/companion/v1/snapshot e openusage-lan-v1). Nunca inventa percentuais nem expõe credenciais/dados pessoais.
/// </summary>
public static class AnalisadorSnapshotOpenUsageV1
{
    public const int VersaoEsquemaSuportada = 1;

    public static ResumoCotasOpenUsage AnalisarJson(string json, DateTimeOffset agoraUtc)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new ResumoCotasOpenUsage(
                Disponivel: false,
                AtualizadoEmUtc: null,
                Cotas: [],
                MensagemPtBr: "SnapshotV1 do OpenUsage está vazio.");
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new ResumoCotasOpenUsage(
                    Disponivel: false,
                    AtualizadoEmUtc: null,
                    Cotas: [],
                    MensagemPtBr: "SnapshotV1 do OpenUsage não é um objeto JSON válido.");
            }

            if (!root.TryGetProperty("schemaVersion", out var versaoEl)
                || versaoEl.ValueKind != JsonValueKind.Number
                || !versaoEl.TryGetInt32(out var schemaVersion)
                || schemaVersion != VersaoEsquemaSuportada)
            {
                return new ResumoCotasOpenUsage(
                    Disponivel: false,
                    AtualizadoEmUtc: null,
                    Cotas: [],
                    MensagemPtBr: $"Versão de contrato SnapshotV1 do OpenUsage não suportada (esperada {VersaoEsquemaSuportada}).");
            }

            DateTimeOffset? generatedAt = null;
            if (root.TryGetProperty("generatedAt", out var genEl)
                && genEl.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(
                    genEl.GetString(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var parsedGen))
            {
                generatedAt = parsedGen;
            }

            var cotas = new List<CotaProvedorOpenUsage>();
            var totalContas = 0;

            if (root.TryGetProperty("accounts", out var accountsEl) && accountsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var acc in accountsEl.EnumerateArray())
                {
                    if (acc.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var provider = LerString(acc, "provider");
                    if (string.IsNullOrWhiteSpace(provider))
                    {
                        continue;
                    }

                    totalContas++;
                    var labelConta = LerString(acc, "label");
                    var rotuloSeguroConta = !string.IsNullOrWhiteSpace(labelConta)
                        ? SanitizadorLogSeguro.SanitizarTexto(labelConta, 32)
                        : $"Conta {totalContas}";
                    var providerSeguro = SanitizadorLogSeguro.SanitizarTexto(provider.Trim().ToLowerInvariant(), 32);

                    if (!acc.TryGetProperty("limits", out var limitsEl) || limitsEl.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var lim in limitsEl.EnumerateArray())
                    {
                        if (lim.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        var metricId = LerString(lim, "metricId") ?? "metric";
                        var metricLabel = LerString(lim, "label") ?? metricId;
                        var status = (LerString(lim, "status") ?? "unknown").Trim().ToLowerInvariant();

                        double? usedPercent = null;
                        if (status != "unavailable"
                            && lim.TryGetProperty("usedPercent", out var usedEl)
                            && usedEl.ValueKind == JsonValueKind.Number
                            && usedEl.TryGetDouble(out var val))
                        {
                            usedPercent = Math.Round(Math.Clamp(val, 0, 100), 1);
                        }

                        DateTimeOffset? resetsAt = null;
                        if (lim.TryGetProperty("resetsAt", out var resetEl)
                            && resetEl.ValueKind == JsonValueKind.String
                            && DateTimeOffset.TryParse(
                                resetEl.GetString(),
                                CultureInfo.InvariantCulture,
                                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                                out var parsedReset))
                        {
                            resetsAt = parsedReset;
                        }

                        var resumoMetric = usedPercent.HasValue
                            ? $"{usedPercent.Value:0.#}% usado ({Math.Max(0, 100 - usedPercent.Value):0.#}% livre, status={status}" +
                              (resetsAt.HasValue ? $", renova {TextosUsuario.FormatarDataHoraLocal(resetsAt.Value)})" : ")")
                            : $"leitura indisponível (status={status})";

                        cotas.Add(new CotaProvedorOpenUsage(
                            Provedor: $"{providerSeguro} ({rotuloSeguroConta}) - {SanitizadorLogSeguro.SanitizarTexto(metricLabel, 32)}",
                            Plano: null,
                            UsoPercentual: usedPercent,
                            ResumoPtBr: resumoMetric));
                    }
                }
            }

            if (totalContas == 0)
            {
                return new ResumoCotasOpenUsage(
                    Disponivel: false,
                    AtualizadoEmUtc: generatedAt ?? agoraUtc.ToUniversalTime(),
                    Cotas: [],
                    MensagemPtBr: "Ponte local do OpenUsage ativa, mas nenhuma conta foi compartilhada com o Companion.");
            }

            if (cotas.Count == 0)
            {
                return new ResumoCotasOpenUsage(
                    Disponivel: false,
                    AtualizadoEmUtc: generatedAt ?? agoraUtc.ToUniversalTime(),
                    Cotas: [],
                    MensagemPtBr: $"Ponte local do OpenUsage ativa ({totalContas} conta(s)), porém ainda sem métricas de cota disponíveis.");
            }

            return new ResumoCotasOpenUsage(
                Disponivel: true,
                AtualizadoEmUtc: generatedAt ?? agoraUtc.ToUniversalTime(),
                Cotas: cotas,
                MensagemPtBr: $"Cotas lidas da ponte local do OpenUsage ({cotas.Count} métrica(s) em {totalContas} conta(s)).");
        }
        catch (JsonException)
        {
            return new ResumoCotasOpenUsage(
                Disponivel: false,
                AtualizadoEmUtc: null,
                Cotas: [],
                MensagemPtBr: "Resposta SnapshotV1 do OpenUsage contém JSON inválido.");
        }
    }

    private static string? LerString(JsonElement obj, string prop)
    {
        return obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
    }
}
