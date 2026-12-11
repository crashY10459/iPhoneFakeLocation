using System.IO.Compression;

namespace RouteLab;

internal static class IphoneAssets
{
    const string UvHash = "03FA174894B9D0CBE08762D40D1C2C64D10E875BD56F1A1E334EE1E00D60CDBE";

    public static string Extract(string data)
    {
        var assembly = typeof(IphoneAssets).Assembly;
        var project = Path.Combine(data, "iphone-project", assembly.GetName().Version!.ToString(3));
        Directory.CreateDirectory(project);
        foreach (var name in new[] { "bridge.py", "pyproject.toml", "uv.lock" })
        {
            using var source = assembly.GetManifestResourceStream("RouteLab.iphone." + name)
                ?? throw new IOException("程序缺少连接组件 " + name);
            WriteAtomically(Path.Combine(project, name), source);
        }
        return project;
    }

    public static async Task<string> GetUv(string data, CancellationToken token)
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "Runtime", "iPhone", "uv.exe");
        if (await ComponentDownloads.HasHash(bundled, UvHash, token)) return bundled;
        var cache = Path.Combine(data, "installers");
        var uv = Path.Combine(cache, "uv-0.13.8.exe");
        if (await ComponentDownloads.HasHash(uv, UvHash, token)) return uv;

        var wheel = await ComponentDownloads.Get(ComponentDownloads.Uv, cache, token);
        using var archive = ZipFile.OpenRead(wheel);
        using var entry = archive.GetEntry("uv-0.13.8.data/scripts/uv.exe")?.Open()
            ?? throw new IOException("uv 压缩包缺少 Windows 可执行文件。");
        WriteAtomically(uv, entry);
        if (!await ComponentDownloads.HasHash(uv, UvHash, token))
            throw new IOException("uv 可执行文件校验失败。");
        return uv;
    }

    static void WriteAtomically(string path, Stream source)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var destination = File.Create(temporary)) source.CopyTo(destination);
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }
}
