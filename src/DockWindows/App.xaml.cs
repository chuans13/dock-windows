using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using DockWindows.Models;
using DockWindows.Native;
using DockWindows.Services;
using DockWindows.Views;

namespace DockWindows;

public partial class App : Application
{
    private const string MutexName = "Local\\DockWindows.SingleInstance.v1";

    private Mutex? _singleInstanceMutex;
    private PortableStorageService? _storage;
    private IconExtractorService _iconService = null!;
    private AppScannerService _scanner = null!;
    private RunningAppTracker _tracker = null!;
    private AppLauncherService _launcher = null!;
    private OcclusionMonitorService _occlusion = null!;
    private DesktopIconService _desktopIcons = null!;
    private GlobalHotkeyService _hotkeys = null!;
    private StartupRegistryService _startup = null!;
    private UpdateService _updater = null!;
    private UndoService _undo = null!;
    private TrayIconService? _tray;
    private DispatcherTimer _settingsSaveTimer = null!;

    private CatalogData _catalog = null!;
    private AppSettings _settings = null!;
    private List<DockItem> _systemHubItems = [];
    private ReleaseInfo? _pendingUpdateRelease;

    private DockTooltipWindow _tooltipWindow = null!;
    private FolderPopupWindow _folderPopupWindow = null!;
    private SystemHubPopupWindow _systemHubPopupWindow = null!;
    private DockWindow _dockWindow = null!;
    private LaunchpadWindow _launchpadWindow = null!;
    private SettingsWindow? _settingsWindow;
    private UpdateDialog? _updateDialog;

    private bool _dockBusy;
    private bool _launchpadOpen;
    private bool _dialogOpen;
    private string _activeLaunchpadHotkey = "Alt+Space";
    private string _activeDockHotkey = "Alt+D";
    private bool _showingExceptionDialog;
    private DateTime _lastExceptionDialogUtc = DateTime.MinValue;
    private string _lastExceptionKey = string.Empty;
    private HashSet<nint> _cachedOwnHandles = [];

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        RegisterExceptionHandlers();

        bool smokeTest = e.Args.Any(a => string.Equals(a, "--smoke-test", StringComparison.OrdinalIgnoreCase));

        _storage = new PortableStorageService();

