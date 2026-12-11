using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;

namespace RouteLab;

public sealed record Waypoint([property: JsonRequired] double Lat, [property: JsonRequired] double Lng,
    string Name = "途经点", double WaitSeconds = 0);
public sealed record RouteDocument(int Version, string Name, double SpeedKmh, bool Loop, List<Waypoint> Points);
public sealed record Position(double Latitude, double Longitude, double Altitude, double Accuracy, double Heading, double Speed, string Timestamp);
public sealed record SimState(string Status, Position? Position, double Distance, double TotalDistance, double Elapsed, double Duration, double Progress, int PointIndex, double WaitRemaining, int Lap, double SpeedKmh, bool Loop);

public static class RouteFiles
{
    internal const long ImportLimit = 8_000_000;
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, WriteIndented = false };
    public static RouteDocument Validate(RouteDocument d)
    {
        if (d.Version != 1) throw new ArgumentException("不支持的路线文件版本。");
        if (d.Points is null || d.Points.Count > 5000) throw new ArgumentException("路线最多支持 5000 个点。");
        if (!double.IsFinite(d.SpeedKmh) || d.SpeedKmh < .1 || d.SpeedKmh > 300) throw new ArgumentException("速度应在 0.1–300 km/h 之间。");
        foreach (var p in d.Points)
            if (p is null || !double.IsFinite(p.Lat) || !double.IsFinite(p.Lng) || Math.Abs(p.Lat) > 85 || Math.Abs(p.Lng) > 180 || !double.IsFinite(p.WaitSeconds) || p.WaitSeconds < 0 || p.WaitSeconds > 3600)
                throw new ArgumentException("经纬度或停留时间无效。纬度范围 ±85°，经度范围 ±180°，停留时间 0–3600 秒。");
        return d with { Name = CleanName(d.Name, "未命名路线"), Points = d.Points.Select(p => p with { Name = CleanName(p.Name, "途经点") }).ToList() };
    }
    static string CleanName(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim()[..Math.Min(value.Trim().Length, 80)];
    public static RouteDocument Read(string file)
    {
        if (Path.GetExtension(file).Equals(".gpx", StringComparison.OrdinalIgnoreCase))
            return ReadGpx(file).Route;
        if (new FileInfo(file).Length > ImportLimit) throw new ArgumentException("文件不能超过 8 MB。");
        return Validate(JsonSerializer.Deserialize<RouteDocument>(File.ReadAllText(file), Json) ?? throw new ArgumentException("路线文件为空。"));
    }

    internal static (RouteDocument Route, bool WaypointsOnly) ReadGpx(string file)
    {
        if (new FileInfo(file).Length > ImportLimit) throw new ArgumentException("单个 GPX 文件不能超过 8 MB。");
        using var reader = XmlReader.Create(file, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = ImportLimit
        });
        var root = XDocument.Load(reader).Root;
        if (root?.Name.LocalName != "gpx") throw new ArgumentException("文件没有 GPX 根元素。");

        var tracks = root.Descendants().Where(e => e.Name.LocalName == "trkseg").ToList();
        var routes = root.Elements().Where(e => e.Name.LocalName == "rte").ToList();
        if (tracks.Count > 1 || (tracks.Count == 0 && routes.Count > 1))
            throw new ArgumentException("GPX 含多段路线，请先拆分为单段，避免把不连续路线错误连接。");

        var track = tracks.FirstOrDefault();
        var route = routes.FirstOrDefault();
        var waypointsOnly = track is null && route is null;
        var container = track ?? route ?? root;
        var pointTag = track is not null ? "trkpt" : route is not null ? "rtept" : "wpt";
        var nodes = container.Elements().Where(e => e.Name.LocalName == pointTag).ToList();
        if (nodes.Count == 0) throw new ArgumentException("GPX 文件中没有坐标点。");

        var fileName = Path.GetFileNameWithoutExtension(file);
        var name = GpxName(track?.Parent ?? route) ?? fileName;
        var points = nodes.Select((node, index) => new Waypoint(
            Parse(node.Attribute("lat")?.Value), Parse(node.Attribute("lon")?.Value),
            GpxName(node) ?? (waypointsOnly && nodes.Count == 1 ? fileName : $"GPX 点 {index + 1}"),
            Parse(node.Descendants().FirstOrDefault(e => e.Name.LocalName == "waitSeconds")?.Value ?? "0"))).ToList();
        return (Validate(new(1, name, 6, false, points)), waypointsOnly);
    }

    static string? GpxName(XElement? parent)
    {
        var name = parent?.Elements().FirstOrDefault(e => e.Name.LocalName == "name")?.Value;
        return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
    }

    static double Parse(string? s) => double.Parse(s ?? throw new ArgumentException("GPX 缺少经纬度。"), CultureInfo.InvariantCulture);
    public static void WriteGpx(string file, RouteDocument doc, bool place = false)
    {
        XNamespace ns = "http://www.topografix.com/GPX/1/1";
        XNamespace ext = "https://routelab.local/gpx/1";

        XElement Point(string tag, Waypoint p, string name, bool includeWait) => new(ns + tag,
            new XAttribute("lat", p.Lat.ToString("R", CultureInfo.InvariantCulture)),
            new XAttribute("lon", p.Lng.ToString("R", CultureInfo.InvariantCulture)),
            new XElement(ns + "name", name),
            includeWait ? new XElement(ns + "extensions", new XElement(ext + "waitSeconds", p.WaitSeconds.ToString("R", CultureInfo.InvariantCulture))) : null);

        var geometry = place
            ? Point("wpt", doc.Points.Single(), doc.Name, false)
            : new XElement(ns + "trk", new XElement(ns + "name", doc.Name),
                new XElement(ns + "trkseg", doc.Points.Select(p => Point("trkpt", p, p.Name, true))));
        var xml = new XDocument(new XDeclaration("1.0", "utf-8", null),
            new XElement(ns + "gpx", new XAttribute("version", "1.1"), new XAttribute("creator", "RouteLab"),
                new XAttribute(XNamespace.Xmlns + "rl", ext), geometry));
        xml.Save(file);
    }
}

