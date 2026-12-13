namespace NotebookBot.Core.Energia;

public enum TipoAlimentacao
{
    Tomada = 1,
    Bateria = 2
}

public enum AcaoTampa
{
    ContinuarFuncionando = 1,
    Suspender = 2,
    Hibernar = 3
}

public enum EstadoTampa
{
    Indisponivel = 0,
    Aberta = 1,
    Fechada = 2
}

public enum PlanoEnergiaBase
{
    Economico = 1,
    Equilibrado = 2,
    Desempenho = 3
}

public enum NivelNotificacaoPerfil
{
    Todas = 1,
    ApenasCriticas = 2,
    AgentesEErros = 3
}

public enum ModoPrecedenciaPerfil
{
    InteligenteAtivo = 1,
    ManualPrevalece = 2
}

public enum TipoAcaoEnergiaCritica
{
    Suspender = 1,
    Hibernar = 2,
    Reiniciar = 3,
    Desligar = 4
}

public sealed record ResultadoOperacaoEnergia(
    bool Sucesso,
    string MensagemPtBr,
    bool ModoSimulado,
    bool AvisoIndisponibilidade = false)
{
    public static ResultadoOperacaoEnergia Ok(string mensagemPtBr, bool modoSimulado = false, bool avisoIndisponibilidade = false) =>
        new(true, mensagemPtBr, modoSimulado, avisoIndisponibilidade);

    public static ResultadoOperacaoEnergia Falha(string mensagemPtBr, bool modoSimulado = false, bool avisoIndisponibilidade = false) =>
        new(false, mensagemPtBr, modoSimulado, avisoIndisponibilidade);
}

public sealed record EstadoTela(
    bool TelaApagada,
    bool SessaoBloqueada,
    int? BrilhoPercentual,
    int? TempoDesligamentoVideoAcSegundos,
    int? TempoDesligamentoVideoDcSegundos,
    bool SuspensaoInibida,
    string? MotivoInibicaoSuspensao,
    bool ModoSimulado);

public sealed record EstadoEnergiaSistema(
    AcaoTampa? AcaoTampaTomada,
    AcaoTampa? AcaoTampaBateria,
    EstadoTampa EstadoTampa,
    PlanoEnergiaBase? PlanoEnergiaAtivo,
    bool HibernacaoDisponivel,
    bool NaTomada,
    int? NivelBateriaPercentual,
    bool ModoSimulado,
    string? MotivoTampaTomadaIndisponivel = null,
    string? MotivoTampaBateriaIndisponivel = null,
    string? EsquemaEnergiaAtivoId = null);
