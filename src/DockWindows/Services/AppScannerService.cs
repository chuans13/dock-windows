using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using DockWindows.Models;
using DockWindows.Native;
using Microsoft.Win32;

namespace DockWindows.Services;

public enum ScanSourceKind
{
    Desktop,
    StartMenu,
    MicrosoftStore,
    InstalledRegistry,
    ShortcutsUrl
}

public sealed class ScannedAppCandidate
{
    public string Name { get; set; } = string.Empty;
    public EntryKind Kind { get; set; } = EntryKind.App;
    public ScanSourceKind SourceKind { get; set; } = ScanSourceKind.Desktop;
    public string TargetPath { get; set; } = string.Empty;
    public string Arguments { get; set; } = string.Empty;
    public string WorkingDirectory { get; set; } = string.Empty;
    public string Aumid { get; set; } = string.Empty;
    public string CustomIconPath { get; set; } = string.Empty;
    public string SuggestedCategoryId { get; set; } = string.Empty;
    public bool IsSelected { get; set; } = true;
    public string SourceLabel { get; set; } = string.Empty;

    public DockItem ToDockItem() => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Name = Name,
        Kind = Kind,
        TargetPath = TargetPath,
        Arguments = Arguments,
        WorkingDirectory = WorkingDirectory,
        Aumid = Aumid,
        CustomIconPath = CustomIconPath,
        CategoryId = SuggestedCategoryId,
        IsPinnedToDock = false
    };
}

public sealed class AppScannerService
{
    private static readonly string[] IgnoredKeywords =
    [
        "uninstall", "卸载", "remove ", "删除", "修复", "repair", "help", "帮助",
        "readme", "读我", "manual", "手册", "documentation", "文档", "license",
        "release notes", "changelog", "更新日志", "website", "主页", "官网",
        "visit ", "faq", "support", "feedback", "反馈", "report", "crash"
    ];

    private static readonly string[] IgnoredRegistryKeywords =
    [
        "visual c++", "redistributable", "runtime", ".net sdk", ".net desktop", ".net host",
        ".net targeting", "windows sdk", "windows driver", "update for", "security update",
        "hotfix", "kb", "intel(r)", "realtek", "amd chipset", "nvidia physx", "vulkan",
        "openal", "directx", "webview2", "click-to-run", "language pack", "语言包",
        "prerequisites", "bootstrapper", "installer", "setup", "driver package",
        "microsoft edge update", "google update", "node.js", "python launcher", "dbg",
        "diagnostics", "telemetry", "crt ", "winrt", "vs_core", "intellisense"
    ];

    private static readonly (string CategoryId, string[] Keywords)[] CategoryRules =
    [
        ("cat-browser", ["chrome", "edge", "firefox", "brave", "opera", "vivaldi", "safari", "browser", "浏览器", "夸克", "360极速"]),
        ("cat-dev", ["visual studio", "vscode", "code", "rider", "intellij", "pycharm", "webstorm", "clion", "goland", "git", "github", "wezterm", "terminal", "终端", "powershell", "cmd", "docker", "postman", "unity", "tuanjie", "unreal", "godot", "notepad++", "sublime", "cursor", "windsurf", "antigravity", "android studio"]),
        ("cat-game", ["steam", "wegame", "epic", "battle.net", "origin", "ea app", "ubisoft", "gog", "taptap", "米哈游", "原神", "崩坏", "绝区零", "无畏契约", "valorant", "英雄联盟", "league of legends", "cs2", "counter-strike", "aimlabs", "完美世界", "minecraft", "xbox", "riot"]),
        ("cat-social", ["wechat", "微信", "qq", "tim", "telegram", "discord", "slack", "teams", "钉钉", "dingtalk", "飞书", "feishu", "oopz", "yy", "zoom", "meeting", "会议", "skype"]),
        ("cat-media", ["music", "音乐", "网易云", "spotify", "vlc", "potplayer", "mpv", "video", "视频", "bilibili", "哔哩哔哩", "抖音", "douyin", "虎牙", "斗鱼", "twitch", "netflix", "爱奇艺", "腾讯视频", "优酷", "obs"]),
        ("cat-office", ["word", "excel", "powerpoint", "outlook", "onenote", "wps", "office", "pdf", "acrobat", "obsidian", "notion", "typora", "xmind", "有道", "翻译", "deepl", "豆包", "deepseek", "chatgpt", "gpt", "openai", "codex", "claude"]),
        ("cat-create", ["photoshop", "illustrator", "premiere", "after effects", "blender", "figma", "canva", "剪映", "capcut", "davinci", "krita", "gimp", "inkscape", "audacity", "fl studio", "wallpaper", "muse"]),
        ("cat-tools", ["control panel", "控制面板", "settings", "设置", "task manager", "任务管理器", "clash", "v2ray", "surge", "snipaste", "everything", "7-zip", "winrar", "bandizip", "windirstat", "迅雷", "thunder", "百度网盘", "阿里云盘", "夸克网盘", "飞猫云", "repkg", "cc switch", "filee", "magnify", "nvidia", "amd", "logitech", "mchose", "驱动", "输入法"])
    ];

