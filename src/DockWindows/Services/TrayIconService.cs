using System.Drawing;
using System.Drawing.Drawing2D;
using DockWindows.Native;
using Forms = System.Windows.Forms;

namespace DockWindows.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Icon _icon;
    private readonly Forms.ToolStripMenuItem _desktopIconsItem;
    private readonly Forms.ToolStripMenuItem _taskbarReplacementItem;

    public event Action? BalloonClicked;

    public TrayIconService(
        Action onToggleLaunchpad,
        Action onToggleDock,
        Action onToggleDesktopIcons,
        Action onToggleTaskbarReplacement,
        Action onCheckUpdates,
        Action onOpenSettings,
        Action onExit)
    {
        _icon = CreateTrayIcon();

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开启动台", null, (_, _) => onToggleLaunchpad());
        menu.Items.Add("显示 / 隐藏 Dock", null, (_, _) => onToggleDock());
        _desktopIconsItem = new Forms.ToolStripMenuItem("隐藏桌面图标", null, (_, _) => onToggleDesktopIcons());
        menu.Items.Add(_desktopIconsItem);
        _taskbarReplacementItem = new Forms.ToolStripMenuItem("替代任务栏模式", null, (_, _) => onToggleTaskbarReplacement());
        menu.Items.Add(_taskbarReplacementItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("检查更新", null, (_, _) => onCheckUpdates());
        menu.Items.Add("设置", null, (_, _) => onOpenSettings());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出 DockWindows", null, (_, _) => onExit());

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _icon,
            Text = "DockWindows",
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => onToggleLaunchpad();
        _notifyIcon.BalloonTipClicked += (_, _) => BalloonClicked?.Invoke();
    }

    public void UpdateDesktopIconsMenuState(bool hidden)
    {
        _desktopIconsItem.Checked = hidden;
        _desktopIconsItem.Text = hidden ? "显示桌面图标" : "隐藏桌面图标";
    }

    public void UpdateTaskbarReplacementMenuState(bool enabled)
    {
        _taskbarReplacementItem.Checked = enabled;
    }

    public void ShowBalloon(string title, string text)
    {
        _notifyIcon.ShowBalloonTip(2500, title, text, Forms.ToolTipIcon.Info);
    }

    private static Icon CreateTrayIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/DockWindows.ico", UriKind.Absolute);
            var streamInfo = System.Windows.Application.GetResourceStream(uri);
            if (streamInfo?.Stream is not null)
            {
                using var stream = streamInfo.Stream;
                var targetSize = Forms.SystemInformation.SmallIconSize;
                return new Icon(stream, targetSize);
            }
        }
        catch
        {
            // Fall through to procedural fallback logo.
        }

        return CreateFallbackTrayIcon();
    }

    private static Icon CreateFallbackTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var bgBrush = new LinearGradientBrush(
                new Rectangle(0, 0, 32, 32),
                Color.FromArgb(255, 6, 182, 212),
                Color.FromArgb(255, 124, 58, 237),
                45f);
            bgBrush.InterpolationColors = new ColorBlend
            {
                Colors =
                [
                    Color.FromArgb(255, 6, 182, 212),
                    Color.FromArgb(255, 59, 130, 246),
                    Color.FromArgb(255, 124, 58, 237)
                ],
                Positions = [0f, 0.5f, 1f]
            };
            using var path = CreateRoundedRect(new Rectangle(2, 2, 28, 28), 7);
            g.FillPath(bgBrush, path);

            using var dockBrush = new SolidBrush(Color.FromArgb(232, 255, 255, 255));
            using var dockPath = CreateRoundedRect(new Rectangle(5, 17, 22, 9), 4);
            g.FillPath(dockBrush, dockPath);

            using var d1 = new SolidBrush(Color.FromArgb(255, 14, 165, 233));
            using var d2 = new SolidBrush(Color.FromArgb(255, 79, 70, 229));
            using var d3 = new SolidBrush(Color.FromArgb(255, 168, 85, 247));
            g.FillEllipse(d1, 8, 19, 4, 4);
            g.FillEllipse(d2, 14, 19, 4, 4);
            g.FillEllipse(d3, 20, 19, 4, 4);
        }

        nint hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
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
        _icon.Dispose();
    }
}
