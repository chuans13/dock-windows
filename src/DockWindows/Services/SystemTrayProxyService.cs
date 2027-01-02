using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Threading;
using DockWindows.Models;
using DockWindows.Native;

namespace DockWindows.Services;

public sealed record TrayProxyItem(
    string Name,
    string AutomationId,
    Rect BoundingRectPx,
    bool IsFromOverflow,
    ImageSource? Icon);

/// <summary>
/// Zero-injection proxy for reading and invoking system tray notification buttons via
/// UI Automation, with an automatic fallback that temporarily reveals the native taskbar
/// overflow popup and re-hides it once dismissed.
/// </summary>
public sealed class SystemTrayProxyService : IDisposable
{
    private readonly IconExtractorService _iconService;
    private DispatcherTimer? _nativeWatchTimer;
    private DispatcherTimer? _nativeDelayTimer;
    private DateTime _nativeRevealStartedUtc;
    private TaskbarVisibilityService? _activeTaskbarVisibility;

    private static readonly string[] ChromeNameKeywords =
    [
        "show hidden icons",
        "显示隐藏的图标",
        "隐藏的图标",
        "notification",
        "通知",
        "control center",
        "控制中心",
        "quick settings",
        "快速设置",
        "action center",
        "操作中心",
        "show desktop",
        "显示桌面",
        "system clock",
        "时钟",
        "input indicator",
        "输入指示",
        "touch keyboard",
        "触摸键盘",
        "speakers",
        "扬声器",
        "volume",
        "音量",
        "network",
        "网络",
        "internet access",
        "battery",
        "电池",
        "power",
        "电源",
        "copilot",
        "widgets",
        "小组件",
        "task view",
        "任务视图"
    ];

    private static readonly string[] ChromeAutomationIdKeywords =
    [
        "SystemTrayChevron",
        "Chevron",
        "SystemClock",
        "NotificationCenter",
        "ControlCenter",
        "ShowDesktop",
        "InputIndicator",
        "ClockButton",
        "VolumeButton",
        "NetworkButton",
        "BatteryButton"
    ];

    public SystemTrayProxyService(IconExtractorService iconService)
    {
        _iconService = iconService;
    }

