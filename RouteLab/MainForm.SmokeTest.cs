using Microsoft.Web.WebView2.Core;
using System.Text.Json;

namespace RouteLab;

internal sealed partial class MainForm
{
    sealed class SmokePhone : IIphoneOutput
    {
        public bool Present { get; set; }
        public bool HasData { get; set; }
        public bool Connected { get; private set; }
        public Action<string>? Progress { get; set; }
        public Position? Position { get; private set; }
        public int Restores { get; private set; }

        public Task<string[]> Devices(CancellationToken token) => Task.FromResult<string[]>(HasData ? ["smoke-phone"] : []);
        public Task<IphoneModel> Open(string serial, CancellationToken token)
        {
            Connected = true;
            return Task.FromResult(new IphoneModel("iPhone XR", "iPhone11,8", "18.2.1"));
        }

        public Task Send(Position position)
        {
            Position = position;
            return Task.CompletedTask;
        }

        public Task Restore() { Restores++; Position = null; return Task.CompletedTask; }
        public Task Ping() => Task.CompletedTask;
        public Task Clear() { Dispose(); return Restore(); }
        public void Dispose() => Connected = false;
    }

    async Task SmokeTest()
    {
        var device = smokePhone!;
        try
        {
            Task<string> Script(string source) => web.CoreWebView2.ExecuteScriptAsync(source);

            async Task Until(Func<Task<bool>> condition, string error)
            {
                for (var attempt = 0; attempt < 160; attempt++)
                {
                    if (await condition()) return;
                    await Task.Delay(50);
                }
                throw new InvalidOperationException(error);
            }

            Task WaitJs(string source, string error) => Until(async () => await Script(source) == "true", error);
            Task WaitStatus(string state) => WaitJs($"document.getElementById('phoneStatus').dataset.state === '{state}'", $"Phone did not reach {state}.");

            await WaitJs("window.appReady === true", "Page did not load.");
            await WaitStatus("disconnected");
            await WaitJs("""
                (() => {
                    const phone = document.querySelector('.phone-panel').getBoundingClientRect();
                    const list = document.querySelector('.library-panel').getBoundingClientRect();
                    const map = document.querySelector('.map-panel').getBoundingClientRect();
                    const close = (a, b) => Math.abs(a - b) < 1;
                    return close(phone.left, list.left) && list.top > phone.bottom && map.left > list.right
                        && close(map.top, phone.top) && close(map.bottom, list.bottom)
                        && map.width > list.width * 1.7 && innerHeight >= 600;
                })()
                """, "The three panels are misplaced.");
            await WaitJs("""
                $('positionCard').hidden && !$('phoneStatus').title &&
                !document.querySelector('#phoneDetail, #fit, .map-footer') &&
                $('mapStatus').textContent === '离线网格' && getComputedStyle($('map')).filter === 'none' &&
                [...document.querySelectorAll('.panel, .button, .add-button, .status, .leaflet-bar a, dialog')]
                    .every(element => getComputedStyle(element).borderRadius === '0px')
                """, "Expected square controls, an unfiltered map and no extra connection or map hints.");

            await Script("""
                $('addItem').click();
                document.querySelector('[data-new=place]').click();
                $('editName').value = '测试地点';
                $('addCoordinate').click();
                $('pointLat').value = '31.2304';
                $('pointLng').value = '121.4737';
                $('coordinateForm').requestSubmit();
                $('editorForm').requestSubmit();
                """);
            await WaitJs("document.querySelectorAll('#items li').length === 1 && $('editor').hidden", "Place was not saved.");
            if (device.Position is not null) throw new InvalidOperationException("Position sent while disconnected.");
            await Script("""
                document.querySelector('[data-rename]').click();
                $('renameName').value = '测试起点';
                $('renameForm').requestSubmit();
                """);
            await WaitJs("document.querySelector('.item-select strong').textContent === '测试起点'", "Rename failed.");

            device.Present = true;
            await WaitStatus("cable");
            device.HasData = true;
            await WaitStatus("ready");
            await WaitJs("$('modelCode').textContent === 'iPhone11,8' && $('modelName').textContent === 'iPhone XR'", "Model was not displayed.");
            await Until(() => Task.FromResult(device.Position?.Latitude == 31.2304), "Selected place was not sent automatically.");

            await Script("document.querySelector('.item.selected [data-edit]').click()");
            await WaitJs("$('editorTitle').textContent === '编辑地点' && !$('editor').hidden", "Saved place editor did not open.");
            await Script("""
                $('addCoordinate').click();
                $('pointLat').value = '31.2312';
                $('pointLng').value = '121.4742';
                $('coordinateForm').requestSubmit();
                """);
            await Task.Delay(650);
            if (device.Position?.Latitude != 31.2304)
                throw new InvalidOperationException("Unsaved place coordinates reached the phone.");
            await Script("$('editorForm').requestSubmit()");
            await WaitJs("$('editor').hidden && document.querySelectorAll('#items li').length === 1", "Place edit did not update the saved entry.");
            await Until(() => Task.FromResult(device.Position is { Latitude: 31.2312, Longitude: 121.4742 }),
                "Saved place coordinates were not sent.");

            await Script("""
                $('addItem').click();
                document.querySelector('[data-new=route]').click();
                $('editName').value = '测试环线';
                map.onAdd({lat: 31.2304, lng: 121.4737});
                map.onAdd({lat: 31.2321, lng: 121.4734});
                map.onAdd({lat: 31.2331, lng: 121.4755});
                map.onAdd({lat: 31.2318, lng: 121.4775});
                map.onAdd({lat: 31.2299, lng: 121.4763});
                $('closeRoute').click();
                $('editSpeed').value = 48;
                $('editorForm').requestSubmit();
                """);
            await WaitJs("document.querySelectorAll('#items li').length === 2 && !$('player').hidden", "Route was not saved.");
            await WaitJs("!$('positionCard').hidden && $('positionLabel').textContent === '已发送到 iPhone'", "Map did not display the acknowledged position.");
            await Task.Delay(650);
            if (simulation.Status != "ready" || simulation.Snapshot().Distance != 0)
                throw new InvalidOperationException("Connecting or selecting started route playback.");
            using (var stream = File.Create(Path.Combine(smoke!, "route.png")))
                await web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
            await Script("$('play').click()");
            await Until(() => Task.FromResult(simulation.Snapshot().Distance > 2 && device.Position?.Latitude > 31.2304),
                "Playing did not update the phone.");
            await Script("$('pause').click()");
            await Until(() => Task.FromResult(simulation.Status == "paused"), "Pause failed.");

            device.Present = false;
            await WaitStatus("disconnected");
            device.Present = true;
            await WaitStatus("ready");
            await WaitJs("$('positionLabel').textContent === '已发送到 iPhone'", "Reconnection did not resend the paused position.");
            if (device.Restores == 0 || simulation.Status != "paused") throw new InvalidOperationException("Reconnection did not recover correctly.");

            await Script("$('phoneRestore').click()");
            await Until(() => Task.FromResult(device.Position is null), "Manual restore did not clear the phone.");
            await WaitJs("!$('phoneResume').hidden && $('positionLabel').textContent.includes('已停止发送')", "Restore status was not displayed.");
            await Script("$('phoneResume').click()");
            await Until(() => Task.FromResult(device.Position is not null), "Manual resume did not resend.");

            var sent = device.Position;
            await Script("""
                document.querySelector('.item.selected [data-edit]').click();
                """);
            await WaitJs("!$('editor').hidden", "Route editor did not open.");
            await Script("map.onAdd({lat: 31.2298, lng: 121.4728})");
            await Task.Delay(650);
            if (device.Position?.Latitude != sent?.Latitude || device.Position?.Longitude != sent?.Longitude)
                throw new InvalidOperationException("Draft edit leaked to phone.");
            await Script("$('editorForm').requestSubmit()");
            await WaitJs("$('editor').hidden && map.points.length === 7", "Edited route was not saved.");

            var saved = new RouteLibrary(data);
            saved.Load();
            if (saved.Items.Count != 2 || saved.Items.Single(i => i.Kind == "route").Route.Points.Count != 7)
                throw new InvalidOperationException("Library did not survive reload.");
            var place = saved.Items.Single(i => i.Kind == "place").Route.Points.Single();
            if (place is not { Lat: 31.2312, Lng: 121.4742 })
                throw new InvalidOperationException("Edited place coordinates did not survive reload.");

            await CheckLibraryTransfers(saved, Script, WaitJs);
            await CheckRouteDeletion(device, Script, WaitJs);
            await CheckPlaceDeletion(device, Script, WaitJs);
            await WaitJs("window.uiErrors.length === 0", "JavaScript reported an error.");
            await Task.Delay(300);
            using (var stream = File.Create(Path.Combine(smoke!, "ui.png")))
                await web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
            await Script("$('settings').click()");
            await WaitJs("$('settingsDialog').open", "Map settings did not open.");
            using (var stream = File.Create(Path.Combine(smoke!, "settings.png")))
                await web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
            await Script("$('settingsDialog').close()");

            File.WriteAllText(Path.Combine(smoke!, "result.json"), JsonSerializer.Serialize(new
            {
                passed = true, layout = "phone / library / map", items = saved.Items.Count,
                placeEdited = true,
                importExport = "single GPX and JSON, mixed batch JSON, multiple files, atomic import on invalid data",
                routeDeletion = "cancel, delete other route without interrupting playback, delete active route and restore position",
                placeDeletion = "delete active place, restore position, and retain other places",
                routePoints = saved.Items.Single(i => i.Kind == "route").Route.Points.Count,
                usb = "simulated disconnect, no data, ready, send, reconnect, restore and resume",
                javascriptErrors = Array.Empty<string>()
            }, RouteFiles.Json));
        }
        catch (Exception ex) { WriteSmokeError(ex); }
        finally { Close(); }
    }

