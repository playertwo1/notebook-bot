using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;
using NotebookBot.Tray.Temas;

namespace NotebookBot.Tray.Painel.ViewModels;

/// <summary>Perfis: lista e aplicar. O editor é somente leitura nesta fase, com aviso (prancha 14).</summary>
public sealed class PaginaPerfisViewModel : PaginaBase
{
    public PaginaPerfisViewModel(ContextoPainel contexto)
        : base(contexto, "perfis", "Perfis e energia", "Oito perfis configuráveis. Aplicar muda o perfil ativo.")
    {
    }

    public override void Atualizar(PainelServicoIpc painel)
    {
        var linhas = new List<LinhaPagina>(painel.Perfis.Count);
        foreach (var perfil in painel.Perfis)
        {
            linhas.Add(new LinhaPagina(
                perfil.NomePtBr,
                perfil.DescricaoPtBr,
                perfil.Ativo ? "Ativo" : "Disponível",
                perfil.Ativo ? Tons.Destaque : Tons.Neutro,
                perfil.Ativo ? null : ComandoAcao("Aplicar", AcaoPainel.AplicarPerfil, perfil.Id),
                null,
                chave: $"perfil:{perfil.Id}"));
        }

        var faixas = new[]
        {
            new FaixaPagina(
                "Os perfis de energia são somente leitura nesta versão. Você pode escolher e aplicar qualquer perfil abaixo.",
                Tons.Ambar,
                null,
                chave: "aviso-editor"),
        };

        ReconciliarColecoes(linhas: linhas, faixas: faixas);
    }
}

/// <summary>Automações: agendamentos protegidos e cancelamento.</summary>
public sealed class PaginaAutomacoesViewModel : PaginaBase
{
    public PaginaAutomacoesViewModel(ContextoPainel contexto)
        : base(contexto, "automacoes", "Automações", "Agendamentos ativos. Cancelar remove a execução agendada.")
    {
    }

    public override void Atualizar(PainelServicoIpc painel)
    {
        var linhas = new List<LinhaPagina>(painel.Agendamentos.Count);
        foreach (var agendamento in painel.Agendamentos)
        {
            linhas.Add(new LinhaPagina(
                agendamento.DescricaoPtBr,
                agendamento.ProximaExecucaoUtc is { } proxima ? $"Próxima: {Formatacao.DataHora(proxima)}" : "Sem próxima execução",
                agendamento.EstadoPtBr,
                Tons.Azul,
                agendamento.Cancelavel
                    ? ComandoConfirmado(
                        "Cancelar",
                        AcaoPainel.CancelarAgendamento,
                        "Cancelar agendamento",
                        $"Cancelar o agendamento \"{agendamento.DescricaoPtBr}\"? A execução agendada será removida. Confirmar?",
                        agendamento.Id)
                    : null,
                null,
                chave: $"agendamento:{agendamento.Id}"));
        }

        var faixas = painel.Agendamentos.Count == 0
            ? new[] { new FaixaPagina("Nenhum agendamento ativo.", Tons.Neutro, null, chave: "vazio") }
            : Array.Empty<FaixaPagina>();

        ReconciliarColecoes(linhas: linhas, faixas: faixas);
    }
}

/// <summary>Alertas: avisos recentes por severidade e faixa crítica (prancha 19).</summary>
public sealed class PaginaAlertasViewModel : PaginaBase
{
    public PaginaAlertasViewModel(ContextoPainel contexto)
        : base(contexto, "alertas", "Alertas", "Avisos recentes por severidade.")
    {
    }

    public override void Atualizar(PainelServicoIpc painel)
    {
        var cartoes = CriarContagens(painel);
        var faixas = new List<FaixaPagina>(2);

        var critico = painel.AvisosRecentes.FirstOrDefault(a => a.Severidade == SeveridadeAviso.Critico);
        if (critico is not null)
        {
            faixas.Add(new FaixaPagina($"Alerta crítico: {critico.MensagemPtBr}", Tons.Vermelho, null, chave: "critico"));
        }

        var linhas = painel.AvisosRecentes
            .OrderByDescending(a => a.OcorridoEmUtc)
            .Select(LinhaAviso)
            .ToList();

        if (painel.AvisosRecentes.Count == 0)
        {
            faixas.Add(new FaixaPagina("Nenhum aviso recente.", Tons.Neutro, null, chave: "vazio"));
        }

        ReconciliarColecoes(cartoes: cartoes, linhas: linhas, faixas: faixas);
    }

