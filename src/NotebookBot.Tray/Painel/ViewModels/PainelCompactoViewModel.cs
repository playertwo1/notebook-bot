using System.Collections.ObjectModel;
using System.Windows.Input;
using NotebookBot.Core;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;

namespace NotebookBot.Tray.Painel.ViewModels;

/// <summary>Barra do painel compacto. <c>Origem</c> é o rótulo Medido, Estimado ou Indisponível do indicador.</summary>
public sealed record BarraPainel(string Rotulo, string Valor, double Fracao, string Tom, string Origem = "");

public sealed record OpcaoPerfil(string Id, string Nome);

/// <summary>
/// Painel compacto da bandeja (prancha 05). Atualiza ao abrir, pelo botão e quando o serviço sinaliza mudança
/// enquanto estiver visível. Não tem timer.
/// </summary>
public sealed class PainelCompactoViewModel : ObservableObject, IDisposable
{
    public static readonly TimeSpan DuracaoAutoLimpezaSucesso = TimeSpan.FromSeconds(5);

    private readonly ContextoPainel _contexto;
    private readonly TimeSpan _duracaoAutoLimpezaSucesso;
    private readonly RelayCommand _atualizarCommand;
    private readonly RelayCommand _apagarTelaCommand;
    private readonly RelayCommand _descartarMensagemCommand;
    private bool _visivel;
    private bool _estaAtualizando;
    private bool _estaExecutandoAcao;
    private bool _carregandoPerfis;
    private bool _possuiLeituraAnterior;
    private bool _disposed;
    private EstadoConexaoPainel _estadoConexao = EstadoConexaoPainel.CarregandoInicial;
    private string _nomeDispositivo = "Notebook Bot";
    private string _estadoLinha = "Conectando ao serviço...";
    private string _tomEstado = Tons.Neutro;
    private string _atualizadoTexto = "Aguardando o primeiro sinal";
    private string _textoAgentes = "0 agentes ativos";
    private string? _perfilSelecionadoId;
    private NotificacaoStatusPainel? _notificacaoAcao;
    private CancellationTokenSource? _ctsAutoLimpeza;

    public PainelCompactoViewModel(ContextoPainel contexto, TimeSpan? duracaoAutoLimpezaSucesso = null)
    {
        _contexto = contexto ?? throw new ArgumentNullException(nameof(contexto));
        _duracaoAutoLimpezaSucesso = duracaoAutoLimpezaSucesso ?? DuracaoAutoLimpezaSucesso;
        _estaExecutandoAcao = _contexto.EstaExecutandoAcao;
        Barras = new ObservableCollection<BarraPainel>();
        Perfis = new ObservableCollection<OpcaoPerfil>();

        _atualizarCommand = new RelayCommand(_ => AtualizarAsync(), () => !EstaAtualizando && !_disposed);
        _apagarTelaCommand = new RelayCommand(_ => _contexto.ExecutarAsync(AcaoPainel.ApagarTela), () => PodeExecutarAcaoOnline);
        _descartarMensagemCommand = new RelayCommand(_ => { DescartarMensagem(); return Task.CompletedTask; });

        AtualizarCommand = _atualizarCommand;
        ApagarTelaCommand = _apagarTelaCommand;
        DescartarMensagemCommand = _descartarMensagemCommand;
        AbrirPainelCommand = new RelayCommand(_ => { AbrirPainelSolicitado?.Invoke(null); return Task.CompletedTask; });
        AbrirAgentesCommand = new RelayCommand(_ => { AbrirPainelSolicitado?.Invoke("aplicativos"); return Task.CompletedTask; });

        _contexto.Cliente.PainelInvalidado += AoPainelInvalidado;
        _contexto.MensagemAlterada += AoMensagemAlterada;
        _contexto.ExecutandoAcaoAlterado += AoExecutandoAcaoAlterado;
        _contexto.AcaoConcluida += AoAcaoConcluida;
    }

    /// <summary>Pedido de abertura da janela completa; o argumento é o id da página (ou nulo para a inicial).</summary>
    public event Action<string?>? AbrirPainelSolicitado;

    public ObservableCollection<BarraPainel> Barras { get; }

    public ObservableCollection<OpcaoPerfil> Perfis { get; }

    public ICommand AtualizarCommand { get; }

    public ICommand ApagarTelaCommand { get; }

    public ICommand AbrirPainelCommand { get; }

