using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DockWindows.Models;
using DockWindows.Native;
using DockWindows.Services;

namespace DockWindows.Views;

public partial class DockWindow : Window, INotifyPropertyChanged
{
    private const string InternalDragFormat = "DockWindows.InternalItemId";

    private readonly DockTooltipWindow _tooltip;
    private readonly FolderPopupWindow _folderPopup;
    private readonly SystemHubPopupWindow _systemHubPopup;
    private AppSettings _settings;
    private Point _dragStartPoint;
    private DockItem? _dragCandidate;
    private bool _isDraggingInternal;
    private bool _isContextMenuOpen;
    private bool _isLogicallyVisible = true;
    private bool _areDesktopIconsHidden;
    private Rect _lastDockBoundsPx = Rect.Empty;
    private Func<nint, bool>? _isOwnWindowPredicate;
    private HwndSource? _hwndSource;
    private nint _foregroundBeforeClick;
    private bool? _lastIsVertical;
    private GlassBackdropStyle? _lastBackdropStyle;
    private double _lastDockOpacity = -1;

    public ObservableCollection<DockItem> PinnedItems { get; } = [];
    public double IconSize => _settings.ComputedDockIconSize;
    public double DockThickness => _settings.ComputedDockThickness;
    public double ActionButtonSize => Math.Clamp(Math.Round(IconSize + 6), IconSize + 2, Math.Max(IconSize + 2, DockThickness - 4));
    public double DividerLength => Math.Round(Math.Clamp(IconSize * 0.78, 18, DockThickness - 14));

    public Thickness PinnedItemMargin
    {
        get
        {
            double half = _settings.LayoutMetrics.IconSpacing / 2.0;
            bool isVertical = _settings.DockEdge is DockEdge.Left or DockEdge.Right;
            return isVertical ? new Thickness(0, half, 0, half) : new Thickness(half, 0, half, 0);
        }
    }

    public Thickness ActionButtonMargin
    {
        get
        {
            double extraPerSide = Math.Max(0, (ActionButtonSize - IconSize) / 2.0);
            double half = Math.Max(1.0, (_settings.LayoutMetrics.IconSpacing / 2.0) - extraPerSide);
            bool isVertical = _settings.DockEdge is DockEdge.Left or DockEdge.Right;
            return isVertical ? new Thickness(0, half, 0, half) : new Thickness(half, 0, half, 0);
        }
    }

