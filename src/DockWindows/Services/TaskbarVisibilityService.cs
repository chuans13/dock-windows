using System.IO;
using System.Windows;
using System.Windows.Threading;
using DockWindows.Native;

namespace DockWindows.Services;

internal enum TaskbarGuardDecision
{
    DoNothing,
    RehideTarget
}

/// <summary>
/// Hides only the native taskbar belonging to the Dock's target monitor using SW_HIDE
/// (zero injection) and restores it cleanly on mode toggle, exit, crash, or --restore-taskbar.
/// </summary>
public sealed class TaskbarVisibilityService : IDisposable
{
    public const string StateFileName = "taskbar_hidden.state";

    private readonly string _stateFilePath;
    private readonly DispatcherTimer _guardTimer;
    private nint _hiddenTaskbarHwnd;
    private bool _isReplacementEnabled;
    private MonitorInfo? _targetMonitor;
    private DateTime _temporaryRevealUntilUtc = DateTime.MinValue;

    public TaskbarVisibilityService(string dataDirectory)
    {
        _stateFilePath = Path.Combine(dataDirectory, StateFileName);
        _guardTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _guardTimer.Tick += (_, _) => OnGuardTick();
    }

    public bool IsTargetTaskbarHidden => _isReplacementEnabled && _hiddenTaskbarHwnd != 0;

    internal static bool IsRectOnMonitor(Rect rectPx, Rect monitorBoundsPx)
    {
        if (rectPx.IsEmpty || monitorBoundsPx.IsEmpty || rectPx.Width <= 0 || rectPx.Height <= 0)
        {
            return false;
        }
        double cx = rectPx.Left + rectPx.Width / 2.0;
        double cy = rectPx.Top + rectPx.Height / 2.0;
        return cx >= monitorBoundsPx.Left && cx <= monitorBoundsPx.Right
               && cy >= monitorBoundsPx.Top && cy <= monitorBoundsPx.Bottom;
    }

    internal static TaskbarGuardDecision EvaluateGuardTick(
        bool replacementEnabled,
        bool inTemporaryRevealGrace,
        bool isTargetTaskbarVisible,
        bool isShellFlyoutActive)
    {
        if (replacementEnabled && !inTemporaryRevealGrace && isTargetTaskbarVisible && !isShellFlyoutActive)
        {
            return TaskbarGuardDecision.RehideTarget;
        }
        return TaskbarGuardDecision.DoNothing;
    }

    public static void RestoreAllNativeTaskbars()
    {
        uint ownPid = (uint)Environment.ProcessId;
        nint primary = NativeMethods.FindExternalWindowByClass("Shell_TrayWnd", ownPid);
        if (primary != 0)
        {
            NativeMethods.ShowWindow(primary, NativeMethods.SW_SHOW);
        }

        nint secondary = 0;
        while ((secondary = NativeMethods.FindWindowEx(0, secondary, "Shell_SecondaryTrayWnd", null)) != 0)
        {
            NativeMethods.ShowWindow(secondary, NativeMethods.SW_SHOW);
        }
    }

