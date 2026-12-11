using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using System.Diagnostics;

namespace RouteLab;

internal sealed class StartupSetup : Form
{
    sealed class InstallerRow(DownloadComponent component, Func<bool> isInstalled, string? bundled = null)
    {
        public DownloadComponent Component { get; } = component;
        public Func<bool> IsInstalled { get; } = isInstalled;
        public string? Bundled { get; } = bundled;
        public Label State { get; } = StatusLabel();
        public Button Install { get; } = new() { Text = "打开安装程序", AutoSize = true, Enabled = false, Anchor = AnchorStyles.Right };
        public string? InstallerPath { get; set; }
        public bool Installing { get; set; }
    }

    readonly InstallerRow webView = new(ComponentDownloads.WebView, HasWebView,
        Path.Combine(AppContext.BaseDirectory, "Runtime", ComponentDownloads.WebView.FileName));
    readonly InstallerRow apple = new(ComponentDownloads.Apple, HasAppleSupport);
    readonly Label iphoneState = StatusLabel();
    readonly Button retry = new() { AutoSize = true, Text = "重新检查", Enabled = false };
    readonly Button enter = new() { AutoSize = true, Text = "进入地图", Enabled = false };
    readonly Button exit = new() { AutoSize = true, Text = "退出" };
    readonly CancellationTokenSource lifetime = new();
    readonly string cache;
    readonly IphoneOutput iphone;
    Task preparation = Task.CompletedTask;
    bool closing, openMap;

    public static bool Ensure(string data, IphoneOutput iphone)
    {
        if (HasWebView() && HasAppleSupport() && iphone.IsPrepared()) return true;
        using var setup = new StartupSetup(data, iphone);
        setup.ShowDialog();
        return setup.openMap;
    }

    StartupSetup(string data, IphoneOutput iphone)
    {
        this.iphone = iphone;
        cache = Path.Combine(data, "installers");
        Text = "轨迹实验室 · 启动检查";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ClientSize = new(680, 285);
        AutoScaleMode = AutoScaleMode.Font;

        var layout = new TableLayoutPanel
        {
            ColumnCount = 3, RowCount = 5, Dock = DockStyle.Fill, Padding = new(16, 14, 16, 14)
        };
        layout.ColumnStyles.Add(new(SizeType.Absolute, 170));
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new(SizeType.Absolute, 125));
        layout.RowStyles.Add(new(SizeType.Absolute, 50));
        for (var row = 1; row <= 3; row++) layout.RowStyles.Add(new(SizeType.Percent, 100f / 3));
        layout.RowStyles.Add(new(SizeType.Absolute, 42));

