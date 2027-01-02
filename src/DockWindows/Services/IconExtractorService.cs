using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DockWindows.Models;
using DockWindows.Native;

namespace DockWindows.Services;

public sealed class IconExtractorService
{
    private const int DefaultIconPixels = 128;
    private const int MaxPathCacheEntries = 256;
    private const int MaxRunningCacheEntries = 128;

    private readonly string _iconsDirectory;
    private readonly ConcurrentDictionary<string, ImageSource> _memoryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _pathCacheLock = new();
    private readonly LinkedList<string> _pathLruOrder = new();
    private readonly Dictionary<string, (ImageSource Image, LinkedListNode<string> Node)> _pathLruCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _runningCacheLock = new();
    private readonly LinkedList<string> _runningLruOrder = new();
    private readonly Dictionary<string, (ImageSource Image, LinkedListNode<string> Node)> _runningLruCache = new(StringComparer.OrdinalIgnoreCase);

    public IconExtractorService(string iconsDirectory)
    {
        _iconsDirectory = iconsDirectory;
        Directory.CreateDirectory(_iconsDirectory);
    }

    public ImageSource GetIcon(DockItem item)
    {
        string cacheKey = BuildCacheKey(item);
        if (_memoryCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        ImageSource? loaded = null;

        // 1. Custom user / shortcut icon (supports raster images AND exe/dll/ico/lnk/url extraction)
        if (!string.IsNullOrWhiteSpace(item.CustomIconPath))
        {
            var (iconPath, iconIndex) = ParseIconLocation(item.CustomIconPath);
            if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
            {
                string ext = Path.GetExtension(iconPath).ToLowerInvariant();
                if (ext is ".exe" or ".dll" or ".ico")
                {
                    loaded = ExtractPrivateIconBitmap(iconPath, iconIndex, DefaultIconPixels)
                             ?? (ext == ".ico" ? LoadFrozenBitmapFromFile(iconPath) : null)
                             ?? ExtractShellBitmap(iconPath, DefaultIconPixels);
                }
                else if (ext is ".lnk" or ".url")
                {
                    loaded = ExtractShellBitmap(iconPath, DefaultIconPixels);
                }
                else
                {
                    loaded = LoadFrozenBitmapFromFile(iconPath);
                }
            }
        }

        // 2. Disk cache (v2 key forces regeneration of stale Explorer-framed PNGs)
        string cacheFile = Path.Combine(_iconsDirectory, $"{HashKey(cacheKey)}.png");
        if (loaded is null && File.Exists(cacheFile))
        {
            loaded = LoadFrozenBitmapFromFile(cacheFile);
        }

        // 3. Extract via PrivateExtractIcons (sharp full-bleed PE/ICO icons) then Shell fallback
        if (loaded is null)
        {
            if (item.Kind == EntryKind.App && !string.IsNullOrWhiteSpace(item.TargetPath) && File.Exists(item.TargetPath))
            {
                string ext = Path.GetExtension(item.TargetPath).ToLowerInvariant();
                if (ext is ".exe" or ".dll" or ".ico")
                {
                    loaded = ExtractPrivateIconBitmap(item.TargetPath, 0, DefaultIconPixels);
                }
            }

            if (loaded is null)
            {
                string? parsingName = GetParsingNameForIcon(item);
                if (!string.IsNullOrWhiteSpace(parsingName))
                {
                    loaded = ExtractShellBitmap(parsingName, DefaultIconPixels);
                }
            }

            if (loaded is BitmapSource bmp)
            {
                TrySavePng(bmp, cacheFile);
            }
        }

        // 4. Fallback icon
        loaded ??= CreateFallbackIcon(item);
        if (loaded.CanFreeze && !loaded.IsFrozen)
        {
            loaded.Freeze();
        }

        _memoryCache[cacheKey] = loaded;
        return loaded;
    }

    public ImageSource GetIconForRunningApp(nint hWnd, string exePath, string displayName)
    {
        string key = !string.IsNullOrWhiteSpace(exePath)
            ? $"run:{exePath.ToLowerInvariant()}"
            : $"run-hwnd:{hWnd}";

        lock (_runningCacheLock)
        {
            if (_runningLruCache.TryGetValue(key, out var existing))
            {
                _runningLruOrder.Remove(existing.Node);
                _runningLruOrder.AddFirst(existing.Node);
                return existing.Image;
            }
        }

        ImageSource? loaded = null;
        if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
        {
            string ext = Path.GetExtension(exePath).ToLowerInvariant();
            if (ext is ".exe" or ".dll" or ".ico")
            {
                loaded = ExtractPrivateIconBitmap(exePath, 0, DefaultIconPixels);
            }
        }

        loaded ??= ExtractWindowHIcon(hWnd, DefaultIconPixels);

        if (loaded is null && !string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
        {
            loaded = GetIconForFilePath(exePath, DefaultIconPixels);
        }

        loaded ??= CreateFallbackIcon(new DockItem
        {
            Name = displayName,
            Kind = EntryKind.App,
            TargetPath = exePath
        });

        if (loaded.CanFreeze && !loaded.IsFrozen)
        {
            loaded.Freeze();
        }

        lock (_runningCacheLock)
        {
            if (_runningLruCache.TryGetValue(key, out var existing))
            {
                _runningLruOrder.Remove(existing.Node);
                _runningLruOrder.AddFirst(existing.Node);
                _runningLruCache[key] = (loaded, existing.Node);
            }
            else
            {
                while (_runningLruCache.Count >= MaxRunningCacheEntries && _runningLruOrder.Last is { } oldest)
                {
                    _runningLruOrder.RemoveLast();
                    _runningLruCache.Remove(oldest.Value);
                }
                var node = _runningLruOrder.AddFirst(key);
                _runningLruCache[key] = (loaded, node);
            }
        }

        return loaded;
    }

    public ImageSource? GetIconForFilePath(string path, int sizePx = 64)
    {
        string key = $"path:{path}:{sizePx}";
        lock (_pathCacheLock)
        {
            if (_pathLruCache.TryGetValue(key, out var existing))
            {
                _pathLruOrder.Remove(existing.Node);
                _pathLruOrder.AddFirst(existing.Node);
                return existing.Image;
            }
        }

        ImageSource? img = ExtractShellBitmap(path, sizePx);
        if (img is not null)
        {
            if (img.CanFreeze && !img.IsFrozen)
            {
                img.Freeze();
            }

            lock (_pathCacheLock)
            {
                if (_pathLruCache.TryGetValue(key, out var existing))
                {
                    _pathLruOrder.Remove(existing.Node);
                    _pathLruOrder.AddFirst(existing.Node);
                    _pathLruCache[key] = (img, existing.Node);
                }
                else
                {
                    while (_pathLruCache.Count >= MaxPathCacheEntries && _pathLruOrder.Last is { } oldest)
                    {
                        _pathLruOrder.RemoveLast();
                        _pathLruCache.Remove(oldest.Value);
                    }
                    var node = _pathLruOrder.AddFirst(key);
                    _pathLruCache[key] = (img, node);
                }
            }
        }
        return img;
    }

    internal int PathCacheCount
    {
        get
        {
            lock (_pathCacheLock)
            {
                return _pathLruCache.Count;
            }
        }
    }

    internal void SeedPathCacheForTest(string path, int sizePx, ImageSource image)
    {
        string key = $"path:{path}:{sizePx}";
        lock (_pathCacheLock)
        {
            if (_pathLruCache.TryGetValue(key, out var existing))
            {
                _pathLruOrder.Remove(existing.Node);
                _pathLruOrder.AddFirst(existing.Node);
                _pathLruCache[key] = (image, existing.Node);
                return;
            }
            while (_pathLruCache.Count >= MaxPathCacheEntries && _pathLruOrder.Last is { } oldest)
            {
                _pathLruOrder.RemoveLast();
                _pathLruCache.Remove(oldest.Value);
            }
            var node = _pathLruOrder.AddFirst(key);
            _pathLruCache[key] = (image, node);
        }
    }

    public string ImportCustomIcon(string sourceImagePath, string itemId)
    {
        string ext = Path.GetExtension(sourceImagePath);
        if (string.IsNullOrWhiteSpace(ext))
        {
            ext = ".png";
        }
        string destName = $"custom_{itemId}_{DateTime.UtcNow.Ticks}{ext}";
        string destPath = Path.Combine(_iconsDirectory, destName);
        File.Copy(sourceImagePath, destPath, overwrite: true);
        InvalidateItemCache(itemId);
        return destPath;
    }

    public void InvalidateItemCache(string itemId)
    {
        string customNeedle = $"custom_{itemId}_";
        foreach (var key in _memoryCache.Keys
            .Where(k => k.Contains(customNeedle, StringComparison.OrdinalIgnoreCase)
                        || k.Contains($":{itemId}:", StringComparison.OrdinalIgnoreCase))
            .ToList())
        {
            _memoryCache.TryRemove(key, out _);
        }
    }

    public int PruneOrphanDiskCache(IEnumerable<DockItem> activeItems, TimeSpan? minAge = null)
    {
        int deleted = 0;
        try
        {
            if (!Directory.Exists(_iconsDirectory))
            {
                return 0;
            }

            var liveFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string iconsFull = Path.GetFullPath(_iconsDirectory).TrimEnd(Path.DirectorySeparatorChar);

            foreach (var item in activeItems)
            {
                string key = BuildCacheKey(item);
                liveFiles.Add($"{HashKey(key)}.png");

                if (!string.IsNullOrWhiteSpace(item.CustomIconPath))
                {
                    var (iconPath, _) = ParseIconLocation(item.CustomIconPath);
                    if (!string.IsNullOrWhiteSpace(iconPath))
                    {
                        try
                        {
                            string dir = Path.GetFullPath(Path.GetDirectoryName(iconPath) ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar);
                            if (string.Equals(dir, iconsFull, StringComparison.OrdinalIgnoreCase))
                            {
                                liveFiles.Add(Path.GetFileName(iconPath));
                            }
                        }
                        catch
                        {
                            // Ignore invalid custom path.
                        }
                    }
                }
            }

            DateTime cutoffUtc = DateTime.UtcNow - (minAge ?? TimeSpan.FromMinutes(5));
            foreach (string file in Directory.EnumerateFiles(_iconsDirectory))
            {
                string ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext is not (".png" or ".ico" or ".jpg" or ".jpeg" or ".webp" or ".bmp"))
                {
                    continue;
                }

                string name = Path.GetFileName(file);
                if (liveFiles.Contains(name))
                {
                    continue;
                }

                try
                {
                    if (File.GetLastWriteTimeUtc(file) > cutoffUtc)
                    {
                        continue;
                    }
                    File.Delete(file);
                    deleted++;
                }
                catch
                {
                    // Skip locked/in-use files.
                }
            }
        }
        catch
        {
            // Non-fatal maintenance error.
        }
        return deleted;
    }

    public static (string Path, int IconIndex) ParseIconLocation(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (string.Empty, 0);
        }

        string trimmed = raw.Trim().Trim('"');
        int commaIdx = trimmed.LastIndexOf(',');
        if (commaIdx > 0)
        {
            string suffix = trimmed[(commaIdx + 1)..].Trim();
            string prefix = trimmed[..commaIdx].Trim().Trim('"');
            if (int.TryParse(suffix, out int idx) && !string.IsNullOrWhiteSpace(prefix))
            {
                string ext = Path.GetExtension(prefix).ToLowerInvariant();
                if (File.Exists(prefix) || ext is ".exe" or ".dll" or ".ico" or ".icl")
                {
                    return (Environment.ExpandEnvironmentVariables(prefix.Replace('/', '\\')), idx);
                }
            }
        }

        return (Environment.ExpandEnvironmentVariables(trimmed.Replace('/', '\\')), 0);
    }

