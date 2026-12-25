using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DockWindows.Models;
using DockWindows.Native;
using DockWindows.Services;
using Microsoft.Win32;

namespace DockWindows.Views;

public partial class ItemEditDialog : Window
{
    private sealed record OptionItem<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly IconExtractorService _iconService;
    private readonly DockItem _editingItem;
    private readonly bool _isNew;
    private string _selectedCustomIconSource = string.Empty;

    public DockItem ResultItem => _editingItem;

    public ItemEditDialog(
        DockItem item,
        IEnumerable<Category> categories,
        IconExtractorService iconService,
        bool isNew)
    {
        _editingItem = item;
        _iconService = iconService;
        _isNew = isNew;

        InitializeComponent();
        DwmGlassHelper.ApplyWin11Glass(this, GlassBackdropStyle.Blur, 0.52, isToolWindow: true);

        TitleText.Text = isNew ? "添加新入口" : "编辑入口";

        KindCombo.ItemsSource = new[]
        {
            new OptionItem<EntryKind>(EntryKind.App, "应用程序 / 文件"),
            new OptionItem<EntryKind>(EntryKind.UwpApp, "微软商店 / UWP 应用"),
            new OptionItem<EntryKind>(EntryKind.Folder, "文件夹"),
            new OptionItem<EntryKind>(EntryKind.Url, "网址 URL"),
            new OptionItem<EntryKind>(EntryKind.SystemEntry, "系统入口")
        };

        SystemKindCombo.ItemsSource = new[]
        {
            new OptionItem<SystemEntryKind>(SystemEntryKind.ThisPC, "此电脑"),
            new OptionItem<SystemEntryKind>(SystemEntryKind.RecycleBin, "回收站"),
            new OptionItem<SystemEntryKind>(SystemEntryKind.ControlPanel, "控制面板"),
            new OptionItem<SystemEntryKind>(SystemEntryKind.Settings, "Windows 设置")
        };

        var catOptions = new List<OptionItem<string>> { new(string.Empty, "未分组") };
        catOptions.AddRange(categories.OrderBy(c => c.Order).Select(c => new OptionItem<string>(c.Id, c.Name)));
        CategoryCombo.ItemsSource = catOptions;

        // Populate current values
        NameBox.Text = item.Name;
        SelectOption(KindCombo, item.Kind);
        SelectOption(SystemKindCombo, item.SystemKind == SystemEntryKind.None ? SystemEntryKind.ThisPC : item.SystemKind);
        SelectOption(CategoryCombo, item.CategoryId);

        TargetBox.Text = item.Kind == EntryKind.UwpApp ? item.Aumid : item.TargetPath;
        ArgsBox.Text = item.Arguments;
        CustomIconBox.Text = item.CustomIconPath;
        PinCheckBox.IsChecked = item.IsPinnedToDock;

        UpdateKindVisibility();
    }

    private static void SelectOption<T>(ComboBox combo, T value)
    {
        foreach (var obj in combo.Items)
        {
            if (obj is OptionItem<T> opt && EqualityComparer<T>.Default.Equals(opt.Value, value))
            {
                combo.SelectedItem = opt;
                return;
            }
        }
        if (combo.Items.Count > 0)
        {
            combo.SelectedIndex = 0;
        }
    }

    private EntryKind SelectedKind => (KindCombo.SelectedItem as OptionItem<EntryKind>)?.Value ?? EntryKind.App;

    private void OnKindChanged(object sender, SelectionChangedEventArgs e) => UpdateKindVisibility();

    private void UpdateKindVisibility()
    {
        var kind = SelectedKind;
        SystemPanel.Visibility = kind == EntryKind.SystemEntry ? Visibility.Visible : Visibility.Collapsed;
        PathPanel.Visibility = kind == EntryKind.SystemEntry ? Visibility.Collapsed : Visibility.Visible;
        ArgsPanel.Visibility = kind == EntryKind.App ? Visibility.Visible : Visibility.Collapsed;
        BrowseTargetBtn.Visibility = kind is EntryKind.App or EntryKind.Folder ? Visibility.Visible : Visibility.Collapsed;

        TargetLabel.Text = kind switch
        {
            EntryKind.UwpApp => "UWP 应用 AUMID",
            EntryKind.Folder => "文件夹路径",
            EntryKind.Url => "网址 URL（例如 https://github.com）",
            _ => "目标程序路径"
        };
    }

