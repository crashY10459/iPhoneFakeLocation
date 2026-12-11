using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RouteLab;

internal sealed record IphoneModel(string Name, string Code, string Version);

internal interface IIphoneOutput : IDisposable
{
    bool Connected { get; }
    Action<string>? Progress { get; set; }
    Task<string[]> Devices(CancellationToken token);
    Task<IphoneModel> Open(string serial, CancellationToken token);
    Task Send(Position position);
    Task Restore();
    Task Ping();
    Task Clear();
}

// One DVT connection carries every update for the selected phone until it is cleared.
internal sealed class IphoneOutput(string dataDirectory, string project) : IIphoneOutput
{
    const string PythonVersion = "3.12.16";
    readonly string runtime = Path.Combine(dataDirectory, "iphone-py312-v1");
    Process? session;
    Task<string>? sessionErrors;
    bool prepared;
    public bool Connected => session is not null;
    public Action<string>? Progress { get; set; }

    static ProcessStartInfo StartInfo(string file, params string[] arguments)
    {
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    static void Terminate(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
    }

    static string Detail(string error)
    {
        var value = error.Trim();
        return value.Length > 700 ? value[^700..] : value;
    }

    string Fingerprint() => PythonVersion + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(project, "uv.lock"))));

    public bool IsPrepared()
    {
        try
        {
            var marker = Path.Combine(runtime, ".routelab-ready");
            if (!File.Exists(marker) || File.ReadAllText(marker) != Fingerprint() ||
                !File.Exists(Path.Combine(runtime, "Scripts", "python.exe")) ||
                !File.Exists(Path.Combine(runtime, "Lib", "site-packages", "pymobiledevice3", "usbmux.py"))) return false;
            var home = File.ReadLines(Path.Combine(runtime, "pyvenv.cfg"))
                .FirstOrDefault(line => line.StartsWith("home = ", StringComparison.Ordinal));
            return home is not null && File.Exists(Path.Combine(home["home = ".Length..], "python.exe"));
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public async Task Prepare(CancellationToken token)
    {
        if (prepared || IsPrepared()) { prepared = true; return; }
        Progress?.Invoke("正在准备 Python 和 iPhone 通信库…");
        var uv = await IphoneAssets.GetUv(dataDirectory, token);
        var info = StartInfo(uv, "sync", "--project", project, "--frozen", "--managed-python", "--python", PythonVersion, "--no-dev", "--system-certs", "--no-progress");
        info.Environment["UV_PROJECT_ENVIRONMENT"] = runtime;
        info.Environment["UV_PYTHON_INSTALL_DIR"] = Path.Combine(dataDirectory, "iphone-python");
        using var process = Process.Start(info) ?? throw new IOException("无法启动 iPhone 组件安装。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        using var registration = timeout.Token.Register(() => Terminate(process));
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("iPhone 连接组件准备超时。请检查网络后重试。");
        }
        await output;
        var detail = await errors;
        if (process.ExitCode != 0) throw new IOException("iPhone 组件准备失败。请检查网络后重试。 " + Detail(detail));
        File.WriteAllText(Path.Combine(runtime, ".routelab-ready"), Fingerprint());
        prepared = true;
    }

    Process Launch(params string[] args)
    {
        var python = Path.Combine(runtime, "Scripts", "python.exe");
        var info = StartInfo(python, ["-I", "-B", "-u", Path.Combine(project, "bridge.py"), .. args]);
        // The selected phone must be attached to this Windows host.
        info.Environment.Remove("USBMUXD_SOCKET_ADDRESS");
        info.Environment.Remove("PYMOBILEDEVICE3_USBMUX");
        return Process.Start(info) ?? throw new IOException("无法启动 iPhone USB 连接。");
    }

    async Task<JsonElement> Read(Process process, Task<string> errors, string expected, TimeSpan timeout, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            while (await process.StandardOutput.ReadLineAsync(deadline.Token) is { } line)
            {
                using var doc = JsonDocument.Parse(line);
                var reply = doc.RootElement;
                var kind = reply.GetProperty("kind").GetString();
                if (kind == expected) return reply.Clone();
                if (kind == "status") { Progress?.Invoke(reply.GetProperty("message").GetString()!); continue; }
                if (kind == "error") throw new IOException(reply.GetProperty("message").GetString());
                throw new IOException("iPhone 连接组件返回了意外响应。");
            }
            throw new IOException("iPhone 连接已结束。 " + Detail(await errors.WaitAsync(deadline.Token)));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("iPhone 连接超时。请检查数据线、手机解锁和信任状态，然后重试。");
        }
    }

    public async Task<string[]> Devices(CancellationToken token)
    {
        await Prepare(token);
        using var process = Launch("list");
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            var reply = await Read(process, errors, "devices", TimeSpan.FromSeconds(15), token);
            return reply.GetProperty("devices").Deserialize<string[]>() ?? [];
        }
        finally { Terminate(process); }
    }

    public async Task<IphoneModel> Open(string serial, CancellationToken token)
    {
        if (Connected) throw new InvalidOperationException("请先停止当前 iPhone 输出。");
        if (string.IsNullOrWhiteSpace(serial)) throw new ArgumentException("请先检测并选择 USB 设备。");
        await Prepare(token);
        session = Launch("session", serial);
        sessionErrors = session.StandardError.ReadToEndAsync();
        try
        {
            var ready = await Read(session, sessionErrors, "ready", TimeSpan.FromMinutes(10), token);
            return new(ready.GetProperty("name").GetString() ?? "iPhone",
                ready.GetProperty("code").GetString() ?? "",
                ready.GetProperty("version").GetString() ?? "");
        }
        catch { Dispose(); throw; }
    }

    async Task Command(object message, string expected)
    {
        var process = session ?? throw new IOException("iPhone 未连接。");
        try
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message));
            await process.StandardInput.FlushAsync();
            await Read(process, sessionErrors!, expected, TimeSpan.FromSeconds(15), CancellationToken.None);
        }
        catch
        {
            // EOF lets the bridge attempt its own clear after a failed set.
            try { process.StandardInput.Close(); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception) { }
            Dispose();
            throw;
        }
    }

    public Task Send(Position p) => Command(new { op = "set", lat = p.Latitude, lon = p.Longitude }, "sent");
    public Task Restore() => Command(new { op = "restore" }, "cleared");
    public Task Ping() => Command(new { op = "ping" }, "alive");

    public async Task Clear()
    {
        try
        {
            await Command(new { op = "clear" }, "cleared");
            // Leave the tunnel alive while DVT finishes forwarding the clear and closes.
            await session!.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12));
            if (session.ExitCode != 0) throw new IOException("USB 会话未正常结束，请在 iPhone 地图中核对位置。");
        }
        finally { Dispose(); }
    }

    public void Dispose()
    {
        if (session is null) return;
        Terminate(session);
        session.Dispose();
        session = null;
        sessionErrors = null;
    }
}
