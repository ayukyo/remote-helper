using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace RemoteHelper;

/// <summary>RK 设备连接过程中的用户可见错误（USB/ADB 状态、端口转发或内置预览服务）。</summary>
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
/// 一次 RK / USB ADB 远程会话：持有本机回环 WebSocket 服务与 adb forward。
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
    internal VncLoopbackServer Server { get; }
    public Action? CloseViewer { get; set; }

    internal AdbVncSession(AdbVncConnector owner, string adbPath, string serial, int devicePort, int localPort,
        string alias, string language, string viewerUrl, string command, VncLoopbackServer server)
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
        Server = server;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Action? close = CloseViewer;
        CloseViewer = null;
        try { close?.Invoke(); }
        catch (Exception ex) { _owner.Log("VNC viewer close pointer failed: " + ex.GetType().Name + ": " + ex.Message); }
        try { Server.Dispose(); }
        catch (Exception ex) { _owner.Log("VNC loopback server dispose failed: " + ex.Message); }
        _owner.RemoveForward(this);
        _owner.Forget(this);
    }
}

/// <summary>
/// 使用随 EXE 内嵌的 ADB 工具按 USB 序列号连接 RK 设备：校验 get-state → forward tcp:0 → 启动仅本机的 VNC 预览。
/// 不依赖系统 PATH，也不要求目标电脑预装 ADB 或 VNC 客户端。
/// </summary>
internal sealed class AdbVncConnector : IDisposable
{
    private const string AdbVersion = "37.0.1";
    private static readonly string[] AdbFiles = { "adb.exe", "AdbWinApi.dll", "AdbWinUsbApi.dll" };

    private readonly string _dataDir;
    private readonly string? _adbPathOverride;
    private readonly Func<string, IReadOnlyList<string>, int, AdbCommandResult> _runner;
    private readonly object _gate = new();
    private readonly List<AdbVncSession> _sessions = new();
    private bool _disposed;

    public Action<string> Log { get; set; } = _ => { };
    public Action<AdbVncSession> ViewerOpener { get; set; } =
        _ => throw new AdbVncException(503, "VNC_VIEWER_FAILED", "内置 VNC 预览窗口当前不可用，请重启 Remote Helper 后重试。");

