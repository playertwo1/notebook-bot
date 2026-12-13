using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;

namespace NotebookBot.Service.Aplicativos;

/// <summary>
/// Worker periódico que executa restauração pós-reinício de aplicativos/grupos configurados,
/// monitora quedas inesperadas, agentes sem resposta/aguardando intervenção e agendamentos individuais (N5.2, N5.4, N5.5, D5).
/// Os alertas vão pela <see cref="ICentralAvisos"/> (N7.4) quando registrada; sem ela, seguem o envio direto legado.
/// </summary>
public sealed partial class MonitorAplicativosAgentesWorker : BackgroundService
{
    private static readonly TimeSpan IntervaloPadrao = TimeSpan.FromSeconds(15);

    private readonly ILogger<MonitorAplicativosAgentesWorker> _logger;
    private readonly IRelogio _relogio;
    private readonly GerenciadorAplicativosEAgentes _gerenciador;
    private readonly ICofreCredenciais _cofre;
    private readonly ITransporteTelegram _transporte;
    private readonly GerenciadorVinculoTelegram _gerenciadorVinculo;
    private readonly ICentralAvisos? _central;
    private readonly MotorAvisosTelemetria? _motorAvisos;
    private readonly IGerenciadorProcessos? _processos;

    public MonitorAplicativosAgentesWorker(
        ILogger<MonitorAplicativosAgentesWorker> logger,
        IRelogio relogio,
        GerenciadorAplicativosEAgentes gerenciador,
        ICofreCredenciais cofre,
        ITransporteTelegram transporte,
        GerenciadorVinculoTelegram gerenciadorVinculo,
        ICentralAvisos? central = null,
        MotorAvisosTelemetria? motorAvisos = null,
        IGerenciadorProcessos? processos = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _gerenciador = gerenciador ?? throw new ArgumentNullException(nameof(gerenciador));
        _cofre = cofre ?? throw new ArgumentNullException(nameof(cofre));
        _transporte = transporte ?? throw new ArgumentNullException(nameof(transporte));
        _gerenciadorVinculo = gerenciadorVinculo ?? throw new ArgumentNullException(nameof(gerenciadorVinculo));
        _central = central;
        _motorAvisos = motorAvisos;
        _processos = processos;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await ExecutarVerificacaoAgendamentosInterrompidosAsync(stoppingToken).ConfigureAwait(false);
        await ExecutarRestauracaoInicialAsync(stoppingToken).ConfigureAwait(false);

        using var timer = new PeriodicTimer(IntervaloPadrao);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            await ExecutarCicloAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>Agendamentos deixados em "Disparando" por queda do serviço viram "Interrompido" com aviso ao dono.</summary>
    public async Task ExecutarVerificacaoAgendamentosInterrompidosAsync(CancellationToken cancellationToken)
    {
        try
        {
            foreach (var alerta in _gerenciador.MarcarAgendamentosInterrompidos())
            {
                await NotificarAlertaAsync(alerta, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha ao verificar agendamentos interrompidos em {InstanteUtc}.", _relogio.AgoraUtc);
        }
    }

    /// <summary>
    /// Restauração pós-reinício: no máximo uma vez por boot do Windows. Sem sessão/bandeja, permanece pendente e é
    /// tentada de novo a cada ciclo; o dono recebe uma única notificação por boot (nunca por tentativa).
    /// </summary>
    public async Task ExecutarRestauracaoInicialAsync(CancellationToken cancellationToken)
    {
        try
        {
            var resultado = await _gerenciador.RestaurarNoBootAtualAsync(cancellationToken).ConfigureAwait(false);
            if (resultado.Estado == EstadoRestauracaoBoot.Concluida && resultado.Resultado is not null)
            {
                await NotificarMensagemAsync(resultado.Resultado.MensagemPtBr, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha ao restaurar aplicativos/grupos após reinício em {InstanteUtc}.", _relogio.AgoraUtc);
        }
    }

    public async Task ExecutarCicloAsync(CancellationToken cancellationToken)
    {
        await ExecutarRestauracaoInicialAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var alertas = await _gerenciador.ExecutarCicloMonitoramentoERecuperacaoAsync(cancellationToken).ConfigureAwait(false);
            foreach (var alerta in alertas)
            {
                await NotificarAlertaAsync(alerta, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha no ciclo de monitoramento de aplicativos e agentes em {InstanteUtc}.", _relogio.AgoraUtc);
        }

        await AvaliarConsumoAplicativosAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task AvaliarConsumoAplicativosAsync(CancellationToken cancellationToken)
    {
        if (_motorAvisos is null || _processos is null)
        {
            return;
        }

        try
        {
            var processos = await _processos.ListarProcessosAutorizadosAsync(cancellationToken).ConfigureAwait(false);
            await _motorAvisos.AvaliarAplicativosAsync(processos, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha ao avaliar consumo de aplicativos em {InstanteUtc}.", _relogio.AgoraUtc);
        }
    }

    private async Task NotificarAlertaAsync(AlertaMonitoramentoAplicativo alerta, CancellationToken cancellationToken)
    {
        if (_central is not null)
        {
            if (!string.IsNullOrWhiteSpace(alerta.MensagemPtBr))
            {
                await _central.EmitirAsync(ClassificadorAlertasAvisos.Classificar(alerta), cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        await NotificarProprietarioAsync(alerta.MensagemPtBr, cancellationToken).ConfigureAwait(false);
    }

    private async Task NotificarMensagemAsync(string mensagem, CancellationToken cancellationToken)
    {
        if (_central is not null)
        {
            if (!string.IsNullOrWhiteSpace(mensagem))
            {
                // Restauração é uma vez por boot: a chave usa o instante de início do sistema (minuto), não a mensagem.
                var agora = _relogio.AgoraUtc.ToUniversalTime();
                var idBoot = (agora - TimeSpan.FromMilliseconds(Environment.TickCount64)).ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);
                await _central.EmitirAsync(
                    ClassificadorAlertasAvisos.ClassificarAutomacao("restauracao_boot", idBoot, mensagem, agora),
                    cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        await NotificarProprietarioAsync(mensagem, cancellationToken).ConfigureAwait(false);
    }

    private async Task NotificarProprietarioAsync(string mensagem, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mensagem))
        {
            return;
        }

        var token = await _cofre.ObterTokenAsync(cancellationToken).ConfigureAwait(false);
        var status = await _gerenciadorVinculo.ObterStatusAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token) || !status.PossuiProprietarioVinculado || !status.ProprietarioUserId.HasValue)
        {
            return;
        }

        await _transporte.EnviarMensagemAsync(token, status.ProprietarioUserId.Value, mensagem, cancellationToken)
            .ConfigureAwait(false);
    }
}