    private static List<CartaoPagina> CriarContagens(PainelServicoIpc painel)
    {
        var cartoes = new List<CartaoPagina>(3);
        foreach (var severidade in new[] { SeveridadeAviso.Critico, SeveridadeAviso.Atencao, SeveridadeAviso.Informativo })
        {
            var quantidade = painel.AvisosRecentes.Count(a => a.Severidade == severidade);
            cartoes.Add(new CartaoPagina(
                Formatacao.NomeSeveridade(severidade),
                quantidade.ToString(Formatacao.Cultura),
                "Avisos recentes",
                string.Empty,
                Formatacao.TomSeveridade(severidade),
                Array.Empty<double?>(),
                chave: $"sev:{severidade}"));
        }

        return cartoes;
    }
}

/// <summary>Histórico: consumo de hoje, gráficos da última hora e avisos. Relatórios completos ficam no Telegram.</summary>
public sealed class PaginaHistoricoViewModel : PaginaBase
{
    public PaginaHistoricoViewModel(ContextoPainel contexto)
        : base(contexto, "historico", "Histórico", "Consumo de hoje, gráficos da última hora e avisos.")
    {
    }

    public override void Atualizar(PainelServicoIpc painel)
    {
        var cartoes = new List<CartaoPagina>(3)
        {
            Cartao(Indicador(painel, ContratoPainel.ChaveConsumoHojeKwh), "Consumo de hoje", "Acumulado de hoje", Tons.Neutro, chave: "consumo-hoje"),
            Cartao(Indicador(painel, ContratoPainel.ChaveCustoHoje), "Custo estimado", "Tarifa × consumo de hoje", Tons.Neutro, chave: "custo-hoje"),
            new CartaoPagina(
                "Avisos recentes",
                painel.AvisosRecentes.Count.ToString(Formatacao.Cultura),
                "Últimos avisos enviados",
                string.Empty,
                Tons.Neutro,
                Array.Empty<double?>(),
                chave: "avisos-recentes"),
        };

        var graficos = painel.SeriesUltimaHora
            .Select(serie => GraficoDe(serie, Tons.Destaque))
            .ToList();

        var linhas = painel.AvisosRecentes
            .OrderByDescending(a => a.OcorridoEmUtc)
            .Select(LinhaAviso)
            .ToList();

        var faixas = new[]
        {
            new FaixaPagina("Relatórios completos estão no comando /relatorio, no Telegram.", Tons.Azul, null, chave: "aviso-telegram"),
        };

        ReconciliarColecoes(cartoes: cartoes, graficos: graficos, linhas: linhas, faixas: faixas);
    }
}

/// <summary>Tela e tampa: estado da tela, política da tampa e ações de tela (prancha 40).</summary>
public sealed class PaginaTelaTampaViewModel : PaginaBase
{
    public PaginaTelaTampaViewModel(ContextoPainel contexto)
        : base(contexto, "tela-tampa", "Tela e tampa", "Apagar a tela, estado da tampa e modo autônomo.")
    {
    }

