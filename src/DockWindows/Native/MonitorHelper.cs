using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using DockWindows.Models;
using FormsScreen = System.Windows.Forms.Screen;

namespace DockWindows.Native;

public readonly record struct AutoHideTaskbarInfo(
    bool IsAutoHideEnabled,
    bool IsOnDockEdge,
    bool IsCurrentlyRevealed,
    int TaskbarThicknessPx,
    int VisibleIntrusionPx);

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
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, _) => InvalidateCache();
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

    internal static AutoHideTaskbarInfo EvaluateAutoHideTaskbarOnEdge(
        Rect monitorBoundsPx,
        DockEdge dockEdge,
        bool isAutoHideEnabled,
        Rect taskbarRectPx,
        int revealThresholdPx = 8)
    {
        if (!isAutoHideEnabled
            || monitorBoundsPx.IsEmpty || taskbarRectPx.IsEmpty
            || monitorBoundsPx.Width <= 0 || monitorBoundsPx.Height <= 0
            || taskbarRectPx.Width <= 0 || taskbarRectPx.Height <= 0)
        {
            return new AutoHideTaskbarInfo(isAutoHideEnabled, false, false, 0, 0);
        }

        bool horizontalOverlap = taskbarRectPx.Left < monitorBoundsPx.Right && taskbarRectPx.Right > monitorBoundsPx.Left;
        bool verticalOverlap = taskbarRectPx.Top < monitorBoundsPx.Bottom && taskbarRectPx.Bottom > monitorBoundsPx.Top;

        bool onEdge = false;
        int thickness = 0;
        int intrusion = 0;

        switch (dockEdge)
        {
            case DockEdge.Bottom:
                if (horizontalOverlap
                    && taskbarRectPx.Width >= monitorBoundsPx.Width * 0.5
                    && taskbarRectPx.Bottom >= monitorBoundsPx.Bottom - 4
                    && taskbarRectPx.Top >= monitorBoundsPx.Bottom - monitorBoundsPx.Height / 3.0)
                {
                    onEdge = true;
                    thickness = (int)Math.Round(Math.Clamp(taskbarRectPx.Height, 0, monitorBoundsPx.Height / 3.0));
                    intrusion = (int)Math.Round(Math.Clamp(monitorBoundsPx.Bottom - taskbarRectPx.Top, 0, thickness));
                }
                break;

            case DockEdge.Top:
                if (horizontalOverlap
                    && taskbarRectPx.Width >= monitorBoundsPx.Width * 0.5
                    && taskbarRectPx.Top <= monitorBoundsPx.Top + 4
                    && taskbarRectPx.Bottom <= monitorBoundsPx.Top + monitorBoundsPx.Height / 3.0)
                {
                    onEdge = true;
                    thickness = (int)Math.Round(Math.Clamp(taskbarRectPx.Height, 0, monitorBoundsPx.Height / 3.0));
                    intrusion = (int)Math.Round(Math.Clamp(taskbarRectPx.Bottom - monitorBoundsPx.Top, 0, thickness));
                }
                break;

            case DockEdge.Left:
                if (verticalOverlap
                    && taskbarRectPx.Height >= monitorBoundsPx.Height * 0.5
                    && taskbarRectPx.Left <= monitorBoundsPx.Left + 4
                    && taskbarRectPx.Right <= monitorBoundsPx.Left + monitorBoundsPx.Width / 3.0)
                {
                    onEdge = true;
                    thickness = (int)Math.Round(Math.Clamp(taskbarRectPx.Width, 0, monitorBoundsPx.Width / 3.0));
                    intrusion = (int)Math.Round(Math.Clamp(taskbarRectPx.Right - monitorBoundsPx.Left, 0, thickness));
                }
                break;

            case DockEdge.Right:
                if (verticalOverlap
                    && taskbarRectPx.Height >= monitorBoundsPx.Height * 0.5
                    && taskbarRectPx.Right >= monitorBoundsPx.Right - 4
                    && taskbarRectPx.Left >= monitorBoundsPx.Right - monitorBoundsPx.Width / 3.0)
                {
                    onEdge = true;
                    thickness = (int)Math.Round(Math.Clamp(taskbarRectPx.Width, 0, monitorBoundsPx.Width / 3.0));
                    intrusion = (int)Math.Round(Math.Clamp(monitorBoundsPx.Right - taskbarRectPx.Left, 0, thickness));
                }
                break;
        }

        if (!onEdge)
        {
            return new AutoHideTaskbarInfo(true, false, false, 0, 0);
        }

        return new AutoHideTaskbarInfo(true, true, intrusion > revealThresholdPx, thickness, intrusion);
    }

    internal static uint ComputeNextTaskbarAutoHideState(uint currentState, bool enableAutoHide)
        => enableAutoHide
            ? (currentState | NativeMethods.ABS_AUTOHIDE)
            : (currentState & ~NativeMethods.ABS_AUTOHIDE);

    public static bool IsTaskbarAutoHideEnabled()
    {
        var abd = new NativeMethods.APPBARDATA
        {
            cbSize = Marshal.SizeOf<NativeMethods.APPBARDATA>()
        };
        nuint state = NativeMethods.SHAppBarMessage(NativeMethods.ABM_GETSTATE, ref abd);
        return ((uint)state & NativeMethods.ABS_AUTOHIDE) != 0;
    }

    public static bool SetTaskbarAutoHide(bool enable)
    {
        var abd = new NativeMethods.APPBARDATA
        {
            cbSize = Marshal.SizeOf<NativeMethods.APPBARDATA>(),
            hWnd = NativeMethods.FindWindow("Shell_TrayWnd", null)
        };
        nuint current = NativeMethods.SHAppBarMessage(NativeMethods.ABM_GETSTATE, ref abd);
        uint next = ComputeNextTaskbarAutoHideState((uint)current, enable);
        abd.lParam = (nint)next;
        NativeMethods.SHAppBarMessage(NativeMethods.ABM_SETSTATE, ref abd);
        InvalidateCache();
        return IsTaskbarAutoHideEnabled();
    }

    public static AutoHideTaskbarInfo GetAutoHideTaskbarInfo(MonitorInfo monitor, DockEdge dockEdge)
    {
        if (!IsTaskbarAutoHideEnabled())
        {
            return new AutoHideTaskbarInfo(false, false, false, 0, 0);
        }

        if (monitor.IsPrimary)
        {
            nint tray = NativeMethods.FindWindow("Shell_TrayWnd", null);
            if (tray != 0 && NativeMethods.IsWindowVisible(tray) && NativeMethods.GetWindowRect(tray, out var r))
            {
                return EvaluateAutoHideTaskbarOnEdge(
                    monitor.BoundsPx,
                    dockEdge,
                    isAutoHideEnabled: true,
                    new Rect(r.Left, r.Top, r.Width, r.Height));
            }
        }
        else
        {
            nint tray = 0;
            while ((tray = NativeMethods.FindWindowEx(0, tray, "Shell_SecondaryTrayWnd", null)) != 0)
            {
                if (NativeMethods.IsWindowVisible(tray) && NativeMethods.GetWindowRect(tray, out var r))
                {
                    var info = EvaluateAutoHideTaskbarOnEdge(
                        monitor.BoundsPx,
                        dockEdge,
                        isAutoHideEnabled: true,
                        new Rect(r.Left, r.Top, r.Width, r.Height));
                    if (info.IsOnDockEdge)
                    {
                        return info;
                    }
                }
            }
        }

        return new AutoHideTaskbarInfo(true, false, false, 0, 0);
    }

    public static Rect ApplyTaskbarAvoidance(Rect monitorBoundsPx, Rect workingAreaPx, DockEdge edge, int taskbarInsetPx)
    {
        if (taskbarInsetPx <= 0)
        {
            return workingAreaPx;
        }

        double left = workingAreaPx.Left;
        double top = workingAreaPx.Top;
        double right = workingAreaPx.Right;
        double bottom = workingAreaPx.Bottom;

        switch (edge)
        {
            case DockEdge.Bottom:
                bottom = Math.Min(bottom, monitorBoundsPx.Bottom - taskbarInsetPx);
                break;
            case DockEdge.Top:
                top = Math.Max(top, monitorBoundsPx.Top + taskbarInsetPx);
                break;
            case DockEdge.Left:
                left = Math.Max(left, monitorBoundsPx.Left + taskbarInsetPx);
                break;
            case DockEdge.Right:
                right = Math.Min(right, monitorBoundsPx.Right - taskbarInsetPx);
                break;
        }

        if (right <= left || bottom <= top)
        {
            return workingAreaPx;
        }

        return new Rect(left, top, right - left, bottom - top);
    }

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
