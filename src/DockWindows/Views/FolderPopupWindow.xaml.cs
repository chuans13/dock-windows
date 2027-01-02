using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using DockWindows.Models;
using DockWindows.Native;
using DockWindows.Services;

namespace DockWindows.Views;

public partial class FolderPopupWindow : Window
{
    public sealed class FolderEntryVm : INotifyPropertyChanged
    {
        private ImageSource? _icon;

        public required string Name { get; init; }
        public required string FullPath { get; init; }
        public required bool IsDirectory { get; init; }

        public ImageSource? Icon
        {
            get => _icon;
            set
            {
                if (!ReferenceEquals(_icon, value))
                {
                    _icon = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
                }
            }
        }

        public Visibility ArrowVisibility => IsDirectory ? Visibility.Visible : Visibility.Collapsed;
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly IconExtractorService _iconService;
    private readonly Stack<string> _history = new();
    private CancellationTokenSource? _iconLoadCts;
    private string _currentPath = string.Empty;

    public event Action<bool>? PopupOpenChanged;

    public FolderPopupWindow(IconExtractorService iconService)
    {
        _iconService = iconService;
        InitializeComponent();
        DwmGlassHelper.ApplyWin11Glass(this, GlassBackdropStyle.Blur, 0.46, isToolWindow: true, noActivate: false);
    }

    public nint Handle => new WindowInteropHelper(this).Handle;

    public void OpenFolder(string folderPath, Rect anchorRectDip, DockEdge edge, Rect monitorWorkAreaDip)
    {
        if (!Directory.Exists(folderPath))
        {
            return;
        }

        _history.Clear();
        LoadDirectory(folderPath);
        PositionNear(anchorRectDip, edge, monitorWorkAreaDip);

        Show();
        UpdateLayout();
        PositionNear(anchorRectDip, edge, monitorWorkAreaDip);
        Activate();
        PopupOpenChanged?.Invoke(true);
    }

    private void LoadDirectory(string path)
    {
        CancelPendingIconLoad();
        _currentPath = path;
        var dirInfo = new DirectoryInfo(path);
        FolderTitleText.Text = string.IsNullOrWhiteSpace(dirInfo.Name) ? path : dirInfo.Name;
        FolderPathText.Text = path;
        BackButton.Visibility = _history.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var entries = new List<FolderEntryVm>();
        try
        {
            foreach (string sub in Directory.GetDirectories(path).OrderBy(p => p, StringComparer.CurrentCultureIgnoreCase).Take(60))
            {
                var info = new DirectoryInfo(sub);
                if (info.Attributes.HasFlag(FileAttributes.Hidden))
                {
                    continue;
                }
                entries.Add(new FolderEntryVm
                {
                    Name = info.Name,
                    FullPath = sub,
                    IsDirectory = true
                });
            }

            foreach (string file in Directory.GetFiles(path).OrderBy(p => p, StringComparer.CurrentCultureIgnoreCase).Take(80))
            {
                var info = new FileInfo(file);
                if (info.Attributes.HasFlag(FileAttributes.Hidden))
                {
                    continue;
                }
                entries.Add(new FolderEntryVm
                {
                    Name = info.Name,
                    FullPath = file,
                    IsDirectory = false
                });
            }
        }
        catch
        {
            // Skip access errors gracefully.
        }

        EntriesList.ItemsSource = entries;
        EmptyText.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (entries.Count > 0)
        {
            var cts = new CancellationTokenSource();
            _iconLoadCts = cts;
            var snapshot = entries.ToList();
            _ = LoadEntryIconsAsync(snapshot, cts.Token);
        }
    }

    private async Task LoadEntryIconsAsync(List<FolderEntryVm> entries, CancellationToken ct)
    {
        try
        {
            await StaThreadRunner.RunAsync(token =>
            {
                var batch = new List<(FolderEntryVm Vm, ImageSource Icon)>(16);
                foreach (var vm in entries)
                {
                    if (token.IsCancellationRequested)
                    {
                        break;
                    }
                    var icon = _iconService.GetIconForFilePath(vm.FullPath, 48);
                    if (icon is not null)
                    {
                        batch.Add((vm, icon));
                    }
                    if (batch.Count >= 16)
                    {
                        var flush = batch.ToList();
                        batch.Clear();
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (token.IsCancellationRequested)
                            {
                                return;
                            }
                            foreach (var (target, bmp) in flush)
                            {
                                target.Icon = bmp;
                            }
                        });
                    }
                }
                if (batch.Count > 0 && !token.IsCancellationRequested)
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (token.IsCancellationRequested)
                        {
                            return;
                        }
                        foreach (var (target, bmp) in batch)
                        {
                            target.Icon = bmp;
                        }
                    });
                }
                return true;
            }, ct);
        }
        catch (OperationCanceledException)
        {
            // Expected when closing or navigating quickly.
        }
        catch
        {
            // Ignore non-fatal icon load errors.
        }
    }

    private void CancelPendingIconLoad()
    {
        var cts = _iconLoadCts;
        _iconLoadCts = null;
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    private void PositionNear(Rect anchorRectDip, DockEdge edge, Rect workArea)
    {
        UpdateLayout();
        double w = Width;
        double h = Math.Min(MaxHeight, Math.Max(140, ActualHeight > 0 ? ActualHeight : 260));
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

        Left = Math.Clamp(left, workArea.Left + 6, Math.Max(workArea.Left + 6, workArea.Right - w - 6));
        Top = Math.Clamp(top, workArea.Top + 6, Math.Max(workArea.Top + 6, workArea.Bottom - h - 6));
    }

    private void OnEntryClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FolderEntryVm vm })
        {
            return;
        }

        if (vm.IsDirectory)
        {
            _history.Push(_currentPath);
            LoadDirectory(vm.FullPath);
        }
        else
        {
            AppLauncherService.OpenFileOrFolder(vm.FullPath);
            ClosePopup();
        }
    }

    private void OnBackClick(object sender, RoutedEventArgs e)
    {
        if (_history.Count > 0)
        {
            LoadDirectory(_history.Pop());
        }
    }

    private void OnOpenInExplorerClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_currentPath))
        {
            AppLauncherService.OpenFileOrFolder(_currentPath);
        }
        ClosePopup();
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

    private void ClosePopup()
    {
        CancelPendingIconLoad();
        if (IsVisible)
        {
            Hide();
            PopupOpenChanged?.Invoke(false);
        }
    }
}
