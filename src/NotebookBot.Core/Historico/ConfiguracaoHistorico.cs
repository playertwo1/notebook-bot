using System.Text.Json;
using System.Text.Json.Serialization;
using NotebookBot.Core.Seguranca;

namespace NotebookBot.Core.Historico;

/// <summary>
/// Configuração persistida do histórico (pendência da N7 P1): tarifa R$/kWh, retenção e intervalo de amostragem em
/// <c>config-historico.json</c> no diretório de dados. Escrita atômica com flush; leitura tolerante (campo inválido usa o padrão).
/// </summary>
public static class RepositorioConfiguracaoHistorico
{
    public const string NomeArquivo = "config-historico.json";
    public const decimal TarifaMinimaReais = 0.01m;
    public const decimal TarifaMaximaReais = 10.00m;
    public static readonly TimeSpan IntervaloMinimoAmostragem = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan IntervaloMaximoAmostragem = TimeSpan.FromMinutes(60);
    public const int DiasRetencaoMinimos = 1;
    public const int DiasRetencaoMaximos = 3650;

    private static readonly JsonSerializerOptions OpcoesJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string CaminhoArquivo(string diretorioDados) => Path.Combine(diretorioDados, NomeArquivo);

    public static OpcoesHistorico Carregar(string diretorioDados)
    {
        var padrao = OpcoesHistorico.Padrao;
        var caminho = CaminhoArquivo(diretorioDados);
        if (!File.Exists(caminho))
        {
            return padrao;
        }

        try
        {
            var arquivo = JsonSerializer.Deserialize<ArquivoConfiguracaoHistorico>(File.ReadAllText(caminho), OpcoesJson);
            if (arquivo is null)
            {
                return padrao;
            }

            return padrao with
            {
                TarifaKwhReais = arquivo.TarifaKwhReais is { } t && t >= TarifaMinimaReais && t <= TarifaMaximaReais ? t : padrao.TarifaKwhReais,
                DiasRetencaoDetalhada = arquivo.DiasRetencaoDetalhada is { } d && d >= DiasRetencaoMinimos && d <= DiasRetencaoMaximos
                    ? d
                    : padrao.DiasRetencaoDetalhada,
                IntervaloAmostragem = arquivo.IntervaloAmostragemSegundos is { } s
                    && TimeSpan.FromSeconds(s) >= IntervaloMinimoAmostragem
                    && TimeSpan.FromSeconds(s) <= IntervaloMaximoAmostragem
                        ? TimeSpan.FromSeconds(s)
                        : padrao.IntervaloAmostragem
            };
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Arquivo corrompido ou ilegível: o serviço segue com os padrões em vez de falhar na inicialização.
            return padrao;
        }
    }

    /// <summary>Grava a configuração de forma atômica: arquivo temporário com flush, depois troca. Lança IOException se falhar.</summary>
    public static void Salvar(string diretorioDados, OpcoesHistorico opcoes)
    {
        ArgumentNullException.ThrowIfNull(opcoes);
        FabricaAclArquivosWindows.GarantirDiretorioRestrito(diretorioDados);

        var caminho = CaminhoArquivo(diretorioDados);
        var temporario = $"{caminho}.{Guid.NewGuid():N}.tmp";
        var dados = new ArquivoConfiguracaoHistorico
        {
            TarifaKwhReais = opcoes.TarifaKwhReais,
            DiasRetencaoDetalhada = opcoes.DiasRetencaoDetalhada,
            IntervaloAmostragemSegundos = (int)opcoes.IntervaloAmostragem.TotalSeconds
        };

        try
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(dados, OpcoesJson));
            using (var fs = new FileStream(temporario, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            FabricaAclArquivosWindows.AplicarAclArquivoRestrito(temporario);
            File.Move(temporario, caminho, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporario))
            {
                File.Delete(temporario);
            }
        }
    }

    private sealed class ArquivoConfiguracaoHistorico
    {
        [JsonPropertyName("tarifaKwhReais")]
        public decimal? TarifaKwhReais { get; set; }

        [JsonPropertyName("diasRetencaoDetalhada")]
        public int? DiasRetencaoDetalhada { get; set; }

        [JsonPropertyName("intervaloAmostragemSegundos")]
        public int? IntervaloAmostragemSegundos { get; set; }
    }
}

/// <summary>
/// Guarda as opções vigentes do histórico. A tarifa muda em tempo de execução pelo /tarifa e é gravada no disco antes de valer.
/// </summary>
public sealed class ProvedorOpcoesHistorico
{
    private readonly object _trava = new();
    private readonly string? _diretorioDados;
    private OpcoesHistorico _atual;

    public ProvedorOpcoesHistorico(OpcoesHistorico inicial, string? diretorioDados = null)
    {
        _atual = inicial ?? throw new ArgumentNullException(nameof(inicial));
        _diretorioDados = diretorioDados;
    }

    public OpcoesHistorico Atual
    {
        get
        {
            lock (_trava)
            {
                return _atual;
            }
        }
    }

    /// <summary>
    /// Define a tarifa (R$/kWh) entre 0,01 e 10,00. Grava no disco antes de trocar o valor em memória: se a gravação falhar,
    /// a tarifa anterior continua valendo e a exceção é propagada.
    /// </summary>
    public void DefinirTarifa(decimal tarifaReais)
    {
        if (tarifaReais < RepositorioConfiguracaoHistorico.TarifaMinimaReais || tarifaReais > RepositorioConfiguracaoHistorico.TarifaMaximaReais)
        {
            throw new ArgumentOutOfRangeException(nameof(tarifaReais), "A tarifa deve estar entre 0,01 e 10,00 R$/kWh.");
        }

        lock (_trava)
        {
            var nova = _atual with { TarifaKwhReais = tarifaReais };
            if (_diretorioDados is not null)
            {
                RepositorioConfiguracaoHistorico.Salvar(_diretorioDados, nova);
            }

            _atual = nova;
        }
    }
}
