using System.Text;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;

namespace NotebookBot.Core.Energia;

public sealed record PerfilEnergia(
    string Id,
    string Nome,
    bool EhPadraoSistema,
    int BrilhoPercentual,
    PlanoEnergiaBase PlanoEnergia,
    IReadOnlyList<AplicativoSessaoAutorizado> AppsPrioritarios,
    bool InibirSuspensao,
    AcaoTampa? AcaoTampaTomada,
    AcaoTampa? AcaoTampaBateria,
    bool ApagarTelaOciosa,
    NivelNotificacaoPerfil NivelNotificacao);

/// <summary>
/// Gerencia os 6 perfis base + /inteligente (precedência manual até reativação) + CRUD /perfis (N4.1, N4.5, D7).
/// </summary>
public sealed class GerenciadorPerfisEnergia
{
    public const int TamanhoMaximoIdPerfilPersonalizado = 17;

    private readonly IControleTela _controleTela;
    private readonly IControleEnergia _controleEnergia;
    private readonly object _trava = new();
    private readonly SemaphoreSlim _aplicacao = new(1, 1);
    private readonly Dictionary<string, PerfilEnergia> _perfis = new(StringComparer.OrdinalIgnoreCase);
    private readonly ISinalPainel? _sinalPainel;

    private string _perfilAtivoId = "equilibrado";
    private ModoPrecedenciaPerfil _modoPrecedencia = ModoPrecedenciaPerfil.ManualPrevalece;
    private bool _inteligenteHabilitado;

    public GerenciadorPerfisEnergia(IControleTela controleTela, IControleEnergia controleEnergia, ISinalPainel? sinalPainel = null)
    {
        _controleTela = controleTela ?? throw new ArgumentNullException(nameof(controleTela));
        _controleEnergia = controleEnergia ?? throw new ArgumentNullException(nameof(controleEnergia));
        _sinalPainel = sinalPainel;

        foreach (var perfil in CriarPerfisBase())
        {
            _perfis[perfil.Id] = perfil;
        }
    }

    public string PerfilAtivoId
    {
        get { lock (_trava) { return _perfilAtivoId; } }
    }

    public ModoPrecedenciaPerfil ModoPrecedencia
    {
        get { lock (_trava) { return _modoPrecedencia; } }
    }

    public bool InteligenteHabilitado
    {
        get { lock (_trava) { return _inteligenteHabilitado; } }
    }

