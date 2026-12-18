using System.Collections.ObjectModel;
using System.Windows.Input;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Painel;

namespace NotebookBot.Tray.Painel.ViewModels;

/// <summary>Cartão com valor, rótulo de origem (Dica: Medido, Estimado ou Indisponível), minigráfico e ícone.</summary>
public sealed record CartaoPagina(string Titulo, string Valor, string Detalhe, string Dica, string Tom, IReadOnlyList<double?> Serie, string Icone = "");

/// <summary>Gráfico da última hora. <c>Instantes</c> alinha cada valor ao horário (eixo X); nulo é lacuna.</summary>
public sealed record GraficoPagina(
    string Titulo,
    string Unidade,
    string ValorAtual,
    IReadOnlyList<double?> Valores,
    string Tom,
    IReadOnlyList<DateTimeOffset>? Instantes = null);

public sealed record ComandoPagina(string Texto, ICommand Comando, bool Perigo);

public sealed record LinhaPagina(
    string Titulo,
    string Detalhe,
    string Estado,
    string Tom,
    ComandoPagina? Primario,
    ComandoPagina? Secundario,
    string? Secao = null);

public sealed record FaixaPagina(string Texto, string Tom, ComandoPagina? Comando);

/// <summary>
/// Base das páginas da janela completa. Cada página recebe a fotografia do serviço e preenche suas coleções;
/// a view genérica desenha cartões, gráficos, linhas, faixas e ações.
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

    protected void Limpar()
    {
        Acoes.Clear();
        Faixas.Clear();
        Cartoes.Clear();
        Graficos.Clear();
        Linhas.Clear();
        _comandosAcao.Clear();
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
        string icone = "") =>
        new(titulo, FormatarIndicador(indicador), detalhe, Formatacao.Dica(indicador), tom, serie ?? Array.Empty<double?>(), icone);

    protected static FaixaPagina FaixaContagem(ContagemEnergiaPainel contagem, ComandoPagina cancelar) =>
        new($"{contagem.AcaoPtBr} em andamento · executa às {Formatacao.Hora(contagem.ExecutaEmUtc)}", Tons.Ambar, cancelar);

    /// <summary>Valor de uma série com unidade (pt-BR). Sem leitura, o texto diz isso em vez de zero.</summary>
    protected static string FormatarValorSerie(double? valor, string unidade) => unidade switch
    {
        "%" => Formatacao.Numero(valor, "0", "%"),
        "" => Formatacao.Numero(valor, "0.0"),
        _ => Formatacao.Numero(valor, "0.0", " " + unidade)
    };

    protected static GraficoPagina GraficoDe(SeriePainel serie, string tom = Tons.Destaque)
    {
        var ultimo = serie.Pontos.LastOrDefault(p => p.Valor is not null)?.Valor;
        return new GraficoPagina(
            serie.NomePtBr,
            serie.Unidade,
            ultimo is null ? "sem leitura recente" : "agora " + FormatarValorSerie(ultimo, serie.Unidade),
            serie.Pontos.Select(p => p.Valor).ToArray(),
            tom,
            serie.Pontos.Select(p => p.InstanteUtc).ToArray());
    }

    protected ComandoPagina ComandoAcao(string texto, AcaoPainel acao, string? argumento = null, bool perigo = false) =>
        new(texto, CriarComandoAcao(_ => Contexto.ExecutarAsync(acao, argumento)), perigo);

    /// <summary>Ação que exige o diálogo de confirmação local antes de qualquer chamada ao serviço.</summary>
    protected ComandoPagina ComandoConfirmado(
        string texto,
        AcaoPainel acao,
        string titulo,
        string mensagem,
        string? argumento = null,
        bool perigo = true) =>
        new(texto, CriarComandoAcao(_ => Contexto.ExecutarComConfirmacaoAsync(acao, argumento, titulo, mensagem)), perigo);

    private bool PodeExecutarAcao() =>
        !Contexto.EstaExecutandoAcao
        && (FuncionaSemContato || Contexto.EstadoIcone != EstadoIconeBandeja.SemContato);

    private RelayCommand CriarComandoAcao(Func<object?, Task> executar)
    {
        var comando = new RelayCommand(executar, PodeExecutarAcao);
        _comandosAcao.Add(comando);
        return comando;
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
        null);
}
