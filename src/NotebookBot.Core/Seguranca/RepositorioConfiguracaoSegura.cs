using System.Security.Principal;
using System.Text.Json;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Seguranca;

/// <summary>
/// Repositório de persistência segura de configuração SID e vínculo Telegram com ACL NTFS restrita (N2.2, D10, D21).
/// </summary>
public sealed class RepositorioConfiguracaoSegura
{
    private static readonly JsonSerializerOptions OpcoesJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _caminhoDiretorio;
    private readonly string _caminhoArquivo;
    private readonly SecurityIdentifier? _sidCriador;
    private readonly SemaphoreSlim _semaforo = new(1, 1);

    public RepositorioConfiguracaoSegura(string caminhoDiretorio, SecurityIdentifier? sidCriador = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoDiretorio);

        _caminhoDiretorio = Path.GetFullPath(caminhoDiretorio);
        _caminhoArquivo = Path.Combine(_caminhoDiretorio, "configuracao-seguranca.json");
        _sidCriador = sidCriador;
    }

    public string CaminhoDiretorio => _caminhoDiretorio;
    public string CaminhoArquivo => _caminhoArquivo;

    public static string ObterDiretorioDadosServicoPadrao()
    {
        var baseComum = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        return Path.Combine(baseComum, "NotebookBot", "Service");
    }

    public static string ObterDiretorioDadosBandejaPadrao()
    {
        var baseLocal = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(baseLocal, "NotebookBot", "Tray");
    }

    /// <summary>
    /// Lê a configuração persistida se o arquivo existir, sem criar diretórios ou alterar o host.
    /// </summary>
    public ConfiguracaoSegurancaPersistida? CarregarSeExistir()
    {
        if (!File.Exists(_caminhoArquivo))
        {
            return null;
        }

        var json = File.ReadAllText(_caminhoArquivo);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        var configuracao = JsonSerializer.Deserialize<ConfiguracaoSegurancaPersistida>(json, OpcoesJson);
        if (configuracao is null)
        {
            return null;
        }

        return ValidarESanitizar(configuracao);
    }

    public async Task<ConfiguracaoSegurancaPersistida?> CarregarSeExistirAsync(CancellationToken cancellationToken = default)
    {
        await _semaforo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_caminhoArquivo))
            {
                return null;
            }

            var json = await File.ReadAllTextAsync(_caminhoArquivo, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            var configuracao = JsonSerializer.Deserialize<ConfiguracaoSegurancaPersistida>(json, OpcoesJson);
            return configuracao is null ? null : ValidarESanitizar(configuracao);
        }
        finally
        {
            _semaforo.Release();
        }
    }

    public async Task SalvarAsync(
        ConfiguracaoSegurancaPersistida configuracao,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuracao);

        var validada = ValidarESanitizar(configuracao);
        var json = JsonSerializer.Serialize(validada, OpcoesJson);

        await _semaforo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            FabricaAclArquivosWindows.GarantirDiretorioRestrito(_caminhoDiretorio, _sidCriador);

            var caminhoTemporario = Path.Combine(_caminhoDiretorio, $".tmp-{Guid.NewGuid():N}.json");
            try
            {
                await File.WriteAllTextAsync(caminhoTemporario, json, cancellationToken).ConfigureAwait(false);
                FabricaAclArquivosWindows.AplicarAclArquivoRestrito(caminhoTemporario, _sidCriador);
                File.Move(caminhoTemporario, _caminhoArquivo, overwrite: true);
                FabricaAclArquivosWindows.AplicarAclArquivoRestrito(_caminhoArquivo, _sidCriador);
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
            _semaforo.Release();
        }
    }

    private static ConfiguracaoSegurancaPersistida ValidarESanitizar(ConfiguracaoSegurancaPersistida configuracao)
    {
        string? sidProprietario = null;
        if (!string.IsNullOrWhiteSpace(configuracao.SidProprietarioAutorizado))
        {
            sidProprietario = OperatingSystem.IsWindows()
                ? FabricaAclPipeWindows.ValidarSid(
                    configuracao.SidProprietarioAutorizado,
                    nameof(ConfiguracaoSegurancaPersistida.SidProprietarioAutorizado)).Value
                : configuracao.SidProprietarioAutorizado.Trim();
        }

        string? sidServidor = null;
        if (!string.IsNullOrWhiteSpace(configuracao.SidServidorEsperado))
        {
            sidServidor = OperatingSystem.IsWindows()
                ? FabricaAclPipeWindows.ValidarSid(
                    configuracao.SidServidorEsperado,
                    nameof(ConfiguracaoSegurancaPersistida.SidServidorEsperado)).Value
                : configuracao.SidServidorEsperado.Trim();
        }

        var historico = (configuracao.HistoricoEventos ?? [])
            .Select(e => e with
            {
                TipoEvento = SanitizadorLogSeguro.SanitizarTexto(e.TipoEvento, 64),
                ResumoSeguro = SanitizadorLogSeguro.SanitizarTexto(e.ResumoSeguro)
            })
            .ToArray();

        return configuracao with
        {
            VersaoEsquema = ConfiguracaoSegurancaPersistida.VersaoAtualEsquema,
            SidProprietarioAutorizado = sidProprietario,
            SidServidorEsperado = sidServidor,
            ProprietarioTelegramUsername = string.IsNullOrWhiteSpace(configuracao.ProprietarioTelegramUsername)
                ? null
                : SanitizadorLogSeguro.SanitizarTexto(configuracao.ProprietarioTelegramUsername, 64),
            BotUsername = string.IsNullOrWhiteSpace(configuracao.BotUsername)
                ? null
                : SanitizadorLogSeguro.SanitizarTexto(configuracao.BotUsername, 64),
            HistoricoEventos = historico
        };
    }
}
