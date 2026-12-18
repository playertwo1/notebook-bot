using System.Collections.ObjectModel;
using System.Windows.Input;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Painel;

namespace NotebookBot.Tray.Painel.ViewModels;

/// <summary>Cartão com valor, rótulo de origem (Dica: Medido, Estimado ou Indisponível), minigráfico e ícone.</summary>
public sealed class CartaoPagina : ObservableObject
{
    private string _titulo;
    private string _valor;
    private string _detalhe;
    private string _dica;
    private string _tom;
    private IReadOnlyList<double?> _serie;
    private string _icone;

    public CartaoPagina(
        string titulo,
        string valor,
        string detalhe,
        string dica,
        string tom,
        IReadOnlyList<double?> serie,
        string icone = "",
        string? chave = null)
    {
        Chave = string.IsNullOrWhiteSpace(chave) ? titulo : chave;
        _titulo = titulo;
        _valor = valor;
        _detalhe = detalhe;
        _dica = dica;
        _tom = tom;
        _serie = serie;
        _icone = icone;
    }

    public string Chave { get; }

    public string Titulo
    {
        get => _titulo;
        private set => Definir(ref _titulo, value);
    }

    public string Valor
    {
        get => _valor;
        private set => Definir(ref _valor, value);
    }

    public string Detalhe
    {
        get => _detalhe;
        private set => Definir(ref _detalhe, value);
    }

    public string Dica
    {
        get => _dica;
        private set => Definir(ref _dica, value);
    }

    public string Tom
    {
        get => _tom;
        private set => Definir(ref _tom, value);
    }

    public IReadOnlyList<double?> Serie
    {
        get => _serie;
        private set => Definir(ref _serie, value);
    }

    public string Icone
    {
        get => _icone;
        private set => Definir(ref _icone, value);
    }

    internal void Atualizar(CartaoPagina origem)
    {
        Titulo = origem.Titulo;
        Valor = origem.Valor;
        Detalhe = origem.Detalhe;
        Dica = origem.Dica;
        Tom = origem.Tom;
        if (!PaginaBase.SequenciasIguais(_serie, origem.Serie))
        {
            Serie = origem.Serie;
        }

        Icone = origem.Icone;
    }
}

/// <summary>Gráfico da última hora. <c>Instantes</c> alinha cada valor ao horário (eixo X); nulo é lacuna.</summary>
public sealed class GraficoPagina : ObservableObject
{
    private string _titulo;
    private string _unidade;
    private string _valorAtual;
    private IReadOnlyList<double?> _valores;
    private string _tom;
    private IReadOnlyList<DateTimeOffset>? _instantes;

    public GraficoPagina(
        string titulo,
        string unidade,
        string valorAtual,
        IReadOnlyList<double?> valores,
        string tom,
        IReadOnlyList<DateTimeOffset>? instantes = null,
        string? chave = null)
    {
        Chave = string.IsNullOrWhiteSpace(chave) ? titulo : chave;
        _titulo = titulo;
        _unidade = unidade;
        _valorAtual = valorAtual;
        _valores = valores;
        _tom = tom;
        _instantes = instantes;
    }

    public string Chave { get; }

    public string Titulo
    {
        get => _titulo;
        private set => Definir(ref _titulo, value);
    }

    public string Unidade
    {
        get => _unidade;
        private set => Definir(ref _unidade, value);
    }

    public string ValorAtual
    {
        get => _valorAtual;
        private set => Definir(ref _valorAtual, value);
    }

    public IReadOnlyList<double?> Valores
    {
        get => _valores;
        private set => Definir(ref _valores, value);
    }

    public string Tom
    {
        get => _tom;
        private set => Definir(ref _tom, value);
    }

    public IReadOnlyList<DateTimeOffset>? Instantes
    {
        get => _instantes;
        private set => Definir(ref _instantes, value);
    }

    internal void Atualizar(GraficoPagina origem)
    {
        Titulo = origem.Titulo;
        Unidade = origem.Unidade;
        ValorAtual = origem.ValorAtual;
        if (!PaginaBase.SequenciasIguais(_valores, origem.Valores))
        {
            Valores = origem.Valores;
        }

        Tom = origem.Tom;
        if (!PaginaBase.SequenciasIguais(_instantes, origem.Instantes))
        {
            Instantes = origem.Instantes;
        }
    }
}

