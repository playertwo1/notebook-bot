using NotebookBot.Core;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;
using NotebookBot.Tray.Painel;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace NotebookBot.Tray;

/// <summary>
/// Ícone na área de notificação do Windows em pt-BR. Quatro estados desenhados em código (conectado, modo
/// IA/autônomo, alerta, sem contato). Clique simples abre o painel compacto; duplo clique abre a janela completa.
/// </summary>
public sealed class IconeBandeja : IDisposable
{
    private const int LimiteTextoNotifyIcon = 63;
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ContextMenuStrip _menuContexto;
    private readonly Forms.ToolStripMenuItem _itemEstadoConexao;
    private readonly Dictionary<EstadoIconeBandeja, Drawing.Icon> _icones;
    private bool _disposed;

    public IconeBandeja(Action aoAbrirPainel, Action aoSair, Action? aoAlternarPainelCompacto = null)
    {
        ArgumentNullException.ThrowIfNull(aoAbrirPainel);
        ArgumentNullException.ThrowIfNull(aoSair);

        _itemEstadoConexao = new Forms.ToolStripMenuItem("Estado: Desconectado")
        {
            Enabled = false
        };

        _menuContexto = new Forms.ContextMenuStrip();
        _menuContexto.Items.Add(_itemEstadoConexao);
        _menuContexto.Items.Add(new Forms.ToolStripSeparator());
        _menuContexto.Items.Add("Abrir painel", null, (_, _) => aoAbrirPainel());
        _menuContexto.Items.Add(new Forms.ToolStripSeparator());
        _menuContexto.Items.Add("Sair", null, (_, _) => aoSair());

        _icones = Enum.GetValues<EstadoIconeBandeja>()
            .ToDictionary(estado => estado, estado => IconeBandejaDesenhador.Criar(estado));

        _notifyIcon = new Forms.NotifyIcon
        {
            Text = IdentidadeProduto.TituloBandeja,
            Icon = _icones[EstadoIconeBandeja.SemContato],
            ContextMenuStrip = _menuContexto,
            Visible = true
        };

        var aoClicar = aoAlternarPainelCompacto ?? aoAbrirPainel;
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                aoClicar();
            }
        };
        _notifyIcon.DoubleClick += (_, _) => aoAbrirPainel();
    }

    /// <summary>Estado visual do ícone (conectado, modo IA, alerta ou sem contato).</summary>
    public void AtualizarEstado(EstadoIconeBandeja estado)
    {
        if (_disposed)
        {
            return;
        }

        _notifyIcon.Icon = _icones[estado];
        var titulo = ApresentacaoIconeBandeja.Titulo(estado);
        _itemEstadoConexao.Text = $"Estado: {titulo}";
        DefinirTooltip(titulo);
    }

    public void AtualizarEstadoConexao(string estadoTexto)
    {
        if (_disposed)
        {
            return;
        }

        var textoSeguro = SanitizadorLogSeguro.SanitizarTexto(estadoTexto, 96);
        _itemEstadoConexao.Text = $"Estado: {textoSeguro}";
        DefinirTooltip(textoSeguro);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menuContexto.Dispose();
    }

    private void DefinirTooltip(string texto)
    {
        var tooltip = $"{IdentidadeProduto.TituloBandeja} — {texto}";
        _notifyIcon.Text = tooltip.Length <= LimiteTextoNotifyIcon
            ? tooltip
            : tooltip[..LimiteTextoNotifyIcon];
    }
}