    public override void Atualizar(PainelServicoIpc painel)
    {
        // CP8 item 8: sem leitura da tela, não se afirma "acesa". O contrato TelaApagada é ignorado nesse caso.
        var tela = Indicador(painel, ChavesIndicadoresPainelEnergia.TelaEstado);
        var telaConhecida = tela is { Valor: not null, Origem: not OrigemValor.Indisponivel };
        var cartoes = new List<CartaoPagina>(3)
        {
            new CartaoPagina(
                "Tela",
                telaConhecida ? (tela!.Valor >= 1 ? "Apagada" : "Acesa") : "Desconhecido",
                telaConhecida ? "Sessão continua desbloqueada" : "Estado da tela desconhecido: leitura indisponível",
                string.Empty,
                Tons.Neutro,
                Array.Empty<double?>(),
                chave: "tela"),
            new CartaoPagina("Tampa", painel.EstadoTampaPtBr, "Política definida no serviço", string.Empty, Tons.Neutro, Array.Empty<double?>(), chave: "tampa"),
            new CartaoPagina(
                "Modo autônomo",
                painel.ModoAutonomoAtivo ? "Ativo" : "Desligado",
                "Mantém agentes e rede com a tela apagada",
                string.Empty,
                painel.ModoAutonomoAtivo ? Tons.Roxo : Tons.Neutro,
                Array.Empty<double?>(),
                chave: "modo-autonomo"),
        };

        var acoes = new[] { ComandoAcao("Apagar tela", AcaoPainel.ApagarTela, chave: "apagar-tela") };
        var faixas = new[] { new FaixaPagina("Apagar a tela mantém a sessão desbloqueada.", Tons.Azul, null, chave: "aviso-tela") };

        ReconciliarColecoes(cartoes: cartoes, faixas: faixas, acoes: acoes);
    }
}

/// <summary>
/// Configurações: tema, cor de destaque (lista fechada), vínculo do Telegram e executáveis locais já existentes.
/// </summary>
public sealed class PaginaConfiguracoesViewModel : PaginaBase
{
    public static readonly TimeSpan TimeoutOperacaoVinculoPadrao = ContextoPainel.TimeoutPadrao;
    public static readonly TimeSpan TimeoutRotacaoTokenPadrao = TimeSpan.FromSeconds(10);

    private readonly GerenciadorTemas _temas;
    private readonly IOperacoesVinculoIpc? _operacoesVinculo;
    private readonly TimeSpan _timeoutOperacaoVinculo;
    private readonly TimeSpan _timeoutRotacaoToken;
    private readonly Action<string> _copiarParaAreaTransferencia;
    private readonly RelayCommand _gerarDesafioVinculoCommand;
    private readonly RelayCommand _confirmarVinculoCommand;
    private readonly RelayCommand _rejeitarVinculoCommand;
    private readonly RelayCommand _rotacionarTokenCommand;
    private PreferenciasTema _preferencias;
    private string _mensagemTema = string.Empty;
    private bool _estaExecutandoOperacaoVinculo;

    public PaginaConfiguracoesViewModel(
        ContextoPainel contexto,
        GerenciadorTemas temas,
        PainelBandejaViewModel? vinculo,
        IOperacoesVinculoIpc? operacoesVinculo,
        TimeSpan? timeoutOperacaoVinculo = null,
        TimeSpan? timeoutRotacaoToken = null,
        Action<string>? copiarParaAreaTransferencia = null)
        : base(contexto, "configuracoes", "Configurações", "Tema, cor de destaque, vínculo do Telegram e executáveis locais.")
    {
        _temas = temas ?? throw new ArgumentNullException(nameof(temas));
        _operacoesVinculo = operacoesVinculo;
        _timeoutOperacaoVinculo = timeoutOperacaoVinculo ?? TimeoutOperacaoVinculoPadrao;
        _timeoutRotacaoToken = timeoutRotacaoToken ?? TimeoutRotacaoTokenPadrao;
        _copiarParaAreaTransferencia = copiarParaAreaTransferencia ?? Clipboard.SetText;
        _preferencias = temas.Carregar();
        Vinculo = vinculo;

        DefinirTemaCommand = new RelayCommand(p => { DefinirTema(p as string); return Task.CompletedTask; });
        DefinirDestaqueCommand = new RelayCommand(p => { DefinirDestaque(p as string); return Task.CompletedTask; });
        CopiarCodigoDesafioCommand = new RelayCommand(_ => { CopiarCodigoDesafio(); return Task.CompletedTask; });

        _gerarDesafioVinculoCommand = new RelayCommand(_ => GerarDesafioVinculoAsync(), () => !EstaExecutandoOperacaoVinculo);
        _confirmarVinculoCommand = new RelayCommand(_ => ConfirmarVinculoAsync(), () => !EstaExecutandoOperacaoVinculo && Vinculo?.PossuiSolicitacaoPendente == true);
        _rejeitarVinculoCommand = new RelayCommand(_ => RejeitarVinculoAsync(), () => !EstaExecutandoOperacaoVinculo && Vinculo?.PossuiSolicitacaoPendente == true);
        _rotacionarTokenCommand = new RelayCommand(ExecutarRotacionarTokenParametroAsync, () => !EstaExecutandoOperacaoVinculo);

        GerarDesafioVinculoCommand = _gerarDesafioVinculoCommand;
        ConfirmarVinculoCommand = _confirmarVinculoCommand;
        RejeitarVinculoCommand = _rejeitarVinculoCommand;
        RotacionarTokenCommand = _rotacionarTokenCommand;

        if (Vinculo is not null)
        {
            Vinculo.PropertyChanged += AoPropriedadeVinculoAlterada;
        }
    }

