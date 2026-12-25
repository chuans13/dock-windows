namespace DockWindows.Models;

public sealed class Category
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public int Order { get; set; }

    public Category Clone() => new()
    {
        Id = Id,
        Name = Name,
        Order = Order
    };

    public static List<Category> CreateDefaults() =>
    [
        new Category { Id = "cat-office", Name = "办公", Order = 0 },
        new Category { Id = "cat-dev", Name = "开发", Order = 1 },
        new Category { Id = "cat-game", Name = "游戏", Order = 2 },
        new Category { Id = "cat-browser", Name = "浏览器", Order = 3 },
        new Category { Id = "cat-social", Name = "社交", Order = 4 },
        new Category { Id = "cat-media", Name = "媒体", Order = 5 },
        new Category { Id = "cat-create", Name = "创作", Order = 6 },
        new Category { Id = "cat-tools", Name = "系统工具", Order = 7 }
    ];
}
