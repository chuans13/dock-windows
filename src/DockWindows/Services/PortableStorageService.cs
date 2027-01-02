using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using DockWindows.Models;

namespace DockWindows.Services;

public sealed class PortableStorageService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly List<string> _loadWarnings = [];
    private readonly object _warningsLock = new();

    public string DataDirectory { get; }
    public string IconsDirectory { get; }
    public string CatalogPath { get; }
    public string SettingsPath { get; }
    public string CrashLogPath { get; }
    public bool UsedFallbackDirectory { get; private set; }

    public PortableStorageService(string? customDataDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(customDataDirectory))
        {
            DataDirectory = customDataDirectory;
            Directory.CreateDirectory(DataDirectory);
        }
        else
        {
            string preferred = Path.Combine(AppContext.BaseDirectory, "data");
            if (TryEnsureWritableDirectory(preferred))
            {
                DataDirectory = preferred;
            }
            else
            {
                string fallback = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "DockWindows",
                    "data");
                Directory.CreateDirectory(fallback);
                DataDirectory = fallback;
                UsedFallbackDirectory = true;
                AddWarning($"程序目录不可写，已自动将配置目录切换至：{fallback}");
            }
        }

        IconsDirectory = Path.Combine(DataDirectory, "icons");
        CatalogPath = Path.Combine(DataDirectory, "catalog.json");
        SettingsPath = Path.Combine(DataDirectory, "settings.json");
        CrashLogPath = Path.Combine(DataDirectory, "crash.log");

        Directory.CreateDirectory(IconsDirectory);
    }

    public List<string> ConsumeLoadWarnings()
    {
        lock (_warningsLock)
        {
            var copy = _loadWarnings.ToList();
            _loadWarnings.Clear();
            return copy;
        }
    }

    private void AddWarning(string message)
    {
        lock (_warningsLock)
        {
            _loadWarnings.Add(message);
        }
    }

    private static bool TryEnsureWritableDirectory(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, $".write_probe_{Guid.NewGuid():N}");
            using (File.Create(probe))
            {
            }
            File.Delete(probe);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    public CatalogData LoadCatalog()
    {
        if (!File.Exists(CatalogPath))
        {
            var defaults = CatalogData.CreateDefault();
            SaveCatalog(defaults);
            return defaults;
        }

        try
        {
            string json = File.ReadAllText(CatalogPath);
            var data = DeserializeAndMigrateCatalog(json, out bool migrated);
            if (data is null)
            {
                throw new JsonException("catalog.json deserialized to null.");
            }
            if (migrated)
            {
                SaveCatalog(data);
            }
            return data;
        }
        catch
        {
            string? backupPath = BackupCorruptFile(CatalogPath);
            string bakFile = CatalogPath + ".bak";
            if (File.Exists(bakFile))
            {
                try
                {
                    string bakJson = File.ReadAllText(bakFile);
                    var recovered = DeserializeAndMigrateCatalog(bakJson, out _);
                    if (recovered is not null)
                    {
                        SaveCatalog(recovered);
                        AddWarning(backupPath is not null
                            ? $"应用库配置损坏，已备份至 {Path.GetFileName(backupPath)} 并从 .bak 备份恢复。"
                            : "应用库配置损坏，已从 .bak 备份恢复。");
                        return recovered;
                    }
                }
                catch
                {
                    // Fall through to default catalog.
                }
            }

            AddWarning(backupPath is not null
                ? $"应用库配置损坏且无可用备份，已备份原文件至 {Path.GetFileName(backupPath)} 并加载默认库。"
                : "应用库配置损坏且无可用备份，已加载默认库。");
            var fallback = CatalogData.CreateDefault();
            return fallback;
        }
    }

    private static CatalogData? DeserializeAndMigrateCatalog(string json, out bool migrated)
    {
        migrated = false;
        var data = JsonSerializer.Deserialize<CatalogData>(json, JsonOptions);
        if (data is null)
        {
            return null;
        }
        data.Categories ??= [];
        data.Items ??= [];
        if (data.Categories.Count == 0)
        {
            data.Categories = Category.CreateDefaults();
        }

        // Migrate v1 catalogs: move built-in system entries into the dedicated System Hub popup
        if (data.Version < 2)
        {
            var builtInSysIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "sys-thispc", "sys-settings", "sys-recycle", "sys-control"
            };
            foreach (var item in data.Items)
            {
                if (builtInSysIds.Contains(item.Id))
                {
                    item.IsPinnedToDock = false;
                }
            }
            data.Version = 2;
            migrated = true;
        }

        return data;
    }

    public void SaveCatalog(CatalogData catalog)
    {
        AtomicWriteJson(CatalogPath, catalog);
    }

    public AppSettings LoadSettings()
    {
        if (!File.Exists(SettingsPath))
        {
            var defaults = new AppSettings();
            SaveSettings(defaults);
            return defaults;
        }

        try
        {
            string json = File.ReadAllText(SettingsPath);
            var settings = DeserializeAndMigrateSettings(json, out bool migrated);
            if (migrated)
            {
                SaveSettings(settings);
            }
            return settings;
        }
        catch
        {
            string? backupPath = BackupCorruptFile(SettingsPath);
            string bakFile = SettingsPath + ".bak";
            if (File.Exists(bakFile))
            {
                try
                {
                    string bakJson = File.ReadAllText(bakFile);
                    var recovered = DeserializeAndMigrateSettings(bakJson, out _);
                    SaveSettings(recovered);
                    AddWarning(backupPath is not null
                        ? $"设置文件损坏，已备份至 {Path.GetFileName(backupPath)} 并从 .bak 备份恢复。"
                        : "设置文件损坏，已从 .bak 备份恢复。");
                    return recovered;
                }
                catch
                {
                    // Fall through to defaults.
                }
            }

            AddWarning(backupPath is not null
                ? $"设置文件损坏且无可用备份，已备份原文件至 {Path.GetFileName(backupPath)} 并使用默认设置。"
                : "设置文件损坏且无可用备份，已使用默认设置。");
            return new AppSettings();
        }
    }

    private static AppSettings DeserializeAndMigrateSettings(string json, out bool migrated)
    {
        var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions)
            ?? throw new JsonException("settings.json deserialized to null.");
        int parsedVersion = 1;
        bool hasDockDensity = false;
        bool hasDockBarSize = false;
        bool hasDockIconScalePercent = false;
        bool hasStartupMode = false;
        double? legacyPadding = null;
        double? legacySpacing = null;
        double? legacyBarSize = null;
        double? legacyIconSize = null;
        bool? legacyLaunchAtStartup = null;
        using (var doc = JsonDocument.Parse(json))
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("settings.json root must be an object.");
            }
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, "settingsVersion", StringComparison.OrdinalIgnoreCase)
                    && prop.Value.TryGetInt32(out int v))
                {
                    parsedVersion = v;
                }
                else if (string.Equals(prop.Name, "dockDensity", StringComparison.OrdinalIgnoreCase))
                {
                    hasDockDensity = true;
                }
                else if (string.Equals(prop.Name, "dockBarPadding", StringComparison.OrdinalIgnoreCase)
                    && prop.Value.TryGetDouble(out double pad))
                {
                    legacyPadding = pad;
                }
                else if (string.Equals(prop.Name, "dockIconSpacing", StringComparison.OrdinalIgnoreCase)
                    && prop.Value.TryGetDouble(out double sp))
                {
                    legacySpacing = sp;
                }
                else if (string.Equals(prop.Name, "dockBarSize", StringComparison.OrdinalIgnoreCase)
                    && prop.Value.TryGetDouble(out double barSize))
                {
                    hasDockBarSize = true;
                    legacyBarSize = barSize;
                }
                else if (string.Equals(prop.Name, "dockIconSize", StringComparison.OrdinalIgnoreCase)
                    && prop.Value.TryGetDouble(out double iconSize))
                {
                    legacyIconSize = iconSize;
                }
                else if (string.Equals(prop.Name, "dockIconScalePercent", StringComparison.OrdinalIgnoreCase))
                {
                    hasDockIconScalePercent = true;
                }
                else if (string.Equals(prop.Name, "startupMode", StringComparison.OrdinalIgnoreCase))
                {
                    hasStartupMode = true;
                }
                else if (string.Equals(prop.Name, "launchAtStartup", StringComparison.OrdinalIgnoreCase)
                    && (prop.Value.ValueKind == JsonValueKind.True || prop.Value.ValueKind == JsonValueKind.False))
                {
                    legacyLaunchAtStartup = prop.Value.GetBoolean();
                }
            }
        }

        migrated = false;
        if (parsedVersion < 2)
        {
            settings.BackdropStyle = GlassBackdropStyle.Clear;
            if (settings.DockOpacity > 0.25)
            {
                settings.DockOpacity = 0.12;
            }
            if (settings.LaunchpadOpacity > 0.25)
            {
                settings.LaunchpadOpacity = 0.18;
            }
            settings.SettingsVersion = 2;
            migrated = true;
        }
        if (parsedVersion < 4)
        {
            if (!hasDockDensity)
            {
                if (legacyPadding.HasValue || legacySpacing.HasValue)
                {
                    double p = legacyPadding ?? 10;
                    double sp = legacySpacing ?? 8;
                    if (p <= 8.5 && sp <= 5)
                    {
                        settings.DockDensity = DockDensity.Compact;
                    }
                    else if (p >= 13 || sp >= 12)
                    {
                        settings.DockDensity = DockDensity.Comfortable;
                    }
                    else
                    {
                        settings.DockDensity = DockDensity.Standard;
                    }
                }
                else if (legacyBarSize.HasValue)
                {
                    double inferredPad = (legacyBarSize.Value - (legacyIconSize ?? 44)) / 2.0;
                    if (inferredPad <= 8.5)
                    {
                        settings.DockDensity = DockDensity.Compact;
                    }
                    else if (inferredPad >= 13)
                    {
                        settings.DockDensity = DockDensity.Comfortable;
                    }
                    else
                    {
                        settings.DockDensity = DockDensity.Standard;
                    }
                }
            }
            settings.SettingsVersion = 4;
            migrated = true;
        }
        if (parsedVersion < 5)
        {
            if (!hasDockBarSize && legacyIconSize.HasValue)
            {
                double bar = Math.Clamp(Math.Round(legacyIconSize.Value + 20), 44, 108);
                settings.DockBarSize = bar;
                if (!hasDockIconScalePercent)
                {
                    settings.DockIconScalePercent = Math.Clamp(Math.Round(legacyIconSize.Value / bar * 100.0), 45, 84);
                }
            }
            else if (hasDockBarSize && !hasDockIconScalePercent && legacyIconSize.HasValue)
            {
                settings.DockIconScalePercent = Math.Clamp(Math.Round(legacyIconSize.Value / Math.Max(44, settings.DockBarSize) * 100.0), 45, 84);
            }

            if (!hasStartupMode && legacyLaunchAtStartup == true)
            {
                settings.StartupMode = StartupMode.Standard;
            }

            settings.SettingsVersion = 5;
            migrated = true;
        }
        if (parsedVersion < 6)
        {
            settings.SettingsVersion = 6;
            migrated = true;
        }
        settings.Normalize();
        return settings;
    }

    public void SaveSettings(AppSettings settings)
    {
        settings.Normalize();
        AtomicWriteJson(SettingsPath, settings);
    }

    public void AppendCrashLog(string message)
    {
        try
        {
            Directory.CreateDirectory(DataDirectory);
            if (File.Exists(CrashLogPath) && new FileInfo(CrashLogPath).Length >= 1024 * 1024)
            {
                string rotated = CrashLogPath + ".1";
                File.Move(CrashLogPath, rotated, overwrite: true);
            }
            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}{new string('-', 60)}{Environment.NewLine}";
            File.AppendAllText(CrashLogPath, entry);
        }
        catch
        {
            // Ignore logging failures during crash shutdown.
        }
    }

    private static string? BackupCorruptFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }
            string stamp = DateTime.Now.ToString("yyyyMMddHHmmss");
            string dest = $"{path}.corrupt-{stamp}";
            if (File.Exists(dest))
            {
                dest = $"{path}.corrupt-{stamp}-{Guid.NewGuid().ToString("N")[..6]}";
            }
            File.Move(path, dest);
            return dest;
        }
        catch
        {
            return null;
        }
    }

    private static void AtomicWriteJson<T>(string path, T value)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(fs, value, JsonOptions);
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(path))
            {
                try
                {
                    File.Copy(path, path + ".bak", overwrite: true);
                }
                catch
                {
                    // Best-effort backup; do not block saving new data.
                }
            }

            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Ignore temp cleanup failure.
            }
            throw;
        }
    }
}
