namespace NotebookBot.Core.Telegram;

public enum TipoChatTelegram
{
    Privado = 1,
    Grupo = 2,
    Supergrupo = 3,
    Canal = 4
}

public enum TipoAtualizacaoTelegram
{
    Mensagem = 1,
    CallbackQuery = 2,
    Ignorada = 3
}

public sealed record BotaoInlineTelegram(
    string TextoPtBr,
    string DadosCallback);

public sealed record IdentidadeBotTelegram(
    long BotId,
    string Username,
    string NomeExibicao);

public sealed record AtualizacaoTelegram(
    long AtualizacaoId,
    TipoAtualizacaoTelegram Tipo,
    long ChatId,
    TipoChatTelegram TipoChat,
    long UserId,
    string? Username,
    string? NomeExibicao,
    string? TextoMensagem,
    string? CallbackId,
    string? DadosCallback,
    DateTimeOffset? EnviadoEmUtc,
    DateTimeOffset? DataMensagemOrigemUtc = null,
    long? MensagemId = null);

public sealed record TentativaNaoAutorizadaTelegram(
    DateTimeOffset OcorridoEmUtc,
    long UserId,
    long ChatId,
    TipoChatTelegram TipoChat,
    TipoAtualizacaoTelegram TipoAtualizacao,
    string ResumoSeguro);

public sealed record ResultadoProcessamentoAtualizacao(
    bool Autorizada,
    bool DescartadaPorExpiracao,
    string? RespostaEnviadaPtBr,
    TentativaNaoAutorizadaTelegram? TentativaNaoAutorizada,
    IReadOnlyList<AgendamentoConfirmado> AgendamentosPreservados,
    bool RetomadoSemReexecutar = false,
    bool ResultadoIncerto = false);

public sealed record SolicitacaoVinculoPendente(
    Guid SolicitacaoId,
    long UserId,
    string? Username,
    string? NomeExibicao,
    DateTimeOffset SolicitadoEmUtc,
    DateTimeOffset ExpiraEmUtc,
    bool EhTrocaProprietario);

public sealed record DesafioVinculoGerado(
    string CodigoTemporario,
    DateTimeOffset CriadoEmUtc,
    DateTimeOffset ExpiraEmUtc,
    bool EhTrocaProprietario);

public sealed record StatusVinculoTelegram(
    bool PossuiTokenConfigurado,
    long? BotId,
    string? BotUsername,
    bool PossuiProprietarioVinculado,
    long? ProprietarioUserId,
    string? ProprietarioUsername,
    Guid? SessaoAtivaId,
    long VersaoSessao,
    bool PossuiDesafioAtivo,
    DateTimeOffset? DesafioExpiraEmUtc,
    SolicitacaoVinculoPendente? SolicitacaoPendente);

public sealed record ResultadoRotacaoToken(
    bool Sucesso,
    IdentidadeBotTelegram? IdentidadeBot,
    string MensagemSeguraPtBr)
{
    public override string ToString() =>
        $"ResultadoRotacaoToken(Sucesso={Sucesso}, BotId={IdentidadeBot?.BotId})";
}