    public void ClearMemoryCache()
    {
        _memoryCache.Clear();
        lock (_pathCacheLock)
        {
            _pathLruOrder.Clear();
            _pathLruCache.Clear();
        }
        lock (_runningCacheLock)
        {
            _runningLruOrder.Clear();
            _runningLruCache.Clear();
        }
    }

    public static string? GetSystemParsingName(SystemEntryKind kind) => kind switch
    {
        SystemEntryKind.ThisPC => "shell:::{20D04FE0-3AEA-1069-A2D8-08002B30309D}",
        SystemEntryKind.RecycleBin => "shell:::{645FF040-5081-101B-9F08-00AA002F954E}",
        SystemEntryKind.ControlPanel => "shell:::{26EE0668-A00A-44D7-9371-BEB064C98683}",
        SystemEntryKind.Settings => "shell:AppsFolder\\windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel",
        _ => null
    };

    internal static string BuildCacheKey(DockItem item)
    {
        long mtimeTicks = 0;
        string? srcPath = null;
        if (!string.IsNullOrWhiteSpace(item.CustomIconPath))
        {
            var (parsed, _) = ParseIconLocation(item.CustomIconPath);
            srcPath = parsed;
        }
        else if (item.Kind == EntryKind.App && !string.IsNullOrWhiteSpace(item.TargetPath))
        {
            srcPath = item.TargetPath;
        }

        if (!string.IsNullOrWhiteSpace(srcPath))
        {
            try
            {
                if (File.Exists(srcPath))
                {
                    mtimeTicks = File.GetLastWriteTimeUtc(srcPath).Ticks;
                }
            }
            catch
            {
                mtimeTicks = 0;
            }
        }

        return $"item:v3:{item.Kind}:{item.SystemKind}:{item.Aumid}:{item.TargetPath}:{item.CustomIconPath}:{mtimeTicks}";
    }

