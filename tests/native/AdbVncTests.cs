using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using RemoteHelper;

/// <summary>RK / USB ADB features: embedded tools, record contract, ADB forwarding and the loopback VNC bridge.</summary>
internal static class AdbVncTests
{
    private const string Token = "native-test-token";
    private const string Host = Backend.ApiHost;

    private static void Assert(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static JsonElement Body(ApiResponse response) => JsonDocument.Parse(response.Body).RootElement;
    private static ApiResponse Req(Backend backend, string method, string path, string? body = null)
        => backend.Handle(method, path, Host, null, Token, body);
    private static string Add(Backend backend, string json) => Id(Req(backend, "POST", "/api/records", json));
    private static string Id(ApiResponse response) => Body(response).GetProperty("record").GetProperty("id").GetString() ?? "";

    private static string NewDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "remote-helper-rk-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static JsonElement FindRecord(Backend backend, string id)
    {
        foreach (JsonElement record in Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records").EnumerateArray())
        {
            if (record.GetProperty("id").GetString() == id) return record;
        }
        throw new Exception("未找到记录 " + id);
    }

    public static void RunAll(Action<string, Action> run)
    {
        Console.WriteLine();
        Console.WriteLine("== Native RK / USB ADB VNC features ==");

        run("内嵌 noVNC 与 ADB 工具资源完整，VNC 资源只按白名单读取", () =>
        {
            Assert(EmbeddedAssets.HasBundledAdb, "HasBundledAdb 应为 true");
            byte[] adb = EmbeddedAssets.ReadBundledAdbFile("adb.exe");
            Assert(adb.Length == 8273560 && adb[0] == (byte)'M' && adb[1] == (byte)'Z', "内嵌 adb.exe 大小或 PE 头不符");
            Assert(EmbeddedAssets.ReadBundledAdbFile("AdbWinApi.dll").Length == 108184, "AdbWinApi.dll 大小不符");
            Assert(EmbeddedAssets.ReadBundledAdbFile("AdbWinUsbApi.dll").Length == 73368, "AdbWinUsbApi.dll 大小不符");

            string names = string.Join(",", typeof(EmbeddedAssets).Assembly.GetManifestResourceNames().Where(name => name.Contains("vnc", StringComparison.OrdinalIgnoreCase)));
            Assert(EmbeddedAssets.HasVnc, "HasVnc 应为 true；资源名：" + names);
            Assert(EmbeddedAssets.TryGetVnc("viewer.html", out byte[] html, out string htmlType) && htmlType.StartsWith("text/html", StringComparison.Ordinal) && Encoding.UTF8.GetString(html).Contains("viewer.js"), "viewer.html 应可读取");
            Assert(EmbeddedAssets.TryGetVnc("viewer.css", out byte[] css, out string cssType) && cssType.StartsWith("text/css", StringComparison.Ordinal) && css.Length > 1000, "viewer.css 应可读取");
            Assert(EmbeddedAssets.TryGetVnc("viewer.js", out byte[] js, out string jsType) && jsType.StartsWith("text/javascript", StringComparison.Ordinal) && Encoding.UTF8.GetString(js).Contains("/ws?token="), "viewer.js 应可读取");
            Assert(EmbeddedAssets.TryGetVnc("core/rfb.js", out byte[] rfb, out string rfbType) && rfbType.StartsWith("text/javascript", StringComparison.Ordinal) && rfb.Length > 50000, "core/rfb.js 应可读取");
            Assert(EmbeddedAssets.TryGetVnc("core/util/browser.js", out byte[] browser, out _) && browser.Length > 0, "core/util/browser.js 应可读取");
            Assert(EmbeddedAssets.TryGetVnc("vendor/pako/lib/zlib/inflate.js", out byte[] pako, out _) && pako.Length > 0, "pako inflate 应可读取");
            Assert(!EmbeddedAssets.TryGetVnc("../seed.json", out _, out _), "拒绝目录遍历");
            Assert(!EmbeddedAssets.TryGetVnc("core/../viewer.html", out _, out _), "拒绝内嵌目录遍历");
            Assert(!EmbeddedAssets.TryGetVnc("core/rfb.js.bak", out _, out _), "拒绝未知扩展名");
            Assert(!EmbeddedAssets.TryGetVnc("seed.json", out _, out _), "拒绝非 VNC 资源");
            Assert(!EmbeddedAssets.TryGetVnc("", out _, out _), "拒绝空路径");
        });

        run("RK 记录契约：kind 校验、默认 5900、无需凭据、类型不可修改", () =>
        {
            string dir = NewDir();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"));
            ApiResponse created = Req(backend, "POST", "/api/records", "{\"kind\":\"adb-vnc\",\"host\":\"0123456789ABCDEF\",\"alias\":\"RK 测试盒\"}");
            Assert(created.Status == 201, "创建 RK 记录应返回 201：" + created.Body);
            string id = Id(created);
            JsonElement record = Body(created).GetProperty("record");
            Assert(record.GetProperty("kind").GetString() == "adb-vnc", "kind 应为 adb-vnc");
            Assert(record.GetProperty("host").GetString() == "0123456789ABCDEF" && record.GetProperty("alias").GetString() == "RK 测试盒", "序列号与别名应保留");
            Assert(record.GetProperty("port").GetInt32() == 5900, "RK 默认 VNC 端口应为 5900");
            Assert(record.GetProperty("username").GetString() == "", "RK 记录不保存用户名");
            Assert(!record.GetProperty("hasPassword").GetBoolean() && !record.GetProperty("autoPrepare").GetBoolean(), "RK 记录不应有密码或自动准备");
            Assert(FindRecord(backend, id).GetProperty("kind").GetString() == "adb-vnc", "bootstrap 应公开 kind");

            ApiResponse second = Req(backend, "POST", "/api/records", "{\"kind\":\"adb-vnc\",\"host\":\"RK-CUSTOM-01\",\"port\":5901}");
            Assert(second.Status == 201 && Body(second).GetProperty("record").GetProperty("port").GetInt32() == 5901 && Body(second).GetProperty("record").GetProperty("alias").GetString() == "RK-CUSTOM-01", "自定义 RK 端口与默认别名");

            string[] invalid =
            {
                "{\"kind\":\"adb-vnc\",\"host\":\"rk1\",\"username\":\"root\"}",
                "{\"kind\":\"adb-vnc\",\"host\":\"rk1\",\"password\":\"secret\"}",
                "{\"kind\":\"adb-vnc\",\"host\":\"rk1\",\"autoPrepare\":true}",
                "{\"kind\":\"adb-vnc\",\"host\":\"\"}",
                "{\"kind\":\"adb-vnc\",\"host\":\"rk 1\"}",
                "{\"kind\":\"adb-vnc\",\"host\":\"-s\"}",
                "{\"kind\":\"adb-vnc\",\"host\":\"rk1\",\"port\":0}",
                "{\"kind\":\"adb-vnc\",\"host\":\"rk1\",\"port\":70000}",
                "{\"kind\":\"vnc\",\"host\":\"rk1\"}",
            };
            foreach (string payload in invalid)
            {
                ApiResponse bad = Req(backend, "POST", "/api/records", payload);
                Assert(bad.Status == 400 && Body(bad).GetProperty("error").GetProperty("code").GetString() == "INVALID_INPUT", "非法 RK 输入应被拒绝：" + payload + " -> " + bad.Status + " " + bad.Body);
            }
            string disk = File.ReadAllText(Path.Combine(dir, "records.json"));
            Assert(disk.Contains("adb-vnc") && disk.Contains("0123456789ABCDEF") && !disk.Contains("secret") && !disk.Contains("root"), "RK 记录落盘不含凭据且非法输入不落盘");

            ApiResponse updated = Req(backend, "PUT", "/api/records/" + id, "{\"alias\":\"RK-改\",\"group\":\"嵌入式\",\"pinned\":true}");
            Assert(updated.Status == 200, "更新 RK 别名应成功：" + updated.Body);
            JsonElement changed = Body(updated).GetProperty("record");
            Assert(changed.GetProperty("alias").GetString() == "RK-改" && changed.GetProperty("pinned").GetBoolean() && changed.GetProperty("kind").GetString() == "adb-vnc" && changed.GetProperty("port").GetInt32() == 5900, "更新保留类型与序列号");

            foreach (string payload in new[] { "{\"kind\":\"rdp\"}", "{\"username\":\"root\"}", "{\"password\":\"pw\"}", "{\"autoPrepare\":true}" })
            {
                ApiResponse bad = Req(backend, "PUT", "/api/records/" + id, payload);
                Assert(bad.Status == 400 && Body(bad).GetProperty("error").GetProperty("code").GetString() == "INVALID_INPUT", "RK 记录禁止修改类型或添加凭据/自动准备：" + payload + " -> " + bad.Status + " " + bad.Body);
            }
            JsonElement unchanged = FindRecord(backend, id);
            Assert(unchanged.GetProperty("kind").GetString() == "adb-vnc" && unchanged.GetProperty("username").GetString() == "" && !unchanged.GetProperty("hasPassword").GetBoolean() && !unchanged.GetProperty("autoPrepare").GetBoolean(), "被拒绝的更新不改变记录");

            ApiResponse rdp = Req(backend, "POST", "/api/records", "{\"host\":\"10.0.0.5\",\"alias\":\"Windows\"}");
            Assert(rdp.Status == 201 && Body(rdp).GetProperty("record").GetProperty("kind").GetString() == "rdp" && Body(rdp).GetProperty("record").GetProperty("port").GetInt32() == 3389, "RDP 缺省 kind 应为 rdp、端口 3389");
            string rdpId = Id(rdp);
            ApiResponse rdpEdit = Req(backend, "PUT", "/api/records/" + rdpId, "{\"alias\":\"Windows 2\"}");
            Assert(rdpEdit.Status == 200 && Body(rdpEdit).GetProperty("record").GetProperty("kind").GetString() == "rdp", "RDP 更新后仍为 rdp");

            string legacyDir = NewDir();
            File.WriteAllText(Path.Combine(legacyDir, "records.json"), "{\"version\":1,\"records\":[{\"id\":\"r-old\",\"alias\":\"旧电脑\",\"host\":\"10.0.0.9\",\"port\":3389,\"username\":\"u\",\"group\":\"测试\"}]}", new UTF8Encoding(false));
            var legacy = new Backend(legacyDir, Token, Path.Combine(legacyDir, "missing-seed.json"));
            JsonElement old = FindRecord(legacy, "r-old");
            Assert(old.GetProperty("kind").GetString() == "rdp" && old.GetProperty("port").GetInt32() == 3389 && old.GetProperty("host").GetString() == "10.0.0.9", "旧记录没有 kind 时按 RDP 兼容读取");
        });

        run("RK 连接：ADB 序列号校验、tcp:0 转发、错误分类、关闭释放且不泄露令牌", () =>
        {
            string dir = NewDir();
            var calls = new List<string>();
            AdbCommandResult stateResult = new(0, "device\n", "");
            AdbCommandResult forwardResult = new(0, "45123\n", "");
            var connector = new AdbVncConnector(dir, adbPathOverride: "fake-adb.exe", runner: (adb, args, timeout) =>
            {
                string joined = string.Join(" ", args);
                calls.Add(joined);
                if (args[^1] == "get-state") return stateResult;
                if (joined.Contains(" forward tcp:0 ", StringComparison.Ordinal)) return forwardResult;
                if (joined.Contains(" forward --remove ", StringComparison.Ordinal)) return new AdbCommandResult(0, "", "");
                throw new InvalidOperationException("unexpected adb call: " + joined);
            });
            AdbVncSession? opened = null;
            connector.ViewerOpener = session => { opened = session; session.CloseViewer = () => { }; };
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), adbVnc: connector);
            string id = Add(backend, "{\"kind\":\"adb-vnc\",\"host\":\"0123456789ABCDEF\",\"alias\":\"RK 测试盒\"}");

            ApiResponse connected = Req(backend, "POST", "/api/records/" + id + "/connect", "{\"lang\":\"en\"}");
            Assert(connected.Status == 200, "RK 连接应返回 200：" + connected.Status + " " + connected.Body);
            JsonElement payload = Body(connected);
            Assert(payload.GetProperty("ok").GetBoolean() && payload.GetProperty("target").GetString() == "0123456789ABCDEF", "连接响应 target 为 ADB 序列号");
            Assert(payload.GetProperty("record").GetProperty("useCount").GetInt32() == 1 && payload.GetProperty("record").GetProperty("kind").GetString() == "adb-vnc", "成功连接计数并保留 kind");
            Assert(payload.GetProperty("command").GetString()!.Contains("ADB 0123456789ABCDEF") && payload.GetProperty("command").GetString()!.Contains("VNC tcp:5900"), "command 描述 ADB 序列号与设备 VNC 端口");
            Assert(opened is not null, "应打开内置 VNC 会话");
            Assert(opened!.LocalPort == 45123 && opened.DevicePort == 5900 && opened.Serial == "0123456789ABCDEF" && opened.Alias == "RK 测试盒", "会话参数应来自转发端口与记录");
            Assert(opened.ViewerUrl.StartsWith("http://127.0.0.1:", StringComparison.Ordinal) && opened.ViewerUrl.Contains("/viewer.html?token=", StringComparison.Ordinal) && opened.ViewerUrl.Contains("lang=en", StringComparison.Ordinal) && opened.ViewerUrl.Contains("alias=", StringComparison.Ordinal) && opened.ViewerUrl.Contains("serial=0123456789ABCDEF", StringComparison.Ordinal), "ViewerUrl 应指向本机回环 viewer：" + opened.ViewerUrl);
            Assert(calls.Count == 2 && calls[0] == "-s 0123456789ABCDEF get-state" && calls[1] == "-s 0123456789ABCDEF forward tcp:0 tcp:5900", "先 get-state 再按序列号转发：" + string.Join(" | ", calls));
            string logText = File.ReadAllText(backend.LogPath);
            Assert(!logText.Contains("token=", StringComparison.Ordinal) && logText.Contains("ADB-VNC connect serial=0123456789ABCDEF"), "日志记录诊断但不得包含预览令牌");

            string viewerUrl = opened.ViewerUrl;
            Assert(!connected.Body.Contains("token=", StringComparison.Ordinal) && !connected.Body.Contains(ExtractQuery(viewerUrl, "token"), StringComparison.Ordinal), "API 响应不返回预览令牌");
            opened.Dispose();
            opened.Dispose();
            Assert(calls.Count(call => call.Contains(" forward --remove tcp:45123", StringComparison.Ordinal)) == 1, "关闭会话仅移除一次转发");
            connector.CloseAll();
            Assert(calls.Count(call => call.Contains(" forward --remove tcp:45123", StringComparison.Ordinal)) == 1, "CloseAll 不重复移除已关闭会话的转发");

            string id2 = Add(backend, "{\"kind\":\"adb-vnc\",\"host\":\"RK-FAIL-01\"}");
            opened = null;
            stateResult = new AdbCommandResult(1, "unauthorized\n", "");
            calls.Clear();
            ApiResponse unauthorized = Req(backend, "POST", "/api/records/" + id2 + "/connect", "{}");
            Assert(unauthorized.Status == 409 && ErrorCode(unauthorized) == "ADB_UNAUTHORIZED" && ErrorMessage(unauthorized).Contains("授权"), "未授权应返回 ADB_UNAUTHORIZED：" + unauthorized.Status + " " + unauthorized.Body);
            Assert(calls.Count == 1 && calls[0].EndsWith("get-state", StringComparison.Ordinal) && opened is null, "未授权时不创建转发或窗口");
            Assert(FindRecord(backend, id2).GetProperty("useCount").GetInt32() == 0, "未授权不计数");

            stateResult = new AdbCommandResult(1, "", "error: device offline");
            calls.Clear();
            ApiResponse offline = Req(backend, "POST", "/api/records/" + id2 + "/connect", "{}");
            Assert(offline.Status == 409 && ErrorCode(offline) == "ADB_OFFLINE" && ErrorMessage(offline).Contains("offline"), "离线应返回 ADB_OFFLINE：" + offline.Status + " " + offline.Body);

            stateResult = new AdbCommandResult(1, "", "adb.exe: device 'RK-FAIL-01' not found");
            calls.Clear();
            ApiResponse missing = Req(backend, "POST", "/api/records/" + id2 + "/connect", "{}");
            Assert(missing.Status == 404 && ErrorCode(missing) == "ADB_DEVICE_NOT_FOUND" && ErrorMessage(missing).Contains("RK-FAIL-01"), "不存在序列号应返回 ADB_DEVICE_NOT_FOUND：" + missing.Status + " " + missing.Body);
            Assert(calls.Count == 1 && !calls.Any(call => call.Contains("forward", StringComparison.OrdinalIgnoreCase)), "设备状态失败不尝试转发");

            stateResult = new AdbCommandResult(0, "device\n", "");
            forwardResult = new AdbCommandResult(1, "", "error: cannot bind listener: Address already in use");
            calls.Clear();
            ApiResponse forwardFailed = Req(backend, "POST", "/api/records/" + id2 + "/connect", "{}");
            Assert(forwardFailed.Status == 502 && ErrorCode(forwardFailed) == "ADB_FORWARD_FAILED" && ErrorMessage(forwardFailed).Contains("tcp:5900"), "转发失败应返回 ADB_FORWARD_FAILED：" + forwardFailed.Status + " " + forwardFailed.Body);
            Assert(opened is null && !calls.Any(call => call.Contains("forward --remove", StringComparison.Ordinal)), "转发失败不打开窗口且无需清理");

            forwardResult = new AdbCommandResult(0, "45124\n", "");
            connector.ViewerOpener = session =>
            {
                session.CloseViewer = () => { };
                throw new InvalidOperationException("viewer boom");
            };
            calls.Clear();
            ApiResponse viewerFailed = Req(backend, "POST", "/api/records/" + id2 + "/connect", "{}");
            Assert(viewerFailed.Status == 500 && ErrorCode(viewerFailed) == "VNC_VIEWER_FAILED" && ErrorMessage(viewerFailed).Contains("viewer boom"), "预览窗口启动异常应返回 VNC_VIEWER_FAILED：" + viewerFailed.Status + " " + viewerFailed.Body);
            Assert(calls.Count(call => call.Contains("forward --remove tcp:45124", StringComparison.Ordinal)) == 1, "窗口启动失败时只清理本次转发一次：" + string.Join(" | ", calls));
            Assert(FindRecord(backend, id2).GetProperty("useCount").GetInt32() == 0, "所有失败均不增加使用计数");
        });

        run("内置 ADB 按数据目录释放，并在关闭时清理 forward", () =>
        {
            string dir = NewDir();
            var seen = new List<string>();
            string? seenAdb = null;
            var connector = new AdbVncConnector(dir, runner: (adb, args, timeout) =>
            {
                seenAdb = adb;
                string joined = string.Join(" ", args);
                seen.Add(joined);
                if (args[^1] == "get-state") return new AdbCommandResult(0, "device\r\n", "");
                if (joined.Contains(" forward tcp:0 ", StringComparison.Ordinal)) return new AdbCommandResult(0, "46000\r\n", "");
                if (joined.Contains(" forward --remove ", StringComparison.Ordinal)) return new AdbCommandResult(0, "", "");
                throw new InvalidOperationException("unexpected adb call: " + joined);
            });
            connector.ViewerOpener = session => { session.CloseViewer = () => { }; };
            string command = connector.Connect("RK-SERIAL-02", 5900, "RK 二号", "zh");
            string adbDir = Path.Combine(dir, "tools", "adb", "37.0.1");
            string expectedAdb = Path.Combine(adbDir, "adb.exe");
            Assert(seenAdb == expectedAdb, "应执行释放出的内置 adb.exe：" + seenAdb);
            Assert(new FileInfo(expectedAdb).Length == 8273560 && new FileInfo(Path.Combine(adbDir, "AdbWinApi.dll")).Length == 108184 && new FileInfo(Path.Combine(adbDir, "AdbWinUsbApi.dll")).Length == 73368, "三个 ADB 文件应释放且大小正确");
            Assert(command.Contains("RK-SERIAL-02") && command.Contains("tcp:5900"), "连接命令包含序列号与端口");
            connector.CloseAll();
            Assert(seen.Count(call => call.Contains("forward --remove tcp:46000", StringComparison.Ordinal)) == 1, "CloseAll 释放一次转发");
            connector.Dispose();
            Assert(seen.Count(call => call.Contains("forward --remove tcp:46000", StringComparison.Ordinal)) == 1, "Dispose 幂等");
        });

        run("VNC 回环服务：静态白名单、令牌与 Origin 校验、WebSocket 双向桥接", () =>
        {
            Assert(EmbeddedAssets.HasVnc, "缺少内嵌 VNC 资源");
            var fakeVnc = new TcpListener(IPAddress.Loopback, 0);
            fakeVnc.Start();
            try
            {
                int vncPort = ((IPEndPoint)fakeVnc.LocalEndpoint).Port;
                using var server = new VncLoopbackServer(vncPort, _ => { });
                int port = server.Port;
                Assert(port > 0 && server.Token.Length == 48 && server.Token.All(c => Uri.IsHexDigit(c)), "服务应绑定随机回环端口并生成 48 位十六进制令牌");

                string viewer = HttpGetRaw(port, "/viewer.html");
                Assert(viewer.StartsWith("HTTP/1.1 200 OK", StringComparison.Ordinal) && viewer.Contains("Content-Type: text/html; charset=utf-8", StringComparison.Ordinal) && viewer.Contains("viewer.js") && viewer.Contains("Cache-Control: no-store"), "GET /viewer.html 应返回内嵌 HTML 与安全响应头");
                string rfb = HttpGetRaw(port, "/core/rfb.js");
                Assert(rfb.StartsWith("HTTP/1.1 200 OK", StringComparison.Ordinal) && rfb.Contains("Content-Type: text/javascript; charset=utf-8", StringComparison.Ordinal) && rfb.Length > 50000, "GET /core/rfb.js 应返回内嵌 noVNC 核心");
                string traversal = HttpGetRaw(port, "/core/%2e%2e/%2e%2e/seed.json");
                Assert(traversal.StartsWith("HTTP/1.1 404 Not Found", StringComparison.Ordinal), "编码目录遍历应返回 404：" + traversal.Split('\n')[0]);
                string missing = HttpGetRaw(port, "/core/missing.js");
                Assert(missing.StartsWith("HTTP/1.1 404 Not Found", StringComparison.Ordinal), "未知资源应返回 404");

                string wrongToken = new string('0', server.Token.Length);
                string rejectedToken = SendUpgradeAndRead(port, "/ws?token=" + wrongToken, "http://127.0.0.1:" + port);
                Assert(rejectedToken.StartsWith("HTTP/1.1 403 Forbidden", StringComparison.Ordinal), "错误令牌应返回 403：" + rejectedToken.Split('\n')[0]);
                string rejectedOrigin = SendUpgradeAndRead(port, "/ws?token=" + server.Token, "http://evil.example");
                Assert(rejectedOrigin.StartsWith("HTTP/1.1 403 Forbidden", StringComparison.Ordinal), "错误 Origin 应返回 403：" + rejectedOrigin.Split('\n')[0]);
                Assert(!fakeVnc.Pending(), "被拒绝的升级请求不应连接 VNC 端口");

                using var browser = new TcpClient();
                browser.NoDelay = true;
                browser.ReceiveTimeout = 6000;
                browser.SendTimeout = 6000;
                browser.Connect(IPAddress.Loopback, port);
                NetworkStream ws = browser.GetStream();
                string handshake = $"GET /ws?token={server.Token} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nUpgrade: websocket\r\nConnection: keep-alive, Upgrade\r\n" +
                                   "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Protocol: binary\r\n" +
                                   $"Origin: http://127.0.0.1:{port}\r\n\r\n";
                WriteAll(ws, Encoding.ASCII.GetBytes(handshake));
                string accepted = ReadHttpHead(ws);
                Assert(accepted.StartsWith("HTTP/1.1 101 Switching Protocols", StringComparison.Ordinal), "合法升级应返回 101：" + accepted.Replace("\r\n", " | "));
                Assert(accepted.Contains("Sec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=", StringComparison.OrdinalIgnoreCase), "Sec-WebSocket-Accept 计算错误");
                Assert(accepted.Contains("Sec-WebSocket-Protocol: binary", StringComparison.OrdinalIgnoreCase), "客户端请求 binary 子协议时应回选 binary");

                using TcpClient vnc = fakeVnc.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                vnc.NoDelay = true;
                vnc.ReceiveTimeout = 6000;
                vnc.SendTimeout = 6000;
                NetworkStream vncStream = vnc.GetStream();

                byte[] greeting = Encoding.ASCII.GetBytes("RFB 003.008\n");
                vncStream.Write(greeting);
                byte[] fromVnc = ReadWsFrame(ws, out int opcode);
                Assert(opcode == 0x2 && fromVnc.SequenceEqual(greeting), "VNC 问候应作为未掩码二进制 WebSocket 帧到达浏览器；opcode=" + opcode + " len=" + fromVnc.Length);

                byte[] clientResponse = Encoding.ASCII.GetBytes("RFB 003.008\n");
                SendMaskedFrame(ws, 0x2, clientResponse);
                byte[] atVnc = ReadExact(vncStream, clientResponse.Length);
                Assert(atVnc.SequenceEqual(clientResponse), "浏览器发送的二进制帧应解掩码后写入 VNC TCP");

                byte[] ping = Encoding.ASCII.GetBytes("py");
                SendMaskedFrame(ws, 0x9, ping);
                byte[] pong = ReadWsFrame(ws, out int pongOpcode);
                Assert(pongOpcode == 0xA && pong.SequenceEqual(ping), "ping 应得到同载荷 pong，opcode=" + pongOpcode);

                SendMaskedFrame(ws, 0x8, new byte[] { 0x03, 0xE8 });
                bool sawClose = false;
                try
                {
                    byte[] echo = ReadWsFrame(ws, out int closeOpcode);
                    sawClose = closeOpcode == 0x8 && echo.Length >= 2 && echo[0] == 0x03 && echo[1] == 0xE8;
                }
                catch (IOException) { /* socket may already be closed by the server */ }
                Assert(sawClose, "客户端关闭帧应得到 1000 关闭应答");
                try
                {
                    byte[] tail = new byte[1];
                    int ended = vncStream.Read(tail, 0, 1);
                    Assert(ended == 0, "关闭 WebSocket 后应同时断开 VNC TCP");
                }
                catch (IOException)
                {
                    // Reset is an acceptable way for the loopback bridge to tear down.
                }
            }
            finally
            {
                fakeVnc.Stop();
            }
        });
    }