    public static string GetSourceDisplayName(ScanSourceKind source) => source switch
    {
        ScanSourceKind.Desktop => "桌面快捷方式",
        ScanSourceKind.StartMenu => "开始菜单",
        ScanSourceKind.MicrosoftStore => "微软商店 / UWP",
        ScanSourceKind.InstalledRegistry => "已安装程序",
        ScanSourceKind.ShortcutsUrl => "游戏与链接",
        _ => "其他"
    };

    public List<ScannedAppCandidate> ScanInstalledApps(IEnumerable<DockItem> existingItems)
    {
        var results = new List<ScannedAppCandidate>();

        // 1. Desktop shortcuts (default checked)
        var desktopRoots = new (string Path, string Label)[]
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "桌面快捷方式"),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "公共桌面快捷方式")
        };
        results.AddRange(ScanShortcutRoots(desktopRoots, ScanSourceKind.Desktop, defaultSelected: true));
        results.AddRange(ScanDesktopExecutables(desktopRoots));

        // 2. Game / Web .url shortcuts on Desktop & Start Menu (default checked for Desktop games)
        var urlRoots = new (string Path, string Label, bool DefaultSelected)[]
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "桌面游戏/链接", true),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "公共桌面链接", true),
            (Environment.GetFolderPath(Environment.SpecialFolder.Programs), "开始菜单链接", false),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "公共开始菜单链接", false)
        };
        results.AddRange(ScanUrlShortcuts(urlRoots));

        // 3. Start Menu shortcuts (default unchecked so users pick intentionally)
        var startMenuRoots = new (string Path, string Label)[]
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.Programs), "开始菜单"),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "公共开始菜单")
        };
        results.AddRange(ScanShortcutRoots(startMenuRoots, ScanSourceKind.StartMenu, defaultSelected: false));

        // 4. Microsoft Store / UWP Apps via FOLDERID_AppsFolder (fixed [Out] marshaling!)
        results.AddRange(ScanUwpApps());

        // 5. Installed desktop programs from Registry (Uninstall & App Paths)
        results.AddRange(ScanRegistryInstalledApps());

        // Deduplicate respecting source priority order above
        return DeduplicateCandidates(results, existingItems);
    }

    public static bool IsIgnoredShortcutName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return true;
        }
        string lower = name.Trim().ToLowerInvariant();
        if (lower.StartsWith("unins", StringComparison.Ordinal))
        {
            return true;
        }
        return IgnoredKeywords.Any(k => lower.Contains(k, StringComparison.Ordinal));
    }

    public static bool IsIgnoredRegistryApp(string? displayName)
    {
        if (IsIgnoredShortcutName(displayName))
        {
            return true;
        }
        string lower = displayName!.Trim().ToLowerInvariant();
        return IgnoredRegistryKeywords.Any(k => lower.Contains(k, StringComparison.Ordinal));
    }

    public static (string? Url, string? IconFile) ParseInternetShortcutContent(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return (null, null);
        }

        string? url = null;
        string? iconFile = null;
        foreach (string rawLine in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (url is null && line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))
            {
                string val = line[4..].Trim();
                if (!string.IsNullOrWhiteSpace(val))
                {
                    url = val;
                }
            }
            else if (iconFile is null && line.StartsWith("IconFile=", StringComparison.OrdinalIgnoreCase))
            {
                string val = line[9..].Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(val))
                {
                    iconFile = val;
                }
            }
        }
        return (url, iconFile);
    }

    public static string SuggestCategoryId(string name, string targetOrAumid)
    {
        string haystack = $"{name} {targetOrAumid}".ToLowerInvariant();
        foreach (var (categoryId, keywords) in CategoryRules)
        {
            if (keywords.Any(kw => haystack.Contains(kw, StringComparison.Ordinal)))
            {
                return categoryId;
            }
        }
        return string.Empty;
    }

    public static string GetCanonicalItemKey(DockItem item) => item.Kind switch
    {
        EntryKind.UwpApp => string.IsNullOrWhiteSpace(item.Aumid)
            ? string.Empty
            : $"aumid:{item.Aumid.Trim().ToLowerInvariant()}",
        EntryKind.SystemEntry => $"sys:{item.SystemKind}",
        EntryKind.Url => string.IsNullOrWhiteSpace(item.TargetPath)
            ? string.Empty
            : $"url:{NormalizeUrl(item.TargetPath)}",
        EntryKind.Folder => string.IsNullOrWhiteSpace(item.TargetPath)
            ? string.Empty
            : $"folder:{NormalizePath(item.TargetPath)}",
        EntryKind.App => string.IsNullOrWhiteSpace(item.TargetPath)
            ? string.Empty
            : $"app:{NormalizePath(item.TargetPath)}|args:{NormalizeMeaningfulArguments(item.Arguments)}",
        _ => string.Empty
    };

    private static string GetCanonicalCandidateKey(ScannedAppCandidate c) => c.Kind switch
    {
        EntryKind.UwpApp => string.IsNullOrWhiteSpace(c.Aumid)
            ? string.Empty
            : $"aumid:{c.Aumid.Trim().ToLowerInvariant()}",
        EntryKind.Url => string.IsNullOrWhiteSpace(c.TargetPath)
            ? string.Empty
            : $"url:{NormalizeUrl(c.TargetPath)}",
        EntryKind.Folder => string.IsNullOrWhiteSpace(c.TargetPath)
            ? string.Empty
            : $"folder:{NormalizePath(c.TargetPath)}",
        EntryKind.App => string.IsNullOrWhiteSpace(c.TargetPath)
            ? string.Empty
            : $"app:{NormalizePath(c.TargetPath)}|args:{NormalizeMeaningfulArguments(c.Arguments)}",
        _ => string.Empty
    };

    public static DockItem? FindMatchingExistingItem(
        IEnumerable<DockItem> existingItems,
        DockItem candidate,
        string? rawDroppedPath = null)
    {
        string candidateKey = GetCanonicalItemKey(candidate);
        if (!string.IsNullOrEmpty(candidateKey))
        {
            foreach (var item in existingItems)
            {
                if (string.Equals(GetCanonicalItemKey(item), candidateKey, StringComparison.OrdinalIgnoreCase))
                {
                    return item;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(rawDroppedPath))
        {
            string normRaw = NormalizePath(rawDroppedPath);
            foreach (var item in existingItems)
            {
                if (item.Kind is EntryKind.App or EntryKind.Folder
                    && !string.IsNullOrWhiteSpace(item.TargetPath)
                    && string.Equals(NormalizePath(item.TargetPath), normRaw, StringComparison.OrdinalIgnoreCase))
                {
                    return item;
                }
            }
        }

        return null;
    }

    internal static (bool AddedNew, bool PinnedExisting, DockItem TargetItem) MergeDroppedItem(
        IList<DockItem> catalogItems,
        DockItem candidate,
        bool pinToDock,
        ref int nextDockOrder,
        string? rawDroppedPath = null)
    {
        var existing = FindMatchingExistingItem(catalogItems, candidate, rawDroppedPath);
        if (existing is not null)
        {
            if (pinToDock && !existing.IsPinnedToDock)
            {
                existing.IsPinnedToDock = true;
                existing.DockOrder = nextDockOrder++;
                return (false, true, existing);
            }
            return (false, false, existing);
        }

        if (pinToDock)
        {
            candidate.IsPinnedToDock = true;
            candidate.DockOrder = nextDockOrder++;
        }
        catalogItems.Add(candidate);
        return (true, false, candidate);
    }

    internal static void ApplyPinnedInsertionOrder(
        IList<DockItem> catalogItems,
        IReadOnlyList<DockItem> insertedPinnedItems,
        int? insertIndex)
    {
        if (insertedPinnedItems.Count == 0)
        {
            return;
        }

        var insertedIds = new HashSet<string>(insertedPinnedItems.Select(i => i.Id), StringComparer.Ordinal);
        var ordered = catalogItems
            .Where(i => i.IsPinnedToDock && !insertedIds.Contains(i.Id))
            .OrderBy(i => i.DockOrder)
            .ToList();

        int idx = insertIndex.HasValue
            ? Math.Clamp(insertIndex.Value, 0, ordered.Count)
            : ordered.Count;

        for (int i = 0; i < insertedPinnedItems.Count; i++)
        {
            ordered.Insert(idx + i, insertedPinnedItems[i]);
        }

        for (int i = 0; i < ordered.Count; i++)
        {
            ordered[i].DockOrder = i;
        }
    }

    public static List<ScannedAppCandidate> DeduplicateCandidates(
        IEnumerable<ScannedAppCandidate> candidates,
        IEnumerable<DockItem> existingItems)
    {
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in existingItems)
        {
            string existingKey = GetCanonicalItemKey(item);
            if (!string.IsNullOrEmpty(existingKey))
            {
                seenKeys.Add(existingKey);
            }
        }

        var output = new List<ScannedAppCandidate>();
        // Track highest-priority source that claimed a display name (for cross-source dedup of arg-less duplicates)
        var seenNameSource = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var c in candidates.OrderBy(GetSourcePriority))
        {
            string normalizedArgs = c.Kind == EntryKind.App
                ? NormalizeMeaningfulArguments(c.Arguments)
                : string.Empty;

            string key = GetCanonicalCandidateKey(c);

            if (string.IsNullOrWhiteSpace(key) || !seenKeys.Add(key))
            {
                continue;
            }

            string trimmedName = c.Name.Trim();
            int priority = GetSourcePriority(c);

            // Preserve same-name entries that carry distinct meaningful arguments (e.g. Chrome profiles)
            // or distinct targets within the same high-priority source (e.g. Desktop).
            // Only deduplicate by display name across sources when a lower-priority source repeats an arg-less name.
            if (string.IsNullOrEmpty(normalizedArgs) && seenNameSource.TryGetValue(trimmedName, out int existingPriority))
            {
                if (priority > existingPriority)
                {
                    continue;
                }
            }
            else if (!seenNameSource.ContainsKey(trimmedName))
            {
                seenNameSource[trimmedName] = priority;
            }

            output.Add(c);
        }

        return output.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static string NormalizeMeaningfulArguments(string? args)
    {
        if (string.IsNullOrWhiteSpace(args))
        {
            return string.Empty;
        }

        string cleaned = System.Text.RegularExpressions.Regex.Replace(
            args,
            @"(?i)(--source-shortcut-location=\S+|/from=startmenu\b|/fromksolaunch\b)",
            " ");
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s+", " ").Trim();
        return cleaned.ToLowerInvariant();
    }

    private static int GetSourcePriority(ScannedAppCandidate c) => c.SourceKind switch
    {
        ScanSourceKind.Desktop => 0,
        ScanSourceKind.ShortcutsUrl => 1,
        ScanSourceKind.StartMenu => 2,
        ScanSourceKind.MicrosoftStore => 3,
        ScanSourceKind.InstalledRegistry => 4,
        _ => 9
    };

    private static List<ScannedAppCandidate> ScanShortcutRoots(
        IEnumerable<(string Path, string Label)> roots,
        ScanSourceKind sourceKind,
        bool defaultSelected)
    {
        var results = new List<ScannedAppCandidate>();
        foreach (var (root, label) in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            foreach (string lnk in EnumerateFilesSafe(root, "*.lnk"))
            {
                try
                {
                    string name = Path.GetFileNameWithoutExtension(lnk).Trim();
                    if (IsIgnoredShortcutName(name))
                    {
                        continue;
                    }

                    var parsed = ResolveShortcut(lnk);
                    if (parsed is null)
                    {
                        continue;
                    }

                    string ext = Path.GetExtension(parsed.TargetPath).ToLowerInvariant();
                    bool isValidTarget = !string.IsNullOrWhiteSpace(parsed.TargetPath)
                                         && (ext == ".exe" || ext == ".msc" || ext == ".bat" || ext == ".cmd")
                                         && File.Exists(parsed.TargetPath);
                    if (!isValidTarget)
                    {
                        continue;
                    }

                    if (IsIgnoredShortcutName(Path.GetFileNameWithoutExtension(parsed.TargetPath)))
                    {
                        continue;
                    }

                    results.Add(new ScannedAppCandidate
                    {
                        Name = name,
                        Kind = EntryKind.App,
                        SourceKind = sourceKind,
                        TargetPath = parsed.TargetPath,
                        Arguments = parsed.Arguments,
                        WorkingDirectory = parsed.WorkingDirectory,
                        CustomIconPath = parsed.CustomIconPath,
                        SuggestedCategoryId = SuggestCategoryId(name, parsed.TargetPath),
                        SourceLabel = label,
                        IsSelected = defaultSelected
                    });
                }
                catch
                {
                    // Skip broken or inaccessible shortcuts.
                }
            }
        }
        return results;
    }

    private static List<ScannedAppCandidate> ScanDesktopExecutables(
        IEnumerable<(string Path, string Label)> desktopRoots)
    {
        var results = new List<ScannedAppCandidate>();
        foreach (var (root, _) in desktopRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            string[] exeFiles;
            try
            {
                exeFiles = Directory.GetFiles(root, "*.exe", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                continue;
            }

            foreach (string exe in exeFiles)
            {
                try
                {
                    var attrs = File.GetAttributes(exe);
                    if ((attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                    {
                        continue;
                    }

                    string name = Path.GetFileNameWithoutExtension(exe).Trim();
                    if (IsIgnoredShortcutName(name) || IsIgnoredRegistryApp(name))
                    {
                        continue;
                    }

                    results.Add(new ScannedAppCandidate
                    {
                        Name = name,
                        Kind = EntryKind.App,
                        SourceKind = ScanSourceKind.Desktop,
                        TargetPath = exe,
                        WorkingDirectory = Path.GetDirectoryName(exe) ?? string.Empty,
                        SuggestedCategoryId = SuggestCategoryId(name, exe),
                        SourceLabel = "桌面程序",
                        IsSelected = true
                    });
                }
                catch
                {
                    // Skip inaccessible executables.
                }
            }
        }
        return results;
    }

    private static List<ScannedAppCandidate> ScanUrlShortcuts(
        IEnumerable<(string Path, string Label, bool DefaultSelected)> roots)
    {
        var results = new List<ScannedAppCandidate>();
        foreach (var (root, label, defaultSelected) in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            foreach (string urlFile in EnumerateFilesSafe(root, "*.url"))
            {
                try
                {
                    string name = Path.GetFileNameWithoutExtension(urlFile).Trim();
                    if (IsIgnoredShortcutName(name))
                    {
                        continue;
                    }

                    string content = File.ReadAllText(urlFile);
                    var (url, iconFile) = ParseInternetShortcutContent(content);
                    if (string.IsNullOrWhiteSpace(url))
                    {
                        continue;
                    }

                    string resolvedIcon = !string.IsNullOrWhiteSpace(iconFile) && File.Exists(iconFile)
                        ? iconFile
                        : string.Empty;

                    results.Add(new ScannedAppCandidate
                    {
                        Name = name,
                        Kind = EntryKind.Url,
                        SourceKind = ScanSourceKind.ShortcutsUrl,
                        TargetPath = url,
                        CustomIconPath = resolvedIcon,
                        SuggestedCategoryId = SuggestCategoryId(name, $"{url} {resolvedIcon}"),
                        SourceLabel = label,
                        IsSelected = defaultSelected
                    });
                }
                catch
                {
                    // Skip unreadable .url files.
                }
            }
        }
        return results;
    }

    private static List<ScannedAppCandidate> ScanRegistryInstalledApps()
    {
        var list = new List<ScannedAppCandidate>();

        // 1. Uninstall keys
        var uninstallRoots = new (RegistryKey Hive, string SubKey)[]
        {
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")
        };

        foreach (var (hive, subKeyPath) in uninstallRoots)
        {
            try
            {
                using var root = hive.OpenSubKey(subKeyPath, writable: false);
                if (root is null)
                {
                    continue;
                }

                foreach (string name in root.GetSubKeyNames())
                {
                    try
                    {
                        using var appKey = root.OpenSubKey(name, writable: false);
                        if (appKey is null)
                        {
                            continue;
                        }

                        if (appKey.GetValue("SystemComponent") is int sys && sys == 1)
                        {
                            continue;
                        }

                        string? displayName = appKey.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(displayName) || IsIgnoredRegistryApp(displayName))
                        {
                            continue;
                        }

                        string? exePath = ExtractExePath(appKey.GetValue("DisplayIcon") as string);
                        if (string.IsNullOrWhiteSpace(exePath))
                        {
                            continue;
                        }

                        if (IsIgnoredShortcutName(Path.GetFileNameWithoutExtension(exePath)))
                        {
                            continue;
                        }

                        list.Add(new ScannedAppCandidate
                        {
                            Name = displayName.Trim(),
                            Kind = EntryKind.App,
                            SourceKind = ScanSourceKind.InstalledRegistry,
                            TargetPath = exePath,
                            WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
                            SuggestedCategoryId = SuggestCategoryId(displayName, exePath),
                            SourceLabel = "已安装程序",
                            IsSelected = false
                        });
                    }
                    catch
                    {
                        // Skip individual malformed registry entry.
                    }
                }
            }
            catch
            {
                // Skip inaccessible registry hive/key.
            }
        }

        // 2. App Paths
        var appPathsRoots = new (RegistryKey Hive, string SubKey)[]
        {
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths"),
            (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths")
        };

        foreach (var (hive, subKeyPath) in appPathsRoots)
        {
            try
            {
                using var root = hive.OpenSubKey(subKeyPath, writable: false);
                if (root is null)
                {
                    continue;
                }

                foreach (string exeKeyName in root.GetSubKeyNames())
                {
                    try
                    {
                        using var entry = root.OpenSubKey(exeKeyName, writable: false);
                        string? raw = entry?.GetValue(null) as string;
                        string? exePath = ExtractExePath(raw);
                        if (string.IsNullOrWhiteSpace(exePath))
                        {
                            continue;
                        }

                        string friendlyName = Path.GetFileNameWithoutExtension(exeKeyName).Trim();
                        if (string.IsNullOrWhiteSpace(friendlyName) || IsIgnoredRegistryApp(friendlyName))
                        {
                            continue;
                        }

                        list.Add(new ScannedAppCandidate
                        {
                            Name = friendlyName,
                            Kind = EntryKind.App,
                            SourceKind = ScanSourceKind.InstalledRegistry,
                            TargetPath = exePath,
                            WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
                            SuggestedCategoryId = SuggestCategoryId(friendlyName, exePath),
                            SourceLabel = "已安装程序",
                            IsSelected = false
                        });
                    }
                    catch
                    {
                        // Skip malformed App Paths entry.
                    }
                }
            }
            catch
            {
                // Skip inaccessible App Paths key.
            }
        }

        return list;
    }

    private static string? ExtractExePath(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return null;
        }

        string candidate = rawValue.Trim();
        int commaIdx = candidate.IndexOf(',');
        if (commaIdx > 0)
        {
            candidate = candidate[..commaIdx].Trim();
        }
        candidate = candidate.Trim('"');
        candidate = Environment.ExpandEnvironmentVariables(candidate);

        if (candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(candidate))
        {
            return candidate;
        }
        return null;
    }

    private sealed record ShortcutInfo(string TargetPath, string Arguments, string WorkingDirectory, string CustomIconPath);

    public static DockItem? CreateItemFromDroppedPath(string path)
    {
        if (Directory.Exists(path))
        {
            string folderName = new DirectoryInfo(path).Name;
            return new DockItem
            {
                Name = string.IsNullOrWhiteSpace(folderName) ? path : folderName,
                Kind = EntryKind.Folder,
                TargetPath = path
            };
        }

        if (!File.Exists(path))
        {
            return null;
        }

        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".url")
        {
            try
            {
                var (url, iconFile) = ParseInternetShortcutContent(File.ReadAllText(path));
                if (!string.IsNullOrWhiteSpace(url))
                {
                    string name = Path.GetFileNameWithoutExtension(path);
                    return new DockItem
                    {
                        Name = name,
                        Kind = EntryKind.Url,
                        TargetPath = url,
                        CustomIconPath = !string.IsNullOrWhiteSpace(iconFile) && File.Exists(iconFile) ? iconFile : string.Empty,
                        CategoryId = SuggestCategoryId(name, url)
                    };
                }
            }
            catch
            {
                // Fall through to default file handling.
            }
        }

        if (ext == ".lnk")
        {
            var info = ResolveShortcut(path);
            string name = Path.GetFileNameWithoutExtension(path);
            if (info is not null && Directory.Exists(info.TargetPath))
            {
                return new DockItem
                {
                    Name = name,
                    Kind = EntryKind.Folder,
                    TargetPath = info.TargetPath
                };
            }
            if (info is not null && !string.IsNullOrWhiteSpace(info.TargetPath))
            {
                return new DockItem
                {
                    Name = name,
                    Kind = EntryKind.App,
                    TargetPath = info.TargetPath,
                    Arguments = info.Arguments,
                    WorkingDirectory = info.WorkingDirectory,
                    CustomIconPath = info.CustomIconPath,
                    CategoryId = SuggestCategoryId(name, info.TargetPath)
                };
            }
        }

        string fileName = Path.GetFileNameWithoutExtension(path);
        return new DockItem
        {
            Name = string.IsNullOrWhiteSpace(fileName) ? Path.GetFileName(path) : fileName,
            Kind = EntryKind.App,
            TargetPath = path,
            WorkingDirectory = Path.GetDirectoryName(path) ?? string.Empty,
            CategoryId = SuggestCategoryId(fileName, path)
        };
    }

    private static ShortcutInfo? ResolveShortcut(string lnkPath)
    {
        try
        {
            var type = Type.GetTypeFromCLSID(NativeMethods.CLSID_ShellLink);
            if (type is null)
            {
                return null;
            }
            object? obj = Activator.CreateInstance(type);
            if (obj is not NativeMethods.IShellLinkW link || obj is not NativeMethods.IPersistFile persistFile)
            {
                return null;
            }

            try
            {
                persistFile.Load(lnkPath, 0);
                var targetSb = new StringBuilder(1024);
                link.GetPath(targetSb, targetSb.Capacity, 0, 0);
                var argsSb = new StringBuilder(1024);
                link.GetArguments(argsSb, argsSb.Capacity);
                var dirSb = new StringBuilder(1024);
                link.GetWorkingDirectory(dirSb, dirSb.Capacity);
                var iconSb = new StringBuilder(1024);
                link.GetIconLocation(iconSb, iconSb.Capacity, out int iconIndex);

                string target = Environment.ExpandEnvironmentVariables(targetSb.ToString().Trim());
                string workDir = Environment.ExpandEnvironmentVariables(dirSb.ToString().Trim());
                string rawIcon = Environment.ExpandEnvironmentVariables(iconSb.ToString().Trim().Trim('"').Replace('/', '\\'));

                string customIcon = string.Empty;
                if (!string.IsNullOrWhiteSpace(rawIcon))
                {
                    string resolvedIcon = rawIcon;
                    if (!Path.IsPathRooted(resolvedIcon))
                    {
                        string? lnkDir = Path.GetDirectoryName(lnkPath);
                        string candidate1 = !string.IsNullOrWhiteSpace(workDir) ? Path.Combine(workDir, resolvedIcon) : string.Empty;
                        string candidate2 = !string.IsNullOrWhiteSpace(lnkDir) ? Path.Combine(lnkDir, resolvedIcon) : string.Empty;
                        if (!string.IsNullOrEmpty(candidate1) && File.Exists(candidate1))
                        {
                            resolvedIcon = candidate1;
                        }
                        else if (!string.IsNullOrEmpty(candidate2) && File.Exists(candidate2))
                        {
                            resolvedIcon = candidate2;
                        }
                    }

                    if (File.Exists(resolvedIcon)
                        && (iconIndex != 0 || !string.Equals(NormalizePath(resolvedIcon), NormalizePath(target), StringComparison.OrdinalIgnoreCase)))
                    {
                        customIcon = iconIndex == 0 ? resolvedIcon : $"{resolvedIcon},{iconIndex}";
                    }
                }

                return new ShortcutInfo(target, argsSb.ToString().Trim(), workDir, customIcon);
            }
            finally
            {
                Marshal.ReleaseComObject(obj);
            }
        }
        catch
        {
            return null;
        }
    }

    private static List<ScannedAppCandidate> ScanUwpApps()
    {
        var list = new List<ScannedAppCandidate>();
        try
        {
            object? folderObj = null;
            int hr = NativeMethods.SHGetKnownFolderItem(
                NativeMethods.FOLDERID_AppsFolder,
                0,
                0,
                NativeMethods.IID_IShellItem,
                out folderObj);

            if (hr != 0 || folderObj is null)
            {
                hr = NativeMethods.SHCreateItemFromParsingName(
                    "shell:AppsFolder",
                    0,
                    NativeMethods.IID_IShellItem,
                    out folderObj);
            }

            if (hr != 0 || folderObj is not NativeMethods.IShellItem appsFolder)
            {
                return list;
            }

            try
            {
                hr = appsFolder.BindToHandler(
                    0,
                    NativeMethods.BHID_EnumItems,
                    NativeMethods.IID_IEnumShellItems,
                    out object enumObj);

                if (hr != 0 || enumObj is not NativeMethods.IEnumShellItems enumerator)
                {
                    return list;
                }

                try
                {
                    var items = new NativeMethods.IShellItem[1];
                    while (enumerator.Next(1, items, out uint fetched) == 0 && fetched == 1)
                    {
                        var child = items[0];
                        if (child is null)
                        {
                            continue;
                        }
                        try
                        {
                            string? displayName = GetDisplayName(child, NativeMethods.SIGDN_NORMALDISPLAY);
                            string? parsingName = GetDisplayName(child, NativeMethods.SIGDN_PARENTRELATIVEPARSING);

                            // UWP / MSIX entries contain '!' in their AUMID (PackageFamilyName!AppId)
                            if (string.IsNullOrWhiteSpace(displayName)
                                || string.IsNullOrWhiteSpace(parsingName)
                                || !parsingName.Contains('!', StringComparison.Ordinal))
                            {
                                continue;
                            }

                            if (IsIgnoredShortcutName(displayName))
                            {
                                continue;
                            }

                            // Skip internal system hosts that clutter launchpad
                            if (parsingName.StartsWith("Microsoft.Windows.ShellExperienceHost", StringComparison.OrdinalIgnoreCase)
                                || parsingName.StartsWith("Microsoft.Windows.StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase)
                                || parsingName.StartsWith("Microsoft.LockApp", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            list.Add(new ScannedAppCandidate
                            {
                                Name = displayName.Trim(),
                                Kind = EntryKind.UwpApp,
                                SourceKind = ScanSourceKind.MicrosoftStore,
                                Aumid = parsingName.Trim(),
                                SuggestedCategoryId = SuggestCategoryId(displayName, parsingName),
                                SourceLabel = "微软商店 / UWP",
                                IsSelected = false // Default unchecked so users pick the UWP apps they actually want
                            });
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(child);
                            items[0] = null!;
                        }
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(enumerator);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(appsFolder);
            }
        }
        catch
        {
            // Ignore shell enumeration failures on restricted systems.
        }
        return list;
    }

    private static string? GetDisplayName(NativeMethods.IShellItem item, uint sigdn)
    {
        if (item.GetDisplayName(sigdn, out nint ptr) != 0 || ptr == 0)
        {
            return null;
        }
        try
        {
            return Marshal.PtrToStringUni(ptr);
        }
        finally
        {
            Marshal.FreeCoTaskMem(ptr);
        }
    }

    private static IEnumerable<string> EnumerateFilesSafe(string root, string pattern, int maxDepth = 6)
    {
        var dirs = new Stack<(string Path, int Depth)>();
        dirs.Push((root, 0));
        while (dirs.Count > 0)
        {
            var (current, depth) = dirs.Pop();
            string[] files = [];
            try
            {
                files = Directory.GetFiles(current, pattern);
            }
            catch
            {
                // Skip inaccessible folders.
            }

            foreach (string f in files)
            {
                yield return f;
            }

            if (depth >= maxDepth)
            {
                continue;
            }

            string[] subDirs = [];
            try
            {
                subDirs = Directory.GetDirectories(current);
            }
            catch
            {
                // Skip inaccessible subfolders.
            }

            foreach (string d in subDirs)
            {
                try
                {
                    if (File.GetAttributes(d).HasFlag(FileAttributes.ReparsePoint))
                    {
                        continue;
                    }
                }
                catch
                {
                    continue;
                }
                dirs.Push((d, depth + 1));
            }
        }
    }

    private static string NormalizeUrl(string url) => url.Trim().TrimEnd('/').ToLowerInvariant();

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path.Trim()).TrimEnd('\\').ToLowerInvariant();
        }
        catch
        {
            return path.Trim().ToLowerInvariant();
        }
    }
}
