using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace RemoteHelper;

internal sealed class DeviceOperationException : Exception
{
    public int Status { get; }
    public string Code { get; }
    public DeviceOperationException(int status, string code, string message) : base(message)
    {
        Status = status;
        Code = code;
    }
}

internal sealed record DeviceScreenshot(string Path, int Width, int Height, long Bytes);

/// <summary>
/// 用户明确触发的设备操作。重启与截图都只针对当前记录，不扫描或选择其他设备。
/// RDP 使用记录的 SSH 登录信息（22/TCP）；RK 使用记录的 USB 序列号。
/// </summary>
internal sealed class DeviceActions
{
    private readonly string _directory;
    private readonly AdbVncConnector _adb;
    private readonly Func<string, string, string, int, string, byte[]> _rdpScreenshot;
    private readonly Action<string, string, string> _rdpReboot;
    private readonly Action<string>? _opener;

    public DeviceActions(string dataDir, AdbVncConnector adb,
        Func<string, string, string, int, string, byte[]>? rdpScreenshot = null,
        Action<string, string, string>? rdpReboot = null,
        Action<string>? opener = null)
    {
        _directory = Path.Combine(dataDir, "screenshots");
        _adb = adb;
        _rdpScreenshot = rdpScreenshot ?? CaptureRdp;
        _rdpReboot = rdpReboot ?? RebootRdp;
        _opener = opener;
    }

