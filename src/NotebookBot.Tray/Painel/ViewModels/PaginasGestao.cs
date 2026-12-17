using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using NotebookBot.Core;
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
        Limpar();

        foreach (var perfil in painel.Perfis)
        {
            Linhas.Add(new LinhaPagina(
                perfil.NomePtBr,
                perfil.DescricaoPtBr,
                perfil.Ativo ? "Ativo" : "Disponível",
                perfil.Ativo ? Tons.Destaque : Tons.Neutro,
                perfil.Ativo ? null : ComandoAcao("Aplicar", AcaoPainel.AplicarPerfil, perfil.Id),
                null));
        }

        Faixas.Add(new FaixaPagina(
            "Editor de perfis somente leitura nesta fase. Alterações entram em uma etapa futura.",
            Tons.Ambar,
            null));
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
        Limpar();

        foreach (var agendamento in painel.Agendamentos)
        {
            Linhas.Add(new LinhaPagina(
                agendamento.DescricaoPtBr,
                agendamento.ProximaExecucaoUtc is { } proxima ? $"Próxima: {Formatacao.DataHora(proxima)}" : "Sem próxima execução",
                agendamento.EstadoPtBr,
                Tons.Azul,
                agendamento.Cancelavel ? ComandoAcao("Cancelar", AcaoPainel.CancelarAgendamento, agendamento.Id, perigo: true) : null,
                null));
        }

        if (painel.Agendamentos.Count == 0)
        {
            Faixas.Add(new FaixaPagina("Nenhum agendamento ativo.", Tons.Neutro, null));
        }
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
        Limpar();

        AdicionarContagens(painel);

        var critico = painel.AvisosRecentes.FirstOrDefault(a => a.Severidade == SeveridadeAviso.Critico);
        if (critico is not null)
        {
            Faixas.Add(new FaixaPagina($"Alerta crítico: {critico.MensagemPtBr}", Tons.Vermelho, null));
        }

        foreach (var aviso in painel.AvisosRecentes.OrderByDescending(a => a.OcorridoEmUtc))
        {
            Linhas.Add(LinhaAviso(aviso));
        }

        if (painel.AvisosRecentes.Count == 0)
        {
            Faixas.Add(new FaixaPagina("Nenhum aviso recente.", Tons.Neutro, null));
        }
    }

    private void AdicionarContagens(PainelServicoIpc painel)
    {
        foreach (var severidade in new[] { SeveridadeAviso.Critico, SeveridadeAviso.Atencao, SeveridadeAviso.Informativo })
        {
            var quantidade = painel.AvisosRecentes.Count(a => a.Severidade == severidade);
            Cartoes.Add(new CartaoPagina(
                Formatacao.NomeSeveridade(severidade),
                quantidade.ToString(Formatacao.Cultura),
                "Avisos recentes",
                string.Empty,
                Formatacao.TomSeveridade(severidade),
                Array.Empty<double?>()));
        }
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
        Limpar();

        Cartoes.Add(Cartao(Indicador(painel, ContratoPainel.ChaveConsumoHojeKwh), "Consumo de hoje", "Acumulado de hoje", Tons.Neutro));
        Cartoes.Add(Cartao(Indicador(painel, ContratoPainel.ChaveCustoHoje), "Custo estimado", "Tarifa × consumo de hoje", Tons.Neutro));
        Cartoes.Add(new CartaoPagina(
            "Avisos recentes",
            painel.AvisosRecentes.Count.ToString(Formatacao.Cultura),
            "Últimos avisos enviados",
            string.Empty,
            Tons.Neutro,
            Array.Empty<double?>()));

        foreach (var serie in painel.SeriesUltimaHora)
        {
            Graficos.Add(GraficoDe(serie, Tons.Destaque));
        }

        foreach (var aviso in painel.AvisosRecentes.OrderByDescending(a => a.OcorridoEmUtc))
        {
            Linhas.Add(LinhaAviso(aviso));
        }

        Faixas.Add(new FaixaPagina("Relatórios completos estão no comando /relatorio, no Telegram.", Tons.Azul, null));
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
        Limpar();

        // CP8 item 8: sem leitura da tela, não se afirma "acesa". O contrato TelaApagada é ignorado nesse caso.
        var tela = Indicador(painel, ChavesIndicadoresPainelEnergia.TelaEstado);
        var telaConhecida = tela is { Valor: not null, Origem: not OrigemValor.Indisponivel };
        Cartoes.Add(new CartaoPagina(
            "Tela",
            telaConhecida ? (tela!.Valor >= 1 ? "Apagada" : "Acesa") : "Desconhecido",
            telaConhecida ? "Sessão continua desbloqueada" : "Estado da tela desconhecido: leitura indisponível",
            string.Empty,
            Tons.Neutro,
            Array.Empty<double?>()));
        Cartoes.Add(new CartaoPagina("Tampa", painel.EstadoTampaPtBr, "Política definida no serviço", string.Empty, Tons.Neutro, Array.Empty<double?>()));
        Cartoes.Add(new CartaoPagina(
            "Modo autônomo",
            painel.ModoAutonomoAtivo ? "Ativo" : "Desligado",
            "Mantém agentes e rede com a tela apagada",
            string.Empty,
            painel.ModoAutonomoAtivo ? Tons.Roxo : Tons.Neutro,
            Array.Empty<double?>()));

        Acoes.Add(ComandoAcao("Apagar tela", AcaoPainel.ApagarTela));
        Faixas.Add(new FaixaPagina("Apagar a tela mantém a sessão desbloqueada.", Tons.Azul, null));
    }
}