public sealed class ComandoPagina : ObservableObject
{
    private string _texto;
    private ICommand _comando;
    private bool _perigo;

    public ComandoPagina(string texto, ICommand comando, bool perigo, string? chave = null, Func<object?, Task>? executar = null)
    {
        Chave = string.IsNullOrWhiteSpace(chave) ? texto : chave;
        _texto = texto;
        _comando = comando ?? throw new ArgumentNullException(nameof(comando));
        _perigo = perigo;
        ExecutarDelegate = executar;
    }

    public string Chave { get; }

    public string Texto
    {
        get => _texto;
        private set => Definir(ref _texto, value);
    }

    public ICommand Comando
    {
        get => _comando;
        private set => Definir(ref _comando, value);
    }

    public bool Perigo
    {
        get => _perigo;
        private set => Definir(ref _perigo, value);
    }

    internal Func<object?, Task>? ExecutarDelegate { get; private set; }

    internal void Atualizar(ComandoPagina origem)
    {
        Texto = origem.Texto;
        Perigo = origem.Perigo;
        if (_comando is RelayCommand relay && origem.ExecutarDelegate is not null)
        {
            relay.AtualizarExecutar(origem.ExecutarDelegate);
            ExecutarDelegate = origem.ExecutarDelegate;
        }
        else
        {
            Comando = origem.Comando;
            ExecutarDelegate = origem.ExecutarDelegate;
        }
    }
}

public sealed class LinhaPagina : ObservableObject
{
    private string _titulo;
    private string _detalhe;
    private string _estado;
    private string _tom;
    private ComandoPagina? _primario;
    private ComandoPagina? _secundario;
    private string? _secao;

    public LinhaPagina(
        string titulo,
        string detalhe,
        string estado,
        string tom,
        ComandoPagina? primario,
        ComandoPagina? secundario,
        string? secao = null,
        string? chave = null)
    {
        Chave = string.IsNullOrWhiteSpace(chave) ? titulo : chave;
        _titulo = titulo;
        _detalhe = detalhe;
        _estado = estado;
        _tom = tom;
        _primario = primario;
        _secundario = secundario;
        _secao = secao;
    }

    public string Chave { get; }

    public string Titulo
    {
        get => _titulo;
        private set => Definir(ref _titulo, value);
    }

    public string Detalhe
    {
        get => _detalhe;
        private set => Definir(ref _detalhe, value);
    }

    public string Estado
    {
        get => _estado;
        private set => Definir(ref _estado, value);
    }

    public string Tom
    {
        get => _tom;
        private set => Definir(ref _tom, value);
    }

    public ComandoPagina? Primario
    {
        get => _primario;
        private set => Definir(ref _primario, value);
    }

    public ComandoPagina? Secundario
    {
        get => _secundario;
        private set => Definir(ref _secundario, value);
    }

    public string? Secao
    {
        get => _secao;
        private set => Definir(ref _secao, value);
    }

    internal void Atualizar(LinhaPagina origem)
    {
        Titulo = origem.Titulo;
        Detalhe = origem.Detalhe;
        Estado = origem.Estado;
        Tom = origem.Tom;
        Secao = origem.Secao;
        Primario = ReconciliarComando(_primario, origem.Primario);
        Secundario = ReconciliarComando(_secundario, origem.Secundario);
    }

    internal static ComandoPagina? ReconciliarComando(ComandoPagina? atual, ComandoPagina? desejado)
    {
        if (desejado is null)
        {
            return null;
        }

        if (atual is not null && string.Equals(atual.Chave, desejado.Chave, StringComparison.Ordinal))
        {
            atual.Atualizar(desejado);
            return atual;
        }

        return desejado;
    }
}

public sealed class FaixaPagina : ObservableObject
{
    private string _texto;
    private string _tom;
    private ComandoPagina? _comando;

    public FaixaPagina(string texto, string tom, ComandoPagina? comando, string? chave = null)
    {
        Chave = string.IsNullOrWhiteSpace(chave) ? texto : chave;
        _texto = texto;
        _tom = tom;
        _comando = comando;
    }

    public string Chave { get; }

    public string Texto
    {
        get => _texto;
        private set => Definir(ref _texto, value);
    }

    public string Tom
    {
        get => _tom;
        private set => Definir(ref _tom, value);
    }

