using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using DockWindows.Models;
using DockWindows.Native;

namespace DockWindows.Views;

public partial class SystemHubPopupWindow : Window
{
    private static readonly Brush InactiveTileBg = CreateFrozenBrush(Color.FromArgb(20, 255, 255, 255));
    private static readonly Brush InactiveTileBorder = CreateFrozenBrush(Color.FromArgb(36, 255, 255, 255));
    private static readonly Brush ActiveTileBg = CreateFrozenBrush(Color.FromArgb(62, 59, 130, 246));
    private static readonly Brush ActiveTileBorder = CreateFrozenBrush(Color.FromArgb(148, 147, 197, 253));
    private static readonly Brush ActiveStateText = CreateFrozenBrush(Color.FromRgb(191, 219, 254));
    private static readonly Brush InactiveStateText = CreateFrozenBrush(Color.FromArgb(136, 255, 255, 255));
    private static readonly Brush TaskbarOnBar = CreateFrozenBrush(Color.FromRgb(96, 165, 250));
    private static readonly Brush TaskbarOffBar = CreateFrozenBrush(Color.FromArgb(190, 255, 255, 255));

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private AppSettings _settings;
    private Rect _lastAnchorRectDip;
    private DockEdge _lastEdge = DockEdge.Bottom;
    private Rect _lastWorkAreaDip;

    public event Action<DockItem, bool, bool>? LaunchItemRequested;
    public event Action? DesktopIconsToggleRequested;
    public event Action? TaskbarAutoHideToggleRequested;
    public event Action? TaskbarReplacementToggleRequested;
    public event Action? RestoreTaskbarRequested;
    public event Action? ExitRequested;
    public event Action? RefreshStatesRequested;
    public event Action<bool>? PopupOpenChanged;

    public SystemHubPopupWindow(AppSettings settings)
    {
        _settings = settings;
        InitializeComponent();
        DwmGlassHelper.ApplyWin11Glass(this, settings.BackdropStyle, Math.Max(0.10, settings.DockOpacity));
        ApplySettings(settings);
        SizeChanged += (_, _) =>
        {
            if (IsVisible && !_lastAnchorRectDip.IsEmpty && !_lastWorkAreaDip.IsEmpty)
            {
                PositionPopup();
            }
        };
    }

    public nint Handle => new WindowInteropHelper(this).Handle;

    public void SetSystemItems(IEnumerable<DockItem> items)
    {
        ItemsGrid.ItemsSource = items.ToList();
    }

    public void UpdateToggleStates(bool desktopIconsHidden, bool taskbarAutoHideEnabled, bool taskbarReplacementEnabled = false)
    {
        DesktopEyeOpenIcon.Visibility = desktopIconsHidden ? Visibility.Collapsed : Visibility.Visible;
        DesktopEyeOffIcon.Visibility = desktopIconsHidden ? Visibility.Visible : Visibility.Collapsed;
        DesktopIconsStateText.Text = desktopIconsHidden ? "已隐藏" : "显示中";
        DesktopIconsStateText.Foreground = desktopIconsHidden ? ActiveStateText : InactiveStateText;
        ApplyTileVisual(DesktopIconsToggleButton, "DesktopIconsTile", desktopIconsHidden);

        TaskbarAutoHideStateText.Text = taskbarAutoHideEnabled ? "已开启" : "已关闭";
        TaskbarAutoHideStateText.Foreground = taskbarAutoHideEnabled ? ActiveStateText : InactiveStateText;
        TaskbarIconBar.Background = taskbarAutoHideEnabled ? TaskbarOnBar : TaskbarOffBar;
        TaskbarIconBar.Opacity = taskbarAutoHideEnabled ? 0.55 : 1.0;
        ApplyTileVisual(TaskbarAutoHideToggleButton, "TaskbarAutoHideTile", taskbarAutoHideEnabled);

        TaskbarReplacementStateText.Text = taskbarReplacementEnabled ? "已开启" : "已关闭";
        TaskbarReplacementStateText.Foreground = taskbarReplacementEnabled ? ActiveStateText : InactiveStateText;
        TaskbarReplaceBar.Background = taskbarReplacementEnabled ? TaskbarOnBar : TaskbarOffBar;
        ApplyTileVisual(TaskbarReplacementToggleButton, "TaskbarReplacementTile", taskbarReplacementEnabled);
        RestoreTaskbarButton.Opacity = taskbarReplacementEnabled ? 1.0 : 0.65;
    }