        var tip = new Label
        {
            Text = "缺少的组件会自动下载。WebView2 和 Apple 安装程序需要你确认后打开。",
            Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft
        };
        layout.Controls.Add(tip, 0, 0);
        layout.SetColumnSpan(tip, 3);
        AddRow(layout, 1, "WebView2 地图运行环境", webView.State, webView.Install);
        AddRow(layout, 2, "Apple 移动设备驱动", apple.State, apple.Install);
        AddRow(layout, 3, "Python 和 iPhone 通信库", iphoneState);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false
        };
        buttons.Controls.AddRange([exit, enter, retry]);
        layout.Controls.Add(buttons, 0, 4);
        layout.SetColumnSpan(buttons, 3);
        Controls.Add(layout);

        Shown += (_, _) => StartCheck();
        retry.Click += (_, _) => StartCheck();
        webView.Install.Click += async (_, _) => await OpenInstaller(webView);
        apple.Install.Click += async (_, _) => await OpenInstaller(apple);
        exit.Click += (_, _) => Close();
        enter.Click += (_, _) =>
        {
            openMap = HasWebView();
            if (openMap) Close();
        };
        FormClosing += async (_, args) =>
        {
            if (preparation.IsCompleted) { lifetime.Cancel(); return; }
            args.Cancel = true;
            if (closing) return;
            closing = true;
            lifetime.Cancel();
            enter.Enabled = retry.Enabled = exit.Enabled = false;
            await preparation;
            Close();
        };
    }

    static Label StatusLabel() => new()
    {
        Text = "等待检查…", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true
    };

    static void AddRow(TableLayoutPanel layout, int row, string name, Label status, Button? action = null)
    {
        layout.Controls.Add(new Label { Text = name, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, row);
        layout.Controls.Add(status, 1, row);
        if (action is not null) layout.Controls.Add(action, 2, row);
        else layout.SetColumnSpan(status, 2);
    }

    void StartCheck()
    {
        if (!preparation.IsCompleted) return;
        retry.Enabled = false;
        enter.Enabled = HasWebView();
        preparation = PrepareMissing();
    }

    async Task PrepareMissing()
    {
        await Task.WhenAll(PrepareInstaller(webView), PrepareInstaller(apple), PrepareIphone());
        if (lifetime.IsCancellationRequested) return;
        enter.Enabled = HasWebView();
        retry.Enabled = true;
        if (enter.Enabled && HasAppleSupport() && iphone.IsPrepared())
        {
            openMap = true;
            // Let the current preparation task return before closing the dialog.
            BeginInvoke(Close);
        }
    }

    async Task PrepareInstaller(InstallerRow row)
    {
        if (row.Installing) return;
        row.Install.Enabled = false;
        try
        {
            if (row.IsInstalled())
            {
                row.State.Text = "已安装";
                return;
            }
            row.InstallerPath = null;
            row.State.Text = "正在获取安装程序…";
            var progress = new Progress<int>(percent =>
            {
                if (!lifetime.IsCancellationRequested && row.InstallerPath is null)
                    row.State.Text = $"正在下载… {percent}%";
            });
            row.InstallerPath = await ComponentDownloads.Get(row.Component, cache, lifetime.Token, progress, row.Bundled);
            if (lifetime.IsCancellationRequested) return;
            row.State.Text = row == apple ? "iTunes 安装包已就绪，内含 Apple 驱动" : "安装程序已就绪";
            row.Install.Enabled = true;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { row.State.Text = "获取失败，可重新检查。\n" + ex.Message; }
    }

    async Task PrepareIphone()
    {
        try
        {
            iphone.Progress = message => iphoneState.Text = message;
            await iphone.Prepare(lifetime.Token);
            iphoneState.Text = "已就绪";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { iphoneState.Text = "准备失败，可重新检查。\n" + ex.Message; }
        finally { iphone.Progress = null; }
    }

    async Task OpenInstaller(InstallerRow row)
    {
        if (row.InstallerPath is not { } path || row.Installing) return;
        var token = lifetime.Token;
        row.Installing = true;
        row.Install.Enabled = false;
        try
        {
            if (row.IsInstalled()) { row.State.Text = "已安装"; return; }
            if (!await ComponentDownloads.Verify(row.Component, path, token))
                throw new IOException("安装程序校验失败，请重新检查。");
            token.ThrowIfCancellationRequested();
            using var installer = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })
                ?? throw new IOException("无法打开安装程序。");
            row.State.Text = "请在安装窗口完成安装…";
            await installer.WaitForExitAsync(token);
            row.State.Text = row.IsInstalled() ? "已安装" : "尚未检测到安装完成。安装后可重新检查。";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { row.State.Text = "无法完成安装。\n" + ex.Message; }
        finally
        {
            row.Installing = false;
            if (!lifetime.IsCancellationRequested)
            {
                enter.Enabled = HasWebView();
                row.Install.Enabled = !row.IsInstalled();
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) lifetime.Dispose();
        base.Dispose(disposing);
    }

    static bool HasWebView()
    {
        try { return !string.IsNullOrWhiteSpace(CoreWebView2Environment.GetAvailableBrowserVersionString()); }
        catch (WebView2RuntimeNotFoundException) { return false; }
    }

    static bool HasAppleSupport()
    {
        using var service = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Apple Mobile Device Service");
        return service?.GetValue("ImagePath") is string { Length: > 0 };
    }
}
