using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using DockWindows.Models;
using DockWindows.Native;
using DockWindows.Services;

namespace DockWindows.Views;

public partial class TrayOverflowPopupWindow : Window
{
    private const double TileSizeDip = 38;
    private const double IconSizeDip = 20;

    private static readonly Brush TileHoverBg = CreateFrozenBrush(Color.FromArgb(46, 255, 255, 255));
    private static readonly Brush TilePressedBg = CreateFrozenBrush(Color.FromArgb(72, 255, 255, 255));

    private AppSettings _settings;
    private Rect _lastAnchorRectDip;
    private DockEdge _lastEdge = DockEdge.Bottom;
    private Rect _lastWorkAreaDip;

    public event Action? OpeningRequested;
    public event Action<NativeTrayIconEntry, TrayMouseAction, int, int>? IconActionRequested;
    public event Action? OpenNativeTrayRequested;
    public event Action? RefreshRequested;
    public event Action<bool>? PopupOpenChanged;

    public TrayOverflowPopupWindow(AppSettings settings)
    {
        _settings = settings;
        InitializeComponent();
        DwmGlassHelper.ApplyWin11Glass(this, settings.BackdropStyle, Math.Max(0.18, settings.DockOpacity));
        ApplySettings(settings);
        SizeChanged += (_, _) =>
        {
            if (IsVisible && !_lastAnchorRectDip.IsEmpty && !_lastWorkAreaDip.IsEmpty)
            {
                RepositionToAnchor();
            }
        };
    }

    public nint Handle => new WindowInteropHelper(this).Handle;

    public void ApplySettings(AppSettings settings)
    {
        _settings = settings;
        double effectiveOpacity = Math.Max(0.18, settings.DockOpacity);
        RootBorder.Background = DwmGlassHelper.CreateOverlayBrush(settings.BackdropStyle, effectiveOpacity);
        DwmGlassHelper.UpdateGlassBackdrop(this, settings.BackdropStyle, effectiveOpacity);
    }

    public void SetItems(IReadOnlyList<NativeTrayIconEntry> items)
    {
        IconsWrapPanel.Children.Clear();
        bool empty = items.Count == 0;
        EmptyHintText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        IconsWrapPanel.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;

        if (empty)
        {
            EmptyHintText.Text = "暂未收到托盘图标\n可稍候或点「原生托盘」";
        }
        else
        {
            int cols = Math.Clamp(items.Count, 1, 5);
            IconsWrapPanel.MaxWidth = cols * TileSizeDip + 2;
            foreach (var entry in items)
            {
                IconsWrapPanel.Children.Add(BuildIconTile(entry));
            }
        }

        if (IsVisible && !_lastAnchorRectDip.IsEmpty && !_lastWorkAreaDip.IsEmpty)
        {
            RepositionToAnchor();
        }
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

        EmptyHintText.Text = "正在读取托盘图标…";
        OpeningRequested?.Invoke();

        UpdateLayout();
        RepositionToAnchor();

        Show();
        ApplySettings(_settings);
        RepositionToAnchor();
        Activate();
        PopupOpenChanged?.Invoke(true);
    }

    public void ClosePopup()
    {
        if (IsVisible)
        {
            Hide();
            PopupOpenChanged?.Invoke(false);
        }
    }

    private void RepositionToAnchor()
    {
        UpdateLayout();
        double w = Math.Max(148, ActualWidth > 0 ? ActualWidth : DesiredSize.Width);
        double h = Math.Max(78, ActualHeight > 0 ? ActualHeight : DesiredSize.Height);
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

    private UIElement BuildIconTile(NativeTrayIconEntry entry)
    {
        var tile = new Border
        {
            Width = TileSizeDip,
            Height = TileSizeDip,
            CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = string.IsNullOrWhiteSpace(entry.Tip) ? null : entry.Tip
        };

        var img = new Image
        {
            Source = entry.Icon,
            Width = IconSizeDip,
            Height = IconSizeDip,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Stretch = Stretch.Uniform
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        tile.Child = img;

        tile.MouseEnter += (_, _) => tile.Background = TileHoverBg;
        tile.MouseLeave += (_, _) => tile.Background = Brushes.Transparent;

        tile.MouseLeftButtonDown += (_, e) =>
        {
            tile.Background = TilePressedBg;
            RecordTileRectPx(tile, entry);
            if (e.ClickCount >= 2)
            {
                e.Handled = true;
                var pt = GetScreenCursorOrCenter(tile);
                ClosePopup();
                IconActionRequested?.Invoke(entry, TrayMouseAction.DoubleClick, pt.X, pt.Y);
            }
        };

        tile.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            tile.Background = TileHoverBg;
            RecordTileRectPx(tile, entry);
            var pt = GetScreenCursorOrCenter(tile);
            ClosePopup();
            IconActionRequested?.Invoke(entry, TrayMouseAction.LeftClick, pt.X, pt.Y);
        };

        tile.MouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle)
            {
                e.Handled = true;
                RecordTileRectPx(tile, entry);
                var pt = GetScreenCursorOrCenter(tile);
                ClosePopup();
                IconActionRequested?.Invoke(entry, TrayMouseAction.MiddleClick, pt.X, pt.Y);
            }
        };

        tile.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            RecordTileRectPx(tile, entry);
            var pt = GetScreenCursorOrCenter(tile);
            ClosePopup();
            IconActionRequested?.Invoke(entry, TrayMouseAction.RightClick, pt.X, pt.Y);
        };

        return tile;
    }

    private void RecordTileRectPx(FrameworkElement tile, NativeTrayIconEntry entry)
    {
        try
        {
            var (scaleX, scaleY) = MonitorHelper.GetDpiScale(this);
            Point tl = tile.PointToScreen(new Point(0, 0));
            entry.LastTileRectPx = new Rect(tl.X, tl.Y, tile.ActualWidth * scaleX, tile.ActualHeight * scaleY);
        }
        catch
        {
            // Ignore coordinate lookup errors if window is closing.
        }
    }

    private static NativeMethods.POINT GetScreenCursorOrCenter(FrameworkElement tile)
    {
        if (NativeMethods.GetCursorPos(out var pt))
        {
            return pt;
        }
        try
        {
            Point center = tile.PointToScreen(new Point(tile.ActualWidth / 2.0, tile.ActualHeight / 2.0));
            return new NativeMethods.POINT { X = (int)Math.Round(center.X), Y = (int)Math.Round(center.Y) };
        }
        catch
        {
            return default;
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        RefreshRequested?.Invoke();
    }

    private void OnOpenNativeTrayClick(object sender, RoutedEventArgs e)
    {
        ClosePopup();
        OpenNativeTrayRequested?.Invoke();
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

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
