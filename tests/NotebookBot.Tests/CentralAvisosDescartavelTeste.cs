using System.Collections.Concurrent;
using NotebookBot.Core.Historico;

namespace NotebookBot.Tests;

/// <summary>
/// Central de avisos para hosts reais de teste que não testam avisos: aceita e guarda, sem enviar ao Telegram.
/// Evita que avisos derivados dos coletores reais da máquina (disco, bateria, início do serviço) disputem o
/// transporte falso com as mensagens que o teste observa.
/// </summary>
internal sealed class CentralAvisosDescartavelTeste : ICentralAvisos
{
    private readonly ConcurrentQueue<AvisoSolicitado> _recebidos = new();

    public IReadOnlyList<AvisoSolicitado> Recebidos => [.. _recebidos];

    public Task<ResultadoEmissaoAviso> EmitirAsync(AvisoSolicitado aviso, CancellationToken cancellationToken = default)
    {
        _recebidos.Enqueue(aviso);
        return Task.FromResult(new ResultadoEmissaoAviso(StatusEmissaoAviso.Descartado, "Central de teste: aviso não enviado."));
    }

    public bool EstaAtivo(TipoAviso tipo) => true;

    public bool DefinirAtivo(TipoAviso tipo, bool ativo) => true;
}
