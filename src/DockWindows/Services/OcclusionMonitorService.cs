using System.Windows;
using System.Windows.Threading;
using DockWindows.Models;
using DockWindows.Native;

namespace DockWindows.Services;

public enum DockVisibilityMode
{
    Auto,
    ManualHidden,
    ManualRevealed
}

public sealed class OcclusionMonitorService : IDisposable
{
    private readonly DispatcherTimer _timer;
    private readonly Func<AppSettings> _settingsProvider;
    private readonly Func<Rect> _dockBoundsPxProvider;
    private readonly Func<HashSet<nint>> _ownHwndsProvider;
    private readonly Action<bool> _visibilityChanged;

    private DateTime? _edgeHoverStartUtc;
    private DateTime? _leaveDockStartUtc;
    private bool _isCurrentlyVisible = true;
    private DockVisibilityMode _mode = DockVisibilityMode.Auto;
    private bool _manualRevealHoveredDock;
    private bool _keepRevealed; // e.g., when Launchpad / folder popup / context menu / drag is active

    public OcclusionMonitorService(
        Func<AppSettings> settingsProvider,
        Func<Rect> dockBoundsPxProvider,
        Func<HashSet<nint>> ownHwndsProvider,
        Action<bool> visibilityChanged)
    {
        _settingsProvider = settingsProvider;
        _dockBoundsPxProvider = dockBoundsPxProvider;
        _ownHwndsProvider = ownHwndsProvider;
        _visibilityChanged = visibilityChanged;

        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _timer.Tick += (_, _) => Tick();
    }

    public bool IsDockVisible => _isCurrentlyVisible;

    public DockVisibilityMode Mode => _mode;

    internal static (bool Visible, DockVisibilityMode NextMode) ComputeToggleTransition(
        bool isCurrentlyVisible,
        DockVisibilityMode currentMode,
        bool isOccludedOrFullscreen)
    {
        if (isCurrentlyVisible)
        {
            return isOccludedOrFullscreen
                ? (false, DockVisibilityMode.Auto)
                : (false, DockVisibilityMode.ManualHidden);
        }

        if (currentMode == DockVisibilityMode.ManualHidden && !isOccludedOrFullscreen)
        {
            return (true, DockVisibilityMode.Auto);
        }

        return isOccludedOrFullscreen
            ? (true, DockVisibilityMode.ManualRevealed)
            : (true, DockVisibilityMode.Auto);
    }

    public void SetKeepRevealed(bool keep)
    {
        _keepRevealed = keep;
        if (keep)
        {
            _edgeHoverStartUtc = null;
            _leaveDockStartUtc = null;
            SetVisible(true);
        }
    }

    public void ToggleManualReveal()
    {
        var settings = _settingsProvider();
        var monitor = MonitorHelper.GetTargetMonitor(settings.MonitorDeviceName);
        var dockRect = _dockBoundsPxProvider();
        var ownHwnds = _ownHwndsProvider();
        bool shouldHideNormally = (settings.HideInFullscreen && IsFullscreenActive(monitor.BoundsPx, ownHwnds))
                                  || (settings.SmartAutoHide && IsDockOccluded(dockRect, ownHwnds));

        var (visible, nextMode) = ComputeToggleTransition(_isCurrentlyVisible, _mode, shouldHideNormally);
        _mode = nextMode;
        _edgeHoverStartUtc = null;

        if (nextMode == DockVisibilityMode.ManualRevealed)
        {
            _manualRevealHoveredDock = false;
            _leaveDockStartUtc = DateTime.UtcNow;
        }
        else
        {
            _manualRevealHoveredDock = false;
            _leaveDockStartUtc = null;
        }

        SetVisible(visible);
    }

    public void ForceShowTemporarily()
    {
        _mode = DockVisibilityMode.ManualRevealed;
        _manualRevealHoveredDock = false;
        _edgeHoverStartUtc = null;
        _leaveDockStartUtc = DateTime.UtcNow;
        SetVisible(true);
    }

    public void Start() => _timer.Start();

    public void Stop() => _timer.Stop();

    public static bool RectsOverlap(Rect a, Rect b)
    {
        if (a.IsEmpty || b.IsEmpty || a.Width <= 0 || a.Height <= 0 || b.Width <= 0 || b.Height <= 0)
        {
            return false;
        }
        return a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;
    }

