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
    private readonly Func<Rect> _restingDockBoundsPxProvider;
    private readonly Func<HashSet<nint>> _ownHwndsProvider;
    private readonly Action<bool> _visibilityChanged;
    private readonly Action<int>? _taskbarInsetChanged;
    private readonly Func<bool>? _isTargetTaskbarHiddenProvider;

    private DateTime? _edgeHoverStartUtc;
    private DateTime? _leaveDockStartUtc;
    private bool _isCurrentlyVisible = true;
    private DockVisibilityMode _mode = DockVisibilityMode.Auto;
    private bool _manualRevealHoveredDock;
    private bool _edgeRevealHoveredDock;
    private int _currentTaskbarInsetPx;
    private bool _keepRevealed; // e.g., when Launchpad / folder popup / context menu / drag is active

    public OcclusionMonitorService(
        Func<AppSettings> settingsProvider,
        Func<Rect> dockBoundsPxProvider,
        Func<HashSet<nint>> ownHwndsProvider,
        Action<bool> visibilityChanged,
        Func<Rect>? restingDockBoundsPxProvider = null,
        Action<int>? taskbarInsetChanged = null,
        Func<bool>? isTargetTaskbarHiddenProvider = null)
    {
        _settingsProvider = settingsProvider;
        _dockBoundsPxProvider = dockBoundsPxProvider;
        _restingDockBoundsPxProvider = restingDockBoundsPxProvider ?? dockBoundsPxProvider;
        _ownHwndsProvider = ownHwndsProvider;
        _visibilityChanged = visibilityChanged;
        _taskbarInsetChanged = taskbarInsetChanged;
        _isTargetTaskbarHiddenProvider = isTargetTaskbarHiddenProvider;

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

    internal static bool ComputeShouldHideNormally(
        bool alwaysAutoHide,
        bool hideInFullscreen,
        bool isFullscreen,
        bool smartAutoHide,
        bool isOccluded)
        => (hideInFullscreen && isFullscreen) || alwaysAutoHide || (smartAutoHide && isOccluded);

    public void ToggleManualReveal()
    {
        var settings = _settingsProvider();
        var monitor = MonitorHelper.GetTargetMonitor(settings.MonitorDeviceName);
        var restingDockRect = _restingDockBoundsPxProvider();
        var ownHwnds = _ownHwndsProvider();
        bool isFullscreen = settings.HideInFullscreen && IsFullscreenActive(monitor.BoundsPx, ownHwnds);
        bool isOccluded = settings.SmartAutoHide && IsDockOccluded(restingDockRect, ownHwnds);
        bool shouldHideNormally = ComputeShouldHideNormally(
            settings.AlwaysAutoHide, settings.HideInFullscreen, isFullscreen, settings.SmartAutoHide, isOccluded);

        var (visible, nextMode) = ComputeToggleTransition(_isCurrentlyVisible, _mode, shouldHideNormally);
        _mode = nextMode;
        _edgeHoverStartUtc = null;
        _edgeRevealHoveredDock = false;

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
        _edgeRevealHoveredDock = false;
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

    internal static bool IsWindowRectFullscreen(
        Rect visibleWindowRectPx,
        Rect monitorBoundsPx,
        bool isZoomed,
        nint windowStyle)
    {
        bool hasStandardFrame = (windowStyle & NativeMethods.WS_CAPTION) == NativeMethods.WS_CAPTION
                                || (windowStyle & NativeMethods.WS_THICKFRAME) != 0;
        if (isZoomed && hasStandardFrame)
        {
            return false;
        }

        return visibleWindowRectPx.Left <= monitorBoundsPx.Left + 2
               && visibleWindowRectPx.Top <= monitorBoundsPx.Top + 2
               && visibleWindowRectPx.Right >= monitorBoundsPx.Right - 2
               && visibleWindowRectPx.Bottom >= monitorBoundsPx.Bottom - 2;
    }

    internal static bool IsCursorInDockOrEdgeCorridor(
        Point cursorPx,
        Rect dockRectPx,
        Rect monitorBoundsPx,
        DockEdge edge,
        double dockPadPx = 16,
        double corridorSidePadPx = 24)
    {
        if (dockRectPx.IsEmpty)
        {
            return false;
        }

        if (ExpandedRect(dockRectPx, dockPadPx).Contains(cursorPx))
        {
            return true;
        }

        return edge switch
        {
            DockEdge.Top => cursorPx.X >= dockRectPx.Left - corridorSidePadPx
                            && cursorPx.X <= dockRectPx.Right + corridorSidePadPx
                            && cursorPx.Y >= monitorBoundsPx.Top - 2
                            && cursorPx.Y <= dockRectPx.Bottom + dockPadPx,
            DockEdge.Left => cursorPx.Y >= dockRectPx.Top - corridorSidePadPx
                             && cursorPx.Y <= dockRectPx.Bottom + corridorSidePadPx
                             && cursorPx.X >= monitorBoundsPx.Left - 2
                             && cursorPx.X <= dockRectPx.Right + dockPadPx,
            DockEdge.Right => cursorPx.Y >= dockRectPx.Top - corridorSidePadPx
                              && cursorPx.Y <= dockRectPx.Bottom + corridorSidePadPx
                              && cursorPx.X >= dockRectPx.Left - dockPadPx
                              && cursorPx.X <= monitorBoundsPx.Right + 2,
            DockEdge.Bottom or _ => cursorPx.X >= dockRectPx.Left - corridorSidePadPx
                                    && cursorPx.X <= dockRectPx.Right + corridorSidePadPx
                                    && cursorPx.Y >= dockRectPx.Top - dockPadPx
                                    && cursorPx.Y <= monitorBoundsPx.Bottom + 2
        };
    }

    private void SetTaskbarInset(int insetPx)
    {
        insetPx = Math.Max(0, insetPx);
        if (_currentTaskbarInsetPx == insetPx)
        {
            return;
        }
        _currentTaskbarInsetPx = insetPx;
        _taskbarInsetChanged?.Invoke(insetPx);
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
            SetTaskbarInset(0);
            SetVisible(false);
            return;
        }

        var monitor = MonitorHelper.GetTargetMonitor(settings.MonitorDeviceName);
        bool targetTaskbarHidden = _isTargetTaskbarHiddenProvider?.Invoke() == true;
        var taskbarInfo = targetTaskbarHidden
            ? new AutoHideTaskbarInfo(false, false, false, 0, 0)
            : MonitorHelper.GetAutoHideTaskbarInfo(monitor, settings.DockEdge);

        bool hasCursor = NativeMethods.GetCursorPos(out var pt);
        var cursorPx = new Point(pt.X, pt.Y);
        var dockRect = _dockBoundsPxProvider();
        bool cursorOverDock = hasCursor && !dockRect.IsEmpty && ExpandedRect(dockRect, 12).Contains(cursorPx);
        bool cursorInCorridor = hasCursor && !dockRect.IsEmpty
            && IsCursorInDockOrEdgeCorridor(cursorPx, dockRect, monitor.BoundsPx, settings.DockEdge);

        int desiredInset;
        if (taskbarInfo.IsOnDockEdge && taskbarInfo.IsCurrentlyRevealed)
        {
            desiredInset = taskbarInfo.TaskbarThicknessPx;
        }
        else if (taskbarInfo.IsOnDockEdge && taskbarInfo.VisibleIntrusionPx > 4 && _currentTaskbarInsetPx > 0)
        {
            desiredInset = _currentTaskbarInsetPx;
        }
        else if (taskbarInfo.IsOnDockEdge && _currentTaskbarInsetPx > 0 && _isCurrentlyVisible
                 && (cursorOverDock || cursorInCorridor || (!_edgeRevealHoveredDock && _leaveDockStartUtc is null)))
        {
            desiredInset = _currentTaskbarInsetPx;
        }
        else
        {
            desiredInset = 0;
        }

        int prevInset = _currentTaskbarInsetPx;
        SetTaskbarInset(desiredInset);

        if (!settings.AlwaysAutoHide && !settings.SmartAutoHide && !settings.HideInFullscreen)
        {
            _mode = DockVisibilityMode.Auto;
            _edgeHoverStartUtc = null;
            _leaveDockStartUtc = null;
            _edgeRevealHoveredDock = false;
            SetVisible(true);
            return;
        }

        if (_currentTaskbarInsetPx != prevInset)
        {
            dockRect = _dockBoundsPxProvider();
            cursorOverDock = hasCursor && !dockRect.IsEmpty && ExpandedRect(dockRect, 12).Contains(cursorPx);
        }
        var restingDockRect = _restingDockBoundsPxProvider();
        var ownHwnds = _ownHwndsProvider();

        bool isFullscreen = settings.HideInFullscreen && IsFullscreenActive(monitor.BoundsPx, ownHwnds);
        bool isOccluded = settings.SmartAutoHide && IsDockOccluded(restingDockRect, ownHwnds);
        bool shouldHideNormally = ComputeShouldHideNormally(
            settings.AlwaysAutoHide, settings.HideInFullscreen, isFullscreen, settings.SmartAutoHide, isOccluded);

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

            if (cursorOverDock || (hasCursor && IsCursorInDockOrEdgeCorridor(cursorPx, dockRect, monitor.BoundsPx, settings.DockEdge)))
            {
                _manualRevealHoveredDock = cursorOverDock || _manualRevealHoveredDock;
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
            _edgeRevealHoveredDock = false;
            SetVisible(true);
            return;
        }

        // Hidden due to occlusion or fullscreen:
        // Never auto-reveal via mouse edge dwell during fullscreen games/videos (hotkey Alt+D still works).
        if (!_isCurrentlyVisible)
        {
            if (!ShouldAllowEdgeReveal(isFullscreen, settings.AlwaysAutoHide || isOccluded))
            {
                _edgeHoverStartUtc = null;
                return;
            }

            int edgeTolerancePx = _edgeHoverStartUtc.HasValue ? 6 : 4;
            bool atEdge = hasCursor && IsCursorAtEdge(cursorPx, monitor.BoundsPx, settings.DockEdge, edgeTolerancePx);
            if (atEdge)
            {
                _edgeHoverStartUtc ??= DateTime.UtcNow;
                double elapsedMs = (DateTime.UtcNow - _edgeHoverStartUtc.Value).TotalMilliseconds;
                if (elapsedMs >= settings.EdgeHoverDelayMs)
                {
                    if (taskbarInfo.IsOnDockEdge && taskbarInfo.TaskbarThicknessPx > 0)
                    {
                        SetTaskbarInset(taskbarInfo.TaskbarThicknessPx);
                    }
                    _edgeRevealHoveredDock = false;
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
            // Temporarily revealed over occluded window: keep visible while cursor is on dock or in edge corridor
            bool inCorridor = hasCursor && IsCursorInDockOrEdgeCorridor(cursorPx, dockRect, monitor.BoundsPx, settings.DockEdge);
            bool atEdgeNow = hasCursor && IsCursorAtEdge(cursorPx, monitor.BoundsPx, settings.DockEdge, 6);

            if (cursorOverDock)
            {
                _edgeRevealHoveredDock = true;
                _leaveDockStartUtc = null;
            }
            else if (inCorridor)
            {
                _leaveDockStartUtc = null;
            }
            else
            {
                _leaveDockStartUtc ??= DateTime.UtcNow;
                int timeoutMs = _edgeRevealHoveredDock ? 450 : (atEdgeNow ? 1500 : 800);
                if ((DateTime.UtcNow - _leaveDockStartUtc.Value).TotalMilliseconds >= timeoutMs)
                {
                    _edgeHoverStartUtc = null;
                    _edgeRevealHoveredDock = false;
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

        if (!NativeMethods.TryGetVisibleWindowRect(fg, out var r))
        {
            return false;
        }

        bool isZoomed = NativeMethods.IsZoomed(fg);
        nint style = NativeMethods.GetWindowLongPtr(fg, NativeMethods.GWL_STYLE);
        var winRect = new Rect(r.Left, r.Top, r.Width, r.Height);
        return IsWindowRectFullscreen(winRect, monitorBoundsPx, isZoomed, style);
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

            if (!NativeMethods.TryGetVisibleWindowRect(hWnd, out var r))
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
