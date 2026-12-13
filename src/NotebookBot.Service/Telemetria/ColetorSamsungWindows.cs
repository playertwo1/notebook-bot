using System.Management;
using NotebookBot.Core.Telemetria;

namespace NotebookBot.Service.Telemetria;

/// <summary>
/// Coletor Windows somente leitura para indicadores Samsung (root\Samsung BiosManager) com degradação segura (N3.3).
/// </summary>
public sealed class ColetorSamsungWindows : IColetorSamsung
{
    public Task<SamsungSistema> ColetarAsync(CancellationToken cancellationToken)
    {
        return Task.Run(() => ColetarInterno(cancellationToken), cancellationToken);
    }

    private static SamsungSistema ColetarInterno(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\Samsung", "SELECT Active FROM BiosManager");
            using var colecao = searcher.Get();
            var possuiInstancia = false;
            foreach (ManagementBaseObject _ in colecao)
            {
                possuiInstancia = true;
                break;
            }

            var motivo = possuiInstancia
                ? "Propriedades de proteção de bateria Samsung Settings requerem interface específica"
                : "BiosManager em root\\Samsung sem instâncias acessíveis sem privilégio/serviço Samsung";

            return SamsungSistema.Indisponivel(EstadoColetor.Degradado, motivo);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return SamsungSistema.Indisponivel(
                EstadoColetor.Degradado,
                "Namespace root\\Samsung indisponível ou acesso negado");
        }
    }
}