    async Task CheckRouteDeletion(SmokePhone device, Func<string, Task<string>> script, Func<string, string, Task> waitJs)
    {
        var activeRoute = selected;
        await waitJs("document.querySelectorAll('[data-delete-item]').length === 4", "Every saved item should offer deletion.");
        await script("document.querySelector('.item:not(.selected):has(.item-icon.route) [data-delete-item]').click()");
        await waitJs("$('deleteItemDialog').open && $('deleteItemTitle').textContent === '删除路线' && $('deleteItemName').textContent === '测试环线'",
            "The deletion confirmation did not identify the route.");
        await script("document.querySelector('[data-close=deleteItemDialog]').click()");
        if (library.Items.Count != 4) throw new InvalidOperationException("Cancel removed a route.");

        await script("$('play').click()");
        await waitJs("state.status === 'running'", "Route playback did not start before deleting another route.");
        await script("""
            document.querySelector('.item:not(.selected):has(.item-icon.route) [data-delete-item]').click();
            $('deleteItemConfirm').click();
            """);
        await waitJs("!$('deleteItemDialog').open && document.querySelectorAll('#items li').length === 3",
            "The other route was not removed.");
        if (activeRoute != selected || simulation.Status != "running")
            throw new InvalidOperationException("Removing another route interrupted playback.");

        var restores = device.Restores;
        await script("""
            document.querySelector('.item.selected [data-delete-item]').click();
            $('deleteItemConfirm').click();
            """);
        await waitJs("""
            !$('deleteItemDialog').open && document.querySelectorAll('#items li').length === 2 &&
                !$('items').querySelector('.item-icon.route') && $('player').hidden &&
                $('positionCard').hidden && !map.current
            """, "Deleting the active route did not clear playback and the simulated position.");
        if (selected is not null || device.Position is not null || device.Restores <= restores)
            throw new InvalidOperationException("Deleting the active route did not restore phone positioning.");

        var after = new RouteLibrary(data);
        after.Load();
        if (after.Items.Count != 2 || after.Items.Any(item => item.Kind != "place"))
            throw new InvalidOperationException("Route deletion did not persist.");
    }