    private static string ErrorCode(ApiResponse response) => Body(response).GetProperty("error").GetProperty("code").GetString() ?? "";
    private static string ErrorMessage(ApiResponse response) => Body(response).GetProperty("error").GetProperty("message").GetString() ?? "";

    private static string ExtractQuery(string url, string key)
    {
        Uri uri = new(url);
        foreach (string pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if ((eq >= 0 ? pair[..eq] : pair) == key) return Uri.UnescapeDataString(eq >= 0 ? pair[(eq + 1)..] : string.Empty);
        }
        return string.Empty;
    }

    private static void WriteAll(NetworkStream stream, byte[] bytes)
    {
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }

    private static byte[] ReadExact(NetworkStream stream, int count)
    {
        byte[] result = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int read = stream.Read(result, offset, count - offset);
            if (read <= 0) throw new EndOfStreamException("连接提前结束（已读 " + offset + "/" + count + "）");
            offset += read;
        }
        return result;
    }

    private static string ReadHttpHead(NetworkStream stream)
    {
        var collected = new MemoryStream();
        byte[] one = new byte[1];
        while (collected.Length < 16384)
        {
            int read = stream.Read(one, 0, 1);
            if (read <= 0) break;
            collected.WriteByte(one[0]);
            byte[] buffer = collected.ToArray();
            int n = buffer.Length;
            if (n >= 4 && buffer[n - 4] == 13 && buffer[n - 3] == 10 && buffer[n - 2] == 13 && buffer[n - 1] == 10) break;
        }
        return Encoding.ASCII.GetString(collected.ToArray());
    }

    private static string HttpGetRaw(int port, string path)
    {
        using TcpClient client = new();
        client.ReceiveTimeout = 6000;
        client.SendTimeout = 6000;
        client.Connect(IPAddress.Loopback, port);
        NetworkStream stream = client.GetStream();
        WriteAll(stream, Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: close\r\n\r\n"));
        using var collected = new MemoryStream();
        byte[] buffer = new byte[8192];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) collected.Write(buffer, 0, read);
        return Encoding.UTF8.GetString(collected.ToArray());
    }

    private static string SendUpgradeAndRead(int port, string target, string origin)
    {
        using TcpClient client = new();
        client.ReceiveTimeout = 6000;
        client.SendTimeout = 6000;
        client.Connect(IPAddress.Loopback, port);
        NetworkStream stream = client.GetStream();
        string request = $"GET {target} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                         $"Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\nOrigin: {origin}\r\n\r\n";
        WriteAll(stream, Encoding.ASCII.GetBytes(request));
        using var collected = new MemoryStream();
        byte[] buffer = new byte[4096];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) collected.Write(buffer, 0, read);
        return Encoding.UTF8.GetString(collected.ToArray());
    }

    private static byte[] ReadWsFrame(NetworkStream stream, out int opcode)
    {
        byte[] header = ReadExact(stream, 2);
        Assert((header[0] & 0x80) != 0, "服务器 WebSocket 帧应设置 FIN");
        opcode = header[0] & 0x0F;
        Assert((header[1] & 0x80) == 0, "服务器 WebSocket 帧不应掩码");
        long length = header[1] & 0x7F;
        if (length == 126)
        {
            byte[] ext = ReadExact(stream, 2);
            length = (ext[0] << 8) | ext[1];
        }
        else if (length == 127)
        {
            byte[] ext = ReadExact(stream, 8);
            length = 0;
            foreach (byte b in ext) length = (length << 8) | b;
        }
        Assert(length >= 0 && length <= 1024 * 1024, "服务端帧长度异常：" + length);
        return ReadExact(stream, (int)length);
    }

    private static void SendMaskedFrame(NetworkStream stream, int opcode, byte[] payload)
    {
        byte[] mask = { 0x12, 0x34, 0x56, 0x78 };
        using var frame = new MemoryStream();
        frame.WriteByte((byte)(0x80 | opcode));
        if (payload.Length < 126)
        {
            frame.WriteByte((byte)(0x80 | payload.Length));
        }
        else
        {
            frame.WriteByte(0x80 | 126);
            frame.WriteByte((byte)(payload.Length >> 8));
            frame.WriteByte((byte)(payload.Length & 0xFF));
        }
        frame.Write(mask, 0, 4);
        byte[] masked = new byte[payload.Length];
        for (int i = 0; i < payload.Length; i++) masked[i] = (byte)(payload[i] ^ mask[i & 3]);
        frame.Write(masked, 0, masked.Length);
        WriteAll(stream, frame.ToArray());
    }
}
