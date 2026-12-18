using System.Windows.Input;
using NotebookBot.Core.Painel;
using NotebookBot.Tray.Temas;

namespace NotebookBot.Tray.Painel.ViewModels;

/// <summary>
/// Janela completa Notebook Bot. Atualiza ao abrir, no botão Atualizar e em PainelInvalidado, mas só com a janela
/// visível. Com a janela visível e não minimizada, a cada 5 s. Ao ocultar ou minimizar, o temporizador para.
/// </summary>
public sealed class JanelaPrincipalViewModel : ObservableObject, IDisposable
{
    public static readonly TimeSpan IntervaloAoVivo = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DuracaoAutoLimpezaSucesso = TimeSpan.FromSeconds(5);

    private readonly ContextoPainel _contexto;
    private readonly ITemporizadorPainel _temporizador;
    private readonly TimeSpan _duracaoAutoLimpezaSucesso;
    private readonly RelayCommand _atualizarCommand;
    private readonly RelayCommand _descartarMensagemCommand;
    private readonly Dictionary<PaginaBase, PainelServicoIpc> _ultimoPainelPorPagina = [];
    private PaginaBase _paginaSelecionada;
    private PainelServicoIpc? _ultimoPainel;
    private bool _visivel;
    private bool _estaAtualizando;
    private bool _estaExecutandoAcao;
    private EstadoConexaoPainel _estadoConexao = EstadoConexaoPainel.CarregandoInicial;
    private bool _disposed;
    private string _atualizadoTexto = "Aguardando o primeiro sinal";
    private string _estadoResumo = "Carregando...";
    private string _resumoDispositivo = "Notebook Bot";
    private NotificacaoStatusPainel? _notificacaoAcao;
    private CancellationTokenSource? _ctsAutoLimpeza;

    public JanelaPrincipalViewModel(
        ContextoPainel contexto,
        ITemporizadorPainel temporizador,
        GerenciadorTemas temas,
        PainelBandejaViewModel? vinculo,
        IOperacoesVinculoIpc? gerenciador,
        bool demonstracao = false,
        TimeSpan? duracaoAutoLimpezaSucesso = null)
    {
        _contexto = contexto ?? throw new ArgumentNullException(nameof(contexto));
        _temporizador = temporizador ?? throw new ArgumentNullException(nameof(temporizador));
        ArgumentNullException.ThrowIfNull(temas);
        EhDemonstracao = demonstracao;
        _duracaoAutoLimpezaSucesso = duracaoAutoLimpezaSucesso ?? DuracaoAutoLimpezaSucesso;
        _estaExecutandoAcao = _contexto.EstaExecutandoAcao;

        Paginas =
        [
            new PaginaVisaoGeralViewModel(contexto),
            new PaginaMonitoramentoViewModel(contexto),
            new PaginaEnergiaViewModel(contexto),
            new PaginaAplicativosViewModel(contexto),
            new PaginaPerfisViewModel(contexto),
            new PaginaAutomacoesViewModel(contexto),
            new PaginaAlertasViewModel(contexto),
            new PaginaHistoricoViewModel(contexto),
            new PaginaTelaTampaViewModel(contexto),
            new PaginaConfiguracoesViewModel(contexto, temas, vinculo, gerenciador),
        ];
        _paginaSelecionada = Paginas[0];

        _atualizarCommand = new RelayCommand(_ => AtualizarAsync(), () => !EstaAtualizando && !_disposed);
        AtualizarCommand = _atualizarCommand;
        TentarNovamenteCommand = _atualizarCommand;
        OcultarCommand = new RelayCommand(_ => { OcultarSolicitado?.Invoke(); return Task.CompletedTask; });
        _descartarMensagemCommand = new RelayCommand(_ => { DescartarMensagem(); return Task.CompletedTask; });
        DescartarMensagemCommand = _descartarMensagemCommand;

        _contexto.Cliente.PainelInvalidado += AoPainelInvalidado;
        _contexto.MensagemAlterada += AoMensagemAlterada;
        _contexto.ExecutandoAcaoAlterado += AoExecutandoAcaoAlterado;
        // Toda ação (inclusive a que não teve resposta a tempo) pede nova leitura do painel, como na bandeja compacta.
        _contexto.AcaoConcluida += AoAcaoConcluida;
    }

    /// <summary>Pedido para ocultar a janela na bandeja (a janela decide como esconder).</summary>
    public event Action? OcultarSolicitado;

    public IReadOnlyList<PaginaBase> Paginas { get; }

    public PaginaBase PaginaSelecionada
    {
        get => _paginaSelecionada;
        set
        {
            if (value is null || ReferenceEquals(_paginaSelecionada, value))
            {
                return;
            }

            Definir(ref _paginaSelecionada, value);
            if (_ultimoPainel is not null
                && (!_ultimoPainelPorPagina.TryGetValue(value, out var aplicado) || !ReferenceEquals(aplicado, _ultimoPainel)))
            {
                value.Atualizar(_ultimoPainel);
                _ultimoPainelPorPagina[value] = _ultimoPainel;
            }

            NotificarEstadoContato();
        }
    }

