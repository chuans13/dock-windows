using System.Windows;
using System.Windows.Media;
using DockWindows.Models;
using FormsScreen = System.Windows.Forms.Screen;

namespace DockWindows.Native;

public sealed record MonitorInfo(
    string DeviceName,
    string FriendlyName,
    bool IsPrimary,
    Rect BoundsPx,
    Rect WorkingAreaPx);

public static class MonitorHelper
{
    private static readonly object CacheLock = new();
    private static List<MonitorInfo>? _cachedMonitors;

    static MonitorHelper()
    {
        try
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => InvalidateCache();
        }
        catch
        {
            // Ignore in headless/non-event contexts.
        }
    }

    public static void InvalidateCache()
    {
        lock (CacheLock)
        {
            _cachedMonitors = null;
        }
    }

    public static List<MonitorInfo> GetMonitors()
    {
        lock (CacheLock)
        {
            if (_cachedMonitors is not null && _cachedMonitors.Count > 0)
            {
                return _cachedMonitors;
            }
        }

        var screens = FormsScreen.AllScreens;
        var list = new List<MonitorInfo>(screens.Length);
        for (int i = 0; i < screens.Length; i++)
        {
            var s = screens[i];
            var b = s.Bounds;
            var w = s.WorkingArea;
            string label = s.Primary
                ? $"显示器 {i + 1}（主屏 · {b.Width}×{b.Height}）"
                : $"显示器 {i + 1}（{b.Width}×{b.Height}）";

            list.Add(new MonitorInfo(
                s.DeviceName,
                label,
                s.Primary,
                new Rect(b.Left, b.Top, b.Width, b.Height),
                new Rect(w.Left, w.Top, w.Width, w.Height)));
        }

        lock (CacheLock)
        {
            _cachedMonitors = list;
        }
        return list;
    }

    public static MonitorInfo GetTargetMonitor(string? deviceName)
    {
        var monitors = GetMonitors();
        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            var match = monitors.FirstOrDefault(m =>
                string.Equals(m.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }
        return monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors[0];
    }

    public static (double ScaleX, double ScaleY) GetDpiScale(Visual visual)
    {
        var dpi = VisualTreeHelper.GetDpi(visual);
        return (dpi.DpiScaleX <= 0 ? 1.0 : dpi.DpiScaleX, dpi.DpiScaleY <= 0 ? 1.0 : dpi.DpiScaleY);
    }

    public static Rect ToDipRect(Rect pxRect, double scaleX, double scaleY)
        => new(pxRect.Left / scaleX, pxRect.Top / scaleY, pxRect.Width / scaleX, pxRect.Height / scaleY);

    /// <summary>
    /// Computes the docked window top-left position in DIP coordinates inside the target working area.
    /// </summary>
    public static Point ComputeDockPlacement(
        Rect workingAreaDip,
        Size dockSizeDip,
        DockEdge edge,
        double marginDip)
    {
        double left;
        double top;

        switch (edge)
        {
            case DockEdge.Top:
                left = workingAreaDip.Left + (workingAreaDip.Width - dockSizeDip.Width) / 2.0;
                top = workingAreaDip.Top + marginDip;
                break;

            case DockEdge.Left:
                left = workingAreaDip.Left + marginDip;
                top = workingAreaDip.Top + (workingAreaDip.Height - dockSizeDip.Height) / 2.0;
                break;

            case DockEdge.Right:
                left = workingAreaDip.Right - dockSizeDip.Width - marginDip;
                top = workingAreaDip.Top + (workingAreaDip.Height - dockSizeDip.Height) / 2.0;
                break;

            case DockEdge.Bottom:
            default:
                left = workingAreaDip.Left + (workingAreaDip.Width - dockSizeDip.Width) / 2.0;
                top = workingAreaDip.Bottom - dockSizeDip.Height - marginDip;
                break;
        }

        // Clamp within working area bounds in case dock is larger than available space
        left = Math.Clamp(left, workingAreaDip.Left, Math.Max(workingAreaDip.Left, workingAreaDip.Right - dockSizeDip.Width));
        top = Math.Clamp(top, workingAreaDip.Top, Math.Max(workingAreaDip.Top, workingAreaDip.Bottom - dockSizeDip.Height));

        return new Point(Math.Round(left), Math.Round(top));
    }

    public static Rect ComputeCenteredRect(Rect workingAreaDip, Size panelSizeDip)
    {
        double width = Math.Min(panelSizeDip.Width, Math.Max(320, workingAreaDip.Width - 40));
        double height = Math.Min(panelSizeDip.Height, Math.Max(260, workingAreaDip.Height - 40));
        double left = workingAreaDip.Left + (workingAreaDip.Width - width) / 2.0;
        double top = workingAreaDip.Top + (workingAreaDip.Height - height) / 2.0;
        return new Rect(Math.Round(left), Math.Round(top), Math.Round(width), Math.Round(height));
    }
}
