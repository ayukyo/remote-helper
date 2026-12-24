using System.Text;

namespace RemoteHelper;

internal static class Program
{
    private static string? DataDirArg(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--data-dir" && i + 1 < args.Length) return args[i + 1];
            if (args[i].StartsWith("--data-dir=", StringComparison.Ordinal)) return args[i]["--data-dir=".Length..];
        }
        string? fromEnv = Environment.GetEnvironmentVariable("REMOTE_HELPER_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(fromEnv)) return fromEnv;
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "RemoteHelper");
    }

    [STAThread]
    private static int Main(string[] args)
    {
        using var instance = new Mutex(initiallyOwned: true, @"Local\RemoteHelper.Native.SingleInstance", out bool firstInstance);
        if (!firstInstance)
        {
            MessageBox.Show("RemoteHelper 已经在运行，请使用已打开的工作台窗口。", "Remote Helper", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        string dataDir = DataDirArg(args) ?? "";
        try
        {
            string token = HostForm.CreateToken();
            var backend = new Backend(dataDir, token);
            backend.Log("START version=" + Backend.AppVersion);
            // 旧 HTTP 版遗留的运行时令牌文件不再需要，启动时清掉，避免把临时令牌留在磁盘上。
            string staleRuntime = Path.Combine(backend.DataDir, "runtime.json");
            if (File.Exists(staleRuntime)) File.Delete(staleRuntime);
            Application.Run(new HostForm(backend, token));
            backend.AdbVnc.CloseAll();
            backend.Log("STOP");
            return 0;
        }
        catch (Exception ex)
        {
            try
            {
                string dir = Path.GetFullPath(dataDir);
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "launcher.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " FATAL " + ex.GetType().Name + ": " + ex.Message + "\r\n", new UTF8Encoding(false));
            }
            catch { }
            MessageBox.Show("Remote Helper 无法启动。\r\n\r\n" + ex.Message + "\r\n\r\n数据目录：" + dataDir, "Remote Helper", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}
