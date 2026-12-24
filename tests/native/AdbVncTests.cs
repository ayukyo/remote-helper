using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using RemoteHelper;

/// <summary>RK / USB ADB features: embedded tools, record contract, ADB forwarding and the in-process VNC bridge.</summary>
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
            Assert(EmbeddedAssets.TryGetVnc("viewer.js", out byte[] js, out string jsType), "viewer.js 应可读取");
            string viewerJs = Encoding.UTF8.GetString(js);
            Assert(jsType.StartsWith("text/javascript", StringComparison.Ordinal) && viewerJs.Contains("window.chrome.webview", StringComparison.Ordinal) &&
                   viewerJs.Contains("new BridgeChannel()", StringComparison.Ordinal) && viewerJs.Contains("/ws?token=", StringComparison.Ordinal),
                   "viewer.js 应同时支持 WebView2 进程内桥接与 Linux 回环 WebSocket 回退");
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
            Assert(opened.ViewerUrl.StartsWith("https://" + VncViewerForm.VirtualHost + "/viewer.html?", StringComparison.Ordinal) && !opened.ViewerUrl.Contains("127.0.0.1", StringComparison.Ordinal) &&
                   !opened.ViewerUrl.Contains("token=", StringComparison.Ordinal) && opened.ViewerUrl.Contains("lang=en", StringComparison.Ordinal) &&
                   opened.ViewerUrl.Contains("alias=", StringComparison.Ordinal) && opened.ViewerUrl.Contains("serial=0123456789ABCDEF", StringComparison.Ordinal),
                   "ViewerUrl 应指向进程内虚拟 HTTPS 源且不带回环地址/令牌：" + opened.ViewerUrl);
            Assert(calls.Count == 2 && calls[0] == "-s 0123456789ABCDEF get-state" && calls[1] == "-s 0123456789ABCDEF forward tcp:0 tcp:5900", "先 get-state 再按序列号转发：" + string.Join(" | ", calls));
            string logText = File.ReadAllText(backend.LogPath);
            Assert(!logText.Contains("token=", StringComparison.Ordinal) && logText.Contains("ADB-VNC connect serial=0123456789ABCDEF") && logText.Contains("ADB-VNC session ready serial=0123456789ABCDEF localPort=45123 devicePort=5900"), "日志记录诊断但不含旧回环/令牌信息");

            Assert(!connected.Body.Contains("token=", StringComparison.Ordinal) && !connected.Body.Contains("127.0.0.1", StringComparison.Ordinal), "API 响应不返回回环地址或预览令牌");
            Assert(typeof(AdbVncConnector).Assembly.GetType("RemoteHelper.VncLoopbackServer") is null, "Windows 侧不应再保留自建回环监听服务");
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

        run("进程内 VNC 桥接：双向字节保序、远端关闭上报 clean、释放幂等", () =>
        {
            Assert(EmbeddedAssets.HasVnc, "缺少内嵌 VNC 资源");
            var toVnc = new Pipe();
            var toViewer = new Pipe();
            var log = new List<string>();
            var opened = new ManualResetEventSlim(false);
            var received = new ConcurrentQueue<byte[]>();
            var closed = new TaskCompletionSource<(bool Clean, string Reason)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bridge = new VncBridge(
                _ => Task.FromResult<Stream>(new DuplexPipeStream(toViewer.Reader, toVnc.Writer)),
                message => { lock (log) log.Add(message); });
            bridge.Opened = () => opened.Set();
            bridge.DataReceived = chunk => received.Enqueue(chunk);
            bridge.Closed = (clean, reason) => closed.TrySetResult((clean, reason));
            bridge.Start();
            Assert(opened.Wait(3000), "桥接连接建立后应触发 Opened");

            byte[] greeting = Encoding.ASCII.GetBytes("RFB 003.008\n");
            toViewer.Writer.Write(greeting);
            toViewer.Writer.FlushAsync().AsTask().GetAwaiter().GetResult();
            Assert(SpinWait.SpinUntil(() => received.Sum(chunk => chunk.Length) >= greeting.Length, 5000), "应收到 VNC 问候");
            byte[] firstSeen = Drain(received);
            Assert(firstSeen.SequenceEqual(greeting), "VNC → 页面方向字节应原样到达：" + Encoding.ASCII.GetString(firstSeen));

            // 页面 → VNC：连续多次 Send 必须按调用顺序写入，不能因并发写而乱序。
            var outbound = new List<byte[]>();
            var random = new Random(20261224);
            for (int i = 0; i < 200; i += 1)
            {
                byte[] part = new byte[1 + random.Next(2048)];
                random.NextBytes(part);
                outbound.Add(part);
                Assert(bridge.Send(part), "Send 应入队成功");
            }
            byte[] expectedOutbound = outbound.SelectMany(part => part).ToArray();
            byte[] actualOutbound = ReadPipeExact(toVnc.Reader, expectedOutbound.Length);
            Assert(actualOutbound.SequenceEqual(expectedOutbound), "页面 → VNC 方向字节应与 Send 顺序逐字节一致");

            // VNC → 页面：大于单个读缓冲的随机载荷应分块到达并完整拼回。
            byte[] big = new byte[512 * 1024 + 13];
            random.NextBytes(big);
            toViewer.Writer.Write(big);
            toViewer.Writer.FlushAsync().AsTask().GetAwaiter().GetResult();
            Assert(SpinWait.SpinUntil(() => received.Sum(chunk => chunk.Length) >= big.Length, 8000), "大载荷应全部到达页面桥接");
            byte[] actualInbound = Drain(received);
            Assert(actualInbound.SequenceEqual(big), "VNC → 页面方向 512KB 随机载荷应逐字节一致");

            toViewer.Writer.Complete();
            Assert(closed.Task.Wait(5000), "远端关闭后桥接应上报 Closed");
            Assert(closed.Task.Result.Clean && closed.Task.Result.Reason == "", "远端正常断开应作为 clean 关闭：" + closed.Task.Result.Reason);
            Assert(!bridge.Send(new byte[] { 0x01 }), "关闭后的 Send 应返回 false");
            bridge.DisposeAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            bridge.DisposeAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Assert(!log.Any(message => message.Contains("error", StringComparison.OrdinalIgnoreCase)), "正常往返不应记录错误：" + string.Join(" | ", log));
        });

        run("进程内 VNC 桥接：连接失败原因、连接中可取消、主动关闭只上报一次 clean", () =>
        {
            var messages = new List<string>();
            var errors = new List<string>();
            var closed = new TaskCompletionSource<(bool Clean, string Reason)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var refused = new VncBridge(
                _ => Task.FromException<Stream>(new SocketException((int)SocketError.ConnectionRefused)),
                message => { lock (messages) messages.Add(message); });
            refused.ErrorOccurred = message => { lock (errors) errors.Add(message); };
            refused.Closed = (clean, reason) => closed.TrySetResult((clean, reason));
            refused.Start();
            Assert(closed.Task.Wait(5000), "连接被拒绝时应结束并上报 Closed");
            Assert(!closed.Task.Result.Clean && closed.Task.Result.Reason.Contains("adb", StringComparison.OrdinalIgnoreCase), "连接被拒绝应作为非 clean 关闭并给出可读原因：" + closed.Task.Result.Reason);
            Assert(errors.Count == 1 && errors[0] == closed.Task.Result.Reason, "ErrorOccurred 应给出同一条用户可读原因");
            Assert(messages.Any(message => message.StartsWith("VNC bridge error: SocketException", StringComparison.Ordinal)), "日志应记录异常类型");
            Assert(!refused.Send(new byte[] { 1, 2, 3 }), "关闭后的 Send 应返回 false");
            refused.DisposeAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();

            // 连接一直挂起（模拟 adb forward 尚未就绪）时，DisposeAsync 应能取消并结束，而不是等待完整超时。
            var connectEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hangingClosed = new TaskCompletionSource<(bool Clean, string Reason)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hangingErrors = new List<string>();
            var hanging = new VncBridge(async cancellationToken =>
            {
                connectEntered.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                return Stream.Null;
            }, _ => { });
            hanging.ErrorOccurred = message => { lock (hangingErrors) hangingErrors.Add(message); };
            hanging.Closed = (clean, reason) => hangingClosed.TrySetResult((clean, reason));
            hanging.Start();
            Assert(connectEntered.Task.Wait(5000), "桥接应开始连接");
            hanging.DisposeAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Assert(hangingClosed.Task.Wait(2000) && hangingClosed.Task.Result.Clean, "排队连接期间主动关闭应取消并视为 clean");
            Assert(hangingErrors.Count == 0, "主动关闭不应报告错误：" + string.Join(" | ", hangingErrors));

            // 未 Start 直接释放也必须安全且幂等。
            var neverStarted = new VncBridge(_ => Task.FromException<Stream>(new SocketException((int)SocketError.ConnectionRefused)), _ => { });
            neverStarted.DisposeAsync().WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();

            var input = new Pipe();
            var output = new Pipe();
            var opened = new ManualResetEventSlim(false);
            int closedCount = 0;
            var activeClosed = new TaskCompletionSource<(bool Clean, string Reason)>(TaskCreationOptions.RunContinuationsAsynchronously);
            DuplexPipeStream? activeStream = null;
            var bridge = new VncBridge(
                _ => Task.FromResult<Stream>(activeStream = new DuplexPipeStream(input.Reader, output.Writer)),
                _ => { });
            bridge.Opened = () => opened.Set();
            bridge.Closed = (clean, reason) =>
            {
                Interlocked.Increment(ref closedCount);
                activeClosed.TrySetResult((clean, reason));
            };
            bridge.Start();
            Assert(opened.Wait(5000), "桥接应建立连接");
            bridge.DisposeAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Assert(activeClosed.Task.Wait(2000) && activeClosed.Task.Result.Clean && activeClosed.Task.Result.Reason == "", "主动关闭应上报 clean");
            Thread.Sleep(100);
            Assert(closedCount == 1, "Closed 只应触发一次，实际 " + closedCount);
            Assert(!bridge.Send(new byte[] { 0 }), "关闭后 Send 应拒绝入队");
            bridge.DisposeAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Assert(closedCount == 1, "重复 DisposeAsync 不应再次上报 Closed");
            Assert(activeStream is { Disposed: true }, "主动关闭应释放到底层连接的流");
        });
    }

    /// <summary>测试用双工内存流：读自 input，写到 output，不依赖本机监听端口。</summary>
    private sealed class DuplexPipeStream : Stream
    {
        private readonly PipeReader _input;
        private readonly PipeWriter _output;
        private int _disposed;

        public DuplexPipeStream(PipeReader input, PipeWriter output)
        {
            _input = input;
            _output = output;
        }

        public bool Disposed => Volatile.Read(ref _disposed) != 0;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => _output.FlushAsync().AsTask().GetAwaiter().GetResult();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadResult result = await _input.ReadAsync(cancellationToken).ConfigureAwait(false);
            ReadOnlySequence<byte> sequence = result.Buffer;
            int take = (int)Math.Min(buffer.Length, sequence.Length);
            sequence.Slice(0, take).CopyTo(buffer.Span);
            _input.AdvanceTo(sequence.GetPosition(take));
            return take;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _output.Write(buffer.Span);
            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _output.Complete();
                _input.Complete();
            }
            base.Dispose(disposing);
        }
    }

    private static byte[] ReadPipeExact(PipeReader reader, int count)
    {
        byte[] result = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            ReadResult read = reader.ReadAsync().AsTask().GetAwaiter().GetResult();
            ReadOnlySequence<byte> buffer = read.Buffer;
            int take = 0;
            foreach (ReadOnlyMemory<byte> segment in buffer)
            {
                int n = Math.Min(segment.Length, count - offset);
                segment.Span.Slice(0, n).CopyTo(result.AsSpan(offset));
                offset += n;
                take += n;
                if (offset >= count) break;
            }
            reader.AdvanceTo(buffer.GetPosition(take));
            if (read.IsCompleted && offset < count) throw new EndOfStreamException("桥接流提前结束（已读 " + offset + "/" + count + "）");
        }
        return result;
    }

    private static string ErrorCode(ApiResponse response) => Body(response).GetProperty("error").GetProperty("code").GetString() ?? "";
    private static string ErrorMessage(ApiResponse response) => Body(response).GetProperty("error").GetProperty("message").GetString() ?? "";

    private static byte[] Drain(ConcurrentQueue<byte[]> queue)
    {
        using var collected = new MemoryStream();
        while (queue.TryDequeue(out byte[]? chunk)) collected.Write(chunk, 0, chunk.Length);
        return collected.ToArray();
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
}
