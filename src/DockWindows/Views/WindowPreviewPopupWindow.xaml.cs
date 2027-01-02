using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DockWindows.Models;
using DockWindows.Native;

namespace DockWindows.Views;

public partial class WindowPreviewPopupWindow : Window
{
    private const double CardWidthDip = 208;
    private const double CardHeightDip = 148;
    private const double CardSpacingDip = 8;
    private const double ThumbWidthDip = 192;
    private const double ThumbHeightDip = 110;
    private const int MaxVisibleCards = 5;

    private static readonly Brush CardBg = CreateFrozenBrush(Color.FromArgb(24, 255, 255, 255));
    private static readonly Brush CardHoverBg = CreateFrozenBrush(Color.FromArgb(52, 255, 255, 255));
    private static readonly Brush CardBorderNormal = CreateFrozenBrush(Color.FromArgb(34, 255, 255, 255));
    private static readonly Brush CardBorderForeground = CreateFrozenBrush(Color.FromArgb(165, 96, 165, 250));
    private static readonly Brush ThumbSlotBg = CreateFrozenBrush(Color.FromArgb(64, 15, 23, 42));
    private static readonly Brush CloseHoverBg = CreateFrozenBrush(Color.FromArgb(210, 239, 68, 68));
    private static readonly Brush TextPrimary = CreateFrozenBrush(Color.FromRgb(248, 250, 252));
    private static readonly Brush TextMuted = CreateFrozenBrush(Color.FromArgb(180, 226, 232, 240));

    private sealed class CardBinding
    {
        public required nint SourceHwnd { get; init; }
        public required Border CardBorder { get; init; }
        public required Border ThumbnailSlot { get; init; }
        public required Image FallbackIcon { get; init; }
        public nint ThumbnailHandle { get; set; }
    }

    private readonly DispatcherTimer _closeTimer;
    private readonly List<CardBinding> _cards = [];
    private AppSettings _settings;
    private string? _currentItemKey;
    private bool _isPointerOverPopup;

    public event Action<nint>? WindowActivatedRequested;
    public event Action<nint>? WindowCloseRequested;
    public event Action<bool>? PopupOpenChanged;

    public WindowPreviewPopupWindow(AppSettings settings)
    {
        _settings = settings;
        InitializeComponent();
        DwmGlassHelper.ApplyWin11Glass(
            this,
            settings.BackdropStyle,
            Math.Max(0.28, settings.DockOpacity),
            isToolWindow: true,
            noActivate: true);
        ApplySettings(settings);

        _closeTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(220)
        };
        _closeTimer.Tick += (_, _) =>
        {
            _closeTimer.Stop();
            if (!_isPointerOverPopup)
            {
                ClosePopup();
            }
        };

