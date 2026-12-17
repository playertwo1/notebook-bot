using NotebookBot.Core;
using Xunit;

namespace NotebookBot.Tests;

public sealed class AvaliadorExpiracaoComandosTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ComandoRecebidoDentroDoLimite_DeveSerAceitoSemAviso()
    {
        var relogio = new RelogioFalso(BaseUtc.AddSeconds(30));
        var avaliador = new AvaliadorExpiracaoComandos(relogio);
        var comando = new IdentidadeComando("cmd-1", "/status", 123456789L, BaseUtc);

        var resultado = avaliador.AvaliarComando(comando);

        Assert.True(resultado.Aceito);
        Assert.False(resultado.DescartadoPorExpiracao);
        Assert.Equal(StatusAvaliacaoComando.Aceito, resultado.Status);
        Assert.Equal(TimeSpan.FromSeconds(30), resultado.Atraso);
        Assert.False(resultado.DeveNotificarExpiracao);
        Assert.Null(resultado.MensagemAvisoUsuario);
    }

    [Fact]
    public void ComandoNoLimiarExatoDe60Segundos_DeveSerAceito()
    {
        var relogio = new RelogioFalso(BaseUtc.AddSeconds(60));
        var avaliador = new AvaliadorExpiracaoComandos(relogio);
        var comando = new IdentidadeComando("cmd-60s", "/statuscompleto", 123456789L, BaseUtc);

        var resultado = avaliador.AvaliarComando(comando);

        Assert.True(resultado.Aceito);
        Assert.False(resultado.DescartadoPorExpiracao);
        Assert.Equal(TimeSpan.FromSeconds(60), resultado.Atraso);
        Assert.False(resultado.DeveNotificarExpiracao);
        Assert.Null(resultado.MensagemAvisoUsuario);
    }

    [Fact]
    public void ComandoAcimaDe60SegundosPorUmTick_DeveSerDescartadoComAvisoDeExpiracao()
    {
        var atrasoUmTickAcima = TimeSpan.FromSeconds(60) + TimeSpan.FromTicks(1);
        var relogio = new RelogioFalso(BaseUtc.Add(atrasoUmTickAcima));
        var avaliador = new AvaliadorExpiracaoComandos(relogio);
        var comando = new IdentidadeComando("cmd-60s-1tick", "/suspender", 123456789L, BaseUtc);

        var resultado = avaliador.AvaliarComando(comando);

        Assert.False(resultado.Aceito);
        Assert.True(resultado.DescartadoPorExpiracao);
        Assert.Equal(StatusAvaliacaoComando.ExpiradoDescartado, resultado.Status);
        Assert.Equal(atrasoUmTickAcima, resultado.Atraso);
        Assert.True(resultado.DeveNotificarExpiracao);
        Assert.NotNull(resultado.MensagemAvisoUsuario);
        Assert.Contains("/suspender", resultado.MensagemAvisoUsuario, StringComparison.Ordinal);
        Assert.Contains("expirado", resultado.MensagemAvisoUsuario, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("60s", resultado.MensagemAvisoUsuario, StringComparison.Ordinal);
    }

    [Fact]
    public void AvancarRelogioFalsoDe60SegundosParaUmTickAcima_TransicionaDeAceitoParaDescartado()
    {
        var relogio = new RelogioFalso(BaseUtc.AddSeconds(60));
        var avaliador = new AvaliadorExpiracaoComandos(relogio);
        var comando = new IdentidadeComando("cmd-transicao", "/economico", 987654321L, BaseUtc);

        var noLimite = avaliador.AvaliarComando(comando);
        Assert.True(noLimite.Aceito);

        relogio.Avancar(TimeSpan.FromTicks(1));

        var aposUmTick = avaliador.AvaliarComando(comando);
        Assert.False(aposUmTick.Aceito);
        Assert.True(aposUmTick.DescartadoPorExpiracao);
        Assert.True(aposUmTick.DeveNotificarExpiracao);
    }

    [Fact]
    public void ComandoExpirado_DevePreservarAgendamentosPreviamenteConfirmados()
    {
        var relogio = new RelogioFalso(BaseUtc.AddMinutes(5));
        var avaliador = new AvaliadorExpiracaoComandos(relogio);
        var comandoExpirado = new IdentidadeComando("cmd-expirado", "/hibernar", 123456789L, BaseUtc);
        var agendamento1 = new AgendamentoConfirmado(
            "ag-1",
            "/desligar",
            123456789L,
            BaseUtc.AddHours(-2),
            BaseUtc.AddHours(1));
        var agendamento2 = new AgendamentoConfirmado(
            "ag-2",
            "/economico",
            123456789L,
            BaseUtc.AddMinutes(-30),
            BaseUtc.AddMinutes(10));
        var listaOriginal = new List<AgendamentoConfirmado> { agendamento1, agendamento2 };

        var resultado = avaliador.AvaliarComando(comandoExpirado, listaOriginal);
        listaOriginal.Clear();

        Assert.True(resultado.DescartadoPorExpiracao);
        Assert.True(resultado.DeveNotificarExpiracao);
        Assert.Contains("Agendamentos confirmados permanecem preservados", resultado.MensagemAvisoUsuario, StringComparison.Ordinal);
        Assert.Equal(2, resultado.AgendamentosPreservados.Count);
        Assert.Equal(agendamento1, resultado.AgendamentosPreservados[0]);
        Assert.Equal(agendamento2, resultado.AgendamentosPreservados[1]);
    }

    [Fact]
    public void AgendamentoConfirmadoHaHoras_PermanecePreservadoERespeitaHorarioDeExecucao()
    {
        var confirmadoEm = BaseUtc.AddHours(-3);
        var executarEm = BaseUtc.AddMinutes(15);
        var agendamento = new AgendamentoConfirmado("ag-longo", "/reiniciar", 123456789L, confirmadoEm, executarEm);

        var relogio = new RelogioFalso(BaseUtc);
        var avaliador = new AvaliadorExpiracaoComandos(relogio);

        var antesDoPrazo = avaliador.AvaliarAgendamentoConfirmado(agendamento);
        Assert.True(antesDoPrazo.Preservado);
        Assert.False(antesDoPrazo.DeveExecutarNoPrazo);

        relogio.DefinirUtc(executarEm);
        var noPrazo = avaliador.AvaliarAgendamentoConfirmado(agendamento);
        Assert.True(noPrazo.Preservado);
        Assert.True(noPrazo.DeveExecutarNoPrazo);
    }
}
