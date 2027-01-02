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
    private TaskbarVisibilityService _taskbarVisibility = null!;
    private SystemStatusService _systemStatus = null!;
    private SystemTrayProxyService _trayProxy = null!;
    private ShellTrayHostService _shellTrayHost = null!;
    private GlobalHotkeyService _hotkeys = null!;
    private StartupRegistryService _startup = null!;
    private UpdateService _updater = null!;
    private UndoService _undo = null!;
    private TrayIconService? _tray;
    private DispatcherTimer _settingsSaveTimer = null!;
    private DispatcherTimer _clockTimer = null!;
    private DispatcherTimer _statusTimer = null!;
    private int _lastClockMinute = -1;

    private CatalogData _catalog = null!;
    private AppSettings _settings = null!;
    private List<DockItem> _systemHubItems = [];
    private ReleaseInfo? _pendingUpdateRelease;

    private DockTooltipWindow _tooltipWindow = null!;
    private FolderPopupWindow _folderPopupWindow = null!;
    private SystemHubPopupWindow _systemHubPopupWindow = null!;
    private WindowPreviewPopupWindow _windowPreviewPopupWindow = null!;
    private TrayOverflowPopupWindow _trayOverflowPopupWindow = null!;
    private DockWindow _dockWindow = null!;
    private LaunchpadWindow _launchpadWindow = null!;
    private SettingsWindow? _settingsWindow;
    private UpdateDialog? _updateDialog;

    private bool _dockBusy;
    private bool _launchpadOpen;
    private bool _dialogOpen;
    private string _activeLaunchpadHotkey = "Alt+Space";
    private string _activeDockHotkey = "Alt+D";
    private string _activeRestoreTaskbarHotkey = "Ctrl+Alt+Shift+T";
    private bool _showingExceptionDialog;
    private DateTime _lastExceptionDialogUtc = DateTime.MinValue;
    private string _lastExceptionKey = string.Empty;
    private HashSet<nint> _cachedOwnHandles = [];

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        RegisterExceptionHandlers();

        bool restoreTaskbarOnly = e.Args.Any(a => string.Equals(a, "--restore-taskbar", StringComparison.OrdinalIgnoreCase));
        if (restoreTaskbarOnly)
        {
            TaskbarVisibilityService.RestoreAllNativeTaskbars();
            try
            {
                var restoreStorage = new PortableStorageService();
                TaskbarVisibilityService.DeleteStateFile(restoreStorage.DataDirectory);
            }
            catch
            {
                // Ignore state file cleanup errors during emergency restore.
            }
            Shutdown(0);
            return;
        }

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
            () => _dockWindow.IsVisible || _launchpadOpen,
            hWnd => _cachedOwnHandles.Contains(hWnd));
        _launcher = new AppLauncherService(_tracker);
        _desktopIcons = new DesktopIconService();
        _taskbarVisibility = new TaskbarVisibilityService(_storage.DataDirectory);
        _systemStatus = new SystemStatusService();
        _trayProxy = new SystemTrayProxyService(_iconService);
        _shellTrayHost = new ShellTrayHostService();
        _hotkeys = new GlobalHotkeyService();

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClockIfMinuteChanged(force: false);

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
        _statusTimer.Tick += (_, _) =>
        {
            if (_settings.TaskbarReplacementMode && _dockWindow.IsVisible)
            {
                RefreshSystemStatus();
            }
        };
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
        _windowPreviewPopupWindow = new WindowPreviewPopupWindow(_settings);
        _trayOverflowPopupWindow = new TrayOverflowPopupWindow(_settings);
        _dockWindow = new DockWindow(
            _settings,
            _tooltipWindow,
            _folderPopupWindow,
            _systemHubPopupWindow,
            _windowPreviewPopupWindow,
            _trayOverflowPopupWindow,
            item => _tracker.GetRunningWindows(item),
            () => _taskbarVisibility.IsTargetTaskbarHidden);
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
            taskbarInsetChanged: insetPx => Dispatcher.Invoke(() => _dockWindow.SetLiveTaskbarInsetPx(insetPx)),
            isTargetTaskbarHiddenProvider: () => _taskbarVisibility.IsTargetTaskbarHidden);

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
        _activeRestoreTaskbarHotkey = _settings.RestoreTaskbarHotkey;
        // Attach hotkeys to dock window handle
        _hotkeys.Attach(_dockWindow.Handle);
        RegisterConfiguredHotkeys(showWarningOnConflict: true);

        // Apply desktop icon preference
        if (_settings.HideDesktopIcons)
        {
            _desktopIcons.SetIconsVisible(false);
        }

        // Apply taskbar replacement preference if enabled (never in smoke test)
        if (_settings.TaskbarReplacementMode)
        {
            _taskbarVisibility.Apply(true, MonitorHelper.GetTargetMonitor(_settings.MonitorDeviceName));
            _dockWindow.Reposition();
        }
        SyncPhase2Timers();

        _tray = new TrayIconService(
            onToggleLaunchpad: () => Dispatcher.Invoke(ToggleLaunchpad),
            onToggleDock: () => Dispatcher.Invoke(() => _occlusion.ToggleManualReveal()),
            onToggleDesktopIcons: () => Dispatcher.Invoke(ToggleDesktopIcons),
            onToggleTaskbarReplacement: () => Dispatcher.Invoke(ToggleTaskbarReplacement),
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
        _tray.UpdateTaskbarReplacementMenuState(_settings.TaskbarReplacementMode);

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
            _windowPreviewPopupWindow.ApplySettings(_settings);
            _windowPreviewPopupWindow.ClosePopup();
            _trayOverflowPopupWindow.ApplySettings(_settings);
            _trayOverflowPopupWindow.ClosePopup();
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

            var launchpadProbeSettings = _settings.Clone();
            launchpadProbeSettings.LaunchpadOpacity = 0.42;
            launchpadProbeSettings.LaunchpadIconSize = 64;
            var launchpadProbeWindow = new LaunchpadWindow(new CatalogData(), launchpadProbeSettings, _undo);
            try
            {
                if (Math.Abs(launchpadProbeSettings.LaunchpadOpacity - 0.42) > 0.001
                    || Math.Abs(launchpadProbeSettings.LaunchpadIconSize - 64) > 0.001)
                {
                    throw new InvalidOperationException(
                        $"LaunchpadWindow constructor mutated settings: opacity={launchpadProbeSettings.LaunchpadOpacity}, iconSize={launchpadProbeSettings.LaunchpadIconSize}.");
                }
            }
            finally
            {
                launchpadProbeWindow.Close();
            }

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

        // Verify thickness lock & centering with an unpinned running app item shown
        var probeRun = _settings.Clone();
        probeRun.DockEdge = DockEdge.Bottom;
        probeRun.DockBarSize = 68;
        probeRun.DockIconScalePercent = 68;
        probeRun.ShowUnpinnedRunningApps = true;
        _dockWindow.ApplySettings(probeRun);
        var fakeGroup = new RunningAppGroup(
            "smoke:notepad",
            "Notepad",
            string.Empty,
            IsUwpHost: false,
            IsForeground: true,
            Windows: [new RunningWindowInfo(0, 0, string.Empty, "notepad.exe", "Notepad", false, false, true, "smoke:notepad")]);
        _dockWindow.SyncRunningItems([fakeGroup], _ => _systemHubItems[0].Icon!, _catalog.Items);
        _dockWindow.UpdateLayout();
        double runThickness = _dockWindow.DockRootBorder.ActualHeight;
        if (Math.Abs(runThickness - 68.0) > 1.0)
        {
            throw new InvalidOperationException($"Dock thickness changed with unpinned running item: expected 68, got {runThickness:F2}.");
        }
        double runExpectedCenter = _dockWindow.DockRootBorder.ActualHeight / 2.0;
        foreach (var el in targets)
        {
            Point center = el.TransformToAncestor(_dockWindow.DockRootBorder)
                .Transform(new Point(el.ActualWidth / 2.0, el.ActualHeight / 2.0));
            if (Math.Abs(center.Y - runExpectedCenter) > 1.0)
            {
                throw new InvalidOperationException(
                    $"Dock centering check with running item failed for {el.Name}: expected {runExpectedCenter:F2}, got {center.Y:F2}.");
            }
        }
        _dockWindow.SyncRunningItems([], _ => _systemHubItems[0].Icon!, _catalog.Items);

        // Verify thickness lock & centering in full TaskbarReplacementMode (horizontal & vertical)
        var sampleStatus = new SystemStatusSnapshot(
            new AudioStatus(true, 65, false),
            new NetworkStatus(NetworkStatusKind.Wifi, "Wi-Fi 已连接"),
            new BatteryStatus(true, 82, false));
        _dockWindow.UpdateClockDisplay(new DateTime(2027, 1, 2, 12, 34, 0));
        _dockWindow.UpdateSystemStatusDisplay(sampleStatus);

        foreach (var repEdge in new[] { DockEdge.Bottom, DockEdge.Left })
        {
            bool repVertical = repEdge is DockEdge.Left or DockEdge.Right;
            var repProbe = _settings.Clone();
            repProbe.TaskbarReplacementMode = true;
            repProbe.DockEdge = repEdge;
            repProbe.DockBarSize = 68;
            repProbe.DockIconScalePercent = 68;
            _dockWindow.ApplySettings(repProbe);
            _dockWindow.UpdateLayout();

            double repThickness = repVertical
                ? _dockWindow.DockRootBorder.ActualWidth
                : _dockWindow.DockRootBorder.ActualHeight;
            if (Math.Abs(repThickness - 68.0) > 1.0)
            {
                throw new InvalidOperationException(
                    $"Replacement mode dock thickness drifted on {repEdge}: expected 68, got {repThickness:F2}.");
            }
            double repExpectedCenter = repVertical
                ? _dockWindow.DockRootBorder.ActualWidth / 2.0
                : _dockWindow.DockRootBorder.ActualHeight / 2.0;
            foreach (var el in targets)
            {
                Point center = el.TransformToAncestor(_dockWindow.DockRootBorder)
                    .Transform(new Point(el.ActualWidth / 2.0, el.ActualHeight / 2.0));
                double actual = repVertical ? center.X : center.Y;
                if (Math.Abs(actual - repExpectedCenter) > 1.0)
                {
                    throw new InvalidOperationException(
                        $"Replacement mode centering failed for {el.Name} on {repEdge}: expected {repExpectedCenter:F2}, got {actual:F2}.");
                }
            }
        }
        _dockWindow.ApplySettings(_settings);
    }

    private void WireEvents()
    {
        _systemHubPopupWindow.LaunchItemRequested += (item, forceNew, runAsAdmin) =>
            HandleLaunchItem(item, forceNew, runAsAdmin);
        _systemHubPopupWindow.DesktopIconsToggleRequested += ToggleDesktopIcons;
        _systemHubPopupWindow.TaskbarAutoHideToggleRequested += ToggleTaskbarAutoHide;
        _systemHubPopupWindow.TaskbarReplacementToggleRequested += ToggleTaskbarReplacement;
        _systemHubPopupWindow.RestoreTaskbarRequested += EmergencyRestoreTaskbar;
        _systemHubPopupWindow.ExitRequested += () => Shutdown(0);
        _systemHubPopupWindow.RefreshStatesRequested += () => SyncSystemHubToggleStates();

        _windowPreviewPopupWindow.WindowActivatedRequested += hWnd => NativeMethods.RestoreAndFocusWindow(hWnd);
        _windowPreviewPopupWindow.WindowCloseRequested += hWnd => _tracker.CloseWindow(hWnd);

        _shellTrayHost.IconsChanged += items => Dispatcher.BeginInvoke(() => _trayOverflowPopupWindow.SetItems(items));

        _trayOverflowPopupWindow.OpeningRequested += () => _shellTrayHost.StartSession();
        _trayOverflowPopupWindow.RefreshRequested += () => _shellTrayHost.StartSession();
        _trayOverflowPopupWindow.PopupOpenChanged += open =>
        {
            if (!open)
            {
                _shellTrayHost.ScheduleStopSession(1500);
            }
        };
        _trayOverflowPopupWindow.IconActionRequested += (entry, action, x, y) =>
            _shellTrayHost.DispatchMouseAction(entry, action, x, y);
        _trayOverflowPopupWindow.OpenNativeTrayRequested += OpenNativeTrayWithAvoidance;

        _tracker.UnpinnedGroupsChanged += groups => Dispatcher.BeginInvoke(() => SyncDockRunningItems(groups));

        _dockWindow.LaunchpadRequested += ToggleLaunchpad;
        _dockWindow.SettingsRequested += OpenSettings;
        _dockWindow.StartMenuRequested += () =>
        {
            _taskbarVisibility.NotifyShellActionGrace(TimeSpan.FromSeconds(2));
            _systemStatus.OpenStartMenu();
            _systemStatus.TryRepositionStartMenuAboveDock(
                _dockWindow.GetDockBoundsPx(),
                MonitorHelper.GetTargetMonitor(_settings.MonitorDeviceName).BoundsPx,
                _settings.DockEdge);
        };
        _dockWindow.SystemQuickSettingsRequested += () =>
        {
            _taskbarVisibility.NotifyShellActionGrace(TimeSpan.FromSeconds(2));
            _systemStatus.OpenQuickSettings();
        };
        _dockWindow.ClockNotificationRequested += () =>
        {
            _taskbarVisibility.NotifyShellActionGrace(TimeSpan.FromSeconds(2));
            _systemStatus.OpenNotificationCenter();
        };
        _dockWindow.ShowDesktopRequested += () => _systemStatus.ToggleShowDesktop();
        _dockWindow.VolumeWheelDeltaRequested += delta =>
        {
            var audio = _systemStatus.AdjustVolumeByDelta(delta);
            var snap = new SystemStatusSnapshot(audio, _systemStatus.GetNetworkStatus(), _systemStatus.GetBatteryStatus());
            _dockWindow.UpdateSystemStatusDisplay(snap, refreshTooltipIfHovered: true);
        };
        _dockWindow.VolumeMuteToggleRequested += () =>
        {
            var audio = _systemStatus.ToggleMute();
            var snap = new SystemStatusSnapshot(audio, _systemStatus.GetNetworkStatus(), _systemStatus.GetBatteryStatus());
            _dockWindow.UpdateSystemStatusDisplay(snap, refreshTooltipIfHovered: true);
        };
        _dockWindow.LaunchItemRequested += (item, forceNew, runAsAdmin, allowToggleMinimize, prevFg) =>
            HandleLaunchItem(item, forceNew, runAsAdmin, allowToggleMinimize, prevFg);
        _dockWindow.UnpinRequested += HandleUnpinItem;
        _dockWindow.PinRunningItemRequested += HandlePinRunningItem;
        _dockWindow.CloseWindowRequested += hWnd => _tracker.CloseWindow(hWnd);
        _dockWindow.CloseAllWindowsRequested += item => _tracker.CloseAllWindows(item);
        _dockWindow.ToggleTaskbarReplacementRequested += ToggleTaskbarReplacement;
        _dockWindow.ToggleAlwaysAutoHideRequested += ToggleAlwaysAutoHide;
        _dockWindow.RestoreTaskbarNowRequested += EmergencyRestoreTaskbar;
        _dockWindow.ExitAppRequested += () => Shutdown(0);
        _dockWindow.TaskbarCreatedReceived += () =>
        {
            if (_shellTrayHost.IsBroadcastingTaskbarCreated)
            {
                return;
            }
            if (_settings.TaskbarReplacementMode)
            {
                _taskbarVisibility.OnExplorerTaskbarCreated(MonitorHelper.GetTargetMonitor(_settings.MonitorDeviceName));
                _dockWindow.Reposition();
            }
        };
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
            _windowPreviewPopupWindow.ApplySettings(_settings);
            _trayOverflowPopupWindow.ApplySettings(_settings);
            _settingsWindow?.SyncFromLaunchpad(_settings);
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
        bool taskbarReplaceChanged = _settings.TaskbarReplacementMode != updated.TaskbarReplacementMode;
        bool monitorChanged = !string.Equals(_settings.MonitorDeviceName, updated.MonitorDeviceName, StringComparison.OrdinalIgnoreCase);
        bool runningZoneChanged = _settings.EffectiveShowUnpinnedRunningApps != updated.EffectiveShowUnpinnedRunningApps;

        string preservedLpHotkey = _settings.LaunchpadHotkey;
        string preservedDockHotkey = _settings.DockHotkey;
        string preservedRestoreHotkey = _settings.RestoreTaskbarHotkey;
        _settings = updated;
        _settings.LaunchpadHotkey = preservedLpHotkey;
        _settings.DockHotkey = preservedDockHotkey;
        _settings.RestoreTaskbarHotkey = preservedRestoreHotkey;
        ScheduleSettingsSave();

        if (taskbarReplaceChanged || (monitorChanged && _settings.TaskbarReplacementMode))
        {
            _taskbarVisibility.Apply(_settings.TaskbarReplacementMode, MonitorHelper.GetTargetMonitor(_settings.MonitorDeviceName));
            _dockWindow.SetLiveTaskbarInsetPx(0);
            _tray?.UpdateTaskbarReplacementMenuState(_settings.TaskbarReplacementMode);
            SyncSystemHubToggleStates();
            _settingsWindow?.SyncTaskbarReplacementCheckbox(_settings.TaskbarReplacementMode);
        }

        _dockWindow.ApplySettings(_settings);
        _systemHubPopupWindow.ApplySettings(_settings);
        _windowPreviewPopupWindow.ApplySettings(_settings);
        _trayOverflowPopupWindow.ApplySettings(_settings);
        _launchpadWindow.ApplySettings(_settings);

        if (taskbarReplaceChanged)
        {
            SyncPhase2Timers();
        }

        if (runningZoneChanged || taskbarReplaceChanged)
        {
            SyncDockRunningItems(_tracker.UnpinnedRunningGroups);
        }

        if (!_settings.EffectiveShowWindowThumbnails)
        {
            _windowPreviewPopupWindow.ClosePopup();
        }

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

    private void HandlePinRunningItem(DockItem transientItem)
    {
        int nextOrder = _catalog.Items.Where(i => i.IsPinnedToDock).Select(i => i.DockOrder).DefaultIfEmpty(-1).Max() + 1;
        DockItem? existing = null;
        if (!string.IsNullOrWhiteSpace(transientItem.TargetPath))
        {
            existing = _catalog.Items.FirstOrDefault(i =>
                i.Kind == EntryKind.App
                && string.Equals(i.TargetPath.TrimEnd('\\'), transientItem.TargetPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        }
        else if (!string.IsNullOrWhiteSpace(transientItem.Aumid))
        {
            existing = _catalog.Items.FirstOrDefault(i =>
                i.Kind == EntryKind.UwpApp
                && string.Equals(i.Aumid, transientItem.Aumid, StringComparison.OrdinalIgnoreCase));
        }

        if (existing is not null)
        {
            existing.IsPinnedToDock = true;
            existing.DockOrder = nextOrder;
        }
        else
        {
            var newItem = new DockItem
            {
                Name = transientItem.Name,
                Kind = transientItem.Kind,
                TargetPath = transientItem.TargetPath,
                Aumid = transientItem.Aumid,
                IsPinnedToDock = true,
                DockOrder = nextOrder,
                Icon = transientItem.Icon
            };
            _catalog.Items.Add(newItem);
        }

        SaveAndSyncCatalog();
        SyncDockRunningItems(_tracker.UnpinnedRunningGroups);
    }

    private void SyncDockRunningItems(IReadOnlyList<RunningAppGroup> groups)
    {
        _dockWindow.SyncRunningItems(
            groups,
            g => _iconService.GetIconForRunningApp(g.Windows[0].Hwnd, g.ExePath, g.DisplayName),
            _catalog.Items);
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
            (lpKey, dockKey, restoreKey) => TryApplyHotkeys(lpKey, dockKey, restoreKey, showWarningBalloon: false),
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

    private void ToggleAlwaysAutoHide()
    {
        _settings.AlwaysAutoHide = !_settings.AlwaysAutoHide;
        _settingsWindow?.SyncAlwaysAutoHideCheckbox(_settings.AlwaysAutoHide);
        _storage!.SaveSettings(_settings);
    }

    private void ToggleTaskbarReplacement()
    {
        _settings.TaskbarReplacementMode = !_settings.TaskbarReplacementMode;
        _taskbarVisibility.Apply(_settings.TaskbarReplacementMode, MonitorHelper.GetTargetMonitor(_settings.MonitorDeviceName));
        _dockWindow.SetLiveTaskbarInsetPx(0);
        _dockWindow.ApplySettings(_settings);
        _dockWindow.Reposition();
        _tray?.UpdateTaskbarReplacementMenuState(_settings.TaskbarReplacementMode);
        SyncSystemHubToggleStates();
        _settingsWindow?.SyncTaskbarReplacementCheckbox(_settings.TaskbarReplacementMode);
        SyncDockRunningItems(_tracker.UnpinnedRunningGroups);
        if (!_settings.EffectiveShowWindowThumbnails)
        {
            _windowPreviewPopupWindow.ClosePopup();
        }
        SyncPhase2Timers();
        _storage!.SaveSettings(_settings);
    }

    private void SyncPhase2Timers()
    {
        if (_settings.TaskbarReplacementMode)
        {
            UpdateClockIfMinuteChanged(force: true);
            RefreshSystemStatus();
            if (!_clockTimer.IsEnabled) _clockTimer.Start();
            if (!_statusTimer.IsEnabled) _statusTimer.Start();
        }
        else
        {
            _clockTimer.Stop();
            _statusTimer.Stop();
            _trayOverflowPopupWindow.ClosePopup();
        }
    }

    private void UpdateClockIfMinuteChanged(bool force)
    {
        var now = DateTime.Now;
        int key = now.Hour * 60 + now.Minute;
        if (!force && key == _lastClockMinute)
        {
            return;
        }
        _lastClockMinute = key;
        _dockWindow.UpdateClockDisplay(now);
    }

    private void RefreshSystemStatus()
    {
        _dockWindow.UpdateSystemStatusDisplay(_systemStatus.CaptureSnapshot());
    }

    private void OpenNativeTrayWithAvoidance()
    {
        var monitor = MonitorHelper.GetTargetMonitor(_settings.MonitorDeviceName);
        int avoidPx = Math.Max(48, (int)Math.Round(monitor.BoundsPx.Bottom - monitor.WorkingAreaPx.Bottom));
        _dockWindow.SetLiveTaskbarInsetPx(avoidPx);
        _trayProxy.OpenNativeTrayOverflow(_taskbarVisibility, monitor);
        var resetTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        resetTimer.Tick += (_, _) =>
        {
            if (!_taskbarVisibility.IsTargetTaskbarHidden)
            {
                resetTimer.Stop();
                _dockWindow.SetLiveTaskbarInsetPx(0);
                return;
            }
            nint tray = NativeMethods.FindExternalWindowByClass("Shell_TrayWnd", (uint)Environment.ProcessId);
            if (tray == 0 || !NativeMethods.IsWindowVisible(tray))
            {
                resetTimer.Stop();
                _dockWindow.SetLiveTaskbarInsetPx(0);
            }
        };
        resetTimer.Start();
    }

    private void EmergencyRestoreTaskbar()
    {
        _settings.TaskbarReplacementMode = false;
        _taskbarVisibility.RestoreIfHidden();
        TaskbarVisibilityService.RestoreAllNativeTaskbars();
        _dockWindow.SetLiveTaskbarInsetPx(0);
        _dockWindow.ApplySettings(_settings);
        _dockWindow.Reposition();
        _occlusion.ForceShowTemporarily();
        _tray?.UpdateTaskbarReplacementMenuState(false);
        SyncSystemHubToggleStates();
        _settingsWindow?.SyncTaskbarReplacementCheckbox(false);
        SyncDockRunningItems(_tracker.UnpinnedRunningGroups);
        SyncPhase2Timers();
        _storage!.SaveSettings(_settings);
        _tray?.ShowBalloon("DockWindows", "已恢复 Windows 原生任务栏");
    }

    private void SyncSystemHubToggleStates(bool? knownTaskbarAutoHide = null)
    {
        _systemHubPopupWindow.UpdateToggleStates(
            _settings.HideDesktopIcons,
            knownTaskbarAutoHide ?? MonitorHelper.IsTaskbarAutoHideEnabled(),
            _settings.TaskbarReplacementMode);
    }

    private (bool Success, string Message) TryApplyHotkeys(string launchpadHotkey, string dockHotkey, string restoreTaskbarHotkey, bool showWarningBalloon)
    {
        if (!GlobalHotkeyService.TryParseHotkey(launchpadHotkey, out uint mod1, out uint vk1, out string? err1))
        {
            return (false, $"启动台快捷键无效：{err1}");
        }
        if (!GlobalHotkeyService.TryParseHotkey(dockHotkey, out uint mod2, out uint vk2, out string? err2))
        {
            return (false, $"Dock 快捷键无效：{err2}");
        }
        if (!GlobalHotkeyService.TryParseHotkey(restoreTaskbarHotkey, out uint mod3, out uint vk3, out string? err3))
        {
            return (false, $"恢复任务栏快捷键无效：{err3}");
        }
        if ((mod1 == mod2 && vk1 == vk2) || (mod1 == mod3 && vk1 == vk3) || (mod2 == mod3 && vk2 == vk3))
        {
            return (false, "三个全局快捷键之间不能相同");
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
        bool ok3 = _hotkeys.Register(restoreTaskbarHotkey, EmergencyRestoreTaskbar, out _, out string? regErr3);
        if (!ok3 && regErr3 is not null)
        {
            warnings.Add(regErr3);
        }

        if (!ok1 || !ok2 || !ok3)
        {
            _hotkeys.UnregisterAll();
            _hotkeys.Register(_activeLaunchpadHotkey, ToggleLaunchpad, out _, out _);
            _hotkeys.Register(_activeDockHotkey, () => _occlusion.ToggleManualReveal(), out _, out _);
            _hotkeys.Register(_activeRestoreTaskbarHotkey, EmergencyRestoreTaskbar, out _, out _);
            string msg = $"{string.Join("；", warnings)}（已保留原有快捷键）";
            if (showWarningBalloon)
            {
                _tray?.ShowBalloon("DockWindows 快捷键提示", msg);
            }
            return (false, msg);
        }

        _activeLaunchpadHotkey = launchpadHotkey;
        _activeDockHotkey = dockHotkey;
        _activeRestoreTaskbarHotkey = restoreTaskbarHotkey;
        _settings.LaunchpadHotkey = launchpadHotkey;
        _settings.DockHotkey = dockHotkey;
        _settings.RestoreTaskbarHotkey = restoreTaskbarHotkey;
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
        if (!_hotkeys.Register(_settings.RestoreTaskbarHotkey, EmergencyRestoreTaskbar, out _, out string? err3) && err3 is not null)
        {
            warnings.Add(err3);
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
        if (_windowPreviewPopupWindow is not null && _windowPreviewPopupWindow.Handle != 0) set.Add(_windowPreviewPopupWindow.Handle);
        if (_trayOverflowPopupWindow is not null && _trayOverflowPopupWindow.Handle != 0) set.Add(_trayOverflowPopupWindow.Handle);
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
            if (args.IsTerminating)
            {
                TaskbarVisibilityService.RestoreAllNativeTaskbars();
            }
        };
        SessionEnding += (_, _) =>
        {
            _taskbarVisibility?.RestoreIfHidden();
            if (_settings is { RestoreDesktopIconsOnExit: true })
            {
                _desktopIcons?.RestoreIfChanged();
            }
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
            _clockTimer?.Stop();
            _statusTimer?.Stop();
            _storage?.SaveSettings(_settings);

            _occlusion?.Dispose();
            _tracker?.Dispose();
            _shellTrayHost?.Dispose();
            _trayProxy?.Dispose();
            _hotkeys?.Dispose();
            _tray?.Dispose();

            if (_settings is { RestoreTaskbarOnExit: true })
            {
                _taskbarVisibility?.RestoreIfHidden();
            }
            _taskbarVisibility?.Dispose();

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
