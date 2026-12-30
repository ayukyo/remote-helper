using System.Diagnostics;
using System.Text;
using System.Text.Json;
using RemoteHelper;

/// <summary>连接诊断只读检查、受控历史记录、脱敏导出以及本地报告访问边界。</summary>
internal static class DiagnosticsTests
{
    private const string Token = "native-test-token";
    private const string Host = Backend.ApiHost;

    private static void Assert(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static JsonElement Body(ApiResponse response) => JsonDocument.Parse(response.Body).RootElement;
    private static ApiResponse Req(Backend backend, string method, string path, string? body = null, string? token = Token)
        => backend.Handle(method, path, Host, null, token, body);

    private static string Add(Backend backend, object payload)
    {
        ApiResponse response = Req(backend, "POST", "/api/records", JsonSerializer.Serialize(payload));
        Assert(response.Status == 201, "创建诊断测试记录失败: " + response.Status + " " + response.Body);
        return Body(response).GetProperty("record").GetProperty("id").GetString() ?? "";
    }

    private static string NewDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "remote-helper-diagnostics-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static AdbVncConnector NoAdb(string dir)
        => new(dir, runner: (_, _, _) => throw new Exception("RDP 诊断不得调用 adb"));

    private static Func<string, int, CancellationToken, Task<bool>> Ports(params int[] open)
        => (_, port, _) => Task.FromResult(open.Contains(port));

    private static string Check(JsonElement report, string id)
        => report.GetProperty("checks").EnumerateArray().First(item => item.GetProperty("id").GetString() == id).GetProperty("status").GetString() ?? "";

    private static JsonElement WaitForJob(Backend backend, string jobId)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 6000)
        {
            ApiResponse response = Req(backend, "GET", "/api/prepares/" + jobId);
            Assert(response.Status == 200, "准备任务应可查询: " + response.Body);
            JsonElement job = Body(response).GetProperty("job");
            if (job.GetProperty("status").GetString() is "succeeded" or "failed") return job;
            Thread.Sleep(20);
        }
        throw new Exception("等待准备任务超时: " + jobId);
    }

    public static void RunAll(Action<string, Action> run)
    {
        Console.WriteLine();
        Console.WriteLine("== 连接诊断、历史与脱敏报告 ==");

        run("RDP 诊断并行核验端口与凭据；成功结果与日志不含目标、账号或密码", () =>
        {
            const string secret = "unique-diagnostic-secret";
            string dir = NewDir();
            AdbVncConnector adb = NoAdb(dir);
            Func<string, int, CancellationToken, Task<bool>> probe = Ports(3389, 22);
            var diagnostics = new ConnectionDiagnostics(dir, probe, null, () => 1_700_000_000_000);
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 0, _ => { },
                tcpProbe: probe, adbVnc: adb, diagnostics: diagnostics);
            string id = Add(backend, new { host = "192.0.2.10", alias = "Sensitive board", username = "orbbec", password = secret, autoPrepare = true });
            ApiResponse response = Req(backend, "POST", "/api/records/" + id + "/diagnose", "{}");
            Assert(response.Status == 200, "诊断应返回 200: " + response.Status + " " + response.Body);
            JsonElement report = Body(response).GetProperty("report");
            Assert(report.GetProperty("summary").GetString() == "ok" && report.GetProperty("kind").GetString() == "rdp", "凭据与端口齐全时应为正常 RDP 报告");
            Assert(Check(report, "credentials") == "ok" && Check(report, "auto-prepare") == "ok" && Check(report, "rdp-tcp") == "ok" && Check(report, "ssh-tcp") == "ok", "检查项应完整且均为正常: " + report.GetRawText());
            Assert(report.GetProperty("history").GetArrayLength() == 0, "尚未连接时历史为空");
            Assert(!response.Body.Contains("192.0.2.10") && !response.Body.Contains("orbbec") && !response.Body.Contains(secret) && !response.Body.Contains("Sensitive board"), "诊断响应只能携带状态，不得回显目标、账号、别名或密码");
            foreach (string line in File.ReadAllLines(backend.LogPath).Where(line => line.Contains("DIAGNOSE", StringComparison.Ordinal)))
                Assert(!line.Contains("192.0.2.10") && !line.Contains("orbbec") && !line.Contains(secret) && !line.Contains("Sensitive board"), "诊断日志不得包含敏感信息: " + line);
            Assert(File.Exists(backend.LogPath) && File.ReadAllText(backend.LogPath).Contains("DIAGNOSE"), "诊断应写入不含凭据的事件日志");
        });

        run("RDP 缺少凭据或端口关闭分别给出需关注与异常结论", () =>
        {
            string dir = NewDir();
            AdbVncConnector adb = NoAdb(dir);
            Func<string, int, CancellationToken, Task<bool>> probe = Ports(3389);
            var diagnostics = new ConnectionDiagnostics(dir, probe);
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 0, _ => { },
                tcpProbe: probe, adbVnc: adb, diagnostics: diagnostics);
            string warnId = Add(backend, new { host = "192.0.2.11", username = "orbbec", autoPrepare = false });
            ApiResponse warnResponse = Req(backend, "POST", "/api/records/" + warnId + "/diagnose", "{}");
            Assert(warnResponse.Status == 200, "告警诊断应返回 200");
            JsonElement warn = Body(warnResponse).GetProperty("report");
            Assert(warn.GetProperty("summary").GetString() == "warning" && Check(warn, "credentials") == "warn" && Check(warn, "ssh-tcp") == "warn" && Check(warn, "rdp-tcp") == "ok" && Check(warn, "auto-prepare") == "info", "缺密码且未启用自动准备应为需关注: " + warn.GetRawText());

            string errorId = Add(backend, new { host = "192.0.2.12", username = "orbbec", password = "pw", autoPrepare = false });
            probe = Ports(22);
            diagnostics = new ConnectionDiagnostics(dir, probe);
            backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 0, _ => { },
                tcpProbe: probe, adbVnc: adb, diagnostics: diagnostics);
            ApiResponse errorResponse = Req(backend, "POST", "/api/records/" + errorId + "/diagnose", "{}");
            Assert(errorResponse.Status == 200, "异常诊断应返回 200");
            JsonElement error = Body(errorResponse).GetProperty("report");
            Assert(error.GetProperty("summary").GetString() == "error" && Check(error, "rdp-tcp") == "error" && Check(error, "ssh-tcp") == "ok", "RDP 端口关闭应为异常: " + error.GetRawText());
        });

        run("端口探针挂起时在有限时间内返回需关注，不无限等待", () =>
        {
            string dir = NewDir();
            AdbVncConnector adb = NoAdb(dir);
            Func<string, int, CancellationToken, Task<bool>> probe = async (_, _, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return true;
            };
            var diagnostics = new ConnectionDiagnostics(dir, probe);
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 0, _ => { },
                tcpProbe: probe, adbVnc: adb, diagnostics: diagnostics);
            string id = Add(backend, new { host = "192.0.2.13", username = "orbbec", password = "pw", autoPrepare = false });
            Stopwatch clock = Stopwatch.StartNew();
            ApiResponse response = Req(backend, "POST", "/api/records/" + id + "/diagnose", "{}");
            clock.Stop();
            Assert(response.Status == 200, "超时检查仍应返回报告: " + response.Status + " " + response.Body);
            JsonElement report = Body(response).GetProperty("report");
            Assert(report.GetProperty("summary").GetString() == "warning" && Check(report, "rdp-tcp") == "warn" && Check(report, "ssh-tcp") == "warn", "挂起的端口检查应标为需关注: " + report.GetRawText());
            Assert(clock.ElapsedMilliseconds is >= 2200 and < 5500, "诊断应有界等待约 2.8 秒，实际 " + clock.ElapsedMilliseconds + " ms");
        });

        run("RK 仅检查 ADB 状态，离线失败、就绪正常且不探测 RDP 端口", () =>
        {
            string dir = NewDir();
            AdbVncConnector adb = NoAdb(dir);
            Func<string, int, CancellationToken, Task<bool>> never = (_, _, _) => throw new Exception("RK 诊断不得调用 TCP 探针");
            var diagnostics = new ConnectionDiagnostics(dir, never, record => record.Host == "offline-serial" ? "offline" : "device");
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 0, _ => { },
                adbVnc: adb, diagnostics: diagnostics);
            string offlineId = Add(backend, new { kind = "adb-vnc", host = "offline-serial", alias = "离线 RK" });
            string readyId = Add(backend, new { kind = "adb-vnc", host = "ready-serial", alias = "就绪 RK" });
            JsonElement offline = Body(Req(backend, "POST", "/api/records/" + offlineId + "/diagnose", "{}")).GetProperty("report");
            Assert(offline.GetProperty("kind").GetString() == "adb-vnc" && offline.GetProperty("summary").GetString() == "error" && Check(offline, "adb-device") == "error" && offline.GetProperty("checks").GetArrayLength() == 1, "离线 RK 应只报告 ADB 异常: " + offline.GetRawText());
            JsonElement ready = Body(Req(backend, "POST", "/api/records/" + readyId + "/diagnose", "{}")).GetProperty("report");
            Assert(ready.GetProperty("summary").GetString() == "ok" && Check(ready, "adb-device") == "ok" && ready.GetProperty("checks").GetArrayLength() == 1, "就绪 RK 应只报告 ADB 正常: " + ready.GetRawText());
        });

        run("历史最多保留十条、最新在前，重启后保留且拒绝注入字符与危险耗时", () =>
        {
            string dir = NewDir();
            long tick = 1_700_000_000_000;
            var diagnostics = new ConnectionDiagnostics(dir, Ports(), null, () => ++tick);
            for (int i = 0; i < 12; i++)
                diagnostics.RecordAttempt("r-history", i == 11, $"E{i:D2}", "verify", i * 10, i == 3 ? "prepare" : "direct");
            DiagnosticReport current = diagnostics.History("r-history", "rdp");
            Assert(current.History.Count == 10, "历史应截断为十条");
            Assert(current.History[0].Outcome == "success" && current.History[0].Code == "" && current.History[0].Mode == "direct", "最新成功记录应排在首位");
            Assert(current.History[1].Outcome == "failure" && current.History[1].Code == "E10" && current.History[1].Stage == "verify", "第二条应保留错误码与合法阶段");
            Assert(current.History[8].Mode == "prepare" && current.History[8].Code == "E03", "准备模式应保留");
            Assert(current.History.Last().Code == "E02" && current.History.Last().DurationMs == 20, "最早两条应丢弃，保留第十与第十一条");

            diagnostics.RecordAttempt("r-history", false, "bad\nsecret", "bad stage", -50, "evil");
            DiagnosticReport rejected = diagnostics.History("r-history", "rdp");
            Assert(rejected.History.Count == 10 && rejected.History[0].Code == "CONNECT_FAILED" && rejected.History[0].Mode == "direct" && rejected.History[0].Stage == "" && rejected.History[0].DurationMs == 0, "非法错误码、阶段与模式应回退为固定值，负耗时归零");
            string disk = File.ReadAllText(Path.Combine(dir, "diagnostics.json"));
            Assert(!disk.Contains("secret") && !disk.Contains("bad stage") && !disk.Contains("evil"), "历史文件不应写入被拒绝的注入字符");

            var reloaded = new ConnectionDiagnostics(dir, Ports(), null, () => ++tick);
            DiagnosticReport after = reloaded.History("r-history", "rdp");
            Assert(after.History.Count == 10 && after.History[0].Code == "CONNECT_FAILED" && after.History[1].Outcome == "success" && after.History[1].Code == "" && after.History[2].Code == "E10" && after.History.Last().Code == "E03", "重启后应保留最新十条及顺序");
        });

        run("诊断导出只写白名单字段并遮盖目标、别名和账号，报告位于私有目录", () =>
        {
            const string secret = "unique-diagnostic-secret";
            string dir = NewDir();
            AdbVncConnector adb = NoAdb(dir);
            Func<string, int, CancellationToken, Task<bool>> probe = Ports(3389, 22);
            var diagnostics = new ConnectionDiagnostics(dir, probe, null, () => 1_700_000_000_000);
            var opened = new List<string>();
            var actions = new DeviceActions(dir, adb, opener: opened.Add);
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 0, _ => { },
                tcpProbe: probe, adbVnc: adb, deviceActions: actions, diagnostics: diagnostics);
            string id = Add(backend, new { host = "192.0.2.10", alias = "Sensitive board", username = "orbbec", password = secret, autoPrepare = false });
            diagnostics.RecordAttempt(id, false, "AUTH_FAILED", "launch", 321, "prepare");
            diagnostics.RecordAttempt(id, true, "", "", 123, "direct");
            ApiResponse response = Req(backend, "POST", "/api/records/" + id + "/diagnostic-export", "{}");
            Assert(response.Status == 200, "导出应成功: " + response.Status + " " + response.Body);
            JsonElement result = Body(response);
            string path = result.GetProperty("path").GetString() ?? "";
            string text = result.GetProperty("text").GetString() ?? "";
            Assert(Path.GetDirectoryName(path) == Path.Combine(dir, "diagnostics") && Path.GetFileName(path).StartsWith("diagnostic-", StringComparison.Ordinal) && path.EndsWith(".md", StringComparison.Ordinal), "报告应保存到应用专属 diagnostics 目录");
            Assert(File.Exists(path) && File.ReadAllText(path) == text, "响应文本应与落盘报告一致");
            Assert(text.Contains("# Remote Helper 连接诊断报告") && text.Contains("设备别名：S***") && text.Contains("目标：192.0.2.*:3389") && text.Contains("用户名：o***"), "报告包含标题和脱敏标识: " + text);
            Assert(text.Contains("AUTH_FAILED") && text.Contains("launch") && text.Contains("自动准备") && text.Contains("直接连接") && text.Contains("321 ms"), "报告包含安全错误码、阶段、模式和耗时: " + text);
            Assert(!text.Contains("192.0.2.10") && !text.Contains("Sensitive board") && !text.Contains("orbbec") && !text.Contains(secret) && !text.Contains("unique-diagnostic") && !text.Contains('\r'), "报告不得包含完整地址、别名、账号、密码或 CRLF");
            Assert(!response.Body.Contains(secret), "导出响应不得包含明文密码");
            ApiResponse folder = Req(backend, "POST", "/api/diagnostics/open", JsonSerializer.Serialize(new { path, folder = true }));
            Assert(folder.Status == 200 && opened.SequenceEqual(new[] { Path.GetDirectoryName(path)! }), "打开目录仅定位该私有报告所在目录");
            ApiResponse direct = Req(backend, "POST", "/api/diagnostics/open", JsonSerializer.Serialize(new { path }));
            Assert(direct.Status == 200 && opened.Last() == path, "打开报告仅定位已导出的报告本身");
        });

        run("打开诊断拒绝目录外文件、前缀伪装目录、不存在的报告与无效令牌", () =>
        {
            string dir = NewDir();
            AdbVncConnector adb = NoAdb(dir);
            var opened = new List<string>();
            var actions = new DeviceActions(dir, adb, opener: opened.Add);
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 0, _ => { }, adbVnc: adb, deviceActions: actions);
            string outside = Path.Combine(dir, "host.log");
            Directory.CreateDirectory(Path.Combine(dir, "diagnostics"));
            File.WriteAllText(outside, "private log");
            string fake = Path.Combine(dir, "diagnostics-evil", "fake.md");
            Directory.CreateDirectory(Path.GetDirectoryName(fake)!);
            File.WriteAllText(fake, "not private report");
            string missing = Path.Combine(dir, "diagnostics", "missing.md");
            foreach (string candidate in new[] { outside, fake, missing })
            {
                ApiResponse denied = Req(backend, "POST", "/api/diagnostics/open", JsonSerializer.Serialize(new { path = candidate }));
                Assert(denied.Status == 404 && Body(denied).GetProperty("error").GetProperty("code").GetString() == "DIAGNOSTIC_NOT_FOUND", "仅允许打开诊断目录内的现有文件: " + denied.Body);
            }
            ApiResponse badToken = Req(backend, "POST", "/api/diagnostics/open", JsonSerializer.Serialize(new { path = outside }), "bad-token");
            Assert(badToken.Status == 401, "诊断打开接口必须校验会话令牌: " + badToken.Status + " " + badToken.Body);
            Assert(opened.Count == 0, "被拒绝的路径不得调用系统打开器");
        });

        run("直接连接成功与启动失败写入可诊断历史，自动准备失败保留固定错误码与阶段", () =>
        {
            string dir = NewDir();
            AdbVncConnector adb = NoAdb(dir);
            bool failLaunch = true;
            var diagnostics = new ConnectionDiagnostics(dir, Ports(3389, 22));
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { },
                _ => { if (failLaunch) throw new FileNotFoundException("mstsc missing"); return 0; }, _ => { },
                tcpProbe: Ports(3389, 22), adbVnc: adb, diagnostics: diagnostics);
            string id = Add(backend, new { host = "192.0.2.14", username = "orbbec", password = "pw", autoPrepare = false });
            ApiResponse failed = Req(backend, "POST", "/api/records/" + id + "/connect", "{}");
            Assert(failed.Status != 200, "启动器失败时连接不应成功: " + failed.Status + " " + failed.Body);
            DiagnosticAttempt first = diagnostics.History(id, "rdp").History[0];
            Assert(first.Outcome == "failure" && first.Mode == "direct" && first.Code == "LAUNCH_FAILED", "失败连接应记为直接连接启动失败: " + JsonSerializer.Serialize(first));
            failLaunch = false;
            ApiResponse success = Req(backend, "POST", "/api/records/" + id + "/connect", "{}");
            Assert(success.Status == 200, "恢复后直接连接应成功: " + success.Body);
            DiagnosticReport history = diagnostics.History(id, "rdp");
            Assert(history.History.Count == 2 && history.History[0].Outcome == "success" && history.History[0].Mode == "direct" && history.History[1].Outcome == "failure", "成功失败都保留，最新成功在前");

            string prepareDir = NewDir();
            AdbVncConnector prepareAdb = NoAdb(prepareDir);
            var prepareDiagnostics = new ConnectionDiagnostics(prepareDir, Ports());
            var fake = new ScriptedPreparer();
            fake.Handler = (request, progress, _, _) =>
            {
                progress("INSTALL", "正在安装远程桌面依赖");
                if (request.Host == "deny.example") throw new ProvisionException("SUDO_DENIED", "账号没有 sudo 权限");
                return Task.FromResult(new PrepareOutcome("verify", "远程桌面已就绪", true, false, false, false, false));
            };
            var prepared = new Backend(prepareDir, Token, Path.Combine(prepareDir, "missing-seed.json"), (_, _, _) => { }, _ => 0, _ => { },
                tcpProbe: Ports(), adbVnc: prepareAdb, preparer: fake, diagnostics: prepareDiagnostics);
            string okId = Add(prepared, new { host = "ready.example", username = "u", password = "pw", autoPrepare = true });
            string denyId = Add(prepared, new { host = "deny.example", username = "u", password = "pw", autoPrepare = true });
            ApiResponse okStarted = Req(prepared, "POST", "/api/records/" + okId + "/connect", "{}");
            Assert(okStarted.Status == 202, "自动准备应返回任务: " + okStarted.Body);
            JsonElement okJob = WaitForJob(prepared, Body(okStarted).GetProperty("jobId").GetString() ?? "");
            Assert(okJob.GetProperty("status").GetString() == "succeeded", "准备任务应成功: " + okJob.GetRawText());
            DiagnosticAttempt okAttempt = prepareDiagnostics.History(okId, "rdp").History[0];
            Assert(okAttempt.Outcome == "success" && okAttempt.Mode == "prepare" && okAttempt.Code == "", "成功自动准备应记入历史: " + JsonSerializer.Serialize(okAttempt));

            ApiResponse denyStarted = Req(prepared, "POST", "/api/records/" + denyId + "/connect", "{}");
            Assert(denyStarted.Status == 202, "失败准备也应返回任务: " + denyStarted.Body);
            JsonElement denyJob = WaitForJob(prepared, Body(denyStarted).GetProperty("jobId").GetString() ?? "");
            Assert(denyJob.GetProperty("status").GetString() == "failed", "准备任务应失败: " + denyJob.GetRawText());
            DiagnosticAttempt denyAttempt = prepareDiagnostics.History(denyId, "rdp").History[0];
            Assert(denyAttempt.Outcome == "failure" && denyAttempt.Mode == "prepare" && denyAttempt.Code == "SUDO_DENIED" && denyAttempt.Stage == "install", "失败自动准备应保留错误码与阶段: " + JsonSerializer.Serialize(denyAttempt));
        });
    }
}
