namespace RouteLab;

internal sealed record PhoneStatus(string State, string Detail = "", IphoneModel? Model = null);

internal sealed class PhoneMonitor(IIphoneOutput output, Func<bool?> usbPresent) : IDisposable
{
    readonly HashSet<string> modified = new(StringComparer.Ordinal);
    Task work = Task.CompletedTask;
    CancellationTokenSource? opening;
    string[] devices = [];
    string? serial, preferred;
    bool? present, lastPresent;
    bool stopping;
    double probeAt, commandAt, presenceAt, presenceChangedAt, time;

    public PhoneStatus Status { get; private set; } = new("disconnected");
    public SimState? Sent { get; private set; }
    public IReadOnlyList<string> Devices => devices;
    public string? SelectedDevice => serial ?? preferred;
    public bool HasUnrestoredPosition => modified.Count > 0;
    public Action? Changed { get; set; }
    public Action? LostConnection { get; set; }

    public void Choose(string device)
    {
        if (!devices.Contains(device)) return;
        preferred = device;
        if (!output.Connected) opening?.Cancel();
        probeAt = commandAt = 0;
    }

    public void SendNow() => commandAt = 0;

    public void Tick(double now, SimState? desired)
    {
        if (stopping) return;
        time = now;
        if (now >= presenceAt)
        {
            presenceAt = now + 1;
            present = usbPresent();
            if (present != lastPresent)
            {
                probeAt = now;
                presenceChangedAt = now;
                lastPresent = present;
            }
            if (present == false && now >= presenceChangedAt + 1) opening?.Cancel();
        }
        if (work.IsCompleted) work = Update(now, desired);
    }

    async Task Update(double now, SimState? desired)
    {
        try
        {
            if (present == false)
            {
                if (serial is not null) LoseSession();
                if (devices.Length > 0) { devices = []; Changed?.Invoke(); }
                Show(new("disconnected", modified.Count > 0 ? "请重新连接已发送过位置的 iPhone，以恢复定位。" : ""));
                return;
            }

            if (!output.Connected)
            {
                if (now < probeAt) return;
                await Discover(now);
                return;
            }

            if (preferred is not null && preferred != serial)
            {
                await EndSession();
                probeAt = 0;
                return;
            }

            if (now < commandAt) return;
            if (desired?.Position is { } position)
            {
                commandAt = now + .5;
                modified.Add(serial!);
                await output.Send(position);
                Sent = desired;
            }
            else if (modified.Contains(serial!))
            {
                commandAt = now + .5;
                await output.Restore();
                modified.Remove(serial!);
                Sent = null;
            }
            else
            {
                commandAt = now + 2;
                await output.Ping();
            }
        }
        catch (OperationCanceledException) when (stopping || opening?.IsCancellationRequested == true)
        {
            if (serial is not null) LoseSession();
        }
        catch (Exception ex)
        {
            if (serial is not null) LoseSession();
            if (stopping) return;
            // Allow time for a driver restart or a phone-side trust/mode change.
            probeAt = time + 4;
            Show(present == false ? new("disconnected", ex.Message) : new("blocked", ex.Message));
        }
        finally
        {
            opening?.Dispose();
            opening = null;
        }
    }

    async Task Discover(double now)
    {
        opening = new();
        var token = opening.Token;
        output.Progress = detail => Show(new("connecting", detail));
        var found = await output.Devices(token);
        token.ThrowIfCancellationRequested();
        if (!devices.SequenceEqual(found))
        {
            devices = found;
            Changed?.Invoke();
        }
        var target = devices.Contains(preferred) ? preferred : devices.Length == 1 ? devices[0] : null;
        if (target is null)
        {
            if (devices.Length > 1)
                Show(new("select", "请选择要接收定位的 iPhone。"));
            else if (present == true)
                Show(new("cable", "Windows 检测到了 Apple 移动设备，但 USB 数据连接尚未建立。"));
            else
                Show(new("disconnected"));
            probeAt = now + 2;
            return;
        }
        if (present == false) return;

        preferred = target;
        Show(new("connecting", "正在打开 iPhone 定位服务…"));
        var model = await output.Open(target, token);
        serial = target;
        token.ThrowIfCancellationRequested();
        // A reconnected phone may still hold the last simulated point.
        if (modified.Contains(target))
        {
            await output.Restore();
            modified.Remove(target);
        }
        commandAt = 0;
        Show(new("ready", Model: model));
    }

    void Show(PhoneStatus status)
    {
        if (Status == status) return;
        Status = status;
        Changed?.Invoke();
    }

    void LoseSession()
    {
        if (Status.State == "ready") LostConnection?.Invoke();
        Sent = null;
        serial = null;
        output.Dispose();
    }

    async Task EndSession()
    {
        if (serial is null) return;
        try
        {
            if (output.Connected && modified.Contains(serial))
            {
                await output.Clear();
                modified.Remove(serial);
            }
        }
        finally { LoseSession(); }
    }

    public async Task Stop()
    {
        stopping = true;
        opening?.Cancel();
        try
        {
            await work;
            await EndSession();
            if (HasUnrestoredPosition) throw new IOException("有一台断开的 iPhone 尚未确认恢复定位。");
        }
        finally { stopping = false; probeAt = commandAt = 0; }
    }

    public void Dispose() => output.Dispose();
}