    public override bool FuncionaSemContato => true;

    public PainelBandejaViewModel? Vinculo { get; }

    public IOperacoesVinculoIpc? Gerenciador => _operacoesVinculo;

    public ICommand DefinirTemaCommand { get; }

    public ICommand DefinirDestaqueCommand { get; }

    public ICommand GerarDesafioVinculoCommand { get; }

    public ICommand ConfirmarVinculoCommand { get; }

    public ICommand RejeitarVinculoCommand { get; }

    public ICommand RotacionarTokenCommand { get; }

    public ICommand CopiarCodigoDesafioCommand { get; }

    public bool EstaExecutandoOperacaoVinculo
    {
        get => _estaExecutandoOperacaoVinculo;
        private set
        {
            if (Definir(ref _estaExecutandoOperacaoVinculo, value))
            {
                AtualizarComandosVinculo();
            }
        }
    }

    public string TemaAtual => _preferencias.Tema switch
    {
        TemaAplicativo.Claro => "Claro",
        TemaAplicativo.Amoled => "AMOLED",
        _ => "Escuro"
    };

    public string DestaqueAtual => _preferencias.Acento switch
    {
        AcentoDestaque.Azul => "Azul",
        AcentoDestaque.Roxo => "Roxo",
        AcentoDestaque.Ambar => "Âmbar",
        _ => "Verde padrão"
    };

    public string MensagemTema
    {
        get => _mensagemTema;
        private set => Definir(ref _mensagemTema, value);
    }

    public override void Atualizar(PainelServicoIpc painel)
    {
        // A configuração não depende da fotografia do serviço.
    }

    public Task<bool> GerarDesafioVinculoAsync() =>
        ExecutarOperacaoVinculoAsync(
            _timeoutOperacaoVinculo,
            "gerar o código de vínculo",
            async ct =>
            {
                await _operacoesVinculo!.GerarDesafioVinculoAsync(ehTrocaProprietario: false, ct).ConfigureAwait(false);
                return true;
            });

    public Task<bool> ConfirmarVinculoAsync()
    {
        var pendente = Vinculo?.SolicitacaoPendente;
        if (pendente is null)
        {
            RegistrarMensagemVinculo("Nenhuma solicitação de vínculo pendente para confirmar.", ehErro: true);
            return Task.FromResult(false);
        }

        return ExecutarOperacaoVinculoAsync(
            _timeoutOperacaoVinculo,
            "confirmar o vínculo do Telegram",
            async ct =>
            {
                var resultado = await _operacoesVinculo!.ConfirmarVinculoAsync(pendente.SolicitacaoId, pendente.UserId, ct).ConfigureAwait(false);
                return resultado.Sucesso;
            });
    }

    public Task<bool> RejeitarVinculoAsync()
    {
        var pendente = Vinculo?.SolicitacaoPendente;
        if (pendente is null)
        {
            RegistrarMensagemVinculo("Nenhuma solicitação de vínculo pendente para rejeitar.", ehErro: true);
            return Task.FromResult(false);
        }

        return ExecutarOperacaoVinculoAsync(
            _timeoutOperacaoVinculo,
            "rejeitar a solicitação de vínculo",
            async ct =>
            {
                var resultado = await _operacoesVinculo!.RejeitarVinculoAsync(pendente.SolicitacaoId, ct).ConfigureAwait(false);
                return resultado.Sucesso;
            });
    }

