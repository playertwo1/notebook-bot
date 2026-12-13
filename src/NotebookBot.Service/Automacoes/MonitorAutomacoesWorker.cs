using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NotebookBot.Core;
using NotebookBot.Core.Automacoes;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram;

namespace NotebookBot.Service.Automacoes;

/// <summary>
/// Worker de automações (N6.3–N6.6): a cada 30 s avalia o ciclo do agendador protegido e as regras do /inteligente;
/// no início recupera agendamentos deixados em "Disparando" (nunca reexecuta). Avisos vão só ao dono vinculado.
/// </summary>
public sealed class MonitorAutomacoesWorker : BackgroundService
{
    public static readonly TimeSpan IntervaloPadrao = TimeSpan.FromSeconds(30);

    private readonly ILogger<MonitorAutomacoesWorker> _logger;
    private readonly IRelogio _relogio;
    private readonly GerenciadorAgendamentosProtegidos _agendador;
    private readonly ControladorInteligente _inteligente;
    private readonly ICofreCredenciais _cofre;
    private readonly ITransporteTelegram _transporte;
    private readonly GerenciadorVinculoTelegram _gerenciadorVinculo;
    private readonly ICentralAvisos? _central;

    /// <param name="central">Quando registrada (N7.4), os avisos de automação passam pela central, que guarda e reenvia.</param>
    public MonitorAutomacoesWorker(
        ILogger<MonitorAutomacoesWorker> logger,
        IRelogio relogio,
        GerenciadorAgendamentosProtegidos agendador,
        ControladorInteligente inteligente,
        ICofreCredenciais cofre,
        ITransporteTelegram transporte,
        GerenciadorVinculoTelegram gerenciadorVinculo,
        ICentralAvisos? central = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _agendador = agendador ?? throw new ArgumentNullException(nameof(agendador));
        _inteligente = inteligente ?? throw new ArgumentNullException(nameof(inteligente));
        _cofre = cofre ?? throw new ArgumentNullException(nameof(cofre));
        _transporte = transporte ?? throw new ArgumentNullException(nameof(transporte));
        _gerenciadorVinculo = gerenciadorVinculo ?? throw new ArgumentNullException(nameof(gerenciadorVinculo));
        _central = central;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await ExecutarRecuperacaoInicialAsync(stoppingToken).ConfigureAwait(false);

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

    /// <summary>
    /// Início: migra agendamentos legados da N5 (e desliga o laço antigo), recupera agendamentos deixados em "Disparando"
    /// (nunca reexecuta) e envia os avisos pendentes da outbox persistida.
    /// </summary>
    public async Task ExecutarRecuperacaoInicialAsync(CancellationToken cancellationToken)
    {
        await MigrarLegadosAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _agendador.RecuperarAposInicioAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha ao recuperar agendamentos protegidos após o início em {InstanteUtc}.", _relogio.AgoraUtc);
        }

        await DrenarAvisosAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task MigrarLegadosAsync(CancellationToken cancellationToken)
    {
        try
        {
            long dono = 0;
            try
            {
                var status = await _gerenciadorVinculo.ObterStatusAsync(cancellationToken).ConfigureAwait(false);
                dono = status.PossuiProprietarioVinculado && status.ProprietarioUserId.HasValue ? status.ProprietarioUserId.Value : 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Não foi possível ler o vínculo para migrar agendamentos legados.");
            }

            _agendador.MigrarAgendamentosLegados(dono);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha ao migrar agendamentos legados da N5 em {InstanteUtc}.", _relogio.AgoraUtc);
        }
    }

    public async Task ExecutarCicloAsync(CancellationToken cancellationToken)
    {
        await MigrarLegadosAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _agendador.AvaliarCicloAsync(_relogio.AgoraUtc, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha no ciclo do agendador protegido em {InstanteUtc}.", _relogio.AgoraUtc);
        }

        await DrenarAvisosAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var relatorio = await _inteligente.ExecutarCicloAsync(cancellationToken).ConfigureAwait(false);
            if (relatorio.Resultado == ResultadoCicloInteligente.Aplicado)
            {
                await NotificarProprietarioAsync("inteligente", relatorio.Resultado.ToString(), $"/inteligente: {relatorio.MensagemPtBr}", cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha no ciclo do /inteligente em {InstanteUtc}.", _relogio.AgoraUtc);
        }
    }

    /// <summary>
    /// Outbox: cada aviso pendente é enviado no seu próprio try; só vira "enviado" (e, para pedidos de autorização,
    /// só então começa a janela de 15 min) após o envio bem-sucedido. Falhas são reenviadas no próximo ciclo.
    /// </summary>
    public async Task DrenarAvisosAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<AvisoPendente> pendentes;
        try
        {
            pendentes = _agendador.ObterAvisosPendentes();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha ao ler os avisos pendentes em {InstanteUtc}.", _relogio.AgoraUtc);
            return;
        }

        foreach (var aviso in pendentes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await NotificarProprietarioAsync("automacao_aviso", aviso.Id.ToString("N"), aviso.TextoPtBr, cancellationToken).ConfigureAwait(false))
                {
                    _agendador.MarcarAvisoEnviado(aviso.Id);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Falha ao enviar o aviso {AvisoId}; novo envio no próximo ciclo.", aviso.Id);
            }
        }
    }

    /// <summary>
    /// Com a central, só Enviado ou Enfileirado conta como entregue. Suprimido (repetição dentro do cooldown) e
    /// Desativado (tipo desligado pelo dono) voltam ao log com o motivo e não são reenviados. Só falha de
    /// registro na central mantém a mensagem pendente para o próximo ciclo.
    /// </summary>
    private async Task<bool> NotificarProprietarioAsync(string codigoOrigem, string idOrigem, string mensagem, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mensagem))
        {
            return true;
        }

        if (_central is not null)
        {
            try
            {
                var resultado = await _central.EmitirAsync(
                    ClassificadorAlertasAvisos.ClassificarAutomacao(codigoOrigem, idOrigem, mensagem, _relogio.AgoraUtc.ToUniversalTime()),
                    cancellationToken).ConfigureAwait(false);

                if (resultado.Status is not (StatusEmissaoAviso.Enviado or StatusEmissaoAviso.EnfileiradoParaReenvio))
                {
                    _logger.LogInformation("Aviso de automação não reenviado: {Status}. {Motivo}", resultado.Status, resultado.MotivoPtBr ?? "sem motivo");
                }

                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Falha ao registrar aviso de automação na central em {InstanteUtc}.", _relogio.AgoraUtc);
                return false;
            }
        }

        try
        {
            var token = await _cofre.ObterTokenAsync(cancellationToken).ConfigureAwait(false);
            var status = await _gerenciadorVinculo.ObterStatusAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token) || !status.PossuiProprietarioVinculado || !status.ProprietarioUserId.HasValue)
            {
                return false;
            }

            await _transporte.EnviarMensagemAsync(token, status.ProprietarioUserId.Value, mensagem, cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Falha ao enviar aviso ao proprietário em {InstanteUtc}.", _relogio.AgoraUtc);
            return false;
        }
    }
}
