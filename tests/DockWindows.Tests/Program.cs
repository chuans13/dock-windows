using System.IO;
using System.Windows;
using DockWindows.Models;
using DockWindows.Native;
using DockWindows.Services;

namespace DockWindows.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;
    private static bool _runLiveLocal;

    [STAThread]
    private static int Main(string[] args)
    {
        _runLiveLocal = args.Any(a => string.Equals(a, "--live-local", StringComparison.OrdinalIgnoreCase));
        Console.WriteLine($"Running DockWindows unit tests{(_runLiveLocal ? " (incl. --live-local)" : "")}...");

        Run("Storage: default creation, save and reload", TestStorageRoundTrip);
        Run("Storage: v1 settings migrates to Clear glass defaults", TestSettingsV1Migration);
        Run("Storage: v1 catalog migrates system entries off Dock", TestStorageV1Migration);
        Run("Storage: corrupt JSON falls back cleanly", TestStorageCorruptFallback);
        Run("Scanner: ignored shortcut names filtered", TestIgnoredShortcutNames);
        Run("Scanner: category keyword suggestions", TestCategorySuggestions);
        Run("Scanner: deduplication against existing and duplicates", TestDeduplication);
        Run("Scanner: .url parsing and registry filtering", TestUrlAndRegistryHelpers);
        Run("Scanner: live UWP scan finds Store apps incl. gpt/muse", TestLiveUwpScan);
        Run("Settings: Dock bar lock, icon fill %, density, and v2/v3/v4->v5 migration", TestDockSizeDensityAndMigration);
        Run("Startup & Scan: task XML, icon location, meaningful args, and alias search", TestStartupTaskXmlAndIconLocationHelpers);
        Run("Pinyin: full, initials, partial, polyphones, GB2312 boundaries, mixed", TestPinyinSearch);
        Run("Hotkey: valid parse & format", TestHotkeyValidParse);
        Run("Hotkey: invalid inputs rejected", TestHotkeyInvalidRejected);
        Run("Monitor: four-edge dock placement", TestDockPlacement);
        Run("Occlusion: rect overlap & edge cursor detection", TestOcclusionPureHelpers);
        Run("Glass: all three backdrop modes respond to opacity", TestOverlayBrushOpacity);
        Run("BatchScan: CandidateVm notifies on selection toggle", TestCandidateVmNotify);
        Run("Undo: snapshot push and multi-step pop", TestUndoService);
        Run("Assets: DockWindows.ico contains valid multi-res frames", TestAppIconAssetValid);
        Run("Update: version parse, release JSON, staging, script, settings", TestUpdateServiceHelpers);
        Run("Launcher: Dock click-again-to-minimize decision matrix", TestDockToggleClickDecision);
        Run("Icons: shared key dedup, orphan prune, bounded path LRU", TestIconCacheOptimization);
        Run("Glass: Win10 backdrop fallback and corner flattening", TestWin10GlassCompatibility);
        Run("Scanner: dropped .lnk/.url deduplicate against catalog", TestDroppedShortcutDeduplication);
        Run("SystemHub: second click toggle guard suppresses reopen", TestSystemHubToggleGuard);
        Run("AutoHideTaskbar: fullscreen, taskbar geometry, avoidance & edge corridor", TestAutoHideTaskbarAndFullscreenFixes);
        Run("TaskbarToggle & DockShape: state flags, settings, backdrop routing", TestTaskbarAutoHideStateAndDockShapeSettings);
        Run("DockDragDrop: insertion slot, reorder target & pinned insertion order", TestDockDragReorderAndDropInsertion);
        Run("Launcher: foreground tracker, neutral class fallback & Z-order filter", TestDockAppToggleMinimizeRobustness);
        Run("Settings: v5 -> v6 migration & effective taskbar flags", TestSettingsV6MigrationAndFlags);
        Run("TaskbarVisibility: monitor rect matching & guard state machine", TestTaskbarVisibilityGuard);
        Run("RunningAppTracker: taskbar window eligibility & app grouping", TestRunningAppEligibilityAndGrouping);
        Run("WindowPreview: DWM thumbnail aspect-fit destination rect", TestThumbnailDestRectFit);
        Run("Native: SendInput INPUT struct size matches platform ABI", TestSendInputStructSize);
        Run("SystemStatus: clock formatting, volume clamp & audio labels", TestSystemStatusHelpers);
        Run("TrayProxy: shell chrome button filtering & catalog icon matching", TestTrayProxyHelpers);
        Run("TaskbarVisibility: shell action grace period evaluation", TestTaskbarGracePeriod);
        Run("ShellTrayHost: SHELLTRAYDATA 32/64-bit parsing & v3/v4 callback args", TestShellTrayHostParsing);
        Run("Occlusion: AlwaysAutoHide hides on empty desktop & blocks edge reveal in fullscreen", TestAlwaysAutoHideBehavior);
        Run("StartMenu: shell flyout classifiers & lift-above-dock rect math", TestStartMenuToggleAndLiftMath);
        Run("DockPopup: anchor merges button axis with dock outer edge", TestPopupAnchorMerge);
        Run("Launchpad: opacity/icon size persistence & SettingsWindow sync merge", TestLaunchpadSettingsPersistenceAndSync);

        Console.WriteLine($"\nSummary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"  [PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"  [FAIL] {name} -> {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void AssertEqual<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"{message}: expected '{expected}', got '{actual}'");
        }
    }

    private static void WithTempDir(Action<string> action)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"dockwindows_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            action(dir);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private static void TestStorageRoundTrip()
    {
        WithTempDir(dir =>
        {
            var storage = new PortableStorageService(dir);
            var catalog = storage.LoadCatalog();
            Assert(catalog.Categories.Count >= 4, "Default categories missing");
            Assert(catalog.Items.Count >= 3, "Default system items missing");

            catalog.Items.Add(new DockItem
            {
                Id = "custom-1",
                Name = "TestApp",
                Kind = EntryKind.Url,
                TargetPath = "https://example.com",
                IsPinnedToDock = true,
                DockOrder = 9
            });
            storage.SaveCatalog(catalog);

            var reloaded = storage.LoadCatalog();
            Assert(reloaded.Items.Any(i => i.Id == "custom-1" && i.Name == "TestApp"), "Saved item not reloaded");

            // Default backdrop must be Clear (zero-blur transparent glass)
            AssertEqual(GlassBackdropStyle.Clear, new AppSettings().BackdropStyle, "Default BackdropStyle should be Clear");

            var settings = storage.LoadSettings();
            settings.DockEdge = DockEdge.Top;
            settings.DockOpacity = 5.0; // should clamp to 0.90
            storage.SaveSettings(settings);

            var reloadedSettings = storage.LoadSettings();
            AssertEqual(DockEdge.Top, reloadedSettings.DockEdge, "DockEdge mismatch");
            Assert(Math.Abs(reloadedSettings.DockOpacity - 0.90) < 0.001, "DockOpacity clamping failed");

            // Pure glass 0% opacity and backdrop style persistence
            settings.DockOpacity = 0.0;
            settings.LaunchpadOpacity = 0.0;
            settings.BackdropStyle = GlassBackdropStyle.Blur;
            storage.SaveSettings(settings);

            var pureGlass = storage.LoadSettings();
            Assert(Math.Abs(pureGlass.DockOpacity) < 0.0001, "DockOpacity 0% should be preserved");
            Assert(Math.Abs(pureGlass.LaunchpadOpacity) < 0.0001, "LaunchpadOpacity 0% should be preserved");
            AssertEqual(GlassBackdropStyle.Blur, pureGlass.BackdropStyle, "BackdropStyle mismatch");
        });
    }

    private static void TestStorageV1Migration()
    {
        WithTempDir(dir =>
        {
            var storage = new PortableStorageService(dir);
            string v1Json = """
            {
              "version": 1,
              "categories": [{ "id": "cat-tools", "name": "系统工具", "order": 0 }],
              "items": [
                { "id": "sys-thispc", "name": "此电脑", "kind": "SystemEntry", "systemKind": "ThisPC", "isPinnedToDock": true, "dockOrder": 0 },
                { "id": "sys-settings", "name": "系统设置", "kind": "SystemEntry", "systemKind": "Settings", "isPinnedToDock": true, "dockOrder": 1 },
                { "id": "sys-recycle", "name": "回收站", "kind": "SystemEntry", "systemKind": "RecycleBin", "isPinnedToDock": true, "dockOrder": 2 },
                { "id": "user-app", "name": "MyApp", "kind": "App", "targetPath": "C:\\app.exe", "isPinnedToDock": true, "dockOrder": 3 }
              ]
            }
            """;
            File.WriteAllText(storage.CatalogPath, v1Json);

            var migrated = storage.LoadCatalog();
            AssertEqual(2, migrated.Version, "Catalog should migrate to version 2");
            Assert(!migrated.Items.First(i => i.Id == "sys-thispc").IsPinnedToDock, "sys-thispc should be unpinned");
            Assert(!migrated.Items.First(i => i.Id == "sys-settings").IsPinnedToDock, "sys-settings should be unpinned");
            Assert(!migrated.Items.First(i => i.Id == "sys-recycle").IsPinnedToDock, "sys-recycle should be unpinned");
            Assert(migrated.Items.First(i => i.Id == "user-app").IsPinnedToDock, "User pinned app must stay pinned");
        });
    }

    private static void TestSettingsV1Migration()
    {
        WithTempDir(dir =>
        {
            var storage = new PortableStorageService(dir);
            string v1Settings = """
            {
              "dockEdge": "Bottom",
              "backdropStyle": "Acrylic",
              "dockOpacity": 0.32,
              "launchpadOpacity": 0.30
            }
            """;
            File.WriteAllText(storage.SettingsPath, v1Settings);

            var migrated = storage.LoadSettings();
            AssertEqual(6, migrated.SettingsVersion, "SettingsVersion should migrate through v2/v3/v4/v5 to 6");
            AssertEqual(GlassBackdropStyle.Clear, migrated.BackdropStyle, "Legacy settings should migrate to Clear");
            Assert(Math.Abs(migrated.DockOpacity - 0.12) < 0.001, "Legacy DockOpacity > 0.25 should migrate to 0.12");
            Assert(Math.Abs(migrated.LaunchpadOpacity - 0.18) < 0.001, "Legacy LaunchpadOpacity > 0.25 should migrate to 0.18");
        });
    }

    private static void TestStorageCorruptFallback()
    {
        WithTempDir(dir =>
        {
            var storage = new PortableStorageService(dir);
            File.WriteAllText(storage.CatalogPath, "{ broken json");
            File.WriteAllText(storage.SettingsPath, "not json at all");

            var catalog = storage.LoadCatalog();
            var settings = storage.LoadSettings();
            Assert(catalog.Categories.Count > 0, "Corrupt catalog fallback failed");
            AssertEqual(DockEdge.Bottom, settings.DockEdge, "Corrupt settings fallback failed");
            Assert(Directory.GetFiles(dir, "catalog.json.corrupt-*").Length == 1, "Corrupt catalog must be preserved as .corrupt-* backup");
            Assert(Directory.GetFiles(dir, "settings.json.corrupt-*").Length == 1, "Corrupt settings must be preserved as .corrupt-* backup");
            Assert(storage.ConsumeLoadWarnings().Count >= 2, "Corrupt load should emit warnings");
        });

        // Verify .bak recovery when primary file is corrupt
        WithTempDir(dir =>
        {
            var storage = new PortableStorageService(dir);
            var cat = CatalogData.CreateDefault();
            cat.Items.Add(new DockItem { Id = "keep-me", Name = "KeepMe", Kind = EntryKind.Url, TargetPath = "https://example.com" });
            storage.SaveCatalog(cat);
            storage.SaveCatalog(cat); // creates .bak
            Assert(File.Exists(storage.CatalogPath + ".bak"), ".bak file should exist after second save");

            File.WriteAllText(storage.CatalogPath, "{ truncated");
            var recovered = storage.LoadCatalog();
            Assert(recovered.Items.Any(i => i.Id == "keep-me"), "Should recover catalog from .bak backup");
            Assert(Directory.GetFiles(dir, "catalog.json.corrupt-*").Length == 1, "Corrupt file should still be preserved");

            var s = new AppSettings { DockBarSize = 80, EdgeMarginPx = 22 };
            storage.SaveSettings(s);
            storage.SaveSettings(s); // creates .bak
            File.WriteAllText(storage.SettingsPath, "broken");
            var recoveredSettings = storage.LoadSettings();
            AssertEqual(80.0, recoveredSettings.DockBarSize, "Should recover settings DockBarSize from .bak");
            AssertEqual(22, recoveredSettings.EdgeMarginPx, "Should recover settings EdgeMarginPx from .bak");
        });
    }

    private static void TestIgnoredShortcutNames()
    {
        Assert(AppScannerService.IsIgnoredShortcutName("Uninstall Foo"), "Should ignore Uninstall");
        Assert(AppScannerService.IsIgnoredShortcutName("卸载 网易云"), "Should ignore 卸载");
        Assert(AppScannerService.IsIgnoredShortcutName("unins000"), "Should ignore unins prefix");
        Assert(AppScannerService.IsIgnoredShortcutName("Readme"), "Should ignore Readme");
        Assert(AppScannerService.IsIgnoredShortcutName("   "), "Should ignore whitespace");
        Assert(!AppScannerService.IsIgnoredShortcutName("Visual Studio Code"), "Should keep VS Code");
        Assert(!AppScannerService.IsIgnoredShortcutName("微信"), "Should keep 微信");
    }

    private static void TestCategorySuggestions()
    {
        AssertEqual("cat-browser", AppScannerService.SuggestCategoryId("Google Chrome", @"C:\chrome.exe"), "Chrome category");
        AssertEqual("cat-dev", AppScannerService.SuggestCategoryId("Visual Studio Code", @"C:\Code.exe"), "VS Code category");
        AssertEqual("cat-game", AppScannerService.SuggestCategoryId("Steam", @"C:\steam.exe"), "Steam category");
        AssertEqual("cat-social", AppScannerService.SuggestCategoryId("微信", @"C:\WeChat.exe"), "WeChat category");
        AssertEqual(string.Empty, AppScannerService.SuggestCategoryId("MysteryTool", @"C:\foo.exe"), "Unknown category should be empty");
    }

    private static void TestDeduplication()
    {
        var existing = new List<DockItem>
        {
            new() { Name = "Chrome", Kind = EntryKind.App, TargetPath = @"C:\Apps\Chrome.exe" },
            new() { Name = "Calc", Kind = EntryKind.UwpApp, Aumid = "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App" }
        };

        var candidates = new List<ScannedAppCandidate>
        {
            new() { Name = "Chrome", Kind = EntryKind.App, TargetPath = @"c:\apps\chrome.exe" },
            new() { Name = "Calc", Kind = EntryKind.UwpApp, Aumid = "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App" },
            new() { Name = "Notepad++", Kind = EntryKind.App, TargetPath = @"C:\Apps\npp.exe" },
            new() { Name = "Notepad++", Kind = EntryKind.App, TargetPath = @"C:\Apps\npp.exe" }
        };

        var result = AppScannerService.DeduplicateCandidates(candidates, existing);
        AssertEqual(1, result.Count, "Deduplication count mismatch");
        AssertEqual("Notepad++", result[0].Name, "Unexpected surviving candidate");
    }

    private static void TestUrlAndRegistryHelpers()
    {
        const string sampleUrl = """
        [InternetShortcut]
        URL=steam://rungameid/730
        IconFile=C:\Steam\cs2.exe
        IconIndex=0
        """;
        var (url, iconFile) = AppScannerService.ParseInternetShortcutContent(sampleUrl);
        AssertEqual("steam://rungameid/730", url, "URL parse mismatch");
        AssertEqual(@"C:\Steam\cs2.exe", iconFile, "IconFile parse mismatch");

        Assert(AppScannerService.IsIgnoredRegistryApp("Microsoft Visual C++ 2022 Redistributable (x64)"), "Should ignore VC++ redist");
        Assert(AppScannerService.IsIgnoredRegistryApp("Microsoft .NET SDK 10.0.405"), "Should ignore .NET SDK");
        Assert(AppScannerService.IsIgnoredRegistryApp("Vulkan Runtime Libraries"), "Should ignore Vulkan Runtime");
        Assert(!AppScannerService.IsIgnoredRegistryApp("Obsidian"), "Should keep Obsidian");
        Assert(!AppScannerService.IsIgnoredRegistryApp("Muse"), "Should keep Muse");
    }

    private static void TestLiveUwpScan()
    {
        if (!_runLiveLocal)
        {
            Console.WriteLine("    [SKIP] Machine-specific live scan assertions require --live-local (CI-safe default).");
            return;
        }

        var scanner = new AppScannerService();
        var all = scanner.ScanInstalledApps([]);
        var bySource = all.GroupBy(c => c.SourceKind)
            .OrderBy(g => g.Key)
            .Select(g => $"{g.Key}={g.Count()}");
        Console.WriteLine($"    [INFO] Live scan total={all.Count} ({string.Join(", ", bySource)})");

        int uwpCount = all.Count(c => c.SourceKind == ScanSourceKind.MicrosoftStore);
        Assert(uwpCount > 0, "Expected Microsoft Store/UWP scan to return at least 1 app after fixing [Out] marshaling");

        var gptHits = all.Where(c => c.Name.Contains("gpt", StringComparison.OrdinalIgnoreCase)
                                     || c.Aumid.Contains("openai", StringComparison.OrdinalIgnoreCase)
                                     || c.Aumid.Contains("gpt", StringComparison.OrdinalIgnoreCase)).ToList();
        var museHits = all.Where(c => c.Name.Contains("muse", StringComparison.OrdinalIgnoreCase)
                                      || c.Aumid.Contains("muse", StringComparison.OrdinalIgnoreCase)).ToList();

        Console.WriteLine($"    [INFO] gpt hits: {string.Join(", ", gptHits.Select(x => $"{x.Name} [{x.SourceLabel}]"))}");
        Console.WriteLine($"    [INFO] muse hits: {string.Join(", ", museHits.Select(x => $"{x.Name} [{x.SourceLabel}]"))}");

        Assert(gptHits.Count > 0, "Expected live scan to find ChatGPT/gpt");
        Assert(museHits.Count > 0, "Expected live scan to find Muse");

        Assert(all.Any(c => c.SourceKind == ScanSourceKind.Desktop && c.Name.Contains("Google Chrome", StringComparison.OrdinalIgnoreCase)),
            "Expected live Desktop scan to include Google Chrome");
        Assert(all.Any(c => c.SourceKind == ScanSourceKind.Desktop && c.Name.Contains("Firefox", StringComparison.OrdinalIgnoreCase)),
            "Expected live Desktop scan to include Firefox");
    }

    private static void TestDockSizeDensityAndMigration()
    {
        WithTempDir(dir =>
        {
            var storage = new PortableStorageService(dir);
            var settings = new AppSettings
            {
                DockBarSize = 72,
                DockIconScalePercent = 70,
                DockDensity = DockDensity.Comfortable,
                StartupMode = StartupMode.HighPriority
            };
            storage.SaveSettings(settings);
            var reloaded = storage.LoadSettings();
            AssertEqual(72.0, reloaded.DockBarSize, "DockBarSize mismatch");
            AssertEqual(70.0, reloaded.DockIconScalePercent, "DockIconScalePercent mismatch");
            AssertEqual(DockDensity.Comfortable, reloaded.DockDensity, "DockDensity mismatch");
            AssertEqual(StartupMode.HighPriority, reloaded.StartupMode, "StartupMode mismatch");
            AssertEqual(72.0, reloaded.ComputedDockThickness, "ComputedDockThickness mismatch");

            reloaded.DockBarSize = 200; // clamp to 108
            reloaded.DockIconScalePercent = 10; // clamp to 45
            reloaded.DockDensity = (DockDensity)999; // fallback to Standard
            reloaded.StartupMode = (StartupMode)999; // fallback to Disabled
            storage.SaveSettings(reloaded);
            var clamped = storage.LoadSettings();
            AssertEqual(108.0, clamped.DockBarSize, "DockBarSize upper clamp");
            AssertEqual(45.0, clamped.DockIconScalePercent, "DockIconScalePercent lower clamp");
            AssertEqual(DockDensity.Standard, clamped.DockDensity, "Invalid DockDensity fallback");
            AssertEqual(StartupMode.Disabled, clamped.StartupMode, "Invalid StartupMode fallback");

            // Density ordering — and strictly MUST NOT change bar thickness or icon size
            var compact = AppSettings.GetLayoutMetrics(DockDensity.Compact);
            var standard = AppSettings.GetLayoutMetrics(DockDensity.Standard);
            var comfortable = AppSettings.GetLayoutMetrics(DockDensity.Comfortable);
            Assert(compact.IconSpacing < standard.IconSpacing && standard.IconSpacing < comfortable.IconSpacing, "IconSpacing order");
            Assert(compact.EndPadding < standard.EndPadding && standard.EndPadding < comfortable.EndPadding, "EndPadding order");
            Assert(compact.DividerMargin < standard.DividerMargin && standard.DividerMargin < comfortable.DividerMargin, "DividerMargin order");

            foreach (var density in new[] { DockDensity.Compact, DockDensity.Standard, DockDensity.Comfortable })
            {
                var s = new AppSettings { DockBarSize = 68, DockIconScalePercent = 68, DockDensity = density };
                AssertEqual(68.0, s.ComputedDockThickness, $"Density {density} must NOT alter Dock thickness");
                AssertEqual(46.0, s.ComputedDockIconSize, $"Density {density} must NOT alter Icon size");
            }

            // Icon fill percent scales monotonically without altering bar thickness
            double prevIcon = 0;
            foreach (double pct in new[] { 45.0, 55.0, 68.0, 78.0, 84.0 })
            {
                var s = new AppSettings { DockBarSize = 64, DockIconScalePercent = pct };
                AssertEqual(64.0, s.ComputedDockThickness, $"Scale {pct}% must NOT alter Dock thickness");
                Assert(s.ComputedDockIconSize >= prevIcon, $"Scale {pct}% icon size should not decrease");
                Assert(s.ComputedDockIconSize <= 54.0, $"Scale {pct}% icon size must fit inside bar - 10");
                prevIcon = s.ComputedDockIconSize;
            }

            // v2 -> v5 migration from legacy dockBarSize
            string v2Json = """
            {
              "settingsVersion": 2,
              "dockBarSize": 84,
              "dockIconSize": 44,
              "backdropStyle": "Clear",
              "dockOpacity": 0.12
            }
            """;
            File.WriteAllText(storage.SettingsPath, v2Json);
            var migratedV2 = storage.LoadSettings();
            AssertEqual(6, migratedV2.SettingsVersion, "v2 should migrate to v6");
            AssertEqual(84.0, migratedV2.DockBarSize, "v2 dockBarSize should persist");
            AssertEqual(DockDensity.Comfortable, migratedV2.DockDensity, "v2 dockBarSize=84 & icon=44 should migrate to Comfortable");

            // v3 -> v5 migration from legacy dockBarPadding/dockIconSpacing
            string v3Json = """
            {
              "settingsVersion": 3,
              "dockBarPadding": 8,
              "dockIconSpacing": 4,
              "dockIconSize": 44,
              "backdropStyle": "Clear",
              "dockOpacity": 0.12
            }
            """;
            File.WriteAllText(storage.SettingsPath, v3Json);
            var migratedV3 = storage.LoadSettings();
            AssertEqual(6, migratedV3.SettingsVersion, "v3 should migrate to v6");
            AssertEqual(64.0, migratedV3.DockBarSize, "v3 icon=44 should migrate to bar=64");
            AssertEqual(DockDensity.Compact, migratedV3.DockDensity, "v3 padding=8/spacing=4 should migrate to Compact");

            // v4 -> v5 migration from dockIconSize + launchAtStartup=true
            string v4Json = """
            {
              "settingsVersion": 4,
              "dockIconSize": 50,
              "dockDensity": "Standard",
              "launchAtStartup": true,
              "backdropStyle": "Clear",
              "dockOpacity": 0.12
            }
            """;
            File.WriteAllText(storage.SettingsPath, v4Json);
            var migratedV4 = storage.LoadSettings();
            AssertEqual(6, migratedV4.SettingsVersion, "v4 should migrate to v6");
            AssertEqual(70.0, migratedV4.DockBarSize, "v4 icon=50 should migrate to bar=70");
            AssertEqual(StartupMode.Standard, migratedV4.StartupMode, "v4 launchAtStartup=true should migrate to Standard");
        });
    }

    private static void TestStartupTaskXmlAndIconLocationHelpers()
    {
        string xml = StartupRegistryService.BuildTaskSchedulerXml(@"C:\Apps\A&B\DockWindows.exe", @"C:\Apps\A&B", @"DOMAIN\User<1>");
        Assert(xml.Contains("<LogonTrigger>", StringComparison.Ordinal), "XML should include LogonTrigger");
        Assert(xml.Contains("<RunLevel>LeastPrivilege</RunLevel>", StringComparison.Ordinal), "XML should use LeastPrivilege");
        Assert(!xml.Contains("HighestAvailable", StringComparison.Ordinal), "XML must NOT use HighestAvailable");
        Assert(xml.Contains("<Priority>5</Priority>", StringComparison.Ordinal), "XML should include Priority 5");
        Assert(xml.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>", StringComparison.Ordinal), "XML should disable execution time limit");
        Assert(xml.Contains("--autostart --high-priority", StringComparison.Ordinal), "XML should include autostart flags");
        Assert(xml.Contains("A&amp;B", StringComparison.Ordinal) && xml.Contains("User&lt;1&gt;", StringComparison.Ordinal), "XML should escape special chars");

        var p1 = IconExtractorService.ParseIconLocation(@"C:\a\b.ico");
        AssertEqual(@"C:\a\b.ico", p1.Path, "Plain ico path");
        AssertEqual(0, p1.IconIndex, "Plain ico index");

        var p2 = IconExtractorService.ParseIconLocation(@"C:\a\b.exe,0");
        AssertEqual(@"C:\a\b.exe", p2.Path, "Exe path with index");
        AssertEqual(0, p2.IconIndex, "Exe index 0");

        var p3 = IconExtractorService.ParseIconLocation(@"C:\a\b.dll,-102");
        AssertEqual(@"C:\a\b.dll", p3.Path, "Dll path with negative index");
        AssertEqual(-102, p3.IconIndex, "Dll index -102");

        AssertEqual(string.Empty, AppScannerService.NormalizeMeaningfulArguments("--source-shortcut-location=desktop"), "Telemetry flag stripped");
        AssertEqual(@"--profile-directory=""default""", AppScannerService.NormalizeMeaningfulArguments(@"--profile-directory=""Default"" --source-shortcut-location=desktop"), "Profile arg preserved");
        AssertEqual("--game=hk4e_cn", AppScannerService.NormalizeMeaningfulArguments("--game=hk4e_cn"), "Game arg preserved");

        // Deduplication preserves Chrome + profile shortcut and Launcher + Genshin, while deduping StartMenu duplicate
        var dedupInput = new List<ScannedAppCandidate>
        {
            new() { Name = "Google Chrome", Kind = EntryKind.App, SourceKind = ScanSourceKind.Desktop, TargetPath = @"C:\Chrome\chrome.exe", Arguments = "--source-shortcut-location=desktop" },
            new() { Name = "y - Chrome", Kind = EntryKind.App, SourceKind = ScanSourceKind.Desktop, TargetPath = @"C:\Chrome\chrome.exe", Arguments = @"--profile-directory=""Default"" --source-shortcut-location=desktop" },
            new() { Name = "Google Chrome", Kind = EntryKind.App, SourceKind = ScanSourceKind.StartMenu, TargetPath = @"C:\Chrome\chrome.exe", Arguments = "--source-shortcut-location=start-menu" },
            new() { Name = "原神", Kind = EntryKind.App, SourceKind = ScanSourceKind.Desktop, TargetPath = @"D:\MHY\launcher.exe", Arguments = "--game=hk4e_cn" },
            new() { Name = "米哈游启动器", Kind = EntryKind.App, SourceKind = ScanSourceKind.Desktop, TargetPath = @"D:\MHY\launcher.exe", Arguments = "" }
        };
        var deduped = AppScannerService.DeduplicateCandidates(dedupInput, []);
        AssertEqual(4, deduped.Count, "Deduplication should keep distinct profiles/games and drop StartMenu Chrome dup");

        // Preserve same-name distinct targets in same high-priority source & distinct meaningful args, while dropping lower-priority Registry dup
        var sameNameInput = new List<ScannedAppCandidate>
        {
            new() { Name = "Tool", Kind = EntryKind.App, SourceKind = ScanSourceKind.Desktop, TargetPath = @"C:\A\tool.exe" },
            new() { Name = "Tool", Kind = EntryKind.App, SourceKind = ScanSourceKind.Desktop, TargetPath = @"C:\B\tool.exe" },
            new() { Name = "Tool", Kind = EntryKind.App, SourceKind = ScanSourceKind.InstalledRegistry, TargetPath = @"C:\C\tool.exe" },
            new() { Name = "Tool", Kind = EntryKind.App, SourceKind = ScanSourceKind.StartMenu, TargetPath = @"C:\D\tool.exe", Arguments = "--profile=work" }
        };
        var sameNameDeduped = AppScannerService.DeduplicateCandidates(sameNameInput, []);
        AssertEqual(3, sameNameDeduped.Count, "Should keep same-source distinct targets and distinct-arg entry, drop arg-less Registry dup");
        Assert(!sameNameDeduped.Any(c => c.SourceKind == ScanSourceKind.InstalledRegistry), "Arg-less Registry duplicate should be dropped");

        // Chinese browser aliases
        Assert(PinyinSearchService.MatchesQuery("Google Chrome", "谷歌"), "谷歌 -> Google Chrome");
        Assert(PinyinSearchService.MatchesQuery("Google Chrome", "guge"), "guge -> Google Chrome");
        Assert(PinyinSearchService.MatchesQuery("Firefox", "火狐"), "火狐 -> Firefox");
        Assert(PinyinSearchService.MatchesQuery("Firefox", "huohu"), "huohu -> Firefox");
    }

    private static void TestPinyinSearch()
    {
        // Full Pinyin
        Assert(PinyinSearchService.MatchesQuery("豆包", "doubao"), "doubao -> 豆包");
        Assert(PinyinSearchService.MatchesQuery("抖音", "douyin"), "douyin -> 抖音");
        Assert(PinyinSearchService.MatchesQuery("微信", "weixin"), "weixin -> 微信");
        Assert(PinyinSearchService.MatchesQuery("微信输入法", "weixinshurufa"), "weixinshurufa -> 微信输入法");
        Assert(PinyinSearchService.MatchesQuery("网易云音乐", "wangyiyunyinyue"), "wangyiyunyinyue -> 网易云音乐");
        Assert(PinyinSearchService.MatchesQuery("网易云音乐", "wangyiyunyinle"), "wangyiyunyinle -> 网易云音乐");
        Assert(PinyinSearchService.MatchesQuery("英雄联盟", "yingxionglianmeng"), "yingxionglianmeng -> 英雄联盟");
        Assert(PinyinSearchService.MatchesQuery("原神", "yuanshen"), "yuanshen -> 原神");
        Assert(PinyinSearchService.MatchesQuery("控制面板", "kongzhimianban"), "kongzhimianban -> 控制面板");
        Assert(PinyinSearchService.MatchesQuery("此电脑", "cidiannao"), "cidiannao -> 此电脑");
        Assert(PinyinSearchService.MatchesQuery("回收站", "huishouzhan"), "huishouzhan -> 回收站");

        // Verified GB2312 boundary characters
        Assert(PinyinSearchService.MatchesQuery("凹", "ao"), "ao -> 凹");
        Assert(PinyinSearchService.MatchesQuery("捕", "bu"), "bu -> 捕");
        Assert(PinyinSearchService.MatchesQuery("剖", "pou"), "pou -> 剖");
        Assert(PinyinSearchService.MatchesQuery("苏", "su"), "su -> 苏");
        Assert(PinyinSearchService.MatchesQuery("嗽", "sou"), "sou -> 嗽");

        // Initials
        Assert(PinyinSearchService.MatchesQuery("豆包", "db"), "db -> 豆包");
        Assert(PinyinSearchService.MatchesQuery("抖音", "dy"), "dy -> 抖音");
        Assert(PinyinSearchService.MatchesQuery("微信", "wx"), "wx -> 微信");
        Assert(PinyinSearchService.MatchesQuery("微信输入法", "wxsrf"), "wxsrf -> 微信输入法");
        Assert(PinyinSearchService.MatchesQuery("网易云音乐", "wyyy"), "wyyy -> 网易云音乐");
        Assert(PinyinSearchService.MatchesQuery("网易云音乐", "wyyyl"), "wyyyl -> 网易云音乐");
        Assert(PinyinSearchService.MatchesQuery("原神", "ys"), "ys -> 原神");
        Assert(PinyinSearchService.MatchesQuery("英雄联盟", "yxlm"), "yxlm -> 英雄联盟");
        Assert(PinyinSearchService.MatchesQuery("控制面板", "kzmb"), "kzmb -> 控制面板");

        // Incremental partial typing
        foreach (string partial in new[] { "d", "do", "dou", "doub", "douba", "doubao" })
        {
            Assert(PinyinSearchService.MatchesQuery("豆包", partial), $"partial '{partial}' -> 豆包");
        }

        // Level-2 / mixed Chinese + English
        Assert(PinyinSearchService.MatchesQuery("暴喵AI管家", "baomiao"), "baomiao -> 暴喵AI管家");
        Assert(PinyinSearchService.MatchesQuery("暴喵AI管家", "bmai"), "bmai -> 暴喵AI管家");
        Assert(PinyinSearchService.MatchesQuery("暴喵AI管家", "baomiaoai"), "baomiaoai -> 暴喵AI管家");
        Assert(PinyinSearchService.MatchesQuery("哔哩哔哩", "bilibili"), "bilibili -> 哔哩哔哩");
        Assert(PinyinSearchService.MatchesQuery("哔哩哔哩", "blbl"), "blbl -> 哔哩哔哩");
        Assert(PinyinSearchService.MatchesQuery("豆包", "豆b"), "豆b -> 豆包");
        Assert(PinyinSearchService.MatchesQuery("豆包", "豆bao"), "豆bao -> 豆包");

        // ü (v/u) variants
        Assert(PinyinSearchService.MatchesQuery("绿联云", "lv"), "lv -> 绿联云");
        Assert(PinyinSearchService.MatchesQuery("绿联云", "lu"), "lu -> 绿联云");

        // English passthrough & negative checks
        Assert(PinyinSearchService.MatchesQuery("ChatGPT", "gpt"), "gpt -> ChatGPT");
        Assert(PinyinSearchService.MatchesQuery("Muse", "muse"), "muse -> Muse");
        Assert(!PinyinSearchService.MatchesQuery("豆包", "xyz"), "xyz must not match 豆包");
        Assert(!PinyinSearchService.MatchesQuery("豆包", "weixin"), "weixin must not match 豆包");
        Assert(!PinyinSearchService.MatchesQuery("ChatGPT", "cg"), "cg must not match ChatGPT");
    }

    private static void TestHotkeyValidParse()
    {
        Assert(GlobalHotkeyService.TryParseHotkey("Alt+Space", out uint m1, out uint k1, out _), "Alt+Space should parse");
        AssertEqual(NativeMethods.MOD_ALT, m1, "Alt modifier mismatch");
        Assert(k1 == 0x20, "Space VK should be 0x20");

        Assert(GlobalHotkeyService.TryParseHotkey("Ctrl+Shift+D", out uint m2, out uint k2, out _), "Ctrl+Shift+D should parse");
        AssertEqual(NativeMethods.MOD_CONTROL | NativeMethods.MOD_SHIFT, m2, "Ctrl+Shift modifier mismatch");
        Assert(k2 == 'D', "D VK should match ASCII 'D'");
    }

    private static void TestHotkeyInvalidRejected()
    {
        Assert(!GlobalHotkeyService.TryParseHotkey("", out _, out _, out _), "Empty string must fail");
        Assert(!GlobalHotkeyService.TryParseHotkey("Space", out _, out _, out _), "Missing modifier must fail");
        Assert(!GlobalHotkeyService.TryParseHotkey("Alt+", out _, out _, out _), "Missing main key must fail");
        Assert(!GlobalHotkeyService.TryParseHotkey("Alt+Ctrl+A+B", out _, out _, out _), "Multiple main keys must fail");
    }

    private static void TestDockPlacement()
    {
        var work = new Rect(0, 0, 1920, 1032);
        var dock = new Size(400, 64);

        var bottom = MonitorHelper.ComputeDockPlacement(work, dock, DockEdge.Bottom, 10);
        AssertEqual(760.0, bottom.X, "Bottom X centered");
        AssertEqual(958.0, bottom.Y, "Bottom Y margin");

        var top = MonitorHelper.ComputeDockPlacement(work, dock, DockEdge.Top, 10);
        AssertEqual(760.0, top.X, "Top X centered");
        AssertEqual(10.0, top.Y, "Top Y margin");

        var left = MonitorHelper.ComputeDockPlacement(work, new Size(64, 400), DockEdge.Left, 12);
        AssertEqual(12.0, left.X, "Left X margin");
        AssertEqual(316.0, left.Y, "Left Y centered");

        var right = MonitorHelper.ComputeDockPlacement(work, new Size(64, 400), DockEdge.Right, 12);
        AssertEqual(1844.0, right.X, "Right X margin");
        AssertEqual(316.0, right.Y, "Right Y centered");
    }

    private static void TestOcclusionPureHelpers()
    {
        var dock = new Rect(700, 950, 500, 64);
        Assert(OcclusionMonitorService.RectsOverlap(dock, new Rect(0, 0, 1920, 1032)), "Maximized window overlaps dock");
        Assert(!OcclusionMonitorService.RectsOverlap(dock, new Rect(0, 0, 600, 600)), "Top-left window does not overlap dock");

        var monitor = new Rect(0, 0, 1920, 1080);
        Assert(OcclusionMonitorService.IsCursorAtEdge(new Point(960, 1079), monitor, DockEdge.Bottom, 3), "Cursor at bottom edge");
        Assert(!OcclusionMonitorService.IsCursorAtEdge(new Point(960, 1040), monitor, DockEdge.Bottom, 3), "Cursor away from bottom edge");
        Assert(OcclusionMonitorService.IsCursorAtEdge(new Point(1, 500), monitor, DockEdge.Left, 3), "Cursor at left edge");
        Assert(OcclusionMonitorService.IsCursorAtEdge(new Point(1919, 500), monitor, DockEdge.Right, 3), "Cursor at right edge");
        Assert(OcclusionMonitorService.IsCursorAtEdge(new Point(500, 1), monitor, DockEdge.Top, 3), "Cursor at top edge");

        Assert(!OcclusionMonitorService.ShouldAllowEdgeReveal(isFullscreen: true, isOccluded: true), "Fullscreen games must suppress edge reveal");
        Assert(!OcclusionMonitorService.ShouldAllowEdgeReveal(isFullscreen: true, isOccluded: false), "Fullscreen without overlap must suppress edge reveal");
        Assert(OcclusionMonitorService.ShouldAllowEdgeReveal(isFullscreen: false, isOccluded: true), "Normal occluded window should allow edge reveal");
        Assert(!OcclusionMonitorService.ShouldAllowEdgeReveal(isFullscreen: false, isOccluded: false), "Unoccluded desktop does not need edge reveal");

        // Toggle state machine transitions
        var t1 = OcclusionMonitorService.ComputeToggleTransition(isCurrentlyVisible: true, DockVisibilityMode.Auto, isOccludedOrFullscreen: false);
        AssertEqual((false, DockVisibilityMode.ManualHidden), t1, "Hide on clear desktop must stay ManualHidden");

        var t2 = OcclusionMonitorService.ComputeToggleTransition(isCurrentlyVisible: false, DockVisibilityMode.ManualHidden, isOccludedOrFullscreen: false);
        AssertEqual((true, DockVisibilityMode.Auto), t2, "Restore from ManualHidden on clear desktop returns to Auto");

        var t3 = OcclusionMonitorService.ComputeToggleTransition(isCurrentlyVisible: false, DockVisibilityMode.Auto, isOccludedOrFullscreen: true);
        AssertEqual((true, DockVisibilityMode.ManualRevealed), t3, "Reveal under occlusion enters ManualRevealed");

        var t4 = OcclusionMonitorService.ComputeToggleTransition(isCurrentlyVisible: true, DockVisibilityMode.ManualRevealed, isOccludedOrFullscreen: true);
        AssertEqual((false, DockVisibilityMode.Auto), t4, "Hide while occluded returns to Auto");
    }

    private static void TestOverlayBrushOpacity()
    {
        foreach (var style in new[] { GlassBackdropStyle.Clear, GlassBackdropStyle.Blur, GlassBackdropStyle.Acrylic })
        {
            var zero = DwmGlassHelper.CreateOverlayBrush(style, 0.0);
            Assert(ReferenceEquals(zero, System.Windows.Media.Brushes.Transparent), $"{style} at 0% should be Transparent");

            var mid = DwmGlassHelper.CreateOverlayBrush(style, 0.40);
            Assert(mid is System.Windows.Media.LinearGradientBrush lgb && lgb.GradientStops.Count >= 2 && lgb.GradientStops.Last().Color.A > 50,
                $"{style} at 40% should produce visible translucent tint");
        }
    }

    private static void TestCandidateVmNotify()
    {
        var vm = new DockWindows.Views.BatchScanDialog.CandidateVm
        {
            Candidate = new ScannedAppCandidate { Name = "Demo", IsSelected = true },
            CategoryLabel = "未分组"
        };
        int notifications = 0;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(DockWindows.Views.BatchScanDialog.CandidateVm.IsSelected))
            {
                notifications++;
            }
        };

        vm.IsSelected = false;
        AssertEqual(1, notifications, "Uncheck should raise PropertyChanged");
        Assert(!vm.IsSelected, "Should be unchecked");

        vm.IsSelected = false;
        AssertEqual(1, notifications, "Same value should not raise duplicate notification");

        vm.IsSelected = true;
        AssertEqual(2, notifications, "Check should raise PropertyChanged");
        Assert(vm.IsSelected, "Should be checked");
    }

    private static void TestUndoService()
    {
        var undo = new UndoService(2);
        var state0 = CatalogData.CreateDefault();
        int initialCount = state0.Items.Count;

        undo.PushSnapshot("step1", state0);
        state0.Items.Add(new DockItem { Name = "ItemA" });

        undo.PushSnapshot("step2", state0);
        state0.Items.Add(new DockItem { Name = "ItemB" });

        undo.PushSnapshot("step3", state0);
        AssertEqual(2, undo.Count, "Max depth should be respected");

        var popped1 = undo.Pop();
        Assert(popped1 is not null && popped1.Description == "step3", "Most recent entry should pop first");
        AssertEqual(initialCount + 2, popped1!.Snapshot.Items.Count, "step3 snapshot item count mismatch");

        var popped2 = undo.Pop();
        Assert(popped2 is not null && popped2.Description == "step2", "Second entry should pop next");
        AssertEqual(initialCount + 1, popped2!.Snapshot.Items.Count, "step2 snapshot item count mismatch");

        Assert(!undo.CanUndo, "Stack should now be empty");
    }

    private static void TestAppIconAssetValid()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? icoPath = null;
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "src", "DockWindows", "Assets", "DockWindows.ico");
            if (File.Exists(candidate))
            {
                icoPath = candidate;
                break;
            }
            dir = dir.Parent;
        }
        Assert(icoPath is not null, "src/DockWindows/Assets/DockWindows.ico not found");

        using (var fs = File.OpenRead(icoPath!))
        {
            var decoder = new System.Windows.Media.Imaging.IconBitmapDecoder(
                fs,
                System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            Assert(decoder.Frames.Count >= 5, $"Expected >=5 ICO frames, got {decoder.Frames.Count}");
            var sizes = decoder.Frames.Select(f => f.PixelWidth).ToHashSet();
            Assert(sizes.Contains(16), "ICO must include 16px frame");
            Assert(sizes.Contains(32), "ICO must include 32px frame");
            Assert(sizes.Contains(256), "ICO must include 256px frame");
        }

        using var drawingIcon = new System.Drawing.Icon(icoPath!, 32, 32);
        AssertEqual(32, drawingIcon.Width, "System.Drawing.Icon width");
    }

    private static void TestUpdateServiceHelpers()
    {
        // Version parsing & comparison
        Assert(UpdateService.TryParseReleaseVersion("v1.2.3", out var v123), "Should parse v1.2.3");
        AssertEqual(new Version(1, 2, 3, 0), v123, "Parsed v1.2.3 mismatch");
        Assert(UpdateService.TryParseReleaseVersion("V2.0.1-beta.1+abc", out var v201), "Should strip pre-release/metadata");
        AssertEqual(new Version(2, 0, 1, 0), v201, "Parsed v2.0.1 mismatch");
        Assert(UpdateService.TryParseReleaseVersion("1.5", out var v15), "Should parse 2-part version");
        AssertEqual(new Version(1, 5, 0, 0), v15, "Parsed 1.5 mismatch");
        Assert(!UpdateService.TryParseReleaseVersion("latest", out _), "Non-numeric tag must fail");
        Assert(UpdateService.IsNewerVersion(new Version(1, 0, 0), new Version(1, 0, 1)), "1.0.1 > 1.0.0");
        Assert(!UpdateService.IsNewerVersion(new Version(1, 0, 1), new Version(1, 0, 1)), "1.0.1 not > 1.0.1");
        Assert(!UpdateService.IsNewerVersion(new Version(1, 2, 0), new Version(1, 1, 9)), "1.1.9 not > 1.2.0");

        // GitHub Release JSON parsing: rejects draft, prefers win-x64 DockWindows zip, enforces https
        const string draftJson = """
            { "draft": true, "tag_name": "v9.9.9", "html_url": "https://github.com/chuans13/dock-windows/releases/tag/v9.9.9" }
            """;
        Assert(UpdateService.ParseGitHubReleaseJson(draftJson) is null, "Draft release must be ignored");

        const string insecureJson = """
            { "draft": false, "tag_name": "v1.0.2", "html_url": "http://example.com/r" }
            """;
        Assert(UpdateService.ParseGitHubReleaseJson(insecureJson) is null, "Non-HTTPS html_url must be rejected");

        const string validJson = """
            {
              "draft": false,
              "tag_name": "v1.1.0",
              "name": "DockWindows v1.1.0",
              "body": "新增自动更新",
              "html_url": "https://github.com/chuans13/dock-windows/releases/tag/v1.1.0",
              "published_at": "2026-12-24T12:00:00Z",
              "assets": [
                { "name": "source.zip", "size": 100, "browser_download_url": "https://github.com/chuans13/dock-windows/releases/download/v1.1.0/source.zip" },
                { "name": "DockWindows-v1.1.0-win-x64.zip", "size": 52428800, "browser_download_url": "https://github.com/chuans13/dock-windows/releases/download/v1.1.0/DockWindows-v1.1.0-win-x64.zip" },
                { "name": "SHA256SUMS.txt", "size": 98, "browser_download_url": "https://github.com/chuans13/dock-windows/releases/download/v1.1.0/SHA256SUMS.txt" },
                { "name": "bad-http-win-x64.zip", "size": 1, "browser_download_url": "http://github.com/bad.zip" }
              ]
            }
            """;
        var parsed = UpdateService.ParseGitHubReleaseJson(validJson);
        Assert(parsed is not null, "Valid release JSON should parse");
        AssertEqual("v1.1.0", parsed!.TagName, "TagName mismatch");
        AssertEqual("DockWindows-v1.1.0-win-x64.zip", parsed.ZipAssetName, "Should pick win-x64 DockWindows zip");
        AssertEqual(52428800L, parsed.ZipSizeBytes, "ZipSizeBytes mismatch");
        Assert(parsed.ChecksumsUrl is not null && parsed.ChecksumsUrl.EndsWith("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase), "Should parse SHA256SUMS.txt URL");

        // SHA-256 parsing & file hashing
        string sampleHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        string sampleSums = $"""
            # comment
            {sampleHash}  DockWindows-v1.1.0-win-x64.zip
            """;
        Assert(UpdateService.TryParseExpectedSha256(sampleSums, "DockWindows-v1.1.0-win-x64.zip", out string gotHash), "Should parse checksum line");
        AssertEqual(sampleHash, gotHash, "Parsed SHA-256 mismatch");
        Assert(!UpdateService.TryParseExpectedSha256(sampleSums, "other.zip", out _), "Unknown file must not match");

        WithTempDir(dir =>
        {
            string f = Path.Combine(dir, "sample.bin");
            File.WriteAllText(f, "abc");
            string hex = UpdateService.ComputeFileSha256Hex(f);
            AssertEqual("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", hex, "SHA-256 of 'abc' mismatch");

            // Missing ChecksumsUrl must block DownloadAndStageZipAsync
            var noSumsRelease = parsed with { ChecksumsUrl = null };
            bool blocked = false;
            try
            {
                new UpdateService().DownloadAndStageZipAsync(noSumsRelease, Path.Combine(dir, "upd")).GetAwaiter().GetResult();
            }
            catch (InvalidOperationException)
            {
                blocked = true;
            }
            Assert(blocked, "Missing SHA256SUMS must block auto-install");
        });

        // Staging payload root resolution (flat, nested, missing exe)
        WithTempDir(dir =>
        {
            string flat = Path.Combine(dir, "flat");
            Directory.CreateDirectory(flat);
            File.WriteAllText(Path.Combine(flat, "DockWindows.exe"), "x");
            AssertEqual(flat, UpdateService.ResolveStagingPayloadRoot(flat), "Flat staging root");

            string nested = Path.Combine(dir, "nested");
            string inner = Path.Combine(nested, "DockWindows");
            Directory.CreateDirectory(inner);
            File.WriteAllText(Path.Combine(inner, "DockWindows.exe"), "x");
            AssertEqual(inner, UpdateService.ResolveStagingPayloadRoot(nested), "Nested staging root");

            string empty = Path.Combine(dir, "empty");
            Directory.CreateDirectory(empty);
            bool threw = false;
            try
            {
                _ = UpdateService.ResolveStagingPayloadRoot(empty);
            }
            catch (InvalidOperationException)
            {
                threw = true;
            }
            Assert(threw, "Missing DockWindows.exe should throw InvalidOperationException");
        });

        // Updater script guards
        string script = UpdateService.BuildUpdaterScript(
            1234,
            @"C:\Temp\a'b\payload",
            @"D:\我的应用\DockWindows",
            @"D:\我的应用\DockWindows\DockWindows.exe",
            @"C:\Temp\a'b",
            @"D:\我的应用\DockWindows\data\update_last_error.txt");
        Assert(script.Contains("$targetPid = 1234", StringComparison.Ordinal), "Script should wait for target PID");
        Assert(script.Contains("a''b", StringComparison.Ordinal), "Script should escape single quotes");
        Assert(script.Contains("$_.Name -ieq 'data'", StringComparison.Ordinal), "Script must exclude data/ directory");
        Assert(script.Contains("Start-Process -FilePath $exePath", StringComparison.Ordinal), "Script must relaunch exe");
        Assert(script.Contains("_update_rollback_backup", StringComparison.Ordinal), "Script must include rollback backup dir");
        Assert(script.Contains("Write-FailureFlag", StringComparison.Ordinal), "Script must write failure flag on error");
        Assert(script.Contains("if (-not $exited)", StringComparison.Ordinal), "Script must abort if old process never exits");

        // AppSettings.AutoCheckUpdates default & persistence
        WithTempDir(dir =>
        {
            var storage = new PortableStorageService(dir);
            Assert(new AppSettings().AutoCheckUpdates, "AutoCheckUpdates should default to true");

            File.WriteAllText(storage.SettingsPath, """{ "settingsVersion": 5, "dockBarSize": 64 }""");
            Assert(storage.LoadSettings().AutoCheckUpdates, "Missing autoCheckUpdates in v5 JSON should default to true");

            var s = storage.LoadSettings();
            s.AutoCheckUpdates = false;
            storage.SaveSettings(s);
            Assert(!storage.LoadSettings().AutoCheckUpdates, "AutoCheckUpdates=false should persist");
        });
    }

    private static void TestDockToggleClickDecision()
    {
        AssertEqual(DockClickAction.LaunchNew,
            AppLauncherService.DecideClickAction(true, false, false, false, false, false),
            "Not running -> LaunchNew");
        AssertEqual(DockClickAction.RestoreAndFocus,
            AppLauncherService.DecideClickAction(true, false, false, false, false, true),
            "Running in background -> RestoreAndFocus");
        AssertEqual(DockClickAction.RestoreAndFocus,
            AppLauncherService.DecideClickAction(true, false, false, true, true, true),
            "Foreground matches but minimized -> RestoreAndFocus");
        AssertEqual(DockClickAction.Minimize,
            AppLauncherService.DecideClickAction(true, false, false, true, false, true),
            "Active foreground & toggle enabled -> Minimize");
        AssertEqual(DockClickAction.RestoreAndFocus,
            AppLauncherService.DecideClickAction(false, false, false, true, false, true),
            "Toggle disabled (Launchpad/right-click) -> RestoreAndFocus");
        AssertEqual(DockClickAction.LaunchNew,
            AppLauncherService.DecideClickAction(true, true, false, true, false, true),
            "Shift/forceNewInstance -> LaunchNew");
        AssertEqual(DockClickAction.LaunchNew,
            AppLauncherService.DecideClickAction(true, false, true, true, false, true),
            "runAsAdmin -> LaunchNew");
    }

    private static void TestIconCacheOptimization()
    {
        // Shared key ignores item.Id so identical targets share one cache entry
        var a = new DockItem { Id = "id-1", Name = "A", Kind = EntryKind.SystemEntry, SystemKind = SystemEntryKind.ThisPC };
        var b = new DockItem { Id = "id-2", Name = "B", Kind = EntryKind.SystemEntry, SystemKind = SystemEntryKind.ThisPC };
        AssertEqual(IconExtractorService.BuildCacheKey(a), IconExtractorService.BuildCacheKey(b), "Identical icon sources should share cache key");

        // Orphan disk cache pruning removes stale files older than cutoff, keeps live & recent files
        WithTempDir(dir =>
        {
            var svc = new IconExtractorService(dir);
            string customLive = Path.Combine(dir, "custom_keep.png");
            File.WriteAllBytes(customLive, [1, 2, 3]);
            File.SetLastWriteTimeUtc(customLive, DateTime.UtcNow.AddHours(-2));

            string orphanOld = Path.Combine(dir, "orphan_old.png");
            File.WriteAllBytes(orphanOld, [4, 5, 6]);
            File.SetLastWriteTimeUtc(orphanOld, DateTime.UtcNow.AddHours(-2));

            string orphanFresh = Path.Combine(dir, "orphan_fresh.png");
            File.WriteAllBytes(orphanFresh, [7, 8, 9]);

            var active = new[]
            {
                new DockItem { Id = "1", Name = "Custom", Kind = EntryKind.App, CustomIconPath = customLive }
            };
            int deleted = svc.PruneOrphanDiskCache(active, TimeSpan.FromMinutes(5));
            AssertEqual(1, deleted, "Should prune exactly the old orphan PNG");
            Assert(File.Exists(customLive), "Live custom icon must be preserved");
            Assert(!File.Exists(orphanOld), "Old orphan icon should be deleted");
            Assert(File.Exists(orphanFresh), "Fresh icon within grace period should be preserved");

            // Bounded LRU cache caps entries at 256
            var img = new System.Windows.Media.Imaging.WriteableBitmap(2, 2, 96, 96, System.Windows.Media.PixelFormats.Pbgra32, null);
            img.Freeze();
            for (int i = 0; i < 310; i++)
            {
                svc.SeedPathCacheForTest($@"C:\fake\file_{i}.exe", 48, img);
            }
            AssertEqual(256, svc.PathCacheCount, "Path icon LRU cache must cap at 256 entries");
        });
    }

    private static void TestWin10GlassCompatibility()
    {
        AssertEqual(GlassBackdropStyle.Blur,
            DwmGlassHelper.ResolveEffectiveBackdropStyle(GlassBackdropStyle.Acrylic, supportsAcrylic: false),
            "Acrylic on Win10 < 1809 should degrade to Blur");
        AssertEqual(GlassBackdropStyle.Acrylic,
            DwmGlassHelper.ResolveEffectiveBackdropStyle(GlassBackdropStyle.Acrylic, supportsAcrylic: true),
            "Acrylic on Win10 1809+ / Win11 should remain Acrylic");
        AssertEqual(GlassBackdropStyle.Clear,
            DwmGlassHelper.ResolveEffectiveBackdropStyle(GlassBackdropStyle.Clear, supportsAcrylic: false),
            "Clear should stay Clear regardless of Acrylic support");
        AssertEqual(GlassBackdropStyle.Blur,
            DwmGlassHelper.ResolveEffectiveBackdropStyle(GlassBackdropStyle.Blur, supportsAcrylic: false),
            "Blur should stay Blur regardless of Acrylic support");

        var border = new System.Windows.Controls.Border { CornerRadius = new CornerRadius(12) };
        var window = new Window { Content = border };

        DwmGlassHelper.ApplyOsRootBorderAdaptation(window, isWindows11OrGreater: true);
        AssertEqual(new CornerRadius(12), border.CornerRadius, "Win11 should preserve rounded root border");

        DwmGlassHelper.ApplyOsRootBorderAdaptation(window, isWindows11OrGreater: false);
        AssertEqual(new CornerRadius(0), border.CornerRadius, "Win10 should flatten root border corner radius to 0");
    }

    private static void TestDroppedShortcutDeduplication()
    {
        WithTempDir(dir =>
        {
            string exePath = Path.Combine(dir, "app.exe");
            File.WriteAllBytes(exePath, [0x4D, 0x5A]);

            string lnkPlain = Path.Combine(dir, "MyApp.lnk");
            CreateTestShortcut(lnkPlain, exePath, "");

            string lnkNoise = Path.Combine(dir, "MyAppNoise.lnk");
            CreateTestShortcut(lnkNoise, exePath, "--source-shortcut-location=desktop");

            string lnkProfile = Path.Combine(dir, "MyAppProfile.lnk");
            CreateTestShortcut(lnkProfile, exePath, "--profile-directory=\"Profile 1\"");

            string urlFile = Path.Combine(dir, "CS2.url");
            File.WriteAllText(urlFile, "[InternetShortcut]\r\nURL=steam://rungameid/730\r\n");

            var catalog = new List<DockItem>
            {
                new()
                {
                    Id = "existing-app",
                    Name = "MyApp",
                    Kind = EntryKind.App,
                    TargetPath = exePath,
                    Arguments = string.Empty,
                    IsPinnedToDock = false
                },
                new()
                {
                    Id = "existing-url",
                    Name = "CS2",
                    Kind = EntryKind.Url,
                    TargetPath = "steam://rungameid/730/",
                    IsPinnedToDock = false
                }
            };

            int nextOrder = 0;

            // Drag plain .lnk to Dock -> pin existing, do NOT duplicate
            var candPlain = AppScannerService.CreateItemFromDroppedPath(lnkPlain);
            Assert(candPlain is not null, "Plain .lnk should resolve to a DockItem");
            var res1 = AppScannerService.MergeDroppedItem(catalog, candPlain!, pinToDock: true, ref nextOrder, lnkPlain);
            Assert(!res1.AddedNew && res1.PinnedExisting, "Dragging existing .lnk to Dock should pin existing instead of adding");
            AssertEqual(2, catalog.Count, "Catalog count should stay 2 after plain .lnk drop");
            Assert(catalog[0].IsPinnedToDock, "Existing app item should now be pinned to Dock");

            // Drag plain .lnk again -> no-op
            var candPlain2 = AppScannerService.CreateItemFromDroppedPath(lnkPlain)!;
            var res2 = AppScannerService.MergeDroppedItem(catalog, candPlain2, pinToDock: true, ref nextOrder, lnkPlain);
            Assert(!res2.AddedNew && !res2.PinnedExisting, "Re-dragging already pinned .lnk should be a no-op");
            AssertEqual(2, catalog.Count, "Catalog count should stay 2 after repeat .lnk drop");

            // Drag noise-arg .lnk -> matches existing, no-op
            var candNoise = AppScannerService.CreateItemFromDroppedPath(lnkNoise)!;
            var resNoise = AppScannerService.MergeDroppedItem(catalog, candNoise, pinToDock: true, ref nextOrder, lnkNoise);
            Assert(!resNoise.AddedNew && !resNoise.PinnedExisting, "Noise-arg .lnk should match existing app");
            AssertEqual(2, catalog.Count, "Catalog count should stay 2 after noise-arg .lnk drop");

            // Drag .url -> pin existing URL (trailing slash normalized), do NOT duplicate
            var candUrl = AppScannerService.CreateItemFromDroppedPath(urlFile);
            Assert(candUrl is not null, ".url should resolve to a DockItem");
            var resUrl = AppScannerService.MergeDroppedItem(catalog, candUrl!, pinToDock: true, ref nextOrder, urlFile);
            Assert(!resUrl.AddedNew && resUrl.PinnedExisting, "Dragging existing .url to Dock should pin existing instead of adding");
            AssertEqual(2, catalog.Count, "Catalog count should stay 2 after .url drop");
            Assert(catalog[1].IsPinnedToDock, "Existing URL item should now be pinned to Dock");

            // Drag Chrome-style meaningful-arg .lnk -> distinct item, added and pinned
            var candProfile = AppScannerService.CreateItemFromDroppedPath(lnkProfile)!;
            var resProfile = AppScannerService.MergeDroppedItem(catalog, candProfile, pinToDock: true, ref nextOrder, lnkProfile);
            Assert(resProfile.AddedNew && !resProfile.PinnedExisting, "Meaningful-arg .lnk should be added as distinct entry");
            AssertEqual(3, catalog.Count, "Catalog count should grow to 3 for distinct meaningful-arg .lnk");
            Assert(resProfile.TargetItem.IsPinnedToDock, "Newly added profile .lnk should be pinned to Dock");

            // Drag plain .lnk to Launchpad -> no-op
            var candLp = AppScannerService.CreateItemFromDroppedPath(lnkPlain)!;
            var resLp = AppScannerService.MergeDroppedItem(catalog, candLp, pinToDock: false, ref nextOrder, lnkPlain);
            Assert(!resLp.AddedNew && !resLp.PinnedExisting, "Dragging existing .lnk to Launchpad should be a no-op");
            AssertEqual(3, catalog.Count, "Catalog count should stay 3 after Launchpad drop");
        });
    }

    private static void TestSystemHubToggleGuard()
    {
        var guard = new DockWindows.Views.PopupButtonToggleGuard();

        // Closed -> left click opens popup
        guard.OnMouseActivate(isLeftButtonDown: true, isPopupVisible: false, isCursorOverButton: true);
        guard.OnButtonPreviewMouseLeftButtonDown();
        Assert(!guard.ConsumeSuppressNextClick(), "Click while popup closed must open popup");

        // Open -> second left click (even if Deactivated hides popup between WM_MOUSEACTIVATE and Click)
        guard.OnMouseActivate(isLeftButtonDown: true, isPopupVisible: true, isCursorOverButton: true);
        guard.OnButtonPreviewMouseLeftButtonDown();
        Assert(guard.ConsumeSuppressNextClick(), "Second click while popup open must suppress reopen");
        Assert(!guard.ConsumeSuppressNextClick(), "Suppression must be consumed once");

        // Open -> press on button, drag off & release without Click -> ResetPendingClick clears state
        guard.OnMouseActivate(isLeftButtonDown: true, isPopupVisible: true, isCursorOverButton: true);
        guard.OnButtonPreviewMouseLeftButtonDown();
        guard.ResetPendingClick();
        Assert(!guard.ConsumeSuppressNextClick(), "Cancelled drag-off click must not suppress next click");

        // Open -> click another part of Dock -> next click on button opens normally
        guard.OnMouseActivate(isLeftButtonDown: true, isPopupVisible: true, isCursorOverButton: false);
        guard.OnButtonPreviewMouseLeftButtonDown();
        Assert(!guard.ConsumeSuppressNextClick(), "Clicking elsewhere on Dock must not arm suppression");

        // Open -> right click on button -> does not arm suppression
        guard.OnMouseActivate(isLeftButtonDown: false, isPopupVisible: true, isCursorOverButton: true);
        guard.OnButtonPreviewMouseLeftButtonDown();
        Assert(!guard.ConsumeSuppressNextClick(), "Right click must not arm left-click suppression");
    }

    private static void TestAutoHideTaskbarAndFullscreenFixes()
    {
        var monitor = new Rect(0, 0, 1920, 1080);

        // Fullscreen classification vs maximized desktop windows
        nint stdStyle = NativeMethods.WS_CAPTION | NativeMethods.WS_THICKFRAME;
        Assert(!OcclusionMonitorService.IsWindowRectFullscreen(monitor, monitor, isZoomed: true, windowStyle: stdStyle),
            "Maximized standard window covering full monitor (auto-hide taskbar) must NOT be fullscreen");
        Assert(!OcclusionMonitorService.IsWindowRectFullscreen(monitor, monitor, isZoomed: true, windowStyle: NativeMethods.WS_THICKFRAME),
            "Maximized thickframe window covering full monitor must NOT be fullscreen");
        Assert(OcclusionMonitorService.IsWindowRectFullscreen(monitor, monitor, isZoomed: false, windowStyle: 0),
            "Borderless fullscreen game covering monitor MUST be fullscreen");
        Assert(OcclusionMonitorService.IsWindowRectFullscreen(monitor, monitor, isZoomed: true, windowStyle: 0),
            "Frameless maximized window covering monitor MUST be fullscreen");
        Assert(!OcclusionMonitorService.IsWindowRectFullscreen(new Rect(100, 100, 1280, 720), monitor, isZoomed: false, windowStyle: 0),
            "Partial borderless window must NOT be fullscreen");

        // Auto-hide taskbar geometry evaluation (Bottom / Top / Left / Right)
        var hiddenBottom = MonitorHelper.EvaluateAutoHideTaskbarOnEdge(monitor, DockEdge.Bottom, true, new Rect(0, 1078, 1920, 48));
        Assert(hiddenBottom.IsOnDockEdge && !hiddenBottom.IsCurrentlyRevealed
               && hiddenBottom.TaskbarThicknessPx == 48 && hiddenBottom.VisibleIntrusionPx == 2,
            $"Hidden bottom taskbar mismatch: {hiddenBottom}");

        var revealedBottom = MonitorHelper.EvaluateAutoHideTaskbarOnEdge(monitor, DockEdge.Bottom, true, new Rect(0, 1032, 1920, 48));
        Assert(revealedBottom.IsOnDockEdge && revealedBottom.IsCurrentlyRevealed
               && revealedBottom.TaskbarThicknessPx == 48 && revealedBottom.VisibleIntrusionPx == 48,
            $"Revealed bottom taskbar mismatch: {revealedBottom}");

        var midSlideBottom = MonitorHelper.EvaluateAutoHideTaskbarOnEdge(monitor, DockEdge.Bottom, true, new Rect(0, 1068, 1920, 48));
        Assert(midSlideBottom.IsOnDockEdge && midSlideBottom.IsCurrentlyRevealed
               && midSlideBottom.TaskbarThicknessPx == 48 && midSlideBottom.VisibleIntrusionPx == 12,
            $"Mid-slide bottom taskbar mismatch: {midSlideBottom}");

        var autoHideOff = MonitorHelper.EvaluateAutoHideTaskbarOnEdge(monitor, DockEdge.Bottom, false, new Rect(0, 1032, 1920, 48));
        Assert(!autoHideOff.IsOnDockEdge && !autoHideOff.IsCurrentlyRevealed, "Auto-hide off must return not on edge");

        Assert(!MonitorHelper.EvaluateAutoHideTaskbarOnEdge(monitor, DockEdge.Left, true, new Rect(0, 1032, 1920, 48)).IsOnDockEdge,
            "Bottom taskbar must not report on Left dock edge");
        Assert(!MonitorHelper.EvaluateAutoHideTaskbarOnEdge(monitor, DockEdge.Top, true, new Rect(0, 1032, 1920, 48)).IsOnDockEdge,
            "Bottom taskbar must not report on Top dock edge");
        Assert(!MonitorHelper.EvaluateAutoHideTaskbarOnEdge(monitor, DockEdge.Right, true, new Rect(0, 1032, 1920, 48)).IsOnDockEdge,
            "Bottom taskbar must not report on Right dock edge");

        var hiddenTop = MonitorHelper.EvaluateAutoHideTaskbarOnEdge(monitor, DockEdge.Top, true, new Rect(0, -46, 1920, 48));
        Assert(hiddenTop.IsOnDockEdge && !hiddenTop.IsCurrentlyRevealed && hiddenTop.VisibleIntrusionPx == 2,
            $"Hidden top taskbar mismatch: {hiddenTop}");
        var revealedTop = MonitorHelper.EvaluateAutoHideTaskbarOnEdge(monitor, DockEdge.Top, true, new Rect(0, 0, 1920, 48));
        Assert(revealedTop.IsOnDockEdge && revealedTop.IsCurrentlyRevealed && revealedTop.VisibleIntrusionPx == 48,
            $"Revealed top taskbar mismatch: {revealedTop}");

        var hiddenLeft = MonitorHelper.EvaluateAutoHideTaskbarOnEdge(monitor, DockEdge.Left, true, new Rect(-46, 0, 48, 1080));
        Assert(hiddenLeft.IsOnDockEdge && !hiddenLeft.IsCurrentlyRevealed && hiddenLeft.VisibleIntrusionPx == 2,
            $"Hidden left taskbar mismatch: {hiddenLeft}");
        var revealedLeft = MonitorHelper.EvaluateAutoHideTaskbarOnEdge(monitor, DockEdge.Left, true, new Rect(0, 0, 48, 1080));
        Assert(revealedLeft.IsOnDockEdge && revealedLeft.IsCurrentlyRevealed && revealedLeft.VisibleIntrusionPx == 48,
            $"Revealed left taskbar mismatch: {revealedLeft}");

        var hiddenRight = MonitorHelper.EvaluateAutoHideTaskbarOnEdge(monitor, DockEdge.Right, true, new Rect(1918, 0, 48, 1080));
        Assert(hiddenRight.IsOnDockEdge && !hiddenRight.IsCurrentlyRevealed && hiddenRight.VisibleIntrusionPx == 2,
            $"Hidden right taskbar mismatch: {hiddenRight}");
        var revealedRight = MonitorHelper.EvaluateAutoHideTaskbarOnEdge(monitor, DockEdge.Right, true, new Rect(1872, 0, 48, 1080));
        Assert(revealedRight.IsOnDockEdge && revealedRight.IsCurrentlyRevealed && revealedRight.VisibleIntrusionPx == 48,
            $"Revealed right taskbar mismatch: {revealedRight}");

        // Non-double-subtracting taskbar avoidance
        AssertEqual(new Rect(0, 0, 1920, 1032),
            MonitorHelper.ApplyTaskbarAvoidance(monitor, monitor, DockEdge.Bottom, 48),
            "Auto-hide ON bottom avoidance should shrink by 48");
        AssertEqual(new Rect(0, 48, 1920, 1032),
            MonitorHelper.ApplyTaskbarAvoidance(monitor, monitor, DockEdge.Top, 48),
            "Auto-hide ON top avoidance should shrink by 48");
        AssertEqual(new Rect(48, 0, 1872, 1080),
            MonitorHelper.ApplyTaskbarAvoidance(monitor, monitor, DockEdge.Left, 48),
            "Auto-hide ON left avoidance should shrink by 48");
        AssertEqual(new Rect(0, 0, 1872, 1080),
            MonitorHelper.ApplyTaskbarAvoidance(monitor, monitor, DockEdge.Right, 48),
            "Auto-hide ON right avoidance should shrink by 48");

        var normalWork = new Rect(0, 0, 1920, 1032);
        AssertEqual(normalWork,
            MonitorHelper.ApplyTaskbarAvoidance(monitor, normalWork, DockEdge.Bottom, 48),
            "Normal taskbar must NOT double-subtract");
        AssertEqual(monitor,
            MonitorHelper.ApplyTaskbarAvoidance(monitor, monitor, DockEdge.Bottom, 0),
            "Inset 0 must leave working area unchanged");

        // Edge-to-dock corridor
        var raisedBottomDock = new Rect(700, 958, 500, 64);
        Assert(OcclusionMonitorService.IsCursorInDockOrEdgeCorridor(new Point(960, 980), raisedBottomDock, monitor, DockEdge.Bottom),
            "Cursor over Dock should be in corridor");
        Assert(OcclusionMonitorService.IsCursorInDockOrEdgeCorridor(new Point(960, 1079), raisedBottomDock, monitor, DockEdge.Bottom),
            "Cursor at bottom edge below raised Dock should be in corridor");
        Assert(OcclusionMonitorService.IsCursorInDockOrEdgeCorridor(new Point(960, 1050), raisedBottomDock, monitor, DockEdge.Bottom),
            "Cursor crossing taskbar toward Dock should be in corridor");
        Assert(!OcclusionMonitorService.IsCursorInDockOrEdgeCorridor(new Point(960, 500), raisedBottomDock, monitor, DockEdge.Bottom),
            "Cursor far above Dock must NOT be in corridor");
        Assert(!OcclusionMonitorService.IsCursorInDockOrEdgeCorridor(new Point(20, 1079), raisedBottomDock, monitor, DockEdge.Bottom),
            "Cursor at far bottom-left corner must NOT be in corridor");

        var topDock = new Rect(700, 58, 500, 64);
        Assert(OcclusionMonitorService.IsCursorInDockOrEdgeCorridor(new Point(960, 0), topDock, monitor, DockEdge.Top),
            "Top edge corridor should include screen edge");
        Assert(!OcclusionMonitorService.IsCursorInDockOrEdgeCorridor(new Point(960, 400), topDock, monitor, DockEdge.Top),
            "Cursor far below top Dock must NOT be in corridor");

        var leftDock = new Rect(58, 300, 64, 480);
        Assert(OcclusionMonitorService.IsCursorInDockOrEdgeCorridor(new Point(0, 540), leftDock, monitor, DockEdge.Left),
            "Left edge corridor should include screen edge");
        Assert(!OcclusionMonitorService.IsCursorInDockOrEdgeCorridor(new Point(400, 540), leftDock, monitor, DockEdge.Left),
            "Cursor far right of left Dock must NOT be in corridor");

        var rightDock = new Rect(1798, 300, 64, 480);
        Assert(OcclusionMonitorService.IsCursorInDockOrEdgeCorridor(new Point(1919, 540), rightDock, monitor, DockEdge.Right),
            "Right edge corridor should include screen edge");
        Assert(!OcclusionMonitorService.IsCursorInDockOrEdgeCorridor(new Point(1500, 540), rightDock, monitor, DockEdge.Right),
            "Cursor far left of right Dock must NOT be in corridor");
    }

    private static void TestTaskbarAutoHideStateAndDockShapeSettings()
    {
        // ABS_AUTOHIDE toggle preserves ABS_ALWAYSONTOP and other flags
        uint baseAlwaysOnTop = NativeMethods.ABS_ALWAYSONTOP;
        uint enabled = MonitorHelper.ComputeNextTaskbarAutoHideState(baseAlwaysOnTop, enableAutoHide: true);
        AssertEqual(NativeMethods.ABS_ALWAYSONTOP | NativeMethods.ABS_AUTOHIDE, enabled, "Enable auto-hide must keep ABS_ALWAYSONTOP");
        uint disabled = MonitorHelper.ComputeNextTaskbarAutoHideState(enabled, enableAutoHide: false);
        AssertEqual(NativeMethods.ABS_ALWAYSONTOP, disabled, "Disable auto-hide must clear only ABS_AUTOHIDE");

        // DockShape defaults, round-trip persistence, invalid fallback, and v5 JSON compat
        AssertEqual(DockShapeStyle.RoundedRect, new AppSettings().DockShape, "Default DockShape should be RoundedRect");
        WithTempDir(dir =>
        {
            var storage = new PortableStorageService(dir);

            var cap = new AppSettings { DockShape = DockShapeStyle.Capsule };
            storage.SaveSettings(cap);
            AssertEqual(DockShapeStyle.Capsule, storage.LoadSettings().DockShape, "Capsule DockShape round-trip");

            var line = new AppSettings { DockShape = DockShapeStyle.BottomLine };
            storage.SaveSettings(line);
            AssertEqual(DockShapeStyle.BottomLine, storage.LoadSettings().DockShape, "BottomLine DockShape round-trip");

            var invalid = new AppSettings { DockShape = (DockShapeStyle)999 };
            storage.SaveSettings(invalid);
            AssertEqual(DockShapeStyle.RoundedRect, storage.LoadSettings().DockShape, "Invalid DockShape must fallback to RoundedRect");

            File.WriteAllText(storage.SettingsPath, """{ "settingsVersion": 5, "dockBarSize": 64 }""");
            AssertEqual(DockShapeStyle.RoundedRect, storage.LoadSettings().DockShape, "Missing dockShape in v5 JSON must default to RoundedRect");
        });

        // Native DWM backdrop routing by shape & BottomLine transparent overlay brush
        Assert(DwmGlassHelper.UsesNativeDwmBackdrop(DockShapeStyle.RoundedRect), "RoundedRect should use native DWM backdrop");
        Assert(!DwmGlassHelper.UsesNativeDwmBackdrop(DockShapeStyle.Capsule), "Capsule should not use rectangular DWM backdrop");
        Assert(!DwmGlassHelper.UsesNativeDwmBackdrop(DockShapeStyle.BottomLine), "BottomLine should not use rectangular DWM backdrop");
        Assert(ReferenceEquals(
            DwmGlassHelper.CreateDockOverlayBrush(GlassBackdropStyle.Acrylic, DockShapeStyle.BottomLine, 0.50),
            System.Windows.Media.Brushes.Transparent),
            "BottomLine overlay brush must always be Transparent");
        Assert(DwmGlassHelper.CreateDockOverlayBrush(GlassBackdropStyle.Blur, DockShapeStyle.Capsule, 0.05) is System.Windows.Media.LinearGradientBrush,
            "Capsule Blur overlay brush should provide subtle frosted tint even at low opacity");
        Assert(ReferenceEquals(
            DwmGlassHelper.CreateDockOverlayBrush(GlassBackdropStyle.Clear, DockShapeStyle.Capsule, 0.0),
            System.Windows.Media.Brushes.Transparent),
            "Capsule Clear at 0% should be Transparent");
    }

    private static void TestDockDragReorderAndDropInsertion()
    {
        // ComputeInsertionIndex across spans
        AssertEqual(0, DockWindows.Views.DockWindow.ComputeInsertionIndex(10, []), "Empty span list must return 0");
        var spans = new (double Start, double End)[] { (0, 50), (60, 110), (120, 170) };
        AssertEqual(0, DockWindows.Views.DockWindow.ComputeInsertionIndex(-5, spans), "Before first item -> slot 0");
        AssertEqual(0, DockWindows.Views.DockWindow.ComputeInsertionIndex(24, spans), "Left half of item 0 -> slot 0");
        AssertEqual(1, DockWindows.Views.DockWindow.ComputeInsertionIndex(26, spans), "Right half of item 0 -> slot 1");
        AssertEqual(1, DockWindows.Views.DockWindow.ComputeInsertionIndex(55, spans), "Gap between 0 and 1 -> slot 1");
        AssertEqual(2, DockWindows.Views.DockWindow.ComputeInsertionIndex(100, spans), "Right half of item 1 -> slot 2");
        AssertEqual(2, DockWindows.Views.DockWindow.ComputeInsertionIndex(140, spans), "Left half of item 2 -> slot 2");
        AssertEqual(3, DockWindows.Views.DockWindow.ComputeInsertionIndex(160, spans), "Right half of item 2 -> slot 3");
        AssertEqual(3, DockWindows.Views.DockWindow.ComputeInsertionIndex(500, spans), "Past last item -> slot count");

        // ComputeReorderTargetIndex
        AssertEqual(0, DockWindows.Views.DockWindow.ComputeReorderTargetIndex(0, 0, 4), "Own left slot is no-op");
        AssertEqual(0, DockWindows.Views.DockWindow.ComputeReorderTargetIndex(0, 1, 4), "Own right slot is no-op");
        AssertEqual(2, DockWindows.Views.DockWindow.ComputeReorderTargetIndex(0, 3, 4), "Move forward 0 -> slot 3 => target 2");
        AssertEqual(3, DockWindows.Views.DockWindow.ComputeReorderTargetIndex(0, 4, 4), "Move forward 0 -> slot 4 => target 3");
        AssertEqual(1, DockWindows.Views.DockWindow.ComputeReorderTargetIndex(3, 1, 4), "Move backward 3 -> slot 1 => target 1");
        AssertEqual(0, DockWindows.Views.DockWindow.ComputeReorderTargetIndex(3, 0, 4), "Move backward 3 -> slot 0 => target 0");

        // ApplyPinnedInsertionOrder: start, middle, end, multi-item, unpinned untouched
        static List<DockItem> MakeSampleCatalog() =>
        [
            new() { Id = "a", Name = "A", IsPinnedToDock = true, DockOrder = 0 },
            new() { Id = "b", Name = "B", IsPinnedToDock = true, DockOrder = 1 },
            new() { Id = "c", Name = "C", IsPinnedToDock = true, DockOrder = 2 },
            new() { Id = "u", Name = "Unpinned", IsPinnedToDock = false, DockOrder = 99 }
        ];

        var c1 = MakeSampleCatalog();
        var x1 = new DockItem { Id = "x", Name = "X", IsPinnedToDock = true };
        c1.Add(x1);
        AppScannerService.ApplyPinnedInsertionOrder(c1, [x1], 0);
        AssertEqual("x,a,b,c", string.Join(",", c1.Where(i => i.IsPinnedToDock).OrderBy(i => i.DockOrder).Select(i => i.Id)),
            "Insert at start mismatch");
        AssertEqual(99, c1.First(i => i.Id == "u").DockOrder, "Unpinned item order must stay untouched");

        var c2 = MakeSampleCatalog();
        var x2 = new DockItem { Id = "x", Name = "X", IsPinnedToDock = true };
        c2.Add(x2);
        AppScannerService.ApplyPinnedInsertionOrder(c2, [x2], 1);
        AssertEqual("a,x,b,c", string.Join(",", c2.Where(i => i.IsPinnedToDock).OrderBy(i => i.DockOrder).Select(i => i.Id)),
            "Insert at middle mismatch");

        var c3 = MakeSampleCatalog();
        var x3 = new DockItem { Id = "x", Name = "X", IsPinnedToDock = true };
        var y3 = new DockItem { Id = "y", Name = "Y", IsPinnedToDock = true };
        c3.Add(x3);
        c3.Add(y3);
        AppScannerService.ApplyPinnedInsertionOrder(c3, [x3, y3], 2);
        var ordered3 = c3.Where(i => i.IsPinnedToDock).OrderBy(i => i.DockOrder).ToList();
        AssertEqual("a,b,x,y,c", string.Join(",", ordered3.Select(i => i.Id)), "Multi-item insertion order mismatch");
        AssertEqual("0,1,2,3,4", string.Join(",", ordered3.Select(i => i.DockOrder)), "DockOrder must be contiguous 0..N-1");

        var c4 = MakeSampleCatalog();
        var x4 = new DockItem { Id = "x", Name = "X", IsPinnedToDock = true };
        c4.Add(x4);
        AppScannerService.ApplyPinnedInsertionOrder(c4, [x4], 999);
        AssertEqual("a,b,c,x", string.Join(",", c4.Where(i => i.IsPinnedToDock).OrderBy(i => i.DockOrder).Select(i => i.Id)),
            "Insert past end clamps to end");
    }

    private static void TestDockAppToggleMinimizeRobustness()
    {
        var tracker = new DockWindows.Views.ForegroundBeforeClickTracker();

        // Left-click activates with external foreground window -> captured and consumed once
        tracker.OnMouseActivate(isLeftButtonDown: true, currentForegroundRootOwner: 1001, isOwnWindow: false);
        AssertEqual((nint)1001, tracker.Consume(), "External left-click foreground must be captured");
        AssertEqual((nint)0, tracker.Consume(), "Consume must clear captured foreground");

        // Own window clears previously captured handle on left-click
        tracker.OnMouseActivate(isLeftButtonDown: true, currentForegroundRootOwner: 1002, isOwnWindow: false);
        tracker.OnMouseActivate(isLeftButtonDown: true, currentForegroundRootOwner: 2001, isOwnWindow: true);
        AssertEqual((nint)0, tracker.Consume(), "Own window on left-click must clear foreground");

        // Right-click / non-left-down must not overwrite captured foreground
        tracker.OnMouseActivate(isLeftButtonDown: true, currentForegroundRootOwner: 1003, isOwnWindow: false);
        tracker.OnMouseActivate(isLeftButtonDown: false, currentForegroundRootOwner: 2002, isOwnWindow: true);
        AssertEqual((nint)1003, tracker.Consume(), "Non-left button activation must be ignored");

        // WM_ACTIVATE: activating with external lParam stores it; own lParam keeps/doesn't overwrite; deactivate clears
        tracker.OnActivate(isActivating: true, previousWindowRootOwner: 1004, isOwnWindow: false);
        tracker.OnActivate(isActivating: true, previousWindowRootOwner: 2003, isOwnWindow: true);
        AssertEqual((nint)1004, tracker.Consume(), "WM_ACTIVATE with own lParam must not overwrite external hwnd");

        tracker.OnActivate(isActivating: true, previousWindowRootOwner: 1005, isOwnWindow: false);
        tracker.OnActivate(isActivating: false, previousWindowRootOwner: 0, isOwnWindow: false);
        AssertEqual((nint)0, tracker.Consume(), "Deactivating Dock must clear foreground");

        // Clear() wipes pending handle (drag start / empty Dock click)
        tracker.OnMouseActivate(isLeftButtonDown: true, currentForegroundRootOwner: 1006, isOwnWindow: false);
        tracker.Clear();
        AssertEqual((nint)0, tracker.Consume(), "Clear must wipe captured foreground");

        // Neutral foreground classes: taskbar/tray chrome yes, Desktop & normal apps no
        Assert(AppLauncherService.IsNeutralForegroundClass("Shell_TrayWnd"), "Shell_TrayWnd is neutral");
        Assert(AppLauncherService.IsNeutralForegroundClass("shell_secondarytraywnd"), "Shell_SecondaryTrayWnd is neutral (case-insensitive)");
        Assert(AppLauncherService.IsNeutralForegroundClass("NotifyIconOverflowWindow"), "NotifyIconOverflowWindow is neutral");
        Assert(AppLauncherService.IsNeutralForegroundClass("TopLevelWindowForOverflowXamlIsland"), "TopLevelWindowForOverflowXamlIsland is neutral");
        Assert(AppLauncherService.IsNeutralForegroundClass("TaskListThumbnailWnd"), "TaskListThumbnailWnd is neutral");
        Assert(!AppLauncherService.IsNeutralForegroundClass("Progman"), "Desktop Progman must NOT be neutral");
        Assert(!AppLauncherService.IsNeutralForegroundClass("WorkerW"), "Desktop WorkerW must NOT be neutral");
        Assert(!AppLauncherService.IsNeutralForegroundClass("Chrome_WidgetWin_1"), "Chrome window must NOT be neutral");
        Assert(!AppLauncherService.IsNeutralForegroundClass("CabinetWClass"), "Explorer window must NOT be neutral");
        Assert(!AppLauncherService.IsNeutralForegroundClass(null), "Null class must NOT be neutral");

        // ShouldUseZOrderFallback decision matrix
        Assert(AppLauncherService.ShouldUseZOrderFallback(true, false, false, 0, null),
            "Zero foreground with toggle enabled -> fallback");
        Assert(AppLauncherService.ShouldUseZOrderFallback(true, false, false, 99, "Shell_TrayWnd"),
            "Taskbar foreground with toggle enabled -> fallback");
        Assert(!AppLauncherService.ShouldUseZOrderFallback(true, false, false, 99, "Progman"),
            "Desktop Progman foreground -> no fallback");
        Assert(!AppLauncherService.ShouldUseZOrderFallback(true, false, false, 99, "WorkerW"),
            "Desktop WorkerW foreground -> no fallback");
        Assert(!AppLauncherService.ShouldUseZOrderFallback(true, false, false, 99, "Chrome_WidgetWin_1"),
            "Normal app foreground -> no fallback");
        Assert(!AppLauncherService.ShouldUseZOrderFallback(false, false, false, 0, null),
            "Toggle disabled -> no fallback");
        Assert(!AppLauncherService.ShouldUseZOrderFallback(true, true, false, 0, null),
            "forceNewInstance -> no fallback");
        Assert(!AppLauncherService.ShouldUseZOrderFallback(true, false, true, 0, null),
            "runAsAdmin -> no fallback");

        // RunningAppTracker Z-order exStyle filter
        Assert(RunningAppTracker.IsEligibleTopmostNormalWindowStyle(0), "Default style eligible");
        Assert(RunningAppTracker.IsEligibleTopmostNormalWindowStyle(NativeMethods.WS_EX_APPWINDOW), "WS_EX_APPWINDOW eligible");
        Assert(!RunningAppTracker.IsEligibleTopmostNormalWindowStyle(NativeMethods.WS_EX_TOOLWINDOW), "WS_EX_TOOLWINDOW excluded");
        Assert(!RunningAppTracker.IsEligibleTopmostNormalWindowStyle(NativeMethods.WS_EX_NOACTIVATE), "WS_EX_NOACTIVATE excluded");
        Assert(!RunningAppTracker.IsEligibleTopmostNormalWindowStyle(NativeMethods.WS_EX_APPWINDOW | NativeMethods.WS_EX_TOOLWINDOW),
            "Combined toolwindow excluded");
    }

    private static void CreateTestShortcut(string lnkPath, string targetPath, string arguments)
    {
        var type = Type.GetTypeFromCLSID(NativeMethods.CLSID_ShellLink)
                   ?? throw new InvalidOperationException("CLSID_ShellLink unavailable");
        object obj = Activator.CreateInstance(type)
                     ?? throw new InvalidOperationException("Failed to create ShellLink COM object");
        try
        {
            var link = (NativeMethods.IShellLinkW)obj;
            link.SetPath(targetPath);
            if (!string.IsNullOrEmpty(arguments))
            {
                link.SetArguments(arguments);
            }
            var persist = (NativeMethods.IPersistFile)obj;
            persist.Save(lnkPath, true);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.ReleaseComObject(obj);
        }
    }

    private static void TestSettingsV6MigrationAndFlags()
    {
        WithTempDir(dir =>
        {
            var storage = new PortableStorageService(dir);
            string v5Json = """
            {
              "settingsVersion": 5,
              "dockBarSize": 64,
              "dockIconScalePercent": 68,
              "backdropStyle": "Clear",
              "dockOpacity": 0.12
            }
            """;
            File.WriteAllText(storage.SettingsPath, v5Json);
            var s = storage.LoadSettings();
            AssertEqual(6, s.SettingsVersion, "v5 should migrate to v6");
            Assert(!s.TaskbarReplacementMode, "TaskbarReplacementMode should default false");
            Assert(s.RestoreTaskbarOnExit, "RestoreTaskbarOnExit should default true");
            Assert(!s.EffectiveShowUnpinnedRunningApps, "EffectiveShowUnpinnedRunningApps should default false");
            Assert(!s.EffectiveShowWindowThumbnails, "EffectiveShowWindowThumbnails should default false");
            AssertEqual("Ctrl+Alt+Shift+T", s.RestoreTaskbarHotkey, "RestoreTaskbarHotkey default mismatch");

            s.TaskbarReplacementMode = true;
            Assert(s.EffectiveShowUnpinnedRunningApps, "Replacement mode must enable unpinned running apps");
            Assert(s.EffectiveShowWindowThumbnails, "Replacement mode must enable window thumbnails");

            s.TaskbarReplacementMode = false;
            s.ShowUnpinnedRunningApps = true;
            Assert(s.EffectiveShowUnpinnedRunningApps, "Coexistence sub-toggle should enable unpinned apps");
            Assert(!s.EffectiveShowWindowThumbnails, "Thumbnails toggle should remain independent in coexistence mode");

            s.RestoreTaskbarHotkey = "  ";
            s.Normalize();
            AssertEqual("Ctrl+Alt+Shift+T", s.RestoreTaskbarHotkey, "Blank RestoreTaskbarHotkey should normalize to default");
        });
    }

    private static void TestTaskbarVisibilityGuard()
    {
        var mon1 = new Rect(0, 0, 1920, 1080);
        var mon2 = new Rect(1920, 0, 2560, 1440);
        Assert(TaskbarVisibilityService.IsRectOnMonitor(new Rect(0, 1032, 1920, 48), mon1), "Primary taskbar rect should match monitor 1");
        Assert(!TaskbarVisibilityService.IsRectOnMonitor(new Rect(0, 1032, 1920, 48), mon2), "Primary taskbar rect should not match monitor 2");
        Assert(TaskbarVisibilityService.IsRectOnMonitor(new Rect(1920, 1392, 2560, 48), mon2), "Secondary taskbar rect should match monitor 2");
        Assert(!TaskbarVisibilityService.IsRectOnMonitor(Rect.Empty, mon1), "Empty rect should not match monitor");

        AssertEqual(TaskbarGuardDecision.RehideTarget,
            TaskbarVisibilityService.EvaluateGuardTick(replacementEnabled: true, inTemporaryRevealGrace: false, isTargetTaskbarVisible: true, isShellFlyoutActive: false),
            "Visible taskbar during active replacement without grace/flyout should be rehidden");
        AssertEqual(TaskbarGuardDecision.DoNothing,
            TaskbarVisibilityService.EvaluateGuardTick(replacementEnabled: false, inTemporaryRevealGrace: false, isTargetTaskbarVisible: true, isShellFlyoutActive: false),
            "Disabled replacement should do nothing");
        AssertEqual(TaskbarGuardDecision.DoNothing,
            TaskbarVisibilityService.EvaluateGuardTick(replacementEnabled: true, inTemporaryRevealGrace: true, isTargetTaskbarVisible: true, isShellFlyoutActive: false),
            "Grace period should skip rehide");
        AssertEqual(TaskbarGuardDecision.DoNothing,
            TaskbarVisibilityService.EvaluateGuardTick(replacementEnabled: true, inTemporaryRevealGrace: false, isTargetTaskbarVisible: true, isShellFlyoutActive: true),
            "Active shell flyout should skip rehide");
        AssertEqual(TaskbarGuardDecision.DoNothing,
            TaskbarVisibilityService.EvaluateGuardTick(replacementEnabled: true, inTemporaryRevealGrace: false, isTargetTaskbarVisible: false, isShellFlyoutActive: false),
            "Already hidden taskbar should do nothing");
    }

    private static void TestRunningAppEligibilityAndGrouping()
    {
        Assert(RunningAppTracker.IsTaskbarEligibleWindow(true, false, 0, 0, 0, "Notepad", "Untitled"),
            "Normal top-level window should be eligible");
        Assert(!RunningAppTracker.IsTaskbarEligibleWindow(false, false, 0, 0, 0, "Notepad", "Untitled"),
            "Hidden window should be excluded");
        Assert(!RunningAppTracker.IsTaskbarEligibleWindow(true, true, 0, 0, 0, "Notepad", "Untitled"),
            "Cloaked window should be excluded");
        Assert(!RunningAppTracker.IsTaskbarEligibleWindow(true, false, 0, 123, 0, "Dialog", "Find"),
            "Owned dialog without WS_EX_APPWINDOW should be excluded");
        Assert(RunningAppTracker.IsTaskbarEligibleWindow(true, false, 0, 123, NativeMethods.WS_EX_APPWINDOW, "Dialog", "Find"),
            "Owned window with WS_EX_APPWINDOW should be eligible");
        Assert(!RunningAppTracker.IsTaskbarEligibleWindow(true, false, 0, 0, NativeMethods.WS_EX_TOOLWINDOW, "Overlay", "Tip"),
            "Tool window should be excluded");
        Assert(!RunningAppTracker.IsTaskbarEligibleWindow(true, false, 0, 0, 0, "Shell_TrayWnd", "Taskbar"),
            "Shell_TrayWnd should be excluded");
        Assert(!RunningAppTracker.IsTaskbarEligibleWindow(true, false, 0, 0, 0, "Notepad", ""),
            "Empty title should be excluded");

        AssertEqual("explorer",
            RunningAppTracker.ComputeWindowGroupKey(@"c:\windows\explorer.exe", "explorer.exe", "Downloads", false),
            "Explorer windows should group together");
        AssertEqual(@"exe:c:\apps\code.exe",
            RunningAppTracker.ComputeWindowGroupKey(@"c:\apps\code.exe", "code.exe", "a.cs", false),
            "Normal exe should group by exe path");
        AssertEqual(@"uwp:c:\windows\systemapps\calc.exe",
            RunningAppTracker.ComputeWindowGroupKey(@"c:\windows\systemapps\calc.exe", "calc.exe", "Calculator", true),
            "Resolved UWP should group by child exe path");
        AssertEqual("uwp-title:settings",
            RunningAppTracker.ComputeWindowGroupKey(@"c:\windows\system32\applicationframehost.exe", "applicationframehost.exe", "Settings", true),
            "Unresolved UWP should group by title");
    }

    private static void TestThumbnailDestRectFit()
    {
        var slot = new Rect(10, 20, 200, 100);
        // 16:9 inside 2:1 -> height fills 100, width ~178 centered
        var wide = DockWindows.Views.WindowPreviewPopupWindow.ComputeThumbnailDestRectPx(slot, 1920, 1080);
        AssertEqual(20, wide.Top, "16:9 top should match slot top");
        AssertEqual(120, wide.Bottom, "16:9 bottom should match slot bottom");
        Assert(wide.Right - wide.Left == 178, $"16:9 width expected 178, got {wide.Right - wide.Left}");
        Assert(wide.Left == 21, $"16:9 left expected 21, got {wide.Left}");

        // Portrait 1:2 inside 2:1 -> height fills 100, width 50 centered
        var tall = DockWindows.Views.WindowPreviewPopupWindow.ComputeThumbnailDestRectPx(slot, 500, 1000);
        AssertEqual(20, tall.Top, "Portrait top should match slot top");
        AssertEqual(120, tall.Bottom, "Portrait bottom should match slot bottom");
        AssertEqual(50, tall.Right - tall.Left, "Portrait width should fit to 50");
        AssertEqual(85, tall.Left, "Portrait should be horizontally centered");

        // Zero source falls back to full slot
        var fallback = DockWindows.Views.WindowPreviewPopupWindow.ComputeThumbnailDestRectPx(slot, 0, 0);
        AssertEqual(10, fallback.Left, "Zero source fallback left");
        AssertEqual(210, fallback.Right, "Zero source fallback right");
        AssertEqual(20, fallback.Top, "Zero source fallback top");
        AssertEqual(120, fallback.Bottom, "Zero source fallback bottom");
    }

    private static void TestSendInputStructSize()
    {
        int expected = nint.Size == 8 ? 40 : 28;
        int actual = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.INPUT>();
        AssertEqual(expected, actual, "NativeMethods.INPUT struct size must match Win32 ABI");
    }

    private static void TestSystemStatusHelpers()
    {
        var sample = new DateTime(2027, 1, 2, 9, 5, 0);
        AssertEqual("09:05", SystemStatusService.FormatClockTime(sample), "Clock time format mismatch");
        AssertEqual("1/2", SystemStatusService.FormatClockDateShort(sample), "Clock short date mismatch");
        string tip = SystemStatusService.FormatClockTooltip(sample);
        Assert(tip.Contains("2027年1月2日") && tip.Contains("09:05"), $"Unexpected clock tooltip: {tip}");

        AssertEqual(100, SystemStatusService.ClampVolumeStep(98, 4), "Volume should clamp at 100");
        AssertEqual(0, SystemStatusService.ClampVolumeStep(2, -4), "Volume should clamp at 0");
        AssertEqual(54, SystemStatusService.ClampVolumeStep(50, 4), "Volume should step by +4");

        AssertEqual("音频不可用", SystemStatusService.DescribeAudioState(false, 50, false), "Unavailable audio label");
        AssertEqual("已静音", SystemStatusService.DescribeAudioState(true, 50, true), "Muted audio label");
        AssertEqual("音量 42%", SystemStatusService.DescribeAudioState(true, 42, false), "Active audio label");
    }

    private static void TestTrayProxyHelpers()
    {
        Assert(SystemTrayProxyService.IsSystemChromeTrayButton("显示隐藏的图标", ""), "Chinese chevron should be filtered");
        Assert(SystemTrayProxyService.IsSystemChromeTrayButton("Show hidden icons", "SystemTrayChevron"), "Chevron button should be filtered");
        Assert(SystemTrayProxyService.IsSystemChromeTrayButton("扬声器: 50%", ""), "Speakers button should be filtered");
        Assert(SystemTrayProxyService.IsSystemChromeTrayButton("", "SystemClock"), "Clock AutomationId should be filtered");
        Assert(!SystemTrayProxyService.IsSystemChromeTrayButton("微信", "NotifyItemWeChat"), "WeChat tray item should be kept");
        Assert(!SystemTrayProxyService.IsSystemChromeTrayButton("Clash Verge", ""), "Proxy tray item should be kept");

        var catalog = new List<DockItem>
        {
            new() { Name = "微信", Kind = EntryKind.App, TargetPath = @"C:\Apps\WeChat\WeChat.exe" },
            new() { Name = "Visual Studio Code", Kind = EntryKind.App, TargetPath = @"C:\Apps\VSCode\Code.exe" }
        };
        AssertEqual("微信", SystemTrayProxyService.MatchCatalogItemByTrayName("微信 - 3条新消息", catalog)?.Name,
            "Catalog name match for Chinese tray item");
        AssertEqual("Visual Studio Code", SystemTrayProxyService.MatchCatalogItemByTrayName("Code Background", catalog)?.Name,
            "Exe basename match for tray item");
        Assert(SystemTrayProxyService.MatchCatalogItemByTrayName("UnknownWidget", catalog) is null,
            "Unmatched tray name should return null");
    }

    private static void TestTaskbarGracePeriod()
    {
        var now = new DateTime(2027, 1, 2, 12, 0, 0, DateTimeKind.Utc);
        Assert(TaskbarVisibilityService.IsWithinGracePeriod(now, now.AddSeconds(2)), "Future deadline should be within grace");
        Assert(!TaskbarVisibilityService.IsWithinGracePeriod(now, now), "Exact deadline should not be within grace");
        Assert(!TaskbarVisibilityService.IsWithinGracePeriod(now, now.AddSeconds(-1)), "Past deadline should not be within grace");
    }

    private static void TestShellTrayHostParsing()
    {
        // 1. 32-bit wire layout NOTIFYICONDATA32W
        byte[] wire32 = new byte[960];
        BitConverter.TryWriteBytes(wire32.AsSpan(0, 4), 0x34753423u); // dwSignature
        BitConverter.TryWriteBytes(wire32.AsSpan(4, 4), 0u);           // NIM_ADD
        BitConverter.TryWriteBytes(wire32.AsSpan(8, 4), 952u);         // cbSize (32-bit)
        BitConverter.TryWriteBytes(wire32.AsSpan(12, 4), 0x12345u);    // hWnd
        BitConverter.TryWriteBytes(wire32.AsSpan(16, 4), 7u);          // uID
        BitConverter.TryWriteBytes(wire32.AsSpan(20, 4), 0x2Fu);       // uFlags
        BitConverter.TryWriteBytes(wire32.AsSpan(24, 4), 0x8001u);     // uCallbackMessage
        BitConverter.TryWriteBytes(wire32.AsSpan(28, 4), 0x54321u);    // hIcon
        System.Text.Encoding.Unicode.GetBytes("微信").CopyTo(wire32, 32);
        BitConverter.TryWriteBytes(wire32.AsSpan(288, 4), 1u);         // dwState (NIS_HIDDEN)
        BitConverter.TryWriteBytes(wire32.AsSpan(292, 4), 1u);         // dwStateMask
        BitConverter.TryWriteBytes(wire32.AsSpan(808, 4), 4u);         // uVersion
        var expectedGuid = Guid.Parse("11111111-2222-3333-4444-555555555555");
        expectedGuid.TryWriteBytes(wire32.AsSpan(944, 16));

        Assert(ShellTrayHostService.TryParseShellTrayCopyData(wire32, out var p32), "32-bit SHELLTRAYDATA should parse");
        AssertEqual(0u, p32.Message, "32-bit message mismatch");
        AssertEqual((nint)0x12345, p32.OwnerHwnd, "32-bit hWnd mismatch");
        AssertEqual(7u, p32.Uid, "32-bit uID mismatch");
        AssertEqual(0x8001u, p32.CallbackMessage, "32-bit callback mismatch");
        AssertEqual((nint)0x54321, p32.IconHandle, "32-bit hIcon mismatch");
        AssertEqual("微信", p32.Tip, "32-bit tip mismatch");
        AssertEqual(1u, p32.State, "32-bit state mismatch");
        AssertEqual(4u, p32.Version, "32-bit version mismatch");
        AssertEqual(expectedGuid, p32.GuidItem, "32-bit guid mismatch");

        // 2. 64-bit native aligned layout NOTIFYICONDATA64W
        byte[] wire64 = new byte[984];
        BitConverter.TryWriteBytes(wire64.AsSpan(0, 4), 0x34753423u);
        BitConverter.TryWriteBytes(wire64.AsSpan(4, 4), 1u);           // NIM_MODIFY
        BitConverter.TryWriteBytes(wire64.AsSpan(8, 4), 976u);         // cbSize (64-bit)
        BitConverter.TryWriteBytes(wire64.AsSpan(16, 8), 0x20001L);    // hWnd
        BitConverter.TryWriteBytes(wire64.AsSpan(24, 4), 9u);          // uID
        BitConverter.TryWriteBytes(wire64.AsSpan(28, 4), 0x07u);       // uFlags
        BitConverter.TryWriteBytes(wire64.AsSpan(32, 4), 0x8010u);     // uCallbackMessage
        BitConverter.TryWriteBytes(wire64.AsSpan(40, 8), 0x99999L);    // hIcon
        System.Text.Encoding.Unicode.GetBytes("Clash Verge").CopyTo(wire64, 48);
        BitConverter.TryWriteBytes(wire64.AsSpan(824, 4), 3u);         // uVersion

        Assert(ShellTrayHostService.TryParseShellTrayCopyData(wire64, out var p64), "64-bit SHELLTRAYDATA should parse");
        AssertEqual(1u, p64.Message, "64-bit message mismatch");
        AssertEqual((nint)0x20001, p64.OwnerHwnd, "64-bit hWnd mismatch");
        AssertEqual(9u, p64.Uid, "64-bit uID mismatch");
        AssertEqual((nint)0x99999, p64.IconHandle, "64-bit hIcon mismatch");
        AssertEqual("Clash Verge", p64.Tip, "64-bit tip mismatch");
        AssertEqual(3u, p64.Version, "64-bit version mismatch");

        // 3. Invalid signature and truncated packet rejected
        byte[] badSig = new byte[64];
        BitConverter.TryWriteBytes(badSig.AsSpan(0, 4), 0xDEADBEEFu);
        Assert(!ShellTrayHostService.TryParseShellTrayCopyData(badSig, out _), "Bad signature must fail");
        Assert(!ShellTrayHostService.TryParseShellTrayCopyData(new byte[16], out _), "Short packet must fail");

        // 4. v3 vs v4 callback args
        var v3Args = ShellTrayHostService.BuildTrayCallbackArgs(3, 5, 100, 200, NativeMethods.WM_RBUTTONUP);
        AssertEqual((nint)5, v3Args.WParam, "v3 wParam should be uID");
        AssertEqual((nint)NativeMethods.WM_RBUTTONUP, v3Args.LParam, "v3 lParam should be mouse message");

        var v4Args = ShellTrayHostService.BuildTrayCallbackArgs(4, 5, 100, 200, NativeMethods.WM_CONTEXTMENU);
        AssertEqual((nint)((200 << 16) | 100), v4Args.WParam, "v4 wParam should pack (x,y)");
        AssertEqual((nint)((5 << 16) | NativeMethods.WM_CONTEXTMENU), v4Args.LParam, "v4 lParam should pack (msg,uID)");
    }

    private static void TestAlwaysAutoHideBehavior()
    {
        // Empty desktop with AlwaysAutoHide=true should hide normally
        Assert(OcclusionMonitorService.ComputeShouldHideNormally(
            alwaysAutoHide: true, hideInFullscreen: true, isFullscreen: false, smartAutoHide: true, isOccluded: false),
            "AlwaysAutoHide should hide Dock on empty desktop");
        // Empty desktop with AlwaysAutoHide=false should stay visible
        Assert(!OcclusionMonitorService.ComputeShouldHideNormally(
            alwaysAutoHide: false, hideInFullscreen: true, isFullscreen: false, smartAutoHide: true, isOccluded: false),
            "Without AlwaysAutoHide, empty desktop should stay visible");
        // SmartAutoHide still hides when occluded
        Assert(OcclusionMonitorService.ComputeShouldHideNormally(
            alwaysAutoHide: false, hideInFullscreen: true, isFullscreen: false, smartAutoHide: true, isOccluded: true),
            "SmartAutoHide should hide when occluded");
        // Edge reveal allowed on empty desktop under AlwaysAutoHide, blocked in fullscreen
        Assert(OcclusionMonitorService.ShouldAllowEdgeReveal(isFullscreen: false, isOccluded: true),
            "Edge reveal should work on empty desktop when AlwaysAutoHide passes true");
        Assert(!OcclusionMonitorService.ShouldAllowEdgeReveal(isFullscreen: true, isOccluded: true),
            "Edge reveal must stay blocked during fullscreen");
    }

    private static void TestStartMenuToggleAndLiftMath()
    {
        Assert(SystemStatusService.IsStartMenuForeground("Windows.UI.Core.CoreWindow", "StartMenuExperienceHost", "Start"),
            "StartMenuExperienceHost should be detected");
        Assert(SystemStatusService.IsStartMenuForeground("Windows.UI.Core.CoreWindow", "ApplicationFrameHost", "开始"),
            "Chinese Start CoreWindow should be detected");
        Assert(!SystemStatusService.IsStartMenuForeground("Notepad", "notepad", "开始写日记"),
            "Normal app window titled with 开始 must not match Start menu");

        Assert(SystemStatusService.IsQuickSettingsForeground("Windows.UI.Core.CoreWindow", "ShellExperienceHost", "快速设置"),
            "Chinese Quick settings should be detected");
        Assert(SystemStatusService.IsNotificationCenterForeground("XamlExplorerHostIslandWindow", "ShellHost", "Notification Center"),
            "Notification Center should be detected");

        var monitor = new Rect(0, 0, 1920, 1080);
        var dock = new Rect(250, 993, 1420, 77);
        var startMenu = new Rect(640, 312, 640, 720); // bottom=1032 > dock.Top(993)-8(985)
        var lifted = SystemStatusService.ComputeStartMenuLiftedPositionPx(startMenu, dock, monitor, gapPx: 8);
        Assert(lifted.HasValue, "Overlapping Start menu should be lifted");
        AssertEqual(640, lifted!.Value.NewX, "Lifted X should stay unchanged");
        AssertEqual(265, lifted.Value.NewY, "Lifted Y should place bottom 8px above dock top (993-8-720=265)");

        // Non-overlapping Start menu returns null
        var clearMenu = new Rect(640, 200, 640, 720);
        Assert(SystemStatusService.ComputeStartMenuLiftedPositionPx(clearMenu, dock, monitor, gapPx: 8) is null,
            "Non-overlapping Start menu should not move");

        // Fullscreen XAML layer returns null
        var fullLayer = new Rect(0, 0, 1920, 1080);
        Assert(SystemStatusService.ComputeStartMenuLiftedPositionPx(fullLayer, dock, monitor, gapPx: 8) is null,
            "Fullscreen layer should never be repositioned");
    }

    private static void TestPopupAnchorMerge()
    {
        var dockBorder = new Rect(250, 993, 1420, 77);
        var btn = new Rect(360, 1005, 52, 52);

        var bottom = DockWindows.Views.DockWindow.MergePopupAnchorWithDockEdge(btn, dockBorder, DockEdge.Bottom);
        AssertEqual(360.0, bottom.Left, "Bottom keeps button Left");
        AssertEqual(52.0, bottom.Width, "Bottom keeps button Width");
        AssertEqual(993.0, bottom.Top, "Bottom uses dock outer Top");
        AssertEqual(77.0, bottom.Height, "Bottom uses dock outer Height");

        var top = DockWindows.Views.DockWindow.MergePopupAnchorWithDockEdge(btn, new Rect(250, 10, 1420, 77), DockEdge.Top);
        AssertEqual(87.0, top.Bottom, "Top uses dock outer Bottom");

        var vDock = new Rect(10, 200, 77, 600);
        var vBtn = new Rect(22, 320, 52, 52);
        var left = DockWindows.Views.DockWindow.MergePopupAnchorWithDockEdge(vBtn, vDock, DockEdge.Left);
        AssertEqual(10.0, left.Left, "Left uses dock outer Left");
        AssertEqual(77.0, left.Width, "Left uses dock outer Width");
        AssertEqual(320.0, left.Top, "Left keeps button Top");
        AssertEqual(52.0, left.Height, "Left keeps button Height");

        var right = DockWindows.Views.DockWindow.MergePopupAnchorWithDockEdge(vBtn, new Rect(1833, 200, 77, 600), DockEdge.Right);
        AssertEqual(1833.0, right.Left, "Right uses dock outer Left");
    }

    private static void TestLaunchpadSettingsPersistenceAndSync()
    {
        WithTempDir(dir =>
        {
            var storage = new PortableStorageService(dir);
            var settings = new AppSettings
            {
                LaunchpadOpacity = 0.42,
                LaunchpadIconSize = 64
            };
            storage.SaveSettings(settings);

            var reloaded = storage.LoadSettings();
            Assert(Math.Abs(reloaded.LaunchpadOpacity - 0.42) <= 0.001, "LaunchpadOpacity 0.42 should persist without resetting to 0.18");
            Assert(Math.Abs(reloaded.LaunchpadIconSize - 64) <= 0.001, "LaunchpadIconSize 64 should persist without resetting to 48");
        });

        var target = new AppSettings
        {
            LaunchpadOpacity = 0.18,
            LaunchpadIconSize = 48,
            BackdropStyle = GlassBackdropStyle.Clear,
            DockOpacity = 0.25,
            DockBarSize = 72,
            AlwaysAutoHide = true
        };
        var latest = new AppSettings
        {
            LaunchpadOpacity = 0.55,
            LaunchpadIconSize = 60,
            BackdropStyle = GlassBackdropStyle.Acrylic,
            DockOpacity = 0.10,
            DockBarSize = 52,
            AlwaysAutoHide = false
        };

        DockWindows.Views.SettingsWindow.MergeLaunchpadSettings(target, latest);

        Assert(Math.Abs(target.LaunchpadOpacity - 0.55) <= 0.001, "MergeLaunchpadSettings should copy LaunchpadOpacity");
        Assert(Math.Abs(target.LaunchpadIconSize - 60) <= 0.001, "MergeLaunchpadSettings should copy LaunchpadIconSize");
        AssertEqual(GlassBackdropStyle.Acrylic, target.BackdropStyle, "MergeLaunchpadSettings should copy BackdropStyle");
        Assert(Math.Abs(target.DockOpacity - 0.25) <= 0.001, "MergeLaunchpadSettings should leave DockOpacity unchanged");
        AssertEqual(72.0, target.DockBarSize, "MergeLaunchpadSettings should leave DockBarSize unchanged");
        Assert(target.AlwaysAutoHide, "MergeLaunchpadSettings should leave AlwaysAutoHide unchanged");
    }
}