public static class Geo
{
    const double R = 6371008.8;
    static double Rad(double d) => d * Math.PI / 180;
    static double Deg(double r) => r * 180 / Math.PI;
    public static double Distance(Waypoint a, Waypoint b)
    {
        var v = Math.Pow(Math.Sin(Rad(b.Lat - a.Lat) / 2), 2) + Math.Cos(Rad(a.Lat)) * Math.Cos(Rad(b.Lat)) * Math.Pow(Math.Sin(Rad(b.Lng - a.Lng) / 2), 2);
        return 2 * R * Math.Asin(Math.Sqrt(Math.Clamp(v, 0, 1)));
    }
    public static double Bearing(Waypoint a, Waypoint b)
    {
        var d = Rad(b.Lng - a.Lng);
        return (Deg(Math.Atan2(Math.Sin(d) * Math.Cos(Rad(b.Lat)), Math.Cos(Rad(a.Lat)) * Math.Sin(Rad(b.Lat)) - Math.Sin(Rad(a.Lat)) * Math.Cos(Rad(b.Lat)) * Math.Cos(d))) + 360) % 360;
    }
    public static Waypoint Interpolate(Waypoint a, Waypoint b, double t)
    {
        var angle = Distance(a, b) / R;
        if (angle < 1e-10) return a;
        if (Math.Abs(Math.Sin(angle)) < 1e-10) return new(a.Lat + (b.Lat - a.Lat) * t, a.Lng + (b.Lng - a.Lng) * t);
        var x = Math.Sin((1 - t) * angle) / Math.Sin(angle);
        var y = Math.Sin(t * angle) / Math.Sin(angle);
        var xx = x * Math.Cos(Rad(a.Lat)) * Math.Cos(Rad(a.Lng)) + y * Math.Cos(Rad(b.Lat)) * Math.Cos(Rad(b.Lng));
        var yy = x * Math.Cos(Rad(a.Lat)) * Math.Sin(Rad(a.Lng)) + y * Math.Cos(Rad(b.Lat)) * Math.Sin(Rad(b.Lng));
        var zz = x * Math.Sin(Rad(a.Lat)) + y * Math.Sin(Rad(b.Lat));
        return new(Deg(Math.Atan2(zz, Math.Sqrt(xx * xx + yy * yy))), Deg(Math.Atan2(yy, xx)));
    }
}