    public Task<bool> RotacionarTokenAsync(string? novoTokenBot, Action? limparEntrada = null)
    {
        if (string.IsNullOrWhiteSpace(novoTokenBot))
        {
            RegistrarMensagemVinculo("Informe o novo token do bot antes de rotacionar.", ehErro: true);
            return Task.FromResult(false);
        }

        return ExecutarOperacaoVinculoAsync(
            _timeoutRotacaoToken,
            "rotacionar o token do bot",
            async ct =>
            {
                var resultado = await _operacoesVinculo!.RotacionarTokenAsync(novoTokenBot, ct).ConfigureAwait(false);
                if (resultado.Sucesso && limparEntrada is not null)
                {
                    Contexto.DespacharUi(limparEntrada);
                }

                return resultado.Sucesso;
            });
    }

    public bool CopiarCodigoDesafio()
    {
        var codigo = Vinculo?.CodigoDesafioTemporario;
        if (string.IsNullOrWhiteSpace(codigo))
        {
            RegistrarMensagemVinculo("Nenhum código de vínculo ativo para copiar.", ehErro: true);
            return false;
        }

        try
        {
            _copiarParaAreaTransferencia(codigo);
            RegistrarMensagemVinculo("Código de vínculo copiado para a área de transferência.", ehErro: false);
            return true;
        }
        catch (ExternalException)
        {
            RegistrarMensagemVinculo("Não foi possível acessar a área de transferência. Selecione e copie o código manualmente.", ehErro: true);
            return false;
        }
    }

    public ResultadoOperacaoAplicativo? ConfigurarCaminhoExecutavelLocal(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoExecutavel)
    {
        if (Vinculo is null)
        {
            return null;
        }

        var resultado = Vinculo.ConfigurarCaminhoExecutavelLocal(aplicativo, caminhoExecutavel);
        Contexto.Informar(
            resultado.MensagemPtBr,
            resultado.Sucesso ? TomNotificacaoPainel.Sucesso : TomNotificacaoPainel.Erro);
        return resultado;
    }

    public ResultadoOperacaoAplicativo? RemoverCaminhoExecutavelLocal(AplicativoSessaoAutorizado aplicativo)
        => ConfigurarCaminhoExecutavelLocal(aplicativo, null);

    public void DefinirTema(string? nome)
    {
        if (!Enum.TryParse<TemaAplicativo>(nome, ignoreCase: true, out var tema))
        {
            return;
        }

        AplicarPreferencias(new PreferenciasTema(tema, _preferencias.Acento));
    }

    public void DefinirDestaque(string? nome)
    {
        if (!Enum.TryParse<AcentoDestaque>(nome, ignoreCase: true, out var acento))
        {
            return;
        }

        AplicarPreferencias(new PreferenciasTema(_preferencias.Tema, acento));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Vinculo is not null)
        {
            Vinculo.PropertyChanged -= AoPropriedadeVinculoAlterada;
        }

