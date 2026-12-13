using NotebookBot.Core;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace NotebookBot.Tray;

/// <summary>
/// Gerencia o ícone mínimo na área de notificação do Windows em pt-BR (D13, D23).
/// </summary>
public sealed class IconeBandeja : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ContextMenuStrip _menuContexto;
    private bool _disposed;

    public IconeBandeja(Action aoAbrirPainel, Action aoSair)
    {
        ArgumentNullException.ThrowIfNull(aoAbrirPainel);
        ArgumentNullException.ThrowIfNull(aoSair);

        _menuContexto = new Forms.ContextMenuStrip();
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