    public static void DeleteStateFile(string dataDirectory)
    {
        try
        {
            string path = Path.Combine(dataDirectory, StateFileName);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }

    public void Apply(bool enableReplacement, MonitorInfo targetMonitor)
    {
        _isReplacementEnabled = enableReplacement;
        _targetMonitor = targetMonitor;

        if (!enableReplacement)
        {
            _guardTimer.Stop();
            RestoreHiddenHandle();
            DeleteStateFileInternal();
            MonitorHelper.InvalidateCache();
            return;
        }

        nint targetHwnd = FindTaskbarForMonitor(targetMonitor);
        if (_hiddenTaskbarHwnd != 0 && _hiddenTaskbarHwnd != targetHwnd)
        {
            RestoreHiddenHandle();
        }

        if (targetHwnd != 0)
        {
            _hiddenTaskbarHwnd = targetHwnd;
            NativeMethods.ShowWindow(targetHwnd, NativeMethods.SW_HIDE);
            WriteStateFile(targetMonitor.DeviceName);
        }
        else
        {
            _hiddenTaskbarHwnd = 0;
        }

        MonitorHelper.InvalidateCache();
        if (!_guardTimer.IsEnabled)
        {
            _guardTimer.Start();
        }
    }

    public void OnExplorerTaskbarCreated(MonitorInfo targetMonitor)
    {
        _hiddenTaskbarHwnd = 0;
        if (_isReplacementEnabled)
        {
            Apply(enableReplacement: true, targetMonitor);
        }
    }

    internal static bool IsWithinGracePeriod(DateTime nowUtc, DateTime graceUntilUtc)
        => nowUtc < graceUntilUtc;

    public void NotifyShellActionGrace(TimeSpan grace)
    {
        DateTime candidate = DateTime.UtcNow + grace;
        if (candidate > _temporaryRevealUntilUtc)
        {
            _temporaryRevealUntilUtc = candidate;
        }
    }

    public void BeginTemporaryReveal(TimeSpan grace)
    {
        _temporaryRevealUntilUtc = DateTime.UtcNow + grace;
        if (_hiddenTaskbarHwnd != 0 && NativeMethods.IsWindow(_hiddenTaskbarHwnd))
        {
            NativeMethods.ShowWindow(_hiddenTaskbarHwnd, NativeMethods.SW_SHOW);
        }
    }

    public void EndTemporaryReveal()
    {
        _temporaryRevealUntilUtc = DateTime.MinValue;
        if (_isReplacementEnabled && _targetMonitor is not null)
        {
            if (_hiddenTaskbarHwnd == 0 || !NativeMethods.IsWindow(_hiddenTaskbarHwnd))
            {
                _hiddenTaskbarHwnd = FindTaskbarForMonitor(_targetMonitor);
            }
            if (_hiddenTaskbarHwnd != 0)
            {
                NativeMethods.ShowWindow(_hiddenTaskbarHwnd, NativeMethods.SW_HIDE);
            }
        }
    }

    public void RestoreIfHidden()
    {
        _isReplacementEnabled = false;
        _temporaryRevealUntilUtc = DateTime.MinValue;
        _guardTimer.Stop();
        RestoreHiddenHandle();
        DeleteStateFileInternal();
        MonitorHelper.InvalidateCache();
    }

    private void OnGuardTick()
    {
        if (!_isReplacementEnabled || _targetMonitor is null)
        {
            _guardTimer.Stop();
            return;
        }

        if (_hiddenTaskbarHwnd == 0 || !NativeMethods.IsWindow(_hiddenTaskbarHwnd))
        {
            _hiddenTaskbarHwnd = FindTaskbarForMonitor(_targetMonitor);
            if (_hiddenTaskbarHwnd == 0)
            {
                return;
            }
        }

        bool inGrace = IsWithinGracePeriod(DateTime.UtcNow, _temporaryRevealUntilUtc);
        bool isVisible = NativeMethods.IsWindowVisible(_hiddenTaskbarHwnd);
        bool isFlyoutActive = isVisible && IsShellFlyoutActive();

        var decision = EvaluateGuardTick(_isReplacementEnabled, inGrace, isVisible, isFlyoutActive);
        if (decision == TaskbarGuardDecision.RehideTarget)
        {
            NativeMethods.ShowWindow(_hiddenTaskbarHwnd, NativeMethods.SW_HIDE);
        }
    }

    private static bool IsShellFlyoutActive()
    {
        nint fg = NativeMethods.GetForegroundWindow();
        if (fg == 0)
        {
            return false;
        }
        string cls = NativeMethods.GetWindowClassName(fg);
        if (cls is "XamlExplorerHostIslandWindow"
            or "TopLevelWindowForOverflowXamlIsland"
            or "NotifyIconOverflowWindow"
            or "MultitaskingViewFrame")
        {
            return true;
        }
        if (cls == "Windows.UI.Core.CoreWindow")
        {
            string title = NativeMethods.GetWindowTitle(fg);
            if (title.Contains("Start", StringComparison.OrdinalIgnoreCase)
                || title.Contains("开始", StringComparison.OrdinalIgnoreCase)
                || title.Contains("Search", StringComparison.OrdinalIgnoreCase)
                || title.Contains("搜索", StringComparison.OrdinalIgnoreCase)
                || title.Contains("Quick settings", StringComparison.OrdinalIgnoreCase)
                || title.Contains("快速设置", StringComparison.OrdinalIgnoreCase)
                || title.Contains("Notification", StringComparison.OrdinalIgnoreCase)
                || title.Contains("通知", StringComparison.OrdinalIgnoreCase)
                || title.Contains("Control Center", StringComparison.OrdinalIgnoreCase)
                || title.Contains("控制中心", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static nint FindTaskbarForMonitor(MonitorInfo monitor)
    {
        if (monitor.IsPrimary)
        {
            return NativeMethods.FindExternalWindowByClass("Shell_TrayWnd", (uint)Environment.ProcessId);
        }

        nint secondary = 0;
        while ((secondary = NativeMethods.FindWindowEx(0, secondary, "Shell_SecondaryTrayWnd", null)) != 0)
        {
            if (NativeMethods.GetWindowRect(secondary, out var r)
                && IsRectOnMonitor(new Rect(r.Left, r.Top, r.Width, r.Height), monitor.BoundsPx))
            {
                return secondary;
            }
        }
        return 0;
    }

    private void RestoreHiddenHandle()
    {
        if (_hiddenTaskbarHwnd != 0)
        {
            if (NativeMethods.IsWindow(_hiddenTaskbarHwnd))
            {
                NativeMethods.ShowWindow(_hiddenTaskbarHwnd, NativeMethods.SW_SHOW);
            }
            _hiddenTaskbarHwnd = 0;
        }
    }

    private void WriteStateFile(string monitorDeviceName)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_stateFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllText(_stateFilePath, $"{Environment.ProcessId}|{monitorDeviceName}|{DateTime.UtcNow:O}");
        }
        catch
        {
            // Best-effort state marker.
        }
    }

    private void DeleteStateFileInternal()
    {
        try
        {
            if (File.Exists(_stateFilePath))
            {
                File.Delete(_stateFilePath);
            }
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }

    public void Dispose()
    {
        RestoreIfHidden();
    }
}
