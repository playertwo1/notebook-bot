using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Telegram;

/// <summary>
/// Manipulador de comandos de aplicativos autorizados, favoritos, grupos, agentes, cotas e inicialização (D5).
/// </summary>
internal sealed class ManipuladorComandosAppsTelegram
{
    private readonly GerenciadorAplicativosEAgentes? _gerenciadorAplicativos;

    public ManipuladorComandosAppsTelegram(GerenciadorAplicativosEAgentes? gerenciadorAplicativos)
    {
        _gerenciadorAplicativos = gerenciadorAplicativos;
    }

    public async Task<string?> TentarProcessarComandoTextoAsync(
        string comandoNormalizado,
        string[] argumentos,
        CancellationToken cancellationToken)
    {
        return comandoNormalizado switch
        {
            "/apps" => await ProcessarComandoAppsAsync(cancellationToken).ConfigureAwait(false),
            "/abrir" => await ProcessarComandoAbrirAppAsync(argumentos, cancellationToken).ConfigureAwait(false),
            "/fechar" => await ProcessarComandoFecharAppAsync(argumentos).ConfigureAwait(false),
            "/reiniciarapp" => await ProcessarComandoReiniciarAppAsync(argumentos).ConfigureAwait(false),
            "/favoritos" => await ProcessarComandoFavoritosAsync(argumentos, cancellationToken).ConfigureAwait(false),
            "/grupos" => await ProcessarComandoGruposAsync(argumentos, cancellationToken).ConfigureAwait(false),
            "/agentes" => await ProcessarComandoAgentesAsync(cancellationToken).ConfigureAwait(false),
            "/cotas" => await ProcessarComandoCotasAsync(cancellationToken).ConfigureAwait(false),
            "/inicializacao" => ProcessarComandoInicializacao(argumentos),
            _ => null
        };
    }