        if (!smokeTest)
        {
            _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
            if (!createdNew)
            {
                MessageBox.Show("DockWindows 已在运行中，请在系统托盘图标处查看。", "DockWindows", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown(0);
                return;
            }
        }

        _catalog = _storage.LoadCatalog();
        _settings = _storage.LoadSettings();

        bool highPriorityArg = e.Args.Any(a => string.Equals(a, "--high-priority", StringComparison.OrdinalIgnoreCase));
        if (!smokeTest && (highPriorityArg || _settings.StartupMode == StartupMode.HighPriority))
        {
            try
            {
                Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.AboveNormal;
            }
            catch
            {
                // Ignore if OS policy forbids raising process priority.
            }
        }

        _settingsSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _settingsSaveTimer.Tick += (_, _) =>
        {
            _settingsSaveTimer.Stop();
            _storage.SaveSettings(_settings);
        };

        _iconService = new IconExtractorService(_storage.IconsDirectory);
        _scanner = new AppScannerService();
        _systemHubItems = BuildSystemHubItems();
        _tracker = new RunningAppTracker(
            () => _catalog.Items.Concat(_systemHubItems).ToList(),
            () => _dockWindow.IsVisible || _launchpadOpen);
        _launcher = new AppLauncherService(_tracker);
        _desktopIcons = new DesktopIconService();
        _hotkeys = new GlobalHotkeyService();
        _startup = new StartupRegistryService();
        _updater = new UpdateService();
        _undo = new UndoService(20);

        if (smokeTest)
        {
            HydrateAllIcons();
        }
        else
        {
            HydratePinnedIconsSync();
        }

        _tooltipWindow = new DockTooltipWindow();
        _folderPopupWindow = new FolderPopupWindow(_iconService);
        _systemHubPopupWindow = new SystemHubPopupWindow(_settings);
        _systemHubPopupWindow.SetSystemItems(_systemHubItems);
        _dockWindow = new DockWindow(_settings, _tooltipWindow, _folderPopupWindow, _systemHubPopupWindow);
        _dockWindow.SetOwnWindowPredicate(hWnd => _cachedOwnHandles.Contains(hWnd));
        _launchpadWindow = new LaunchpadWindow(_catalog, _settings, _undo);
        RefreshOwnHandlesCache();

        _occlusion = new OcclusionMonitorService(
            () => _settings,
            () => _dockWindow.GetDockBoundsPx(),
            GetOwnHandles,
            visible => Dispatcher.Invoke(() =>
            {
                _dockWindow.SetSmartVisibility(visible);
                if (visible)
                {
                    _tracker.Refresh();
                }
            }),
            restingDockBoundsPxProvider: () => _dockWindow.GetRestingDockBoundsPx(),
            taskbarInsetChanged: insetPx => Dispatcher.Invoke(() => _dockWindow.SetLiveTaskbarInsetPx(insetPx)));

        WireEvents();

        if (smokeTest)
        {
            RunSmokeTest();
            return;
        }

        _dockWindow.UpdateItems(_catalog.Items);
        _dockWindow.Show();
        _dockWindow.ApplySettings(_settings);
        _dockWindow.Reposition();
        RefreshOwnHandlesCache();

        _activeLaunchpadHotkey = _settings.LaunchpadHotkey;
        _activeDockHotkey = _settings.DockHotkey;
        // Attach hotkeys to dock window handle
        _hotkeys.Attach(_dockWindow.Handle);
        RegisterConfiguredHotkeys(showWarningOnConflict: true);

        // Apply desktop icon preference
        if (_settings.HideDesktopIcons)
        {
            _desktopIcons.SetIconsVisible(false);
        }

        _tray = new TrayIconService(
            onToggleLaunchpad: () => Dispatcher.Invoke(ToggleLaunchpad),
            onToggleDock: () => Dispatcher.Invoke(() => _occlusion.ToggleManualReveal()),
            onToggleDesktopIcons: () => Dispatcher.Invoke(ToggleDesktopIcons),
            onCheckUpdates: () => Dispatcher.Invoke(() => _ = CheckForUpdatesFromTrayAsync()),
            onOpenSettings: () => Dispatcher.Invoke(OpenSettings),
            onExit: () => Dispatcher.Invoke(() => Shutdown(0)));
        _tray.BalloonClicked += () => Dispatcher.Invoke(() =>
        {
            if (_pendingUpdateRelease is not null)
            {
                OpenUpdateDialog(_pendingUpdateRelease);
            }
        });
        _tray.UpdateDesktopIconsMenuState(_settings.HideDesktopIcons);

        foreach (string warning in _storage.ConsumeLoadWarnings())
        {
            _tray.ShowBalloon("DockWindows 提示", warning);
        }

        CheckPendingUpdateRollbackFlag();

        _tracker.Start();
        _occlusion.Start();

        _ = HydrateRemainingIconsAndPruneAsync();

        if (_settings.AutoCheckUpdates)
        {
            _ = RunStartupUpdateCheckAsync();
        }
    }

    private List<DockItem> BuildSystemHubItems() =>
    [
        new() { Id = "hub-thispc", Name = "此电脑", Kind = EntryKind.SystemEntry, SystemKind = SystemEntryKind.ThisPC },
        new() { Id = "hub-settings", Name = "系统设置", Kind = EntryKind.SystemEntry, SystemKind = SystemEntryKind.Settings },
        new() { Id = "hub-recycle", Name = "回收站", Kind = EntryKind.SystemEntry, SystemKind = SystemEntryKind.RecycleBin },
        new() { Id = "hub-control", Name = "控制面板", Kind = EntryKind.SystemEntry, SystemKind = SystemEntryKind.ControlPanel }
    ];

    private void RunSmokeTest()
    {
        try
        {
            _dockWindow.UpdateItems(_catalog.Items);
            _dockWindow.Show();
            _dockWindow.UpdateLayout();
            _dockWindow.Reposition();

            VerifyDockCentering();
            _dockWindow.UpdateItems(_catalog.Items);
            _dockWindow.ApplySettings(_settings);
            _dockWindow.UpdateLayout();
            _dockWindow.Reposition();

            // Exercise all three backdrop modes including 0% transparent pure glass
            DwmGlassHelper.UpdateGlassBackdrop(_dockWindow, GlassBackdropStyle.Clear, 0.0);
            DwmGlassHelper.UpdateGlassBackdrop(_dockWindow, GlassBackdropStyle.Blur, 0.0);
            DwmGlassHelper.UpdateGlassBackdrop(_dockWindow, GlassBackdropStyle.Acrylic, 0.0);
            DwmGlassHelper.UpdateGlassBackdrop(_dockWindow, _settings.BackdropStyle, _settings.DockOpacity);
            DwmGlassHelper.UpdateDockWindowBackdrop(_dockWindow, _settings.BackdropStyle, _settings.DockShape, _settings.DockOpacity);

            _systemHubPopupWindow.SetSystemItems(_systemHubItems);
            _hotkeys.Attach(_dockWindow.Handle);
            _launchpadWindow.RefreshView();

            if (_dockWindow.Handle == 0)
            {
                throw new InvalidOperationException("DockWindow handle failed to initialize.");
            }

            _storage!.SaveSettings(_settings);
            _storage.SaveCatalog(_catalog);

            foreach (var item in _catalog.Items.Concat(_systemHubItems))
            {
                if (item.Icon is null)
                {
                    throw new InvalidOperationException($"Icon was null for item '{item.Name}'.");
                }
            }

            _ = AppScannerService.IsIgnoredShortcutName("Uninstall Test");
            _ = GlobalHotkeyService.TryParseHotkey(_settings.LaunchpadHotkey, out _, out _, out _);

            _dockWindow.Hide();
            Console.WriteLine("DockWindows smoke test passed.");
            Shutdown(0);
        }
        catch (Exception ex)
        {
            _storage?.AppendCrashLog($"SmokeTest failure: {ex}");
            Console.Error.WriteLine($"DockWindows smoke test failed: {ex.Message}");
            Shutdown(1);
        }
    }