    public ICommand AbrirAgentesCommand { get; }

    public ICommand DescartarMensagemCommand { get; }

    public EstadoConexaoPainel EstadoConexao
    {
        get => _estadoConexao;
        private set
        {
            if (Definir(ref _estadoConexao, value))
            {
                Notificar(nameof(CarregandoInicial));
                Notificar(nameof(SemContato));
                NotificarEstadoControles();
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
                NotificarEstadoControles();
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
                NotificarEstadoControles();
            }
        }
    }

    public bool PodeExecutarAcaoOnline => !SemContato && !CarregandoInicial && !EstaAtualizando && !EstaExecutandoAcao && !_disposed;

    public bool PodeAlterarPerfil => PodeExecutarAcaoOnline && Perfis.Count > 0;

    public bool MostrarCarregando => Barras.Count == 0 && (CarregandoInicial || EstaAtualizando);

    public bool MostrarPlaceholderSemContato => SemContato && Barras.Count == 0 && !EstaAtualizando;

    public string TextoPlaceholderSemContato => "Sem contato com o serviço Notebook Bot. Verifique se o serviço está em execução e tente atualizar.";

    public string NomeDispositivo
    {
        get => _nomeDispositivo;
        private set => Definir(ref _nomeDispositivo, value);
    }

    public string EstadoLinha
    {
        get => _estadoLinha;
        private set => Definir(ref _estadoLinha, value);
    }

    public string TomEstado
    {
        get => _tomEstado;
        private set => Definir(ref _tomEstado, value);
    }

    public string AtualizadoTexto
    {
        get => _atualizadoTexto;
        private set => Definir(ref _atualizadoTexto, value);
    }

