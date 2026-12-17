using NotebookBot.Core.Aplicativos;

namespace NotebookBot.Core.Historico;

/// <summary>Classifica alertas existentes de aplicativos e automações nos tipos 21–23 de D4 (N7.4).</summary>
public static class ClassificadorAlertasAvisos
{
    private static readonly HashSet<string> CodigosFechamentoInesperado =
    [
        "app_recuperado", "app_recuperacao_falhou", "app_recuperacao_limite_atingido", "agendamento_interrompido"
    ];

    /// <summary>
    /// Mapeamento: fechamento inesperado → 21; sem resposta → 22; demais atenções de agentes, agendamentos e
    /// automações (inclusive confirmações pedidas pelo Telegram) → 23 com severidade Atenção. A chave é o código de origem.
    /// </summary>
    public static AvisoSolicitado Classificar(AlertaMonitoramentoAplicativo alerta)
    {
        ArgumentNullException.ThrowIfNull(alerta);
        var tipo = CodigosFechamentoInesperado.Contains(alerta.Codigo)
            ? TipoAviso.AppFechadoInesperadamente
            : alerta.Codigo is "app_sem_resposta" or "agente_semresposta"
                ? TipoAviso.AppSemResposta
                : TipoAviso.ConfirmacaoAberturaApp;

        return new AvisoSolicitado(
            tipo,
            $"{alerta.Codigo}|{alerta.Aplicativo}",
            alerta.MensagemPtBr,
            SeveridadeAviso.Atencao,
            alerta.OcorridoEmUtc);
    }

    /// <summary>
    /// Mensagem de automação (agendador protegido, /inteligente e restauração) como confirmação/atenção (tipo 23).
    /// A chave é estável: código de origem + id do agendamento, aviso ou app. Nunca a mensagem, que muda com o texto.
    /// </summary>
    public static AvisoSolicitado ClassificarAutomacao(string codigoOrigem, string idOrigem, string mensagemPtBr, DateTimeOffset agoraUtc)
        => new(TipoAviso.ConfirmacaoAberturaApp, $"{codigoOrigem}|{idOrigem}", mensagemPtBr, SeveridadeAviso.Atencao, agoraUtc);
}
