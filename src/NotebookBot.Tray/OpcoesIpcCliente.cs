using System.Security.Principal;
using NotebookBot.Core;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Tray;

/// <summary>
/// Opções do cliente IPC Named Pipe da bandeja WPF. Falha fechada quando o SID esperado do servidor está ausente ou quando aponta para servidor remoto.
/// </summary>
public sealed class OpcoesIpcCliente
{
    public string NomeServidor { get; set; } = ProtocoloIpc.ServidorLocalObrigatorio;
    public string NomePipe { get; set; } = ProtocoloIpc.NomePipePadrao;
    public string? SidServidorEsperado { get; set; }
    public string? CaminhoDiretorioDados { get; set; }
    public string OrigemCliente { get; set; } = IdentidadeProduto.NomeProduto;
    public int TamanhoMaximoMensagemBytes { get; set; } = ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes;
    public PoliticaTimeoutIpc PoliticaTimeout { get; set; } = PoliticaTimeoutIpc.Padrao;
    public PoliticaReconexaoIpc PoliticaReconexao { get; set; } = PoliticaReconexaoIpc.Padrao;

    public bool EstaConfigurado
    {
        get
        {
            if (string.IsNullOrWhiteSpace(SidServidorEsperado))
            {
                return false;
            }

            try
            {
                Validar();
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        }
    }

    public (string NomePipeValidado, SecurityIdentifier SidServidor) Validar()
    {
        if (!string.Equals(NomeServidor?.Trim(), ProtocoloIpc.ServidorLocalObrigatorio, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Acesso remoto bloqueado: o cliente IPC aceita apenas o servidor local '.'.");
        }

        var nomePipe = ProtocoloIpc.ValidarNomePipe(NomePipe);
        ProtocoloIpc.ValidarTamanhoMaximoMensagem(TamanhoMaximoMensagemBytes);
        ArgumentNullException.ThrowIfNull(PoliticaTimeout);
        ArgumentNullException.ThrowIfNull(PoliticaReconexao);

        var sidServidor = FabricaAclPipeWindows.ValidarSid(
            SidServidorEsperado,
            nameof(SidServidorEsperado));

        return (nomePipe, sidServidor);
    }
}
