using System.Security.Principal;
using System.Text;
using System.Text.Json;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;

namespace NotebookBot.Core.Energia;

public sealed record PendenciasRestauracaoDuraveis(
    bool TampaTomada = false,
    bool TampaBateria = false,
    bool ReacenderTela = false,
    bool InibicaoSuspensao = false)
{
    public bool PossuiAlguma => TampaTomada || TampaBateria || ReacenderTela || InibicaoSuspensao;
}

public sealed record EstadoDuravelModoAutonomo
{
    public const int VersaoAtualEsquema = 1;

    public int VersaoEsquema { get; init; } = VersaoAtualEsquema;
    public bool ModoAutonomoAtivo { get; init; }
    public DateTimeOffset? AutonomoIniciadoEmUtc { get; init; }
    public DateTimeOffset? AutonomoExpiraEmUtc { get; init; }
    public int NivelCriticoBateriaPercentual { get; init; } = 10;
    public EstadoAnteriorModoAutonomo? SnapshotOriginal { get; init; }
    public PendenciasRestauracaoDuraveis Pendencias { get; init; } = new();
    public AcaoTampa? ValorTemporarioTampaTomada { get; init; }
    public AcaoTampa? ValorTemporarioTampaBateria { get; init; }
    public DateTimeOffset AtualizadoEmUtc { get; init; }
}

/// <summary>
/// Persistência durável do snapshot original e das pendências temporárias do modo autônomo.
/// </summary>
public interface IRepositorioEstadoModosEnergia
{
    EstadoDuravelModoAutonomo? CarregarSeExistir();

    Task SalvarAsync(EstadoDuravelModoAutonomo estado, CancellationToken cancellationToken = default);
}

/// <summary>
/// Repositório local atômico com ACL NTFS restrita para registro pré-escrita e recuperação pós-reinício do modo autônomo.
/// </summary>
public sealed class RepositorioEstadoModosEnergia : IRepositorioEstadoModosEnergia
{
    private static readonly JsonSerializerOptions OpcoesJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _caminhoDiretorio;
    private readonly string _caminhoArquivo;
    private readonly SecurityIdentifier? _sidCriador;
    private readonly SemaphoreSlim _semaforo = new(1, 1);

    public RepositorioEstadoModosEnergia(string caminhoDiretorio, SecurityIdentifier? sidCriador = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caminhoDiretorio);

        _caminhoDiretorio = Path.GetFullPath(caminhoDiretorio);
        _caminhoArquivo = Path.Combine(_caminhoDiretorio, "estado-modos-energia.json");
        _sidCriador = sidCriador;
    }

    public string CaminhoDiretorio => _caminhoDiretorio;
    public string CaminhoArquivo => _caminhoArquivo;

    public EstadoDuravelModoAutonomo? CarregarSeExistir()
    {
        if (!File.Exists(_caminhoArquivo))
        {
            return null;
        }

        var json = File.ReadAllText(_caminhoArquivo, Encoding.UTF8);
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidDataException("O registro durável de modos de energia está vazio ou corrompido.");
        }

        var estado = JsonSerializer.Deserialize<EstadoDuravelModoAutonomo>(json, OpcoesJson);
        if (estado is null || estado.VersaoEsquema <= 0)
        {
            throw new InvalidDataException("O registro durável de modos de energia possui esquema inválido.");
        }

        return Sanitizar(estado);
    }

    public async Task SalvarAsync(EstadoDuravelModoAutonomo estado, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(estado);

        var sanitizado = Sanitizar(estado);
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(sanitizado, OpcoesJson));

        await _semaforo.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            FabricaAclArquivosWindows.GarantirDiretorioRestrito(_caminhoDiretorio, _sidCriador);

            var caminhoTemporario = Path.Combine(_caminhoDiretorio, $".tmp-modos-energia-{Guid.NewGuid():N}.json");
            try
            {
                await using (var fluxo = new FileStream(
                    caminhoTemporario,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    useAsync: true))
                {
                    await fluxo.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                    await fluxo.FlushAsync(cancellationToken).ConfigureAwait(false);
                    fluxo.Flush(flushToDisk: true);
                }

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

    private static EstadoDuravelModoAutonomo Sanitizar(EstadoDuravelModoAutonomo estado)
    {
        var snapshot = estado.SnapshotOriginal is null
            ? null
            : estado.SnapshotOriginal with
            {
                EsquemaEnergiaOriginalId = string.IsNullOrWhiteSpace(estado.SnapshotOriginal.EsquemaEnergiaOriginalId)
                    ? null
                    : SanitizadorLogSeguro.SanitizarTexto(estado.SnapshotOriginal.EsquemaEnergiaOriginalId.Trim(), 64)
            };

        return estado with
        {
            VersaoEsquema = EstadoDuravelModoAutonomo.VersaoAtualEsquema,
            NivelCriticoBateriaPercentual = estado.NivelCriticoBateriaPercentual is >= 5 and <= 50
                ? estado.NivelCriticoBateriaPercentual
                : 10,
            SnapshotOriginal = snapshot,
            Pendencias = estado.Pendencias ?? new PendenciasRestauracaoDuraveis(),
            AtualizadoEmUtc = estado.AtualizadoEmUtc.ToUniversalTime()
        };
    }
}

internal sealed class RepositorioEstadoModosEnergiaEmMemoria : IRepositorioEstadoModosEnergia
{
    private readonly object _trava = new();
    private EstadoDuravelModoAutonomo? _estado;

    public EstadoDuravelModoAutonomo? CarregarSeExistir()
    {
        lock (_trava)
        {
            return _estado;
        }
    }

    public Task SalvarAsync(EstadoDuravelModoAutonomo estado, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(estado);
        lock (_trava)
        {
            _estado = estado;
        }

        return Task.CompletedTask;
    }
}