    public bool EhDemonstracao { get; }

    public EstadoConexaoPainel EstadoConexao
    {
        get => _estadoConexao;
        private set
        {
            if (Definir(ref _estadoConexao, value))
            {
                Notificar(nameof(CarregandoInicial));
                Notificar(nameof(SemContato));
                NotificarEstadoContato();
            }
        }
    }

    public bool CarregandoInicial => _estadoConexao == EstadoConexaoPainel.CarregandoInicial;

    public bool SemContato => _estadoConexao == EstadoConexaoPainel.SemContato;

    public bool EstaAtualizando
    {
        get => _estaAtualizando;
        private set
        {
            if (Definir(ref _estaAtualizando, value))
            {
                _atualizarCommand.AtualizarPodeExecutar();
                Notificar(nameof(EstaOcupado));
                Notificar(nameof(TextoEstadoOcupado));
            }
        }
    }

    public bool EstaExecutandoAcao
    {
        get => _estaExecutandoAcao;
        private set
        {
            if (Definir(ref _estaExecutandoAcao, value))
            {
                Notificar(nameof(EstaOcupado));
                Notificar(nameof(TextoEstadoOcupado));
            }
        }
    }

    public bool EstaOcupado => EstaAtualizando || EstaExecutandoAcao;

    public string TextoEstadoOcupado => EstaExecutandoAcao
        ? "Executando ação..."
        : EstaAtualizando
            ? "Atualizando..."
            : string.Empty;

    public bool JanelaVisivel => _visivel;

    /// <summary>Texto do corpo quando nenhum painel foi recebido nesta sessão (prancha 28).</summary>
    public string TextoSemPainel => "Ainda não recebemos dados do serviço. Verifique se o serviço Notebook Bot está em execução.";

    /// <summary>Há um painel recebido nesta sessão. Pode estar desatualizado.</summary>
    public bool PossuiPainelAnterior => _contexto.UltimoSucessoUtc is not null;

    /// <summary>Sem contato e sem nenhum painel recebido em página dependente do serviço: o corpo mostra a mensagem centralizada.</summary>
    public bool SemPainelNenhum => SemContato && !PossuiPainelAnterior && !_paginaSelecionada.FuncionaSemContato;

    /// <summary>Sem contato com painel anterior ou em página utilizável offline: faixa de aviso no topo com Tentar novamente.</summary>
    public bool MostrarBannerSemContato => SemContato && (PossuiPainelAnterior || _paginaSelecionada.FuncionaSemContato);

    /// <summary>Sem contato em página dependente do serviço: a página fica esmaecida.</summary>
    public bool EsmaecerPaginaAtual => SemContato && !_paginaSelecionada.FuncionaSemContato;

    /// <summary>Texto da faixa de aviso, com o horário do último estado recebido.</summary>
    public string TextoSemContato
    {
        get
        {
            var ultimo = _contexto.UltimoSucessoUtc;
            if (ultimo is null)
            {
                return TextoSemPainel;
            }

            var decorrido = _contexto.Relogio.AgoraUtc - ultimo.Value;
            return $"Último estado recebido às {Formatacao.Hora(ultimo.Value)} (há {Formatacao.Tempo(decorrido)}). Perda de contato não comprova desligamento.";
        }
    }

    public string AtualizadoTexto
    {
        get => _atualizadoTexto;
        private set => Definir(ref _atualizadoTexto, value);
    }

    public string EstadoResumo
    {
        get => _estadoResumo;
        private set => Definir(ref _estadoResumo, value);
    }

    public string ResumoDispositivo
    {
        get => _resumoDispositivo;
        private set => Definir(ref _resumoDispositivo, value);
    }

    public NotificacaoStatusPainel? NotificacaoAcao
    {
        get => _notificacaoAcao;
        private set
        {
            if (Definir(ref _notificacaoAcao, value))
            {
                Notificar(nameof(MensagemAcao));
                Notificar(nameof(TomMensagemAcao));
                Notificar(nameof(MostrarMensagemAcao));
            }
        }
    }

    public string MensagemAcao => _notificacaoAcao?.MensagemPtBr ?? string.Empty;

    public string TomMensagemAcao => _notificacaoAcao?.TomEstilo ?? Tons.Neutro;

    public bool MostrarMensagemAcao => _notificacaoAcao is not null && !string.IsNullOrWhiteSpace(_notificacaoAcao.MensagemPtBr);

    public ICommand AtualizarCommand { get; }

    public ICommand TentarNovamenteCommand { get; }

    public ICommand OcultarCommand { get; }

    public ICommand DescartarMensagemCommand { get; }

    public void SelecionarPagina(string? id)
    {
        var pagina = Paginas.FirstOrDefault(p => p.Id == id);
        if (pagina is not null)
        {
            PaginaSelecionada = pagina;
        }
    }

    public void DescartarMensagem()
    {
        CancelarAutoLimpeza();
        var atual = _notificacaoAcao;
        NotificacaoAcao = null;
        if (atual?.Descartar is not null)
        {
            atual.Descartar();
        }
        else
        {
            _contexto.LimparMensagem();
        }
    }

