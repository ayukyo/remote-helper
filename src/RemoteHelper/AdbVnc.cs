using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace RemoteHelper;

/// <summary>RK 设备连接过程中的用户可见错误（USB/ADB 状态、端口转发或内置远程桌面服务）。</summary>
internal sealed class AdbVncException : Exception
{
    public int Status { get; }
    public string Code { get; }

    public AdbVncException(int status, string code, string message) : base(message)
    {
        Status = status;
        Code = code;
    }
}

internal sealed record AdbCommandResult(int ExitCode, string StdOut, string StdErr);

/// <summary>
/// 一次 RK / USB ADB 远程会话：持有 adb forward 与远程桌面窗口的关闭入口。
/// 预览画面在 WebView 内通过进程内消息桥接读取 adb forward，不开启本机监听端口。
/// 窗口关闭或应用退出时统一释放，避免留下本机端口转发。
/// </summary>
internal sealed class AdbVncSession : IDisposable
{
    private readonly AdbVncConnector _owner;
    private int _disposed;

    public string Serial { get; }
    public int DevicePort { get; }
    public int LocalPort { get; }
    public string Alias { get; }
    public string Language { get; }
    public string ViewerUrl { get; }
    public string Command { get; }
    internal string AdbPath { get; }
    public Action? CloseViewer { get; set; }

    internal AdbVncSession(AdbVncConnector owner, string adbPath, string serial, int devicePort, int localPort,
        string alias, string language, string viewerUrl, string command)
    {
        _owner = owner;
        AdbPath = adbPath;
        Serial = serial;
        DevicePort = devicePort;
        LocalPort = localPort;
        Alias = alias;
        Language = language;
        ViewerUrl = viewerUrl;
        Command = command;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Action? close = CloseViewer;
        CloseViewer = null;
        try { close?.Invoke(); }
        catch (Exception ex) { _owner.Log("VNC viewer close pointer failed: " + ex.GetType().Name + ": " + ex.Message); }
        _owner.RemoveForward(this);
        _owner.Forget(this);
    }
}

/// <summary>
/// 使用随 EXE 内嵌的 ADB 工具按 USB 序列号连接 RK 设备：校验 get-state → forward tcp:0 → 启动进程内 VNC 远程桌面。
/// 不依赖系统 PATH，也不要求目标电脑预装 ADB 或 VNC 客户端。
/// </summary>
internal sealed class AdbVncConnector : IDisposable
{
    private const string AdbVersion = "37.0.1";
    private static readonly string[] AdbFiles = { "adb.exe", "AdbWinApi.dll", "AdbWinUsbApi.dll" };

    private readonly string _dataDir;
    private readonly string? _adbPathOverride;
    private readonly Func<string, IReadOnlyList<string>, int, AdbCommandResult> _runner;
    private readonly Func<string, IReadOnlyList<string>, int, byte[]>? _binaryRunner;
    private readonly object _gate = new();
    private readonly List<AdbVncSession> _sessions = new();
    private bool _disposed;

    public Action<string> Log { get; set; } = _ => { };
    public Action<AdbVncSession> ViewerOpener { get; set; } =
        _ => throw new AdbVncException(503, "VNC_VIEWER_FAILED", "内置 VNC 远程桌面窗口当前不可用，请重启 Remote Helper 后重试。");

    public AdbVncConnector(string dataDir, string? adbPathOverride = null,
        Func<string, IReadOnlyList<string>, int, AdbCommandResult>? runner = null,
        Func<string, IReadOnlyList<string>, int, byte[]>? binaryRunner = null)
    {
        _dataDir = dataDir;
        _adbPathOverride = adbPathOverride;
        _runner = runner ?? RunProcess;
        _binaryRunner = binaryRunner;
    }

    /// <summary>读取已选中 USB 序列号的设备帧缓冲，不在本机落盘或开启端口。</summary>
    public byte[] CaptureScreen(string serial)
    {
        lock (_gate)
        {
            if (_disposed) throw new AdbVncException(503, "ADB_UNAVAILABLE", "Remote Helper 正在退出，无法获取设备屏幕。");
            string adb = ResolveAdb();
            AdbCommandResult state = Execute(adb, new[] { "-s", serial, "get-state" }, 15000, "读取 ADB 设备状态");
            if (state.ExitCode != 0 || FirstLine(state.StdOut) != "device")
                throw ClassifyStateFailure(serial, FirstLine(state.StdErr + "\n" + state.StdOut));
            string[] args = { "-s", serial, "exec-out", "screencap", "-p" };
            byte[] bytes;
            try { bytes = (_binaryRunner ?? RunBinaryProcess)(adb, args, 30000); }
            catch (AdbVncException) { throw; }
            catch { throw new AdbVncException(502, "ADB_SCREENSHOT_FAILED", "无法读取 RK 设备屏幕，请检查 USB 连接后重试。"); }
            if (bytes.Length < 24 || bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4e || bytes[3] != 0x47)
                throw new AdbVncException(502, "ADB_SCREENSHOT_FAILED", "RK 设备返回的截图数据无效，请确认设备已解锁且屏幕可用后重试。");
            return bytes;
        }
    }

