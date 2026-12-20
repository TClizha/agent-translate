using System.Drawing;
using System.Drawing.Drawing2D;
using AgyTranslate.Models;
using WinForms = System.Windows.Forms;

namespace AgyTranslate.UI;

public sealed class TrayIconManager : IDisposable
{
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly Icon _appIcon;
    private readonly WinForms.ToolStripMenuItem _engineMenu;
    private readonly Dictionary<string, WinForms.ToolStripMenuItem> _providerItems = new(StringComparer.OrdinalIgnoreCase);

    public event Action? OpenPopupRequested;
    public event Action? ScreenshotRequested;
    public event Action<string>? ProviderSwitchRequested;
    public event Action? RestartBackendRequested;
    public event Action? CheckUpdatesRequested;
    public event Action? SettingsRequested;
    public event Action? ExitRequested;

    public TrayIconManager(IReadOnlyList<ProviderDefinition> providers, string initialProviderId)
    {
        _appIcon = CreateAppIcon();

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("打开翻译浮窗", null, (_, _) => OpenPopupRequested?.Invoke());
        menu.Items.Add("截图翻译", null, (_, _) => ScreenshotRequested?.Invoke());
        menu.Items.Add(new WinForms.ToolStripSeparator());

        _engineMenu = new WinForms.ToolStripMenuItem("后端引擎");
        menu.Items.Add(_engineMenu);

        menu.Items.Add("重启后端", null, (_, _) => RestartBackendRequested?.Invoke());
        menu.Items.Add("检查更新...", null, (_, _) => CheckUpdatesRequested?.Invoke());
        menu.Items.Add("设置...", null, (_, _) => SettingsRequested?.Invoke());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => ExitRequested?.Invoke());

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _appIcon,
            Text = "AgentTranslate · 划词 & 截图翻译",
            Visible = true,
            ContextMenuStrip = menu
        };

        _notifyIcon.DoubleClick += (_, _) => OpenPopupRequested?.Invoke();
        RebuildProviders(providers, initialProviderId);
    }

    public void RebuildProviders(IReadOnlyList<ProviderDefinition> providers, string activeProviderId)
    {
        _engineMenu.DropDownItems.Clear();
        _providerItems.Clear();

        foreach (var def in providers)
        {
            var id = def.Id;
            var item = new WinForms.ToolStripMenuItem(def.DisplayName, null, (_, _) => ProviderSwitchRequested?.Invoke(id));
            _engineMenu.DropDownItems.Add(item);
            _providerItems[id] = item;
        }

        UpdateActiveProvider(activeProviderId);
    }

    public void UpdateActiveProvider(string providerId)
    {
        foreach (var (id, item) in _providerItems)
        {
            item.Checked = string.Equals(id, providerId, StringComparison.OrdinalIgnoreCase);
        }
    }

    public void ShowBalloon(string title, string message, WinForms.ToolTipIcon icon = WinForms.ToolTipIcon.Info)
    {
        _notifyIcon.ShowBalloonTip(3000, title, message, icon);
    }

    private static Icon CreateAppIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var bgBrush = new LinearGradientBrush(
                new Rectangle(0, 0, 32, 32),
                Color.FromArgb(255, 59, 130, 246),
                Color.FromArgb(255, 99, 102, 241),
                45f);
            using var path = RoundedRect(new Rectangle(2, 2, 28, 28), 8);
            g.FillPath(bgBrush, path);

            using var font = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
            using var textBrush = new SolidBrush(Color.White);
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("译", font, textBrush, new RectangleF(1, 2, 30, 29), sf);
        }

        var hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _appIcon.Dispose();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