    private static string? GetParsingNameForIcon(DockItem item) => item.Kind switch
    {
        EntryKind.App => !string.IsNullOrWhiteSpace(item.TargetPath) ? item.TargetPath : null,
        EntryKind.Folder => !string.IsNullOrWhiteSpace(item.TargetPath) ? item.TargetPath : null,
        EntryKind.UwpApp => !string.IsNullOrWhiteSpace(item.Aumid) ? $"shell:AppsFolder\\{item.Aumid}" : null,
        EntryKind.SystemEntry => GetSystemParsingName(item.SystemKind),
        EntryKind.Url => null,
        _ => null
    };

    private static BitmapSource? ExtractWindowHIcon(nint hWnd, int sizePx)
    {
        if (hWnd == 0 || !NativeMethods.IsWindow(hWnd))
        {
            return null;
        }

        nint hIcon = 0;
        if (NativeMethods.SendMessageTimeout(hWnd, NativeMethods.WM_GETICON, NativeMethods.ICON_BIG, 0, NativeMethods.SMTO_ABORTIFHUNG, 60, out nint bigIcon) != 0 && bigIcon != 0)
        {
            hIcon = bigIcon;
        }
        else if (NativeMethods.SendMessageTimeout(hWnd, NativeMethods.WM_GETICON, NativeMethods.ICON_SMALL2, 0, NativeMethods.SMTO_ABORTIFHUNG, 60, out nint small2) != 0 && small2 != 0)
        {
            hIcon = small2;
        }
        else if (NativeMethods.SendMessageTimeout(hWnd, NativeMethods.WM_GETICON, NativeMethods.ICON_SMALL, 0, NativeMethods.SMTO_ABORTIFHUNG, 60, out nint small) != 0 && small != 0)
        {
            hIcon = small;
        }
        else
        {
            hIcon = NativeMethods.GetClassLongPtr(hWnd, NativeMethods.GCLP_HICON);
            if (hIcon == 0)
            {
                hIcon = NativeMethods.GetClassLongPtr(hWnd, NativeMethods.GCLP_HICONSM);
            }
        }

        if (hIcon == 0)
        {
            return null;
        }

        try
        {
            var source = Imaging.CreateBitmapSourceFromHIcon(
                hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromWidthAndHeight(sizePx, sizePx));
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource? ExtractPrivateIconBitmap(string path, int iconIndex, int sizePx)
    {
        try
        {
            var hIcons = new nint[1];
            var ids = new uint[1];
            uint count = NativeMethods.PrivateExtractIcons(path, iconIndex, sizePx, sizePx, hIcons, ids, 1, 0);
            if (count == 0 || hIcons[0] == 0)
            {
                return null;
            }
            try
            {
                var source = Imaging.CreateBitmapSourceFromHIcon(
                    hIcons[0],
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(sizePx, sizePx));
                source.Freeze();
                return source;
            }
            finally
            {
                NativeMethods.DestroyIcon(hIcons[0]);
            }
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource? ExtractShellBitmap(string parsingName, int sizePx)
    {
        try
        {
            int hr = NativeMethods.SHCreateItemFromParsingName(
                parsingName,
                0,
                NativeMethods.IID_IShellItemImageFactory,
                out object ppv);

            if (hr != 0 || ppv is not NativeMethods.IShellItemImageFactory factory)
            {
                return null;
            }

            var size = new NativeMethods.SIZE(sizePx, sizePx);
            hr = factory.GetImage(size, NativeMethods.SIIGBF_ICONONLY | NativeMethods.SIIGBF_BIGGERSIZEOK, out nint hBitmap);
            if (hr != 0 || hBitmap == 0)
            {
                hr = factory.GetImage(size, NativeMethods.SIIGBF_BIGGERSIZEOK, out hBitmap);
                if (hr != 0 || hBitmap == 0)
                {
                    return null;
                }
            }

            try
            {
                var source = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    0,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromWidthAndHeight(sizePx, sizePx));
                source.Freeze();
                return source;
            }
            finally
            {
                NativeMethods.DeleteObject(hBitmap);
            }
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource? LoadFrozenBitmapFromFile(string path, int decodePixelWidth = DefaultIconPixels)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (decodePixelWidth > 0)
            {
                bmp.DecodePixelWidth = decodePixelWidth;
            }
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static void TrySavePng(BitmapSource source, string path)
    {
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var fs = File.Create(path);
            encoder.Save(fs);
        }
        catch
        {
            // Cache write failure is non-fatal.
        }
    }

    private static ImageSource CreateFallbackIcon(DockItem item)
    {
        Color bgColor = item.Kind switch
        {
            EntryKind.Url => Color.FromRgb(59, 130, 246),
            EntryKind.Folder => Color.FromRgb(234, 179, 8),
            EntryKind.UwpApp => Color.FromRgb(99, 102, 241),
            EntryKind.SystemEntry => Color.FromRgb(100, 116, 139),
            _ => Color.FromRgb(71, 85, 105)
        };

        string glyph = item.Kind == EntryKind.Url
            ? "🌐"
            : string.IsNullOrWhiteSpace(item.Name) ? "App" : item.Name.Trim()[..1].ToUpperInvariant();

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var rect = new Rect(6, 6, 116, 116);
            var brush = new LinearGradientBrush(
                Color.FromArgb(240, bgColor.R, bgColor.G, bgColor.B),
                Color.FromArgb(215, (byte)(bgColor.R * 0.65), (byte)(bgColor.G * 0.65), (byte)(bgColor.B * 0.65)),
                new Point(0, 0),
                new Point(1, 1));
            dc.DrawRoundedRectangle(brush, new Pen(new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), 2), rect, 26, 26);

            var formatted = new FormattedText(
                glyph,
                System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                item.Kind == EntryKind.Url ? 48 : 54,
                Brushes.White,
                1.0);

            var textPos = new Point(
                (DefaultIconPixels - formatted.Width) / 2.0,
                (DefaultIconPixels - formatted.Height) / 2.0);
            dc.DrawText(formatted, textPos);
        }

        var rtb = new RenderTargetBitmap(DefaultIconPixels, DefaultIconPixels, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private static string HashKey(string input)
    {
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes)[..20];
    }
}
