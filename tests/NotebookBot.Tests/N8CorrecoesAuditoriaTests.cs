using NotebookBot.Core;
using NotebookBot.Core.Painel;
using NotebookBot.Tray.Painel;
using Xunit;

namespace NotebookBot.Tests;

/// <summary>Regressões da auditoria independente do CP8 (N8). Cada item tem seu próprio grupo de testes.</summary>
public sealed class N8CorrecoesAuditoriaTests
{
    private static readonly DateTimeOffset InicioUtc = new(2026, 12, 13, 14, 32, 0, TimeSpan.Zero);

    // ---------- Item 1: ícone da bandeja sincronizado por evento, sem timer ----------

    [Fact]
    public async Task Item1_AoConectar_BuscaUmaVezEIconeFicaConectado()
    {
        var cliente = new ClienteCp8Falso(EstadoIconeBandeja.Conectado);
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), new ConfirmadorCp8Falso());
        var sincronizador = new SincronizadorIconeBandeja(contexto);

        await sincronizador.AoConectarAsync();

        Assert.Equal(1, cliente.ChamadasObter);
        Assert.Equal(EstadoIconeBandeja.Conectado, contexto.EstadoIcone);
    }

    [Fact]
    public async Task Item1_PainelInvalidado_ComJanelaEPainelCompactoFechados_BuscaUmaVezEIconeVaiParaAlerta()
    {
        var cliente = new ClienteCp8Falso(EstadoIconeBandeja.Alerta);
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), new ConfirmadorCp8Falso());
        var sincronizador = new SincronizadorIconeBandeja(contexto);

        await sincronizador.AoPainelInvalidadoAsync();

        Assert.Equal(1, cliente.ChamadasObter);
        Assert.Equal(EstadoIconeBandeja.Alerta, contexto.EstadoIcone);
    }

    [Fact]
    public async Task Item1_SemEvento_NenhumaBuscaAoLongoDoTempo()
    {
        var cliente = new ClienteCp8Falso(EstadoIconeBandeja.Conectado);
        var contexto = new ContextoPainel(cliente, new RelogioFalso(InicioUtc), new ConfirmadorCp8Falso());
        _ = new SincronizadorIconeBandeja(contexto);

        await Task.Delay(TimeSpan.FromMilliseconds(150));

        Assert.Equal(0, cliente.ChamadasObter);
        Assert.Equal(EstadoIconeBandeja.SemContato, contexto.EstadoIcone);
    }

    // ---------- Fakes e utilitários compartilhados ----------

    private static PainelServicoIpc PainelCp8(EstadoIconeBandeja estado)
        => new(
            Versao: ContratoPainel.Versao,
            GeradoEmUtc: InicioUtc,
            NomeDispositivo: "Dispositivo de teste",
            EstadoIcone: estado,
            ResumoEstadoPtBr: "Resumo de teste.",
            PerfilAtivoPtBr: "Equilibrado",
            ModoAutonomoAtivo: false,
            TelaApagada: false,
            EstadoTampaPtBr: "Tampa aberta",
            Indicadores: [],
            SeriesUltimaHora: [],
            Perfis: [],
            Agendamentos: [],
            AvisosRecentes: [],
            Aplicativos: [],
            Agentes: [],
            ContagemEmAndamento: null);

    private sealed class ClienteCp8Falso : IClientePainelBandeja
    {
        private readonly EstadoIconeBandeja _estado;

        public ClienteCp8Falso(EstadoIconeBandeja estado)
        {
            _estado = estado;
        }

        public int ChamadasObter { get; private set; }

        public event Action? PainelInvalidado
        {
            add { }
            remove { }
        }

        public Task<PainelServicoIpc> ObterPainelAsync(CancellationToken cancellationToken)
        {
            ChamadasObter++;
            return Task.FromResult(PainelCp8(_estado));
        }

        public Task<ResultadoAcaoPainelIpc> ExecutarAcaoAsync(SolicitacaoAcaoPainelIpc solicitacao, CancellationToken cancellationToken)
            => Task.FromResult(new ResultadoAcaoPainelIpc(solicitacao.IdSolicitacao, true, "ok"));
    }

    private sealed class ConfirmadorCp8Falso : IConfirmadorLocal
    {
        public bool Confirmar(string titulo, string mensagem) => false;
    }
}
