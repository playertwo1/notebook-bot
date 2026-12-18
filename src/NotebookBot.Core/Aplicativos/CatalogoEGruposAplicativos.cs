using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Aplicativos;

/// <summary>
/// Gerencia validação de allowlist, caminhos de executáveis, favoritos, políticas de aplicativos
/// e operações CRUD de grupos.
/// </summary>
internal sealed class CatalogoEGruposAplicativos
{
    private readonly EstadoInternoAplicativosEAgentes _estado;

    public CatalogoEGruposAplicativos(EstadoInternoAplicativosEAgentes estado)
    {
        _estado = estado ?? throw new ArgumentNullException(nameof(estado));
    }

    public ResultadoOperacaoAplicativo ConfigurarCaminhoExecutavelLocal(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoExecutavel)
    {
        if (aplicativo == AplicativoSessaoAutorizado.Nenhum || !Enum.IsDefined(aplicativo))
        {
            _estado.RegistrarRejeicaoForaDaAllowlist("configurar_caminho", aplicativo.ToString());
            return ResultadoOperacaoAplicativo.Falha("Aplicativo fora da lista previamente autorizada.", bloqueadoPorSeguranca: true);
        }

        string? caminhoValidado = null;
        if (!string.IsNullOrWhiteSpace(caminhoExecutavel))
        {
            var validacao = ValidadorExecutavelAutorizado.ValidarParaConfiguracao(aplicativo, caminhoExecutavel);
            if (!validacao.Valido || validacao.CaminhoCanonico is null)
            {
                return ResultadoOperacaoAplicativo.Falha(validacao.MensagemErroPtBr, bloqueadoPorSeguranca: true);
            }

            caminhoValidado = validacao.CaminhoCanonico;
        }

        lock (_estado.Trava)
        {
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
            var atualizados = estado.Aplicativos
                .Select(a => a.Aplicativo == aplicativo
                    ? a with { CaminhoExecutavelLocal = caminhoValidado }
                    : a)
                .ToArray();

            _estado.Repositorio.Salvar(estado with
            {
                Aplicativos = atualizados,
                AtualizadoEmUtc = _estado.Relogio.AgoraUtc.ToUniversalTime()
            });
        }

        return ResultadoOperacaoAplicativo.Ok(
            caminhoValidado is null
                ? $"Caminho local removido para '{CatalogoAplicativosAutorizados.ObterNomeExibicao(aplicativo)}'."
                : $"Caminho local atualizado para '{CatalogoAplicativosAutorizados.ObterNomeExibicao(aplicativo)}'.",
            [aplicativo]);
    }

    public ResultadoOperacaoAplicativo EditarFavorito(string? identificadorApp, bool favorito)
    {
        if (!CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(identificadorApp, out var app))
        {
            _estado.RegistrarRejeicaoForaDaAllowlist("editar_favorito", identificadorApp);
            return ResultadoOperacaoAplicativo.Falha(
                "Aplicativo não autorizado ou não reconhecido. Somente os aplicativos previamente autorizados podem ser editados.",
                bloqueadoPorSeguranca: true);
        }

        lock (_estado.Trava)
        {
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
            var atualizados = estado.Aplicativos
                .Select(a => a.Aplicativo == app ? a with { Favorito = favorito } : a)
                .ToArray();

            _estado.Repositorio.Salvar(estado with
            {
                Aplicativos = atualizados,
                AtualizadoEmUtc = _estado.Relogio.AgoraUtc.ToUniversalTime()
            });
        }

        var nome = CatalogoAplicativosAutorizados.ObterNomeExibicao(app);
        return ResultadoOperacaoAplicativo.Ok(
            favorito
                ? $"'{nome}' adicionado aos favoritos."
                : $"'{nome}' removido dos favoritos.",
            [app]);
    }