    private void VerifyDockCentering()
    {
        var sample = new DockItem
        {
            Id = "smoke-sample",
            Name = "Sample",
            Kind = EntryKind.SystemEntry,
            SystemKind = SystemEntryKind.ThisPC,
            IsPinnedToDock = true,
            DockOrder = 0,
            Icon = _systemHubItems[0].Icon
        };
        _dockWindow.UpdateItems([sample]);

        FrameworkElement[] targets =
        [
            _dockWindow.LeftButtonsPanel,
            _dockWindow.PinnedItemsControl,
            _dockWindow.RightButtonsPanel
        ];

        foreach (var edge in new[] { DockEdge.Bottom, DockEdge.Left })
        {
            bool isVertical = edge is DockEdge.Left or DockEdge.Right;
            double? lockedThickness = null;
            double? prevIconSize = null;

            foreach (var shape in new[] { DockShapeStyle.RoundedRect, DockShapeStyle.Capsule, DockShapeStyle.BottomLine })
            {
                foreach (var density in new[] { DockDensity.Compact, DockDensity.Standard, DockDensity.Comfortable })
                {
                    prevIconSize = null;
                    foreach (double scalePct in new[] { 55.0, 78.0 })
                    {
                        var probe = _settings.Clone();
                        probe.DockEdge = edge;
                        probe.DockShape = shape;
                        probe.DockDensity = density;
                        probe.DockBarSize = 68;
                        probe.DockIconScalePercent = scalePct;
                        _dockWindow.ApplySettings(probe);
                        _dockWindow.UpdateLayout();

                        double thickness = isVertical
                            ? _dockWindow.DockRootBorder.ActualWidth
                            : _dockWindow.DockRootBorder.ActualHeight;
                        if (Math.Abs(thickness - 68.0) > 1.0)
                        {
                            throw new InvalidOperationException(
                                $"Dock thickness changed on {edge}/{shape}/{density}/{scalePct}%: expected 68, got {thickness:F2}.");
                        }
                        lockedThickness ??= thickness;
                        if (Math.Abs(thickness - lockedThickness.Value) > 0.5)
                        {
                            throw new InvalidOperationException(
                                $"Dock thickness varied across shape/density/scale on {edge}/{shape}/{density}/{scalePct}%: {lockedThickness:F2} vs {thickness:F2}.");
                        }

                        if (prevIconSize.HasValue && _dockWindow.IconSize <= prevIconSize.Value)
                        {
                            throw new InvalidOperationException(
                                $"Dock icon size did not grow from 55% to 78% on {edge}/{shape}/{density}.");
                        }
                        prevIconSize = _dockWindow.IconSize;

                        double expected = isVertical
                            ? _dockWindow.DockRootBorder.ActualWidth / 2.0
                            : _dockWindow.DockRootBorder.ActualHeight / 2.0;

                        foreach (var el in targets)
                        {
                            Point center = el.TransformToAncestor(_dockWindow.DockRootBorder)
                                .Transform(new Point(el.ActualWidth / 2.0, el.ActualHeight / 2.0));
                            double actual = isVertical ? center.X : center.Y;
                            if (Math.Abs(actual - expected) > 1.0)
                            {
                                throw new InvalidOperationException(
                                    $"Dock centering check failed for {el.Name} on {edge}/{shape}/{density}/{scalePct}%: expected {expected:F2}, got {actual:F2}.");
                            }
                        }
                    }
                }
            }
        }
    }

