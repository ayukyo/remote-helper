using System.Text;
using System.Text.Json;
using RemoteHelper;

/// <summary>用户主动触发的远端截图、确认重启与本机截图文件访问。</summary>
internal static class DeviceActionTests
{
    private const string Token = "native-test-token";
    private const string Host = Backend.ApiHost;
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private static void Assert(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static JsonElement Body(ApiResponse response) => JsonDocument.Parse(response.Body).RootElement;
    private static ApiResponse Req(Backend backend, string method, string path, string? body = null, string? token = Token)
        => backend.Handle(method, path, Host, null, token, body);
    private static string Add(Backend backend, string json)
    {
        ApiResponse response = Req(backend, "POST", "/api/records", json);
        Assert(response.Status == 201, "创建操作测试记录失败: " + response.Status + " " + response.Body);
        return Body(response).GetProperty("record").GetProperty("id").GetString() ?? "";
    }
    private static string NewDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "remote-helper-actions-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
    private static string Code(ApiResponse response) => Body(response).GetProperty("error").GetProperty("code").GetString() ?? "";

    public static void RunAll(Action<string, Action> run)
    {
        Console.WriteLine();
        Console.WriteLine("== 远端截图、确认重启与本地截图文件 ==");

        run("RDP 截图校验远端 PNG、保存到私有应用目录并返回内嵌预览；打开仅限截图目录", () =>
        {
            string dir = NewDir();
            string? gotHost = null, gotUser = null, gotPassword = null, gotAlias = null;
            int gotPort = 0;
            var opened = new List<string>();
            var adb = new AdbVncConnector(dir,
                runner: (_, _, _) => throw new Exception("RDP 操作不得调用 adb"));
            var actions = new DeviceActions(dir, adb,
                rdpScreenshot: (host, user, password, port, alias) =>
                {
                    gotHost = host; gotUser = user; gotPassword = password; gotPort = port; gotAlias = alias;
                    return Png.ToArray();
                },
                rdpReboot: (_, _, _) => throw new Exception("截图不得调用重启"),
                opener: opened.Add);
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), adbVnc: adb, deviceActions: actions);
            string id = Add(backend, "{\"host\":\"192.0.2.47\",\"alias\":\"测试预览终端\",\"username\":\"orbbec\",\"password\":\"Pa55word!\",\"autoPrepare\":false}");

            ApiResponse shot = Req(backend, "POST", "/api/records/" + id + "/screenshot", "{}");
            Assert(shot.Status == 200, "截图应成功: " + shot.Body);
            JsonElement result = Body(shot);
            string path = result.GetProperty("path").GetString() ?? "";
            string expectedDir = Path.Combine(dir, "screenshots");
            Assert(Path.GetDirectoryName(path) == expectedDir && Path.GetFileName(path).StartsWith("remote-", StringComparison.Ordinal) &&
                   Path.GetFileName(path).EndsWith(".png", StringComparison.Ordinal), "截图应保存到应用专属目录并生成 PNG 文件名");
            Assert(File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(Png), "本地文件应保存远端 PNG 原始字节");
            Assert(result.GetProperty("width").GetInt32() == 1 && result.GetProperty("height").GetInt32() == 1 &&
                   result.GetProperty("bytes").GetInt64() == Png.Length, "应解析真实 PNG 尺寸");
            Assert(result.GetProperty("preview").GetString() == "data:image/png;base64," + Convert.ToBase64String(Png), "小图应返回安全内嵌预览");
            Assert(gotHost == "192.0.2.47" && gotUser == "orbbec" && gotPassword == "Pa55word!" && gotPort == 22 && gotAlias == "测试预览终端",
                "RDP 截图只应使用当前记录的地址、凭据与别名");
            Assert(!shot.Body.Contains("Pa55word!", StringComparison.Ordinal) && !File.ReadAllText(backend.LogPath).Contains("Pa55word!", StringComparison.Ordinal),
                "响应与日志不得泄露密码");

            ApiResponse openFile = Req(backend, "POST", "/api/screenshots/open", JsonSerializer.Serialize(new { path, folder = false }));
            Assert(openFile.Status == 200 && opened.SequenceEqual(new[] { path }), "应允许打开已保存的截图");
            ApiResponse openFolder = Req(backend, "POST", "/api/screenshots/open", JsonSerializer.Serialize(new { path, folder = true }));
            Assert(openFolder.Status == 200 && opened.Count == 2 && opened[1] == expectedDir, "目录操作只打开保存截图的专属目录");
            ApiResponse missing = Req(backend, "POST", "/api/screenshots/open", JsonSerializer.Serialize(new { path = Path.Combine(dir, "missing.png"), folder = false }));
            Assert(missing.Status == 404 && Code(missing) == "SCREENSHOT_NOT_FOUND", "不存在的截图标为未找到");
            ApiResponse outside = Req(backend, "POST", "/api/screenshots/open", JsonSerializer.Serialize(new { path = Path.Combine(dir, "host.log"), folder = false }));
            Assert(outside.Status == 404 && Code(outside) == "SCREENSHOT_NOT_FOUND", "不得打开截图目录之外的文件");
            ApiResponse traversal = Req(backend, "POST", "/api/screenshots/open", JsonSerializer.Serialize(new { path = Path.Combine(expectedDir, "..", "host.log"), folder = false }));
            Assert(traversal.Status == 404, "不得以相对路径越过截图目录");
            Assert(opened.Count == 2, "被拒绝的路径不得触发本机打开器");
        });