    public DeviceScreenshot Screenshot(Record record, string password)
    {
        byte[] png = record.Kind == Backend.AdbVncKind
            ? _adb.CaptureScreen(record.Host)
            : _rdpScreenshot(record.Host, record.Username, password, 22, record.Alias);
        if (png.Length < 24 || png.Length > 64 * 1024 * 1024 || png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4e || png[3] != 0x47 ||
            png[12] != (byte)'I' || png[13] != (byte)'H' || png[14] != (byte)'D' || png[15] != (byte)'R')
            throw new DeviceOperationException(502, "SCREENSHOT_INVALID", "远端未返回有效的 PNG 截图，请确认设备已点亮并解锁屏幕后重试。");
        int width = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4));
        int height = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4));
        if (width <= 0 || height <= 0 || width > 32768 || height > 32768)
            throw new DeviceOperationException(502, "SCREENSHOT_INVALID", "远端返回的截图尺寸无效。");
        Directory.CreateDirectory(_directory);
        string name = "remote-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8] + ".png";
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, png);
        return new DeviceScreenshot(path, width, height, png.LongLength);
    }

    public void Reboot(Record record, string password)
    {
        if (record.Kind == Backend.AdbVncKind) { _adb.Reboot(record.Host); return; }
        _rdpReboot(record.Host, record.Username, password);
    }

    public void Open(string path, bool folder)
    {
        string root = Path.GetFullPath(_directory) + Path.DirectorySeparatorChar;
        string full = Path.GetFullPath(path);
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            throw new DeviceOperationException(404, "SCREENSHOT_NOT_FOUND", "截图文件不存在或已被移动。");
        string target = folder ? Path.GetDirectoryName(full)! : full;
        if (_opener is not null) { _opener(target); return; }
        Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
    }

    public void OpenDiagnostic(string path, bool folder)
    {
        string diagnosticDir = Path.Combine(Path.GetDirectoryName(_directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))!, "diagnostics");
        string root = Path.GetFullPath(diagnosticDir) + Path.DirectorySeparatorChar;
        string full = Path.GetFullPath(path);
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            throw new DeviceOperationException(404, "DIAGNOSTIC_NOT_FOUND", "诊断报告不存在或已被移动。");
        string target = folder ? Path.GetDirectoryName(full)! : full;
        if (_opener is not null) { _opener(target); return; }
        Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
    }

    private static SshClient Connect(string host, string username, string password)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            throw new DeviceOperationException(409, "SSH_CREDENTIALS_REQUIRED", "此 RDP 连接未保存用于 SSH 的用户名或密码。请先保存凭据；重启和远端截图需要通过 SSH 22 执行。");
        var info = new ConnectionInfo(host, 22, username, new PasswordAuthenticationMethod(username, password));
        var client = new SshClient(info);
        client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(12);
        try { client.Connect(); }
        catch (Exception ex)
        {
            client.Dispose();
            throw new DeviceOperationException(502, "SSH_OPERATION_UNAVAILABLE", ex is SocketException ? "无法通过 SSH 22 连接远端设备，请确认设备在线且已启用 SSH。" : "SSH 登录失败，请确认当前记录的用户名和密码也可用于 SSH。");
        }
        return client;
    }

    private static void RebootRdp(string host, string username, string password)
    {
        using SshClient client = Connect(host, username, password);
        using SshCommand command = client.CreateCommand(
            "if [ \"$(id -u)\" = 0 ]; then systemctl reboot; else sudo -S -p '' systemctl reboot; fi");
        command.CommandTimeout = TimeSpan.FromSeconds(20);
        try
        {
            IAsyncResult pending = command.BeginExecute();
            using (Stream input = command.CreateInputStream())
            using (var writer = new StreamWriter(input) { AutoFlush = true })
                writer.WriteLine(password);
            command.EndExecute(pending);
            if (command.ExitStatus != 0) throw new IOException("remote reboot failed");
        }
        catch (SshConnectionException)
        {
            // 重启开始时 SSH 连接可能先于命令退出码关闭；不能仅凭连接关闭宣称重启成功，
            // 因此仅把正常退出视为已接受。连接意外关闭要求用户稍后重新连接确认。
            throw new DeviceOperationException(502, "REBOOT_UNCONFIRMED", "远端连接在重启完成前关闭，无法确认重启是否生效。请稍后重新检查设备状态。");
        }
        catch (Exception ex) when (ex is not DeviceOperationException)
        {
            throw new DeviceOperationException(502, "REBOOT_FAILED", "远端设备未接受重启请求。请确认该账号拥有无需交互或可用的 sudo 系统管理权限，或先手动重启设备。");
        }
    }

    private const string ScreenshotScript =
        "export XDG_RUNTIME_DIR=/run/user/$(id -u); export DBUS_SESSION_BUS_ADDRESS=unix:path=$XDG_RUNTIME_DIR/bus; " +
        "f=$(mktemp /tmp/remote-helper-shot-XXXXXX.png); " +
        "if gdbus call --session --dest org.gnome.Shell.Screenshot --object-path /org/gnome/Shell/Screenshot --method org.gnome.Shell.Screenshot.Screenshot false \"$f\" >/dev/null 2>&1 && [ -s \"$f\" ]; then base64 -w0 \"$f\"; rc=0; " +
        "elif DISPLAY=:0 gnome-screenshot -f \"$f\" >/dev/null 2>&1 && [ -s \"$f\" ]; then base64 -w0 \"$f\"; rc=0; " +
        "elif DISPLAY=:0 import -window root \"$f\" >/dev/null 2>&1 && [ -s \"$f\" ]; then base64 -w0 \"$f\"; rc=0; else rc=1; fi; rm -f \"$f\"; exit $rc";

    private static byte[] CaptureRdp(string host, string username, string password, int _port, string _alias)
    {
        using SshClient client = Connect(host, username, password);
        using SshCommand command = client.CreateCommand(ScreenshotScript);
        command.CommandTimeout = TimeSpan.FromSeconds(30);
        try { command.Execute(); }
        catch { throw new DeviceOperationException(504, "SCREENSHOT_FAILED", "等待远端截图超时或 SSH 连接中断，请稍后重试。"); }
        if (command.ExitStatus != 0 || string.IsNullOrWhiteSpace(command.Result))
            throw new DeviceOperationException(502, "SCREENSHOT_UNSUPPORTED", "无法截取远端屏幕。需要设备 SSH 可登录、图形会话已激活并点亮解锁屏幕，且系统提供 GNOME 截图、gnome-screenshot 或 ImageMagick。");
        try { return Convert.FromBase64String(command.Result.Trim()); }
        catch (FormatException) { throw new DeviceOperationException(502, "SCREENSHOT_INVALID", "远端返回的截图编码无效，请稍后重试。"); }
    }
}