/// <summary>
/// Configurações: tema, cor de destaque (lista fechada), vínculo do Telegram e executáveis locais já existentes.
/// </summary>
public sealed class PaginaConfiguracoesViewModel : PaginaBase
{
    public static readonly TimeSpan TimeoutOperacaoVinculoPadrao = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan TimeoutRotacaoTokenPadrao = TimeSpan.FromSeconds(10);

    private readonly GerenciadorTemas _temas;
    private readonly IOperacoesVinculoIpc? _operacoesVinculo;
    private readonly TimeSpan _timeoutVinculo;
    private readonly TimeSpan _timeoutRotacaoToken;
    private readonly Action<string> _copiarParaAreaTransferencia;
    private PreferenciasTema _preferencias;
    private string _mensagemTema = string.Empty;

    public PaginaConfiguracoesViewModel(
        ContextoPainel contexto,
        GerenciadorTemas temas,
        PainelBandejaViewModel? vinculo,
        IOperacoesVinculoIpc? operacoesVinculo,
        TimeSpan? timeoutVinculo = null,
        TimeSpan? timeoutRotacaoToken = null,
        Action<string>? copiarParaAreaTransferencia = null)
        : base(contexto, "configuracoes", "Configurações", "Tema, cor de destaque, vínculo do Telegram e executáveis locais.")
    {
        _temas = temas ?? throw new ArgumentNullException(nameof(temas));
        _operacoesVinculo = operacoesVinculo;
        _timeoutVinculo = timeoutVinculo ?? TimeoutOperacaoVinculoPadrao;
        _timeoutRotacaoToken = timeoutRotacaoToken ?? TimeoutRotacaoTokenPadrao;
        _copiarParaAreaTransferencia = copiarParaAreaTransferencia ?? Clipboard.SetText;
        _preferencias = temas.Carregar();
        Vinculo = vinculo;
        DefinirTemaCommand = new RelayCommand(p => { DefinirTema(p as string); return Task.CompletedTask; });
        DefinirDestaqueCommand = new RelayCommand(p => { DefinirDestaque(p as string); return Task.CompletedTask; });
        GerarDesafioVinculoCommand = new RelayCommand(_ => GerarDesafioVinculoAsync());
        ConfirmarVinculoCommand = new RelayCommand(_ => ConfirmarVinculoAsync());
        RejeitarVinculoCommand = new RelayCommand(_ => RejeitarVinculoAsync());
        RotacionarTokenCommand = new RelayCommand(p => RotacionarTokenAsync(p as string));
        CopiarCodigoDesafioCommand = new RelayCommand(_ => { CopiarCodigoDesafio(); return Task.CompletedTask; });
    }

    public override bool FuncionaSemContato => true;

    public PainelBandejaViewModel? Vinculo { get; }

    public GerenciadorConexaoIpcBandeja? Gerenciador => _operacoesVinculo as GerenciadorConexaoIpcBandeja;

    public ICommand DefinirTemaCommand { get; }

    public ICommand DefinirDestaqueCommand { get; }

    public ICommand GerarDesafioVinculoCommand { get; }

    public ICommand ConfirmarVinculoCommand { get; }

    public ICommand RejeitarVinculoCommand { get; }

    public ICommand RotacionarTokenCommand { get; }

    public ICommand CopiarCodigoDesafioCommand { get; }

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

    public Task GerarDesafioVinculoAsync()
    {
        if (_operacoesVinculo is null)
        {
            PublicarErroVinculo("Serviço indisponível: não foi possível conectar ao canal local. Tente novamente quando o serviço estiver ativo.");
            return Task.CompletedTask;
        }

        return ExecutarOperacaoVinculoAsync(
            ct => _operacoesVinculo.GerarDesafioVinculoAsync(ehTrocaProprietario: false, ct),
            _timeoutVinculo,
            "gerar o código de vínculo");
    }