    public async Task<string?> TentarExecutarControleConfirmadoAsync(
        string acaoNormalizada,
        CancellationToken cancellationToken)
    {
        switch (acaoNormalizada)
        {
            case "fechar_favoritos":
                if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
                return (await _gerenciadorAplicativos.FecharFavoritosAsync(confirmacaoRecenteValida: true, cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case var acaoApp when acaoApp.StartsWith("fechar_app_", StringComparison.Ordinal):
                if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
                return (await _gerenciadorAplicativos.FecharAplicativoAsync(acaoApp["fechar_app_".Length..], confirmacaoRecenteValida: true, cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case var acaoReiniciar when acaoReiniciar.StartsWith("reiniciar_app_", StringComparison.Ordinal):
                if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
                return (await _gerenciadorAplicativos.ReiniciarAplicativoAsync(acaoReiniciar["reiniciar_app_".Length..], confirmacaoRecenteValida: true, cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case var acaoGrupo when acaoGrupo.StartsWith("fechar_grupo_", StringComparison.Ordinal):
                if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
                return (await _gerenciadorAplicativos.FecharGrupoAsync(acaoGrupo["fechar_grupo_".Length..], confirmacaoRecenteValida: true, cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            case var acaoSemConf when acaoSemConf.StartsWith(RoteadorComandosTelegram.PrefixoConfirmacaoOff, StringComparison.Ordinal):
                if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
                return _gerenciadorAplicativos.DefinirPoliticaAplicativo(acaoSemConf[RoteadorComandosTelegram.PrefixoConfirmacaoOff.Length..], exigirConfirmacaoFechamento: false).MensagemPtBr;

            case var acaoAbrir when acaoAbrir.StartsWith(RoteadorComandosTelegram.PrefixoAbrirApp, StringComparison.Ordinal):
                if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
                return (await _gerenciadorAplicativos.AbrirAplicativoAsync(acaoAbrir[RoteadorComandosTelegram.PrefixoAbrirApp.Length..], cancellationToken).ConfigureAwait(false)).MensagemPtBr;

            default:
                return null;
        }
    }

    public async Task<string?> ObterAvisoContextualConfirmacaoAsync(string acaoControle, CancellationToken cancellationToken)
    {
        if (_gerenciadorAplicativos is null) return null;
        if (acaoControle is "desligar_sistema" or "reiniciar_sistema")
        {
            return await _gerenciadorAplicativos.GerarAlertaPreDesligamentoAsync(cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    public async Task<(string TextoPtBr, IReadOnlyList<AcaoAplicativoPainel> Acoes)> MontarAppsPainelAsync(
        CancellationToken cancellationToken = default)
    {
        if (_gerenciadorAplicativos is null)
        {
            return ("Gerenciador de aplicativos não configurado.", []);
        }

        var estado = _gerenciadorAplicativos.ObterEstadoAtual();
        IReadOnlyList<ProcessoAutorizadoEmExecucao> abertos;
        IReadOnlyList<AplicativoSessaoAutorizado> naoVerificaveis = [];
        string? erroSessao = null;
        try
        {
            var snapshot = await _gerenciadorAplicativos.ConsultarProgramasAsync(cancellationToken).ConfigureAwait(false);
            abertos = snapshot.EmExecucao;
            naoVerificaveis = snapshot.AplicativosNaoVerificaveis ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            abertos = [];
            erroSessao = ex.Message;
        }

        var acoes = new List<AcaoAplicativoPainel>();
        var linhasCatalogo = new List<string>();
        foreach (var a in estado.Aplicativos)
        {
            var def = CatalogoAplicativosAutorizados.ObterDefinicao(a.Aplicativo)!;
            var procs = abertos.Where(p => p.Aplicativo == a.Aplicativo).ToArray();
            var naoVerificavel = erroSessao is not null || (procs.Length == 0 && naoVerificaveis.Contains(a.Aplicativo));
            var configurado = !string.IsNullOrWhiteSpace(a.CaminhoExecutavelLocal);

            string statusExec;
            if (erroSessao is not null)
            {
                statusExec = "desconhecido (sessão indisponível)";
            }
            else if (procs.Length > 0)
            {
                statusExec = $"aberto ({procs.Length}, RAM {(procs.Sum(p => p.RamMb ?? 0)):0.0} MB, CPU {(procs.Any(p => p.CpuPercentual.HasValue) ? $"{procs.Max(p => p.CpuPercentual ?? 0):0.0}%" : "indisponível")}, GPU {(procs.Any(p => p.GpuPercentual.HasValue) ? $"{procs.Max(p => p.GpuPercentual ?? 0):0.0}%" : "indisponível")})";
            }
            else if (naoVerificaveis.Contains(a.Aplicativo))
            {
                statusExec = "não configurado (estado desconhecido)";
            }
            else
            {
                statusExec = "fechado";
            }

            if (!naoVerificavel)
            {
                if (procs.Length > 0)
                {
                    acoes.Add(new AcaoAplicativoPainel(def.Slug, def.NomeExibicao, PodeAbrir: false, PodeFechar: true));
                }
                else if (configurado)
                {
                    acoes.Add(new AcaoAplicativoPainel(def.Slug, def.NomeExibicao, PodeAbrir: true, PodeFechar: false));
                }
            }

            var flags = new List<string>();
            if (a.Favorito) flags.Add("favorito");
            if (a.IniciarComWindows) flags.Add("auto-início");
            if (a.MonitorarRecuperacao) flags.Add("recuperação");
            var flagsTexto = flags.Count > 0 ? $" [{string.Join(", ", flags)}]" : string.Empty;
            linhasCatalogo.Add($"- {def.Slug} ({def.NomeExibicao}): {statusExec}{flagsTexto}");
        }

        var cabecalho = erroSessao is null
            ? "Aplicativos autorizados (D5):"
            : $"Aplicativos autorizados (sessão indisponível: {erroSessao}):";
        var texto = $"{cabecalho}{Environment.NewLine}{string.Join(Environment.NewLine, linhasCatalogo)}";
        return (texto, acoes);
    }

    private async Task<string> ProcessarComandoAppsAsync(CancellationToken cancellationToken)
    {
        var (texto, _) = await MontarAppsPainelAsync(cancellationToken).ConfigureAwait(false);
        return texto;
    }

    private async Task<string> ProcessarComandoAbrirAppAsync(string[] argumentos, CancellationToken cancellationToken)
    {
        if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
        if (argumentos.Length != 1) return "Uso: /abrir <app> (somente aplicativos autorizados, ex.: /abrir claude).";
        return (await _gerenciadorAplicativos.AbrirAplicativoAsync(argumentos[0], cancellationToken).ConfigureAwait(false)).MensagemPtBr;
    }

    private async Task<string> ProcessarComandoFecharAppAsync(string[] argumentos)
    {
        if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
        if (argumentos.Length != 1) return "Uso: /fechar <app> (somente aplicativos autorizados).";
        return await RecusarSemConfirmacaoAsync(argumentos[0], "fechar", CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<string> ProcessarComandoReiniciarAppAsync(string[] argumentos)
    {
        if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
        if (argumentos.Length != 1) return "Uso: /reiniciarapp <app> (somente aplicativos autorizados).";
        return await RecusarSemConfirmacaoAsync(argumentos[0], "reiniciar", CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<string> RecusarSemConfirmacaoAsync(string identificador, string verbo, CancellationToken cancellationToken)
    {
        if (!CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(identificador, out var app))
        {
            var rejeicao = verbo == "fechar"
                ? await _gerenciadorAplicativos!.FecharAplicativoAsync(identificador, confirmacaoRecenteValida: false, cancellationToken).ConfigureAwait(false)
                : await _gerenciadorAplicativos!.ReiniciarAplicativoAsync(identificador, confirmacaoRecenteValida: false, cancellationToken).ConfigureAwait(false);
            return rejeicao.MensagemPtBr;
        }

        var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(app);
        return $"Confirmação recente necessária para {verbo} '{nome}' pelo fluxo de confirmação do Telegram. O aplicativo foi mantido como estava.";
    }

    private async Task<string> ProcessarComandoFavoritosAsync(string[] argumentos, CancellationToken cancellationToken)
    {
        if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
        if (argumentos.Length == 0 || argumentos[0].Equals("listar", StringComparison.OrdinalIgnoreCase))
        {
            var favs = _gerenciadorAplicativos.ObterEstadoAtual().Aplicativos
                .Where(a => a.Favorito)
                .Select(a => CatalogoAplicativosAutorizados.ObterNomeExibicao(a.Aplicativo))
                .ToArray();
            return favs.Length == 0
                ? "Nenhum favorito configurado. Use /favoritos adicionar <app>."
                : $"Favoritos atuais: {string.Join(", ", favs)}.";
        }

        var sub = argumentos[0].Trim().ToLowerInvariant();
        if (sub == "adicionar" && argumentos.Length == 2) return _gerenciadorAplicativos.EditarFavorito(argumentos[1], favorito: true).MensagemPtBr;
        if (sub == "remover" && argumentos.Length == 2) return _gerenciadorAplicativos.EditarFavorito(argumentos[1], favorito: false).MensagemPtBr;
        if (sub == "abrir" && argumentos.Length == 1) return (await _gerenciadorAplicativos.AbrirFavoritosAsync(cancellationToken).ConfigureAwait(false)).MensagemPtBr;
        if (sub == "fechar" && argumentos.Length == 1) return "Confirmação recente necessária para fechar todos os favoritos, pelo fluxo de confirmação do Telegram. Os aplicativos foram mantidos abertos.";
        return "Uso: /favoritos [listar | adicionar <app> | remover <app> | abrir | fechar]";
    }

    private async Task<string> ProcessarComandoGruposAsync(string[] argumentos, CancellationToken cancellationToken)
    {
        if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
        if (argumentos.Length == 0 || argumentos[0].Equals("listar", StringComparison.OrdinalIgnoreCase))
        {
            var estado = _gerenciadorAplicativos.ObterEstadoAtual();
            if (estado.Grupos.Count == 0) return "Nenhum grupo configurado. Uso: /grupos criar <nome> <app1,app2>";
            var linhas = estado.Grupos.Select(g =>
            {
                var apps = string.Join(", ", g.Aplicativos.Select(CatalogoAplicativosAutorizados.ObterNomeExibicao));
                var marca = string.Equals(estado.GrupoRestauracaoPosReinicio, g.Nome, StringComparison.OrdinalIgnoreCase) ? " [restaurar pós-reinício]" : string.Empty;
                return $"- {g.Nome}: {apps}{marca}";
            });
            return $"Grupos configurados:{Environment.NewLine}{string.Join(Environment.NewLine, linhas)}";
        }

        var sub = argumentos[0].Trim().ToLowerInvariant();
        if (sub == "criar" && argumentos.Length == 3)
        {
            var apps = argumentos[2].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return _gerenciadorAplicativos.CriarOuAtualizarGrupo(argumentos[1], apps).MensagemPtBr;
        }
        if (sub == "remover" && argumentos.Length == 2) return _gerenciadorAplicativos.RemoverGrupo(argumentos[1]).MensagemPtBr;
        if (sub == "abrir" && argumentos.Length == 2) return (await _gerenciadorAplicativos.AbrirGrupoAsync(argumentos[1], cancellationToken).ConfigureAwait(false)).MensagemPtBr;
        if (sub == "fechar" && argumentos.Length == 2) return $"Confirmação recente necessária para fechar o grupo '{SanitizadorLogSeguro.SanitizarTexto(argumentos[1], 24)}', pelo fluxo de confirmação do Telegram. Os aplicativos foram mantidos abertos.";
        if (sub == "restaurar" && argumentos.Length == 2)
        {
            var alvo = argumentos[1].Equals("nenhum", StringComparison.OrdinalIgnoreCase) ? null : argumentos[1];
            return _gerenciadorAplicativos.DefinirGrupoRestauracaoPosReinicio(alvo).MensagemPtBr;
        }
        return "Uso: /grupos [listar | criar <nome> <app1,app2> | remover <nome> | abrir <nome> | fechar <nome> | restaurar <nome|nenhum>]";
    }

    private async Task<string> ProcessarComandoAgentesAsync(CancellationToken cancellationToken)
    {
        if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
        var agentes = await _gerenciadorAplicativos.ConsultarAgentesAsync(cancellationToken).ConfigureAwait(false);
        var linhas = agentes.Select(a =>
        {
            var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(a.Aplicativo);
            var ram = a.RamMb.HasValue ? $"{a.RamMb:0.0} MB" : "indisponível";
            var cpu = a.CpuPercentual.HasValue ? $"{a.CpuPercentual:0.0}%" : "indisponível";
            var gpu = a.GpuPercentual.HasValue ? $"{a.GpuPercentual:0.0}%" : "indisponível";
            return $"- {nome}: {(a.EmExecucao ? "ativo" : "inativo")}, tarefa={a.EstadoTarefa}, RAM={ram}, CPU={cpu}, GPU={gpu} ({a.DetalhesPtBr})";
        });
        return $"Agentes monitorados (D5):{Environment.NewLine}{string.Join(Environment.NewLine, linhas)}";
    }

    private async Task<string> ProcessarComandoCotasAsync(CancellationToken cancellationToken)
    {
        if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
        var resumo = await _gerenciadorAplicativos.ConsultarCotasOpenUsageAsync(cancellationToken).ConfigureAwait(false);
        if (!resumo.Disponivel || resumo.Cotas.Count == 0) return $"Cotas OpenUsage: {resumo.MensagemPtBr}";
        var linhas = resumo.Cotas.Select(c =>
            $"- {c.Provedor}{(string.IsNullOrWhiteSpace(c.Plano) ? "" : $" ({c.Plano})")}: {(c.UsoPercentual.HasValue ? $"{c.UsoPercentual:0.0}%" : "s/d")} — {c.ResumoPtBr}");
        return $"Cotas OpenUsage:{Environment.NewLine}{string.Join(Environment.NewLine, linhas)}";
    }

    private string ProcessarComandoInicializacao(string[] argumentos)
    {
        if (_gerenciadorAplicativos is null) return "Gerenciador de aplicativos não configurado.";
        if (argumentos.Length != 3) return "Uso: /inicializacao <app> <auto|recuperacao|confirmacao> <on|off>";

        var modo = argumentos[1].Trim().ToLowerInvariant();
        var valor = argumentos[2].Trim().ToLowerInvariant() switch
        {
            "on" or "sim" or "1" or "ativar" => (bool?)true,
            "off" or "nao" or "não" or "0" or "desativar" => false,
            _ => null
        };
        if (!valor.HasValue) return "Valor inválido. Use on ou off.";

        return modo switch
        {
            "auto" => _gerenciadorAplicativos.DefinirPoliticaAplicativo(argumentos[0], iniciarComWindows: valor.Value).MensagemPtBr,
            "recuperacao" => _gerenciadorAplicativos.DefinirPoliticaAplicativo(argumentos[0], monitorarRecuperacao: valor.Value).MensagemPtBr,
            "confirmacao" when !valor.Value => "Desligar a exigência de confirmação de fechamento requer confirmação crítica (uso único, 60 s) pelo Telegram. Nenhuma política foi alterada.",
            "confirmacao" => _gerenciadorAplicativos.DefinirPoliticaAplicativo(argumentos[0], exigirConfirmacaoFechamento: true).MensagemPtBr,
            _ => "Opção inválida. Use auto, recuperacao ou confirmacao."
        };
    }
}