    public AdbVncConnector(string dataDir, string? adbPathOverride = null,
        Func<string, IReadOnlyList<string>, int, AdbCommandResult>? runner = null)
    {
        _dataDir = dataDir;
        _adbPathOverride = adbPathOverride;
        _runner = runner ?? RunProcess;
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
            VncLoopbackServer? server = null;
            bool handedToSession = false;
            bool forwardCleaned = false;
            try
            {
                server = new VncLoopbackServer(localPort, Log);
                string query = "token=" + Uri.EscapeDataString(server.Token) +
                               "&alias=" + Uri.EscapeDataString(alias) +
                               "&serial=" + Uri.EscapeDataString(serial) +
                               "&lang=" + Uri.EscapeDataString(language);
                string viewerUrl = $"http://127.0.0.1:{server.Port}/viewer.html?{query}";
                string command = $"ADB {serial} → VNC tcp:{devicePort}";
                var session = new AdbVncSession(this, adb, serial, devicePort, localPort, alias, language, viewerUrl, command, server);
                _sessions.Add(session);
                try
                {
                    ViewerOpener(session);
                    handedToSession = true;
                    Log($"ADB-VNC session ready serial={serial} localPort={localPort} devicePort={devicePort} webPort={server.Port}");
                    return command;
                }
                catch (Exception ex)
                {
                    _sessions.Remove(session);
                    session.Dispose();
                    forwardCleaned = true;
                    if (ex is AdbVncException) throw;
                    Log($"ADB-VNC viewer open failed: {ex.GetType().Name}: {ex.Message}");
                    throw new AdbVncException(500, "VNC_VIEWER_FAILED", "内置 VNC 预览窗口启动失败：" + ex.Message);
                }
            }
            catch (AdbVncException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log($"ADB-VNC start failed: {ex.GetType().Name}: {ex.Message}");
                throw new AdbVncException(500, "VNC_START_FAILED", "本机 VNC 预览服务启动失败：" + ex.Message);
            }
            finally
            {
                if (!handedToSession)
                {
                    // 会话没有接管服务（创建失败或窗口启动失败）：主动释放服务并移除本次转发。
                    try { server?.Dispose(); } catch { /* best effort */ }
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
}

/// <summary>
/// 127.0.0.1 上的临时 HTTP + WebSocket 服务：只提供内嵌的 viewer/noVNC 静态资源，
/// 并把带随机令牌的单个 WebSocket 会话桥接到 adb forward 后的本机 VNC TCP 端口。
/// </summary>
internal sealed class VncLoopbackServer : IDisposable
{
    private readonly int _vncPort;
    private readonly Action<string> _log;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _stateGate = new();
    private Bridge? _active;
    private int _disposed;

    public int Port { get; }
    public string Token { get; }

    public VncLoopbackServer(int vncPort, Action<string> log)
    {
        if (!EmbeddedAssets.HasVnc) throw new InvalidOperationException("内置 VNC 预览资源缺失。");
        _vncPort = vncPort;
        _log = log;
        Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start(32);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { if (_cts.IsCancellationRequested) break; continue; }
            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            client.NoDelay = true;
            try
            {
                NetworkStream stream = client.GetStream();
                HttpHead? head;
                using (var headTimeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
                {
                    headTimeout.CancelAfter(TimeSpan.FromSeconds(12));
                    head = await ReadHeadAsync(stream, headTimeout.Token).ConfigureAwait(false);
                }
                if (head is null) return;
                if (!string.Equals(head.Method, "GET", StringComparison.Ordinal))
                {
                    await WriteHttpAsync(stream, 405, "Method Not Allowed", "text/plain; charset=utf-8",
                        Encoding.UTF8.GetBytes("Method Not Allowed")).ConfigureAwait(false);
                    return;
                }

                string path = head.Target;
                string query = string.Empty;
                int question = path.IndexOf('?');
                if (question >= 0)
                {
                    query = path[(question + 1)..];
                    path = path[..question];
                }

                if (path == "/ws")
                {
                    await HandleWebSocketAsync(client, stream, head, query).ConfigureAwait(false);
                    return;
                }

                string relative;
                try { relative = Uri.UnescapeDataString(path.TrimStart('/')); }
                catch (UriFormatException) { relative = string.Empty; }
                if (relative.Contains("..", StringComparison.Ordinal) || relative.Contains('\\') ||
                    relative.Contains(':', StringComparison.Ordinal) ||
                    !EmbeddedAssets.TryGetVnc(relative, out byte[] payload, out string contentType))
                {
                    await WriteHttpAsync(stream, 404, "Not Found", "text/plain; charset=utf-8",
                        Encoding.UTF8.GetBytes("Not Found")).ConfigureAwait(false);
                    return;
                }
                await WriteHttpAsync(stream, 200, "OK", contentType, payload).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // Client navigated away / window closed.
            }
            catch (Exception ex)
            {
                _log("VNC loopback client error: " + ex.GetType().Name + ": " + ex.Message);
            }
        }
    }

    private async Task HandleWebSocketAsync(TcpClient client, NetworkStream stream, HttpHead head, string query)
    {
        string presented = QueryValue(query, "token");
        bool tokenOk = presented.Length == Token.Length &&
                       CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(presented), Encoding.ASCII.GetBytes(Token));
        string upgrade = head.Header("Upgrade");
        string connection = head.Header("Connection");
        string key = head.Header("Sec-WebSocket-Key");
        string version = head.Header("Sec-WebSocket-Version");
        bool upgradeOk = string.Equals(upgrade, "websocket", StringComparison.OrdinalIgnoreCase) &&
                         connection.Split(',').Any(part => string.Equals(part.Trim(), "upgrade", StringComparison.OrdinalIgnoreCase)) &&
                         !string.IsNullOrWhiteSpace(key) && version.Trim() == "13";
        string origin = head.Header("Origin");
        bool originOk = origin.Length == 0 || string.Equals(origin, $"http://127.0.0.1:{Port}", StringComparison.OrdinalIgnoreCase);
        if (!tokenOk || !originOk)
        {
            _log($"VNC websocket rejected reason={(tokenOk ? "origin" : "token")} origin={origin}");
            await WriteHttpAsync(stream, 403, "Forbidden", "text/plain; charset=utf-8",
                Encoding.UTF8.GetBytes("Forbidden")).ConfigureAwait(false);
            return;
        }
        if (!upgradeOk)
        {
            await WriteHttpAsync(stream, 400, "Bad Request", "text/plain; charset=utf-8",
                Encoding.UTF8.GetBytes("WebSocket upgrade required")).ConfigureAwait(false);
            return;
        }

        var vnc = new TcpClient();
        try
        {
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(8));
            await vnc.ConnectAsync(IPAddress.Loopback, _vncPort, connectTimeout.Token).ConfigureAwait(false);
            vnc.NoDelay = true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            try { vnc.Dispose(); } catch { /* ignore */ }
            _log($"VNC websocket bridge failed: local VNC port {_vncPort} unreachable ({ex.GetType().Name})");
            await WriteHttpAsync(stream, 502, "Bad Gateway", "text/plain; charset=utf-8",
                Encoding.UTF8.GetBytes("VNC port is not reachable")).ConfigureAwait(false);
            return;
        }

        using (vnc)
        {
            NetworkStream vncStream = vnc.GetStream();
            string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            string protocols = head.Header("Sec-WebSocket-Protocol");
            bool wantsBinary = protocols.Split(',').Any(part => string.Equals(part.Trim(), "binary", StringComparison.OrdinalIgnoreCase));
            var response = new StringBuilder();
            response.Append("HTTP/1.1 101 Switching Protocols\r\n");
            response.Append("Upgrade: websocket\r\n");
            response.Append("Connection: Upgrade\r\n");
            response.Append("Sec-WebSocket-Accept: ").Append(accept).Append("\r\n");
            if (wantsBinary) response.Append("Sec-WebSocket-Protocol: binary\r\n");
            response.Append("\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response.ToString())).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);

            var bridge = new Bridge(client, stream, vnc, vncStream);
            Bridge? previous;
            lock (_stateGate)
            {
                previous = _active;
                _active = bridge;
            }
            previous?.Close();
            _log($"VNC websocket opened loopbackPort={Port}");
            try
            {
                Task clientToVnc = PumpClientToVncAsync(bridge);
                Task vncToClient = PumpVncToClientAsync(bridge);
                Task first = await Task.WhenAny(clientToVnc, vncToClient).ConfigureAwait(false);
                if (ReferenceEquals(first, vncToClient))
                {
                    // VNC ended: let the WebSocket close frame reach the page before dropping the socket.
                    await Task.Delay(150).ConfigureAwait(false);
                }
                bridge.Close();
                await Task.WhenAny(Task.WhenAll(clientToVnc, vncToClient), Task.Delay(1500)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
            {
                bridge.Close();
            }
            finally
            {
                bridge.Close();
                lock (_stateGate)
                {
                    if (ReferenceEquals(_active, bridge)) _active = null;
                }
                _log($"VNC websocket closed loopbackPort={Port}");
            }
        }
    }

    private async Task PumpClientToVncAsync(Bridge bridge)
    {
        var message = new MemoryStream();
        var header = new byte[2];
        while (!_cts.IsCancellationRequested && bridge.Closed == 0)
        {
            if (!await ReadExactAsync(bridge.Websocket, header.AsMemory(0, 2)).ConfigureAwait(false)) return;
            bool fin = (header[0] & 0x80) != 0;
            int opcode = header[0] & 0x0F;
            bool masked = (header[1] & 0x80) != 0;
            long length = header[1] & 0x7F;
            if (length == 126)
            {
                byte[] ext = new byte[2];
                if (!await ReadExactAsync(bridge.Websocket, ext).ConfigureAwait(false)) return;
                length = BinaryPrimitives.ReadUInt16BigEndian(ext);
            }
            else if (length == 127)
            {
                byte[] ext = new byte[8];
                if (!await ReadExactAsync(bridge.Websocket, ext).ConfigureAwait(false)) return;
                ulong raw = BinaryPrimitives.ReadUInt64BigEndian(ext);
                if (raw > 8 * 1024 * 1024) return;
                length = (long)raw;
            }
            // RFC 6455: every frame sent by a client must be masked. Reject oversized messages.
            if (!masked || length > 8 * 1024 * 1024) return;
            byte[] mask = new byte[4];
            if (!await ReadExactAsync(bridge.Websocket, mask).ConfigureAwait(false)) return;
            byte[] payload = new byte[(int)length];
            if (payload.Length > 0 && !await ReadExactAsync(bridge.Websocket, payload).ConfigureAwait(false)) return;
            for (int i = 0; i < payload.Length; i++) payload[i] ^= mask[i & 3];

            switch (opcode)
            {
                case 0x8: // close
                    byte[] echo = payload.Length >= 2 ? payload[..2] : Array.Empty<byte>();
                    try { await SendFrameAsync(bridge, 0x8, echo).ConfigureAwait(false); } catch { /* peer gone */ }
                    return;
                case 0x9: // ping
                    await SendFrameAsync(bridge, 0xA, payload).ConfigureAwait(false);
                    break;
                case 0xA: // pong
                    break;
                case 0x2: // binary
                case 0x0: // continuation
                    if (opcode == 0x2) message.SetLength(0);
                    if (message.Length + payload.Length > 8 * 1024 * 1024) return;
                    message.Write(payload, 0, payload.Length);
                    if (fin)
                    {
                        if (message.Length > 0)
                        {
                            await bridge.VncStream.WriteAsync(message.GetBuffer().AsMemory(0, (int)message.Length)).ConfigureAwait(false);
                            await bridge.VncStream.FlushAsync().ConfigureAwait(false);
                        }
                        message.SetLength(0);
                    }
                    break;
                default:
                    // Text frames are not part of the VNC binary bridge.
                    return;
            }
        }
    }

    private async Task PumpVncToClientAsync(Bridge bridge)
    {
        byte[] buffer = new byte[65536];
        try
        {
            while (!_cts.IsCancellationRequested && bridge.Closed == 0)
            {
                int read = await bridge.VncStream.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false);
                if (read <= 0)
                {
                    byte[] reason = Encoding.UTF8.GetBytes("device closed");
                    byte[] closePayload = new byte[2 + reason.Length];
                    BinaryPrimitives.WriteUInt16BigEndian(closePayload, 1000);
                    reason.CopyTo(closePayload, 2);
                    try { await SendFrameAsync(bridge, 0x8, closePayload).ConfigureAwait(false); } catch { /* peer gone */ }
                    return;
                }
                await SendFrameAsync(bridge, 0x2, buffer.AsMemory(0, read)).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Client or device closed the session.
        }
    }

    private async Task SendFrameAsync(Bridge bridge, int opcode, ReadOnlyMemory<byte> payload)
    {
        await bridge.SendLock.WaitAsync(_cts.Token).ConfigureAwait(false);
        try
        {
            int length = payload.Length;
            byte[] header = length < 126 ? new byte[2] : length <= 65535 ? new byte[4] : new byte[10];
            header[0] = (byte)(0x80 | opcode);
            if (length < 126)
            {
                header[1] = (byte)length;
            }
            else if (length <= 65535)
            {
                header[1] = 126;
                BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2), (ushort)length);
            }
            else
            {
                header[1] = 127;
                BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(2), (ulong)length);
            }
            await bridge.Websocket.WriteAsync(header).ConfigureAwait(false);
            if (length > 0) await bridge.Websocket.WriteAsync(payload).ConfigureAwait(false);
            await bridge.Websocket.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            bridge.SendLock.Release();
        }
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, Memory<byte> buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer[offset..]).ConfigureAwait(false);
            if (read <= 0) return false;
            offset += read;
        }
        return true;
    }

    private static async Task<HttpHead?> ReadHeadAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var collected = new MemoryStream(1024);
        var one = new byte[1];
        while (collected.Length < 16 * 1024)
        {
            int read = await stream.ReadAsync(one.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (read <= 0) return null;
            collected.WriteByte(one[0]);
            if (collected.Length < 4) continue;
            byte[] buffer = collected.GetBuffer();
            int n = (int)collected.Length;
            if (buffer[n - 4] != '\r' || buffer[n - 3] != '\n' || buffer[n - 2] != '\r' || buffer[n - 1] != '\n') continue;
            string text = Encoding.UTF8.GetString(buffer, 0, n - 4);
            string[] lines = text.Split("\r\n", StringSplitOptions.None);
            string[] parts = lines[0].Split(' ', 3);
            if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) return null;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;
                string name = lines[i][..colon].Trim();
                string value = lines[i][(colon + 1)..].Trim();
                headers[name] = headers.TryGetValue(name, out string? existing) ? existing + ", " + value : value;
            }
            return new HttpHead(parts[0], parts[1], headers);
        }
        return null;
    }

    private static async Task WriteHttpAsync(NetworkStream stream, int status, string reason, string contentType, byte[] payload)
    {
        string head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {payload.Length}\r\n" +
                      "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
        if (payload.Length > 0) await stream.WriteAsync(payload).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    private static string QueryValue(string query, string key)
    {
        foreach (string pair in query.Split('&'))
        {
            int equals = pair.IndexOf('=');
            string name = equals >= 0 ? pair[..equals] : pair;
            if (!string.Equals(name, key, StringComparison.Ordinal)) continue;
            try { return Uri.UnescapeDataString(equals >= 0 ? pair[(equals + 1)..] : string.Empty); }
            catch (UriFormatException) { return string.Empty; }
        }
        return string.Empty;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { /* ignore */ }
        try { _listener.Stop(); } catch { /* ignore */ }
        Bridge? active;
        lock (_stateGate)
        {
            active = _active;
            _active = null;
        }
        active?.Close();
    }

    private sealed record HttpHead(string Method, string Target, IReadOnlyDictionary<string, string> Headers)
    {
        public string Header(string name) => Headers.TryGetValue(name, out string? value) ? value : string.Empty;
    }

    private sealed class Bridge
    {
        private readonly TcpClient _browser;
        private readonly TcpClient _vnc;
        private int _closed;

        public NetworkStream Websocket { get; }
        public NetworkStream VncStream { get; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public int Closed => _closed;

        public Bridge(TcpClient browser, NetworkStream websocket, TcpClient vnc, NetworkStream vncStream)
        {
            _browser = browser;
            _vnc = vnc;
            Websocket = websocket;
            VncStream = vncStream;
        }

        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            try { _browser.Close(); } catch { /* ignore */ }
            try { _vnc.Close(); } catch { /* ignore */ }
        }
    }
}