    /// <summary>请求已选中 USB 序列号的 RK 设备重启；调用方必须事先获得用户确认。</summary>
    public void Reboot(string serial)
    {
        lock (_gate)
        {
            if (_disposed) throw new AdbVncException(503, "ADB_UNAVAILABLE", "Remote Helper 正在退出，无法重启设备。");
            string adb = ResolveAdb();
            AdbCommandResult state = Execute(adb, new[] { "-s", serial, "get-state" }, 15000, "读取 ADB 设备状态");
            if (state.ExitCode != 0 || FirstLine(state.StdOut) != "device")
                throw ClassifyStateFailure(serial, FirstLine(state.StdErr + "\n" + state.StdOut));
            AdbCommandResult result = Execute(adb, new[] { "-s", serial, "reboot" }, 15000, "发送重启请求");
            if (result.ExitCode != 0)
                throw new AdbVncException(502, "ADB_REBOOT_FAILED", "RK 设备未接受重启请求，请确认 USB 连接后重试。");
        }
    }

    internal AdbCommandResult DiscoveryExecute(IReadOnlyList<string> args, int timeoutMs, string action)
    {
        lock (_gate)
        {
            if (_disposed) throw new AdbVncException(503, "ADB_UNAVAILABLE", "Remote Helper 正在退出，无法扫描 USB 设备。");
            return Execute(ResolveAdb(), args, timeoutMs, action);
        }
    }

    /// <summary>低频在线检测：只读取 ADB 状态，不创建转发、不连接 VNC。</summary>
    public string ProbeState(string serial)
    {
        lock (_gate)
        {
            if (_disposed) return "unknown";
            try
            {
                AdbCommandResult state = Execute(ResolveAdb(), new[] { "-s", serial, "get-state" }, 1500, "读取在线状态");
                if (state.ExitCode == 0 && FirstLine(state.StdOut) == "device") return "online";
                string detail = (state.StdErr + "\n" + state.StdOut).ToLowerInvariant();
                if (detail.Contains("unauthorized", StringComparison.Ordinal)) return "unauthorized";
                if (detail.Contains("offline", StringComparison.Ordinal) || detail.Contains("not found", StringComparison.Ordinal) ||
                    detail.Contains("no devices", StringComparison.Ordinal)) return "offline";
                return "unknown";
            }
            catch { return "unknown"; }
        }
    }

    public string Connect(string serial, int devicePort, string alias, string language)
    {
        lock (_gate)
        {
            if (_disposed) throw new AdbVncException(503, "VNC_VIEWER_FAILED", "Remote Helper 正在退出，请重新打开后再连接。");
            Log($"ADB-VNC connect serial={serial} devicePort={devicePort}");
            string adb = ResolveAdb();

            AdbCommandResult state = Execute(adb, new[] { "-s", serial, "get-state" }, 15000, "读取 ADB 设备状态");
            string stateText = FirstLine(state.StdOut);
            if (state.ExitCode != 0 || stateText != "device")
            {
                string detail = FirstLine(state.StdErr + "\n" + state.StdOut);
                Log($"ADB-VNC get-state failed serial={serial} rc={state.ExitCode} detail={detail}");
                throw ClassifyStateFailure(serial, detail);
            }

            int localPort = CreateForward(adb, serial, devicePort);
            bool handedToSession = false;
            bool forwardCleaned = false;
            try
            {
                string query = "alias=" + Uri.EscapeDataString(alias) +
                               "&serial=" + Uri.EscapeDataString(serial) +
                               "&lang=" + Uri.EscapeDataString(language);
                string viewerUrl = $"https://{VncViewerForm.VirtualHost}/viewer.html?{query}";
                string command = $"ADB {serial} → VNC tcp:{devicePort}";
                var session = new AdbVncSession(this, adb, serial, devicePort, localPort, alias, language, viewerUrl, command);
                _sessions.Add(session);
                try
                {
                    ViewerOpener(session);
                    handedToSession = true;
                    Log($"ADB-VNC session ready serial={serial} localPort={localPort} devicePort={devicePort}");
                    return command;
                }
                catch (Exception ex)
                {
                    _sessions.Remove(session);
                    session.Dispose();
                    forwardCleaned = true;
                    if (ex is AdbVncException) throw;
                    Log($"ADB-VNC viewer open failed: {ex.GetType().Name}: {ex.Message}");
                    throw new AdbVncException(500, "VNC_VIEWER_FAILED", "内置 VNC 远程桌面窗口启动失败：" + ex.Message);
                }
            }
            catch (AdbVncException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log($"ADB-VNC start failed: {ex.GetType().Name}: {ex.Message}");
                throw new AdbVncException(500, "VNC_START_FAILED", "本机 VNC 远程桌面桥接启动失败：" + ex.Message);
            }
            finally
            {
                if (!handedToSession)
                {
                    // 会话没有接管窗口（窗口启动失败）：移除本次转发。
                    if (!forwardCleaned) RemoveForwardCore(adb, serial, localPort, 6000);
                }
            }
        }
    }