    private void WireEvents()
    {
        _systemHubPopupWindow.LaunchItemRequested += (item, forceNew, runAsAdmin) =>
            HandleLaunchItem(item, forceNew, runAsAdmin);
        _systemHubPopupWindow.DesktopIconsToggleRequested += ToggleDesktopIcons;
        _systemHubPopupWindow.TaskbarAutoHideToggleRequested += ToggleTaskbarAutoHide;
        _systemHubPopupWindow.RefreshStatesRequested += () => SyncSystemHubToggleStates();

        _dockWindow.LaunchpadRequested += ToggleLaunchpad;
        _dockWindow.SettingsRequested += OpenSettings;
        _dockWindow.LaunchItemRequested += (item, forceNew, runAsAdmin, allowToggleMinimize, prevFg) =>
            HandleLaunchItem(item, forceNew, runAsAdmin, allowToggleMinimize, prevFg);
        _dockWindow.UnpinRequested += HandleUnpinItem;
        _dockWindow.EditItemRequested += item => OpenItemEditDialog(item, isNew: false);
        _dockWindow.ExternalFilesDropped += (files, insertIndex) =>
            HandleExternalFilesDropped(files, pinToDock: true, insertIndex: insertIndex);
        _dockWindow.ReorderCompleted += HandleDockReorder;
        _dockWindow.BusyStateChanged += busy =>
        {
            _dockBusy = busy;
            UpdateOcclusionKeepRevealed();
        };

        _launchpadWindow.LaunchItemRequested += (item, forceNew, runAsAdmin) =>
            HandleLaunchItem(item, forceNew, runAsAdmin);
        _launchpadWindow.CatalogMutated += SaveAndSyncCatalog;
        _launchpadWindow.SettingsMutated += settings =>
        {
            _settings = settings;
            ScheduleSettingsSave();
            _dockWindow.ApplySettings(_settings);
            _systemHubPopupWindow.ApplySettings(_settings);
        };
        _launchpadWindow.BatchScanRequested += OpenBatchScanDialog;
        _launchpadWindow.SettingsRequested += OpenSettings;
        _launchpadWindow.ExternalFilesDropped += files => HandleExternalFilesDropped(files, pinToDock: false);
        _launchpadWindow.EditItemRequested += item => OpenItemEditDialog(item, isNew: false);
        _launchpadWindow.AddCustomItemRequested += () => OpenItemEditDialog(new DockItem(), isNew: true);
        _launchpadWindow.VisibilityStateChanged += open =>
        {
            _launchpadOpen = open;
            UpdateOcclusionKeepRevealed();
        };
    }

    private void HydrateAllIcons()
    {
        foreach (var item in _catalog.Items)
        {
            item.Icon = _iconService.GetIcon(item);
        }
        foreach (var hubItem in _systemHubItems)
        {
            hubItem.Icon = _iconService.GetIcon(hubItem);
        }
    }

    private void HydratePinnedIconsSync()
    {
        foreach (var item in _catalog.Items.Where(i => i.IsPinnedToDock))
        {
            item.Icon = _iconService.GetIcon(item);
        }
        foreach (var hubItem in _systemHubItems)
        {
            hubItem.Icon = _iconService.GetIcon(hubItem);
        }
    }

