using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using DockWindows.Models;
using DockWindows.Native;

namespace DockWindows.Views;

public partial class SystemHubPopupWindow : Window
{
    private AppSettings _settings;

    public event Action<DockItem, bool, bool>? LaunchItemRequested;
    public event Action<bool>? PopupOpenChanged;

    public SystemHubPopupWindow(AppSettings settings)
    {
        _settings = settings;
        InitializeComponent();
        DwmGlassHelper.ApplyWin11Glass(this, settings.BackdropStyle, Math.Max(0.10, settings.DockOpacity));
        ApplySettings(settings);
    }

    public nint Handle => new WindowInteropHelper(this).Handle;

    public void SetSystemItems(IEnumerable<DockItem> items)
    {
        ItemsGrid.ItemsSource = items.ToList();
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

        UpdateLayout();
        double w = Width;
        double h = Math.Max(180, ActualHeight > 0 ? ActualHeight : 230);
        const double gap = 10;

        double left;
        double top;
        switch (edge)
        {
            case DockEdge.Top:
                left = anchorRectDip.Left + (anchorRectDip.Width - w) / 2.0;
                top = anchorRectDip.Bottom + gap;
                break;
            case DockEdge.Left:
                left = anchorRectDip.Right + gap;
                top = anchorRectDip.Top + (anchorRectDip.Height - h) / 2.0;
                break;
            case DockEdge.Right:
                left = anchorRectDip.Left - w - gap;
                top = anchorRectDip.Top + (anchorRectDip.Height - h) / 2.0;
                break;
            case DockEdge.Bottom:
            default:
                left = anchorRectDip.Left + (anchorRectDip.Width - w) / 2.0;
                top = anchorRectDip.Top - h - gap;
                break;
        }

        Left = Math.Clamp(left, workAreaDip.Left + 6, Math.Max(workAreaDip.Left + 6, workAreaDip.Right - w - 6));
        Top = Math.Clamp(top, workAreaDip.Top + 6, Math.Max(workAreaDip.Top + 6, workAreaDip.Bottom - h - 6));

        Show();
        ApplySettings(_settings);
        Activate();
        PopupOpenChanged?.Invoke(true);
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