    public static bool ShouldAllowEdgeReveal(bool isFullscreen, bool isOccluded)
        => !isFullscreen && isOccluded;

    public static bool IsCursorAtEdge(Point cursorPx, Rect monitorBoundsPx, DockEdge edge, int tolerancePx = 3)
    {
        int t = Math.Max(1, tolerancePx);
        bool withinX = cursorPx.X >= monitorBoundsPx.Left && cursorPx.X <= monitorBoundsPx.Right;
        bool withinY = cursorPx.Y >= monitorBoundsPx.Top && cursorPx.Y <= monitorBoundsPx.Bottom;

        return edge switch
        {
            DockEdge.Top => withinX && cursorPx.Y <= monitorBoundsPx.Top + t && cursorPx.Y >= monitorBoundsPx.Top - 1,
            DockEdge.Left => withinY && cursorPx.X <= monitorBoundsPx.Left + t && cursorPx.X >= monitorBoundsPx.Left - 1,
            DockEdge.Right => withinY && cursorPx.X >= monitorBoundsPx.Right - t && cursorPx.X <= monitorBoundsPx.Right + 1,
            DockEdge.Bottom or _ => withinX && cursorPx.Y >= monitorBoundsPx.Bottom - t && cursorPx.Y <= monitorBoundsPx.Bottom + 1
        };
    }

    private void Tick()
    {
        var settings = _settingsProvider();
        if (_keepRevealed)
        {
            _leaveDockStartUtc = null;
            SetVisible(true);
            return;
        }

        if (_mode == DockVisibilityMode.ManualHidden)
        {
            SetVisible(false);
            return;
        }

        if (!settings.SmartAutoHide && !settings.HideInFullscreen)
        {
            _mode = DockVisibilityMode.Auto;
            _edgeHoverStartUtc = null;
            _leaveDockStartUtc = null;
            SetVisible(true);
            return;
        }

        var monitor = MonitorHelper.GetTargetMonitor(settings.MonitorDeviceName);
        var dockRect = _dockBoundsPxProvider();
        var ownHwnds = _ownHwndsProvider();

        bool hasCursor = NativeMethods.GetCursorPos(out var pt);
        var cursorPx = new Point(pt.X, pt.Y);
        bool cursorOverDock = hasCursor && !dockRect.IsEmpty && ExpandedRect(dockRect, 12).Contains(cursorPx);

        bool isFullscreen = settings.HideInFullscreen && IsFullscreenActive(monitor.BoundsPx, ownHwnds);
        bool isOccluded = settings.SmartAutoHide && IsDockOccluded(dockRect, ownHwnds);
        bool shouldHideNormally = isFullscreen || isOccluded;

        if (_mode == DockVisibilityMode.ManualRevealed)
        {
            if (!shouldHideNormally)
            {
                _mode = DockVisibilityMode.Auto;
                _manualRevealHoveredDock = false;
                _leaveDockStartUtc = null;
                SetVisible(true);
                return;
            }

            if (cursorOverDock)
            {
                _manualRevealHoveredDock = true;
                _leaveDockStartUtc = null;
                return;
            }

            _leaveDockStartUtc ??= DateTime.UtcNow;
            int timeoutMs = _manualRevealHoveredDock ? 450 : 3000;
            if ((DateTime.UtcNow - _leaveDockStartUtc.Value).TotalMilliseconds >= timeoutMs)
            {
                _mode = DockVisibilityMode.Auto;
                _manualRevealHoveredDock = false;
                _edgeHoverStartUtc = null;
                _leaveDockStartUtc = null;
                SetVisible(false);
            }
            return;
        }

        if (!shouldHideNormally)
        {
            _edgeHoverStartUtc = null;
            _leaveDockStartUtc = null;
            SetVisible(true);
            return;
        }

        // Hidden due to occlusion or fullscreen:
        // Never auto-reveal via mouse edge dwell during fullscreen games/videos (hotkey Alt+D still works).
        if (!_isCurrentlyVisible)
        {
            if (!ShouldAllowEdgeReveal(isFullscreen, isOccluded))
            {
                _edgeHoverStartUtc = null;
                return;
            }

            bool atEdge = hasCursor && IsCursorAtEdge(cursorPx, monitor.BoundsPx, settings.DockEdge, 3);
            if (atEdge)
            {
                _edgeHoverStartUtc ??= DateTime.UtcNow;
                double elapsedMs = (DateTime.UtcNow - _edgeHoverStartUtc.Value).TotalMilliseconds;
                if (elapsedMs >= settings.EdgeHoverDelayMs)
                {
                    _leaveDockStartUtc = null;
                    SetVisible(true);
                }
            }
            else
            {
                _edgeHoverStartUtc = null;
            }
        }
        else
        {
            // Temporarily revealed over occluded/fullscreen window: hide after leaving dock for 450ms
            if (cursorOverDock)
            {
                _leaveDockStartUtc = null;
            }
            else
            {
                _leaveDockStartUtc ??= DateTime.UtcNow;
                if ((DateTime.UtcNow - _leaveDockStartUtc.Value).TotalMilliseconds >= 450)
                {
                    _edgeHoverStartUtc = null;
                    SetVisible(false);
                }
            }
        }
    }

