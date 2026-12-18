using NotebookBot.Core.Telemetria;

namespace NotebookBot.Service.Telemetria;

/// <summary>
/// Coletor Windows somente leitura para indicadores Samsung (root\Samsung BiosManager) com degradação segura (N3.3).
/// Sonda <c>BiosManager</c> apenas uma vez por instância singleton.
/// </summary>
public sealed class ColetorSamsungWindows : IColetorSamsung
{
    private readonly ILeitorSamsungWmi _leitorWmi;
    private readonly object _travaCache = new();
    private SamsungSistema? _resultadoCache;

    public ColetorSamsungWindows(ILeitorSamsungWmi? leitorWmi = null)
    {
        _leitorWmi = leitorWmi ?? new LeitorSamsungWmiWindows();
    }

    public Task<SamsungSistema> ColetarAsync(CancellationToken cancellationToken)
    {
        return Task.Run(() => ColetarInterno(cancellationToken), cancellationToken);
    }

    private SamsungSistema ColetarInterno(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_travaCache)
        {
            if (_resultadoCache is not null)
            {
                return _resultadoCache;
            }

            var resultado = _leitorWmi.SondarBiosManager(cancellationToken);
            _resultadoCache = resultado;
            return resultado;
        }
    }
}
