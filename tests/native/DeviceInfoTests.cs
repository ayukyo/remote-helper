using System.Text.Json;
using RemoteHelper;

/// <summary>只读设备信息：固定输入、双通道回退、主机身份校验与敏感信息边界。</summary>
internal static class DeviceInfoTests
{
    private const string Token = "native-test-token";
    private static readonly string Sample = string.Join("\n",
        "hostname=orin-nx-47", "os=Ubuntu 22.04.4 LTS", "kernel=5.15.148-tegra", "arch=aarch64",
        "l4t=35.6.0", "model=Jetson Orin NX 16GB", "board=OrinNX; OrinNX; unknown", "cpu_cores=8",
        "cpu_model=ARMv8 Processor rev 1 (v8l)", "mem_kb=16384000", "disk_total_kb=119000000",
        "disk_used_kb=47600000", "uptime_sec=90061", "ip=192.0.2.47", "serial=SHOULD_NOT_SURFACE", "probe=ok");

    private static void Assert(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static JsonElement Body(ApiResponse response) => JsonDocument.Parse(response.Body).RootElement;
    private static string Section(DeviceInfoReport report, string id) => JsonSerializer.Serialize(report.Sections.Find(x => x.Id == id));

    public static void RunAll(Action<string, Action> run)
    {
        Console.WriteLine();
        Console.WriteLine("== 只读设备信息 ==");

        run("设备信息：RDP 使用 SSH 22、传递已保存凭据并以固定探针解析允许字段", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "rh-device-info-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string? gotHost = null, gotUser = null, gotPassword = null, gotPin = null;
            int gotPort = 0, adbCalls = 0;
            var adb = new AdbVncConnector(dir, runner: (_, _, _) => { adbCalls++; return new AdbCommandResult(0, "", ""); });
            var collector = new DeviceInfoCollector(adb, sshProbe: (host, port, user, password, pin, accept, _) =>
            {
                gotHost = host; gotPort = port; gotUser = user; gotPassword = password; gotPin = pin;
                return Sample;
            });
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing.json"), adbVnc: adb, deviceInfo: collector);
            ApiResponse added = backend.Handle("POST", "/api/records", Backend.ApiHost, null, Token,
                "{\"host\":\"192.0.2.47\",\"alias\":\"测试终端\",\"username\":\"orbbec\",\"password\":\"Pa55word!\",\"autoPrepare\":false}");
            Assert(added.Status == 201, added.Body);
            string id = Body(added).GetProperty("record").GetProperty("id").GetString() ?? "";
            ApiResponse response = backend.Handle("POST", "/api/records/" + id + "/device-info", Backend.ApiHost, null, Token, "{}");
            Assert(response.Status == 200, response.Body);
            Assert(gotHost == "192.0.2.47" && gotPort == 22 && gotUser == "orbbec" && gotPassword == "Pa55word!" && gotPin == "",
                "应连接 RDP 主机的 SSH 22 并使用保存的用户名与密码");
            Assert(adbCalls == 0, "SSH 成功不得调用 ADB");
            JsonElement info = Body(response).GetProperty("info");
            Assert(info.GetProperty("transport").GetString() == "SSH", "通道应为 SSH");
            Assert(info.GetProperty("sections").EnumerateArray().Select(s => s.GetProperty("id").GetString()).SequenceEqual(
                new[] { "identity", "system", "hardware", "network", "connection" }), "应返回五个固定分组");
            string json = info.GetRawText();
            Assert(json.Contains("Jetson Orin NX 16GB", StringComparison.Ordinal) && !json.Contains("unknown", StringComparison.Ordinal) &&
                   !json.Contains("SHOULD_NOT_SURFACE", StringComparison.Ordinal), "只展示已清洗的允许字段");
            Assert(json.Contains("8 × ARMv8", StringComparison.Ordinal) && json.Contains("1d 01:01:01", StringComparison.Ordinal) &&
                   json.Contains("45.4 / 113.5 GiB (40%)", StringComparison.Ordinal) && json.Contains("192.0.2.47:22", StringComparison.Ordinal),
                "应格式化处理器、运行时间、容量和 SSH 目标");
            Assert(!response.Body.Contains("Pa55word!", StringComparison.Ordinal) && !File.ReadAllText(backend.LogPath).Contains("Pa55word!", StringComparison.Ordinal),
                "响应与日志不得泄露密码");
        });

        run("设备信息：RK USB ADB 固定序列号读取，不依赖 SSH 或保存密码", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "rh-device-info-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            IReadOnlyList<string>? args = null;
            int timeout = 0;
            var adb = new AdbVncConnector(dir, runner: (_, a, t) => { args = a; timeout = t; return new AdbCommandResult(0, Sample, ""); });
            var collector = new DeviceInfoCollector(adb, sshProbe: (_, _, _, _, _, _, _) => throw new Exception("RK 不应尝试 SSH"));
            var record = new Record { Id = "rk", Kind = Backend.AdbVncKind, Host = "0123456789ABCDEF", Port = 5900 };
            DeviceInfoReport report = collector.Collect(record, null, _ => false);
            Assert(report.Transport == "ADB" && report.Warnings.Count == 0, "应通过 ADB 无警告读出");
            Assert(args is { Count: 4 } && args[0] == "-s" && args[1] == record.Host && args[2] == "shell" &&
                   args[3].Contains("base64 -d | sh", StringComparison.Ordinal) && timeout == 25000, "只允许固定 ADB shell 与25秒上限");
            Assert(Section(report, "connection").Contains("ADB", StringComparison.Ordinal) &&
                   Section(report, "identity").Contains("Jetson Orin NX 16GB", StringComparison.Ordinal), "应返回真实报告");
        });

