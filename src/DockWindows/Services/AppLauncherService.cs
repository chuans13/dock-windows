using System.Diagnostics;
using System.IO;
using DockWindows.Models;
using DockWindows.Native;

namespace DockWindows.Services;

public enum DockClickAction
{
    LaunchNew,
    RestoreAndFocus,
    Minimize
}

public sealed class AppLauncherService
{
    private readonly RunningAppTracker _tracker;

    public AppLauncherService(RunningAppTracker tracker)
    {
        _tracker = tracker;
    }

    internal static DockClickAction DecideClickAction(
        bool allowToggleMinimize,
        bool forceNewInstance,
        bool runAsAdmin,
        bool foregroundMatchesItem,
        bool foregroundIsMinimized,
        bool hasAnyRunningWindow)
    {
        if (forceNewInstance || runAsAdmin)
        {
            return DockClickAction.LaunchNew;
        }
        if (allowToggleMinimize && foregroundMatchesItem && !foregroundIsMinimized)
        {
            return DockClickAction.Minimize;
        }
        if (hasAnyRunningWindow || foregroundMatchesItem)
        {
            return DockClickAction.RestoreAndFocus;
        }
        return DockClickAction.LaunchNew;
    }

    public bool Launch(
        DockItem item,
        bool forceNewInstance = false,
        bool runAsAdmin = false,
        bool allowToggleMinimize = false,
        nint foregroundBeforeClick = 0)
    {
        // Prefer toggling / bringing running window to front unless Shift / New Instance / Admin was requested
        if (item.Kind is EntryKind.App or EntryKind.UwpApp or EntryKind.SystemEntry)
        {
            bool fgMatches = !forceNewInstance && !runAsAdmin
                             && foregroundBeforeClick != 0
                             && _tracker.DoesWindowMatchItem(item, foregroundBeforeClick);
            bool fgMinimized = fgMatches && NativeMethods.IsIconic(foregroundBeforeClick);
            nint existing = forceNewInstance || runAsAdmin
                ? 0
                : (fgMatches ? foregroundBeforeClick : _tracker.FindRunningWindowLive(item));

            var action = DecideClickAction(
                allowToggleMinimize,
                forceNewInstance,
                runAsAdmin,
                fgMatches,
                fgMinimized,
                existing != 0);

            switch (action)
            {
                case DockClickAction.Minimize:
                    NativeMethods.MinimizeWindow(foregroundBeforeClick);
                    return true;
                case DockClickAction.RestoreAndFocus:
                    NativeMethods.RestoreAndFocusWindow(existing);
                    return true;
            }
        }

        try
        {
            switch (item.Kind)
            {
                case EntryKind.App:
                    return LaunchExecutable(item.TargetPath, item.Arguments, item.WorkingDirectory, runAsAdmin);

                case EntryKind.UwpApp:
                    if (string.IsNullOrWhiteSpace(item.Aumid))
                    {
                        return false;
                    }
                    Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{item.Aumid}")
                    {
                        UseShellExecute = true
                    });
                    return true;

                case EntryKind.Folder:
                    if (string.IsNullOrWhiteSpace(item.TargetPath) || !Directory.Exists(item.TargetPath))
                    {
                        return false;
                    }
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{item.TargetPath}\"")
                    {
                        UseShellExecute = true
                    });
                    return true;

                case EntryKind.Url:
                    if (string.IsNullOrWhiteSpace(item.TargetPath))
                    {
                        return false;
                    }
                    string url = item.TargetPath.Trim();
                    if (!url.Contains("://", StringComparison.Ordinal))
                    {
                        url = "https://" + url;
                    }
                    Process.Start(new ProcessStartInfo(url)
                    {
                        UseShellExecute = true
                    });
                    return true;

                case EntryKind.SystemEntry:
                    return LaunchSystemEntry(item.SystemKind);

                default:
                    return false;
            }
        }
        catch
        {
            return false;
        }
    }

    public static bool OpenContainingFolder(DockItem item)
    {
        try
        {
            if (item.Kind == EntryKind.Folder && Directory.Exists(item.TargetPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{item.TargetPath}\"") { UseShellExecute = true });
                return true;
            }
            if (item.Kind == EntryKind.App && File.Exists(item.TargetPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.TargetPath}\"") { UseShellExecute = true });
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool OpenFileOrFolder(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool LaunchExecutable(string targetPath, string arguments, string workingDir, bool runAsAdmin)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return false;
        }

        string effectiveWorkingDir = !string.IsNullOrWhiteSpace(workingDir) && Directory.Exists(workingDir)
            ? workingDir
            : Path.GetDirectoryName(targetPath) ?? string.Empty;

        var psi = new ProcessStartInfo(targetPath)
        {
            Arguments = arguments,
            WorkingDirectory = effectiveWorkingDir,
            UseShellExecute = true
        };
        if (runAsAdmin)
        {
            psi.Verb = "runas";
        }

        Process.Start(psi);
        return true;
    }

    private static bool LaunchSystemEntry(SystemEntryKind kind)
    {
        string target = kind switch
        {
            SystemEntryKind.ThisPC => "shell:MyComputerFolder",
            SystemEntryKind.RecycleBin => "shell:RecycleBinFolder",
            SystemEntryKind.ControlPanel => "control.exe",
            SystemEntryKind.Settings => "ms-settings:",
            _ => string.Empty
        };

        if (string.IsNullOrEmpty(target))
        {
            return false;
        }

        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        return true;
    }
}