    public ResultadoOperacaoAplicativo DefinirPoliticaAplicativo(
        string? identificadorApp,
        bool? iniciarComWindows = null,
        bool? monitorarRecuperacao = null,
        bool? exigirConfirmacaoFechamento = null,
        bool? restaurarAposReinicio = null)
    {
        if (!CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(identificadorApp, out var app))
        {
            _estado.RegistrarRejeicaoForaDaAllowlist("definir_politica", identificadorApp);
            return ResultadoOperacaoAplicativo.Falha(
                "Aplicativo não autorizado ou não reconhecido.",
                bloqueadoPorSeguranca: true);
        }

        lock (_estado.Trava)
        {
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
            var atualizados = estado.Aplicativos
                .Select(a => a.Aplicativo == app
                    ? a with
                    {
                        IniciarComWindows = iniciarComWindows ?? a.IniciarComWindows,
                        MonitorarRecuperacao = monitorarRecuperacao ?? a.MonitorarRecuperacao,
                        ExigirConfirmacaoFechamento = exigirConfirmacaoFechamento ?? a.ExigirConfirmacaoFechamento,
                        RestaurarAposReinicio = restaurarAposReinicio ?? a.RestaurarAposReinicio
                    }
                    : a)
                .ToArray();

            _estado.Repositorio.Salvar(estado with
            {
                Aplicativos = atualizados,
                AtualizadoEmUtc = _estado.Relogio.AgoraUtc.ToUniversalTime()
            });
        }

        return ResultadoOperacaoAplicativo.Ok(
            $"Política atualizada para '{CatalogoAplicativosAutorizados.ObterNomeExibicao(app)}'.",
            [app]);
    }

    public ResultadoOperacaoAplicativo CriarOuAtualizarGrupo(
        string? nomeGrupo,
        IEnumerable<string> identificadoresApps,
        bool restaurarAposReinicio = false)
    {
        if (!TentarNormalizarNomeGrupo(nomeGrupo, out var grupoNormalizado))
        {
            return ResultadoOperacaoAplicativo.Falha(
                "Nome de grupo inválido. Use apenas letras, números, '-' ou '_' (máximo 18 caracteres).",
                bloqueadoPorSeguranca: true);
        }

        var resolvidos = new List<AplicativoSessaoAutorizado>();
        foreach (var item in identificadoresApps ?? [])
        {
            if (!CatalogoAplicativosAutorizados.TentarResolverPorIdentificador(item, out var app))
            {
                _estado.RegistrarRejeicaoForaDaAllowlist("criar_grupo", item);
                return ResultadoOperacaoAplicativo.Falha(
                    $"Aplicativo '{item}' não pertence à lista previamente autorizada.",
                    bloqueadoPorSeguranca: true);
            }

            if (!resolvidos.Contains(app))
            {
                resolvidos.Add(app);
            }
        }

        if (resolvidos.Count == 0)
        {
            return ResultadoOperacaoAplicativo.Falha("Informe ao menos um aplicativo autorizado para o grupo.");
        }

        lock (_estado.Trava)
        {
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
            var grupos = estado.Grupos
                .Where(g => !string.Equals(g.Nome, grupoNormalizado, StringComparison.OrdinalIgnoreCase))
                .Append(new GrupoAplicativos(grupoNormalizado, resolvidos, restaurarAposReinicio))
                .ToArray();

            var grupoRestauracao = restaurarAposReinicio
                ? grupoNormalizado
                : estado.GrupoRestauracaoPosReinicio;

            _estado.Repositorio.Salvar(estado with
            {
                Grupos = grupos,
                GrupoRestauracaoPosReinicio = grupoRestauracao,
                RestauracaoPosReinicioPendente = restaurarAposReinicio || estado.RestauracaoPosReinicioPendente,
                AtualizadoEmUtc = _estado.Relogio.AgoraUtc.ToUniversalTime()
            });
        }

        var nomes = string.Join(", ", resolvidos.Select(CatalogoAplicativosAutorizados.ObterNomeExibicao));
        return ResultadoOperacaoAplicativo.Ok(
            $"Grupo '{grupoNormalizado}' salvo com: {nomes}.",
            resolvidos);
    }