    internal static bool IsSystemChromeTrayButton(string? name, string? automationId)
    {
        string n = (name ?? string.Empty).Trim();
        string id = (automationId ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(n) && string.IsNullOrWhiteSpace(id))
        {
            return true;
        }

        foreach (string kw in ChromeAutomationIdKeywords)
        {
            if (id.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (string kw in ChromeNameKeywords)
        {
            if (n.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static DockItem? MatchCatalogItemByTrayName(string trayName, IReadOnlyList<DockItem> catalogItems)
    {
        if (string.IsNullOrWhiteSpace(trayName))
        {
            return null;
        }
        string clean = trayName.Trim();
        foreach (var item in catalogItems)
        {
            if (!string.IsNullOrWhiteSpace(item.Name)
                && item.Name.Length >= 2
                && (clean.Contains(item.Name, StringComparison.OrdinalIgnoreCase)
                    || item.Name.Contains(clean, StringComparison.OrdinalIgnoreCase)))
            {
                return item;
            }
        }
        foreach (var item in catalogItems)
        {
            if (item.Kind == EntryKind.App && !string.IsNullOrWhiteSpace(item.TargetPath))
            {
                string exeBase = Path.GetFileNameWithoutExtension(item.TargetPath);
                if (exeBase.Length >= 3 && clean.Contains(exeBase, StringComparison.OrdinalIgnoreCase))
                {
                    return item;
                }
            }
        }
        return null;
    }

    public IReadOnlyList<TrayProxyItem> CollectTrayItems(IReadOnlyList<DockItem> catalogItems)
    {
        var results = new List<TrayProxyItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var runningExes = BuildRunningProcessHintMap();

            nint primaryTray = NativeMethods.FindWindow("Shell_TrayWnd", null);
            if (primaryTray != 0)
            {
                CollectFromWindow(primaryTray, isFromOverflow: false, catalogItems, runningExes, results, seen);
            }

            foreach (string overflowClass in new[] { "TopLevelWindowForOverflowXamlIsland", "NotifyIconOverflowWindow" })
            {
                nint overflowHwnd = NativeMethods.FindWindow(overflowClass, null);
                if (overflowHwnd != 0)
                {
                    CollectFromWindow(overflowHwnd, isFromOverflow: true, catalogItems, runningExes, results, seen);
                }
            }
        }
        catch
        {
            // UIA access can fail transiently during shell transitions; return whatever was gathered.
        }

        return results;
    }

    public bool TryInvokeTrayItem(TrayProxyItem item)
    {
        try
        {
            nint[] candidateWindows =
            [
                NativeMethods.FindWindow("Shell_TrayWnd", null),
                NativeMethods.FindWindow("TopLevelWindowForOverflowXamlIsland", null),
                NativeMethods.FindWindow("NotifyIconOverflowWindow", null)
            ];

            var btnCondition = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
            foreach (nint hWnd in candidateWindows)
            {
                if (hWnd == 0)
                {
                    continue;
                }
                AutomationElement? root;
                try
                {
                    root = AutomationElement.FromHandle(hWnd);
                }
                catch
                {
                    continue;
                }
                if (root is null)
                {
                    continue;
                }

                var buttons = root.FindAll(TreeScope.Descendants, btnCondition);
                foreach (AutomationElement btn in buttons)
                {
                    try
                    {
                        string name = btn.Current.Name ?? string.Empty;
                        string aid = btn.Current.AutomationId ?? string.Empty;
                        bool match = (!string.IsNullOrEmpty(item.AutomationId)
                                      && string.Equals(aid, item.AutomationId, StringComparison.OrdinalIgnoreCase)
                                      && string.Equals(name, item.Name, StringComparison.OrdinalIgnoreCase))
                                     || (!string.IsNullOrEmpty(item.Name)
                                         && string.Equals(name, item.Name, StringComparison.OrdinalIgnoreCase));
                        if (!match)
                        {
                            continue;
                        }
                        if (btn.TryGetCurrentPattern(InvokePattern.Pattern, out object? patternObj)
                            && patternObj is InvokePattern invoke)
                        {
                            invoke.Invoke();
                            return true;
                        }
                    }
                    catch
                    {
                        // Continue searching next button.
                    }
                }
            }
        }
        catch
        {
            // Caller will fall back to native tray reveal.
        }
        return false;
    }

    public void OpenNativeTrayOverflow(TaskbarVisibilityService taskbarVisibility, MonitorInfo targetMonitor)
    {
        StopNativeWatch();
        _activeTaskbarVisibility = taskbarVisibility;
        _nativeRevealStartedUtc = DateTime.UtcNow;

        taskbarVisibility.BeginTemporaryReveal(TimeSpan.FromSeconds(15));

        _nativeDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _nativeDelayTimer.Tick += (_, _) =>
        {
            _nativeDelayTimer?.Stop();
            _nativeDelayTimer = null;
            if (!TryClickNativeChevron())
            {
                NativeMethods.SendWinChord(NativeMethods.VK_B);
            }
            StartNativeWatch();
        };
        _nativeDelayTimer.Start();
    }

    private void StartNativeWatch()
    {
        _nativeWatchTimer?.Stop();
        _nativeWatchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _nativeWatchTimer.Tick += (_, _) =>
        {
            if ((DateTime.UtcNow - _nativeRevealStartedUtc).TotalMilliseconds < 900)
            {
                return;
            }

            if (IsNativeTrayOrMenuActive())
            {
                return;
            }

            var vis = _activeTaskbarVisibility;
            StopNativeWatch();
            vis?.EndTemporaryReveal();
        };
        _nativeWatchTimer.Start();
    }

    private void StopNativeWatch()
    {
        _nativeDelayTimer?.Stop();
        _nativeDelayTimer = null;
        _nativeWatchTimer?.Stop();
        _nativeWatchTimer = null;
    }

    private static bool IsNativeTrayOrMenuActive()
    {
        if (NativeMethods.FindWindow("#32768", null) is nint menuHwnd && menuHwnd != 0 && NativeMethods.IsWindowVisible(menuHwnd))
        {
            return true;
        }
        foreach (string cls in new[] { "TopLevelWindowForOverflowXamlIsland", "NotifyIconOverflowWindow" })
        {
            nint ov = NativeMethods.FindWindow(cls, null);
            if (ov != 0 && NativeMethods.IsWindowVisible(ov))
            {
                return true;
            }
        }
        nint fg = NativeMethods.GetForegroundWindow();
        if (fg != 0)
        {
            string fgCls = NativeMethods.GetWindowClassName(fg);
            if (fgCls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
                or "TopLevelWindowForOverflowXamlIsland" or "NotifyIconOverflowWindow"
                or "#32768")
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryClickNativeChevron()
    {
        try
        {
            nint tray = NativeMethods.FindWindow("Shell_TrayWnd", null);
            if (tray == 0)
            {
                return false;
            }
            var root = AutomationElement.FromHandle(tray);
            var btnCondition = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
            var buttons = root.FindAll(TreeScope.Descendants, btnCondition);
            foreach (AutomationElement btn in buttons)
            {
                try
                {
                    string name = btn.Current.Name ?? string.Empty;
                    string aid = btn.Current.AutomationId ?? string.Empty;
                    bool isChevron = aid.Contains("Chevron", StringComparison.OrdinalIgnoreCase)
                                     || name.Contains("显示隐藏的图标", StringComparison.OrdinalIgnoreCase)
                                     || name.Contains("Show hidden icons", StringComparison.OrdinalIgnoreCase);
                    if (isChevron
                        && btn.TryGetCurrentPattern(InvokePattern.Pattern, out object? patternObj)
                        && patternObj is InvokePattern invoke)
                    {
                        invoke.Invoke();
                        return true;
                    }
                }
                catch
                {
                    // Skip broken element.
                }
            }
        }
        catch
        {
            // Fall through to Win+B fallback.
        }
        return false;
    }

    private void CollectFromWindow(
        nint hWnd,
        bool isFromOverflow,
        IReadOnlyList<DockItem> catalogItems,
        Dictionary<string, (nint Hwnd, string ExePath)> runningExes,
        List<TrayProxyItem> results,
        HashSet<string> seen)
    {
        AutomationElement? root;
        try
        {
            root = AutomationElement.FromHandle(hWnd);
        }
        catch
        {
            return;
        }
        if (root is null)
        {
            return;
        }

        var btnCondition = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
        var buttons = root.FindAll(TreeScope.Descendants, btnCondition);
        foreach (AutomationElement btn in buttons)
        {
            try
            {
                string name = (btn.Current.Name ?? string.Empty).Trim();
                string aid = (btn.Current.AutomationId ?? string.Empty).Trim();
                if (IsSystemChromeTrayButton(name, aid))
                {
                    continue;
                }
                string displayName = string.IsNullOrWhiteSpace(name) ? aid : name;
                string dedupKey = $"{displayName}|{aid}";
                if (!seen.Add(dedupKey))
                {
                    continue;
                }

                Rect bounds = btn.Current.BoundingRectangle;
                ImageSource? icon = ResolveTrayIcon(displayName, catalogItems, runningExes);
                results.Add(new TrayProxyItem(displayName, aid, bounds, isFromOverflow, icon));
            }
            catch
            {
                // Skip inaccessible UIA buttons.
            }
        }
    }

    private ImageSource? ResolveTrayIcon(
        string trayName,
        IReadOnlyList<DockItem> catalogItems,
        Dictionary<string, (nint Hwnd, string ExePath)> runningExes)
    {
        var matchedCatalog = MatchCatalogItemByTrayName(trayName, catalogItems);
        if (matchedCatalog?.Icon is not null)
        {
            return matchedCatalog.Icon;
        }

        foreach (var (baseName, info) in runningExes)
        {
            if (baseName.Length >= 3 && trayName.Contains(baseName, StringComparison.OrdinalIgnoreCase))
            {
                return _iconService.GetIconForRunningApp(info.Hwnd, info.ExePath, trayName);
            }
        }

        return null;
    }

    private static Dictionary<string, (nint Hwnd, string ExePath)> BuildRunningProcessHintMap()
    {
        var map = new Dictionary<string, (nint, string)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            NativeMethods.EnumWindows((hWnd, _) =>
            {
                if (!NativeMethods.IsWindowVisible(hWnd))
                {
                    return true;
                }
                NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid == 0)
                {
                    return true;
                }
                string? exe = NativeMethods.GetProcessImagePath(pid);
                if (!string.IsNullOrWhiteSpace(exe))
                {
                    string baseName = Path.GetFileNameWithoutExtension(exe);
                    if (!string.IsNullOrWhiteSpace(baseName))
                    {
                        map.TryAdd(baseName, (hWnd, exe));
                    }
                }
                return true;
            }, 0);
        }
        catch
        {
            // Best-effort hint map.
        }
        return map;
    }

    public void Dispose()
    {
        StopNativeWatch();
    }
}
