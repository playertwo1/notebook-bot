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

    private readonly ContextoPainel _contexto;
    private readonly ITemporizadorPainel _temporizador;
    private PaginaBase _paginaSelecionada;
    private bool _visivel;
    private bool _atualizando;
    private bool _semContato = true;
    private bool _disposed;
    private string _atualizadoTexto = "Aguardando o primeiro sinal";
    private string _estadoResumo = "Sem contato";
    private string _resumoDispositivo = "Notebook Bot";
    private string _mensagemAcao = string.Empty;

    public JanelaPrincipalViewModel(
        ContextoPainel contexto,
        ITemporizadorPainel temporizador,
        GerenciadorTemas temas,
        PainelBandejaViewModel? vinculo,
        GerenciadorConexaoIpcBandeja? gerenciador,
        bool demonstracao = false)
    {
        _contexto = contexto ?? throw new ArgumentNullException(nameof(contexto));
        _temporizador = temporizador ?? throw new ArgumentNullException(nameof(temporizador));
        ArgumentNullException.ThrowIfNull(temas);
        EhDemonstracao = demonstracao;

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

        AtualizarCommand = new RelayCommand(_ => AtualizarAsync());
        TentarNovamenteCommand = AtualizarCommand;
        OcultarCommand = new RelayCommand(_ => { OcultarSolicitado?.Invoke(); return Task.CompletedTask; });

        _contexto.Cliente.PainelInvalidado += AoPainelInvalidado;
        _contexto.MensagemAlterada += AoMensagemAlterada;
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
            NotificarEstadoContato();
        }
    }

    public bool EhDemonstracao { get; }

    public bool SemContato
    {
        get => _semContato;
        private set => Definir(ref _semContato, value);
    }

    public bool JanelaVisivel => _visivel;

    /// <summary>Texto do corpo quando nenhum painel foi recebido nesta sessão (prancha 28).</summary>
    public string TextoSemPainel => "Ainda não recebemos dados do serviço. Verifique se o serviço Notebook Bot está em execução.";

    /// <summary>Há um painel recebido nesta sessão. Pode estar desatualizado.</summary>
    public bool PossuiPainelAnterior => _contexto.UltimoSucessoUtc is not null;

    /// <summary>Sem contato e sem nenhum painel recebido em página dependente do serviço: o corpo mostra a mensagem centralizada.</summary>
    public bool SemPainelNenhum => _semContato && !PossuiPainelAnterior && !_paginaSelecionada.FuncionaSemContato;

    /// <summary>Sem contato com painel anterior ou em página utilizável offline: faixa de aviso no topo com Tentar novamente.</summary>
    public bool MostrarBannerSemContato => _semContato && (PossuiPainelAnterior || _paginaSelecionada.FuncionaSemContato);

    /// <summary>Sem contato em página dependente do serviço: a página fica esmaecida.</summary>
    public bool EsmaecerPaginaAtual => _semContato && !_paginaSelecionada.FuncionaSemContato;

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

    public string MensagemAcao
    {
        get => _mensagemAcao;
        private set => Definir(ref _mensagemAcao, value);
    }

    public ICommand AtualizarCommand { get; }

    public ICommand TentarNovamenteCommand { get; }

    public ICommand OcultarCommand { get; }

    public void SelecionarPagina(string? id)
    {
        var pagina = Paginas.FirstOrDefault(p => p.Id == id);
        if (pagina is not null)
        {
            PaginaSelecionada = pagina;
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
                    _ = AtualizarAsync();
                }
            });
            _ = AtualizarAsync();
        }
        else
        {
            _temporizador.Parar();
        }
    }

    public async Task AtualizarAsync()
    {
        if (_atualizando || _disposed)
        {
            return;
        }

        _atualizando = true;
        try
        {
            var painel = await _contexto.ObterPainelAsync();
            if (painel is null)
            {
                SemContato = true;
                EstadoResumo = "Sem contato";
                NotificarEstadoContato();
                return;
            }

            SemContato = false;
            foreach (var pagina in Paginas)
            {
                pagina.Atualizar(painel);
            }

            EstadoResumo = painel.ResumoEstadoPtBr;
            ResumoDispositivo = $"{painel.NomeDispositivo} · {painel.PerfilAtivoPtBr}";
            AtualizadoTexto = $"{Formatacao.DataHora(_contexto.Relogio.AgoraUtc)} · {(_visivel ? "ao vivo" : "manual")}";
            NotificarEstadoContato();
        }
        finally
        {
            _atualizando = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _temporizador.Parar();
        _contexto.Cliente.PainelInvalidado -= AoPainelInvalidado;
        _contexto.MensagemAlterada -= AoMensagemAlterada;
        _contexto.AcaoConcluida -= AoAcaoConcluida;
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

    private void AoMensagemAlterada(string mensagem) => _contexto.DespacharUi(() => MensagemAcao = mensagem);

    private void NotificarEstadoContato()
    {
        Notificar(nameof(TextoSemContato));
        Notificar(nameof(PossuiPainelAnterior));
        Notificar(nameof(SemPainelNenhum));
        Notificar(nameof(MostrarBannerSemContato));
        Notificar(nameof(EsmaecerPaginaAtual));
    }
}