    public IReadOnlyList<PerfilEnergia> ListarPerfis()
    {
        lock (_trava)
        {
            return _perfis.Values
                .OrderByDescending(p => p.EhPadraoSistema)
                .ThenBy(p => p.Nome, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    public PerfilEnergia? ObterPerfil(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        lock (_trava)
        {
            return _perfis.TryGetValue(id.Trim().ToLowerInvariant(), out var perfil) ? perfil : null;
        }
    }

    public ResultadoOperacaoEnergia CriarPerfilPersonalizado(PerfilEnergia perfil)
    {
        ArgumentNullException.ThrowIfNull(perfil);
        var idNormalizado = NormalizarId(perfil.Id);
        if (string.IsNullOrWhiteSpace(idNormalizado) || idNormalizado.Any(char.IsWhiteSpace) || string.IsNullOrWhiteSpace(perfil.Nome))
        {
            return ResultadoOperacaoEnergia.Falha("Identificador sem espaços e nome do perfil são obrigatórios.");
        }

        if (IdPersonalizadoExcedeLimite(idNormalizado))
        {
            return ResultadoOperacaoEnergia.Falha(
                $"O identificador do perfil deve ter no máximo {TamanhoMaximoIdPerfilPersonalizado} caracteres (e até {TamanhoMaximoIdPerfilPersonalizado} bytes em UTF-8).");
        }

        if (!Enum.IsDefined(perfil.PlanoEnergia) || !Enum.IsDefined(perfil.NivelNotificacao))
        {
            return ResultadoOperacaoEnergia.Falha("Plano de energia ou nível de notificação inválido.");
        }

        if (perfil.BrilhoPercentual is < 0 or > 100)
        {
            return ResultadoOperacaoEnergia.Falha("O brilho do perfil deve estar entre 0% e 100%.");
        }

        lock (_trava)
        {
            if (_perfis.ContainsKey(idNormalizado))
            {
                return ResultadoOperacaoEnergia.Falha($"Já existe um perfil com o identificador '{idNormalizado}'.");
            }

            _perfis[idNormalizado] = perfil with { Id = idNormalizado, EhPadraoSistema = false };
        }

        return ResultadoOperacaoEnergia.Ok($"Perfil personalizado '{perfil.Nome}' ({idNormalizado}) criado.");
    }

    public ResultadoOperacaoEnergia AtualizarPerfilPersonalizado(PerfilEnergia perfil)
    {
        ArgumentNullException.ThrowIfNull(perfil);
        var idNormalizado = NormalizarId(perfil.Id);
        if (string.IsNullOrWhiteSpace(idNormalizado) || idNormalizado.Any(char.IsWhiteSpace) || string.IsNullOrWhiteSpace(perfil.Nome))
        {
            return ResultadoOperacaoEnergia.Falha("Identificador sem espaços e nome do perfil são obrigatórios.");
        }

        if (IdPersonalizadoExcedeLimite(idNormalizado))
        {
            return ResultadoOperacaoEnergia.Falha(
                $"O identificador do perfil deve ter no máximo {TamanhoMaximoIdPerfilPersonalizado} caracteres (e até {TamanhoMaximoIdPerfilPersonalizado} bytes em UTF-8).");
        }

        if (!Enum.IsDefined(perfil.PlanoEnergia) || !Enum.IsDefined(perfil.NivelNotificacao))
        {
            return ResultadoOperacaoEnergia.Falha("Plano de energia ou nível de notificação inválido.");
        }

        if (perfil.BrilhoPercentual is < 0 or > 100)
        {
            return ResultadoOperacaoEnergia.Falha("O brilho do perfil deve estar entre 0% e 100%.");
        }

        lock (_trava)
        {
            if (!_perfis.TryGetValue(idNormalizado, out var existente))
            {
                return ResultadoOperacaoEnergia.Falha($"Perfil '{idNormalizado}' não encontrado.");
            }

            if (existente.EhPadraoSistema)
            {
                return ResultadoOperacaoEnergia.Falha($"O perfil base '{idNormalizado}' não pode ser sobrescrito.");
            }

            _perfis[idNormalizado] = perfil with { Id = idNormalizado, EhPadraoSistema = false };
        }

        return ResultadoOperacaoEnergia.Ok($"Perfil personalizado '{perfil.Nome}' ({idNormalizado}) atualizado.");
    }

    public ResultadoOperacaoEnergia RemoverPerfilPersonalizado(string id)
    {
        var idNormalizado = NormalizarId(id);
        if (string.IsNullOrWhiteSpace(idNormalizado))
        {
            return ResultadoOperacaoEnergia.Falha("Informe o identificador do perfil.");
        }

        lock (_trava)
        {
            if (!_perfis.TryGetValue(idNormalizado, out var existente))
            {
                return ResultadoOperacaoEnergia.Falha($"Perfil '{idNormalizado}' não encontrado.");
            }

            if (existente.EhPadraoSistema)
            {
                return ResultadoOperacaoEnergia.Falha($"O perfil base '{idNormalizado}' não pode ser removido.");
            }

            _perfis.Remove(idNormalizado);
            if (string.Equals(_perfilAtivoId, idNormalizado, StringComparison.OrdinalIgnoreCase))
            {
                _perfilAtivoId = "equilibrado";
            }
        }

        return ResultadoOperacaoEnergia.Ok($"Perfil personalizado '{idNormalizado}' removido.");
    }

    public ResultadoOperacaoEnergia ReativarInteligente()
    {
        lock (_trava)
        {
            _inteligenteHabilitado = true;
            _modoPrecedencia = ModoPrecedenciaPerfil.InteligenteAtivo;
        }

        return ResultadoOperacaoEnergia.Ok(
            "Modo /inteligente reativado: automação de perfis volta a ter precedência até próxima seleção manual.");
    }

    /// <summary>
    /// Aplicações de perfil são serializadas e a precedência é conferida DENTRO da seção serializada: uma aplicação
    /// automática nunca sobrescreve uma escolha manual feita durante ela (a manual espera e vence).
    /// </summary>
    public async Task<ResultadoOperacaoEnergia> AplicarPerfilAsync(
        string id,
        bool origemAutomatica = false,
        CancellationToken cancellationToken = default)
    {
        await _aplicacao.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await AplicarPerfilSerializadoAsync(id, origemAutomatica, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _aplicacao.Release();
        }
    }

    private async Task<ResultadoOperacaoEnergia> AplicarPerfilSerializadoAsync(
        string id,
        bool origemAutomatica,
        CancellationToken cancellationToken)
    {
        var idNormalizado = NormalizarId(id);
        PerfilEnergia? perfil;

        lock (_trava)
        {
            if (!_perfis.TryGetValue(idNormalizado, out perfil))
            {
                return ResultadoOperacaoEnergia.Falha($"Perfil '{idNormalizado}' não encontrado.");
            }

            if (origemAutomatica && _modoPrecedencia == ModoPrecedenciaPerfil.ManualPrevalece)
            {
                return ResultadoOperacaoEnergia.Falha(
                    $"Perfil '{idNormalizado}' não aplicado automaticamente porque a seleção manual ('{_perfilAtivoId}') prevalece até reativar /inteligente.");
            }
        }

        var avisoHibernacao = string.Empty;
        if (perfil.AcaoTampaTomada == AcaoTampa.Hibernar || perfil.AcaoTampaBateria == AcaoTampa.Hibernar)
        {
            var hibernacaoOk = await _controleEnergia.ConsultarDisponibilidadeHibernacaoAsync(cancellationToken)
                .ConfigureAwait(false);
            if (!hibernacaoOk)
            {
                return ResultadoOperacaoEnergia.Falha(
                    $"Perfil '{perfil.Nome}' exige hibernação na tampa, mas a hibernação está indisponível no Windows. Perfil não aplicado (sem substituir por desligamento).",
                    avisoIndisponibilidade: true);
            }
        }

        var resPlano = await _controleEnergia.AplicarPlanoEnergiaAsync(perfil.PlanoEnergia, cancellationToken)
            .ConfigureAwait(false);
        if (!resPlano.Sucesso)
        {
            return ResultadoOperacaoEnergia.Falha(
                $"Falha ao aplicar perfil '{perfil.Nome}' (plano de energia): {resPlano.MensagemPtBr}",
                resPlano.ModoSimulado,
                resPlano.AvisoIndisponibilidade);
        }

        var falhas = new List<string>();
        var algumIndisponivel = false;
        var algumSimulado = resPlano.ModoSimulado;

        var resBrilho = await _controleTela.AjustarBrilhoAsync(perfil.BrilhoPercentual, cancellationToken)
            .ConfigureAwait(false);
        algumSimulado |= resBrilho.ModoSimulado;
        if (!resBrilho.Sucesso)
        {
            algumIndisponivel |= resBrilho.AvisoIndisponibilidade;
            falhas.Add($"brilho ({resBrilho.MensagemPtBr})");
        }

        var resInibicao = await _controleTela
            .DefinirInibicaoSuspensaoAsync(perfil.InibirSuspensao, $"Perfil {perfil.Nome}", cancellationToken)
            .ConfigureAwait(false);
        algumSimulado |= resInibicao.ModoSimulado;
        if (!resInibicao.Sucesso)
        {
            algumIndisponivel |= resInibicao.AvisoIndisponibilidade;
            falhas.Add($"inibição de suspensão ({resInibicao.MensagemPtBr})");
        }

        if (perfil.ApagarTelaOciosa)
        {
            var resApagar = await _controleTela.ApagarTelaSemBloquearAsync(cancellationToken).ConfigureAwait(false);
            algumSimulado |= resApagar.ModoSimulado;
            if (!resApagar.Sucesso)
            {
                algumIndisponivel |= resApagar.AvisoIndisponibilidade;
                falhas.Add($"tela ({resApagar.MensagemPtBr})");
            }
        }

        // Conserva configurações atuais da tampa se o perfil não especificar ação explícita.
        if (perfil.AcaoTampaTomada.HasValue)
        {
            var resTomada = await _controleEnergia
                .DefinirAcaoTampaAsync(TipoAlimentacao.Tomada, perfil.AcaoTampaTomada.Value, cancellationToken)
                .ConfigureAwait(false);
            algumSimulado |= resTomada.ModoSimulado;
            if (!resTomada.Sucesso)
            {
                algumIndisponivel |= resTomada.AvisoIndisponibilidade;
                falhas.Add($"tampa tomada ({resTomada.MensagemPtBr})");
            }
        }

        if (perfil.AcaoTampaBateria.HasValue)
        {
            var resBateria = await _controleEnergia
                .DefinirAcaoTampaAsync(TipoAlimentacao.Bateria, perfil.AcaoTampaBateria.Value, cancellationToken)
                .ConfigureAwait(false);
            algumSimulado |= resBateria.ModoSimulado;
            if (!resBateria.Sucesso)
            {
                algumIndisponivel |= resBateria.AvisoIndisponibilidade;
                falhas.Add($"tampa bateria ({resBateria.MensagemPtBr})");
            }
        }

        if (falhas.Count > 0)
        {
            return ResultadoOperacaoEnergia.Falha(
                $"Falha ao aplicar perfil '{perfil.Nome}': {string.Join("; ", falhas)}.",
                algumSimulado,
                algumIndisponivel);
        }

        lock (_trava)
        {
            _perfilAtivoId = perfil.Id;
            if (!origemAutomatica)
            {
                _modoPrecedencia = ModoPrecedenciaPerfil.ManualPrevalece;
            }
        }

        _sinalPainel?.Sinalizar($"Perfil '{perfil.Nome}' aplicado.");
        var notaInteligente = !origemAutomatica && InteligenteHabilitado
            ? " Seleção manual prevalece até reativar /inteligente."
            : string.Empty;

        return ResultadoOperacaoEnergia.Ok(
            $"Perfil '{perfil.Nome}' aplicado (plano {perfil.PlanoEnergia}, brilho {perfil.BrilhoPercentual}%).{notaInteligente}{avisoHibernacao}",
            algumSimulado);
    }

    internal void RegistrarPerfilLegadoParaTeste(PerfilEnergia perfil)
    {
        ArgumentNullException.ThrowIfNull(perfil);
        var idNormalizado = NormalizarId(perfil.Id);
        lock (_trava)
        {
            _perfis[idNormalizado] = perfil with { Id = idNormalizado, EhPadraoSistema = false };
        }
    }

    private static bool IdPersonalizadoExcedeLimite(string idNormalizado) =>
        idNormalizado.Length > TamanhoMaximoIdPerfilPersonalizado
        || Encoding.UTF8.GetByteCount(idNormalizado) > TamanhoMaximoIdPerfilPersonalizado;

    private static string NormalizarId(string? id)
    {
        return (id ?? string.Empty).Trim().TrimStart('/').ToLowerInvariant();
    }

    private static IReadOnlyList<PerfilEnergia> CriarPerfisBase() =>
    [
        new(
            Id: "economico",
            Nome: "Econômico",
            EhPadraoSistema: true,
            BrilhoPercentual: 25,
            PlanoEnergia: PlanoEnergiaBase.Economico,
            AppsPrioritarios: [],
            InibirSuspensao: false,
            AcaoTampaTomada: null,
            AcaoTampaBateria: null,
            ApagarTelaOciosa: false,
            NivelNotificacao: NivelNotificacaoPerfil.Todas),
        new(
            Id: "equilibrado",
            Nome: "Equilibrado",
            EhPadraoSistema: true,
            BrilhoPercentual: 50,
            PlanoEnergia: PlanoEnergiaBase.Equilibrado,
            AppsPrioritarios: [],
            InibirSuspensao: false,
            AcaoTampaTomada: null,
            AcaoTampaBateria: null,
            ApagarTelaOciosa: false,
            NivelNotificacao: NivelNotificacaoPerfil.Todas),
        new(
            Id: "desempenho",
            Nome: "Desempenho",
            EhPadraoSistema: true,
            BrilhoPercentual: 80,
            PlanoEnergia: PlanoEnergiaBase.Desempenho,
            AppsPrioritarios: [],
            InibirSuspensao: false,
            AcaoTampaTomada: null,
            AcaoTampaBateria: null,
            ApagarTelaOciosa: false,
            NivelNotificacao: NivelNotificacaoPerfil.Todas),
        new(
            Id: "modoia",
            Nome: "Modo IA",
            EhPadraoSistema: true,
            BrilhoPercentual: 40,
            PlanoEnergia: PlanoEnergiaBase.Desempenho,
            AppsPrioritarios:
            [
                AplicativoSessaoAutorizado.T3Code,
                AplicativoSessaoAutorizado.OpenUsage,
                AplicativoSessaoAutorizado.Lumen,
                AplicativoSessaoAutorizado.Claude,
                AplicativoSessaoAutorizado.Codex,
                AplicativoSessaoAutorizado.Antigravity,
                AplicativoSessaoAutorizado.Orca,
                AplicativoSessaoAutorizado.HermesAgent
            ],
            InibirSuspensao: true,
            AcaoTampaTomada: null,
            AcaoTampaBateria: null,
            ApagarTelaOciosa: true,
            NivelNotificacao: NivelNotificacaoPerfil.AgentesEErros),
        new(
            Id: "noturno",
            Nome: "Noturno",
            EhPadraoSistema: true,
            BrilhoPercentual: 10,
            PlanoEnergia: PlanoEnergiaBase.Economico,
            AppsPrioritarios:
            [
                AplicativoSessaoAutorizado.T3Code,
                AplicativoSessaoAutorizado.Claude,
                AplicativoSessaoAutorizado.Codex,
                AplicativoSessaoAutorizado.Antigravity,
                AplicativoSessaoAutorizado.Orca,
                AplicativoSessaoAutorizado.HermesAgent
            ],
            InibirSuspensao: true,
            AcaoTampaTomada: null,
            AcaoTampaBateria: null,
            ApagarTelaOciosa: true,
            NivelNotificacao: NivelNotificacaoPerfil.ApenasCriticas),
        new(
            Id: "servidor",
            Nome: "Servidor",
            EhPadraoSistema: true,
            BrilhoPercentual: 0,
            PlanoEnergia: PlanoEnergiaBase.Equilibrado,
            AppsPrioritarios:
            [
                AplicativoSessaoAutorizado.T3Code,
                AplicativoSessaoAutorizado.OpenUsage,
                AplicativoSessaoAutorizado.Lumen
            ],
            InibirSuspensao: true,
            AcaoTampaTomada: AcaoTampa.ContinuarFuncionando,
            AcaoTampaBateria: null,
            ApagarTelaOciosa: true,
            NivelNotificacao: NivelNotificacaoPerfil.Todas)
    ];
}