    private void OnBrowseTargetClick(object sender, RoutedEventArgs e)
    {
        var kind = SelectedKind;
        if (kind == EntryKind.Folder)
        {
            var dlg = new OpenFolderDialog { Title = "选择文件夹" };
            if (dlg.ShowDialog(this) == true)
            {
                TargetBox.Text = dlg.FolderName;
                if (string.IsNullOrWhiteSpace(NameBox.Text))
                {
                    NameBox.Text = System.IO.Path.GetFileName(dlg.FolderName.TrimEnd('\\'));
                }
            }
            return;
        }

        var fileDlg = new OpenFileDialog
        {
            Title = "选择程序或文件",
            Filter = "应用与快捷方式 (*.exe;*.lnk;*.bat;*.cmd)|*.exe;*.lnk;*.bat;*.cmd|所有文件 (*.*)|*.*"
        };
        if (fileDlg.ShowDialog(this) == true)
        {
            TargetBox.Text = fileDlg.FileName;
            if (string.IsNullOrWhiteSpace(NameBox.Text))
            {
                NameBox.Text = System.IO.Path.GetFileNameWithoutExtension(fileDlg.FileName);
            }
        }
    }

    private void OnBrowseIconClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择自定义图标图片",
            Filter = "图标与图片 (*.png;*.ico;*.jpg;*.jpeg;*.webp)|*.png;*.ico;*.jpg;*.jpeg;*.webp|所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) == true)
        {
            _selectedCustomIconSource = dlg.FileName;
            CustomIconBox.Text = dlg.FileName;
        }
    }

    private void OnClearIconClick(object sender, RoutedEventArgs e)
    {
        _selectedCustomIconSource = string.Empty;
        _editingItem.CustomIconPath = string.Empty;
        CustomIconBox.Text = string.Empty;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        string name = NameBox.Text.Trim();
        var kind = SelectedKind;

        if (kind == EntryKind.SystemEntry && string.IsNullOrWhiteSpace(name))
        {
            name = (SystemKindCombo.SelectedItem as OptionItem<SystemEntryKind>)?.Label ?? "系统入口";
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show(this, "请填写显示名称。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string target = TargetBox.Text.Trim();
        if (kind != EntryKind.SystemEntry && string.IsNullOrWhiteSpace(target))
        {
            MessageBox.Show(this, "请填写目标路径或网址。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _editingItem.Name = name;
        _editingItem.Kind = kind;
        _editingItem.CategoryId = (CategoryCombo.SelectedItem as OptionItem<string>)?.Value ?? string.Empty;
        _editingItem.IsPinnedToDock = PinCheckBox.IsChecked == true;

        if (kind == EntryKind.SystemEntry)
        {
            _editingItem.SystemKind = (SystemKindCombo.SelectedItem as OptionItem<SystemEntryKind>)?.Value ?? SystemEntryKind.ThisPC;
            _editingItem.TargetPath = string.Empty;
            _editingItem.Aumid = string.Empty;
            _editingItem.Arguments = string.Empty;
        }
        else if (kind == EntryKind.UwpApp)
        {
            _editingItem.Aumid = target;
            _editingItem.TargetPath = string.Empty;
            _editingItem.SystemKind = SystemEntryKind.None;
            _editingItem.Arguments = string.Empty;
        }
        else
        {
            _editingItem.TargetPath = target;
            _editingItem.Aumid = string.Empty;
            _editingItem.SystemKind = SystemEntryKind.None;
            _editingItem.Arguments = kind == EntryKind.App ? ArgsBox.Text.Trim() : string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(_selectedCustomIconSource))
        {
            _editingItem.CustomIconPath = _iconService.ImportCustomIcon(_selectedCustomIconSource, _editingItem.Id);
        }

        _iconService.InvalidateItemCache(_editingItem.Id);
        _editingItem.Icon = _iconService.GetIcon(_editingItem);

        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
        }
    }
}
