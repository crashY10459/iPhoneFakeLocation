using System.Reflection;
using System.Text;

namespace RouteLab;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var smokeIndex = Array.IndexOf(args, "--smoke-test");
        var smoke = smokeIndex >= 0 && args.Length > smokeIndex + 1 ? Path.GetFullPath(args[smokeIndex + 1]) : null;
        var data = smoke ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RouteLab");
        try
        {
            Directory.CreateDirectory(data);
            using var iphone = smoke is null ? new IphoneOutput(data, IphoneAssets.Extract(data)) : null;
            if (iphone is not null && !StartupSetup.Ensure(data, iphone)) return;
            var assembly = Assembly.GetExecutingAssembly();
            var assets = Path.Combine(data, "assets", assembly.GetName().Version!.ToString(3));
            Directory.CreateDirectory(assets);
            const string prefix = "RouteLab.wwwroot.";
            foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal)))
            {
                using var input = assembly.GetManifestResourceStream(name)!;
                using var output = File.Create(Path.Combine(assets, name[prefix.Length..]));
                input.CopyTo(output);
            }
            Application.Run(new MainForm(data, assets, smoke, iphone));
        }
        catch (Exception ex)
        {
            if (smoke is not null)
            {
                File.WriteAllText(Path.Combine(smoke, "error.txt"), ex.ToString(), Encoding.UTF8);
                Environment.ExitCode = 1;
            }
            else MessageBox.Show("程序无法启动：\n" + ex.Message, "轨迹实验室", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

}
