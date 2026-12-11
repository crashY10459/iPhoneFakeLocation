using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using System.Diagnostics;
using System.Text.Json;

namespace RouteLab;

internal sealed partial class MainForm : Form
{
    readonly WebView2 web = new() { Dock = DockStyle.Fill };
    readonly Simulation simulation = new();
    readonly RouteLibrary library;
    readonly PhoneMonitor phone;
    readonly SmokePhone? smokePhone;
    readonly System.Windows.Forms.Timer timer = new() { Interval = 100 };
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly string data, assets;
    readonly string? smoke;
    Guid? selected;
    double lastTick;
    bool pageReady, closing, shutdownPending, suspended, keepAwake;
    string? startupError;

    public MainForm(string data, string assets, string? smoke, IphoneOutput? iphone)
    {
        this.data = data;
        this.assets = assets;
        this.smoke = smoke;
        library = new(data);
        if (smoke is not null) smokePhone = new();
        phone = smokePhone is null
            ? new(iphone ?? throw new ArgumentNullException(nameof(iphone)), WindowsUsb.MobileDevicePresent)
            : new(smokePhone, () => smokePhone.Present);
        phone.Changed = PostPhone;
        phone.LostConnection = simulation.Pause;

        Text = "轨迹实验室";
        Size = new(1420, 900);
        MinimumSize = new(950, 670);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.WhiteSmoke;
        Controls.Add(web);
        Shown += async (_, _) => await Initialize();
        timer.Tick += (_, _) => Tick();
        FormClosing += CloseWindow;
        FormClosed += (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            phone.Dispose();
            if (keepAwake) WindowsUsb.KeepAwake(false);
        };
    }

