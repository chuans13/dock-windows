using System.IO;
using System.Windows.Threading;
using DockWindows.Models;
using DockWindows.Native;

namespace DockWindows.Services;

public sealed class RunningAppTracker : IDisposable
{
    private sealed record RunningWindowEntry(nint Hwnd, string ExePath, string ExeName, string Title, bool IsUwpHost);

    private readonly DispatcherTimer _timer;
    private readonly Func<IReadOnlyList<DockItem>> _itemsProvider;
    private readonly Func<bool>? _isActiveProvider;
    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private readonly Dictionary<string, nint> _matchedHwnds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Raw, string Norm, string Exe)> _itemPathCache = new(StringComparer.OrdinalIgnoreCase);

    public RunningAppTracker(Func<IReadOnlyList<DockItem>> itemsProvider, Func<bool>? isActiveProvider = null)
    {
        _itemsProvider = itemsProvider;
        _isActiveProvider = isActiveProvider;
        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(1500)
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
        => _matchedHwnds.TryGetValue(itemId, out nint hWnd)
           && NativeMethods.IsWindow(hWnd)
           && NativeMethods.IsWindowVisible(hWnd)
           && !NativeMethods.IsWindowCloaked(hWnd)
            ? hWnd
            : 0;

    internal static bool IsEligibleTopmostNormalWindowStyle(nint exStyle)
        => (exStyle & (NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE)) == 0;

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
        if (TryDescribeWindow(hWnd, null, out var entry, allowEmptyTitle: item.Kind == EntryKind.App)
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
            if (!TryDescribeWindow(hWnd, null, out _))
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

        var windows = EnumerateActiveWindows();
        nint match = FindMatch(item, windows);
        item.IsRunning = match != 0;
        if (match != 0)
        {
            _matchedHwnds[item.Id] = match;
        }
        else
        {
            _matchedHwnds.Remove(item.Id);
        }
        return match;
    }

    public void Refresh()
    {
        var items = _itemsProvider();
        if (items.Count == 0)
        {
            return;
        }

        var windows = EnumerateActiveWindows();
        var byExePath = new Dictionary<string, nint>(StringComparer.OrdinalIgnoreCase);
        var byExeName = new Dictionary<string, nint>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in windows)
        {
            byExePath.TryAdd(w.ExePath, w.Hwnd);
            if (!string.IsNullOrWhiteSpace(w.ExeName) && !IsGenericWrapperExe(w.ExeName))
            {
                byExeName.TryAdd(w.ExeName, w.Hwnd);
            }
        }

        _matchedHwnds.Clear();

        foreach (var item in items)
        {
            nint match = item.Kind == EntryKind.App && !string.IsNullOrWhiteSpace(item.TargetPath)
                ? FindAppMatchFast(item, byExePath, byExeName)
                : FindMatch(item, windows);
            item.IsRunning = match != 0;
            if (match != 0)
            {
                _matchedHwnds[item.Id] = match;
            }
        }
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

    private nint FindAppMatchFast(DockItem item, Dictionary<string, nint> byExePath, Dictionary<string, nint> byExeName)
    {
        var (norm, exe) = GetCachedTargetPath(item);
        if (!string.IsNullOrEmpty(norm) && byExePath.TryGetValue(norm, out nint exact))
        {
            return exact;
        }
        if (!string.IsNullOrWhiteSpace(exe) && !IsGenericWrapperExe(exe) && byExeName.TryGetValue(exe, out nint byName))
        {
            return byName;
        }
        return 0;
    }

    private static bool IsGenericWrapperExe(string exeName)
        => exeName.ToLowerInvariant() is "explorer.exe" or "rundll32.exe" or "cmd.exe" or "powershell.exe" or "pwsh.exe" or "javaw.exe" or "java.exe" or "python.exe" or "pythonw.exe";

    private static nint FindMatch(DockItem item, List<RunningWindowEntry> windows)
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

    private static bool MatchesWindow(DockItem item, RunningWindowEntry w)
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
                // Fallback match by exe file name for launcher wrappers (excluding generic hosts)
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

    private static bool IsExplorerWindow(RunningWindowEntry w)
        => string.Equals(Path.GetFileName(w.ExePath), "explorer.exe", StringComparison.OrdinalIgnoreCase);

    private List<RunningWindowEntry> EnumerateActiveWindows()
    {
        var list = new List<RunningWindowEntry>();
        var pidPathCache = new Dictionary<uint, string>();

        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (TryDescribeWindow(hWnd, pidPathCache, out var entry))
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
        out RunningWindowEntry entry,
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

        // For UWP host windows, inspect child CoreWindow process if available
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

        entry = new RunningWindowEntry(hWnd, exePath, Path.GetFileName(exePath), title, isUwpHost);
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
