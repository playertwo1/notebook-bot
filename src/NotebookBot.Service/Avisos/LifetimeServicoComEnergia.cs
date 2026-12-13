using System.ServiceProcess;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NotebookBot.Core.Historico;

namespace NotebookBot.Service.Avisos;

/// <summary>
/// Lifetime do serviço Windows que também recebe os eventos de energia do SCM (PBT). Suspend vira
/// <see cref="IFonteEventosEnergiaSistema.Suspendendo"/>; ResumeAutomatic e ResumeSuspend viram
/// <see cref="IFonteEventosEnergiaSistema.Retomado"/> (o assinante deduplica a retomada dupla).
/// Registrado no lugar do lifetime padrão só quando roda como serviço (<c>Environment.UserInteractive</c> falso).
/// O Windows não distingue suspensão de hibernação neste evento.
/// </summary>
public sealed class LifetimeServicoComEnergia : WindowsServiceLifetime, IFonteEventosEnergiaSistema
{
    public LifetimeServicoComEnergia(
        IHostEnvironment environment,
        IHostApplicationLifetime applicationLifetime,
        ILoggerFactory loggerFactory,
        IOptions<HostOptions> hostOptions,
        IOptions<WindowsServiceLifetimeOptions> optionsAccessor)
        : base(environment, applicationLifetime, loggerFactory, hostOptions, optionsAccessor)
    {
        CanHandlePowerEvent = true;
    }

    public event Action? Suspendendo;

    public event Action? Retomado;

    protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
    {
        switch (powerStatus)
        {
            case PowerBroadcastStatus.Suspend:
                Suspendendo?.Invoke();
                return true;

            case PowerBroadcastStatus.ResumeAutomatic:
            case PowerBroadcastStatus.ResumeSuspend:
                Retomado?.Invoke();
                return true;

            default:
                return base.OnPowerEvent(powerStatus);
        }
    }
}
