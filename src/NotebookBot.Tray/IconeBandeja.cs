using NotebookBot.Core;
using NotebookBot.Core.Ipc;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace NotebookBot.Tray;

/// <summary>
/// Gerencia o ícone na área de notificação do Windows em pt-BR com indicação de estado IPC (D13, D23, N1.4).
/// </summary>
public sealed class IconeBandeja : IDisposable
{
    private const int LimiteTextoNotifyIcon = 63;
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ContextMenuStrip _menuContexto;
    private readonly Forms.ToolStripMenuItem _itemEstadoConexao;
    private bool _disposed;

    public IconeBandeja(Action aoAbrirPainel, Action aoSair)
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

        _notifyIcon = new Forms.NotifyIcon
        {
            Text = IdentidadeProduto.TituloBandeja,
            Icon = Drawing.SystemIcons.Application,
            ContextMenuStrip = _menuContexto,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => aoAbrirPainel();
    }

    public void AtualizarEstadoConexao(string estadoTexto)
    {
        if (_disposed)
        {
            return;
        }

        var textoSeguro = SanitizadorLogSeguro.SanitizarTexto(estadoTexto, 96);
        _itemEstadoConexao.Text = $"Estado: {textoSeguro}";

        var tooltip = $"{IdentidadeProduto.TituloBandeja} — {textoSeguro}";
        _notifyIcon.Text = tooltip.Length <= LimiteTextoNotifyIcon
            ? tooltip
            : tooltip[..LimiteTextoNotifyIcon];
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
}