    async Task Initialize()
    {
        try
        {
            try { library.Load(); }
            catch (Exception ex) { startupError = "地点与路线读取失败：" + ex.Message; }

            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(data, "WebProfile"));
            await web.EnsureCoreWebView2Async(env);
            var view = web.CoreWebView2;
            if (smoke is not null)
                await view.AddScriptToExecuteOnDocumentCreatedAsync("localStorage.setItem('mapProvider', 'grid');");
            web.Resize += (_, _) => FitWebView();
            DpiChanged += (_, _) => FitWebView();
            FitWebView();
            view.Settings.IsStatusBarEnabled = false;
            view.Settings.UserAgent += " RouteLab/1.4";
            view.SetVirtualHostNameToFolderMapping("routelab.local", assets, CoreWebView2HostResourceAccessKind.DenyCors);
            view.WebMessageReceived += (_, e) => Receive(e);
            view.NavigationStarting += (_, e) =>
            {
                if (e.Uri == "https://routelab.local/index.html") pageReady = false;
                else e.Cancel = true;
            };
            view.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (e.IsUserInitiated && Uri.TryCreate(e.Uri, UriKind.Absolute, out var url) && url.Scheme == "https")
                    Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
            };
            view.Navigate("https://routelab.local/index.html");
            keepAwake = WindowsUsb.KeepAwake(true);
            lastTick = Now;
            timer.Start();
            if (smoke is not null) _ = SmokeTest();
        }
        catch (Exception ex)
        {
            if (smoke is not null) WriteSmokeError(ex);
            else MessageBox.Show(this, "启动失败：" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
        }
    }

    async void CloseWindow(object? sender, FormClosingEventArgs args)
    {
        if (closing) return;
        args.Cancel = true;
        if (shutdownPending) return;
        shutdownPending = true;
        timer.Stop();
        simulation.Pause();
        await Task.Yield();
        try { await phone.Stop(); }
        catch (Exception ex)
        {
            var message = ex.Message + "\n重新接线可再试一次。现在仍要退出吗？";
            if (MessageBox.Show(this, message, "iPhone 定位恢复未确认", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            {
                shutdownPending = false;
                lastTick = Now;
                timer.Start();
                return;
            }
        }
        closing = true;
        Close();
    }

    double Now => clock.Elapsed.TotalSeconds;

    void FitWebView()
    {
        if (web.ClientSize.Width == 0 || web.ClientSize.Height == 0) return;
        var scale = web.DeviceDpi / 96.0;
        var zoom = Math.Min(web.ClientSize.Width / (scale * 960), web.ClientSize.Height / (scale * 620));
        web.ZoomFactor = Math.Clamp(zoom, .35, 1);
    }

    void Tick()
    {
        var now = Now;
        simulation.Tick(now - lastTick);
        lastTick = now;
        var state = simulation.Snapshot();
        phone.Tick(now, !suspended && selected is not null ? state : null);
        PostState(state);
    }

    void Post(object value)
    {
        if (pageReady && !IsDisposed)
            web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(value, RouteFiles.Json));
    }

    void PostLibrary() => Post(new
    {
        type = "library",
        items = library.Items.Select(item => new { item.Id, item.Kind, item.Route.Name, count = item.Route.Points.Count }),
        active = selected is { } id ? library.Get(id) : null
    });

    void PostPhone() => Post(new
    {
        type = "phone", phone.Status, phone.Devices, device = phone.SelectedDevice
    });

    void PostState(SimState? state = null) => Post(new
    {
        type = "state", state = state ?? simulation.Snapshot(), phone.Sent, suspended,
        needsRestore = phone.HasUnrestoredPosition
    });

    void Notify(string message, bool error = false) => Post(new { type = "notice", message, error });

    async void Receive(CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (shutdownPending || e.Source != "https://routelab.local/index.html") return;
        try
        {
            using var document = JsonDocument.Parse(e.WebMessageAsJson);
            var message = document.RootElement;
            switch (message.GetProperty("action").GetString())
            {
                case "ready":
                    pageReady = true;
                    PostLibrary();
                    PostPhone();
                    if (startupError is not null) Notify(startupError, true);
                    break;
                case "saveItem":
                    var route = message.GetProperty("route").Deserialize<RouteDocument>(RouteFiles.Json)
                        ?? throw new ArgumentException("地点或路线为空。");
                    var id = message.TryGetProperty("id", out var key) && key.ValueKind == JsonValueKind.String ? key.GetGuid() : (Guid?)null;
                    Activate(library.Save(message.GetProperty("kind").GetString()!, route, id));
                    Post(new { type = "saved", request = message.GetProperty("request").GetInt32() });
                    break;
                case "rename":
                    var item = library.Get(message.GetProperty("id").GetGuid());
                    library.Save(item.Kind, item.Route with { Name = message.GetProperty("name").GetString()! }, item.Id);
                    PostLibrary();
                    Post(new { type = "saved", request = message.GetProperty("request").GetInt32() });
                    break;
                case "deleteItem":
                    var removed = library.Delete(message.GetProperty("id").GetGuid());
                    if (selected == removed.Id)
                    {
                        selected = null;
                        simulation.Load(simulation.Route with { Points = [] });
                        phone.SendNow();
                    }
                    PostLibrary();
                    Post(new { type = "saved", request = message.GetProperty("request").GetInt32() });
                    Notify($"已删除「{removed.Route.Name}」");
                    break;
                case "select":
                    var target = library.Get(message.GetProperty("id").GetGuid());
                    if (selected != target.Id) Activate(target);
                    else ResumeSending();
                    break;
                case "openEditor":
                    simulation.Pause();
                    var edit = library.Get(message.GetProperty("id").GetGuid());
                    Post(new { type = "edit", item = edit });
                    break;
                case "import":
                    await Import(message.TryGetProperty("kind", out var kind) ? kind.GetString() : null);
                    break;
                case "export":
                    var ids = message.GetProperty("ids").Deserialize<Guid[]>(RouteFiles.Json) ?? [];
                    await Export(ids, message.GetProperty("format").GetString() == "gpx");
                    break;
                case "play": simulation.Play(); lastTick = Now; ResumeSending(); break;
                case "pause": simulation.Pause(); phone.SendNow(); break;
                case "reset": simulation.Reset(); phone.SendNow(); break;
                case "seek": simulation.Seek(message.GetProperty("value").GetDouble()); phone.SendNow(); break;
                case "speed": SetPlaybackOptions(speed: message.GetProperty("value").GetDouble()); break;
                case "loop": SetPlaybackOptions(loop: message.GetProperty("value").GetBoolean()); break;
                case "phoneSelect": phone.Choose(message.GetProperty("device").GetString()!); break;
                case "phoneRestore": suspended = true; simulation.Pause(); phone.SendNow(); break;
                case "phoneResume": ResumeSending(); break;
            }
            PostState();
        }
        catch (Exception ex) { Notify(ex.Message, true); }
    }

    void Activate(LibraryItem item)
    {
        simulation.Load(item.Route);
        selected = item.Id;
        ResumeSending();
        PostLibrary();
    }

    void ResumeSending()
    {
        suspended = false;
        phone.SendNow();
    }

    void SetPlaybackOptions(double? speed = null, bool? loop = null)
    {
        if (selected is not { } id) return;
        var item = library.Get(id);
        var route = item.Route with { SpeedKmh = speed ?? item.Route.SpeedKmh, Loop = loop ?? item.Route.Loop };
        library.Save(item.Kind, route, id);
        if (speed is { } value) simulation.SetSpeed(value);
        if (loop is { } enabled) simulation.SetLoop(enabled);
        PostLibrary();
    }

    async Task Import(string? kind)
    {
        string[] files;
        using (var dialog = new OpenFileDialog
        {
            Filter = "GPX 或 JSON (*.gpx;*.json)|*.gpx;*.json",
            Title = kind switch { "place" => "导入地点", "route" => "导入路线", _ => "批量导入地点与路线" },
            Multiselect = true
        })
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            files = dialog.FileNames;
        }
        await ImportFiles(files, kind);
    }

    async Task ImportFiles(IReadOnlyList<string> files, string? kind)
    {
        var entries = await Task.Run(() => LibraryFiles.Read(files, kind));
        if (IsDisposed || shutdownPending) return;
        var imported = library.Import(entries);
        if (imported.Count == 1 && kind is not null) Activate(imported[0]);
        else PostLibrary();
        Notify($"已导入 {imported.Count} 个条目");
    }

    async Task Export(IReadOnlyList<Guid> ids, bool gpx)
    {
        var selectedIds = ids.ToHashSet();
        var items = library.Items.Where(item => selectedIds.Contains(item.Id)).ToList();
        if (items.Count == 0 || items.Count != selectedIds.Count) throw new ArgumentException("请选择有效的导出条目。");
        if (gpx && items.Count != 1) throw new ArgumentException("批量导出请选择 JSON。");

        var extension = gpx ? ".gpx" : ".json";
        var name = items.Count == 1
            ? string.Concat(items[0].Route.Name.Split(Path.GetInvalidFileNameChars())).Trim(' ', '.')
            : "地点与路线";
        using var dialog = new SaveFileDialog
        {
            Filter = gpx ? "GPX 文件 (*.gpx)|*.gpx" : "JSON 文件 (*.json)|*.json",
            FileName = "RouteLab" + (name.Length > 0 ? "-" + name : "") + extension,
            AddExtension = true,
            DefaultExt = extension[1..]
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var path = dialog.FileName;
        if (!Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"请使用 {extension} 文件扩展名。");
        await Task.Run(() => LibraryFiles.Write(path, items, gpx));
        Notify($"已导出 {items.Count} 个条目");
    }
}