    public ComandoPagina? Comando
    {
        get => _comando;
        private set => Definir(ref _comando, value);
    }

    internal void Atualizar(FaixaPagina origem)
    {
        Texto = origem.Texto;
        Tom = origem.Tom;
        Comando = LinhaPagina.ReconciliarComando(_comando, origem.Comando);
    }
}

/// <summary>
/// Base das páginas da janela completa. Cada página recebe a fotografia do serviço e reconcilia suas coleções no
/// lugar; a view genérica desenha cartões, gráficos, linhas, faixas e ações reutilizando os contêineres WPF.
/// </summary>
public abstract class PaginaBase : ObservableObject, IDisposable
{
    private readonly List<RelayCommand> _comandosAcao = [];
    private bool _disposed;

    protected PaginaBase(ContextoPainel contexto, string id, string titulo, string subtitulo)
    {
        Contexto = contexto ?? throw new ArgumentNullException(nameof(contexto));
        Id = id;
        Titulo = titulo;
        Subtitulo = subtitulo;
        Contexto.ExecutandoAcaoAlterado += AoExecutandoAcaoAlterado;
        Contexto.EstadoIconeAlterado += AoEstadoIconeAlterado;
    }

    protected ContextoPainel Contexto { get; }

    public string Id { get; }

    public string Titulo { get; }

    public string Subtitulo { get; }

    /// <summary>Glifo da barra lateral (fonte do sistema).</summary>
    public string Icone => Iconografia.Pagina(Id);

    /// <summary>Número de colunas da grade de cartões (padrão 3; páginas com 4 cartões podem usar 2).</summary>
    public virtual int ColunasCartoes => 3;

    /// <summary>Indica se a página pode ser usada localmente mesmo sem contato com o serviço.</summary>
    public virtual bool FuncionaSemContato => false;

    public ObservableCollection<ComandoPagina> Acoes { get; } = [];

    public ObservableCollection<FaixaPagina> Faixas { get; } = [];

    public ObservableCollection<CartaoPagina> Cartoes { get; } = [];

    public ObservableCollection<GraficoPagina> Graficos { get; } = [];

    public ObservableCollection<LinhaPagina> Linhas { get; } = [];

