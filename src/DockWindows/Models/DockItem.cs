using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace DockWindows.Models;

public enum EntryKind
{
    App,
    UwpApp,
    Folder,
    Url,
    SystemEntry
}

public enum SystemEntryKind
{
    None,
    ThisPC,
    RecycleBin,
    ControlPanel,
    Settings
}

public sealed class DockItem : INotifyPropertyChanged
{
    private string _id = Guid.NewGuid().ToString("N");
    private string _name = string.Empty;
    private EntryKind _kind = EntryKind.App;
    private string _targetPath = string.Empty;
    private string _arguments = string.Empty;
    private string _workingDirectory = string.Empty;
    private string _aumid = string.Empty;
    private SystemEntryKind _systemKind = SystemEntryKind.None;
    private string _categoryId = string.Empty;
    private bool _isPinnedToDock;
    private int _dockOrder;
    private string _customIconPath = string.Empty;
    private bool _isRunning;
    private bool _isForeground;
    private int _runningWindowCount;
    private bool _isTransientRunning;
    private string _runtimeGroupKey = string.Empty;
    private bool _isSelected;
    private ImageSource? _icon;

    public string Id
    {
        get => _id;
        set => SetField(ref _id, value);
    }

    public string Name
    {
        get => _name;
        set => SetField(ref _name, value);
    }

    public EntryKind Kind
    {
        get => _kind;
        set => SetField(ref _kind, value);
    }

    public string TargetPath
    {
        get => _targetPath;
        set => SetField(ref _targetPath, value);
    }

    public string Arguments
    {
        get => _arguments;
        set => SetField(ref _arguments, value);
    }

    public string WorkingDirectory
    {
        get => _workingDirectory;
        set => SetField(ref _workingDirectory, value);
    }

    public string Aumid
    {
        get => _aumid;
        set => SetField(ref _aumid, value);
    }

    public SystemEntryKind SystemKind
    {
        get => _systemKind;
        set => SetField(ref _systemKind, value);
    }

    public string CategoryId
    {
        get => _categoryId;
        set => SetField(ref _categoryId, value);
    }

    public bool IsPinnedToDock
    {
        get => _isPinnedToDock;
        set => SetField(ref _isPinnedToDock, value);
    }

    public int DockOrder
    {
        get => _dockOrder;
        set => SetField(ref _dockOrder, value);
    }

    public string CustomIconPath
    {
        get => _customIconPath;
        set => SetField(ref _customIconPath, value);
    }

    [JsonIgnore]
    public bool IsRunning
    {
        get => _isRunning;
        set => SetField(ref _isRunning, value);
    }

    [JsonIgnore]
    public bool IsForeground
    {
        get => _isForeground;
        set => SetField(ref _isForeground, value);
    }

    [JsonIgnore]
    public int RunningWindowCount
    {
        get => _runningWindowCount;
        set => SetField(ref _runningWindowCount, value);
    }

    [JsonIgnore]
    public bool IsTransientRunning
    {
        get => _isTransientRunning;
        set => SetField(ref _isTransientRunning, value);
    }

    [JsonIgnore]
    public string RuntimeGroupKey
    {
        get => _runtimeGroupKey;
        set => SetField(ref _runtimeGroupKey, value);
    }

    [JsonIgnore]
    public bool IsSelected
    {
        get => _isSelected;
        set => SetField(ref _isSelected, value);
    }

    [JsonIgnore]
    public ImageSource? Icon
    {
        get => _icon;
        set => SetField(ref _icon, value);
    }

    public DockItem Clone()
    {
        return new DockItem
        {
            Id = Id,
            Name = Name,
            Kind = Kind,
            TargetPath = TargetPath,
            Arguments = Arguments,
            WorkingDirectory = WorkingDirectory,
            Aumid = Aumid,
            SystemKind = SystemKind,
            CategoryId = CategoryId,
            IsPinnedToDock = IsPinnedToDock,
            DockOrder = DockOrder,
            CustomIconPath = CustomIconPath,
            IsRunning = IsRunning,
            IsForeground = IsForeground,
            RunningWindowCount = RunningWindowCount,
            IsTransientRunning = IsTransientRunning,
            RuntimeGroupKey = RuntimeGroupKey,
            Icon = Icon
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }
}