    public bool AreDesktopIconsHidden
    {
        get => _areDesktopIconsHidden;
        private set
        {
            if (_areDesktopIconsHidden != value)
            {
                _areDesktopIconsHidden = value;
                OnPropertyChanged();
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? DesktopIconsToggleRequested;
    public event Action? LaunchpadRequested;
    public event Action? SettingsRequested;
    public event Action<DockItem, bool, bool, bool, nint>? LaunchItemRequested;
    public event Action<DockItem>? UnpinRequested;
    public event Action<DockItem>? EditItemRequested;
    public event Action<string[]>? ExternalFilesDropped;
    public event Action<List<string>>? ReorderCompleted;
    public event Action<bool>? BusyStateChanged;

    public DockWindow(
        AppSettings settings,
        DockTooltipWindow tooltip,
        FolderPopupWindow folderPopup,
        SystemHubPopupWindow systemHubPopup)
    {
        _settings = settings;
        _tooltip = tooltip;
        _folderPopup = folderPopup;
        _systemHubPopup = systemHubPopup;
        _areDesktopIconsHidden = settings.HideDesktopIcons;

        _folderPopup.PopupOpenChanged += _ => NotifyBusyState();
        _systemHubPopup.PopupOpenChanged += _ => NotifyBusyState();

        InitializeComponent();
        DataContext = this;
        PinnedItemsControl.ItemsSource = PinnedItems;

        DwmGlassHelper.ApplyWin11Glass(
            this,
            settings.BackdropStyle,
            settings.DockOpacity,
            isToolWindow: true,
            noActivate: false,
            borderColorBgr: NativeMethods.DWMWA_COLOR_NONE);

        SizeChanged += (_, _) => Reposition();
        Loaded += (_, _) =>
        {
            ApplySettings(_settings);
            Reposition();
        };
    }

    public nint Handle => new WindowInteropHelper(this).Handle;

    public void SetOwnWindowPredicate(Func<nint, bool> predicate) => _isOwnWindowPredicate = predicate;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwndSource = HwndSource.FromHwnd(Handle);
        _hwndSource?.AddHook(WndProc);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
        base.OnClosed(e);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_MOUSEACTIVATE)
        {
            nint fg = NativeMethods.GetForegroundWindow();
            if (fg != 0 && !IsOwnWindow(fg))
            {
                _foregroundBeforeClick = GetRootOrSelf(fg);
            }
            else if (fg == 0)
            {
                _foregroundBeforeClick = 0;
            }
        }
        else if (msg == NativeMethods.WM_ACTIVATE)
        {
            int state = (int)(wParam & 0xFFFF);
            if (state == 0)
            {
                _foregroundBeforeClick = 0;
            }
            else if (lParam != 0 && !IsOwnWindow(lParam))
            {
                _foregroundBeforeClick = GetRootOrSelf(lParam);
            }
        }
        return 0;
    }

    private bool IsOwnWindow(nint hWnd)
    {
        if (hWnd == 0)
        {
            return false;
        }
        nint root = GetRootOrSelf(hWnd);
        return root == Handle || (_isOwnWindowPredicate?.Invoke(root) == true);
    }

    private static nint GetRootOrSelf(nint hWnd)
    {
        nint root = NativeMethods.GetAncestor(hWnd, NativeMethods.GA_ROOT);
        return root != 0 ? root : hWnd;
    }

    public void UpdateDesktopIconsHiddenState(bool hidden)
    {
        AreDesktopIconsHidden = hidden;
    }

    public Rect GetDockBoundsPx()
    {
        if (!_lastDockBoundsPx.IsEmpty)
        {
            return _lastDockBoundsPx;
        }
        return ComputeExpectedDockBoundsPx();
    }

    public void UpdateItems(IEnumerable<DockItem> items)
    {
        PinnedItems.Clear();
        foreach (var item in items.Where(i => i.IsPinnedToDock).OrderBy(i => i.DockOrder))
        {
            PinnedItems.Add(item);
        }
        bool hasPinned = PinnedItems.Count > 0;
        Divider1.Visibility = hasPinned ? Visibility.Visible : Visibility.Collapsed;
        PinnedScrollViewer.Visibility = hasPinned ? Visibility.Visible : Visibility.Collapsed;
        Dispatcher.BeginInvoke(Reposition, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    public void ApplySettings(AppSettings settings)
    {
        _settings = settings;
        AreDesktopIconsHidden = settings.HideDesktopIcons;

        DockRootBorder.Background = DwmGlassHelper.CreateOverlayBrush(settings.BackdropStyle, settings.DockOpacity);
        if (_lastBackdropStyle != settings.BackdropStyle || Math.Abs(_lastDockOpacity - settings.DockOpacity) > 0.0001)
        {
            _lastBackdropStyle = settings.BackdropStyle;
            _lastDockOpacity = settings.DockOpacity;
            DwmGlassHelper.UpdateGlassBackdrop(this, settings.BackdropStyle, settings.DockOpacity);
        }

        bool isVertical = settings.DockEdge is DockEdge.Left or DockEdge.Right;
        LeftButtonsPanel.Orientation = isVertical ? Orientation.Vertical : Orientation.Horizontal;
        RightButtonsPanel.Orientation = isVertical ? Orientation.Vertical : Orientation.Horizontal;

        var metrics = settings.LayoutMetrics;
        double thickness = DockThickness;
        double padEnd = metrics.EndPadding;
        double divGap = metrics.DividerMargin;

        if (isVertical)
        {
            MainLayout.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            MainLayout.ColumnDefinitions[2].Width = GridLength.Auto;
            MainLayout.RowDefinitions[0].Height = GridLength.Auto;
            MainLayout.RowDefinitions[2].Height = new GridLength(1, GridUnitType.Star);
            MainLayout.HorizontalAlignment = HorizontalAlignment.Stretch;
            MainLayout.VerticalAlignment = VerticalAlignment.Center;
            PinnedScrollViewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            PinnedScrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
            PinnedScrollViewer.HorizontalAlignment = HorizontalAlignment.Stretch;
            PinnedScrollViewer.VerticalAlignment = VerticalAlignment.Center;

            Grid.SetColumn(LeftButtonsPanel, 0); Grid.SetRow(LeftButtonsPanel, 0);
            Grid.SetColumn(Divider1, 0); Grid.SetRow(Divider1, 1);
            Grid.SetColumn(PinnedScrollViewer, 0); Grid.SetRow(PinnedScrollViewer, 2);
            Grid.SetColumn(Divider2, 0); Grid.SetRow(Divider2, 3);
            Grid.SetColumn(RightButtonsPanel, 0); Grid.SetRow(RightButtonsPanel, 4);

            DockRootBorder.Width = thickness;
            DockRootBorder.MinWidth = thickness;
            DockRootBorder.Height = double.NaN;
            DockRootBorder.MinHeight = 0;
            DockRootBorder.Padding = new Thickness(0, padEnd, 0, padEnd);
            Divider1.Width = DividerLength; Divider1.Height = 1; Divider1.Margin = new Thickness(0, divGap, 0, divGap);
            Divider2.Width = DividerLength; Divider2.Height = 1; Divider2.Margin = new Thickness(0, divGap, 0, divGap);
            HandleBar.Width = 3.5; HandleBar.Height = 40;
            HandleBar.HorizontalAlignment = settings.DockEdge == DockEdge.Left ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            HandleBar.VerticalAlignment = VerticalAlignment.Center;
            HandleBar.Margin = settings.DockEdge == DockEdge.Left ? new Thickness(0, 0, 3, 0) : new Thickness(3, 0, 0, 0);
        }
        else
        {
            MainLayout.ColumnDefinitions[0].Width = GridLength.Auto;
            MainLayout.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            MainLayout.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
            MainLayout.RowDefinitions[2].Height = GridLength.Auto;
            MainLayout.VerticalAlignment = VerticalAlignment.Stretch;
            MainLayout.HorizontalAlignment = HorizontalAlignment.Center;
            PinnedScrollViewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
            PinnedScrollViewer.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            PinnedScrollViewer.VerticalAlignment = VerticalAlignment.Stretch;
            PinnedScrollViewer.HorizontalAlignment = HorizontalAlignment.Center;

            Grid.SetColumn(LeftButtonsPanel, 0); Grid.SetRow(LeftButtonsPanel, 0);
            Grid.SetColumn(Divider1, 1); Grid.SetRow(Divider1, 0);
            Grid.SetColumn(PinnedScrollViewer, 2); Grid.SetRow(PinnedScrollViewer, 0);
            Grid.SetColumn(Divider2, 3); Grid.SetRow(Divider2, 0);
            Grid.SetColumn(RightButtonsPanel, 4); Grid.SetRow(RightButtonsPanel, 0);

            DockRootBorder.Height = thickness;
            DockRootBorder.MinHeight = thickness;
            DockRootBorder.Width = double.NaN;
            DockRootBorder.MinWidth = 0;
            DockRootBorder.Padding = new Thickness(padEnd, 0, padEnd, 0);
            Divider1.Width = 1; Divider1.Height = DividerLength; Divider1.Margin = new Thickness(divGap, 0, divGap, 0);
            Divider2.Width = 1; Divider2.Height = DividerLength; Divider2.Margin = new Thickness(divGap, 0, divGap, 0);
            HandleBar.Width = 44; HandleBar.Height = 3.5;
            HandleBar.HorizontalAlignment = HorizontalAlignment.Center;
            HandleBar.VerticalAlignment = settings.DockEdge == DockEdge.Top ? VerticalAlignment.Bottom : VerticalAlignment.Top;
            HandleBar.Margin = settings.DockEdge == DockEdge.Top ? new Thickness(0, 0, 0, 3) : new Thickness(0, 3, 0, 0);
        }

        if (_lastIsVertical != isVertical)
        {
            _lastIsVertical = isVertical;
            var factory = new FrameworkElementFactory(typeof(StackPanel));
            factory.SetValue(StackPanel.OrientationProperty, isVertical ? Orientation.Vertical : Orientation.Horizontal);
            factory.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
            factory.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            PinnedItemsControl.ItemsPanel = new ItemsPanelTemplate(factory);
        }

        OnPropertyChanged(nameof(IconSize));
        OnPropertyChanged(nameof(DockThickness));
        OnPropertyChanged(nameof(ActionButtonSize));
        OnPropertyChanged(nameof(DividerLength));
        OnPropertyChanged(nameof(PinnedItemMargin));
        OnPropertyChanged(nameof(ActionButtonMargin));
        UpdateLayout();
        Reposition();
    }

    public void Reposition()
    {
        var monitor = MonitorHelper.GetTargetMonitor(_settings.MonitorDeviceName);
        var (scaleX, scaleY) = MonitorHelper.GetDpiScale(this);
        var workDip = MonitorHelper.ToDipRect(monitor.WorkingAreaPx, scaleX, scaleY);

        MaxWidth = Math.Max(260, workDip.Width - 24);
        MaxHeight = Math.Max(220, workDip.Height - 24);
        UpdateLayout();

        double w = ActualWidth > 0 ? ActualWidth : DesiredSize.Width;
        double h = ActualHeight > 0 ? ActualHeight : DesiredSize.Height;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        var pos = MonitorHelper.ComputeDockPlacement(workDip, new Size(w, h), _settings.DockEdge, _settings.EdgeMarginPx);
        Left = pos.X;
        Top = pos.Y;

        _lastDockBoundsPx = new Rect(pos.X * scaleX, pos.Y * scaleY, w * scaleX, h * scaleY);
    }

    public void SetSmartVisibility(bool visible)
    {
        if (_isLogicallyVisible == visible)
        {
            return;
        }
        _isLogicallyVisible = visible;
        _tooltip.HideTooltip();

        if (visible)
        {
            if (!IsVisible)
            {
                Show();
            }
            DwmGlassHelper.UpdateGlassBackdrop(this, _settings.BackdropStyle, _settings.DockOpacity);
            Reposition();
            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            DockRootBorder.BeginAnimation(OpacityProperty, fadeIn);
        }
        else
        {
            var fadeOut = new DoubleAnimation(DockRootBorder.Opacity, 0, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
            };
            fadeOut.Completed += (_, _) =>
            {
                if (!_isLogicallyVisible && IsVisible)
                {
                    Hide();
                }
            };
            DockRootBorder.BeginAnimation(OpacityProperty, fadeOut);
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private void NotifyBusyState()
    {
        BusyStateChanged?.Invoke(_folderPopup.IsVisible || _systemHubPopup.IsVisible || _isContextMenuOpen || _isDraggingInternal);
    }

    private void OnPinnedScrollWheel(object sender, MouseWheelEventArgs e)
    {
        bool isVertical = _settings.DockEdge is DockEdge.Left or DockEdge.Right;
        if (isVertical)
        {
            PinnedScrollViewer.ScrollToVerticalOffset(PinnedScrollViewer.VerticalOffset - e.Delta * 0.5);
        }
        else
        {
            PinnedScrollViewer.ScrollToHorizontalOffset(PinnedScrollViewer.HorizontalOffset - e.Delta * 0.5);
        }
        e.Handled = true;
    }

    private Rect ComputeExpectedDockBoundsPx()
    {
        var monitor = MonitorHelper.GetTargetMonitor(_settings.MonitorDeviceName);
        var (scaleX, scaleY) = MonitorHelper.GetDpiScale(this);
        var workDip = MonitorHelper.ToDipRect(monitor.WorkingAreaPx, scaleX, scaleY);
        double w = ActualWidth > 0 ? ActualWidth : 280;
        double h = ActualHeight > 0 ? ActualHeight : 64;
        var pos = MonitorHelper.ComputeDockPlacement(workDip, new Size(w, h), _settings.DockEdge, _settings.EdgeMarginPx);
        return new Rect(pos.X * scaleX, pos.Y * scaleY, w * scaleX, h * scaleY);
    }

    private void OnDesktopIconsToggleClick(object sender, RoutedEventArgs e)
    {
        _tooltip.HideTooltip();
        DesktopIconsToggleRequested?.Invoke();
    }

    private void OnDesktopIconsButtonMouseEnter(object sender, MouseEventArgs e)
    {
        if (_settings.ShowHoverTooltip && sender is FrameworkElement el)
        {
            string tip = AreDesktopIconsHidden ? "显示桌面图标" : "隐藏桌面图标";
            ShowTooltipForElement(tip, el);
        }
    }

    private void OnLaunchpadClick(object sender, RoutedEventArgs e)
    {
        _tooltip.HideTooltip();
        LaunchpadRequested?.Invoke();
    }

    private void OnSystemHubClick(object sender, RoutedEventArgs e)
    {
        _tooltip.HideTooltip();
        if (sender is not FrameworkElement el)
        {
            return;
        }
        var monitor = MonitorHelper.GetTargetMonitor(_settings.MonitorDeviceName);
        var (scaleX, scaleY) = MonitorHelper.GetDpiScale(this);
        var workDip = MonitorHelper.ToDipRect(monitor.WorkingAreaPx, scaleX, scaleY);
        _systemHubPopup.OpenAt(GetElementScreenRectDip(el), _settings.DockEdge, workDip);
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        _tooltip.HideTooltip();
        SettingsRequested?.Invoke();
    }

    private void OnLaunchpadButtonMouseEnter(object sender, MouseEventArgs e)
    {
        if (_settings.ShowHoverTooltip && sender is FrameworkElement el)
        {
            ShowTooltipForElement($"启动台（{_settings.LaunchpadHotkey}）", el);
        }
    }

    private void OnSystemHubButtonMouseEnter(object sender, MouseEventArgs e)
    {
        if (_settings.ShowHoverTooltip && sender is FrameworkElement el)
        {
            ShowTooltipForElement("系统入口（此电脑 / 设置 / 回收站 / 控制面板）", el);
        }
    }

    private void OnSettingsButtonMouseEnter(object sender, MouseEventArgs e)
    {
        if (_settings.ShowHoverTooltip && sender is FrameworkElement el)
        {
            ShowTooltipForElement("设置", el);
        }
    }

    private void OnItemMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement el || el.Tag is not DockItem item)
        {
            return;
        }

        AnimateItemHover(el, hovered: true);
        if (_settings.ShowHoverTooltip)
        {
            ShowTooltipForElement(item.Name, el);
        }
    }

    private void OnItemMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement el && el.Tag is DockItem)
        {
            AnimateItemHover(el, hovered: false);
        }
        _tooltip.HideTooltip();
    }

    private void OnDockMouseLeave(object sender, MouseEventArgs e)
    {
        _tooltip.HideTooltip();
    }

    private void ShowTooltipForElement(string text, FrameworkElement element)
    {
        var anchorDip = GetElementScreenRectDip(element);
        _tooltip.ShowAt(text, anchorDip, _settings.DockEdge);
    }

    private Rect GetElementScreenRectDip(FrameworkElement element)
    {
        var (scaleX, scaleY) = MonitorHelper.GetDpiScale(this);
        Point topLeftPx = element.PointToScreen(new Point(0, 0));
        return new Rect(topLeftPx.X / scaleX, topLeftPx.Y / scaleY, element.ActualWidth, element.ActualHeight);
    }

    private void AnimateItemHover(FrameworkElement el, bool hovered)
    {
        if (el.RenderTransform is not TransformGroup tg || tg.Children.Count < 2)
        {
            return;
        }

        var scale = (ScaleTransform)tg.Children[0];
        var shift = (TranslateTransform)tg.Children[1];

        double targetScale = hovered ? 1.13 : 1.0;
        double shiftMag = hovered ? 4.5 : 0.0;
        double targetX = _settings.DockEdge switch
        {
            DockEdge.Left => shiftMag,
            DockEdge.Right => -shiftMag,
            _ => 0
        };
        double targetY = _settings.DockEdge switch
        {
            DockEdge.Top => shiftMag,
            DockEdge.Bottom => -shiftMag,
            _ => 0
        };

        var dur = TimeSpan.FromMilliseconds(hovered ? 120 : 150);
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(targetScale, dur) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(targetScale, dur) { EasingFunction = ease });
        shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(targetX, dur) { EasingFunction = ease });
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(targetY, dur) { EasingFunction = ease });
    }

    private void AnimateItemBounce(FrameworkElement el)
    {
        if (el.RenderTransform is not TransformGroup tg || tg.Children.Count < 2)
        {
            return;
        }
        var shift = (TranslateTransform)tg.Children[1];
        bool isVertical = _settings.DockEdge is DockEdge.Left or DockEdge.Right;
        double dir = _settings.DockEdge is DockEdge.Top or DockEdge.Left ? 1 : -1;
        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(10 * dir, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(95))));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(210))));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(5 * dir, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(285))));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(360))));
        shift.BeginAnimation(isVertical ? TranslateTransform.XProperty : TranslateTransform.YProperty, anim);
    }

    private void OnItemMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DockItem item })
        {
            _dragStartPoint = e.GetPosition(this);
            _dragCandidate = item;
            _isDraggingInternal = false;
        }
    }

    private void OnItemMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragCandidate is null || e.LeftButton != MouseButtonState.Pressed || _isDraggingInternal)
        {
            return;
        }

        Point pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _dragStartPoint.X) < 6 && Math.Abs(pos.Y - _dragStartPoint.Y) < 6)
        {
            return;
        }

        _isDraggingInternal = true;
        _foregroundBeforeClick = 0;
        _tooltip.HideTooltip();
        NotifyBusyState();
        try
        {
            var data = new DataObject(InternalDragFormat, _dragCandidate.Id);
            DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Move);
        }
        finally
        {
            _isDraggingInternal = false;
            _dragCandidate = null;
            NotifyBusyState();
        }
    }

    private void OnItemMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingInternal || sender is not FrameworkElement el || el.Tag is not DockItem item)
        {
            _dragCandidate = null;
            return;
        }

        _dragCandidate = null;
        _tooltip.HideTooltip();
        AnimateItemBounce(el);

        if (item.Kind == EntryKind.Folder && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            var monitor = MonitorHelper.GetTargetMonitor(_settings.MonitorDeviceName);
            var (scaleX, scaleY) = MonitorHelper.GetDpiScale(this);
            var workDip = MonitorHelper.ToDipRect(monitor.WorkingAreaPx, scaleX, scaleY);
            _folderPopup.OpenFolder(item.TargetPath, GetElementScreenRectDip(el), _settings.DockEdge, workDip);
            return;
        }

        bool forceNew = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        nint prevFg = _foregroundBeforeClick;
        _foregroundBeforeClick = 0;
        LaunchItemRequested?.Invoke(item, forceNew, false, !forceNew, prevFg);
    }

    private void OnItemDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(InternalDragFormat))
        {
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
        }
        else if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnItemDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(InternalDragFormat) && sender is FrameworkElement { Tag: DockItem targetItem })
        {
            string? draggedId = e.Data.GetData(InternalDragFormat) as string;
            if (!string.IsNullOrWhiteSpace(draggedId) && draggedId != targetItem.Id)
            {
                var dragged = PinnedItems.FirstOrDefault(i => i.Id == draggedId);
                if (dragged is not null)
                {
                    int oldIdx = PinnedItems.IndexOf(dragged);
                    int newIdx = PinnedItems.IndexOf(targetItem);
                    if (oldIdx >= 0 && newIdx >= 0)
                    {
                        PinnedItems.Move(oldIdx, newIdx);
                        ReorderCompleted?.Invoke(PinnedItems.Select(i => i.Id).ToList());
                    }
                }
            }
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            OnExternalDrop(sender, e);
        }
    }

    private void OnExternalDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    private void OnExternalDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            ExternalFilesDropped?.Invoke(files);
            e.Handled = true;
        }
    }

    private void OnItemRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: DockItem item })
        {
            return;
        }

        e.Handled = true;
        _tooltip.HideTooltip();

        var menu = new ContextMenu();
        var openItem = new MenuItem { Header = item.Kind == EntryKind.Folder ? "在资源管理器中打开" : "打开" };
        openItem.Click += (_, _) => LaunchItemRequested?.Invoke(item, item.Kind == EntryKind.Folder, false, false, 0);
        menu.Items.Add(openItem);

        if (item.Kind is EntryKind.App or EntryKind.UwpApp)
        {
            var newInstance = new MenuItem { Header = "新开实例" };
            newInstance.Click += (_, _) => LaunchItemRequested?.Invoke(item, true, false, false, 0);
            menu.Items.Add(newInstance);
        }

        if (item.Kind == EntryKind.App)
        {
            var adminItem = new MenuItem { Header = "以管理员身份运行" };
            adminItem.Click += (_, _) => LaunchItemRequested?.Invoke(item, true, true, false, 0);
            menu.Items.Add(adminItem);

            var locateItem = new MenuItem { Header = "打开所在位置" };
            locateItem.Click += (_, _) => AppLauncherService.OpenContainingFolder(item);
            menu.Items.Add(locateItem);
        }

        menu.Items.Add(new Separator());

        var editItem = new MenuItem { Header = "编辑入口…" };
        editItem.Click += (_, _) => EditItemRequested?.Invoke(item);
        menu.Items.Add(editItem);

        var unpinItem = new MenuItem { Header = "从 Dock 取消固定" };
        unpinItem.Click += (_, _) => UnpinRequested?.Invoke(item);
        menu.Items.Add(unpinItem);

        menu.Items.Add(new Separator());

        var settingsItem = new MenuItem { Header = "Dock 设置" };
        settingsItem.Click += (_, _) => SettingsRequested?.Invoke();
        menu.Items.Add(settingsItem);

        menu.Opened += (_, _) =>
        {
            _isContextMenuOpen = true;
            NotifyBusyState();
        };
        menu.Closed += (_, _) =>
        {
            _isContextMenuOpen = false;
            NotifyBusyState();
        };
        menu.IsOpen = true;
    }
}
