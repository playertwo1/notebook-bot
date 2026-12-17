using NotebookBot.Core;

namespace NotebookBot.Tests;

internal sealed class RelogioFalso : IRelogio
{
    public RelogioFalso(DateTimeOffset inicioUtc)
    {
        AgoraUtc = inicioUtc.ToUniversalTime();
    }

    public DateTimeOffset AgoraUtc { get; private set; }

    public void DefinirUtc(DateTimeOffset novoHorarioUtc)
    {
        AgoraUtc = novoHorarioUtc.ToUniversalTime();
    }

    public void Avancar(TimeSpan incremento)
    {
        AgoraUtc = AgoraUtc.Add(incremento);
    }
}