        base.Dispose(disposing);
    }

    private Task ExecutarRotacionarTokenParametroAsync(object? parameter)
    {
        if (parameter is PasswordBox caixa)
        {
            return RotacionarTokenAsync(caixa.Password, caixa.Clear);
        }

        return RotacionarTokenAsync(parameter as string);
    }

    private async Task<bool> ExecutarOperacaoVinculoAsync(
        TimeSpan timeout,
        string descricaoOperacaoPtBr,
        Func<CancellationToken, Task<bool>> operacao)
    {
        if (EstaExecutandoOperacaoVinculo)
        {
            return false;
        }

        if (_operacoesVinculo is null)
        {
            RegistrarMensagemVinculo($"Não foi possível {descricaoOperacaoPtBr}: o serviço do Notebook Bot não está disponível nesta sessão.", ehErro: true);
            return false;
        }

        Contexto.DespacharUi(() => EstaExecutandoOperacaoVinculo = true);
        RegistrarMensagemVinculo($"Aguardando resposta do serviço para {descricaoOperacaoPtBr}...", ehErro: false);

        try
        {
            using var cts = new CancellationTokenSource(timeout);
            return await operacao(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            RegistrarMensagemVinculo($"Não foi possível {descricaoOperacaoPtBr}: o serviço não respondeu em {timeout.TotalSeconds:0} segundos. Tente novamente.", ehErro: true);
            return false;
        }
        catch (TimeoutException)
        {
            RegistrarMensagemVinculo($"Não foi possível {descricaoOperacaoPtBr}: tempo limite esgotado ao aguardar o serviço. Tente novamente.", ehErro: true);
            return false;
        }
        catch (IOException)
        {
            RegistrarMensagemVinculo($"Não foi possível {descricaoOperacaoPtBr}: sem contato com o serviço Notebook Bot. Verifique se o serviço está em execução.", ehErro: true);
            return false;
        }
        catch (InvalidOperationException ex)
        {
            var detalhe = SanitizadorLogSeguro.SanitizarTexto(ex.Message, 160);
            RegistrarMensagemVinculo($"Não foi possível {descricaoOperacaoPtBr}: {detalhe}", ehErro: true);
            return false;
        }
        finally
        {
            Contexto.DespacharUi(() => EstaExecutandoOperacaoVinculo = false);
        }
    }

    private void RegistrarMensagemVinculo(string mensagemPtBr, bool ehErro = false) =>
        Vinculo?.RegistrarMensagemOperacaoVinculo(mensagemPtBr, ehErro);

    private void AoPropriedadeVinculoAlterada(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PainelBandejaViewModel.PossuiSolicitacaoPendente) or null)
        {
            Contexto.DespacharUi(AtualizarComandosVinculo);
        }

        if (e.PropertyName is nameof(PainelBandejaViewModel.MensagemOperacaoVinculo) or null)
        {
            var mensagem = Vinculo?.MensagemOperacaoVinculo;
            if (!string.IsNullOrWhiteSpace(mensagem))
            {
                var tom = Vinculo?.TomMensagemOperacaoVinculo switch
                {
                    Tons.Vermelho => TomNotificacaoPainel.Erro,
                    Tons.Destaque => TomNotificacaoPainel.Sucesso,
                    _ => TomNotificacaoPainel.Aviso
                };
                Contexto.DespacharUi(() => Contexto.Informar(mensagem, tom));
            }
        }
    }

    private void AtualizarComandosVinculo()
    {
        _gerarDesafioVinculoCommand.AtualizarPodeExecutar();
        _confirmarVinculoCommand.AtualizarPodeExecutar();
        _rejeitarVinculoCommand.AtualizarPodeExecutar();
        _rotacionarTokenCommand.AtualizarPodeExecutar();
    }

    private void AplicarPreferencias(PreferenciasTema nova)
    {
        try
        {
            _temas.DefinirPreferencias(nova);
            _preferencias = nova;
            Notificar(nameof(TemaAtual));
            Notificar(nameof(DestaqueAtual));
            MensagemTema = $"Tema {TemaAtual} com destaque {DestaqueAtual} aplicado.";
            Contexto.Informar(MensagemTema, TomNotificacaoPainel.Sucesso);
        }
        catch (IOException ex)
        {
            Notificar(nameof(TemaAtual));
            Notificar(nameof(DestaqueAtual));
            MensagemTema = $"Não foi possível salvar a escolha: {ex.Message}";
            Contexto.Informar(MensagemTema, TomNotificacaoPainel.Erro);
        }
        catch (UnauthorizedAccessException ex)
        {
            Notificar(nameof(TemaAtual));
            Notificar(nameof(DestaqueAtual));
            MensagemTema = $"Não foi possível salvar a escolha: {ex.Message}";
            Contexto.Informar(MensagemTema, TomNotificacaoPainel.Erro);
        }
    }
}
