using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DockWindows.Models;
using DockWindows.Native;
using DockWindows.Services;

namespace DockWindows.Views;

public partial class SettingsWindow : Window
{
    private sealed record OptionItem<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly AppSettings _originalSettings;
    private readonly AppSettings _working;
    private readonly string _dataDirectory;
    private readonly Action<AppSettings> _onLiveApply;
    private readonly Func<string, string, string, (bool Success, string Message)> _onApplyHotkeys;
    private readonly Func<StartupMode, Task<StartupApplyResult>> _onApplyStartupMode;
    private readonly Func<Task<UpdateCheckResult>> _onCheckUpdates;
    private readonly Action<ReleaseInfo> _onOpenUpdateDialog;
    private StartupMode _activeStartupMode;
    private bool _isInitializing = true;
    private bool _suppressStartupEvents;
    private bool _isApplyingStartupMode;
    private bool _isClosed;
    private bool _confirmed;

    public SettingsWindow(
        AppSettings currentSettings,
        string dataDirectory,
        StartupMode activeStartupMode,
        Action<AppSettings> onLiveApply,
        Func<string, string, string, (bool Success, string Message)> onApplyHotkeys,
        Func<StartupMode, Task<StartupApplyResult>> onApplyStartupMode,
        Func<Task<UpdateCheckResult>> onCheckUpdates,
        Action<ReleaseInfo> onOpenUpdateDialog)
    {
        _originalSettings = currentSettings.Clone();
        _originalSettings.StartupMode = activeStartupMode;
        _working = currentSettings.Clone();
        _working.StartupMode = activeStartupMode;
        _activeStartupMode = activeStartupMode;
        _dataDirectory = dataDirectory;
        _onLiveApply = onLiveApply;
        _onApplyHotkeys = onApplyHotkeys;
        _onApplyStartupMode = onApplyStartupMode;
        _onCheckUpdates = onCheckUpdates;
        _onOpenUpdateDialog = onOpenUpdateDialog;

        InitializeComponent();
        DwmGlassHelper.ApplyWin11Glass(this, GlassBackdropStyle.Blur, 0.56, isToolWindow: true);

        // Backdrop style options
        var backdrops = new[]
        {
            new OptionItem<GlassBackdropStyle>(GlassBackdropStyle.Clear, "通透玻璃（Clear · 清晰透壁纸）"),
            new OptionItem<GlassBackdropStyle>(GlassBackdropStyle.Blur, "轻度毛玻璃（Blur）"),
            new OptionItem<GlassBackdropStyle>(GlassBackdropStyle.Acrylic, "重度亚克力磨砂（Acrylic）")
        };
        BackdropStyleCombo.ItemsSource = backdrops;
        BackdropStyleCombo.SelectedItem = backdrops.FirstOrDefault(b => b.Value == _working.BackdropStyle) ?? backdrops[0];

        // Edge options
        var edges = new[]
        {
            new OptionItem<DockEdge>(DockEdge.Bottom, "底部（任务栏上方）"),
            new OptionItem<DockEdge>(DockEdge.Top, "顶部居中"),
            new OptionItem<DockEdge>(DockEdge.Left, "左侧居中"),
            new OptionItem<DockEdge>(DockEdge.Right, "右侧居中")
        };
        EdgeCombo.ItemsSource = edges;
        EdgeCombo.SelectedItem = edges.FirstOrDefault(e => e.Value == _working.DockEdge) ?? edges[0];

        // Monitor options
        var monitors = new List<OptionItem<string>> { new(string.Empty, "始终跟随主显示器") };
        monitors.AddRange(MonitorHelper.GetMonitors().Select(m => new OptionItem<string>(m.DeviceName, m.FriendlyName)));
        MonitorCombo.ItemsSource = monitors;
        MonitorCombo.SelectedItem = monitors.FirstOrDefault(m =>
            string.Equals(m.Value, _working.MonitorDeviceName, StringComparison.OrdinalIgnoreCase)) ?? monitors[0];

        // Values
        DockBarSizeSlider.Value = _working.DockBarSize;
        DockIconScaleSlider.Value = _working.DockIconScalePercent;
        ShapeRoundedRectRadio.IsChecked = _working.DockShape == DockShapeStyle.RoundedRect;
        ShapeCapsuleRadio.IsChecked = _working.DockShape == DockShapeStyle.Capsule;
        ShapeBottomLineRadio.IsChecked = _working.DockShape == DockShapeStyle.BottomLine;
        DensityCompactRadio.IsChecked = _working.DockDensity == DockDensity.Compact;
        DensityStandardRadio.IsChecked = _working.DockDensity == DockDensity.Standard;
        DensityComfortableRadio.IsChecked = _working.DockDensity == DockDensity.Comfortable;
        DockOpacitySlider.Value = Math.Round(_working.DockOpacity * 100);
        LaunchpadOpacitySlider.Value = Math.Round(_working.LaunchpadOpacity * 100);
        EdgeMarginSlider.Value = _working.EdgeMarginPx;
        HoverDelaySlider.Value = _working.EdgeHoverDelayMs;

        ShowTooltipCheck.IsChecked = _working.ShowHoverTooltip;
        SmartAutoHideCheck.IsChecked = _working.SmartAutoHide;
        AlwaysAutoHideCheck.IsChecked = _working.AlwaysAutoHide;
        SmartAutoHideCheck.IsEnabled = !_working.AlwaysAutoHide;
        HideInFullscreenCheck.IsChecked = _working.HideInFullscreen;
        TaskbarReplacementModeCheck.IsChecked = _working.TaskbarReplacementMode;
        RestoreTaskbarOnExitCheck.IsChecked = _working.RestoreTaskbarOnExit;
        ShowUnpinnedRunningAppsCheck.IsChecked = _working.ShowUnpinnedRunningApps;
        ShowWindowThumbnailsCheck.IsChecked = _working.ShowWindowThumbnails;
        LaunchpadHotkeyBox.Text = _working.LaunchpadHotkey;
        DockHotkeyBox.Text = _working.DockHotkey;
        RestoreTaskbarHotkeyBox.Text = _working.RestoreTaskbarHotkey;
        HideDesktopIconsCheck.IsChecked = _working.HideDesktopIcons;
        RestoreIconsOnExitCheck.IsChecked = _working.RestoreDesktopIconsOnExit;
        AutoCheckUpdatesCheck.IsChecked = _working.AutoCheckUpdates;
        string verText = UpdateService.FormatVersion(UpdateService.GetCurrentVersion());
        CurrentVersionText.Text = $"当前版本：{verText}";
        SidebarVersionText.Text = verText;
        ApplyStartupModeRadios(_activeStartupMode);
        UpdateStartupStatusLabel(_activeStartupMode, null, isWarning: false);
        UpdateTaskbarSubCheckStates();
        ShowCategoryPage("Appearance");

        UpdateLabels();
        _isInitializing = false;
    }

