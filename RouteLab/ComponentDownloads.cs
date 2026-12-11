using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RouteLab;

internal sealed record DownloadComponent(string Name, string FileName, Uri Url, long MaxBytes,
    string? Sha256 = null, string? Publisher = null);

internal static class ComponentDownloads
{
    const int MiB = 1024 * 1024;
    static readonly HttpClient Http = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(15) });

    public static readonly DownloadComponent WebView = new("WebView2", "MicrosoftEdgeWebview2Setup.exe",
        new("https://go.microsoft.com/fwlink/p/?LinkId=2124703"), 10 * MiB, Publisher: "Microsoft Corporation");
    public static readonly DownloadComponent Apple = new("Apple 移动设备支持", "iTunes64Setup-12.13.12.3.exe",
        new("https://secure-appldnld.apple.com/itunes12/142-28289-20261026-6acff6c8-72eb-4045-84eb-fd35239ac645/iTunes64Setup.exe"),
        250 * MiB, "221A24203F6182B7DC0E18055B1E9338A0C3C992C7FEFE6B3BE0460CAF29DB4D", "Apple Inc.");
    public static readonly DownloadComponent Uv = new("uv", "uv-0.13.8-py3-none-win_amd64.whl",
        new("https://files.pythonhosted.org/packages/6a/1d/d813afac1a7cbe3eeeca8709b47bdcd5e5189d08364b8d7a9f693082f0f1/uv-0.13.8-py3-none-win_amd64.whl"),
        25 * MiB, "CFBC13020A64CDF2F116D2936824C38EDBF41E5C07F1EA291BAF02E31EBF3ED0");

    public static async Task<string> Get(DownloadComponent component, string cache, CancellationToken token,
        IProgress<int>? progress = null, string? bundled = null)
    {
        if (bundled is not null && await Verify(component, bundled, token)) return bundled;
        var target = Path.Combine(cache, component.FileName);
        if (await Verify(component, target, token)) return target;

        Directory.CreateDirectory(cache);
        var temporary = Path.Combine(cache, Guid.NewGuid().ToString("N") + Path.GetExtension(component.FileName));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromHours(1));
        try
        {
            await Download(component, temporary, progress, deadline.Token);
            if (!await Verify(component, temporary, deadline.Token))
                throw new IOException(component.Name + " 的下载文件校验失败。");
            File.Move(temporary, target, true);
            return target;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException(component.Name + " 下载超时。");
        }
        finally { File.Delete(temporary); }
    }

    static async Task Download(DownloadComponent component, string path, IProgress<int>? progress, CancellationToken token)
    {
        using var response = await Http.GetAsync(component.Url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
            throw new IOException("组件下载要求使用 HTTPS。");
        var size = response.Content.Headers.ContentLength;
        if (size is { } knownSize && (knownSize <= 0 || knownSize > component.MaxBytes))
            throw new IOException("组件下载大小超出预期。");

        await using var source = await response.Content.ReadAsStreamAsync(token);
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        var buffer = new byte[65536];
        long total = 0;
        var lastPercent = -1;
        while (await source.ReadAsync(buffer, token) is var count && count > 0)
        {
            total += count;
            if (total > component.MaxBytes) throw new IOException("组件下载大小超出预期。");
            await file.WriteAsync(buffer.AsMemory(0, count), token);
            if (size is not > 0) continue;
            var percent = (int)(100 * total / size.Value);
            if (percent == lastPercent) continue;
            lastPercent = percent;
            progress?.Report(percent);
        }
        if (total == 0 || (size is { } expected && total != expected))
            throw new IOException("组件下载未完成。");
    }

    public static async Task<bool> Verify(DownloadComponent component, string path, CancellationToken token)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length <= 0 || file.Length > component.MaxBytes) return false;
        if (component.Sha256 is { } expected && !await HasHash(path, expected, token)) return false;
        return component.Publisher is not { } publisher ||
            await Task.Run(() => Authenticode.IsTrusted(path, publisher), token);
    }

    public static async Task<bool> HasHash(string path, string expected, CancellationToken token)
    {
        if (!File.Exists(path)) return false;
        await using var input = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(input, token)).Equals(expected, StringComparison.OrdinalIgnoreCase);
    }
}

internal static class Authenticode
{
    static readonly Guid VerifyPublisher = new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");

    public static bool IsTrusted(string path, string publisher)
    {
        var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Path = path };
        var filePointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        Marshal.StructureToPtr(file, filePointer, false);
        var trust = new TrustData
        {
            Size = (uint)Marshal.SizeOf<TrustData>(), UiChoice = 2, UnionChoice = 1, File = filePointer,
            StateAction = 1
        };
        var action = VerifyPublisher;
        try
        {
            if (WinVerifyTrust(new IntPtr(-1), ref action, ref trust) != 0) return false;
            var provider = WTHelperProvDataFromStateData(trust.State);
            if (provider == IntPtr.Zero) return false;
            var chain = WTHelperGetProvSignerFromChain(provider, 0, false, 0);
            if (chain == IntPtr.Zero) return false;
            var certificate = WTHelperGetProvCertFromChain(chain, 0);
            if (certificate == IntPtr.Zero) return false;
            var info = Marshal.PtrToStructure<ProviderCertificate>(certificate);
            if (info.Context == IntPtr.Zero) return false;
            var context = Marshal.PtrToStructure<CertContext>(info.Context);
            var encoded = new byte[context.Length];
            Marshal.Copy(context.Encoded, encoded, 0, encoded.Length);
            using var signer = X509CertificateLoader.LoadCertificate(encoded);
            return signer.GetNameInfo(X509NameType.SimpleName, false).Equals(publisher, StringComparison.Ordinal);
        }
        catch (CryptographicException) { return false; }
        finally
        {
            trust.StateAction = 2; // Release the state returned by the verification call.
            WinVerifyTrust(new IntPtr(-1), ref action, ref trust);
            Marshal.DestroyStructure<TrustFile>(filePointer);
            Marshal.FreeHGlobal(filePointer);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct TrustFile
    {
        public uint Size;
        [MarshalAs(UnmanagedType.LPWStr)] public string Path;
        public IntPtr Handle, Subject;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct TrustData
    {
        public uint Size;
        public IntPtr PolicyData, ClientData;
        public uint UiChoice, RevocationChecks, UnionChoice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr State, Url;
        public uint ProviderFlags, UiContext;
        public IntPtr SignatureSettings;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProviderCertificate
    {
        public uint Size;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct CertContext
    {
        public uint Encoding;
        public IntPtr Encoded;
        public int Length;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr data, uint signer, [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterSignerIndex);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint certificate);
}