    public string TextoAgentes
    {
        get => _textoAgentes;
        private set => Definir(ref _textoAgentes, value);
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

    public string? PerfilSelecionadoId
    {
        get => _perfilSelecionadoId;
        set
        {
            if (_perfilSelecionadoId == value)
            {
                return;
            }

            _perfilSelecionadoId = value;
            Notificar();
            if (!_carregandoPerfis && PodeExecutarAcaoOnline && !string.IsNullOrWhiteSpace(value))
            {
                _ = AplicarPerfilSelecionadoAsync(value);
            }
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

    public void DefinirVisivel(bool visivel)
    {
        _visivel = visivel;
        if (visivel)
        {
            _ = AtualizarAsync(manual: false);
        }
    }

    /// <summary>Atualiza a bandeja compacta. "manual" vale só para o botão de atualizar; as atualizações automáticas dizem "Atualizado às HH:mm".</summary>
    public async Task AtualizarAsync(bool manual = true)
    {
        if (_estaAtualizando || _disposed)
        {
            return;
        }

        EstaAtualizando = true;
        EstadoConexao = _possuiLeituraAnterior && Barras.Count > 0
            ? EstadoConexaoPainel.Atualizando
            : EstadoConexaoPainel.CarregandoInicial;
        if (Barras.Count == 0)
        {
            EstadoLinha = "Conectando ao serviço...";
            TomEstado = Tons.Neutro;
        }

        try
        {
            var painel = await _contexto.ObterPainelAsync();
            if (painel is null)
            {
                TomEstado = Tons.Vermelho;
                EstadoLinha = "Sem contato com o serviço";
                Barras.Clear();
                AtualizadoTexto = TextoAtualizado(manual);
                EstadoConexao = EstadoConexaoPainel.SemContato;
                return;
            }

            _possuiLeituraAnterior = true;
            NomeDispositivo = "Notebook Bot";
            TomEstado = painel.EstadoIcone == EstadoIconeBandeja.Alerta ? Tons.Ambar : Tons.Destaque;
            EstadoLinha = $"Conectado · {painel.NomeDispositivo}";
            PreencherBarras(painel);
            PreencherPerfis(painel);
            // Só agentes em estado ativo entram na contagem (AgentePainel.EstadoPtBr = "Em execução" quando ativo).
            TextoAgentes = $"{painel.Agentes.Count(a => a.EstadoPtBr == EstadoAgenteAtivo)} agentes ativos";
            AtualizadoTexto = TextoAtualizado(manual);
            EstadoConexao = EstadoConexaoPainel.Conectado;
        }
        finally
        {
            EstaAtualizando = false;
            NotificarEstadoControles();
        }
    }

    private const string EstadoAgenteAtivo = "Em execução";

    private string TextoAtualizado(bool manual)
    {
        var hora = Formatacao.Hora(_contexto.Relogio.AgoraUtc);
        return manual ? $"Atualizado manualmente · {hora}" : $"Atualizado às {hora}";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelarAutoLimpeza();
        _contexto.Cliente.PainelInvalidado -= AoPainelInvalidado;
        _contexto.MensagemAlterada -= AoMensagemAlterada;
        _contexto.ExecutandoAcaoAlterado -= AoExecutandoAcaoAlterado;
        _contexto.AcaoConcluida -= AoAcaoConcluida;
        NotificarEstadoControles();
    }

    private Task AplicarPerfilSelecionadoAsync(string perfilId) =>
        _contexto.ExecutarAsync(AcaoPainel.AplicarPerfil, perfilId);

    private void PreencherBarras(PainelServicoIpc painel)
    {
        Barras.Clear();
        var bateria = Indicador(painel, ContratoPainel.ChaveBateria);
        var cpu = Indicador(painel, ContratoPainel.ChaveCpu);
        var temperatura = Indicador(painel, ContratoPainel.ChaveCpuTemperatura);
        var ram = Indicador(painel, ContratoPainel.ChaveRam);
        var usada = Indicador(painel, ContratoPainel.ChaveRamUsadaGb);
        var total = Indicador(painel, ContratoPainel.ChaveRamTotalGb);
        var gpu = Indicador(painel, ContratoPainel.ChaveGpu);

        Barras.Add(Barra("Bateria", bateria, Formatacao.TomBateria(bateria?.Valor)));
        Barras.Add(Barra($"CPU · {Formatacao.Numero(temperatura?.Valor, "0", "°C")}", cpu, Tons.Azul));
        Barras.Add(Barra($"RAM · {Formatacao.Numero(usada?.Valor, "0.0")} / {Formatacao.Numero(total?.Valor, "0", " GB")}", ram, Tons.Roxo));
        Barras.Add(Barra("GPU integrada", gpu, Tons.Destaque));
    }

    private static BarraPainel Barra(string rotulo, IndicadorPainel? indicador, string tom)
    {
        var valor = indicador?.Valor;
        return new BarraPainel(
            rotulo,
            Formatacao.Numero(valor, "0", "%"),
            valor is null ? 0 : Math.Clamp(valor.Value / 100.0, 0, 1),
            tom,
            Formatacao.Dica(indicador));
    }

    private void PreencherPerfis(PainelServicoIpc painel)
    {
        _carregandoPerfis = true;
        try
        {
            Perfis.Clear();
            foreach (var perfil in painel.Perfis)
            {
                Perfis.Add(new OpcaoPerfil(perfil.Id, perfil.NomePtBr));
            }

            _perfilSelecionadoId = painel.Perfis.FirstOrDefault(p => p.Ativo)?.Id;
            Notificar(nameof(PerfilSelecionadoId));
        }
        finally
        {
            _carregandoPerfis = false;
        }
    }

    private static IndicadorPainel? Indicador(PainelServicoIpc painel, string chave) =>
        painel.Indicadores.FirstOrDefault(i => i.Chave == chave);

    private void AoPainelInvalidado() => _contexto.DespacharUi(() =>
    {
        if (_visivel)
        {
            _ = AtualizarAsync(manual: false);
        }
    });

    private void AoAcaoConcluida() => _contexto.DespacharUi(() =>
    {
        if (_visivel)
        {
            _ = AtualizarAsync(manual: false);
        }
    });

    private void AoExecutandoAcaoAlterado(bool executando) => _contexto.DespacharUi(() =>
    {
        if (!_disposed)
        {
            EstaExecutandoAcao = executando;
        }
    });

    private void AoMensagemAlterada(NotificacaoStatusPainel? notificacao) => _contexto.DespacharUi(() =>
    {
        if (_disposed)
        {
            return;
        }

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

    private void NotificarEstadoControles()
    {
        Notificar(nameof(PodeExecutarAcaoOnline));
        Notificar(nameof(PodeAlterarPerfil));
        Notificar(nameof(MostrarCarregando));
        Notificar(nameof(MostrarPlaceholderSemContato));
        _atualizarCommand.AtualizarPodeExecutar();
        _apagarTelaCommand.AtualizarPodeExecutar();
    }
}