    public Task ConfirmarVinculoAsync()
    {
        var pendente = Vinculo?.SolicitacaoPendente;
        if (pendente is null)
        {
            PublicarErroVinculo("Nenhuma solicitação de vínculo pendente para confirmar.");
            return Task.CompletedTask;
        }

        if (_operacoesVinculo is null)
        {
            PublicarErroVinculo("Serviço indisponível: não foi possível conectar ao canal local. Tente novamente quando o serviço estiver ativo.");
            return Task.CompletedTask;
        }

        return ExecutarOperacaoVinculoAsync(
            ct => _operacoesVinculo.ConfirmarVinculoAsync(pendente.SolicitacaoId, pendente.UserId, ct),
            _timeoutVinculo,
            "confirmar o vínculo");
    }

    public Task RejeitarVinculoAsync()
    {
        var pendente = Vinculo?.SolicitacaoPendente;
        if (pendente is null)
        {
            PublicarErroVinculo("Nenhuma solicitação de vínculo pendente para rejeitar.");
            return Task.CompletedTask;
        }

        if (_operacoesVinculo is null)
        {
            PublicarErroVinculo("Serviço indisponível: não foi possível conectar ao canal local. Tente novamente quando o serviço estiver ativo.");
            return Task.CompletedTask;
        }

        return ExecutarOperacaoVinculoAsync(
            ct => _operacoesVinculo.RejeitarVinculoAsync(pendente.SolicitacaoId, ct),
            _timeoutVinculo,
            "rejeitar o vínculo");
    }

    public Task RotacionarTokenAsync(string? novoTokenBot)
    {
        if (string.IsNullOrWhiteSpace(novoTokenBot))
        {
            PublicarErroVinculo("Informe o novo token do bot antes de rotacionar.");
            return Task.CompletedTask;
        }

        if (_operacoesVinculo is null)
        {
            PublicarErroVinculo("Serviço indisponível: não foi possível conectar ao canal local. Tente novamente quando o serviço estiver ativo.");
            return Task.CompletedTask;
        }

        return ExecutarOperacaoVinculoAsync(
            ct => _operacoesVinculo.RotacionarTokenAsync(novoTokenBot, ct),
            _timeoutRotacaoToken,
            "rotacionar o token do bot");
    }

    public bool CopiarCodigoDesafio()
    {
        var codigo = Vinculo?.CodigoDesafioTemporario;
        if (string.IsNullOrWhiteSpace(codigo))
        {
            PublicarErroVinculo("Nenhum código de vínculo ativo para copiar.");
            return false;
        }

        try
        {
            _copiarParaAreaTransferencia(codigo);
            Vinculo?.RegistrarMensagemOperacaoVinculo("Código de vínculo copiado para a área de transferência.", ehErro: false);
            return true;
        }
        catch (ExternalException)
        {
            PublicarErroVinculo("Não foi possível acessar a área de transferência. Selecione e copie o código manualmente.");
            return false;
        }
    }

    private async Task ExecutarOperacaoVinculoAsync(
        Func<CancellationToken, Task> operacao,
        TimeSpan timeout,
        string acaoDescricao)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            await operacao(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            PublicarErroVinculo($"Tempo esgotado ao {acaoDescricao}. Verifique se o serviço Notebook Bot está ativo e tente novamente.");
        }
        catch (TimeoutException)
        {
            PublicarErroVinculo($"Tempo esgotado ao {acaoDescricao}. Verifique se o serviço Notebook Bot está ativo e tente novamente.");
        }
        catch (IOException)
        {
            PublicarErroVinculo("Serviço indisponível: não foi possível conectar ao canal local. Tente novamente quando o serviço estiver ativo.");
        }
        catch (InvalidOperationException ex)
        {
            var detalhe = SanitizadorLogSeguro.SanitizarTexto(ex.Message, 180);
            var mensagem = string.IsNullOrWhiteSpace(detalhe)
                ? $"Não foi possível {acaoDescricao}. Tente novamente."
                : $"Não foi possível {acaoDescricao}: {detalhe}";
            PublicarErroVinculo(mensagem);
        }
    }

    private void PublicarErroVinculo(string mensagemPtBr)
    {
        Vinculo?.RegistrarMensagemOperacaoVinculo(mensagemPtBr, ehErro: true);
    }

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

    private void AplicarPreferencias(PreferenciasTema nova)
    {
        try
        {
            _temas.DefinirPreferencias(nova);
            _preferencias = nova;
            Notificar(nameof(TemaAtual));
            Notificar(nameof(DestaqueAtual));
            MensagemTema = $"Tema {TemaAtual} com destaque {DestaqueAtual} aplicado.";
        }
        catch (IOException ex)
        {
            MensagemTema = $"Não foi possível salvar a escolha: {ex.Message}";
        }
        catch (UnauthorizedAccessException ex)
        {
            MensagemTema = $"Não foi possível salvar a escolha: {ex.Message}";
        }
    }
}