    public abstract void Atualizar(PainelServicoIpc painel);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Contexto.ExecutandoAcaoAlterado -= AoExecutandoAcaoAlterado;
        Contexto.EstadoIconeAlterado -= AoEstadoIconeAlterado;
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
    }

    protected void ReconciliarColecoes(
        IReadOnlyList<CartaoPagina>? cartoes = null,
        IReadOnlyList<GraficoPagina>? graficos = null,
        IReadOnlyList<LinhaPagina>? linhas = null,
        IReadOnlyList<FaixaPagina>? faixas = null,
        IReadOnlyList<ComandoPagina>? acoes = null)
    {
        Reconciliar(Cartoes, cartoes ?? Array.Empty<CartaoPagina>(), c => c.Chave, (existente, novo) => existente.Atualizar(novo));
        Reconciliar(Graficos, graficos ?? Array.Empty<GraficoPagina>(), g => g.Chave, (existente, novo) => existente.Atualizar(novo));
        Reconciliar(Linhas, linhas ?? Array.Empty<LinhaPagina>(), l => l.Chave, (existente, novo) => existente.Atualizar(novo));
        Reconciliar(Faixas, faixas ?? Array.Empty<FaixaPagina>(), f => f.Chave, (existente, novo) => existente.Atualizar(novo));
        Reconciliar(Acoes, acoes ?? Array.Empty<ComandoPagina>(), a => a.Chave, (existente, novo) => existente.Atualizar(novo));
        SincronizarComandosAtivos();
    }

    internal static void Reconciliar<TItem>(
        ObservableCollection<TItem> colecao,
        IReadOnlyList<TItem> desejados,
        Func<TItem, string> obterChave,
        Action<TItem, TItem> atualizarItem)
        where TItem : class
    {
        if (desejados.Count == 0)
        {
            if (colecao.Count > 0)
            {
                colecao.Clear();
            }

            return;
        }

        var chavesDesejadas = new List<string>(desejados.Count);
        var contagemDesejada = new Dictionary<string, int>(StringComparer.Ordinal);
        var conjuntoDesejado = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < desejados.Count; i++)
        {
            var chaveBase = obterChave(desejados[i]);
            var ocorrencia = contagemDesejada.TryGetValue(chaveBase, out var atual) ? atual + 1 : 0;
            contagemDesejada[chaveBase] = ocorrencia;
            var chaveUnica = ocorrencia == 0 ? chaveBase : $"{chaveBase}#{ocorrencia}";
            chavesDesejadas.Add(chaveUnica);
            conjuntoDesejado.Add(chaveUnica);
        }

        var contagemExistente = new Dictionary<string, int>(StringComparer.Ordinal);
        var chavesExistentes = new List<string>(colecao.Count);
        for (var i = 0; i < colecao.Count; i++)
        {
            var chaveBase = obterChave(colecao[i]);
            var ocorrencia = contagemExistente.TryGetValue(chaveBase, out var atual) ? atual + 1 : 0;
            contagemExistente[chaveBase] = ocorrencia;
            chavesExistentes.Add(ocorrencia == 0 ? chaveBase : $"{chaveBase}#{ocorrencia}");
        }

        for (var i = colecao.Count - 1; i >= 0; i--)
        {
            if (!conjuntoDesejado.Contains(chavesExistentes[i]))
            {
                colecao.RemoveAt(i);
                chavesExistentes.RemoveAt(i);
            }
        }

        var mapaExistentes = new Dictionary<string, TItem>(colecao.Count, StringComparer.Ordinal);
        for (var i = 0; i < colecao.Count; i++)
        {
            mapaExistentes[chavesExistentes[i]] = colecao[i];
        }

        for (var i = 0; i < desejados.Count; i++)
        {
            var chave = chavesDesejadas[i];
            var desejado = desejados[i];
            if (mapaExistentes.TryGetValue(chave, out var existente))
            {
                atualizarItem(existente, desejado);
                var indiceAtual = colecao.IndexOf(existente);
                if (indiceAtual >= 0 && indiceAtual != i)
                {
                    colecao.Move(indiceAtual, i);
                }
            }
            else
            {
                colecao.Insert(i, desejado);
                mapaExistentes[chave] = desejado;
            }
        }
    }

    internal static bool SequenciasIguais<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null || a.Count != b.Count)
        {
            return false;
        }

        var comparador = EqualityComparer<T>.Default;
        for (var i = 0; i < a.Count; i++)
        {
            if (!comparador.Equals(a[i], b[i]))
            {
                return false;
            }
        }

        return true;
    }

    protected static IndicadorPainel? Indicador(PainelServicoIpc painel, string chave) =>
        painel.Indicadores.FirstOrDefault(i => i.Chave == chave);

    protected static IReadOnlyList<double?> Serie(PainelServicoIpc painel, MetricaHistorico metrica) =>
        painel.SeriesUltimaHora.FirstOrDefault(s => s.Metrica == metrica)?.Pontos.Select(p => p.Valor).ToArray()
        ?? Array.Empty<double?>();

    /// <summary>Valor do indicador com a unidade (pt-BR). Nulo vira "—".</summary>
    protected static string FormatarIndicador(IndicadorPainel? indicador)
    {
        if (indicador is null || indicador.Valor is null)
        {
            return Formatacao.Traco;
        }

        var v = indicador.Valor.Value;
        return indicador.Unidade switch
        {
            "%" => Formatacao.Numero(v, "0", "%"),
            "°C" => Formatacao.Numero(v, "0", " °C"),
            "R$" => "R$ " + v.ToString("0.00", Formatacao.Cultura),
            "min" => Formatacao.Minutos(v),
            "kWh" => Formatacao.Numero(v, "0.00", " kWh"),
            "" => Formatacao.Numero(v, "0"),
            "bool" => v >= 1 ? "Sim" : "Não",
            "tela" => v >= 1 ? "Apagada" : "Acesa",
            _ => Formatacao.Numero(v, "0.0", " " + indicador.Unidade)
        };
    }

    protected static CartaoPagina Cartao(
        IndicadorPainel? indicador,
        string titulo,
        string detalhe,
        string tom,
        IReadOnlyList<double?>? serie = null,
        string icone = "",
        string? chave = null) =>
        new(titulo, FormatarIndicador(indicador), detalhe, Formatacao.Dica(indicador), tom, serie ?? Array.Empty<double?>(), icone, chave);

    protected static FaixaPagina FaixaContagem(ContagemEnergiaPainel contagem, ComandoPagina cancelar) =>
        new($"{contagem.AcaoPtBr} em andamento · executa às {Formatacao.Hora(contagem.ExecutaEmUtc)}", Tons.Ambar, cancelar, chave: "contagem");

    /// <summary>Valor de uma série com unidade (pt-BR). Sem leitura, o texto diz isso em vez de zero.</summary>
    protected static string FormatarValorSerie(double? valor, string unidade) => unidade switch
    {
        "%" => Formatacao.Numero(valor, "0", "%"),
        "" => Formatacao.Numero(valor, "0.0"),
        _ => Formatacao.Numero(valor, "0.0", " " + unidade)
    };

    protected static GraficoPagina GraficoDe(SeriePainel serie, string tom = Tons.Destaque, string? titulo = null)
    {
        var ultimo = serie.Pontos.LastOrDefault(p => p.Valor is not null)?.Valor;
        return new GraficoPagina(
            titulo ?? serie.NomePtBr,
            serie.Unidade,
            ultimo is null ? "sem leitura recente" : "agora " + FormatarValorSerie(ultimo, serie.Unidade),
            serie.Pontos.Select(p => p.Valor).ToArray(),
            tom,
            serie.Pontos.Select(p => p.InstanteUtc).ToArray(),
            chave: $"serie:{serie.Metrica}");
    }

    protected ComandoPagina ComandoAcao(string texto, AcaoPainel acao, string? argumento = null, bool perigo = false, string? chave = null)
    {
        Func<object?, Task> executar = _ => Contexto.ExecutarAsync(acao, argumento);
        return new ComandoPagina(texto, CriarComandoAcao(executar), perigo, chave ?? $"{acao}:{argumento}", executar);
    }

    /// <summary>Ação que exige o diálogo de confirmação local antes de qualquer chamada ao serviço.</summary>
    protected ComandoPagina ComandoConfirmado(
        string texto,
        AcaoPainel acao,
        string titulo,
        string mensagem,
        string? argumento = null,
        bool perigo = true,
        string? chave = null)
    {
        Func<object?, Task> executar = _ => Contexto.ExecutarComConfirmacaoAsync(acao, argumento, titulo, mensagem);
        return new ComandoPagina(texto, CriarComandoAcao(executar), perigo, chave ?? $"{acao}:{argumento}", executar);
    }

    private bool PodeExecutarAcao() =>
        !Contexto.EstaExecutandoAcao
        && (FuncionaSemContato || Contexto.EstadoIcone != EstadoIconeBandeja.SemContato);

    private RelayCommand CriarComandoAcao(Func<object?, Task> executar) =>
        new(executar, PodeExecutarAcao);

    private void SincronizarComandosAtivos()
    {
        _comandosAcao.Clear();
        var adicionados = new HashSet<RelayCommand>();

        void Registrar(ComandoPagina? comandoPagina)
        {
            if (comandoPagina?.Comando is RelayCommand relay && adicionados.Add(relay))
            {
                _comandosAcao.Add(relay);
            }
        }

        foreach (var acao in Acoes)
        {
            Registrar(acao);
        }

        foreach (var faixa in Faixas)
        {
            Registrar(faixa.Comando);
        }

        foreach (var linha in Linhas)
        {
            Registrar(linha.Primario);
            Registrar(linha.Secundario);
        }
    }

    private void AoExecutandoAcaoAlterado(bool _) => AtualizarEstadoComandosAcao();

    private void AoEstadoIconeAlterado(EstadoIconeBandeja _) => AtualizarEstadoComandosAcao();

    private void AtualizarEstadoComandosAcao() => Contexto.DespacharUi(() =>
    {
        if (_disposed)
        {
            return;
        }

        foreach (var comando in _comandosAcao)
        {
            comando.AtualizarPodeExecutar();
        }
    });

    protected static LinhaPagina LinhaAviso(AvisoRecentePainel aviso) => new(
        aviso.NomePtBr,
        aviso.MensagemPtBr,
        Formatacao.DataHora(aviso.OcorridoEmUtc),
        Formatacao.TomSeveridade(aviso.Severidade),
        null,
        null,
        chave: $"aviso:{aviso.OcorridoEmUtc.UtcTicks}:{aviso.NumeroD4}:{aviso.NomePtBr}");
}
