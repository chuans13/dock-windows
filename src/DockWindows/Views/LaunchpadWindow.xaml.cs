using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DockWindows.Models;
using DockWindows.Native;
using DockWindows.Services;
using Microsoft.Win32;

namespace DockWindows.Views;

public partial class LaunchpadWindow : Window, INotifyPropertyChanged
{
    public const string CategoryAllId = "__ALL__";
    public const string CategoryUngroupedId = "__UNGROUPED__";

    private static readonly Brush ActiveTabBg = CreateFrozenBrush(Color.FromArgb(115, 59, 130, 246));
    private static readonly Brush InactiveTabBg = CreateFrozenBrush(Color.FromArgb(34, 255, 255, 255));
    private static readonly Brush ActiveTabBorder = CreateFrozenBrush(Color.FromArgb(165, 147, 197, 253));
    private static readonly Brush InactiveTabBorder = CreateFrozenBrush(Color.FromArgb(58, 255, 255, 255));

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public sealed class CategoryTabVm
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required int Count { get; init; }
        public required string IconGlyph { get; init; }
        public required bool IsActive { get; init; }
        public required bool IsEditable { get; init; }
        public Brush Background => IsActive ? ActiveTabBg : InactiveTabBg;
        public Brush BorderBrush => IsActive ? ActiveTabBorder : InactiveTabBorder;
    }

    private CatalogData _catalog;
    private AppSettings _settings;
    private readonly UndoService _undoService;
    private readonly DispatcherTimer _searchDebounceTimer;
    private string _activeCategoryId = CategoryAllId;
    private bool _isMultiSelectMode;
    private bool _suppressSliderEvents;
    private bool _pendingSettingsRefresh;
    private int _lastColumnCount = -1;

    public List<DockItem> FilteredItems { get; } = [];
    public ObservableCollection<DockItem[]> TileRows { get; } = [];
    public double IconSize => _settings.LaunchpadIconSize;
    public double TileWidth => Math.Max(84, _settings.LaunchpadIconSize + 44);
    public double LabelMaxWidth => Math.Max(70, _settings.LaunchpadIconSize + 32);

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<DockItem, bool, bool>? LaunchItemRequested;
    public event Action? CatalogMutated;
    public event Action<AppSettings>? SettingsMutated;
    public event Action? BatchScanRequested;
    public event Action? SettingsRequested;
    public event Action<string[]>? ExternalFilesDropped;
    public event Action<DockItem>? EditItemRequested;
    public event Action? AddCustomItemRequested;
    public event Action<bool>? VisibilityStateChanged;

    public LaunchpadWindow(CatalogData catalog, AppSettings settings, UndoService undoService)
    {
        _catalog = catalog;
        _settings = settings;
        _undoService = undoService;

        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            RefreshFilteredItems();
        };

        _suppressSliderEvents = true;
        try
        {
            InitializeComponent();
        }
        finally
        {
            _suppressSliderEvents = false;
        }
        DataContext = this;
        AppsGridControl.ItemsSource = TileRows;

        DwmGlassHelper.ApplyWin11Glass(
            this,
            settings.BackdropStyle,
            settings.LaunchpadOpacity,
            isToolWindow: true,
            noActivate: false);

        ApplySettings(settings);
    }

    public nint Handle => new WindowInteropHelper(this).Handle;

    public void OpenPanel()
    {
        PositionOnTargetMonitor();
        if (_pendingSettingsRefresh)
        {
            ApplySettingsImmediate(_settings);
            _pendingSettingsRefresh = false;
        }
        RefreshView();
        Show();
        UpdateGlassOpacity(_settings.LaunchpadOpacity);
        Activate();
        SearchBox.Focus();
        VisibilityStateChanged?.Invoke(true);
    }

    public void ClosePanel()
    {
        _searchDebounceTimer.Stop();
        ClearSelection();
        FilteredItems.Clear();
        TileRows.Clear();
        _lastColumnCount = -1;
        if (IsVisible)
        {
            Hide();
            VisibilityStateChanged?.Invoke(false);
        }
    }

    public void TogglePanel()
    {
        if (IsVisible)
        {
            ClosePanel();
        }
        else
        {
            OpenPanel();
        }
    }

    public void SetCatalog(CatalogData catalog)
    {
        _catalog = catalog;
        if (_activeCategoryId != CategoryAllId
            && _activeCategoryId != CategoryUngroupedId
            && _catalog.Categories.All(c => c.Id != _activeCategoryId))
        {
            _activeCategoryId = CategoryAllId;
        }
        if (!IsVisible)
        {
            return;
        }
        RefreshView();
    }

    public void ApplySettings(AppSettings settings)
    {
        _settings = settings;
        if (!IsVisible)
        {
            _pendingSettingsRefresh = true;
            return;
        }
        ApplySettingsImmediate(settings);
    }

    private void ApplySettingsImmediate(AppSettings settings)
    {
        _suppressSliderEvents = true;
        try
        {
            IconSizeSlider.Value = settings.LaunchpadIconSize;
            IconSizeLabel.Text = $"图标 {Math.Round(settings.LaunchpadIconSize)} px";
            int opacityPct = (int)Math.Round(settings.LaunchpadOpacity * 100);
            OpacitySlider.Value = opacityPct;
            OpacityLabel.Text = $"底色浓度 {opacityPct}%";
            BackdropCycleButton.Content = GetBackdropDisplayName(settings.BackdropStyle);
            UpdateGlassOpacity(settings.LaunchpadOpacity);
        }
        finally
        {
            _suppressSliderEvents = false;
        }

        NotifySizeProperties();
        if (IsVisible)
        {
            PositionOnTargetMonitor();
            RebuildTileRows(force: true);
        }
    }

    private void NotifySizeProperties()
    {
        OnPropertyChanged(nameof(IconSize));
        OnPropertyChanged(nameof(TileWidth));
        OnPropertyChanged(nameof(LabelMaxWidth));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public void ShowStatus(string message, bool showUndo = false)
    {
        StatusText.Text = message;
        InlineUndoButton.Visibility = showUndo && _undoService.CanUndo ? Visibility.Visible : Visibility.Collapsed;
        UndoButton.IsEnabled = _undoService.CanUndo;
    }

    public void RefreshView()
    {
        RefreshCategoryTabs();
        RefreshFilteredItems();
    }

    private void RefreshCategoryTabs()
    {
        var categoryIds = _catalog.Categories.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        int allCount = _catalog.Items.Count;
        int ungroupedCount = _catalog.Items.Count(i => string.IsNullOrWhiteSpace(i.CategoryId) || !categoryIds.Contains(i.CategoryId));

        var tabs = new List<CategoryTabVm>
        {
            new()
            {
                Id = CategoryAllId,
                Name = "全部",
                Count = allCount,
                IconGlyph = "⊞",
                IsActive = _activeCategoryId == CategoryAllId,
                IsEditable = false
            },
            new()
            {
                Id = CategoryUngroupedId,
                Name = "未分组",
                Count = ungroupedCount,
                IconGlyph = "📁",
                IsActive = _activeCategoryId == CategoryUngroupedId,
                IsEditable = false
            }
        };

        foreach (var cat in _catalog.Categories.OrderBy(c => c.Order))
        {
            tabs.Add(new CategoryTabVm
            {
                Id = cat.Id,
                Name = cat.Name,
                Count = _catalog.Items.Count(i => i.CategoryId == cat.Id),
                IconGlyph = "📁",
                IsActive = _activeCategoryId == cat.Id,
                IsEditable = true
            });
        }

        CategoriesControl.ItemsSource = tabs;
    }

    private void RefreshFilteredItems()
    {
        var categoryIds = _catalog.Categories.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);

        string query = SearchBox.Text.Trim();
        bool hasText = !string.IsNullOrEmpty(SearchBox.Text);
        SearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        SearchClearButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;

        IEnumerable<DockItem> scoped = _catalog.Items;
        if (_activeCategoryId == CategoryUngroupedId)
        {
            scoped = scoped.Where(i => string.IsNullOrWhiteSpace(i.CategoryId) || !categoryIds.Contains(i.CategoryId));
        }
        else if (_activeCategoryId != CategoryAllId)
        {
            scoped = scoped.Where(i => i.CategoryId == _activeCategoryId);
        }

        FilteredItems.Clear();
        if (string.IsNullOrEmpty(query))
        {
            FilteredItems.AddRange(scoped.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase));
        }
        else
        {
            var nameMatches = new List<DockItem>();
            var secondaryMatches = new List<DockItem>();
            bool allowSecondary = query.Length >= 3;

            foreach (var item in scoped)
            {
                if (PinyinSearchService.MatchesQuery(item.Name, query))
                {
                    nameMatches.Add(item);
                }
                else if (allowSecondary && PinyinSearchService.MatchesAnyField(query, item.TargetPath, item.Aumid))
                {
                    secondaryMatches.Add(item);
                }
            }

            FilteredItems.AddRange(nameMatches.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase));
            FilteredItems.AddRange(secondaryMatches.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase));
        }

        RebuildTileRows(force: true);
        EmptyStateText.Visibility = FilteredItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UndoButton.IsEnabled = _undoService.CanUndo;
        UpdateBatchBar();
    }

    private int ComputeColumnCount()
    {
        double availWidth = AppsGridControl.ActualWidth > 0
            ? AppsGridControl.ActualWidth - 18
            : Math.Max(400, (Width > 0 ? Width : 960) - 66);
        double slotWidth = Math.Max(96, TileWidth + 12.0);
        return Math.Max(1, (int)Math.Floor(availWidth / slotWidth));
    }

    private void RebuildTileRows(bool force = false)
    {
        int cols = ComputeColumnCount();
        if (!force && cols == _lastColumnCount)
        {
            return;
        }
        _lastColumnCount = cols;
        TileRows.Clear();
        for (int i = 0; i < FilteredItems.Count; i += cols)
        {
            int count = Math.Min(cols, FilteredItems.Count - i);
            var row = new DockItem[count];
            FilteredItems.CopyTo(i, row, 0, count);
            TileRows.Add(row);
        }
    }

    private void OnGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsVisible && FilteredItems.Count > 0)
        {
            RebuildTileRows(force: false);
        }
    }

    private void PositionOnTargetMonitor()
    {
        var monitor = MonitorHelper.GetTargetMonitor(_settings.MonitorDeviceName);
        var (scaleX, scaleY) = MonitorHelper.GetDpiScale(this);
        var workDip = MonitorHelper.ToDipRect(monitor.WorkingAreaPx, scaleX, scaleY);

        double desiredW = Math.Clamp(workDip.Width * 0.78, 860, 1280);
        double desiredH = Math.Clamp(workDip.Height * 0.78, 560, 780);
        var rect = MonitorHelper.ComputeCenteredRect(workDip, new Size(desiredW, desiredH));

        Left = rect.Left;
        Top = rect.Top;
        Width = rect.Width;
        Height = rect.Height;
    }

    private void UpdateGlassOpacity(double opacity)
    {
        RootBorder.Background = DwmGlassHelper.CreateOverlayBrush(_settings.BackdropStyle, opacity);
        DwmGlassHelper.UpdateGlassBackdrop(this, _settings.BackdropStyle, opacity);
    }

    private static string GetBackdropDisplayName(GlassBackdropStyle style) => style switch
    {
        GlassBackdropStyle.Clear => "通透玻璃",
        GlassBackdropStyle.Blur => "轻度毛玻璃",
        GlassBackdropStyle.Acrylic => "重度亚克力",
        _ => "通透玻璃"
    };

    private void OnBackdropCycleClick(object sender, RoutedEventArgs e)
    {
        _settings.BackdropStyle = _settings.BackdropStyle switch
        {
            GlassBackdropStyle.Clear => GlassBackdropStyle.Blur,
            GlassBackdropStyle.Blur => GlassBackdropStyle.Acrylic,
            _ => GlassBackdropStyle.Clear
        };
        BackdropCycleButton.Content = GetBackdropDisplayName(_settings.BackdropStyle);
        UpdateGlassOpacity(_settings.LaunchpadOpacity);
        SettingsMutated?.Invoke(_settings);
    }

    private void UpdateBatchBar()
    {
        int selectedCount = _catalog.Items.Count(i => i.IsSelected);
        BatchBar.Visibility = _isMultiSelectMode ? Visibility.Visible : Visibility.Collapsed;
        SelectedCountText.Text = $"已选择 {selectedCount} 项";
    }

    private void ClearSelection()
    {
        foreach (var item in _catalog.Items)
        {
            item.IsSelected = false;
        }
        _isMultiSelectMode = false;
        MultiSelectToggle.IsChecked = false;
        UpdateBatchBar();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        bool hasText = !string.IsNullOrEmpty(SearchBox.Text);
        SearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        SearchClearButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;

        _searchDebounceTimer.Stop();
        if (!hasText)
        {
            RefreshFilteredItems();
        }
        else
        {
            _searchDebounceTimer.Start();
        }
    }

    private void OnSearchClearClick(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void OnIconSizeSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSliderEvents)
        {
            return;
        }
        _settings.LaunchpadIconSize = Math.Round(e.NewValue);
        IconSizeLabel.Text = $"图标 {_settings.LaunchpadIconSize} px";
        NotifySizeProperties();
        if (IsVisible)
        {
            RebuildTileRows(force: false);
        }
        SettingsMutated?.Invoke(_settings);
    }

    private void OnOpacitySliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSliderEvents)
        {
            return;
        }
        int pct = (int)Math.Round(e.NewValue);
        _settings.LaunchpadOpacity = pct / 100.0;
        OpacityLabel.Text = $"底色浓度 {pct}%";
        UpdateGlassOpacity(_settings.LaunchpadOpacity);
        SettingsMutated?.Invoke(_settings);
    }

    private void OnCategoryTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: CategoryTabVm tab })
        {
            _activeCategoryId = tab.Id;
            RefreshView();
        }
    }

    private void OnCategoryTabRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: CategoryTabVm { IsEditable: true } tab })
        {
            return;
        }
        e.Handled = true;
        var category = _catalog.Categories.FirstOrDefault(c => c.Id == tab.Id);
        if (category is null)
        {
            return;
        }

        var menu = new ContextMenu();
        var renameItem = new MenuItem { Header = "重命名分类…" };
        renameItem.Click += (_, _) =>
        {
            var dlg = new TextPromptDialog("重命名分类", "请输入新的分类名称：", category.Name) { Owner = this };
            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.ResultText))
            {
                string newName = dlg.ResultText.Trim();
                if (_catalog.Categories.Any(c => c.Id != category.Id && string.Equals(c.Name, newName, StringComparison.OrdinalIgnoreCase)))
                {
                    ShowStatus($"分类「{newName}」已存在");
                    return;
                }
                if (string.Equals(category.Name, newName, StringComparison.Ordinal))
                {
                    return;
                }
                _undoService.PushSnapshot($"重命名分类「{category.Name}」", _catalog);
                category.Name = newName;
                CatalogMutated?.Invoke();
                RefreshView();
                ShowStatus($"已重命名为「{newName}」，可撤销", showUndo: true);
            }
        };
        menu.Items.Add(renameItem);

        var deleteItem = new MenuItem { Header = "删除分类（入口移至未分组）" };
        deleteItem.Click += (_, _) =>
        {
            _undoService.PushSnapshot($"删除分类「{category.Name}」", _catalog);
            foreach (var item in _catalog.Items.Where(i => i.CategoryId == category.Id))
            {
                item.CategoryId = string.Empty;
            }
            _catalog.Categories.Remove(category);
            if (_activeCategoryId == category.Id)
            {
                _activeCategoryId = CategoryAllId;
            }
            CatalogMutated?.Invoke();
            RefreshView();
            ShowStatus($"已删除分类「{category.Name}」，可撤销", showUndo: true);
        };
        menu.Items.Add(deleteItem);
        menu.IsOpen = true;
    }

    private void OnTileClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: DockItem item })
        {
            return;
        }

        if (_isMultiSelectMode)
        {
            item.IsSelected = !item.IsSelected;
            UpdateBatchBar();
            return;
        }

        bool forceNew = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        LaunchItemRequested?.Invoke(item, forceNew, false);
        ClosePanel();
    }

    private void OnTileRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: DockItem item })
        {
            return;
        }
        e.Handled = true;

        var menu = new ContextMenu();
        var openItem = new MenuItem { Header = "打开" };
        openItem.Click += (_, _) =>
        {
            LaunchItemRequested?.Invoke(item, false, false);
            ClosePanel();
        };
        menu.Items.Add(openItem);

        var pinItem = new MenuItem { Header = item.IsPinnedToDock ? "从 Dock 取消固定" : "固定到 Dock" };
        pinItem.Click += (_, _) =>
        {
            _undoService.PushSnapshot(item.IsPinnedToDock ? $"取消固定「{item.Name}」" : $"固定「{item.Name}」", _catalog);
            item.IsPinnedToDock = !item.IsPinnedToDock;
            if (item.IsPinnedToDock)
            {
                item.DockOrder = _catalog.Items.Where(i => i.IsPinnedToDock && i.Id != item.Id).Select(i => i.DockOrder).DefaultIfEmpty(-1).Max() + 1;
            }
            CatalogMutated?.Invoke();
            RefreshView();
            ShowStatus(item.IsPinnedToDock ? $"已将「{item.Name}」固定到 Dock" : $"已将「{item.Name}」从 Dock 取消固定");
        };
        menu.Items.Add(pinItem);

        // Move to category submenu
        var moveMenu = new MenuItem { Header = "移动到分类" };
        var ungroupedMi = new MenuItem { Header = "未分组" };
        ungroupedMi.Click += (_, _) =>
        {
            if (string.IsNullOrEmpty(item.CategoryId))
            {
                return;
            }
            _undoService.PushSnapshot($"移动「{item.Name}」到「未分组」", _catalog);
            item.CategoryId = string.Empty;
            CatalogMutated?.Invoke();
            RefreshView();
            ShowStatus($"已将「{item.Name}」移动到「未分组」", showUndo: true);
        };
        moveMenu.Items.Add(ungroupedMi);
        foreach (var cat in _catalog.Categories.OrderBy(c => c.Order))
        {
            var mi = new MenuItem { Header = cat.Name };
            mi.Click += (_, _) =>
            {
                if (string.Equals(item.CategoryId, cat.Id, StringComparison.Ordinal))
                {
                    return;
                }
                _undoService.PushSnapshot($"移动「{item.Name}」到「{cat.Name}」", _catalog);
                item.CategoryId = cat.Id;
                CatalogMutated?.Invoke();
                RefreshView();
                ShowStatus($"已将「{item.Name}」移动到「{cat.Name}」", showUndo: true);
            };
            moveMenu.Items.Add(mi);
        }
        menu.Items.Add(moveMenu);

        if (item.Kind is EntryKind.App or EntryKind.Folder)
        {
            var locateItem = new MenuItem { Header = "打开所在位置" };
            locateItem.Click += (_, _) => AppLauncherService.OpenContainingFolder(item);
            menu.Items.Add(locateItem);
        }

        menu.Items.Add(new Separator());

        var editItem = new MenuItem { Header = "编辑入口…" };
        editItem.Click += (_, _) => EditItemRequested?.Invoke(item);
        menu.Items.Add(editItem);

        var deleteItem = new MenuItem { Header = "从应用库移除" };
        deleteItem.Click += (_, _) =>
        {
            _undoService.PushSnapshot($"移除「{item.Name}」", _catalog);
            _catalog.Items.Remove(item);
            CatalogMutated?.Invoke();
            RefreshView();
            ShowStatus($"已移除 1 个入口，可撤销本次移除", showUndo: true);
        };
        menu.Items.Add(deleteItem);

        menu.IsOpen = true;
    }

    private void OnBatchScanClick(object sender, RoutedEventArgs e) => BatchScanRequested?.Invoke();

    private void OnSettingsClick(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    private void OnCloseClick(object sender, RoutedEventArgs e) => ClosePanel();

    private void OnMultiSelectToggle(object sender, RoutedEventArgs e)
    {
        _isMultiSelectMode = MultiSelectToggle.IsChecked == true;
        if (!_isMultiSelectMode)
        {
            foreach (var item in _catalog.Items)
            {
                item.IsSelected = false;
            }
        }
        UpdateBatchBar();
    }

    private void OnBatchSelectAllClick(object sender, RoutedEventArgs e)
    {
        bool allSelected = FilteredItems.Count > 0 && FilteredItems.All(i => i.IsSelected);
        foreach (var item in FilteredItems)
        {
            item.IsSelected = !allSelected;
        }
        UpdateBatchBar();
    }

    private void OnBatchPinClick(object sender, RoutedEventArgs e)
    {
        var selected = _catalog.Items.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0)
        {
            return;
        }
        _undoService.PushSnapshot($"批量固定 {selected.Count} 项", _catalog);
        int nextOrder = _catalog.Items.Where(i => i.IsPinnedToDock).Select(i => i.DockOrder).DefaultIfEmpty(-1).Max() + 1;
        foreach (var item in selected)
        {
            if (!item.IsPinnedToDock)
            {
                item.IsPinnedToDock = true;
                item.DockOrder = nextOrder++;
            }
        }
        ClearSelection();
        CatalogMutated?.Invoke();
        RefreshView();
        ShowStatus($"已将 {selected.Count} 项固定到 Dock");
    }

    private void OnBatchMoveCategoryClick(object sender, RoutedEventArgs e)
    {
        var selected = _catalog.Items.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var menu = new ContextMenu();
        var ungroupedMi = new MenuItem { Header = "未分组" };
        ungroupedMi.Click += (_, _) => ApplyBatchCategory(selected, string.Empty, "未分组");
        menu.Items.Add(ungroupedMi);
        foreach (var cat in _catalog.Categories.OrderBy(c => c.Order))
        {
            var mi = new MenuItem { Header = cat.Name };
            mi.Click += (_, _) => ApplyBatchCategory(selected, cat.Id, cat.Name);
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }

    private void ApplyBatchCategory(List<DockItem> selected, string catId, string catName)
    {
        _undoService.PushSnapshot($"批量移动到「{catName}」", _catalog);
        foreach (var item in selected)
        {
            item.CategoryId = catId;
        }
        ClearSelection();
        CatalogMutated?.Invoke();
        RefreshView();
        ShowStatus($"已将 {selected.Count} 项移动到「{catName}」");
    }

    private void OnBatchDeleteClick(object sender, RoutedEventArgs e)
    {
        var selected = _catalog.Items.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0)
        {
            return;
        }
        _undoService.PushSnapshot($"移除 {selected.Count} 个入口", _catalog);
        foreach (var item in selected)
        {
            _catalog.Items.Remove(item);
        }
        ClearSelection();
        CatalogMutated?.Invoke();
        RefreshView();
        ShowStatus($"已移除 {selected.Count} 个入口，可撤销本次移除", showUndo: true);
    }

    private void OnAddFileClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择应用或文件",
            Filter = "应用与快捷方式 (*.exe;*.lnk;*.bat;*.cmd)|*.exe;*.lnk;*.bat;*.cmd|所有文件 (*.*)|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
        {
            ExternalFilesDropped?.Invoke(dlg.FileNames);
        }
    }

    private void OnAddFolderClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择要添加到应用库的文件夹"
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            ExternalFilesDropped?.Invoke([dlg.FolderName]);
        }
    }

    private void OnAddCustomClick(object sender, RoutedEventArgs e) => AddCustomItemRequested?.Invoke();

    private void OnNewCategoryClick(object sender, RoutedEventArgs e)
    {
        var dlg = new TextPromptDialog("新建分类", "请输入分类名称：", string.Empty) { Owner = this };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.ResultText))
        {
            string name = dlg.ResultText.Trim();
            if (_catalog.Categories.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                ShowStatus($"分类「{name}」已存在");
                return;
            }
            _undoService.PushSnapshot($"新建分类「{name}」", _catalog);
            var cat = new Category
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = name,
                Order = _catalog.Categories.Select(c => c.Order).DefaultIfEmpty(-1).Max() + 1
            };
            _catalog.Categories.Add(cat);
            _activeCategoryId = cat.Id;
            CatalogMutated?.Invoke();
            RefreshView();
            ShowStatus($"已创建分类「{name}」");
        }
    }

    private void OnUndoClick(object sender, RoutedEventArgs e)
    {
        var entry = _undoService.Pop();
        if (entry is null)
        {
            return;
        }
        _catalog.Categories = entry.Snapshot.Categories;
        _catalog.Items = entry.Snapshot.Items;
        CatalogMutated?.Invoke();
        RefreshView();
        ShowStatus($"已撤销：{entry.Description}", showUndo: _undoService.CanUndo);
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

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_isMultiSelectMode)
            {
                ClearSelection();
            }
            else
            {
                ClosePanel();
            }
            e.Handled = true;
        }
    }
}