public sealed class Simulation
{
    public RouteDocument Route { get; private set; } = new(1, "新建路线", 6, false, []);
    List<double> lengths = [];
    int index;
    double offset, wait, elapsed, distance;
    int lap = 1;
    public string Status { get; private set; } = "ready";
    public double TotalDistance => lengths.Sum();
    public double Duration => TotalDistance / (Route.SpeedKmh / 3.6) + Route.Points.Sum(p => p.WaitSeconds);
    public void Load(RouteDocument route)
    {
        Route = RouteFiles.Validate(route);
        lengths = Route.Points.Zip(Route.Points.Skip(1), Geo.Distance).ToList();
        Reset();
    }
    public void Reset() { index = 0; offset = elapsed = distance = 0; lap = 1; wait = Route.Points.FirstOrDefault()?.WaitSeconds ?? 0; Status = "ready"; }
    public void Play()
    {
        if (Route.Points.Count < 2 || TotalDistance < .1) throw new ArgumentException("请添加至少两个不同位置的路线点。");
        if (Status == "finished") Reset();
        Status = "running";
    }
    public void Pause() { if (Status == "running") Status = "paused"; }
    public void SetSpeed(double speed) { Route = RouteFiles.Validate(Route with { SpeedKmh = speed }); }
    public void SetLoop(bool loop) { Route = Route with { Loop = loop }; }
    public void Seek(double fraction)
    {
        if (!double.IsFinite(fraction)) throw new ArgumentException("进度无效。");
        Reset();
        var target = Math.Clamp(fraction, 0, 1) * TotalDistance;
        while (index < lengths.Count && target >= lengths[index]) { target -= lengths[index]; distance += lengths[index]; index++; }
        offset = target; distance += target; wait = 0;
        elapsed = distance / (Route.SpeedKmh / 3.6) + Route.Points.Take(index + 1).Sum(p => p.WaitSeconds);
        Status = fraction >= 1 ? "finished" : "paused";
    }
    public void Tick(double seconds)
    {
        if (Status != "running" || seconds <= 0 || !double.IsFinite(seconds)) return;
        var budget = seconds;
        // Stopwatch time keeps playback correct when the window is minimized or a UI tick is delayed.
        for (var guard = 0; budget > 1e-9 && guard < 20000; guard++)
        {
            if (wait > 0) { var used = Math.Min(wait, budget); wait -= used; budget -= used; elapsed += used; if (wait > 1e-9) break; }
            if (index >= lengths.Count)
            {
                if (!Route.Loop) { Status = "finished"; break; }
                index = 0; offset = distance = elapsed = 0; wait = Route.Points[0].WaitSeconds; lap++;
                // Skip entire cycles for long scheduling delays without a busy loop.
                if (Duration > 0 && budget >= Duration) { var cycles = (int)Math.Min(int.MaxValue - lap, Math.Floor(budget / Duration)); lap += cycles; budget -= cycles * Duration; }
                continue;
            }
            var remaining = Math.Max(0, lengths[index] - offset);
            var speed = Route.SpeedKmh / 3.6;
            var usedTime = Math.Min(budget, remaining / speed);
            offset += usedTime * speed; distance += usedTime * speed; elapsed += usedTime; budget -= usedTime;
            if (offset >= lengths[index] - 1e-7) { index++; offset = 0; wait = Route.Points[index].WaitSeconds; }
            else break;
        }
        if (!Route.Loop && index >= lengths.Count && wait <= 1e-9) Status = "finished";
    }
    public SimState Snapshot()
    {
        Position? position = null;
        if (Route.Points.Count > 0)
        {
            var i = Math.Min(index, Route.Points.Count - 1);
            var point = i < lengths.Count && lengths[i] > 0 ? Geo.Interpolate(Route.Points[i], Route.Points[i + 1], offset / lengths[i]) : Route.Points[i];
            var heading = i < lengths.Count ? Geo.Bearing(Route.Points[i], Route.Points[i + 1]) : i > 0 ? Geo.Bearing(Route.Points[i - 1], Route.Points[i]) : 0;
            position = new(point.Lat, point.Lng, 0, 5, heading, Status == "running" && wait <= 0 ? Route.SpeedKmh / 3.6 : 0, DateTimeOffset.UtcNow.ToString("O"));
        }
        return new(Status, position, distance, TotalDistance, elapsed, Duration, TotalDistance == 0 ? 0 : Math.Clamp(distance / TotalDistance, 0, 1), index, wait, lap, Route.SpeedKmh, Route.Loop);
    }
}