        run("设备信息：RDP 缺密码或 SSH 失败只回退同地址 :5555，结果带明确警告", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "rh-device-info-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string? serial = null;
            var adb = new AdbVncConnector(dir, runner: (_, a, _) => { serial = a[1]; return new AdbCommandResult(0, Sample, ""); });
            var collector = new DeviceInfoCollector(adb, sshProbe: (_, _, _, _, _, _, _) => throw new DeviceInfoException(502, "SSH_READ_FAILED", "模拟失败"));
            var record = new Record { Id = "rdp", Kind = Backend.RdpKind, Host = "192.0.2.47", Port = 3389, Username = "orbbec" };
            DeviceInfoReport report = collector.Collect(record, null, _ => false);
            Assert(serial == "192.0.2.47:5555" && report.Transport == "ADB", "只能回退同一主机的 5555");
            Assert(report.Warnings.SequenceEqual(new[] { "SSH_CREDENTIALS_MISSING" }), "缺密码应标记只读回退原因");
            var failing = new DeviceInfoCollector(adb, sshProbe: (_, _, _, _, _, _, _) => throw new DeviceInfoException(502, "SSH_READ_FAILED", "模拟失败"));
            record = new Record { Id = "rdp2", Kind = Backend.RdpKind, Host = "192.0.2.47", Port = 3389, Username = "orbbec" };
            DeviceInfoReport second = failing.Collect(record, "not-saved", _ => false);
            Assert(second.Warnings.SequenceEqual(new[] { "SSH_READ_FAILED" }), "SSH 失败应标记原因");
        });

        run("设备信息：主机密钥变化明确拒绝且不向 ADB 回退，探针不完整或进程失败不伪造数据", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "rh-device-info-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            int adbCalls = 0;
            var adb = new AdbVncConnector(dir, runner: (_, _, _) => { adbCalls++; return new AdbCommandResult(0, Sample, ""); });
            var collector = new DeviceInfoCollector(adb, sshProbe: (_, _, _, _, _, _, _) =>
                throw new DeviceInfoException(409, "DEVICE_INFO_HOST_KEY_CHANGED", "设备 SSH 主机密钥发生变化，已拒绝读取设备信息。请先核实设备身份。"));
            var record = new Record { Id = "rdp", Kind = Backend.RdpKind, Host = "192.0.2.47", Port = 3389, Username = "orbbec" };
            bool rejected = false;
            try { collector.Collect(record, "secret", _ => false); }
            catch (DeviceInfoException ex) { rejected = ex.Code == "DEVICE_INFO_HOST_KEY_CHANGED"; }
            Assert(rejected && adbCalls == 0, "密钥变化不可悄悄改用 ADB");
            Assert(ThrowsIncomplete("probe=ok\n") && ThrowsIncomplete("kernel=6.1\narch=arm64\n") &&
                   ThrowsIncomplete("probe=fail\nkernel=6.1\narch=arm64\n"), "缺少系统信息或完成标记应报未完整");
            var failed = new AdbVncConnector(dir, runner: (_, _, _) => new AdbCommandResult(1, "", "unauthorized"));
            var failing = new DeviceInfoCollector(failed);
            bool failedRead = false;
            try { failing.Collect(new Record { Id = "rk", Kind = Backend.AdbVncKind, Host = "serial", Port = 5900 }, null, _ => false); }
            catch (DeviceInfoException ex) { failedRead = ex.Code == "DEVICE_INFO_ADB_FAILED"; }
            Assert(failedRead, "adb 非零退出应返回错误而非空报告");
        });

        run("设备信息：路径与权限校验，未知连接、GET、无效令牌不会探测设备", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "rh-device-info-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            int probes = 0;
            var adb = new AdbVncConnector(dir, runner: (_, _, _) => { probes++; return new AdbCommandResult(1, "", ""); });
            var collector = new DeviceInfoCollector(adb, sshProbe: (_, _, _, _, _, _, _) => { probes++; return Sample; });
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing.json"), adbVnc: adb, deviceInfo: collector);
            ApiResponse missing = backend.Handle("POST", "/api/records/missing/device-info", Backend.ApiHost, null, Token, "{}");
            ApiResponse get = backend.Handle("GET", "/api/records/missing/device-info", Backend.ApiHost, null, Token, null);
            ApiResponse unauthorized = backend.Handle("POST", "/api/records/missing/device-info", Backend.ApiHost, null, "wrong", "{}");
            Assert(missing.Status == 404 && get.Status is 404 or 405 && unauthorized.Status == 401, "应拒绝未知记录、错误方法与无效令牌");
            Assert(probes == 0, "拒绝请求不得访问设备");
        });

        run("设备信息：Windows Checkout 的 CRLF 生成源码仍向 Linux 发送 LF 探针脚本", () =>
        {
            string script = DeviceInfoProbe.Script;
            string crlf = script.Replace("\r\n", "\n").Replace("\n", "\r\n");
            Assert(script.Contains("probe ok", StringComparison.Ordinal) &&
                   crlf.Contains('\r') && RemoteScript.Parse(crlf).ToBase64() == RemoteScript.Parse(script).ToBase64(),
                "CRLF 源码应与 LF 源码编码出完全相同的固定探针");
            byte[] decoded = Convert.FromBase64String(RemoteScript.Parse(crlf).ToBase64());
            string normalized = System.Text.Encoding.UTF8.GetString(decoded);
            Assert(!normalized.Contains('\r'), "交给远端 sh 的脚本不得携带 CR");
            Assert(normalized.Contains("LC_ALL=C\n", StringComparison.Ordinal) &&
                   normalized.Contains("emit probe ok", StringComparison.Ordinal),
                "规范化后脚本仍须包含固定探针设置与成功标记");
            DeviceInfoReport report = DeviceInfoCollector.BuildReport(
                DeviceInfoCollector.ParseProbe("hostname=orin-nx-47\nkernel=5.15.148-tegra\narch=aarch64\nprobe=ok\n"),
                "SSH", "orbbec@10.9.150.47:22", Backend.RdpKind, new List<string>(), DateTimeOffset.Now);
            Assert(Section(report, "system").Contains("5.15.148-tegra", StringComparison.Ordinal),
                "规范化后的输出可解析为设备信息");
        });
    }

    private static bool ThrowsIncomplete(string raw)
    {
        try { DeviceInfoCollector.ParseProbe(raw); return false; }
        catch (DeviceInfoException ex) { return ex.Code == "DEVICE_INFO_INCOMPLETE"; }
    }
}
