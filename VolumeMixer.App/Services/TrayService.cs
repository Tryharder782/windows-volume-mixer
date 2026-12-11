using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace VolumeMixer.Services;

public sealed class TrayService : IDisposable
{
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _trayIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _openMixerItem;
    private readonly ToolStripMenuItem _openSyncItem;
    private readonly ToolStripMenuItem _toggleSyncItem;
    private readonly ToolStripMenuItem _settingsItem;
    private readonly ToolStripMenuItem _exitItem;

    public event Action? ToggleRequested;
    public event Action? SyncRequested;
    public event Action? ToggleSyncRequested;
    public event Action? SettingsRequested;
    public event Action? ExitRequested;

    public TrayService()
    {
        _trayIcon = CreateSpeakerIcon();

        _menu = new ContextMenuStrip();
        _openMixerItem = new ToolStripMenuItem(Loc.Get("TrayOpenMixer"), null, (_, _) => ToggleRequested?.Invoke());
        _openSyncItem = new ToolStripMenuItem(Loc.Get("TrayOpenSync"), null, (_, _) => SyncRequested?.Invoke());
        _toggleSyncItem = new ToolStripMenuItem(Loc.Get("TrayToggleSync"), null, (_, _) => ToggleSyncRequested?.Invoke());
        _settingsItem = new ToolStripMenuItem(Loc.Get("TraySettings"), null, (_, _) => SettingsRequested?.Invoke());
        _exitItem = new ToolStripMenuItem(Loc.Get("TrayExit"), null, (_, _) => ExitRequested?.Invoke());

        _menu.Items.Add(_openMixerItem);
        _menu.Items.Add(_openSyncItem);
        _menu.Items.Add(_toggleSyncItem);
        _menu.Items.Add(_settingsItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_exitItem);

        Loc.Instance.LanguageChanged += UpdateLanguage;

        _notifyIcon = new NotifyIcon
        {
            Icon = _trayIcon,
            Text = "Volume Mixer",
            Visible = true,
            ContextMenuStrip = _menu
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                ToggleRequested?.Invoke();
            }
        };
    }

    public void UpdateLanguage()
    {
        _openMixerItem.Text = Loc.Get("TrayOpenMixer");
        _openSyncItem.Text = Loc.Get("TrayOpenSync");
        _toggleSyncItem.Text = Loc.Get("TrayToggleSync");
        _settingsItem.Text = Loc.Get("TraySettings");
        _exitItem.Text = Loc.Get("TrayExit");
    }

    private static Icon CreateSpeakerIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var brush = new SolidBrush(Color.White);
        using var pen = new Pen(Color.White, 2.4f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };

        // Speaker cone
        var cone = new[]
        {
            new PointF(5, 12),
            new PointF(10, 12),
            new PointF(16, 7),
            new PointF(16, 25),
            new PointF(10, 20),
            new PointF(5, 20)
        };
        g.FillPolygon(brush, cone);

        // Sound waves
        g.DrawArc(pen, 15, 10, 8, 12, -50, 100);
        g.DrawArc(pen, 17, 6, 12, 20, -50, 100);

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    public void ShowBalloon(string title, string text, ToolTipIcon icon = ToolTipIcon.Info, int timeoutMs = 2500)
    {
        try
        {
            _notifyIcon.ShowBalloonTip(timeoutMs, title, text, icon);
        }
        catch
        {
            // Ignore tray notification failures.
        }
    }

    public void Dispose()
    {
        Loc.Instance.LanguageChanged -= UpdateLanguage;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _trayIcon.Dispose();
    }
}
