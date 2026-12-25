using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DockWindows.Models;
using DockWindows.Native;
using DockWindows.Services;

namespace DockWindows.Views;

public partial class BatchScanDialog : Window
{
    public sealed class CandidateVm : INotifyPropertyChanged
    {
        public required ScannedAppCandidate Candidate { get; init; }
        public string Name => Candidate.Name;
        public string SourceLabel => Candidate.SourceLabel;
        public ScanSourceKind SourceKind => Candidate.SourceKind;
        public string Aumid => Candidate.Aumid;
        public string TargetPath => Candidate.TargetPath;
        public required string CategoryLabel { get; init; }

        public bool IsSelected
        {
            get => Candidate.IsSelected;
            set
            {
                if (Candidate.IsSelected != value)
                {
                    Candidate.IsSelected = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private static readonly Brush ActiveSourceBg = CreateFrozenBrush(Color.FromArgb(115, 59, 130, 246));
    private static readonly Brush InactiveSourceBg = CreateFrozenBrush(Color.FromArgb(30, 255, 255, 255));
    private static readonly Brush ActiveSourceBorder = CreateFrozenBrush(Color.FromArgb(170, 147, 197, 253));
    private static readonly Brush InactiveSourceBorder = CreateFrozenBrush(Color.FromArgb(52, 255, 255, 255));

    private static Brush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    public sealed class SourceTabVm
    {
        public required ScanSourceKind? SourceFilter { get; init; }
        public required string Label { get; init; }
        public required int Count { get; init; }
        public required bool IsActive { get; init; }

        public Brush Background => IsActive ? ActiveSourceBg : InactiveSourceBg;

        public Brush BorderBrush => IsActive ? ActiveSourceBorder : InactiveSourceBorder;
    }

    private readonly Dictionary<string, string> _catMap;
    private List<CandidateVm> _allVms = [];
    private List<CandidateVm> _currentFiltered = [];
    private ScanSourceKind? _activeSource; // null = All
    private CancellationTokenSource? _scanCts;
    private bool _isScanning;

    public List<ScannedAppCandidate> SelectedCandidates { get; private set; } = [];

    public BatchScanDialog(List<ScannedAppCandidate> candidates, IEnumerable<Category> categories)
    {
        InitializeComponent();
        DwmGlassHelper.ApplyWin11Glass(this, GlassBackdropStyle.Blur, 0.52, isToolWindow: true);

        _catMap = categories.ToDictionary(c => c.Id, c => c.Name, StringComparer.Ordinal);
        PopulateCandidates(candidates);
    }

    public BatchScanDialog(Func<CancellationToken, List<ScannedAppCandidate>> scanFunc, IEnumerable<Category> categories)
    {
        InitializeComponent();
        DwmGlassHelper.ApplyWin11Glass(this, GlassBackdropStyle.Blur, 0.52, isToolWindow: true);

        _catMap = categories.ToDictionary(c => c.Id, c => c.Name, StringComparer.Ordinal);
        _isScanning = true;
        SummaryText.Text = "正在后台扫描桌面、游戏链接、开始菜单、微软商店与已安装程序…";
        ScanningOverlay.Visibility = Visibility.Visible;
        EmptyViewText.Visibility = Visibility.Collapsed;
        ImportButton.IsEnabled = false;
        SelectedLabel.Text = "扫描中…";
        BuildSourceTabs();

        _scanCts = new CancellationTokenSource();
        Loaded += async (_, _) => await RunAsyncScanAsync(scanFunc, _scanCts.Token);
    }

    private async Task RunAsyncScanAsync(Func<CancellationToken, List<ScannedAppCandidate>> scanFunc, CancellationToken ct)
    {
        try
        {
            var candidates = await StaThreadRunner.RunAsync(scanFunc, ct);
            if (ct.IsCancellationRequested)
            {
                return;
            }
            _isScanning = false;
            ScanningOverlay.Visibility = Visibility.Collapsed;
            PopulateCandidates(candidates);
        }
        catch (OperationCanceledException)
        {
            // Expected when user cancels/closes dialog mid-scan.
        }
        catch (Exception ex)
        {
            _isScanning = false;
            ScanningOverlay.Visibility = Visibility.Collapsed;
            SummaryText.Text = $"扫描失败：{ex.Message}";
            SelectedLabel.Text = "已勾选 0 项";
        }
    }

    private void PopulateCandidates(List<ScannedAppCandidate> candidates)
    {
        _allVms = candidates.Select(c => new CandidateVm
        {
            Candidate = c,
            CategoryLabel = _catMap.TryGetValue(c.SuggestedCategoryId, out string? name) ? name : "未分组"
        }).ToList();

        SummaryText.Text = candidates.Count == 0
            ? "未发现新的未导入应用（已自动去重并过滤卸载/运行库项）。"
            : $"共发现 {candidates.Count} 个可导入入口 · 默认仅勾选桌面快捷方式与桌面游戏，其余来源请按标签按需选择。";

        BuildSourceTabs();
        ApplyFilter();
        UpdateSelectedCount();
    }

    private void BuildSourceTabs()
    {
        var order = new ScanSourceKind[]
        {
            ScanSourceKind.Desktop,
            ScanSourceKind.StartMenu,
            ScanSourceKind.MicrosoftStore,
            ScanSourceKind.InstalledRegistry,
            ScanSourceKind.ShortcutsUrl
        };

        var tabs = new List<SourceTabVm>
        {
            new()
            {
                SourceFilter = null,
                Label = "全部",
                Count = _allVms.Count,
                IsActive = _activeSource is null
            }
        };

        foreach (var src in order)
        {
            int count = _allVms.Count(v => v.SourceKind == src);
            tabs.Add(new SourceTabVm
            {
                SourceFilter = src,
                Label = AppScannerService.GetSourceDisplayName(src),
                Count = count,
                IsActive = _activeSource == src
            });
        }

        SourceTabsControl.ItemsSource = tabs;
    }

    private void ApplyFilter()
    {
        string q = FilterBox.Text.Trim();
        bool hasText = !string.IsNullOrEmpty(FilterBox.Text);
        FilterPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        FilterClearButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;

        IEnumerable<CandidateVm> query = _allVms;
        if (_activeSource is { } src)
        {
            query = query.Where(v => v.SourceKind == src);
        }

        if (!string.IsNullOrEmpty(q))
        {
            query = query.Where(v =>
                PinyinSearchService.MatchesAnyField(q, v.Name, v.SourceLabel, v.CategoryLabel, v.Aumid, v.TargetPath));
        }

        _currentFiltered = query.ToList();
        CandidatesList.ItemsSource = _currentFiltered;
        EmptyViewText.Visibility = !_isScanning && _currentFiltered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSelectedCount();
    }

    private void UpdateSelectedCount()
    {
        if (_isScanning)
        {
            return;
        }
        int totalSelected = _allVms.Count(v => v.IsSelected);
        SelectedLabel.Text = $"已勾选 {totalSelected} 项（当前视图 {_currentFiltered.Count} 项）";
        ImportButton.IsEnabled = totalSelected > 0;
    }

    private void OnSourceTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SourceTabVm tab })
        {
            _activeSource = tab.SourceFilter;
            BuildSourceTabs();
            ApplyFilter();
        }
    }

    private void OnFilterTextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void OnFilterClearClick(object sender, RoutedEventArgs e)
    {
        FilterBox.Clear();
        FilterBox.Focus();
    }

    private void OnSelectionChanged(object sender, RoutedEventArgs e) => UpdateSelectedCount();

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var vm in _currentFiltered)
        {
            vm.IsSelected = true;
        }
        UpdateSelectedCount();
    }

    private void OnInvertSelectionClick(object sender, RoutedEventArgs e)
    {
        foreach (var vm in _currentFiltered)
        {
            vm.IsSelected = !vm.IsSelected;
        }
        UpdateSelectedCount();
    }

    private void OnClearAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var vm in _currentFiltered)
        {
            vm.IsSelected = false;
        }
        UpdateSelectedCount();
    }

    private void OnImportClick(object sender, RoutedEventArgs e)
    {
        SelectedCandidates = _allVms.Where(v => v.IsSelected).Select(v => v.Candidate).ToList();
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        _scanCts?.Cancel();
        DialogResult = false;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = null;
        base.OnClosed(e);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _scanCts?.Cancel();
            DialogResult = false;
            Close();
        }
    }
}