    async Task CheckPlaceDeletion(SmokePhone device, Func<string, Task<string>> script, Func<string, string, Task> waitJs)
    {
        await script("document.querySelector('#items [data-select]').click()");
        await waitJs("$('positionLabel').textContent === '已发送到 iPhone'", "The selected place was not sent.");
        var removed = selected;
        var restores = device.Restores;
        await script("document.querySelector('.item.selected [data-delete-item]').click()");
        await waitJs("$('deleteItemDialog').open && $('deleteItemTitle').textContent === '删除地点' && $('deleteItemName').textContent === '测试起点'",
            "The deletion confirmation did not identify the place.");
        await script("$('deleteItemConfirm').click()");
        await waitJs("""
            !$('deleteItemDialog').open && document.querySelectorAll('#items li').length === 1 &&
                $('positionCard').hidden && !map.current
            """, "Deleting the active place did not clear the simulated position.");
        if (selected is not null || device.Position is not null || device.Restores <= restores)
            throw new InvalidOperationException("Deleting a sent place did not restore phone positioning.");

        var after = new RouteLibrary(data);
        after.Load();
        if (after.Items.Count != 1 || after.Items[0].Kind != "place" || after.Items[0].Id == removed)
            throw new InvalidOperationException("Place deletion did not persist or removed another entry.");
    }