    public ResultadoOperacaoAplicativo RemoverGrupo(string? nomeGrupo)
    {
        if (!TentarNormalizarNomeGrupo(nomeGrupo, out var grupoNormalizado))
        {
            return ResultadoOperacaoAplicativo.Falha("Nome de grupo inválido.");
        }

        lock (_estado.Trava)
        {
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
            var restantes = estado.Grupos
                .Where(g => !string.Equals(g.Nome, grupoNormalizado, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            if (restantes.Length == estado.Grupos.Count)
            {
                return ResultadoOperacaoAplicativo.Falha($"Grupo '{grupoNormalizado}' não encontrado.");
            }

            var grupoRestauracao = string.Equals(estado.GrupoRestauracaoPosReinicio, grupoNormalizado, StringComparison.OrdinalIgnoreCase)
                ? null
                : estado.GrupoRestauracaoPosReinicio;

            _estado.Repositorio.Salvar(estado with
            {
                Grupos = restantes,
                GrupoRestauracaoPosReinicio = grupoRestauracao,
                AtualizadoEmUtc = _estado.Relogio.AgoraUtc.ToUniversalTime()
            });
        }

        return ResultadoOperacaoAplicativo.Ok($"Grupo '{grupoNormalizado}' removido.");
    }

    public ResultadoOperacaoAplicativo DefinirGrupoRestauracaoPosReinicio(string? nomeGrupo)
    {
        if (string.IsNullOrWhiteSpace(nomeGrupo))
        {
            lock (_estado.Trava)
            {
                var estado = _estado.Repositorio.CarregarOuCriarPadrao();
                _estado.Repositorio.Salvar(estado with
                {
                    GrupoRestauracaoPosReinicio = null,
                    RestauracaoPosReinicioPendente = false,
                    AtualizadoEmUtc = _estado.Relogio.AgoraUtc.ToUniversalTime()
                });
            }

            return ResultadoOperacaoAplicativo.Ok("Restauração automática de grupo pós-reinício desativada.");
        }

        if (!TentarNormalizarNomeGrupo(nomeGrupo, out var grupoNormalizado))
        {
            return ResultadoOperacaoAplicativo.Falha("Nome de grupo inválido.");
        }

        lock (_estado.Trava)
        {
            var estado = _estado.Repositorio.CarregarOuCriarPadrao();
            var grupo = estado.Grupos.FirstOrDefault(g => string.Equals(g.Nome, grupoNormalizado, StringComparison.OrdinalIgnoreCase));
            if (grupo is null)
            {
                return ResultadoOperacaoAplicativo.Falha($"Grupo '{grupoNormalizado}' não encontrado.");
            }

            var gruposAtualizados = estado.Grupos
                .Select(g => string.Equals(g.Nome, grupoNormalizado, StringComparison.OrdinalIgnoreCase)
                    ? g with { RestaurarAposReinicio = true }
                    : g with { RestaurarAposReinicio = false })
                .ToArray();

            _estado.Repositorio.Salvar(estado with
            {
                Grupos = gruposAtualizados,
                GrupoRestauracaoPosReinicio = grupoNormalizado,
                RestauracaoPosReinicioPendente = true,
                AtualizadoEmUtc = _estado.Relogio.AgoraUtc.ToUniversalTime()
            });
        }

        return ResultadoOperacaoAplicativo.Ok(
            $"Grupo '{grupoNormalizado}' configurado para restauração após reiniciar o Windows.");
    }

    public static bool TentarNormalizarNomeGrupo(string? nomeGrupo, out string normalizado)
    {
        normalizado = string.Empty;
        if (string.IsNullOrWhiteSpace(nomeGrupo))
        {
            return false;
        }

        var candidato = nomeGrupo.Trim().ToLowerInvariant();
        if (candidato.Length > 18)
        {
            return false;
        }

        foreach (var ch in candidato)
        {
            if (!(char.IsLetterOrDigit(ch) || ch is '-' or '_'))
            {
                return false;
            }
        }

        normalizado = candidato;
        return true;
    }
}