    private async Task HydrateRemainingIconsAndPruneAsync()
    {
        try
        {
            var pending = _catalog.Items.Where(i => i.Icon is null).ToList();
            var allSnapshot = _catalog.Items.Concat(_systemHubItems).ToList();

            await StaThreadRunner.RunAsync(_ =>
            {
                var batch = new List<(DockItem Item, System.Windows.Media.ImageSource Icon)>(16);
                foreach (var item in pending)
                {
                    var icon = _iconService.GetIcon(item);
                    batch.Add((item, icon));
                    if (batch.Count >= 16)
                    {
                        var flush = batch.ToList();
                        batch.Clear();
                        Dispatcher.BeginInvoke(() =>
                        {
                            foreach (var (target, bmp) in flush)
                            {
                                target.Icon = bmp;
                            }
                        });
                    }
                }
                if (batch.Count > 0)
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        foreach (var (target, bmp) in batch)
                        {
                            target.Icon = bmp;
                        }
                    });
                }

                _iconService.PruneOrphanDiskCache(allSnapshot);
                return true;
            });
        }
        catch
        {
            // Non-fatal background hydration/pruning error.
        }
    }

    private void SaveAndSyncCatalog()
    {
        HydrateAllIcons();
        _storage!.SaveCatalog(_catalog);
        _dockWindow.UpdateItems(_catalog.Items);
        _launchpadWindow.SetCatalog(_catalog);
        _tracker.Refresh();
    }

    private void ScheduleSettingsSave()
    {
        _settingsSaveTimer.Stop();
        _settingsSaveTimer.Start();
    }

    private void ApplyLiveSettings(AppSettings updated)
    {
        bool desktopChanged = _settings.HideDesktopIcons != updated.HideDesktopIcons;

        string preservedLpHotkey = _settings.LaunchpadHotkey;
        string preservedDockHotkey = _settings.DockHotkey;
        _settings = updated;
        _settings.LaunchpadHotkey = preservedLpHotkey;
        _settings.DockHotkey = preservedDockHotkey;
        ScheduleSettingsSave();

        _dockWindow.ApplySettings(_settings);
        _systemHubPopupWindow.ApplySettings(_settings);
        _launchpadWindow.ApplySettings(_settings);

        if (desktopChanged)
        {
            _desktopIcons.SetIconsVisible(!_settings.HideDesktopIcons);
            _tray?.UpdateDesktopIconsMenuState(_settings.HideDesktopIcons);
            SyncSystemHubToggleStates();
            _settingsWindow?.SyncDesktopIconsCheckbox(_settings.HideDesktopIcons);
        }
    }

    private void HandleLaunchItem(
        DockItem item,
        bool forceNewInstance,
        bool runAsAdmin,
        bool allowToggleMinimize = false,
        nint foregroundBeforeClick = 0)
    {
        bool ok = _launcher.Launch(item, forceNewInstance, runAsAdmin, allowToggleMinimize, foregroundBeforeClick);
        if (!ok)
        {
            _tray?.ShowBalloon("DockWindows", $"无法打开「{item.Name}」，请检查路径或权限。");
        }
    }

    private void HandleUnpinItem(DockItem item)
    {
        _undo.PushSnapshot($"取消固定「{item.Name}」", _catalog);
        item.IsPinnedToDock = false;
        SaveAndSyncCatalog();
        _launchpadWindow.ShowStatus($"已将「{item.Name}」从 Dock 取消固定", showUndo: true);
    }

    private void HandleDockReorder(List<string> orderedIds)
    {
        for (int i = 0; i < orderedIds.Count; i++)
        {
            var match = _catalog.Items.FirstOrDefault(x => x.Id == orderedIds[i]);
            if (match is not null)
            {
                match.DockOrder = i;
            }
        }
        _storage!.SaveCatalog(_catalog);
    }

    private void HandleExternalFilesDropped(string[] paths, bool pinToDock, int? insertIndex = null)
    {
        int addedNewCount = 0;
        int pinnedExistingCount = 0;
        int nextOrder = _catalog.Items.Where(i => i.IsPinnedToDock).Select(i => i.DockOrder).DefaultIfEmpty(-1).Max() + 1;
        var newlyPinned = new List<DockItem>();

        foreach (string path in paths)
        {
            var candidate = AppScannerService.CreateItemFromDroppedPath(path);
            if (candidate is null)
            {
                continue;
            }

            var (addedNew, pinnedExisting, targetItem) = AppScannerService.MergeDroppedItem(
                _catalog.Items,
                candidate,
                pinToDock,
                ref nextOrder,
                path);

            if (addedNew)
            {
                targetItem.Icon = _iconService.GetIcon(targetItem);
                addedNewCount++;
                if (pinToDock)
                {
                    newlyPinned.Add(targetItem);
                }
            }
            else if (pinnedExisting)
            {
                pinnedExistingCount++;
                if (pinToDock)
                {
                    newlyPinned.Add(targetItem);
                }
            }
        }

        if (pinToDock && insertIndex.HasValue && newlyPinned.Count > 0)
        {
            AppScannerService.ApplyPinnedInsertionOrder(_catalog.Items, newlyPinned, insertIndex);
        }

        if (addedNewCount > 0 || pinnedExistingCount > 0)
        {
            SaveAndSyncCatalog();
            if (_launchpadWindow.IsVisible)
            {
                string message = (addedNewCount, pinnedExistingCount) switch
                {
                    ( > 0, > 0) => $"已新增 {addedNewCount} 个入口，并将 {pinnedExistingCount} 个已有入口固定到 Dock",
                    ( > 0, 0) => $"已添加 {addedNewCount} 个入口",
                    _ => $"已将 {pinnedExistingCount} 个已有入口固定到 Dock"
                };
                _launchpadWindow.ShowStatus(message);
            }
        }
        else if (_launchpadWindow.IsVisible && paths.Length > 0)
        {
            _launchpadWindow.ShowStatus("所选入口已存在，未重复添加");
        }
    }

    private void OpenBatchScanDialog()
    {
        _dialogOpen = true;
        UpdateOcclusionKeepRevealed();
        try
        {
            var existingSnapshot = _catalog.Items.Select(i => i.Clone()).ToList();
            var dlg = new BatchScanDialog(
                ct =>
                {
                    ct.ThrowIfCancellationRequested();
                    return _scanner.ScanInstalledApps(existingSnapshot);
                },
                _catalog.Categories);
            if (_launchpadWindow.IsVisible)
            {
                dlg.Owner = _launchpadWindow;
            }

            if (dlg.ShowDialog() == true && dlg.SelectedCandidates.Count > 0)
            {
                _undo.PushSnapshot($"批量导入 {dlg.SelectedCandidates.Count} 个应用", _catalog);
                foreach (var c in dlg.SelectedCandidates)
                {
                    var item = c.ToDockItem();
                    item.Icon = _iconService.GetIcon(item);
                    _catalog.Items.Add(item);
                }
                SaveAndSyncCatalog();
                _launchpadWindow.ShowStatus($"已导入 {dlg.SelectedCandidates.Count} 个应用");
            }
        }
        finally
        {
            _dialogOpen = false;
            UpdateOcclusionKeepRevealed();
        }
    }

    private void OpenItemEditDialog(DockItem item, bool isNew)
    {
        _dialogOpen = true;
        UpdateOcclusionKeepRevealed();
        try
        {
            var working = isNew ? item : item.Clone();
            var dlg = new ItemEditDialog(working, _catalog.Categories, _iconService, isNew);
            if (_launchpadWindow.IsVisible)
            {
                dlg.Owner = _launchpadWindow;
            }

            if (dlg.ShowDialog() == true)
            {
                if (isNew)
                {
                    _undo.PushSnapshot($"添加「{working.Name}」", _catalog);
                    if (working.IsPinnedToDock)
                    {
                        working.DockOrder = _catalog.Items.Where(i => i.IsPinnedToDock).Select(i => i.DockOrder).DefaultIfEmpty(-1).Max() + 1;
                    }
                    _catalog.Items.Add(working);
                }
                else
                {
                    _undo.PushSnapshot($"编辑「{item.Name}」", _catalog);
                    int idx = _catalog.Items.IndexOf(item);
                    if (idx >= 0)
                    {
                        if (working.IsPinnedToDock && !item.IsPinnedToDock)
                        {
                            working.DockOrder = _catalog.Items.Where(i => i.IsPinnedToDock).Select(i => i.DockOrder).DefaultIfEmpty(-1).Max() + 1;
                        }
                        _catalog.Items[idx] = working;
                    }
                }
                SaveAndSyncCatalog();
            }
        }
        finally
        {
            _dialogOpen = false;
            UpdateOcclusionKeepRevealed();
        }
    }

    private void OpenSettings()
    {
        if (_settingsWindow is not null)
        {
            _settingsWindow.Activate();
            return;
        }

        StartupMode cachedStartup = _settings.StartupMode;
        _settingsWindow = new SettingsWindow(
            _settings,
            _storage!.DataDirectory,
            cachedStartup,
            ApplyLiveSettings,
            (lpKey, dockKey) => TryApplyHotkeys(lpKey, dockKey, showWarningBalloon: false),
            async mode =>
            {
                var res = await Task.Run(() => _startup.ApplyMode(mode));
                _settings.StartupMode = res.ActiveMode;
                _storage.SaveSettings(_settings);
                return res;
            },
            () => _updater.CheckForUpdatesAsync(),
            OpenUpdateDialog);
        _settingsWindow.Closed += (_, _) =>
        {
            _settingsWindow = null;
            _settingsSaveTimer.Stop();
            _storage.SaveSettings(_settings);
            UpdateOcclusionKeepRevealed();
        };

        UpdateOcclusionKeepRevealed();
        _settingsWindow.Show();
        _settingsWindow.Activate();

        _ = Task.Run(() => _startup.GetActiveMode()).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully)
            {
                var actual = t.Result;
                Dispatcher.BeginInvoke(() =>
                {
                    if (_settings.StartupMode != actual)
                    {
                        _settings.StartupMode = actual;
                        ScheduleSettingsSave();
                    }
                    _settingsWindow?.SyncStartupModeFromSystem(actual);
                });
            }
        });
    }

    private void ToggleLaunchpad()
    {
        _launchpadWindow.TogglePanel();
    }

    private void ToggleDesktopIcons()
    {
        _settings.HideDesktopIcons = !_settings.HideDesktopIcons;
        _desktopIcons.SetIconsVisible(!_settings.HideDesktopIcons);
        _tray?.UpdateDesktopIconsMenuState(_settings.HideDesktopIcons);
        SyncSystemHubToggleStates();
        _settingsWindow?.SyncDesktopIconsCheckbox(_settings.HideDesktopIcons);
        _storage!.SaveSettings(_settings);
    }

    private void ToggleTaskbarAutoHide()
    {
        bool next = !MonitorHelper.IsTaskbarAutoHideEnabled();
        bool actual = MonitorHelper.SetTaskbarAutoHide(next);
        _dockWindow.SetLiveTaskbarInsetPx(0);
        _dockWindow.Reposition();
        SyncSystemHubToggleStates(actual);
    }

    private void SyncSystemHubToggleStates(bool? knownTaskbarAutoHide = null)
    {
        _systemHubPopupWindow.UpdateToggleStates(
            _settings.HideDesktopIcons,
            knownTaskbarAutoHide ?? MonitorHelper.IsTaskbarAutoHideEnabled());
    }

    private (bool Success, string Message) TryApplyHotkeys(string launchpadHotkey, string dockHotkey, bool showWarningBalloon)
    {
        if (!GlobalHotkeyService.TryParseHotkey(launchpadHotkey, out uint mod1, out uint vk1, out string? err1))
        {
            return (false, $"启动台快捷键无效：{err1}");
        }
        if (!GlobalHotkeyService.TryParseHotkey(dockHotkey, out uint mod2, out uint vk2, out string? err2))
        {
            return (false, $"Dock 快捷键无效：{err2}");
        }
        if (mod1 == mod2 && vk1 == vk2)
        {
            return (false, "启动台快捷键与 Dock 快捷键不能相同");
        }

        _hotkeys.UnregisterAll();
        var warnings = new List<string>();
        bool ok1 = _hotkeys.Register(launchpadHotkey, ToggleLaunchpad, out _, out string? regErr1);
        if (!ok1 && regErr1 is not null)
        {
            warnings.Add(regErr1);
        }
        bool ok2 = _hotkeys.Register(dockHotkey, () => _occlusion.ToggleManualReveal(), out _, out string? regErr2);
        if (!ok2 && regErr2 is not null)
        {
            warnings.Add(regErr2);
        }

        if (!ok1 || !ok2)
        {
            // Roll back to previously active hotkeys so user never loses working bindings
            _hotkeys.UnregisterAll();
            _hotkeys.Register(_activeLaunchpadHotkey, ToggleLaunchpad, out _, out _);
            _hotkeys.Register(_activeDockHotkey, () => _occlusion.ToggleManualReveal(), out _, out _);
            string msg = $"{string.Join("；", warnings)}（已保留原有快捷键）";
            if (showWarningBalloon)
            {
                _tray?.ShowBalloon("DockWindows 快捷键提示", msg);
            }
            return (false, msg);
        }

        _activeLaunchpadHotkey = launchpadHotkey;
        _activeDockHotkey = dockHotkey;
        _settings.LaunchpadHotkey = launchpadHotkey;
        _settings.DockHotkey = dockHotkey;
        ScheduleSettingsSave();
        return (true, "快捷键已注册并生效");
    }

    private void RegisterConfiguredHotkeys(bool showWarningOnConflict)
    {
        _hotkeys.UnregisterAll();
        var warnings = new List<string>();

        if (!_hotkeys.Register(_settings.LaunchpadHotkey, ToggleLaunchpad, out _, out string? err1) && err1 is not null)
        {
            warnings.Add(err1);
        }
        if (!_hotkeys.Register(_settings.DockHotkey, () => _occlusion.ToggleManualReveal(), out _, out string? err2) && err2 is not null)
        {
            warnings.Add(err2);
        }

        if (showWarningOnConflict && warnings.Count > 0)
        {
            _tray?.ShowBalloon("DockWindows 快捷键提示", string.Join("；", warnings));
        }
    }

    private async Task RunStartupUpdateCheckAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4));
            var result = await _updater.CheckForUpdatesAsync();
            if (result.Status == UpdateCheckStatus.UpdateAvailable && result.LatestRelease is not null)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    _pendingUpdateRelease = result.LatestRelease;
                    _tray?.ShowBalloon("DockWindows 发现新版本", result.Message + "，点击此处或使用弹窗更新。");
                    OpenUpdateDialog(result.LatestRelease);
                });
            }
        }
        catch
        {
            // Startup update check stays completely silent on errors.
        }
    }

    private async Task CheckForUpdatesFromTrayAsync()
    {
        var result = await _updater.CheckForUpdatesAsync();
        await Dispatcher.InvokeAsync(() =>
        {
            if (result.Status == UpdateCheckStatus.UpdateAvailable && result.LatestRelease is not null)
            {
                _pendingUpdateRelease = result.LatestRelease;
                OpenUpdateDialog(result.LatestRelease);
            }
            else
            {
                _tray?.ShowBalloon("DockWindows 更新检查", result.Message);
            }
        });
    }

    private void CheckPendingUpdateRollbackFlag()
    {
        if (_storage is null)
        {
            return;
        }

        try
        {
            string flagPath = System.IO.Path.Combine(_storage.DataDirectory, UpdateService.FailureFlagFileName);
            if (System.IO.File.Exists(flagPath))
            {
                string msg = System.IO.File.ReadAllText(flagPath).Trim();
                System.IO.File.Delete(flagPath);
                if (!string.IsNullOrWhiteSpace(msg))
                {
                    _tray?.ShowBalloon("DockWindows 更新已回滚", msg);
                }
            }
        }
        catch
        {
            // Ignore non-fatal flag read errors.
        }

        try
        {
            string staleBackup = System.IO.Path.Combine(AppContext.BaseDirectory, UpdateService.RollbackBackupFolderName);
            if (System.IO.Directory.Exists(staleBackup) && !System.IO.Directory.EnumerateFileSystemEntries(staleBackup).Any())
            {
                System.IO.Directory.Delete(staleBackup, recursive: false);
            }
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }

    private void OpenUpdateDialog(ReleaseInfo release)
    {
        if (_updateDialog is not null)
        {
            _updateDialog.Activate();
            return;
        }

        _pendingUpdateRelease = release;
        _updateDialog = new UpdateDialog(
            _updater,
            release,
            UpdateService.GetCurrentVersion(),
            () => Dispatcher.Invoke(() => Shutdown(0)),
            _storage?.DataDirectory);
        _updateDialog.Closed += (_, _) =>
        {
            _updateDialog = null;
            UpdateOcclusionKeepRevealed();
        };

        UpdateOcclusionKeepRevealed();
        _updateDialog.Show();
        _updateDialog.Activate();
    }

    private void UpdateOcclusionKeepRevealed()
    {
        RefreshOwnHandlesCache();
        _occlusion.SetKeepRevealed(
            _dockBusy || _launchpadOpen || _settingsWindow is not null || _updateDialog is not null || _dialogOpen);
    }

    private void RefreshOwnHandlesCache()
    {
        var set = new HashSet<nint>();
        if (_dockWindow is not null && _dockWindow.Handle != 0) set.Add(_dockWindow.Handle);
        if (_tooltipWindow is not null && _tooltipWindow.Handle != 0) set.Add(_tooltipWindow.Handle);
        if (_folderPopupWindow is not null && _folderPopupWindow.Handle != 0) set.Add(_folderPopupWindow.Handle);
        if (_systemHubPopupWindow is not null && _systemHubPopupWindow.Handle != 0) set.Add(_systemHubPopupWindow.Handle);
        if (_launchpadWindow is not null && _launchpadWindow.Handle != 0) set.Add(_launchpadWindow.Handle);
        if (_settingsWindow is not null)
        {
            nint sw = new System.Windows.Interop.WindowInteropHelper(_settingsWindow).Handle;
            if (sw != 0) set.Add(sw);
        }
        if (_updateDialog is not null)
        {
            nint uw = new System.Windows.Interop.WindowInteropHelper(_updateDialog).Handle;
            if (uw != 0) set.Add(uw);
        }
        _cachedOwnHandles = set;
    }

    private HashSet<nint> GetOwnHandles() => _cachedOwnHandles;

    private void RegisterExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            _storage?.AppendCrashLog($"DispatcherUnhandledException: {args.Exception}");

            string key = $"{args.Exception.GetType().FullName}:{args.Exception.Message}";
            var now = DateTime.UtcNow;
            bool shouldShow = !_showingExceptionDialog
                              && (key != _lastExceptionKey || (now - _lastExceptionDialogUtc).TotalSeconds >= 30);

            if (shouldShow)
            {
                _showingExceptionDialog = true;
                _lastExceptionKey = key;
                _lastExceptionDialogUtc = now;
                try
                {
                    MessageBox.Show($"DockWindows 遇到未处理的异常，详情已记录至 data/crash.log：\n{args.Exception.Message}",
                        "DockWindows", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                finally
                {
                    _showingExceptionDialog = false;
                }
            }

            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            _storage?.AppendCrashLog($"UnhandledException: {args.ExceptionObject}");
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _storage?.AppendCrashLog($"UnobservedTaskException: {args.Exception}");
            args.SetObserved();
        };
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _settingsSaveTimer?.Stop();
            _storage?.SaveSettings(_settings);

            _occlusion?.Dispose();
            _tracker?.Dispose();
            _hotkeys?.Dispose();
            _tray?.Dispose();

            if (_settings is { RestoreDesktopIconsOnExit: true })
            {
                _desktopIcons?.RestoreIfChanged();
            }

            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
        }
        catch
        {
            // Ignore shutdown cleanup errors.
        }
        base.OnExit(e);
    }
}