    private static void ApplyTileVisual(Button button, string borderName, bool active)
    {
        if (button.Template?.FindName(borderName, button) is Border tile)
        {
            tile.Background = active ? ActiveTileBg : InactiveTileBg;
            tile.BorderBrush = active ? ActiveTileBorder : InactiveTileBorder;
        }
    }

    public void ApplySettings(AppSettings settings)
    {
        _settings = settings;
        double effectiveOpacity = Math.Max(0.0, settings.DockOpacity);
        RootBorder.Background = DwmGlassHelper.CreateOverlayBrush(settings.BackdropStyle, effectiveOpacity);
        DwmGlassHelper.UpdateGlassBackdrop(this, settings.BackdropStyle, effectiveOpacity);
    }

    public void OpenAt(Rect anchorRectDip, DockEdge edge, Rect workAreaDip)
    {
        if (IsVisible)
        {
            ClosePopup();
            return;
        }

        _lastAnchorRectDip = anchorRectDip;
        _lastEdge = edge;
        _lastWorkAreaDip = workAreaDip;

        ApplyTemplate();
        DesktopIconsToggleButton.ApplyTemplate();
        TaskbarAutoHideToggleButton.ApplyTemplate();
        TaskbarReplacementToggleButton.ApplyTemplate();
        RefreshStatesRequested?.Invoke();

        UpdateLayout();
        PositionPopup();

        Show();
        ApplySettings(_settings);
        UpdateLayout();
        PositionPopup();
        Activate();
        PopupOpenChanged?.Invoke(true);
    }

    private void PositionPopup()
    {
        double w = Width;
        double h = Math.Max(220, ActualHeight > 0 ? ActualHeight : (DesiredSize.Height > 0 ? DesiredSize.Height : 450));
        const double gap = 10;

        double left;
        double top;
        switch (_lastEdge)
        {
            case DockEdge.Top:
                left = _lastAnchorRectDip.Left + (_lastAnchorRectDip.Width - w) / 2.0;
                top = _lastAnchorRectDip.Bottom + gap;
                break;
            case DockEdge.Left:
                left = _lastAnchorRectDip.Right + gap;
                top = _lastAnchorRectDip.Top + (_lastAnchorRectDip.Height - h) / 2.0;
                break;
            case DockEdge.Right:
                left = _lastAnchorRectDip.Left - w - gap;
                top = _lastAnchorRectDip.Top + (_lastAnchorRectDip.Height - h) / 2.0;
                break;
            case DockEdge.Bottom:
            default:
                left = _lastAnchorRectDip.Left + (_lastAnchorRectDip.Width - w) / 2.0;
                top = _lastAnchorRectDip.Top - h - gap;
                break;
        }

        Left = Math.Clamp(left, _lastWorkAreaDip.Left + 6, Math.Max(_lastWorkAreaDip.Left + 6, _lastWorkAreaDip.Right - w - 6));
        Top = Math.Clamp(top, _lastWorkAreaDip.Top + 6, Math.Max(_lastWorkAreaDip.Top + 6, _lastWorkAreaDip.Bottom - h - 6));
    }

    private void OnItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DockItem item })
        {
            bool forceNew = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            ClosePopup();
            LaunchItemRequested?.Invoke(item, forceNew, false);
        }
    }

    private void OnDesktopIconsToggleClick(object sender, RoutedEventArgs e)
    {
        DesktopIconsToggleRequested?.Invoke();
    }

    private void OnTaskbarAutoHideToggleClick(object sender, RoutedEventArgs e)
    {
        TaskbarAutoHideToggleRequested?.Invoke();
    }

    private void OnTaskbarReplacementToggleClick(object sender, RoutedEventArgs e)
    {
        TaskbarReplacementToggleRequested?.Invoke();
    }

    private void OnRestoreTaskbarClick(object sender, RoutedEventArgs e)
    {
        ClosePopup();
        RestoreTaskbarRequested?.Invoke();
    }

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        ClosePopup();
        ExitRequested?.Invoke();
    }

    private void OnDeactivated(object sender, EventArgs e)
    {
        ClosePopup();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            ClosePopup();
        }
    }

    public void ClosePopup()
    {
        if (IsVisible)
        {
            Hide();
            PopupOpenChanged?.Invoke(false);
        }
    }
}