    private void OnNavCategoryChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || sender is not RadioButton { Tag: string key })
        {
            return;
        }
        ShowCategoryPage(key);
    }

    private void ShowCategoryPage(string key)
    {
        if (PageAppearance is null)
        {
            return;
        }

        PageAppearance.Visibility = key == "Appearance" ? Visibility.Visible : Visibility.Collapsed;
        PagePosition.Visibility = key == "Position" ? Visibility.Visible : Visibility.Collapsed;
        PageTaskbar.Visibility = key == "Taskbar" ? Visibility.Visible : Visibility.Collapsed;
        PageHotkeys.Visibility = key == "Hotkeys" ? Visibility.Visible : Visibility.Collapsed;
        PageSystem.Visibility = key == "System" ? Visibility.Visible : Visibility.Collapsed;
        PageAbout.Visibility = key == "About" ? Visibility.Visible : Visibility.Collapsed;

        (string title, string subtitle) = key switch
        {
            "Position" => ("位置与避让", "设置停靠边缘、多显示器与自动隐藏防误触策略"),
            "Taskbar" => ("替代任务栏", "零注入隐藏当前屏幕原生任务栏并启用完整任务栏组件"),
            "Hotkeys" => ("全局快捷键", "自定义启动台、Dock 显隐与紧急恢复热键"),
            "System" => ("系统与启动", "管理桌面图标显隐、开机自启动与便携数据目录"),
            "About" => ("关于与更新", "查看版本信息并从 GitHub Releases 检查更新"),
            _ => ("外观与毛玻璃", "定制 Dock 材质、外观样式、尺寸比例与通透度")
        };

        PageTitleText.Text = title;
        PageSubtitleText.Text = subtitle;
        SettingsScrollViewer?.ScrollToTop();
    }

    public void SyncTaskbarReplacementCheckbox(bool enabled)
    {
        if (_isInitializing || TaskbarReplacementModeCheck.IsChecked == enabled)
        {
            return;
        }
        _isInitializing = true;
        try
        {
            TaskbarReplacementModeCheck.IsChecked = enabled;
            _working.TaskbarReplacementMode = enabled;
            UpdateTaskbarSubCheckStates();
        }
        finally
        {
            _isInitializing = false;
        }
    }

    private void UpdateTaskbarSubCheckStates()
    {
        if (ShowUnpinnedRunningAppsCheck is null || ShowWindowThumbnailsCheck is null || TaskbarReplacementHintText is null)
        {
            return;
        }
        bool replaceOn = TaskbarReplacementModeCheck.IsChecked == true;
        ShowUnpinnedRunningAppsCheck.IsEnabled = !replaceOn;
        ShowWindowThumbnailsCheck.IsEnabled = !replaceOn;
        TaskbarReplacementHintText.Text = replaceOn
            ? "已启用替代模式：运行中应用区与 DWM 缩略图预览已自动联动开启；按紧急热键或 --restore-taskbar 可随时恢复原生任务栏"
            : "提示：开启「替代任务栏模式」后将自动启用以上全部能力；也可随时用紧急热键或 --restore-taskbar 恢复";
    }

    public void SyncDesktopIconsCheckbox(bool hidden)
    {
        if (_isInitializing || HideDesktopIconsCheck.IsChecked == hidden)
        {
            return;
        }
        _isInitializing = true;
        try
        {
            HideDesktopIconsCheck.IsChecked = hidden;
            _working.HideDesktopIcons = hidden;
        }
        finally
        {
            _isInitializing = false;
        }
    }

    public void SyncAlwaysAutoHideCheckbox(bool enabled)
    {
        if (_isInitializing || AlwaysAutoHideCheck.IsChecked == enabled)
        {
            return;
        }
        _isInitializing = true;
        try
        {
            AlwaysAutoHideCheck.IsChecked = enabled;
            _working.AlwaysAutoHide = enabled;
            SmartAutoHideCheck.IsEnabled = !enabled;
        }
        finally
        {
            _isInitializing = false;
        }
    }

    internal static void MergeLaunchpadSettings(AppSettings target, AppSettings latest)
    {
        target.LaunchpadOpacity = latest.LaunchpadOpacity;
        target.LaunchpadIconSize = latest.LaunchpadIconSize;
        target.BackdropStyle = latest.BackdropStyle;
    }

    public void SyncFromLaunchpad(AppSettings latest)
    {
        if (_isInitializing || _isClosed)
        {
            return;
        }
        _isInitializing = true;
        try
        {
            MergeLaunchpadSettings(_working, latest);
            MergeLaunchpadSettings(_originalSettings, latest);
            LaunchpadOpacitySlider.Value = Math.Round(latest.LaunchpadOpacity * 100);
            if (BackdropStyleCombo.ItemsSource is IEnumerable<OptionItem<GlassBackdropStyle>> items)
            {
                var match = items.FirstOrDefault(b => b.Value == latest.BackdropStyle);
                if (match is not null)
                {
                    BackdropStyleCombo.SelectedItem = match;
                }
            }
            UpdateLabels();
        }
        finally
        {
            _isInitializing = false;
        }
    }

    public void SyncStartupModeFromSystem(StartupMode mode)
    {
        if (_isClosed || _isApplyingStartupMode || _activeStartupMode == mode)
        {
            return;
        }
        _activeStartupMode = mode;
        _working.StartupMode = mode;
        _originalSettings.StartupMode = mode;
        ApplyStartupModeRadios(mode);
        UpdateStartupStatusLabel(mode, null, isWarning: false);
    }

    private void OnLiveOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }
        UpdateLabels();
        PushLiveUpdate();
    }

    private void OnHotkeyTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        string lpKey = LaunchpadHotkeyBox.Text.Trim();
        string dockKey = DockHotkeyBox.Text.Trim();
        string restoreKey = RestoreTaskbarHotkeyBox.Text.Trim();

        bool lpOk = GlobalHotkeyService.TryParseHotkey(lpKey, out uint mod1, out uint vk1, out string? err1);
        bool dockOk = GlobalHotkeyService.TryParseHotkey(dockKey, out uint mod2, out uint vk2, out string? err2);
        bool restoreOk = GlobalHotkeyService.TryParseHotkey(restoreKey, out uint mod3, out uint vk3, out string? err3);

        if (!lpOk)
        {
            HotkeyStatusText.Text = $"启动台快捷键无效：{err1}";
            HotkeyStatusText.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
            return;
        }
        if (!dockOk)
        {
            HotkeyStatusText.Text = $"Dock 快捷键无效：{err2}";
            HotkeyStatusText.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
            return;
        }
        if (!restoreOk)
        {
            HotkeyStatusText.Text = $"恢复任务栏快捷键无效：{err3}";
            HotkeyStatusText.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
            return;
        }
        if ((mod1 == mod2 && vk1 == vk2) || (mod1 == mod3 && vk1 == vk3) || (mod2 == mod3 && vk2 == vk3))
        {
            HotkeyStatusText.Text = "三个全局快捷键之间不能相同";
            HotkeyStatusText.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
            return;
        }

        HotkeyStatusText.Text = "格式有效，按 Enter 或点击空白处注册生效";
        HotkeyStatusText.Foreground = new SolidColorBrush(Color.FromRgb(147, 197, 253));
    }

    private void OnHotkeyKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitHotkeys();
            e.Handled = true;
        }
    }

    private void OnHotkeyCommit(object sender, RoutedEventArgs e)
    {
        if (!_isInitializing && !_isClosed)
        {
            CommitHotkeys();
        }
    }

    private bool CommitHotkeys()
    {
        string lpKey = LaunchpadHotkeyBox.Text.Trim();
        string dockKey = DockHotkeyBox.Text.Trim();
        string restoreKey = RestoreTaskbarHotkeyBox.Text.Trim();

        var (success, message) = _onApplyHotkeys(lpKey, dockKey, restoreKey);
        if (success)
        {
            _working.LaunchpadHotkey = lpKey;
            _working.DockHotkey = dockKey;
            _working.RestoreTaskbarHotkey = restoreKey;
            HotkeyStatusText.Text = message;
            HotkeyStatusText.Foreground = new SolidColorBrush(Color.FromRgb(134, 239, 172));
        }
        else
        {
            HotkeyStatusText.Text = message;
            HotkeyStatusText.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
        }
        return success;
    }

    private DockShapeStyle GetSelectedDockShape()
    {
        if (ShapeCapsuleRadio?.IsChecked == true)
        {
            return DockShapeStyle.Capsule;
        }
        if (ShapeBottomLineRadio?.IsChecked == true)
        {
            return DockShapeStyle.BottomLine;
        }
        return DockShapeStyle.RoundedRect;
    }

    private DockDensity GetSelectedDensity()
    {
        if (DensityCompactRadio?.IsChecked == true)
        {
            return DockDensity.Compact;
        }
        if (DensityComfortableRadio?.IsChecked == true)
        {
            return DockDensity.Comfortable;
        }
        return DockDensity.Standard;
    }

    private void ApplyStartupModeRadios(StartupMode mode)
    {
        _suppressStartupEvents = true;
        try
        {
            StartupDisabledRadio.IsChecked = mode == StartupMode.Disabled;
            StartupStandardRadio.IsChecked = mode == StartupMode.Standard;
            StartupHighPriorityRadio.IsChecked = mode == StartupMode.HighPriority;
        }
        finally
        {
            _suppressStartupEvents = false;
        }
    }

    private StartupMode GetSelectedStartupMode()
    {
        if (StartupStandardRadio?.IsChecked == true)
        {
            return StartupMode.Standard;
        }
        if (StartupHighPriorityRadio?.IsChecked == true)
        {
            return StartupMode.HighPriority;
        }
        return StartupMode.Disabled;
    }

    private void UpdateStartupStatusLabel(StartupMode mode, string? customMessage, bool isWarning)
    {
        if (StartupStatusText is null)
        {
            return;
        }
        if (!string.IsNullOrWhiteSpace(customMessage))
        {
            StartupStatusText.Text = customMessage;
            StartupStatusText.Foreground = isWarning
                ? new SolidColorBrush(Color.FromRgb(251, 191, 36))
                : new SolidColorBrush(Color.FromRgb(134, 239, 172));
            return;
        }

        StartupStatusText.Text = mode switch
        {
            StartupMode.Standard => "当前：标准开机启动（用户注册表，无需管理员权限）",
            StartupMode.HighPriority => "当前：高级开机启动（计划任务 · 登录即启 · 免延迟 · 高优先级 · 标准用户权限）",
            _ => "当前：未开启开机启动；可选「标准」或类似 Wallpaper Engine 的「高级」无延迟启动"
        };
        StartupStatusText.Foreground = mode == StartupMode.HighPriority
            ? new SolidColorBrush(Color.FromRgb(134, 239, 172))
            : new SolidColorBrush(Color.FromArgb(136, 255, 255, 255));
    }

    private async void OnStartupModeChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || _suppressStartupEvents || _isApplyingStartupMode || _isClosed)
        {
            return;
        }
        var target = GetSelectedStartupMode();
        if (target == _activeStartupMode)
        {
            return;
        }

        _isApplyingStartupMode = true;
        SetStartupRadiosEnabled(false);
        UpdateStartupStatusLabel(_activeStartupMode, "正在应用开机启动设置…", isWarning: false);
        try
        {
            var result = await _onApplyStartupMode(target);
            if (_isClosed)
            {
                return;
            }

            _activeStartupMode = result.ActiveMode;
            _working.StartupMode = result.ActiveMode;
            _originalSettings.StartupMode = result.ActiveMode;

            if (!result.Success)
            {
                ApplyStartupModeRadios(result.ActiveMode);
                UpdateStartupStatusLabel(result.ActiveMode, result.Message, isWarning: true);
            }
            else
            {
                UpdateStartupStatusLabel(result.ActiveMode, result.Message, isWarning: false);
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                ApplyStartupModeRadios(_activeStartupMode);
                UpdateStartupStatusLabel(_activeStartupMode, $"应用开机启动失败：{ex.Message}", isWarning: true);
            }
        }
        finally
        {
            _isApplyingStartupMode = false;
            if (!_isClosed)
            {
                SetStartupRadiosEnabled(true);
            }
        }
    }

    private void SetStartupRadiosEnabled(bool enabled)
    {
        StartupDisabledRadio.IsEnabled = enabled;
        StartupStandardRadio.IsEnabled = enabled;
        StartupHighPriorityRadio.IsEnabled = enabled;
    }

    private void PushLiveUpdate()
    {
        _working.BackdropStyle = (BackdropStyleCombo.SelectedItem as OptionItem<GlassBackdropStyle>)?.Value ?? GlassBackdropStyle.Clear;
        _working.DockEdge = (EdgeCombo.SelectedItem as OptionItem<DockEdge>)?.Value ?? DockEdge.Bottom;
        _working.MonitorDeviceName = (MonitorCombo.SelectedItem as OptionItem<string>)?.Value ?? string.Empty;
        _working.DockBarSize = Math.Round(DockBarSizeSlider.Value);
        _working.DockIconScalePercent = Math.Round(DockIconScaleSlider.Value);
        _working.DockShape = GetSelectedDockShape();
        _working.DockDensity = GetSelectedDensity();
        _working.DockOpacity = Math.Round(DockOpacitySlider.Value) / 100.0;
        _working.LaunchpadOpacity = Math.Round(LaunchpadOpacitySlider.Value) / 100.0;
        _working.EdgeMarginPx = (int)Math.Round(EdgeMarginSlider.Value);
        _working.EdgeHoverDelayMs = (int)Math.Round(HoverDelaySlider.Value);
        _working.ShowHoverTooltip = ShowTooltipCheck.IsChecked == true;
        _working.SmartAutoHide = SmartAutoHideCheck.IsChecked == true;
        _working.AlwaysAutoHide = AlwaysAutoHideCheck.IsChecked == true;
        SmartAutoHideCheck.IsEnabled = !_working.AlwaysAutoHide;
        _working.HideInFullscreen = HideInFullscreenCheck.IsChecked == true;
        _working.TaskbarReplacementMode = TaskbarReplacementModeCheck.IsChecked == true;
        _working.RestoreTaskbarOnExit = RestoreTaskbarOnExitCheck.IsChecked == true;
        _working.ShowUnpinnedRunningApps = ShowUnpinnedRunningAppsCheck.IsChecked == true;
        _working.ShowWindowThumbnails = ShowWindowThumbnailsCheck.IsChecked == true;
        _working.HideDesktopIcons = HideDesktopIconsCheck.IsChecked == true;
        _working.RestoreDesktopIconsOnExit = RestoreIconsOnExitCheck.IsChecked == true;
        _working.AutoCheckUpdates = AutoCheckUpdatesCheck.IsChecked == true;
        _working.StartupMode = _activeStartupMode;

        UpdateTaskbarSubCheckStates();
        _working.Normalize();
        _onLiveApply(_working.Clone());
    }

    private void UpdateLabels()
    {
        if (DockBarSizeLabel is null || DockBarSizeValueText is null || DockIconScaleValueText is null
            || DockOpacityValueText is null || LaunchpadOpacityValueText is null
            || EdgeMarginValueText is null || HoverDelayValueText is null)
        {
            return;
        }
        bool isVertical = ((EdgeCombo.SelectedItem as OptionItem<DockEdge>)?.Value ?? _working.DockEdge) is DockEdge.Left or DockEdge.Right;
        double barPx = Math.Round(DockBarSizeSlider.Value);
        double pct = Math.Round(DockIconScaleSlider.Value);
        double iconPx = Math.Clamp(Math.Round(barPx * pct / 100.0), 18, Math.Max(18, barPx - 10));
        DockBarSizeLabel.Text = $"Dock 栏大小（{(isVertical ? "栏宽" : "栏高")}）";
        DockBarSizeValueText.Text = $"{barPx} px";
        DockIconScaleValueText.Text = $"{pct}% · {iconPx}px";
        int opacityPct = (int)Math.Round(DockOpacitySlider.Value);
        DockOpacityValueText.Text = opacityPct == 0 ? "0%" : $"{opacityPct}%";
        int lpPct = (int)Math.Round(LaunchpadOpacitySlider.Value);
        LaunchpadOpacityValueText.Text = lpPct == 0 ? "0%" : $"{lpPct}%";
        EdgeMarginValueText.Text = $"{Math.Round(EdgeMarginSlider.Value)} px";
        HoverDelayValueText.Text = $"{Math.Round(HoverDelaySlider.Value)} ms";
    }

    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void OnOpenDataFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_dataDirectory}\"") { UseShellExecute = true });
        }
        catch
        {
            // Ignore explorer launch errors.
        }
    }

    private void OnOpenRepoClick(object sender, RoutedEventArgs e)
    {
        UpdateService.OpenUrl(UpdateService.RepoUrl);
    }

    private async void OnCheckUpdatesClick(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        UpdateStatusText.Text = "正在检查 GitHub 新版本…";
        UpdateStatusText.Foreground = new SolidColorBrush(Color.FromArgb(184, 255, 255, 255));
        try
        {
            var result = await _onCheckUpdates();
            UpdateStatusText.Text = result.Message;
            UpdateStatusText.Foreground = result.Status switch
            {
                UpdateCheckStatus.UpdateAvailable => new SolidColorBrush(Color.FromRgb(147, 197, 253)),
                UpdateCheckStatus.UpToDate => new SolidColorBrush(Color.FromRgb(134, 239, 172)),
                UpdateCheckStatus.NoReleaseYet => new SolidColorBrush(Color.FromArgb(184, 255, 255, 255)),
                _ => new SolidColorBrush(Color.FromRgb(251, 191, 36))
            };

            if (result.Status == UpdateCheckStatus.UpdateAvailable && result.LatestRelease is not null)
            {
                _onOpenUpdateDialog(result.LatestRelease);
            }
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = $"检查更新失败：{ex.Message}";
            UpdateStatusText.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
        }
        finally
        {
            CheckUpdateButton.IsEnabled = true;
        }
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (!CommitHotkeys())
        {
            MessageBox.Show(this, HotkeyStatusText.Text, "快捷键冲突或无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        PushLiveUpdate();
        _confirmed = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        RevertAndClose();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            RevertAndClose();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        if (!_confirmed)
        {
            _onLiveApply(_originalSettings.Clone());
            _onApplyHotkeys(_originalSettings.LaunchpadHotkey, _originalSettings.DockHotkey, _originalSettings.RestoreTaskbarHotkey);
        }
        base.OnClosed(e);
    }

    private void RevertAndClose()
    {
        _confirmed = false;
        Close();
    }
}