        CardsScrollViewer.ScrollChanged += (_, _) =>
        {
            if (IsVisible && _cards.Count > 0)
            {
                UpdateAllThumbnails();
            }
        };
    }

    public nint Handle => new WindowInteropHelper(this).Handle;

    public string? CurrentItemKey => _currentItemKey;

    internal static NativeMethods.RECT ComputeThumbnailDestRectPx(Rect slotRectPx, int sourceWidth, int sourceHeight)
    {
        if (slotRectPx.IsEmpty || slotRectPx.Width <= 0 || slotRectPx.Height <= 0)
        {
            return new NativeMethods.RECT();
        }

        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            return new NativeMethods.RECT
            {
                Left = (int)Math.Round(slotRectPx.Left),
                Top = (int)Math.Round(slotRectPx.Top),
                Right = (int)Math.Round(slotRectPx.Right),
                Bottom = (int)Math.Round(slotRectPx.Bottom)
            };
        }

        double scale = Math.Min(slotRectPx.Width / sourceWidth, slotRectPx.Height / sourceHeight);
        double drawW = Math.Max(1, sourceWidth * scale);
        double drawH = Math.Max(1, sourceHeight * scale);
        double left = slotRectPx.Left + (slotRectPx.Width - drawW) / 2.0;
        double top = slotRectPx.Top + (slotRectPx.Height - drawH) / 2.0;

        return new NativeMethods.RECT
        {
            Left = (int)Math.Round(left),
            Top = (int)Math.Round(top),
            Right = (int)Math.Round(left + drawW),
            Bottom = (int)Math.Round(top + drawH)
        };
    }

    public void ApplySettings(AppSettings settings)
    {
        _settings = settings;
        double effectiveOpacity = Math.Max(0.28, settings.DockOpacity);
        RootBorder.Background = DwmGlassHelper.CreateOverlayBrush(settings.BackdropStyle, effectiveOpacity);
        DwmGlassHelper.UpdateGlassBackdrop(this, settings.BackdropStyle, effectiveOpacity);
    }

    public void OpenForItem(
        string itemKey,
        IReadOnlyList<RunningWindowInfo> windows,
        ImageSource? appIcon,
        Rect anchorRectDip,
        DockEdge edge,
        Rect workAreaDip)
    {
        CancelScheduledClose();
        if (windows.Count == 0)
        {
            ClosePopup();
            return;
        }

        UnregisterAllThumbnails();
        CardsPanel.Children.Clear();
        _cards.Clear();
        _currentItemKey = itemKey;

        for (int i = 0; i < windows.Count; i++)
        {
            var win = windows[i];
            var binding = BuildCard(win, appIcon, isLast: i == windows.Count - 1);
            _cards.Add(binding);
            CardsPanel.Children.Add(binding.CardBorder);
        }

        double maxCardsWidth = MaxVisibleCards * CardWidthDip + (MaxVisibleCards - 1) * CardSpacingDip;
        CardsScrollViewer.MaxWidth = Math.Min(maxCardsWidth, Math.Max(CardWidthDip, workAreaDip.Width - 40));

        UpdateLayout();
        PositionPopup(anchorRectDip, edge, workAreaDip);

        bool wasVisible = IsVisible;
        if (!wasVisible)
        {
            Show();
            ApplySettings(_settings);
        }
        UpdateLayout();
        PositionPopup(anchorRectDip, edge, workAreaDip);
        NativeMethods.EnsureTopmostNoActivate(Handle);
        RegisterAndPositionAllThumbnails();

        if (!wasVisible)
        {
            PopupOpenChanged?.Invoke(true);
        }
    }

    private void PositionPopup(Rect anchorRectDip, DockEdge edge, Rect workAreaDip)
    {
        double w = Math.Max(CardWidthDip + 20, ActualWidth > 0 ? ActualWidth : DesiredSize.Width);
        double h = Math.Max(CardHeightDip + 16, ActualHeight > 0 ? ActualHeight : DesiredSize.Height);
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
    }

    public void ScheduleClose(int delayMs = 220)
    {
        _closeTimer.Stop();
        _closeTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(50, delayMs));
        _closeTimer.Start();
    }

    public void CancelScheduledClose()
    {
        _closeTimer.Stop();
    }

    public void ClosePopup()
    {
        _closeTimer.Stop();
        _isPointerOverPopup = false;
        UnregisterAllThumbnails();
        CardsPanel.Children.Clear();
        _cards.Clear();
        _currentItemKey = null;

        if (IsVisible)
        {
            Hide();
            PopupOpenChanged?.Invoke(false);
        }
    }

    private CardBinding BuildCard(RunningWindowInfo win, ImageSource? appIcon, bool isLast)
    {
        var cardBorder = new Border
        {
            Width = CardWidthDip,
            Height = CardHeightDip,
            CornerRadius = new CornerRadius(9),
            Background = CardBg,
            BorderBrush = win.IsForeground ? CardBorderForeground : CardBorderNormal,
            BorderThickness = new Thickness(win.IsForeground ? 1.4 : 1),
            Padding = new Thickness(7, 6, 7, 7),
            Margin = new Thickness(0, 0, isLast ? 0 : CardSpacingDip, 0),
            Cursor = Cursors.Hand
        };

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Header row: icon + title + close button
        var header = new Grid { Margin = new Thickness(1, 0, 0, 5) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var smallIcon = new Image
        {
            Source = appIcon,
            Width = 15,
            Height = 15,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            Stretch = Stretch.Uniform
        };
        RenderOptions.SetBitmapScalingMode(smallIcon, BitmapScalingMode.HighQuality);
        Grid.SetColumn(smallIcon, 0);
        header.Children.Add(smallIcon);

        var titleText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(win.Title) ? win.ExeName : win.Title,
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"),
            FontSize = 11.5,
            Foreground = win.IsForeground ? TextPrimary : TextMuted,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(titleText, 1);
        header.Children.Add(titleText);

        var closeBtn = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(5),
            Background = Brushes.Transparent,
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            Child = new TextBlock
            {
                Text = "✕",
                FontSize = 10,
                Foreground = TextMuted,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        closeBtn.MouseEnter += (_, _) => closeBtn.Background = CloseHoverBg;
        closeBtn.MouseLeave += (_, _) => closeBtn.Background = Brushes.Transparent;
        closeBtn.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            RequestCloseCard(win.Hwnd);
        };
        Grid.SetColumn(closeBtn, 2);
        header.Children.Add(closeBtn);

        Grid.SetRow(header, 0);
        rootGrid.Children.Add(header);

        // Thumbnail slot with centered fallback icon
        var thumbSlot = new Border
        {
            Width = ThumbWidthDip,
            Height = ThumbHeightDip,
            CornerRadius = new CornerRadius(6),
            Background = ThumbSlotBg,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            ClipToBounds = true
        };
        var fallbackIcon = new Image
        {
            Source = appIcon,
            Width = 36,
            Height = 36,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.85,
            Stretch = Stretch.Uniform
        };
        RenderOptions.SetBitmapScalingMode(fallbackIcon, BitmapScalingMode.HighQuality);
        thumbSlot.Child = fallbackIcon;
        Grid.SetRow(thumbSlot, 1);
        rootGrid.Children.Add(thumbSlot);

        cardBorder.Child = rootGrid;

        cardBorder.MouseEnter += (_, _) => cardBorder.Background = CardHoverBg;
        cardBorder.MouseLeave += (_, _) => cardBorder.Background = CardBg;
        cardBorder.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            nint hwnd = win.Hwnd;
            ClosePopup();
            WindowActivatedRequested?.Invoke(hwnd);
        };
        cardBorder.MouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle)
            {
                e.Handled = true;
                RequestCloseCard(win.Hwnd);
            }
        };

        return new CardBinding
        {
            SourceHwnd = win.Hwnd,
            CardBorder = cardBorder,
            ThumbnailSlot = thumbSlot,
            FallbackIcon = fallbackIcon
        };
    }

    private void RequestCloseCard(nint hWnd)
    {
        WindowCloseRequested?.Invoke(hWnd);

        var card = _cards.FirstOrDefault(c => c.SourceHwnd == hWnd);
        if (card is null)
        {
            return;
        }
        if (card.ThumbnailHandle != 0)
        {
            NativeMethods.DwmUnregisterThumbnail(card.ThumbnailHandle);
            card.ThumbnailHandle = 0;
        }
        _cards.Remove(card);
        CardsPanel.Children.Remove(card.CardBorder);

        if (_cards.Count == 0)
        {
            ClosePopup();
            return;
        }

        for (int i = 0; i < _cards.Count; i++)
        {
            _cards[i].CardBorder.Margin = new Thickness(0, 0, i == _cards.Count - 1 ? 0 : CardSpacingDip, 0);
        }
        UpdateLayout();
        UpdateAllThumbnails();
    }

    private void RegisterAndPositionAllThumbnails()
    {
        nint destHwnd = Handle;
        if (destHwnd == 0)
        {
            return;
        }

        foreach (var card in _cards)
        {
            if (!NativeMethods.IsWindow(card.SourceHwnd))
            {
                card.FallbackIcon.Visibility = Visibility.Visible;
                continue;
            }

            int hr = NativeMethods.DwmRegisterThumbnail(destHwnd, card.SourceHwnd, out nint thumbId);
            if (hr != 0 || thumbId == 0)
            {
                card.FallbackIcon.Visibility = Visibility.Visible;
                continue;
            }

            card.ThumbnailHandle = thumbId;
            PositionSingleThumbnail(card);
        }
    }

    private void UpdateAllThumbnails()
    {
        foreach (var card in _cards)
        {
            if (card.ThumbnailHandle != 0)
            {
                PositionSingleThumbnail(card);
            }
        }
    }

    private void PositionSingleThumbnail(CardBinding card)
    {
        if (card.ThumbnailHandle == 0 || !IsVisible)
        {
            return;
        }

        var (scaleX, scaleY) = MonitorHelper.GetDpiScale(this);
        Point topLeftDip = card.ThumbnailSlot.TranslatePoint(new Point(0, 0), this);
        var slotPx = new Rect(
            topLeftDip.X * scaleX,
            topLeftDip.Y * scaleY,
            card.ThumbnailSlot.ActualWidth * scaleX,
            card.ThumbnailSlot.ActualHeight * scaleY);

        // Hide thumbnail if scrolled out of viewport
        Point scrollTl = card.ThumbnailSlot.TranslatePoint(new Point(0, 0), CardsScrollViewer);
        bool inViewport = scrollTl.X + card.ThumbnailSlot.ActualWidth > 2
                          && scrollTl.X < CardsScrollViewer.ActualWidth - 2;

        if (!inViewport)
        {
            var hideProps = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
            {
                dwFlags = NativeMethods.DWM_TNP_VISIBLE,
                fVisible = false
            };
            NativeMethods.DwmUpdateThumbnailProperties(card.ThumbnailHandle, ref hideProps);
            return;
        }

        int srcW = 0;
        int srcH = 0;
        if (NativeMethods.DwmQueryThumbnailSourceSize(card.ThumbnailHandle, out var srcSize) == 0)
        {
            srcW = srcSize.cx;
            srcH = srcSize.cy;
        }

        if (srcW <= 0 || srcH <= 0)
        {
            card.FallbackIcon.Visibility = Visibility.Visible;
            var hideProps = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
            {
                dwFlags = NativeMethods.DWM_TNP_VISIBLE,
                fVisible = false
            };
            NativeMethods.DwmUpdateThumbnailProperties(card.ThumbnailHandle, ref hideProps);
            return;
        }

        var destRect = ComputeThumbnailDestRectPx(slotPx, srcW, srcH);
        var props = new NativeMethods.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = NativeMethods.DWM_TNP_RECTDESTINATION
                      | NativeMethods.DWM_TNP_OPACITY
                      | NativeMethods.DWM_TNP_VISIBLE
                      | NativeMethods.DWM_TNP_SOURCECLIENTAREAONLY,
            rcDestination = destRect,
            opacity = 255,
            fVisible = true,
            fSourceClientAreaOnly = false
        };
        int hr = NativeMethods.DwmUpdateThumbnailProperties(card.ThumbnailHandle, ref props);
        card.FallbackIcon.Visibility = hr == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UnregisterAllThumbnails()
    {
        foreach (var card in _cards)
        {
            if (card.ThumbnailHandle != 0)
            {
                NativeMethods.DwmUnregisterThumbnail(card.ThumbnailHandle);
                card.ThumbnailHandle = 0;
            }
        }
    }

    private void OnPopupMouseEnter(object sender, MouseEventArgs e)
    {
        _isPointerOverPopup = true;
        CancelScheduledClose();
    }

    private void OnPopupMouseLeave(object sender, MouseEventArgs e)
    {
        _isPointerOverPopup = false;
        ScheduleClose(220);
    }

    private void OnScrollWheel(object sender, MouseWheelEventArgs e)
    {
        CardsScrollViewer.ScrollToHorizontalOffset(CardsScrollViewer.HorizontalOffset - e.Delta * 0.6);
        e.Handled = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        _closeTimer.Stop();
        UnregisterAllThumbnails();
        base.OnClosed(e);
    }

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
