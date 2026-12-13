using System.Diagnostics;
using NotebookBot.Core.Aplicativos;

namespace NotebookBot.Service.Aplicativos;

/// <summary>
/// Início do boot atual do Windows: horário de início do processo System (PID 4), com fallback para
/// o relógio menos Environment.TickCount64. Arredondado a segundos (comparação com tolerância no gerenciador).
/// </summary>
public sealed class ProvedorInicioSistemaWindows : IProvedorInicioSistema
{
    private readonly ProvedorInicioSistemaPorTickCount _alternativo = new();

    public DateTimeOffset ObterInicioSistemaUtc()
    {
        try
        {
            using var sistema = Process.GetProcessById(4);
            return ProvedorInicioSistemaPorTickCount.ArredondarSegundos(new DateTimeOffset(sistema.StartTime.ToUniversalTime(), TimeSpan.Zero));
        }
        catch
        {
            return _alternativo.ObterInicioSistemaUtc();
        }
    }
}
