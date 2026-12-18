using System.Globalization;
using NotebookBot.Core.Energia;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Manipulador de comandos de tela, tampa, modos operacionais, perfis e ações críticas de energia.
/// </summary>
internal sealed class ManipuladorComandosEnergiaTelegram
{
    private readonly IControleTela? _controleTela;
    private readonly GerenciadorModosEnergia? _gerenciadorModos;
    private readonly GerenciadorPerfisEnergia? _gerenciadorPerfis;
    private readonly GerenciadorAcoesEnergia? _gerenciadorAcoes;
    private readonly IRelogio? _relogio;

    public ManipuladorComandosEnergiaTelegram(
        IControleTela? controleTela,
        GerenciadorModosEnergia? gerenciadorModos,
        GerenciadorPerfisEnergia? gerenciadorPerfis,
        GerenciadorAcoesEnergia? gerenciadorAcoes,
        IRelogio? relogio = null)
    {
        _controleTela = controleTela;
        _gerenciadorModos = gerenciadorModos;
        _gerenciadorPerfis = gerenciadorPerfis;
        _gerenciadorAcoes = gerenciadorAcoes;
        _relogio = relogio;
    }

    public async Task<string?> TentarProcessarComandoTextoAsync(
        string comandoNormalizado,
        string[] argumentos,
        CancellationToken cancellationToken)
    {
        switch (comandoNormalizado)
        {
            case "/apagartela":
                return _controleTela is null
                    ? "Controle de tela não configurado."
                    : (await _controleTela.ApagarTelaSemBloquearAsync(cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case "/reacendertela":
                return _controleTela is null
                    ? "Controle de tela não configurado."
                    : (await _controleTela.ReacenderTelaAsync(cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case "/brilho":
                return await ProcessarBrilhoAsync(argumentos, cancellationToken).ConfigureAwait(false);

            case "/tempovideo":
                return await ProcessarTempoVideoAsync(argumentos, cancellationToken).ConfigureAwait(false);

            case "/tampa":
                return await ProcessarComandoTampaAsync(argumentos, cancellationToken).ConfigureAwait(false);

            case "/autonomo":
                return await ProcessarComandoAutonomoAsync(argumentos, cancellationToken).ConfigureAwait(false);

            case "/transporte":
                if (_gerenciadorModos is null) return "Gerenciador de modos de energia não configurado.";
                var preferirHibernacao = argumentos.Any(a => a.Equals("hibernar", StringComparison.OrdinalIgnoreCase));
                return (await _gerenciadorModos.AtivarModoTransporteAsync(preferirHibernacao, cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case "/economico":
            case "/equilibrado":
            case "/desempenho":
            case "/modoia":
            case "/noturno":
            case "/servidor":
                if (_gerenciadorPerfis is null) return "Gerenciador de perfis não configurado.";
                return (await _gerenciadorPerfis.AplicarPerfilAsync(comandoNormalizado, origemAutomatica: false, cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case "/inteligente":
                return _gerenciadorPerfis is null
                    ? "Gerenciador de perfis não configurado."
                    : _gerenciadorPerfis.ReativarInteligente().MensagemPtBr;

            case "/perfis":
                return await ProcessarComandoPerfisAsync(argumentos, cancellationToken).ConfigureAwait(false);

            case "/cancelar":
                return _gerenciadorAcoes is null
                    ? "Gerenciador de ações de energia não configurado."
                    : _gerenciadorAcoes.CancelarContagem().MensagemPtBr;

            default:
                return null;
        }
    }

    public async Task<string?> TentarExecutarControleConfirmadoAsync(
        string acaoNormalizada,
        CancellationToken cancellationToken)
    {
        switch (acaoNormalizada)
        {
            case "apagar_tela":
                return _controleTela is not null
                    ? (await _controleTela.ApagarTelaSemBloquearAsync(cancellationToken).ConfigureAwait(false)).MensagemPtBr
                    : "Controle de tela não configurado.";

            case "reacender_tela":
                return _controleTela is not null
                    ? (await _controleTela.ReacenderTelaAsync(cancellationToken).ConfigureAwait(false)).MensagemPtBr
                    : "Controle de tela não configurado.";

            case "bloquear_sessao":
                return _controleTela is not null
                    ? (await _controleTela.BloquearSessaoAsync(cancellationToken).ConfigureAwait(false)).MensagemPtBr
                    : "Controle de tela não configurado.";

            case "suspender_sistema":
                return _gerenciadorAcoes is not null
                    ? (await _gerenciadorAcoes.ExecutarAcaoImediataAsync(TipoAcaoEnergiaCritica.Suspender, cancellationToken).ConfigureAwait(false)).MensagemPtBr
                    : "Gerenciador de ações de energia não configurado.";

            case "hibernar_sistema":
                return _gerenciadorAcoes is not null
                    ? (await _gerenciadorAcoes.ExecutarAcaoImediataAsync(TipoAcaoEnergiaCritica.Hibernar, cancellationToken).ConfigureAwait(false)).MensagemPtBr
                    : "Gerenciador de ações de energia não configurado.";

            case "reiniciar_sistema":
                return await IniciarContagemCriticaAsync(TipoAcaoEnergiaCritica.Reiniciar, cancellationToken).ConfigureAwait(false);

            case "desligar_sistema":
                return await IniciarContagemCriticaAsync(TipoAcaoEnergiaCritica.Desligar, cancellationToken).ConfigureAwait(false);

            case var acaoPerfil when acaoPerfil.StartsWith(RoteadorComandosTelegram.PrefixoAplicarPerfil, StringComparison.Ordinal):
                if (_gerenciadorPerfis is null) return "Gerenciador de perfis não configurado.";
                return (await _gerenciadorPerfis.AplicarPerfilAsync(
                    acaoPerfil[RoteadorComandosTelegram.PrefixoAplicarPerfil.Length..],
                    origemAutomatica: false,
                    cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case RoteadorComandosTelegram.AcaoAutonomoAtivar:
                if (_gerenciadorModos is null) return "Gerenciador de modos de energia não configurado.";
                return (await _gerenciadorModos.AtivarModoAutonomoAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case RoteadorComandosTelegram.AcaoAutonomoSair:
                if (_gerenciadorModos is null) return "Gerenciador de modos de energia não configurado.";
                return (await _gerenciadorModos.SairModoAutonomoAsync(cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case RoteadorComandosTelegram.AcaoTampaTomadaContinuar:
                if (_gerenciadorModos is null) return "Gerenciador de modos de energia não configurado.";
                return (await _gerenciadorModos.DefinirAcaoTampaExplicitaAsync(TipoAlimentacao.Tomada, AcaoTampa.ContinuarFuncionando, cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case RoteadorComandosTelegram.AcaoTampaTomadaSuspender:
                if (_gerenciadorModos is null) return "Gerenciador de modos de energia não configurado.";
                return (await _gerenciadorModos.DefinirAcaoTampaExplicitaAsync(TipoAlimentacao.Tomada, AcaoTampa.Suspender, cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case RoteadorComandosTelegram.AcaoTampaBateriaSuspender:
                if (_gerenciadorModos is null) return "Gerenciador de modos de energia não configurado.";
                return (await _gerenciadorModos.DefinirAcaoTampaExplicitaAsync(TipoAlimentacao.Bateria, AcaoTampa.Suspender, cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case RoteadorComandosTelegram.AcaoTampaBateriaContinuar:
                if (_gerenciadorModos is null) return "Gerenciador de modos de energia não configurado.";
                return (await _gerenciadorModos.DefinirAcaoTampaExplicitaAsync(TipoAlimentacao.Bateria, AcaoTampa.ContinuarFuncionando, cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            default:
                return null;
        }
    }

    public Task<bool> ConsultarHibernacaoDisponivelPainelAsync(CancellationToken cancellationToken = default) =>
        _gerenciadorAcoes is null
            ? Task.FromResult(false)
            : _gerenciadorAcoes.ConsultarHibernacaoDisponivelAsync(cancellationToken);

    public bool ModoAutonomoAtivoPainel() => _gerenciadorModos?.ObterEstadoAtual().ModoAutonomoAtivo ?? false;

    public ContagemEnergiaPendente? ObterContagemAtiva()
    {
        var contagem = _gerenciadorAcoes?.ObterContagemPendente();
        return contagem is { Cancelado: false, Executado: false } ? contagem : null;
    }

    public bool PossuiContagemAtiva() => ObterContagemAtiva() is not null;

    public (bool Cancelada, string MensagemPtBr) CancelarContagemPainel()
    {
        if (_gerenciadorAcoes is null)
        {
            return (false, "Gerenciador de ações de energia não configurado.");
        }

        var resultado = _gerenciadorAcoes.CancelarContagem();
        return (resultado.Sucesso, resultado.MensagemPtBr);
    }

    public string DescreverEnergiaPainel(bool? hibernacaoDisponivel = null)
    {
        var perfilId = _gerenciadorPerfis?.PerfilAtivoId ?? "não configurado";
        var nomePerfil = _gerenciadorPerfis?.ListarPerfis().FirstOrDefault(p => p.Id == perfilId)?.Nome ?? perfilId;
        var modos = _gerenciadorModos?.ObterEstadoAtual();
        var linhas = new List<string>
        {
            "Energia:",
            $"Perfil ativo: {nomePerfil}",
            $"Modo autônomo: {(modos?.ModoAutonomoAtivo == true ? "ativo" : "inativo")}",
            $"Modo transporte: {(modos?.ModoTransporteAtivo == true ? "ativo" : "inativo")}"
        };

        if (ObterContagemAtiva() is { } contagem)
        {
            var agora = (_relogio?.AgoraUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
            var restantes = Math.Max(0, (int)Math.Ceiling((contagem.ExecutaEmUtc.ToUniversalTime() - agora).TotalSeconds));
            linhas.Add($"Contagem ativa: {FormatarNomeAcaoContagem(contagem.Acao)} em {restantes}s.");
        }

        if (hibernacaoDisponivel == false)
        {
            linhas.Add("Hibernação indisponível no Windows (powercfg /a): o botão está oculto. O desligamento nunca substitui a hibernação.");
            linhas.Add("Desligar, reiniciar e suspender pedem confirmação de uso único (60 s) antes de qualquer efeito.");
        }
        else
        {
            linhas.Add("Desligar, reiniciar, suspender e hibernar pedem confirmação de uso único (60 s) antes de qualquer efeito.");
        }

        return string.Join(Environment.NewLine, linhas);
    }

    private static string FormatarNomeAcaoContagem(TipoAcaoEnergiaCritica acao) => acao switch
    {
        TipoAcaoEnergiaCritica.Desligar => "Desligar",
        TipoAcaoEnergiaCritica.Reiniciar => "Reiniciar",
        TipoAcaoEnergiaCritica.Suspender => "Suspender",
        TipoAcaoEnergiaCritica.Hibernar => "Hibernar",
        _ => acao.ToString()
    };

    public string DescreverTelaPainel()
    {
        var modos = _gerenciadorModos?.ObterEstadoAtual();
        var tampaTomada = FormatarAcaoTampaPainel(modos?.AcaoTampaTomadaAtual, _gerenciadorModos is not null);
        var tampaBateria = FormatarAcaoTampaPainel(modos?.AcaoTampaBateriaAtual, _gerenciadorModos is not null);

        var estadoAutonomo = modos?.ModoAutonomoAtivo == true
            ? modos.AutonomoExpiraEmUtc is { } expira
                ? $"ativo (expira às {TimeZoneInfo.ConvertTimeFromUtc(expira.UtcDateTime, TimeZoneInfo.Local).ToString("HH:mm", CultureInfo.GetCultureInfo("pt-BR"))})"
                : "ativo"
            : "inativo";

        var estadoTransporte = modos?.ModoTransporteAtivo == true ? "ativo" : "inativo";

        return string.Join(
            Environment.NewLine,
            [
                "Tela e tampa:",
                $"Tampa na tomada: {tampaTomada}",
                $"Tampa na bateria: {tampaBateria}",
                $"Modo autônomo: {estadoAutonomo}",
                $"Modo transporte: {estadoTransporte}",
                "Apagar a tela não bloqueia a sessão do Windows.",
                "Ações de tela, tampa e modo autônomo pedem confirmação de uso único (60 s)."
            ]);
    }

    private static string FormatarAcaoTampaPainel(AcaoTampa? acao, bool gerenciadorDisponivel) => acao switch
    {
        AcaoTampa.ContinuarFuncionando => "continuar funcionando",
        AcaoTampa.Suspender => "suspender",
        AcaoTampa.Hibernar => "hibernar",
        _ => gerenciadorDisponivel ? "padrão do Windows (não alterada)" : "não informada"
    };

    public IReadOnlyList<(string Id, string Nome)> ListarPerfisPainel() =>
        _gerenciadorPerfis is null ? [] : _gerenciadorPerfis.ListarPerfis().Select(p => (p.Id, p.Nome)).ToArray();

    private async Task<string> IniciarContagemCriticaAsync(TipoAcaoEnergiaCritica acao, CancellationToken cancellationToken)
    {
        if (_gerenciadorAcoes is null) return "Gerenciador de ações de energia não configurado.";
        return (await _gerenciadorAcoes.IniciarContagemRegressivaAsync(
            acao,
            _gerenciadorPerfis?.PerfilAtivoId ?? "equilibrado",
            _gerenciadorModos?.ObterEstadoAtual().ModoAutonomoAtivo ?? false,
            cancellationToken).ConfigureAwait(false)).Resultado.MensagemPtBr;
    }

    private async Task<string> ProcessarBrilhoAsync(string[] argumentos, CancellationToken cancellationToken)
    {
        if (_controleTela is null) return "Controle de tela não configurado.";
        if (argumentos.Length != 1 || !int.TryParse(argumentos[0].TrimEnd('%'), out var brilho))
        {
            return "Uso: /brilho <0-100>";
        }

        return (await _controleTela.AjustarBrilhoAsync(brilho, cancellationToken).ConfigureAwait(false)).MensagemPtBr;
    }

    private async Task<string> ProcessarTempoVideoAsync(string[] argumentos, CancellationToken cancellationToken)
    {
        if (_controleTela is null) return "Controle de tela não configurado.";
        if (argumentos.Length is < 1 or > 2 || !int.TryParse(argumentos[0], out var segAc))
        {
            return "Uso: /tempovideo <segundos_tomada> [segundos_bateria]";
        }

        var segDc = segAc;
        if (argumentos.Length == 2 && !int.TryParse(argumentos[1], out segDc))
        {
            return "Uso: /tempovideo <segundos_tomada> [segundos_bateria]";
        }

        return (await _controleTela.DefinirTempoDesligamentoVideoAsync(segAc, segDc, cancellationToken).ConfigureAwait(false)).MensagemPtBr;
    }

    private async Task<string> ProcessarComandoTampaAsync(string[] argumentos, CancellationToken cancellationToken)
    {
        if (_gerenciadorModos is null) return "Gerenciador de modos de energia não configurado.";
        if (argumentos.Length < 2) return "Uso: /tampa <tomada|bateria> <continuar|suspender|hibernar>";

        var alimentacao = argumentos[0].Trim().ToLowerInvariant() switch
        {
            "tomada" => (TipoAlimentacao?)TipoAlimentacao.Tomada,
            "bateria" => TipoAlimentacao.Bateria,
            _ => null
        };

        var acao = argumentos[1].Trim().ToLowerInvariant() switch
        {
            "continuar" => (AcaoTampa?)AcaoTampa.ContinuarFuncionando,
            "suspender" => AcaoTampa.Suspender,
            "hibernar" => AcaoTampa.Hibernar,
            _ => null
        };

        if (alimentacao is null || acao is null)
        {
            return "Parâmetros inválidos. Uso: /tampa <tomada|bateria> <continuar|suspender|hibernar>";
        }

        return (await _gerenciadorModos.DefinirAcaoTampaExplicitaAsync(alimentacao.Value, acao.Value, cancellationToken).ConfigureAwait(false)).MensagemPtBr;
    }

    private async Task<string> ProcessarComandoAutonomoAsync(string[] argumentos, CancellationToken cancellationToken)
    {
        if (_gerenciadorModos is null) return "Gerenciador de modos de energia não configurado.";
        if (argumentos.Length > 0 && argumentos[0].Equals("sair", StringComparison.OrdinalIgnoreCase))
        {
            return (await _gerenciadorModos.SairModoAutonomoAsync(cancellationToken).ConfigureAwait(false)).MensagemPtBr;
        }

        TimeSpan? duracao = null;
        if (argumentos.Length > 0)
        {
            if (!GerenciadorModosEnergia.TentarInterpretarDuracao(argumentos[0], out var parsed))
            {
                return "Duração inválida. Exemplos: /autonomo 4h, /autonomo 30m ou /autonomo sair.";
            }

            duracao = parsed;
        }

        return (await _gerenciadorModos.AtivarModoAutonomoAsync(duracao, cancellationToken).ConfigureAwait(false)).MensagemPtBr;
    }

    private async Task<string> ProcessarComandoPerfisAsync(string[] argumentos, CancellationToken cancellationToken)
    {
        if (_gerenciadorPerfis is null) return "Gerenciador de perfis não configurado.";
        if (argumentos.Length == 0 || argumentos[0].Equals("listar", StringComparison.OrdinalIgnoreCase))
        {
            var linhas = _gerenciadorPerfis.ListarPerfis()
                .Select(p => $"- {p.Id} ({p.Nome}): plano {p.PlanoEnergia}, brilho {p.BrilhoPercentual}%{(p.Id == _gerenciadorPerfis.PerfilAtivoId ? " [ATIVO]" : "")}");
            return $"Perfis disponíveis (precedência: {_gerenciadorPerfis.ModoPrecedencia}):{Environment.NewLine}{string.Join(Environment.NewLine, linhas)}";
        }

        var sub = argumentos[0].Trim().ToLowerInvariant();
        if (sub == "aplicar" && argumentos.Length >= 2)
        {
            return (await _gerenciadorPerfis.AplicarPerfilAsync(argumentos[1], origemAutomatica: false, cancellationToken).ConfigureAwait(false)).MensagemPtBr;
        }

        if (sub == "remover" && argumentos.Length >= 2)
        {
            return _gerenciadorPerfis.RemoverPerfilPersonalizado(argumentos[1]).MensagemPtBr;
        }

        if (sub is "criar" or "editar" && argumentos.Length >= 4)
        {
            return CriarOuEditarPerfil(sub, argumentos);
        }

        return "Uso: /perfis [listar | aplicar <id> | criar <id> <brilho> <plano> | editar <id> <brilho> <plano> | remover <id>]";
    }

    private string CriarOuEditarPerfil(string sub, string[] argumentos)
    {
        var id = argumentos[1];
        if (!int.TryParse(argumentos[2].TrimEnd('%'), out var brilho))
        {
            return "Brilho inválido. Uso: /perfis criar <id> <0-100> <economico|equilibrado|desempenho>";
        }

        var plano = argumentos[3].Trim().ToLowerInvariant() switch
        {
            "economico" => (PlanoEnergiaBase?)PlanoEnergiaBase.Economico,
            "equilibrado" => PlanoEnergiaBase.Equilibrado,
            "desempenho" => PlanoEnergiaBase.Desempenho,
            _ => null
        };
        if (!plano.HasValue)
        {
            return "Plano inválido. Valores permitidos: economico, equilibrado ou desempenho.";
        }

        var novo = new PerfilEnergia(
            Id: id, Nome: id, EhPadraoSistema: false, BrilhoPercentual: brilho, PlanoEnergia: plano.Value,
            AppsPrioritarios: [], InibirSuspensao: argumentos.Any(a => a.Equals("inibir", StringComparison.OrdinalIgnoreCase)),
            AcaoTampaTomada: null, AcaoTampaBateria: null,
            ApagarTelaOciosa: argumentos.Any(a => a.Equals("apagartela", StringComparison.OrdinalIgnoreCase)),
            NivelNotificacao: NivelNotificacaoPerfil.Todas);

        return (sub == "criar"
            ? _gerenciadorPerfis!.CriarPerfilPersonalizado(novo)
            : _gerenciadorPerfis!.AtualizarPerfilPersonalizado(novo)).MensagemPtBr;
    }
}
