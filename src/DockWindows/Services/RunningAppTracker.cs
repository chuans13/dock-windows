using System.IO;
using System.Windows.Threading;
using DockWindows.Models;
using DockWindows.Native;

namespace DockWindows.Services;

public sealed class RunningAppTracker : IDisposable
{
    private readonly DispatcherTimer _timer;
    private readonly Func<IReadOnlyList<DockItem>> _itemsProvider;
    private readonly Func<bool>? _isActiveProvider;
    private readonly Func<nint, bool>? _isOwnWindowPredicate;
    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private readonly Dictionary<string, List<RunningWindowInfo>> _matchedWindowsByItemId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RunningAppGroup> _unpinnedGroupsByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _unpinnedGroupOrder = [];
    private readonly Dictionary<string, (string Raw, string Norm, string Exe)> _itemPathCache = new(StringComparer.OrdinalIgnoreCase);
    private nint _lastExternalForegroundHwnd;
    private string _lastUnpinnedSignature = string.Empty;

    public IReadOnlyList<RunningAppGroup> UnpinnedRunningGroups { get; private set; } = [];

    public event Action<IReadOnlyList<RunningAppGroup>>? UnpinnedGroupsChanged;

    public RunningAppTracker(
        Func<IReadOnlyList<DockItem>> itemsProvider,
        Func<bool>? isActiveProvider = null,
        Func<nint, bool>? isOwnWindowPredicate = null)
    {
        _itemsProvider = itemsProvider;
        _isActiveProvider = isActiveProvider;
        _isOwnWindowPredicate = isOwnWindowPredicate;
        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(600)
        };
        _timer.Tick += (_, _) =>
        {
            if (_isActiveProvider is not null && !_isActiveProvider())
            {
                return;
            }
            Refresh();
        };
    }

    public void Start()
    {
        Refresh();
        _timer.Start();
    }

    public void Stop() => _timer.Stop();

    public nint GetRunningWindow(string itemId)
    {
        if (!_matchedWindowsByItemId.TryGetValue(itemId, out var list))
        {
            return 0;
        }
        foreach (var w in list)
        {
            if (NativeMethods.IsWindow(w.Hwnd)
                && NativeMethods.IsWindowVisible(w.Hwnd)
                && !NativeMethods.IsWindowCloaked(w.Hwnd))
            {
                return w.Hwnd;
            }
        }
        return 0;
    }

    public IReadOnlyList<RunningWindowInfo> GetRunningWindows(DockItem item)
    {
        if (item.IsTransientRunning && !string.IsNullOrEmpty(item.RuntimeGroupKey))
        {
            return _unpinnedGroupsByKey.TryGetValue(item.RuntimeGroupKey, out var group)
                ? group.Windows
                : [];
        }

        if (_matchedWindowsByItemId.TryGetValue(item.Id, out var list))
        {
            return list;
        }
        return [];
    }

    public void CloseWindow(nint hWnd)
    {
        if (NativeMethods.RequestCloseWindow(hWnd))
        {
            ScheduleDelayedRefresh();
        }
    }

    public void CloseAllWindows(DockItem item)
    {
        var windows = GetRunningWindows(item).ToList();
        bool any = false;
        foreach (var w in windows)
        {
            any |= NativeMethods.RequestCloseWindow(w.Hwnd);
        }
        if (any)
        {
            ScheduleDelayedRefresh();
        }
    }

    private void ScheduleDelayedRefresh()
    {
        var oneShot = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        oneShot.Tick += (_, _) =>
        {
            oneShot.Stop();
            Refresh();
        };
        oneShot.Start();
    }

    internal static bool IsEligibleTopmostNormalWindowStyle(nint exStyle)
        => (exStyle & (NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE)) == 0;

    internal static bool IsTaskbarEligibleWindow(
        bool isVisible,
        bool isCloaked,
        nint parentHwnd,
        nint ownerHwnd,
        nint exStyle,
        string? className,
        string? title)
    {
        if (!isVisible || isCloaked || parentHwnd != 0)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "Windows.UI.Core.CoreWindow" or "ApplicationFrameInputSinkWindow"
            or "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland"
            or "TaskListThumbnailWnd" or "XamlExplorerHostIslandWindow"
            or "MultitaskingViewFrame")
        {
            return false;
        }

        bool isAppWindow = (exStyle & NativeMethods.WS_EX_APPWINDOW) != 0;
        if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0)
        {
            return false;
        }
        if ((exStyle & NativeMethods.WS_EX_NOACTIVATE) != 0 && !isAppWindow)
        {
            return false;
        }
        if (ownerHwnd != 0 && !isAppWindow)
        {
            return false;
        }

        return true;
    }

    internal static string ComputeWindowGroupKey(string exePath, string exeName, string title, bool isUwpHost)
    {
        if (string.Equals(exeName, "explorer.exe", StringComparison.OrdinalIgnoreCase))
        {
            return "explorer";
        }
        if (isUwpHost)
        {
            bool hasResolvedChildExe = !string.IsNullOrWhiteSpace(exeName)
                                       && !string.Equals(exeName, "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);
            if (hasResolvedChildExe && !string.IsNullOrWhiteSpace(exePath))
            {
                return $"uwp:{exePath.ToLowerInvariant()}";
            }
            return $"uwp-title:{(title ?? string.Empty).Trim().ToLowerInvariant()}";
        }
        return !string.IsNullOrWhiteSpace(exePath)
            ? $"exe:{exePath.ToLowerInvariant()}"
            : $"title:{(title ?? string.Empty).Trim().ToLowerInvariant()}";
    }

    public bool DoesWindowMatchItem(DockItem item, nint hWnd)
        => DoesWindowMatchItem(item, hWnd, out _);

    public bool DoesWindowMatchItem(DockItem item, nint hWnd, out nint matchedWindow)
    {
        matchedWindow = 0;
        if (hWnd == 0)
        {
            return false;
        }
        hWnd = NativeMethods.GetRootOwnerOrSelf(hWnd);
        if (hWnd == 0 || !NativeMethods.IsWindow(hWnd))
        {
            return false;
        }
        if (item.IsTransientRunning && !string.IsNullOrEmpty(item.RuntimeGroupKey))
        {
            if (TryDescribeWindow(hWnd, null, 0, out var transientEntry, allowEmptyTitle: false)
                && string.Equals(transientEntry.GroupKey, item.RuntimeGroupKey, StringComparison.OrdinalIgnoreCase))
            {
                matchedWindow = transientEntry.Hwnd;
                return true;
            }
            return false;
        }
        if (TryDescribeWindow(hWnd, null, 0, out var entry, allowEmptyTitle: item.Kind == EntryKind.App)
            && MatchesWindow(item, entry))
        {
            matchedWindow = entry.Hwnd;
            return true;
        }
        return false;
    }

    public nint FindTopmostNormalWindow()
    {
        nint found = 0;
        NativeMethods.EnumWindows((hWnd, lParam) =>
        {
            if (NativeMethods.IsIconic(hWnd))
            {
                return true;
            }
            nint exStyle = NativeMethods.GetWindowLongPtr(hWnd, NativeMethods.GWL_EXSTYLE);
            if (!IsEligibleTopmostNormalWindowStyle(exStyle))
            {
                return true;
            }
            if (!TryDescribeWindow(hWnd, null, 0, out _))
            {
                return true;
            }
            if (AppLauncherService.IsNeutralForegroundClass(NativeMethods.GetWindowClassName(hWnd)))
            {
                return true;
            }
            if (!NativeMethods.TryGetVisibleWindowRect(hWnd, out var r) || r.Width < 120 || r.Height < 80)
            {
                return true;
            }
            found = hWnd;
            return false;
        }, 0);
        return found;
    }

    public nint FindRunningWindowLive(DockItem item)
    {
        nint cached = GetRunningWindow(item.Id);
        if (cached != 0)
        {
            return cached;
        }

        if (item.IsTransientRunning && !string.IsNullOrEmpty(item.RuntimeGroupKey))
        {
            var existing = GetRunningWindows(item);
            if (existing.Count > 0 && NativeMethods.IsWindow(existing[0].Hwnd))
            {
                return existing[0].Hwnd;
            }
        }

        var windows = EnumerateActiveWindows(ResolveEffectiveForegroundWindow());
        if (item.IsTransientRunning && !string.IsNullOrEmpty(item.RuntimeGroupKey))
        {
            var matchTransient = windows.FirstOrDefault(w =>
                string.Equals(w.GroupKey, item.RuntimeGroupKey, StringComparison.OrdinalIgnoreCase));
            return matchTransient?.Hwnd ?? 0;
        }

        nint match = FindMatch(item, windows);
        item.IsRunning = match != 0;
        if (match != 0)
        {
            var matchedList = windows.Where(w => MatchesWindow(item, w)).ToList();
            _matchedWindowsByItemId[item.Id] = matchedList;
            item.RunningWindowCount = matchedList.Count;
            item.IsForeground = matchedList.Any(w => w.IsForeground);
        }
        else
        {
            _matchedWindowsByItemId.Remove(item.Id);
            item.RunningWindowCount = 0;
            item.IsForeground = false;
        }
        return match;
    }

    public void Refresh()
    {
        var items = _itemsProvider();
        nint effectiveFg = ResolveEffectiveForegroundWindow();
        var windows = EnumerateActiveWindows(effectiveFg);

        var matchedHwndsForPinned = new HashSet<nint>();
        _matchedWindowsByItemId.Clear();

        foreach (var item in items)
        {
            List<RunningWindowInfo>? matched = null;
            if (item.Kind == EntryKind.App && !string.IsNullOrWhiteSpace(item.TargetPath))
            {
                var (norm, exe) = GetCachedTargetPath(item);
                bool canMatchByName = !string.IsNullOrWhiteSpace(exe) && !IsGenericWrapperExe(exe);
                foreach (var w in windows)
                {
                    if (string.Equals(w.ExePath, norm, StringComparison.OrdinalIgnoreCase)
                        || (canMatchByName && string.Equals(w.ExeName, exe, StringComparison.OrdinalIgnoreCase)))
                    {
                        matched ??= [];
                        matched.Add(w);
                    }
                }
            }
            else
            {
                foreach (var w in windows)
                {
                    if (MatchesWindow(item, w))
                    {
                        matched ??= [];
                        matched.Add(w);
                    }
                }
            }

            if (matched is { Count: > 0 })
            {
                _matchedWindowsByItemId[item.Id] = matched;
                item.IsRunning = true;
                item.RunningWindowCount = matched.Count;
                item.IsForeground = matched.Any(w => w.IsForeground);
                if (item.IsPinnedToDock)
                {
                    foreach (var mw in matched)
                    {
                        matchedHwndsForPinned.Add(mw.Hwnd);
                    }
                }
            }
            else
            {
                item.IsRunning = false;
                item.RunningWindowCount = 0;
                item.IsForeground = false;
            }
        }

        // Group unpinned taskbar-eligible windows while preserving existing group order
        var grouped = new Dictionary<string, List<RunningWindowInfo>>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in windows)
        {
            if (matchedHwndsForPinned.Contains(w.Hwnd))
            {
                continue;
            }
            nint exStyle = NativeMethods.GetWindowLongPtr(w.Hwnd, NativeMethods.GWL_EXSTYLE);
            nint owner = NativeMethods.GetWindow(w.Hwnd, NativeMethods.GW_OWNER);
            string cls = NativeMethods.GetWindowClassName(w.Hwnd);
            if (!IsTaskbarEligibleWindow(true, false, 0, owner, exStyle, cls, w.Title))
            {
                continue;
            }
            if (!grouped.TryGetValue(w.GroupKey, out var list))
            {
                list = [];
                grouped[w.GroupKey] = list;
            }
            list.Add(w);
        }

        // Keep existing order, remove closed groups, append new groups
        _unpinnedGroupOrder.RemoveAll(k => !grouped.ContainsKey(k));
        foreach (string key in grouped.Keys)
        {
            if (!_unpinnedGroupOrder.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                _unpinnedGroupOrder.Add(key);
            }
        }

        _unpinnedGroupsByKey.Clear();
        var nextGroups = new List<RunningAppGroup>(_unpinnedGroupOrder.Count);
        var sigBuilder = new System.Text.StringBuilder();
        foreach (string key in _unpinnedGroupOrder)
        {
            var winList = grouped[key];
            var first = winList[0];
            bool isFg = winList.Any(w => w.IsForeground);
            string displayName = DeriveGroupDisplayName(first, winList.Count);
            var group = new RunningAppGroup(key, displayName, first.ExePath, first.IsUwpHost, isFg, winList);
            _unpinnedGroupsByKey[key] = group;
            nextGroups.Add(group);

            sigBuilder.Append(key).Append('|').Append(isFg ? '1' : '0').Append('|').Append(winList.Count).Append('|');
            foreach (var w in winList)
            {
                sigBuilder.Append(w.Hwnd).Append(':').Append(w.Title).Append(':').Append(w.IsForeground ? '1' : '0').Append(';');
            }
            sigBuilder.Append('\n');
        }

        string sig = sigBuilder.ToString();
        UnpinnedRunningGroups = nextGroups;
        if (!string.Equals(sig, _lastUnpinnedSignature, StringComparison.Ordinal))
        {
            _lastUnpinnedSignature = sig;
            UnpinnedGroupsChanged?.Invoke(nextGroups);
        }
    }

    private nint ResolveEffectiveForegroundWindow()
    {
        nint fg = NativeMethods.GetForegroundWindow();
        if (fg != 0)
        {
            nint root = NativeMethods.GetRootOwnerOrSelf(fg);
            if (_isOwnWindowPredicate?.Invoke(root) == true)
            {
                if (_lastExternalForegroundHwnd != 0 && NativeMethods.IsWindow(_lastExternalForegroundHwnd))
                {
                    return _lastExternalForegroundHwnd;
                }
                return FindTopmostNormalWindow();
            }

            NativeMethods.GetWindowThreadProcessId(root, out uint pid);
            if (pid != 0 && pid != _ownPid)
            {
                string cls = NativeMethods.GetWindowClassName(root);
                if (!AppLauncherService.IsNeutralForegroundClass(cls)
                    && cls is not ("Progman" or "WorkerW"))
                {
                    _lastExternalForegroundHwnd = root;
                    return root;
                }
                if (_lastExternalForegroundHwnd != 0 && NativeMethods.IsWindow(_lastExternalForegroundHwnd))
                {
                    return _lastExternalForegroundHwnd;
                }
            }
        }
        return _lastExternalForegroundHwnd != 0 && NativeMethods.IsWindow(_lastExternalForegroundHwnd)
            ? _lastExternalForegroundHwnd
            : 0;
    }

    private static string DeriveGroupDisplayName(RunningWindowInfo first, int count)
    {
        if (string.Equals(first.ExeName, "explorer.exe", StringComparison.OrdinalIgnoreCase))
        {
            return "文件资源管理器";
        }
        if (first.IsUwpHost && !string.IsNullOrWhiteSpace(first.Title))
        {
            return first.Title;
        }
        if (!string.IsNullOrWhiteSpace(first.ExePath))
        {
            string baseName = Path.GetFileNameWithoutExtension(first.ExePath);
            if (!string.IsNullOrWhiteSpace(baseName))
            {
                return count > 1 ? $"{baseName} ({count})" : (string.IsNullOrWhiteSpace(first.Title) ? baseName : baseName);
            }
        }
        return string.IsNullOrWhiteSpace(first.Title) ? first.ExeName : first.Title;
    }

    private (string Norm, string Exe) GetCachedTargetPath(DockItem item)
    {
        if (_itemPathCache.TryGetValue(item.Id, out var cached)
            && string.Equals(cached.Raw, item.TargetPath, StringComparison.Ordinal))
        {
            return (cached.Norm, cached.Exe);
        }
        string norm = NormalizePath(item.TargetPath);
        string exe = Path.GetFileName(norm);
        _itemPathCache[item.Id] = (item.TargetPath, norm, exe);
        return (norm, exe);
    }

    private static bool IsGenericWrapperExe(string exeName)
        => exeName.ToLowerInvariant() is "explorer.exe" or "rundll32.exe" or "cmd.exe" or "powershell.exe" or "pwsh.exe" or "javaw.exe" or "java.exe" or "python.exe" or "pythonw.exe";

    private static nint FindMatch(DockItem item, List<RunningWindowInfo> windows)
    {
        foreach (var w in windows)
        {
            if (MatchesWindow(item, w))
            {
                return w.Hwnd;
            }
        }
        return 0;
    }

    private static bool MatchesWindow(DockItem item, RunningWindowInfo w)
    {
        switch (item.Kind)
        {
            case EntryKind.App when !string.IsNullOrWhiteSpace(item.TargetPath):
            {
                string targetNorm = NormalizePath(item.TargetPath);
                string targetExe = Path.GetFileName(targetNorm);
                if (string.Equals(w.ExePath, targetNorm, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                if (!string.IsNullOrWhiteSpace(targetExe)
                    && !IsGenericWrapperExe(targetExe)
                    && string.Equals(w.ExeName, targetExe, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                return false;
            }

            case EntryKind.UwpApp when !string.IsNullOrWhiteSpace(item.Name):
                return w.IsUwpHost && !string.IsNullOrWhiteSpace(w.Title)
                       && w.Title.Contains(item.Name, StringComparison.OrdinalIgnoreCase);

            case EntryKind.SystemEntry:
                return item.SystemKind switch
                {
                    SystemEntryKind.Settings => w.IsUwpHost
                        && (w.Title.Contains("设置", StringComparison.OrdinalIgnoreCase)
                            || w.Title.Contains("Settings", StringComparison.OrdinalIgnoreCase)),
                    SystemEntryKind.ThisPC => IsExplorerWindow(w)
                        && (w.Title.Contains("此电脑", StringComparison.OrdinalIgnoreCase)
                            || w.Title.Contains("This PC", StringComparison.OrdinalIgnoreCase)),
                    SystemEntryKind.RecycleBin => IsExplorerWindow(w)
                        && (w.Title.Contains("回收站", StringComparison.OrdinalIgnoreCase)
                            || w.Title.Contains("Recycle Bin", StringComparison.OrdinalIgnoreCase)),
                    SystemEntryKind.ControlPanel => IsExplorerWindow(w)
                        && (w.Title.Contains("控制面板", StringComparison.OrdinalIgnoreCase)
                            || w.Title.Contains("Control Panel", StringComparison.OrdinalIgnoreCase)),
                    _ => false
                };

            default:
                return false;
        }
    }

    private static bool IsExplorerWindow(RunningWindowInfo w)
        => string.Equals(Path.GetFileName(w.ExePath), "explorer.exe", StringComparison.OrdinalIgnoreCase);

    private List<RunningWindowInfo> EnumerateActiveWindows(nint effectiveForegroundHwnd)
    {
        var list = new List<RunningWindowInfo>();
        var pidPathCache = new Dictionary<uint, string>();

        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (TryDescribeWindow(hWnd, pidPathCache, effectiveForegroundHwnd, out var entry))
            {
                list.Add(entry);
            }
            return true;
        }, 0);

        return list;
    }

    private bool TryDescribeWindow(
        nint hWnd,
        Dictionary<uint, string>? pidPathCache,
        nint effectiveForegroundHwnd,
        out RunningWindowInfo entry,
        bool allowEmptyTitle = false)
    {
        entry = null!;
        if (!NativeMethods.IsWindowVisible(hWnd) || NativeMethods.IsWindowCloaked(hWnd))
        {
            return false;
        }

        if (NativeMethods.GetParent(hWnd) != 0)
        {
            return false;
        }

        NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
        if (pid == 0 || pid == _ownPid)
        {
            return false;
        }

        string className = NativeMethods.GetWindowClassName(hWnd);
        if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
        {
            return false;
        }

        string title = NativeMethods.GetWindowTitle(hWnd);
        if (!allowEmptyTitle && string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        string? exePath;
        if (pidPathCache is not null)
        {
            if (!pidPathCache.TryGetValue(pid, out exePath))
            {
                exePath = NormalizePath(NativeMethods.GetProcessImagePath(pid) ?? string.Empty);
                pidPathCache[pid] = exePath;
            }
        }
        else
        {
            exePath = NormalizePath(NativeMethods.GetProcessImagePath(pid) ?? string.Empty);
        }

        if (string.IsNullOrWhiteSpace(exePath))
        {
            return false;
        }

        bool isUwpHost = string.Equals(
            Path.GetFileName(exePath),
            "ApplicationFrameHost.exe",
            StringComparison.OrdinalIgnoreCase);

        if (isUwpHost)
        {
            nint coreWindow = 0;
            NativeMethods.EnumChildWindows(hWnd, (child, _) =>
            {
                if (NativeMethods.GetWindowClassName(child) == "Windows.UI.Core.CoreWindow")
                {
                    coreWindow = child;
                    return false;
                }
                return true;
            }, 0);

            if (coreWindow != 0)
            {
                NativeMethods.GetWindowThreadProcessId(coreWindow, out uint childPid);
                if (childPid != 0 && childPid != pid)
                {
                    string? childPath = NativeMethods.GetProcessImagePath(childPid);
                    if (!string.IsNullOrWhiteSpace(childPath))
                    {
                        exePath = NormalizePath(childPath);
                    }
                }
            }
        }

        string exeName = Path.GetFileName(exePath);
        string groupKey = ComputeWindowGroupKey(exePath, exeName, title, isUwpHost);
        bool isMinimized = NativeMethods.IsIconic(hWnd);
        bool isForeground = effectiveForegroundHwnd != 0 && hWnd == effectiveForegroundHwnd;

        entry = new RunningWindowInfo(hWnd, pid, exePath, exeName, title, isUwpHost, isMinimized, isForeground, groupKey);
        return true;
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }
        try
        {
            return Path.GetFullPath(path).TrimEnd('\\').ToLowerInvariant();
        }
        catch
        {
            return path.ToLowerInvariant();
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
