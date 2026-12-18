using NotebookBot.Core.Painel;

namespace NotebookBot.Core.Automacoes;

/// <summary>
/// Encapsula travas sincronizadas, atualizações condicionais compare-and-set, consultas
/// e fila outbox de avisos de GerenciadorAgendamentosProtegidos.
/// </summary>
internal sealed class RepositorioEstadoAgendamentosInterno
{
    private readonly IRepositorioAgendamentosProtegidos _repositorio;
    private readonly IRelogio _relogio;
    private readonly Func<TimeZoneInfo> _obterFuso;
    private readonly ISinalPainel? _sinalPainel;

    public RepositorioEstadoAgendamentosInterno(
        IRepositorioAgendamentosProtegidos repositorio,
        IRelogio relogio,
        Func<TimeZoneInfo> obterFuso,
        ISinalPainel? sinalPainel = null)
    {
        _repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _obterFuso = obterFuso ?? throw new ArgumentNullException(nameof(obterFuso));
        _sinalPainel = sinalPainel;
    }

    public object Trava { get; } = new();

    public SemaphoreSlim Ciclo { get; } = new(1, 1);

    public TimeZoneInfo FusoLocal => _obterFuso();

    public DateTimeOffset AgoraUtc => _relogio.AgoraUtc.ToUniversalTime();

    public void SinalizarPainel(string mensagem) => _sinalPainel?.Sinalizar(mensagem);

    public EstadoAgendamentosProtegidos CarregarOuCriarPadraoSobTrava() => _repositorio.CarregarOuCriarPadrao();

    public void SalvarSobTrava(EstadoAgendamentosProtegidos estado) => _repositorio.Salvar(estado);

    public IReadOnlyList<AgendamentoProtegido> Listar()
    {
        lock (Trava)
        {
            return _repositorio.CarregarOuCriarPadrao().Agendamentos
                .OrderBy(a => a.EhTerminal)
                .ThenBy(a => a.ExecutarEmUtc ?? a.ConfirmadoEmUtc)
                .ToArray();
        }
    }

    public IReadOnlyList<AgendamentoProtegido> ListarAtivos() => Listar().Where(a => !a.EhTerminal).ToArray();

    public AgendamentoProtegido? ObterPorId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var chave = id.Trim().ToLowerInvariant();
        var todos = Listar();
        var exato = todos.FirstOrDefault(a => string.Equals(a.IdCurto, chave, StringComparison.OrdinalIgnoreCase));
        if (exato is not null)
        {
            return exato;
        }

        if (chave.Length < 4)
        {
            return null;
        }