        run("RDP 重启必须显式 confirmed=true，取消/字符串/未认证均不执行，成功后透传当前记录凭据", () =>
        {
            string dir = NewDir();
            string? gotHost = null, gotUser = null, gotPassword = null;
            int rebootCalls = 0;
            var adb = new AdbVncConnector(dir);
            var actions = new DeviceActions(dir, adb,
                rdpScreenshot: (_, _, _, _, _) => throw new Exception("重启不得调用截图"),
                rdpReboot: (host, user, password) => { rebootCalls++; gotHost = host; gotUser = user; gotPassword = password; });
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), adbVnc: adb, deviceActions: actions);
            string id = Add(backend, "{\"host\":\"192.0.2.47\",\"alias\":\"重启测试目标\",\"username\":\"orbbec\",\"password\":\"Pa55word!\",\"autoPrepare\":false}");
            string route = "/api/records/" + id + "/reboot";

            foreach (string? invalid in new string?[] { null, "", "{}", "{\"confirmed\":false}", "{\"confirmed\":\"true\"}", "{\"confirmed\":1}", "{\"confirmed\":null}" })
            {
                ApiResponse denied = Req(backend, "POST", route, invalid);
                Assert(denied.Status == 409 && Code(denied) == "REBOOT_CONFIRMATION_REQUIRED", "未明确确认的重启必须被后端拒绝: " + invalid);
            }
            ApiResponse unauthenticated = Req(backend, "POST", route, "{\"confirmed\":true}", null);
            Assert(unauthenticated.Status == 401 && rebootCalls == 0, "缺少应用令牌的重启不得执行");
            Assert(rebootCalls == 0, "任何被拒绝的重启请求都不能到达设备");