    async Task CheckLibraryTransfers(RouteLibrary saved, Func<string, Task<string>> script, Func<string, string, Task> waitJs)
    {
        var place = saved.Items.Single(item => item.Kind == "place");
        var route = saved.Items.Single(item => item.Kind == "route");
        var selectedBeforeImport = selected;

        await script("$('libraryExport').click()");
        await waitJs("""
            $('exportDialog').open && $('exportItems').querySelectorAll('input').length === 2 &&
                !$('exportDialog').querySelector('[data-export=gpx]').disabled
            """, "The saved location and route were not available for export.");
        await script("$('exportAll').click()");
        await waitJs("""
            $('exportItems').querySelectorAll('input:checked').length === 2 &&
                $('exportDialog').querySelector('[data-export=gpx]').disabled &&
                !$('exportDialog').querySelector('[data-export=json]').disabled
            """, "Batch selection did not restrict export to JSON.");
        await script("$('exportDialog').close()");

        var batch = Path.Combine(data, "batch.json");
        var placeGpx = Path.Combine(data, "point.gpx");
        var placeJson = Path.Combine(data, "point.json");
        var routeGpx = Path.Combine(data, "track.gpx");
        var routeJson = Path.Combine(data, "track.json");
        LibraryFiles.Write(batch, [place, route], false);
        LibraryFiles.Write(placeGpx, [place], true);
        LibraryFiles.Write(placeJson, [place], false);
        LibraryFiles.Write(routeGpx, [route], true);
        LibraryFiles.Write(routeJson, [route], false);

        var fromBatch = LibraryFiles.Read([batch]);
        var batchPlace = fromBatch.Single(item => item.Kind == "place").Route;
        var batchRoute = fromBatch.Single(item => item.Kind == "route").Route;
        var fromGpx = LibraryFiles.Read([placeGpx, routeGpx]);
        var gpxPlace = fromGpx.Single(item => item.Kind == "place").Route;
        var gpxRoute = fromGpx.Single(item => item.Kind == "route").Route;
        var fromJson = LibraryFiles.Read([placeJson, routeJson]);

        if (new[] { batchPlace, gpxPlace, fromJson.Single(item => item.Kind == "place").Route }.Any(document =>
            document.Name != place.Route.Name || document.Points.Single() is not { Lat: 31.2312, Lng: 121.4742 }))
            throw new InvalidOperationException("A location export lost its name or coordinates.");
        if (new[] { batchRoute, gpxRoute, fromJson.Single(item => item.Kind == "route").Route }.Any(document =>
            document.Name != route.Route.Name || !document.Points.SequenceEqual(route.Route.Points)))
            throw new InvalidOperationException("A route export lost its name, waypoint order or coordinates.");
        if (batchRoute.SpeedKmh != route.Route.SpeedKmh || batchRoute.Loop != route.Route.Loop)
            throw new InvalidOperationException("Batch export lost route playback settings.");

        var invalid = Path.Combine(data, "invalid.json");
        File.WriteAllText(invalid, """{"name":"缺少经度","lat":31.2}""");
        try
        {
            await ImportFiles([placeJson, invalid], null);
            throw new InvalidOperationException("An invalid file was imported.");
        }
        catch (ArgumentException)
        {
            if (library.Items.Count != saved.Items.Count)
                throw new InvalidOperationException("An invalid import partially changed the library.");
        }

        await ImportFiles([batch], null);
        await waitJs("document.querySelectorAll('#items li').length === 4", "The imported batch did not appear in the library.");
        if (selected != selectedBeforeImport || library.Items.Select(item => item.Id).Distinct().Count() != 4)
            throw new InvalidOperationException("Batch import changed the active item or reused an existing ID.");
    }

    void WriteSmokeError(Exception ex)
    {
        File.WriteAllText(Path.Combine(smoke!, "error.txt"), ex.ToString());
        Environment.ExitCode = 1;
    }
}
