using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Aplicativos;

/// <summary>
/// Isola os controles de migração e interrupção de agendamentos legados da N5
/// mantidos para compatibilidade com estados persistidos anteriores à N6.
/// </summary>
internal sealed class AgendadorLegadoAplicativos
{
    private readonly EstadoInternoAplicativosEAgentes _estado;
    private readonly IRelogio _relogio;

    public AgendadorLegadoAplicativos(
        EstadoInternoAplicativosEAgentes estado,
        IRelogio relogio)
    {
        _estado = estado ?? throw new ArgumentNullException(nameof(estado));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
    }

    public IReadOnlyList<AgendamentoAplicativo> ListarAgendamentosLegadosPendentes()
        => _estado.ObterEstadoAtual().Agendamentos
            .Where(a => !a.Executado && !a.Cancelado && !a.Disparando && !a.Migrado)
            .ToArray();

    public void MarcarAgendamentosLegadosMigrados(IEnumerable<Guid> ids)
    {
        var alvo = ids.ToHashSet();
        if (alvo.Count == 0)
        {
            return;
        }

        lock (_estado.Trava)
        {
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
            _estado.Repositorio.Salvar(estado with
            {
                Agendamentos = estado.Agendamentos
                    .Select(a => alvo.Contains(a.Id)
                        ? a with { Migrado = true, UltimoAvisoPtBr = "Migrado para o agendador protegido (N6)." }
                        : a)
                    .ToArray(),
                AtualizadoEmUtc = _relogio.AgoraUtc.ToUniversalTime()
            });
        }
    }

    public IReadOnlyList<AlertaMonitoramentoAplicativo> MarcarAgendamentosInterrompidos()
    {
        var alertas = new List<AlertaMonitoramentoAplicativo>();
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        lock (_estado.Trava)
        {
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
            var interrompidos = estado.Agendamentos.Where(a => a.Disparando && !a.Executado && !a.Cancelado).ToArray();
            if (interrompidos.Length == 0)
            {
                return alertas;
            }

            var ids = interrompidos.Select(a => a.Id).ToHashSet();
            _estado.Repositorio.Salvar(estado with
            {
                Agendamentos = estado.Agendamentos
                    .Select(a => ids.Contains(a.Id)
                        ? a with
                        {
                            Disparando = false,
                            Executado = true,
                            Interrompido = true,
                            UltimoAvisoPtBr = "Interrompido: o serviço reiniciou durante a execução; não será reexecutado."
                        }
                        : a)
                    .ToArray(),
                AtualizadoEmUtc = agora
            });

            foreach (var a in interrompidos)
            {
                var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(a.Aplicativo);
                var tipo = a.TipoAcao == TipoAcaoAgendamentoAplicativo.Abrir ? "abertura" : "fechamento";
                alertas.Add(new AlertaMonitoramentoAplicativo(
                    a.Aplicativo,
                    "agendamento_interrompido",
                    $"Agendamento de {tipo} de '{nome}' INTERROMPIDO: o serviço reiniciou durante a execução e o resultado é incerto. Não será reexecutado; verifique o aplicativo.",
                    agora));
            }
        }

        return alertas;
    }
}