    /// <summary>Liga ou desliga a atualização conforme a janela esteja visível e não minimizada.</summary>
    public void DefinirJanelaVisivel(bool visivel)
    {
        if (_visivel == visivel)
        {
            return;
        }

        _visivel = visivel;
        Notificar(nameof(JanelaVisivel));
        if (visivel)
        {
            _temporizador.Iniciar(IntervaloAoVivo, () =>
            {
                if (_visivel)
                {
                    _ = AtualizarInternoAsync(somentePaginaSelecionada: true);
                }
            });
            _ = AtualizarAsync();
        }
        else
        {
            _temporizador.Parar();
        }
    }

    public Task AtualizarAsync() => AtualizarInternoAsync(somentePaginaSelecionada: false);

    private async Task AtualizarInternoAsync(bool somentePaginaSelecionada)
    {
        if (_estaAtualizando || _disposed)
        {
            return;
        }

        EstaAtualizando = true;
        EstadoConexao = PossuiPainelAnterior
            ? EstadoConexaoPainel.Atualizando
            : EstadoConexaoPainel.CarregandoInicial;
        if (!PossuiPainelAnterior)
        {
            EstadoResumo = "Carregando...";
        }

        try
        {
            var painel = await _contexto.ObterPainelAsync();
            if (painel is null)
            {
                EstadoResumo = "Sem contato";
                EstadoConexao = EstadoConexaoPainel.SemContato;
                NotificarEstadoContato();
                return;
            }

            _ultimoPainel = painel;
            if (somentePaginaSelecionada)
            {
                _paginaSelecionada.Atualizar(painel);
                _ultimoPainelPorPagina[_paginaSelecionada] = painel;
            }
            else
            {
                foreach (var pagina in Paginas)
                {
                    pagina.Atualizar(painel);
                    _ultimoPainelPorPagina[pagina] = painel;
                }
            }

            EstadoResumo = painel.ResumoEstadoPtBr;
            ResumoDispositivo = $"{painel.NomeDispositivo} · {painel.PerfilAtivoPtBr}";
            AtualizadoTexto = $"{Formatacao.DataHora(_contexto.Relogio.AgoraUtc)} · {(_visivel ? "ao vivo" : "manual")}";
            EstadoConexao = EstadoConexaoPainel.Conectado;
            NotificarEstadoContato();
        }
        finally
        {
            EstaAtualizando = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelarAutoLimpeza();
        _temporizador.Parar();
        _contexto.Cliente.PainelInvalidado -= AoPainelInvalidado;
        _contexto.MensagemAlterada -= AoMensagemAlterada;
        _contexto.ExecutandoAcaoAlterado -= AoExecutandoAcaoAlterado;
        _contexto.AcaoConcluida -= AoAcaoConcluida;
        foreach (var pagina in Paginas)
        {
            pagina.Dispose();
        }

        _atualizarCommand.AtualizarPodeExecutar();
    }

    private void AoAcaoConcluida() => _contexto.DespacharUi(() =>
    {
        if (_visivel)
        {
            _ = AtualizarAsync();
        }
    });

    private void AoPainelInvalidado() => _contexto.DespacharUi(() =>
    {
        if (_visivel)
        {
            _ = AtualizarAsync();
        }
    });

    private void AoExecutandoAcaoAlterado(bool executando) => _contexto.DespacharUi(() => EstaExecutandoAcao = executando);

    private void AoMensagemAlterada(NotificacaoStatusPainel? notificacao) => _contexto.DespacharUi(() =>
    {
        CancelarAutoLimpeza();
        NotificacaoAcao = notificacao;

        if (notificacao is { Tom: TomNotificacaoPainel.Sucesso } && !_disposed && _duracaoAutoLimpezaSucesso > TimeSpan.Zero)
        {
            var cts = new CancellationTokenSource();
            _ctsAutoLimpeza = cts;
            _ = AutoLimparSucessoAsync(notificacao, cts.Token);
        }
    });

    private async Task AutoLimparSucessoAsync(NotificacaoStatusPainel notificacao, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(_duracaoAutoLimpezaSucesso, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested || _disposed)
            {
                return;
            }

            _contexto.DespacharUi(() =>
            {
                if (ReferenceEquals(_notificacaoAcao, notificacao))
                {
                    DescartarMensagem();
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Substituída ou descartada manualmente.
        }
    }

    private void CancelarAutoLimpeza()
    {
        var anterior = Interlocked.Exchange(ref _ctsAutoLimpeza, null);
        if (anterior is not null)
        {
            anterior.Cancel();
            anterior.Dispose();
        }
    }

    private void NotificarEstadoContato()
    {
        Notificar(nameof(TextoSemContato));
        Notificar(nameof(PossuiPainelAnterior));
        Notificar(nameof(SemPainelNenhum));
        Notificar(nameof(MostrarBannerSemContato));
        Notificar(nameof(EsmaecerPaginaAtual));
    }
}
