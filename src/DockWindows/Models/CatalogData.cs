namespace DockWindows.Models;

public sealed class CatalogData
{
    public int Version { get; set; } = 2;
    public List<Category> Categories { get; set; } = [];
    public List<DockItem> Items { get; set; } = [];

    public CatalogData Clone() => new()
    {
        Version = Version,
        Categories = Categories.Select(c => c.Clone()).ToList(),
        Items = Items.Select(i => i.Clone()).ToList()
    };

    public static CatalogData CreateDefault()
    {
        var categories = Category.CreateDefaults();
        var items = new List<DockItem>
        {
            new()
            {
                Id = "sys-thispc",
                Name = "此电脑",
                Kind = EntryKind.SystemEntry,
                SystemKind = SystemEntryKind.ThisPC,
                CategoryId = "cat-tools",
                IsPinnedToDock = false,
                DockOrder = 0
            },
            new()
            {
                Id = "sys-settings",
                Name = "系统设置",
                Kind = EntryKind.SystemEntry,
                SystemKind = SystemEntryKind.Settings,
                CategoryId = "cat-tools",
                IsPinnedToDock = false,
                DockOrder = 1
            },
            new()
            {
                Id = "sys-recycle",
                Name = "回收站",
                Kind = EntryKind.SystemEntry,
                SystemKind = SystemEntryKind.RecycleBin,
                CategoryId = "cat-tools",
                IsPinnedToDock = false,
                DockOrder = 2
            },
            new()
            {
                Id = "sys-control",
                Name = "控制面板",
                Kind = EntryKind.SystemEntry,
                SystemKind = SystemEntryKind.ControlPanel,
                CategoryId = "cat-tools",
                IsPinnedToDock = false,
                DockOrder = 3
            }
        };

        return new CatalogData
        {
            Version = 2,
            Categories = categories,
            Items = items
        };
    }
}