    private string ResolveAdb()
    {
        if (!string.IsNullOrWhiteSpace(_adbPathOverride)) return _adbPathOverride;
        string env = Environment.GetEnvironmentVariable("REMOTE_HELPER_ADB") ?? string.Empty;
        if (env.Length > 0) return env.Trim();
        try
        {
            string dir = Path.Combine(_dataDir, "tools", "adb", AdbVersion);
            Directory.CreateDirectory(dir);
            foreach (string name in AdbFiles)
            {
                byte[] payload = EmbeddedAssets.ReadBundledAdbFile(name);
                string target = Path.Combine(dir, name);
                bool upToDate = false;
                try
                {
                    var info = new FileInfo(target);
                    upToDate = info.Exists && info.Length == payload.Length;
                }
                catch { /* re-extract below */ }
                if (upToDate) continue;
                string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temp, payload);
                File.Move(temp, target, true);
            }
            return Path.Combine(dir, "adb.exe");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log($"ADB-VNC extract bundled adb failed: {ex.GetType().Name}: {ex.Message}");
            throw new AdbVncException(500, "ADB_UNAVAILABLE", "无法释放内置 ADB 工具（" + ex.Message + "）。请确认数据目录可写，或设置 REMOTE_HELPER_ADB 指向 adb.exe。");
        }
    }

    private AdbCommandResult Execute(string adb, IReadOnlyList<string> args, int timeoutMs, string action)
    {
        try
        {
            return _runner(adb, args, timeoutMs);
        }
        catch (AdbVncException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log($"ADB-VNC {action} failed: {ex.GetType().Name}: {ex.Message}");
            throw new AdbVncException(500, "ADB_UNAVAILABLE", $"内置 ADB 工具无法运行（{ex.Message}）。请确认系统允许执行本程序释放的 adb.exe 与配套 DLL。");
        }
    }

    private static AdbVncException ClassifyStateFailure(string serial, string detail)
    {
        string lower = detail.ToLowerInvariant();
        if (lower.Contains("unauthorized", StringComparison.Ordinal))
        {
            return new AdbVncException(409, "ADB_UNAUTHORIZED",
                $"ADB 设备 {serial} 尚未授权 USB 调试。请在 RK 设备上允许此电脑的 USB 调试，然后重试。");
        }
        if (lower.Contains("offline", StringComparison.Ordinal))
        {
            return new AdbVncException(409, "ADB_OFFLINE",
                $"ADB 设备 {serial} 当前离线（offline）。请重新插拔 USB 线或重启设备后重试。");
        }
        if (lower.Contains("not found", StringComparison.Ordinal) || lower.Contains("no devices", StringComparison.Ordinal) ||
            (lower.Contains("device", StringComparison.Ordinal) && lower.Contains("not", StringComparison.Ordinal)))
        {
            return new AdbVncException(404, "ADB_DEVICE_NOT_FOUND",
                $"没有找到 ADB 设备 {serial}。请确认设备已通过 USB 连接、USB 调试已开启，并且设备标识与 adb devices 列出的序列号完全一致。");
        }
        string suffix = detail.Length > 0 ? detail : "adb 未返回状态";
        return new AdbVncException(502, "ADB_DEVICE_UNAVAILABLE",
            $"无法通过 USB ADB 连接设备 {serial}（{suffix}）。请检查 USB 连接、USB 调试授权和设备运行状态。");
    }

    private int CreateForward(string adb, string serial, int devicePort)
    {
        AdbCommandResult result;
        try
        {
            result = Execute(adb, new[]
            {
                "-s", serial, "forward", "tcp:0", "tcp:" + devicePort.ToString(CultureInfo.InvariantCulture),
            }, 10000, "创建 USB 端口转发");
        }
        catch (AdbVncException ex) when (ex.Code == "ADB_TIMEOUT")
        {
            throw new AdbVncException(504, "ADB_FORWARD_FAILED",
                $"为设备 {serial} 创建 USB 端口转发超时。请确认设备仍在线，然后重试。");
        }
        string text = FirstLine(result.StdOut);
        if (result.ExitCode != 0 ||
            !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int localPort) ||
            localPort <= 0 || localPort > 65535)
        {
            string detail = FirstLine(result.StdErr + " " + result.StdOut);
            Log($"ADB-VNC forward failed serial={serial} rc={result.ExitCode} detail={detail}");
            return ReportForwardFailure(serial, devicePort, detail);
        }
        return localPort;
    }

    private static int ReportForwardFailure(string serial, int devicePort, string detail)
    {
        string suffix = detail.Length > 0 ? detail : "adb 未返回本机端口";
        throw new AdbVncException(502, "ADB_FORWARD_FAILED",
            $"无法为设备 {serial} 创建 USB 端口转发（目标 tcp:{devicePort}）：{suffix}。请确认设备上的 Weston VNC 正在监听该端口。");
    }

    internal void RemoveForward(AdbVncSession session)
    {
        RemoveForwardCore(session.AdbPath, session.Serial, session.LocalPort, 8000);
    }

    private void RemoveForwardCore(string adb, string serial, int localPort, int timeoutMs)
    {
        try
        {
            AdbCommandResult result = _runner(adb, new[]
            {
                "-s", serial, "forward", "--remove", "tcp:" + localPort.ToString(CultureInfo.InvariantCulture),
            }, timeoutMs);
            string detail = result.ExitCode == 0 ? string.Empty : " detail=" + FirstLine(result.StdErr + " " + result.StdOut);
            Log($"ADB-VNC forward removed serial={serial} localPort={localPort} rc={result.ExitCode}{detail}");
        }
        catch (Exception ex)
        {
            Log($"ADB-VNC forward removal failed serial={serial} localPort={localPort}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal void Forget(AdbVncSession session)
    {
        lock (_gate) _sessions.Remove(session);
    }

    /// <summary>关闭所有内置 VNC 窗口并释放转发；可在主窗口关闭或应用退出时重复调用。</summary>
    public void CloseAll()
    {
        List<AdbVncSession> sessions;
        lock (_gate)
        {
            sessions = _sessions.ToList();
            _sessions.Clear();
        }
        foreach (AdbVncSession session in sessions)
        {
            try { session.Dispose(); }
            catch (Exception ex) { Log("ADB-VNC session dispose failed: " + ex.GetType().Name + ": " + ex.Message); }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        CloseAll();
    }

    private static string FirstLine(string text)
    {
        foreach (string line in (text ?? string.Empty).Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.Length > 0) return trimmed;
        }
        return string.Empty;
    }

    private static AdbCommandResult RunProcess(string adb, IReadOnlyList<string> args, int timeoutMs)
    {
        var start = new ProcessStartInfo
        {
            FileName = adb,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("adb 进程未能启动。");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeoutMs))
        {
            try { process.Kill(true); } catch { /* already gone */ }
            try { process.WaitForExit(2000); } catch { /* best effort */ }
            throw new AdbVncException(504, "ADB_TIMEOUT", "ADB 命令执行超时，请检查 USB 连接后重试。");
        }
        Task.WaitAll(new Task[] { stdout, stderr }, 5000);
        return new AdbCommandResult(process.ExitCode, (stdout.Result ?? string.Empty).Trim(), (stderr.Result ?? string.Empty).Trim());
    }

    private static byte[] RunBinaryProcess(string adb, IReadOnlyList<string> args, int timeoutMs)
    {
        var start = new ProcessStartInfo
        {
            FileName = adb, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = false,
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("adb 进程未能启动。");
        using var output = new MemoryStream();
        Task copy = process.StandardOutput.BaseStream.CopyToAsync(output);
        Task<string> error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeoutMs))
        {
            try { process.Kill(true); } catch { }
            throw new AdbVncException(504, "ADB_TIMEOUT", "ADB 截图超时，请检查 USB 连接后重试。");
        }
        Task.WaitAll(new Task[] { copy, error }, 5000);
        if (process.ExitCode != 0) throw new IOException("adb screenshot failed");
        return output.ToArray();
    }
}
