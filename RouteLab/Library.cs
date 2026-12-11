using System.Text.Json;

namespace RouteLab;

internal sealed record LibraryItem(Guid Id, string Kind, RouteDocument Route);

internal sealed class RouteLibrary(string directory)
{
    readonly string file = Path.Combine(directory, "library.json");
    bool writable = true;
    public IReadOnlyList<LibraryItem> Items { get; private set; } = [];

    public void Load()
    {
        if (File.Exists(file))
        {
            writable = false;
            var items = JsonSerializer.Deserialize<List<LibraryItem>>(File.ReadAllText(file), RouteFiles.Json)
                ?? throw new ArgumentException("地点与路线列表为空。");
            if (items.Any(item => item is null || item.Id == Guid.Empty) ||
                items.Select(item => item.Id).Distinct().Count() != items.Count)
                throw new ArgumentException("地点与路线列表标识无效。");
            Items = items.Select(item => item with { Route = Validate(item.Kind, item.Route) }).ToList();
            writable = true;
            return;
        }

        var legacy = Path.Combine(directory, "last-route.json");
        if (!File.Exists(legacy)) return;
        var route = RouteFiles.Read(legacy);
        if (route.Points.Count > 0) Save("route", route);
    }

    public LibraryItem Get(Guid id) => Items.FirstOrDefault(item => item.Id == id)
        ?? throw new ArgumentException("找不到这条地点或路线。");

    public LibraryItem Save(string kind, RouteDocument route, Guid? id = null)
    {
        if (id is { } existing && Get(existing).Kind != kind)
            throw new ArgumentException("无法更改项目的类型。");
        var item = new LibraryItem(id ?? Guid.NewGuid(), kind, Validate(kind, route));
        List<LibraryItem> next = id is null ? [.. Items, item] : Items.Select(old => old.Id == id ? item : old).ToList();
        SaveItems(next);
        return item;
    }

    public IReadOnlyList<LibraryItem> Import(IReadOnlyList<LibraryTransferItem> entries)
    {
        var items = entries.Select(entry => new LibraryItem(Guid.NewGuid(), entry.Kind, Validate(entry.Kind, entry.Route))).ToList();
        SaveItems([.. Items, .. items]);
        return items;
    }

    public LibraryItem Delete(Guid id)
    {
        var item = Get(id);
        SaveItems(Items.Where(item => item.Id != id).ToList());
        return item;
    }

    void SaveItems(List<LibraryItem> next)
    {
        if (!writable) throw new IOException("现有列表无法读取。请修复或备份 library.json 后重启，再保存更改。");
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(next, RouteFiles.Json));
            File.Move(temp, file, true);
            Items = next;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    static RouteDocument Validate(string kind, RouteDocument? route)
    {
        var valid = RouteFiles.Validate(route ?? throw new ArgumentException("地点或路线为空。"));
        return kind switch
        {
            "place" when valid.Points.Count == 1 => valid,
            "place" => throw new ArgumentException("地点文件必须恰好包含一个坐标。"),
            "route" when valid.Points.Count >= 1 => valid,
            "route" => throw new ArgumentException("路线至少需要一个途经点。"),
            _ => throw new ArgumentException("不支持的项目类型。")
        };
    }
}
