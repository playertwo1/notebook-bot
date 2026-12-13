using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NotebookBot.Core;
using NotebookBot.Core.Painel;
using NotebookBot.Tray.Painel.ViewModels;
using NotebookBot.Tray.Temas;
using NotebookBot.Tray.Views;

namespace NotebookBot.Tray.Painel;

/// <summary>
/// Modo de auditoria visual: <c>NotebookBot.Tray.exe --capturar-telas &lt;pasta&gt;</c>. Renderiza cada página nos três
/// temas com <see cref="FontePainelDemonstracao"/> (dados fictícios), em janelas fora da tela, e grava
/// <c>&lt;pagina&gt;-&lt;tema&gt;.png</c>. Não conecta IPC, não cria ícone de bandeja e não grava bandeja.json.
/// </summary>
public static class CapturaTelas
{
    public const string Argumento = "--capturar-telas";

    private const double LarguraPagina = 1440;
    private const double AlturaPagina = 900;
    private const double LarguraCompacto = 360;

    public static bool SolicitaCaptura(string[] argumentos) =>
        argumentos.Length > 0 && string.Equals(argumentos[0], Argumento, StringComparison.OrdinalIgnoreCase);

    public static string? ObterPasta(string[] argumentos) => argumentos.Length > 1 ? argumentos[1] : null;

    public static async Task ExecutarAsync(string pasta, IRelogio relogio)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pasta);
        ArgumentNullException.ThrowIfNull(relogio);
        Directory.CreateDirectory(pasta);

        // Caminho que nunca é criado: a captura lê preferências, mas não grava nada.
        var temas = new GerenciadorTemas(Path.Combine(pasta, ".sem-gravacao.json"));
        var vinculo = new PainelBandejaViewModel(relogio);
        var fonte = new FontePainelDemonstracao(relogio);
        var fonteSemContato = new FontePainelDemonstracao(relogio, simularSemContato: true);

        foreach (var tema in Enum.GetValues<TemaAplicativo>())
        {
            var sufixo = tema.ToString().ToLowerInvariant();
            var preferencias = new PreferenciasTema(tema, AcentoDestaque.Verde);

            var janela = new JanelaPrincipalViewModel(CriarContexto(fonte, relogio), new TemporizadorNulo(), temas, vinculo, null, demonstracao: true);
            await janela.AtualizarAsync();
            var view = new JanelaPrincipalView { DataContext = janela };
            GerenciadorTemas.Aplicar(view.Resources.MergedDictionaries, preferencias);
            var host = Hospedar(view, LarguraPagina, AlturaPagina);
            try
            {
                foreach (var pagina in janela.Paginas)
                {
                    janela.SelecionarPagina(pagina.Id);
                    await AguardarLayoutAsync(host);
                    Salvar(host, Path.Combine(pasta, $"{pagina.Id}-{sufixo}.png"));
                }
            }
            finally
            {
                host.Close();
            }

            var janelaSemContato = new JanelaPrincipalViewModel(CriarContexto(fonteSemContato, relogio), new TemporizadorNulo(), temas, vinculo, null, demonstracao: true);
            await janelaSemContato.AtualizarAsync();
            var viewSemContato = new JanelaPrincipalView { DataContext = janelaSemContato };
            GerenciadorTemas.Aplicar(viewSemContato.Resources.MergedDictionaries, preferencias);
            var hostSemContato = Hospedar(viewSemContato, LarguraPagina, AlturaPagina);
            try
            {
                await AguardarLayoutAsync(hostSemContato);
                Salvar(hostSemContato, Path.Combine(pasta, $"sem-contato-{sufixo}.png"));
            }
            finally
            {
                hostSemContato.Close();
            }

            var contextoCompacto = CriarContexto(fonte, relogio);
            var compacto = new PainelCompactoViewModel(contextoCompacto);
            await compacto.AtualizarAsync();
            var viewCompacto = new PainelCompactoView { DataContext = compacto };
            GerenciadorTemas.Aplicar(viewCompacto.Resources.MergedDictionaries, preferencias);
            var hostCompacto = Hospedar(viewCompacto, LarguraCompacto, double.NaN);
            try
            {
                await AguardarLayoutAsync(hostCompacto);
                Salvar(hostCompacto, Path.Combine(pasta, $"painel-compacto-{sufixo}.png"));
            }
            finally
            {
                hostCompacto.Close();
                compacto.Dispose();
            }
        }
    }

    private static ContextoPainel CriarContexto(IClientePainelBandeja fonte, IRelogio relogio) =>
        new(fonte, relogio, new ConfirmadorNegado(), null, acao => acao());

    /// <summary>Janela fora da tela (sem foco, fora da barra de tarefas) só para o WPF montar e medir o conteúdo.</summary>
    private static Window Hospedar(FrameworkElement conteudo, double largura, double altura)
    {
        var janela = new Window
        {
            Content = conteudo,
            Width = largura,
            Left = -32000,
            Top = -32000,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false
        };

        if (double.IsNaN(altura))
        {
            janela.SizeToContent = SizeToContent.Height;
        }
        else
        {
            janela.Height = altura;
        }

        janela.Show();
        return janela;
    }

    private static async Task AguardarLayoutAsync(Window janela)
    {
        for (var i = 0; i < 2; i++)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }

        janela.UpdateLayout();
    }

    private static void Salvar(Window janela, string caminho)
    {
        janela.UpdateLayout();
        if (janela.Content is not Visual visual)
        {
            throw new InvalidOperationException("A janela de captura não tem conteúdo visual.");
        }

        var largura = (int)Math.Ceiling(janela.ActualWidth);
        var altura = (int)Math.Ceiling(janela.ActualHeight);
        var bitmap = new RenderTargetBitmap(largura, altura, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();

        var codificador = new PngBitmapEncoder();
        codificador.Frames.Add(BitmapFrame.Create(bitmap));
        using var arquivo = File.Create(caminho);
        codificador.Save(arquivo);
    }

    private sealed class TemporizadorNulo : ITemporizadorPainel
    {
        public bool EmExecucao => false;

        public void Iniciar(TimeSpan intervalo, Action acao)
        {
            // Captura não atualiza em tempo real.
        }

        public void Parar()
        {
        }
    }

    private sealed class ConfirmadorNegado : IConfirmadorLocal
    {
        public bool Confirmar(string titulo, string mensagem) => false;
    }
}
