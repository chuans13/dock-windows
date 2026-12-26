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
    private readonly Func<string, string, (bool Success, string Message)> _onApplyHotkeys;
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
        Func<string, string, (bool Success, string Message)> onApplyHotkeys,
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
        HideInFullscreenCheck.IsChecked = _working.HideInFullscreen;
        LaunchpadHotkeyBox.Text = _working.LaunchpadHotkey;
        DockHotkeyBox.Text = _working.DockHotkey;
        HideDesktopIconsCheck.IsChecked = _working.HideDesktopIcons;
        RestoreIconsOnExitCheck.IsChecked = _working.RestoreDesktopIconsOnExit;
        AutoCheckUpdatesCheck.IsChecked = _working.AutoCheckUpdates;
        CurrentVersionText.Text = $"当前版本：{UpdateService.FormatVersion(UpdateService.GetCurrentVersion())}";
        ApplyStartupModeRadios(_activeStartupMode);
        UpdateStartupStatusLabel(_activeStartupMode, null, isWarning: false);

        UpdateLabels();
        _isInitializing = false;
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

        bool lpOk = GlobalHotkeyService.TryParseHotkey(lpKey, out uint mod1, out uint vk1, out string? err1);
        bool dockOk = GlobalHotkeyService.TryParseHotkey(dockKey, out uint mod2, out uint vk2, out string? err2);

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
        if (mod1 == mod2 && vk1 == vk2)
        {
            HotkeyStatusText.Text = "启动台快捷键与 Dock 快捷键不能相同";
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

        var (success, message) = _onApplyHotkeys(lpKey, dockKey);
        if (success)
        {
            _working.LaunchpadHotkey = lpKey;
            _working.DockHotkey = dockKey;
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
        _working.HideInFullscreen = HideInFullscreenCheck.IsChecked == true;
        _working.HideDesktopIcons = HideDesktopIconsCheck.IsChecked == true;
        _working.RestoreDesktopIconsOnExit = RestoreIconsOnExitCheck.IsChecked == true;
        _working.AutoCheckUpdates = AutoCheckUpdatesCheck.IsChecked == true;
        _working.StartupMode = _activeStartupMode;

        _working.Normalize();
        _onLiveApply(_working.Clone());
    }

    private void UpdateLabels()
    {
        if (DockBarSizeLabel is null || DockIconScaleLabel is null || DockOpacityLabel is null || LaunchpadOpacityLabel is null
            || EdgeMarginLabel is null || HoverDelayLabel is null)
        {
            return;
        }
        bool isVertical = ((EdgeCombo.SelectedItem as OptionItem<DockEdge>)?.Value ?? _working.DockEdge) is DockEdge.Left or DockEdge.Right;
        double barPx = Math.Round(DockBarSizeSlider.Value);
        double pct = Math.Round(DockIconScaleSlider.Value);
        double iconPx = Math.Clamp(Math.Round(barPx * pct / 100.0), 18, Math.Max(18, barPx - 10));
        DockBarSizeLabel.Text = $"Dock 栏大小：{barPx} px（{(isVertical ? "栏宽" : "栏高")}）";
        DockIconScaleLabel.Text = $"Dock 图标大小：{pct}%（{iconPx} px）";
        int opacityPct = (int)Math.Round(DockOpacitySlider.Value);
        DockOpacityLabel.Text = opacityPct == 0
            ? "Dock 玻璃底色浓度：0%（纯透明玻璃）"
            : $"Dock 玻璃底色浓度：{opacityPct}%";
        int lpPct = (int)Math.Round(LaunchpadOpacitySlider.Value);
        LaunchpadOpacityLabel.Text = lpPct == 0
            ? "启动台玻璃底色浓度：0%（纯透明玻璃）"
            : $"启动台玻璃底色浓度：{lpPct}%";
        EdgeMarginLabel.Text = $"边缘安全间距：{Math.Round(EdgeMarginSlider.Value)} px";
        HoverDelayLabel.Text = $"贴边停留唤出延迟：{Math.Round(HoverDelaySlider.Value)} ms";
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
            _onApplyHotkeys(_originalSettings.LaunchpadHotkey, _originalSettings.DockHotkey);
        }
        base.OnClosed(e);
    }

    private void RevertAndClose()
    {
        _confirmed = false;
        Close();
    }
}
