using System.Text.Json;

namespace RouteLab;

internal sealed record LibraryTransferItem(string Kind, RouteDocument Route);

internal static class LibraryFiles
{
    const string BatchFormat = "routelab-library";
    const int BatchVersion = 1;
    const long BatchLimit = 64_000_000;
    static readonly JsonSerializerOptions ExportJson = new(RouteFiles.Json) { WriteIndented = true };

    sealed record Bundle(string Format, int Version, List<LibraryTransferItem> Items);
    sealed record Place(string Name, double Lat, double Lng);

    public static IReadOnlyList<LibraryTransferItem> Read(IReadOnlyList<string> files, string? kind = null)
    {
        if (kind is not (null or "route" or "place")) throw new ArgumentException("不支持的导入类型。");
        var items = new List<LibraryTransferItem>();
        foreach (var file in files)
        {
            try { items.AddRange(ReadFile(file, kind)); }
            catch (Exception ex) when (ex is ArgumentException or IOException or JsonException or System.Xml.XmlException or InvalidOperationException or FormatException)
            {
                throw new ArgumentException($"无法导入「{Path.GetFileName(file)}」。{ex.Message}", ex);
            }
        }
        if (items.Count == 0) throw new ArgumentException("文件中没有可导入的地点或路线。");
        return items;
    }

    static IReadOnlyList<LibraryTransferItem> ReadFile(string file, string? kind)
    {
        if (Path.GetExtension(file).Equals(".gpx", StringComparison.OrdinalIgnoreCase))
        {
            var (gpxRoute, waypointsOnly) = RouteFiles.ReadGpx(file);
            if (waypointsOnly && kind != "route")
                return gpxRoute.Points.Select(point => NewPlace(point.Name, point)).ToList();
            return [new(kind ?? "route", gpxRoute)];
        }
        if (!Path.GetExtension(file).Equals(".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择 GPX 或 JSON 文件。");

        using var stream = File.OpenRead(file);
        if (stream.Length > BatchLimit) throw new ArgumentException("批量 JSON 文件不能超过 64 MB。");
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new ArgumentException("JSON 文件应包含一个对象。");
        var fields = root.EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.OrdinalIgnoreCase);

        if (fields.TryGetValue("format", out var format) && format.ValueKind == JsonValueKind.String && format.GetString() == BatchFormat)
        {
            var batch = root.Deserialize<Bundle>(RouteFiles.Json);
            if (batch is not { Version: BatchVersion }) throw new ArgumentException("不支持的批量文件版本。");
            if (batch.Items is not { Count: > 0 } || batch.Items.Any(item => item?.Route is null))
                throw new ArgumentException("批量文件缺少有效的地点或路线。");
            if (kind is not null && batch.Items.Any(item => item.Kind != kind))
                throw new ArgumentException("文件包含其他类型的条目，请使用「批量导入」。");
            return batch.Items;
        }

        if (stream.Length > RouteFiles.ImportLimit) throw new ArgumentException("单项 JSON 文件不能超过 8 MB。");
        if (kind != "route" && fields.TryGetValue("lat", out var latitude) && fields.TryGetValue("lng", out var longitude))
        {
            var name = fields.TryGetValue("name", out var label) ? label.GetString() : null;
            name = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(file) : name;
            return [NewPlace(name, new(latitude.GetDouble(), longitude.GetDouble(), name))];
        }
        var routeDocument = root.Deserialize<RouteDocument>(RouteFiles.Json)
            ?? throw new ArgumentException("JSON 文件没有地点或路线。");
        return [new(kind ?? "route", routeDocument)];
    }

    static LibraryTransferItem NewPlace(string name, Waypoint point) =>
        new("place", new(1, name, 6, false, [point]));

    public static void Write(string file, IReadOnlyList<LibraryItem> items, bool gpx)
    {
        if (items.Count == 0) throw new ArgumentException("请选择要导出的条目。");
        if (gpx && items.Count != 1) throw new ArgumentException("批量导出请选择 JSON。");
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (gpx) RouteFiles.WriteGpx(temporary, items[0].Route, items[0].Kind == "place");
            else
            {
                var batch = items.Count > 1;
                object content;
                if (batch)
                    content = new Bundle(BatchFormat, BatchVersion, items.Select(i => new LibraryTransferItem(i.Kind, i.Route)).ToList());
                else if (items[0].Kind == "place")
                {
                    var point = items[0].Route.Points.Single();
                    content = new Place(items[0].Route.Name, point.Lat, point.Lng);
                }
                else content = items[0].Route;

                var json = JsonSerializer.SerializeToUtf8Bytes(content, ExportJson);
                if (json.LongLength > (batch ? BatchLimit : RouteFiles.ImportLimit))
                    throw new ArgumentException("导出文件超过大小限制。请减少一次导出的条目。");
                File.WriteAllBytes(temporary, json);
            }
            File.Move(temporary, file, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