        var porPrefixo = todos.Where(a => a.IdCurto.StartsWith(chave, StringComparison.OrdinalIgnoreCase)).ToArray();
        return porPrefixo.Length == 1 ? porPrefixo[0] : null;
    }

    public AgendamentoProtegido? ObterPorGuid(Guid id)
    {
        lock (Trava)
        {
            return _repositorio.CarregarOuCriarPadrao().Agendamentos.FirstOrDefault(a => a.Id == id);
        }
    }

    public IReadOnlyList<AgendamentoConfirmado> ObterAgendamentosConfirmados()
    {
        var lista = new List<AgendamentoConfirmado>();
        foreach (var a in ListarAtivos())
        {
            if (a.UsuarioId <= 0)
            {
                continue;
            }

            lista.Add(new AgendamentoConfirmado(
                a.IdCurto,
                $"/agendar {FormatadorAgendamentosProtegidos.NomeAcao(a.Acao)}",
                a.UsuarioId,
                a.ConfirmadoEmUtc,
                a.ExecutarEmUtc ?? a.ConfirmadoEmUtc));
        }

        return lista;
    }

    public IReadOnlyList<AvisoPendente> ObterAvisosPendentes()
    {
        lock (Trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var avisos = estado.Avisos ?? [];
            var obsoletos = avisos
                .Where(a => !a.Enviado && a.Tipo == TipoAvisoAgendamento.PedidoAutorizacao && !PedidoAindaValido(estado, a))
                .Select(a => a.Id)
                .ToHashSet();
            if (obsoletos.Count > 0)
            {
                var agora = AgoraUtc;
                avisos = avisos.Select(a => obsoletos.Contains(a.Id) ? a with { Enviado = true, EnviadoEmUtc = agora } : a).ToArray();
                _repositorio.Salvar(estado with { Avisos = avisos });
            }

            return avisos.Where(a => !a.Enviado).OrderBy(a => a.CriadoEmUtc).ToArray();
        }
    }

    public void MarcarAvisoEnviado(Guid avisoId)
    {
        var agora = AgoraUtc;
        lock (Trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var avisos = estado.Avisos ?? [];
            var alvo = avisos.FirstOrDefault(a => a.Id == avisoId);
            if (alvo is null || alvo.Enviado)
            {
                return;
            }

            var atualizados = avisos.Select(a => a.Id == avisoId ? a with { Enviado = true, EnviadoEmUtc = agora } : a).ToList();
            var antigos = atualizados.Where(a => a.Enviado).OrderByDescending(a => a.EnviadoEmUtc)
                .Skip(GerenciadorAgendamentosProtegidos.MaximoAvisosEnviadosRetidos)
                .Select(a => a.Id).ToHashSet();
            atualizados.RemoveAll(a => antigos.Contains(a.Id));

            var agendamentos = estado.Agendamentos;
            if (alvo.Tipo == TipoAvisoAgendamento.PedidoAutorizacao && alvo.AgendamentoId is { } agId)
            {
                agendamentos = agendamentos.Select(a =>
                    a.Id == agId
                    && (a.Estado is EstadoAgendamentoProtegido.AguardandoAutorizacao or EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao)
                    && a.AutorizacaoSolicitadaEmUtc is null
                        ? a with { AutorizacaoSolicitadaEmUtc = agora }
                        : a).ToArray();
            }

            _repositorio.Salvar(estado with { Agendamentos = agendamentos, Avisos = atualizados, AtualizadoEmUtc = agora });
        }
    }

    public void Enfileirar(string texto, Guid? agendamentoId = null, TipoAvisoAgendamento tipo = TipoAvisoAgendamento.Geral)
    {
        lock (Trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var aviso = new AvisoPendente(Guid.NewGuid(), texto, AgoraUtc, false, null, agendamentoId, tipo);
            _repositorio.Salvar(estado with { Avisos = [.. estado.Avisos ?? [], aviso] });
        }
    }

    public void Avisar(List<string> avisos, string texto, Guid? agendamentoId = null, TipoAvisoAgendamento tipo = TipoAvisoAgendamento.Geral)
    {
        avisos.Add(texto);
        Enfileirar(texto, agendamentoId, tipo);
    }

    /// <summary>
    /// Compare-and-set: só aplica a mutação se o agendamento existir, não for terminal e a condição valer (tudo sob a
    /// trava do repositório). Retorna null — sem alterar nada — caso contrário.
    /// </summary>
    public AgendamentoProtegido? AtualizarSe(
        Guid id,
        Func<AgendamentoProtegido, bool> condicao,
        Func<AgendamentoProtegido, AgendamentoProtegido> mutacao)
    {
        lock (Trava)
        {
            var estado = _repositorio.CarregarOuCriarPadrao();
            var atual = estado.Agendamentos.FirstOrDefault(a => a.Id == id);
            if (atual is null || atual.EhTerminal || !condicao(atual))
            {
                return null;
            }

            var novo = mutacao(atual);
            _repositorio.Salvar(estado with
            {
                Agendamentos = estado.Agendamentos.Select(a => a.Id == id ? novo : a).ToArray(),
                AtualizadoEmUtc = AgoraUtc
            });
            return novo;
        }
    }

    public AgendamentoProtegido? Transicionar(AgendamentoProtegido ag, EstadoAgendamentoProtegido novo, string motivo, DateTimeOffset agora)
    {
        var esperado = ag.Estado;
        return AtualizarSe(
            ag.Id,
            a => a.Estado == esperado,
            a => ComTransicao(a with { UltimoAvisoPtBr = motivo }, novo, motivo, agora));
    }

    public static AgendamentoProtegido ComTransicao(AgendamentoProtegido a, EstadoAgendamentoProtegido estado, string motivo, DateTimeOffset agora)
    {
        var historico = a.Historico.Append(new TransicaoAgendamento(agora, estado, motivo)).TakeLast(12).ToArray();
        return a with { Estado = estado, Historico = historico };
    }

    private static bool PedidoAindaValido(EstadoAgendamentosProtegidos estado, AvisoPendente aviso)
        => aviso.AgendamentoId is { } id
           && estado.Agendamentos.Any(a => a.Id == id
               && (a.Estado is EstadoAgendamentoProtegido.AguardandoAutorizacao or EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao));
}