    private static bool IsFullscreenActive(Rect monitorBoundsPx, HashSet<nint> ownHwnds)
    {
        if (NativeMethods.SHQueryUserNotificationState(out var state) == 0)
        {
            if (state is NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN
                or NativeMethods.QUERY_USER_NOTIFICATION_STATE.QUNS_PRESENTATION_MODE)
            {
                return true;
            }
        }

        nint fg = NativeMethods.GetForegroundWindow();
        if (fg == 0 || ownHwnds.Contains(fg))
        {
            return false;
        }

        string cls = NativeMethods.GetWindowClassName(fg);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
        {
            return false;
        }

        if (!NativeMethods.GetWindowRect(fg, out var r))
        {
            return false;
        }

        var winRect = new Rect(r.Left, r.Top, r.Width, r.Height);
        return winRect.Left <= monitorBoundsPx.Left + 2
               && winRect.Top <= monitorBoundsPx.Top + 2
               && winRect.Right >= monitorBoundsPx.Right - 2
               && winRect.Bottom >= monitorBoundsPx.Bottom - 2;
    }

    private static bool IsDockOccluded(Rect dockBoundsPx, HashSet<nint> ownHwnds)
    {
        if (dockBoundsPx.IsEmpty || dockBoundsPx.Width <= 0 || dockBoundsPx.Height <= 0)
        {
            return false;
        }

        bool occluded = false;
        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (ownHwnds.Contains(hWnd))
            {
                return true;
            }
            if (!NativeMethods.IsWindowVisible(hWnd) || NativeMethods.IsIconic(hWnd) || NativeMethods.IsWindowCloaked(hWnd))
            {
                return true;
            }
            if (NativeMethods.GetParent(hWnd) != 0)
            {
                return true;
            }

            string cls = NativeMethods.GetWindowClassName(hWnd);
            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
                or "Windows.UI.Core.CoreWindow" or "ApplicationFrameInputSinkWindow")
            {
                return true;
            }

            if (!NativeMethods.GetWindowRect(hWnd, out var r))
            {
                return true;
            }

            var winRect = new Rect(r.Left, r.Top, r.Width, r.Height);
            if (winRect.Width < 120 || winRect.Height < 80)
            {
                return true;
            }

            // Ignore tool windows without titles (e.g. tiny overlays)
            if (NativeMethods.GetWindowTextLength(hWnd) == 0 && cls is not "CabinetWClass")
            {
                return true;
            }

            if (RectsOverlap(winRect, dockBoundsPx))
            {
                occluded = true;
                return false;
            }
            return true;
        }, 0);

        return occluded;
    }

    private void SetVisible(bool visible)
    {
        if (_isCurrentlyVisible == visible)
        {
            return;
        }
        _isCurrentlyVisible = visible;
        _visibilityChanged(visible);
    }

    private static Rect ExpandedRect(Rect rect, double pad)
        => new(rect.Left - pad, rect.Top - pad, rect.Width + pad * 2, rect.Height + pad * 2);

    public void Dispose()
    {
        Stop();
    }
}
