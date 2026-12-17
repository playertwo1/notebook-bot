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
    private readonly ContextoPainel _contexto;
    private bool _visivel;
    private bool _atualizando;
    private bool _carregandoPerfis;
    private bool _disposed;
    private string _nomeDispositivo = "Notebook Bot";
    private string _estadoLinha = "Aguardando o serviço";
    private string _tomEstado = Tons.Vermelho;
    private string _atualizadoTexto = "Atualizado manualmente · —";
    private string _textoAgentes = "0 agentes ativos";
    private string _mensagemAcao = string.Empty;
    private string? _perfilSelecionadoId;
    private bool _semContato = true;

    public PainelCompactoViewModel(ContextoPainel contexto)
    {
        _contexto = contexto ?? throw new ArgumentNullException(nameof(contexto));
        Barras = new ObservableCollection<BarraPainel>();
        Perfis = new ObservableCollection<OpcaoPerfil>();

        AtualizarCommand = new RelayCommand(_ => AtualizarAsync());
        ApagarTelaCommand = new RelayCommand(_ => _contexto.ExecutarAsync(AcaoPainel.ApagarTela));
        AbrirPainelCommand = new RelayCommand(_ => { AbrirPainelSolicitado?.Invoke(null); return Task.CompletedTask; });
        AbrirAgentesCommand = new RelayCommand(_ => { AbrirPainelSolicitado?.Invoke("aplicativos"); return Task.CompletedTask; });

        _contexto.Cliente.PainelInvalidado += AoPainelInvalidado;
        _contexto.MensagemAlterada += AoMensagemAlterada;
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

    public string MensagemAcao
    {
        get => _mensagemAcao;
        private set => Definir(ref _mensagemAcao, value);
    }

    public bool SemContato
    {
        get => _semContato;
        private set => Definir(ref _semContato, value);
    }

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
            if (!_carregandoPerfis && !string.IsNullOrWhiteSpace(value))
            {
                _ = _contexto.ExecutarAsync(AcaoPainel.AplicarPerfil, value);
            }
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
                TomEstado = Tons.Vermelho;
                EstadoLinha = "Sem contato com o serviço";
                Barras.Clear();
                AtualizadoTexto = TextoAtualizado(manual);
                return;
            }

            SemContato = false;
            NomeDispositivo = "Notebook Bot";
            TomEstado = painel.EstadoIcone == EstadoIconeBandeja.Alerta ? Tons.Ambar : Tons.Destaque;
            EstadoLinha = $"Conectado · {painel.NomeDispositivo}";
            PreencherBarras(painel);
            PreencherPerfis(painel);
            // Só agentes em estado ativo entram na contagem (AgentePainel.EstadoPtBr = "Em execução" quando ativo).
            TextoAgentes = $"{painel.Agentes.Count(a => a.EstadoPtBr == EstadoAgenteAtivo)} agentes ativos";
            AtualizadoTexto = TextoAtualizado(manual);
        }
        finally
        {
            _atualizando = false;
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
        _contexto.Cliente.PainelInvalidado -= AoPainelInvalidado;
        _contexto.MensagemAlterada -= AoMensagemAlterada;
        _contexto.AcaoConcluida -= AoAcaoConcluida;
    }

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

        Barras.Add(Barra("Bateria (tomada)", bateria, Formatacao.TomBateria(bateria?.Valor)));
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

    private void AoMensagemAlterada(string mensagem) => _contexto.DespacharUi(() =>
    {
        if (_disposed)
        {
            return;
        }

        MensagemAcao = SanitizadorLogSeguro.SanitizarTexto(mensagem);
    });
}