            ApiResponse accepted = Req(backend, "POST", route, "{\"confirmed\":true}");
            Assert(accepted.Status == 200 && Body(accepted).GetProperty("accepted").GetBoolean(), "明确确认后应接受重启请求");
            Assert(rebootCalls == 1 && gotHost == "192.0.2.47" && gotUser == "orbbec" && gotPassword == "Pa55word!",
                "仅执行一次并只对当前记录使用已保存的 SSH 登录信息");
            Assert(!accepted.Body.Contains("Pa55word!", StringComparison.Ordinal) && !File.ReadAllText(backend.LogPath).Contains("Pa55word!", StringComparison.Ordinal),
                "重启响应与日志不得泄露密码");
        });

        run("无效或超限的 RDP 图片均拒绝且不生成文件", () =>
        {
            string dir = NewDir();
            byte[] png = (byte[])Png.Clone();
            var adb = new AdbVncConnector(dir);
            var actions = new DeviceActions(dir, adb, rdpScreenshot: (_, _, _, _, _) => png, rdpReboot: (_, _, _) => { });
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), adbVnc: adb, deviceActions: actions);
            string id = Add(backend, "{\"host\":\"192.0.2.47\",\"alias\":\"截图校验\",\"username\":\"orbbec\",\"password\":\"Pa55word!\"}");
            string route = "/api/records/" + id + "/screenshot";
            byte[] notPng = { 1, 2, 3, 4, 5 };
            byte[] badChunk = (byte[])Png.Clone(); badChunk[12] = 0;
            byte[] zeroWidth = (byte[])Png.Clone(); zeroWidth[19] = 0; zeroWidth[18] = 0;
            byte[] huge = new byte[64 * 1024 * 1024 + 1]; Png.CopyTo(huge, 0);
            foreach (byte[] candidate in new[] { notPng, badChunk, zeroWidth, huge })
            {
                png = candidate;
                ApiResponse response = Req(backend, "POST", route, "{}");
                Assert(response.Status == 502 && Code(response) == "SCREENSHOT_INVALID", "非有效 PNG 或超限图片必须明确拒绝");
                Assert(!Directory.Exists(Path.Combine(dir, "screenshots")) || !Directory.EnumerateFiles(Path.Combine(dir, "screenshots")).Any(), "拒绝的图片不得写入磁盘");
            }
        });

        run("超过内嵌预览上限的合法 PNG 仍保存，但不把巨量 base64 发回界面", () =>
        {
            string dir = NewDir();
            byte[] large = new byte[6 * 1024 * 1024 + 1];
            Png.CopyTo(large, 0);
            var adb = new AdbVncConnector(dir);
            var actions = new DeviceActions(dir, adb, rdpScreenshot: (_, _, _, _, _) => large, rdpReboot: (_, _, _) => { });
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), adbVnc: adb, deviceActions: actions);
            string id = Add(backend, "{\"host\":\"192.0.2.47\",\"username\":\"orbbec\",\"password\":\"Pa55word!\"}");
            ApiResponse response = Req(backend, "POST", "/api/records/" + id + "/screenshot", "{}");
            Assert(response.Status == 200 && response.Body.Length < 1000, "大图只应返回元数据");
            JsonElement result = Body(response);
            Assert(result.GetProperty("bytes").GetInt64() == large.Length && File.ReadAllBytes(result.GetProperty("path").GetString()!).SequenceEqual(large),
                "大图仍须完整保存");
            Assert(result.TryGetProperty("preview", out JsonElement preview) && preview.ValueKind == JsonValueKind.Null, "大图不内嵌预览");
        });

        run("RK 截图只经临时 ADB 转发读取 VNC PNG 并清理转发，重启仅在确认后发送 adb reboot", () =>
        {
            string dir = NewDir();
            string serial = "0123456789ABCDEF";
            var textCalls = new List<string>();
            var capturePorts = new List<int>();
            byte[] png = Png.ToArray();
            var adb = new AdbVncConnector(dir, adbPathOverride: "fake-adb.exe",
                runner: (_, args, _) =>
                {
                    string command = string.Join(" ", args);
                    textCalls.Add(command);
                    if (command.EndsWith(" get-state", StringComparison.Ordinal)) return new AdbCommandResult(0, "device\n", "");
                    if (command.EndsWith(" forward tcp:0 tcp:5900", StringComparison.Ordinal)) return new AdbCommandResult(0, "45123\n", "");
                    if (command.EndsWith(" forward --remove tcp:45123", StringComparison.Ordinal)) return new AdbCommandResult(0, "", "");
                    if (command.EndsWith(" reboot", StringComparison.Ordinal)) return new AdbCommandResult(0, "", "");
                    throw new Exception("unexpected adb command: " + command);
                },
                vncCapture: port => { capturePorts.Add(port); return png.ToArray(); });
            var actions = new DeviceActions(dir, adb,
                rdpScreenshot: (_, _, _, _, _) => throw new Exception("RK 截图不得走 SSH"),
                rdpReboot: (_, _, _) => throw new Exception("RK 重启不得走 SSH"),
                opener: _ => { });
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), adbVnc: adb, deviceActions: actions);
            string id = Add(backend, "{\"kind\":\"adb-vnc\",\"host\":\"" + serial + "\",\"alias\":\"RK 测试盒\",\"autoPrepare\":false}");

            ApiResponse shot = Req(backend, "POST", "/api/records/" + id + "/screenshot", "{}");
            Assert(shot.Status == 200 && Body(shot).GetProperty("preview").GetString() == "data:image/png;base64," + Convert.ToBase64String(Png),
                "RK 截图应成功并返回预览");
            Assert(textCalls.SequenceEqual(new[] {
                "-s " + serial + " get-state",
                "-s " + serial + " forward tcp:0 tcp:5900",
                "-s " + serial + " forward --remove tcp:45123" }), "只核验同一序列号、临时转发并清理，不调用设备 screencap");
            Assert(capturePorts.SequenceEqual(new[] { 45123 }), "只读取同次 forward 返回的本地端口");
            string path = Body(shot).GetProperty("path").GetString() ?? "";
            Assert(File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(Png), "RK 截图应保存原始 PNG");
            string route = "/api/records/" + id + "/reboot";
            int textBefore = textCalls.Count;
            int capturesBefore = capturePorts.Count;
            ApiResponse denied = Req(backend, "POST", route, "{}");
            Assert(denied.Status == 409 && Code(denied) == "REBOOT_CONFIRMATION_REQUIRED" && textCalls.Count == textBefore && capturePorts.Count == capturesBefore,
                "未确认不得向 adb 发送任何命令");
            ApiResponse accepted = Req(backend, "POST", route, "{\"confirmed\":true}");
            Assert(accepted.Status == 200 && Body(accepted).GetProperty("accepted").GetBoolean() && capturePorts.Count == capturesBefore,
                "RK 重启确认成功且不读取截图");
            Assert(textCalls.Skip(textBefore).SequenceEqual(new[] { "-s " + serial + " get-state", "-s " + serial + " reboot" }),
                "RK 重启先核验同一序列号在线，再发送一次 reboot");

            png = new byte[] { 1, 2, 3 };
            ApiResponse invalid = Req(backend, "POST", "/api/records/" + id + "/screenshot", "{}");
            Assert(invalid.Status == 502 && Code(invalid) == "ADB_SCREENSHOT_FAILED", "RK 返回非 PNG 应稳定报截图无效");
            Assert(textCalls.Skip(textBefore + 2).SequenceEqual(new[] {
                "-s " + serial + " get-state",
                "-s " + serial + " forward tcp:0 tcp:5900",
                "-s " + serial + " forward --remove tcp:45123" }),
                "捕获返回无效数据时也必须清理本次转发，每次只使用当前串口记录");
            Assert(Directory.EnumerateFiles(Path.Combine(dir, "screenshots")).Count() == 1 && File.ReadAllBytes(path).SequenceEqual(Png),
                "无效 RK 截图不得覆盖或新增文件");
        });
    }
}
