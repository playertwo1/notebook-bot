using System.Security.Principal;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Service;

/// <summary>
/// Opções do servidor IPC Named Pipe do serviço. Falha fechada quando o SID do proprietário está ausente ou inválido.
/// </summary>
public sealed class OpcoesIpcServidor
{
    public string NomePipe { get; set; } = ProtocoloIpc.NomePipePadrao;
    public string? SidProprietarioAutorizado { get; set; }
    public string? SidCriadorServidor { get; set; }
    public string? CaminhoDiretorioDados { get; set; }
    public bool PermitirLocalSystemComoCliente { get; set; }
    public bool ModoSimulado { get; set; } = true;
    public int TamanhoMaximoMensagemBytes { get; set; } = ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes;
    public PoliticaTimeoutIpc PoliticaTimeout { get; set; } = PoliticaTimeoutIpc.Padrao;
    public int NumeroMaximoInstanciasPipe { get; set; } = 4;

    public bool EstaConfigurado
    {
        get
        {
            if (string.IsNullOrWhiteSpace(SidProprietarioAutorizado))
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

    public (string NomePipeValidado, SecurityIdentifier SidProprietario, SecurityIdentifier SidCriador) Validar()
    {
        var nomePipe = ProtocoloIpc.ValidarNomePipe(NomePipe);
        ProtocoloIpc.ValidarTamanhoMaximoMensagem(TamanhoMaximoMensagemBytes);
        ArgumentNullException.ThrowIfNull(PoliticaTimeout);

        if (NumeroMaximoInstanciasPipe < 1 || NumeroMaximoInstanciasPipe > 16)
        {
            throw new ArgumentOutOfRangeException(
                nameof(NumeroMaximoInstanciasPipe),
                "O número máximo de instâncias do Named Pipe deve ficar entre 1 e 16.");
        }

        var sidProprietario = FabricaAclPipeWindows.ValidarSid(
            SidProprietarioAutorizado,
            nameof(SidProprietarioAutorizado));

        var sidCriador = string.IsNullOrWhiteSpace(SidCriadorServidor)
            ? FabricaAclPipeWindows.ObterSidUsuarioAtual()
            : FabricaAclPipeWindows.ValidarSid(SidCriadorServidor, nameof(SidCriadorServidor));

        return (nomePipe, sidProprietario, sidCriador);
    }
}
