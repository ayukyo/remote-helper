using System.Text.Json;
using RemoteHelper;

internal static class RdpDisplayTests
{
    private const string Token = "rdp-display-test-token";
    private const string Host = Backend.ApiHost;
    private static ApiResponse Req(Backend backend, string method, string path, string? body = null)
        => backend.Handle(method, path, Host, null, Token, body);
    private static JsonElement Body(ApiResponse response) => JsonDocument.Parse(response.Body).RootElement;
    private static void Check(bool condition, string message) { if (!condition) throw new Exception("断言失败：" + message); }

    public static void RunAll(Action<string, Action> run)
    {
        run("RDP 显示选项：尺寸、全屏与多显示器参数正确，默认命令兼容", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "remote-helper-display-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var launches = new List<string>();
            Backend New() => new(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, args => { launches.Add(args); return 1; }, _ => { });
            // 构造器启动会使用当前目录，这里直接覆盖为记录启动器，避免依赖测试环境的 shell。
            var backend = New();
            string NewRecord(string fields)
            {
                var created = Req(backend, "POST", "/api/records", fields);
                Check(created.Status == 201, "新增应成功：" + created.Body);
                return Body(created).GetProperty("record").GetProperty("id").GetString()!;
            }
            string defaultId = NewRecord("{\"host\":\"default.example\",\"username\":\"u\"}");
            var defaults = Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records").EnumerateArray().First(r => r.GetProperty("id").GetString() == defaultId);
            Check(defaults.GetProperty("rdpScreen").GetString() == "default" && !defaults.GetProperty("rdpMultiMonitor").GetBoolean(), "旧记录缺省为默认显示模式");
            var first = Req(backend, "POST", "/api/records/" + defaultId + "/connect", "{}");
            Check(first.Status == 200 && Body(first).GetProperty("command").GetString() == "mstsc /v:default.example:3389" && launches.Last() == "/v:default.example:3389", "默认尺寸命令不带额外参数");

            string hdId = NewRecord("{\"host\":\"hd.example\",\"username\":\"u\",\"rdpScreen\":\"1920x1080\"}");
            var hd = Req(backend, "POST", "/api/records/" + hdId + "/connect", "{}");
            Check(hd.Status == 200 && Body(hd).GetProperty("command").GetString() == "mstsc /v:hd.example:3389 /w:1920 /h:1080" && launches.Last() == "/v:hd.example:3389 /w:1920 /h:1080", "高清窗口按宽高传参");
            Check(Body(hd).GetProperty("record").GetProperty("rdpScreen").GetString() == "1920x1080", "公开记录包含显示模式");

            var changed = Req(backend, "PUT", "/api/records/" + hdId, "{\"rdpScreen\":\"fullscreen\",\"rdpMultiMonitor\":true}");
            Check(changed.Status == 200 && Body(changed).GetProperty("record").GetProperty("rdpMultiMonitor").GetBoolean(), "可切换全屏并勾选全部显示器");
            var full = Req(backend, "POST", "/api/records/" + hdId + "/connect", "{}");
            Check(full.Status == 200 && Body(full).GetProperty("command").GetString() == "mstsc /v:hd.example:3389 /f /multimon" && launches.Last() == "/v:hd.example:3389 /f /multimon", "全屏多显示器传递 /f /multimon");

            // 用持久化的配置重新加载，证明选项而不是进程内对象在连接时生效。
            var reloaded = New();
            var afterLoad = Req(reloaded, "POST", "/api/records/" + hdId + "/connect", "{}");
            Check(afterLoad.Status == 200 && launches.Last() == "/v:hd.example:3389 /f /multimon", "重新加载后仍保留显示选项");
        });

        run("RDP 显示选项：非法组合与 USB ADB 记录整批拒绝且不改配置", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "remote-helper-display-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 1, _ => { });
            var created = Req(backend, "POST", "/api/records", "{\"host\":\"check.example\",\"username\":\"u\"}");
            string id = Body(created).GetProperty("record").GetProperty("id").GetString()!;
            string before = File.ReadAllText(Path.Combine(dir, "records.json"));
            foreach (string bad in new[]
            {
                "{\"host\":\"bad.example\",\"rdpScreen\":\"800x600\"}",
                "{\"host\":\"bad.example\",\"rdpScreen\":\"default\",\"rdpMultiMonitor\":true}",
                "{\"host\":\"0123456789ABCDEF\",\"kind\":\"adb-vnc\",\"rdpScreen\":\"fullscreen\"}",
                "{\"host\":\"0123456789ABCDEF\",\"kind\":\"adb-vnc\",\"rdpMultiMonitor\":true}",
            })
            {
                var rejected = Req(backend, "POST", "/api/records", bad);
                Check(rejected.Status == 400 && Body(rejected).GetProperty("error").GetProperty("code").GetString() == "INVALID_INPUT", "非法新增被拒绝：" + rejected.Body);
            }
            foreach (string bad in new[]
            {
                "{\"rdpScreen\":\"800x600\"}",
                "{\"rdpScreen\":\"1280x800\",\"rdpMultiMonitor\":true}",
                "{\"rdpMultiMonitor\":true}",
            })
            {
                var rejected = Req(backend, "PUT", "/api/records/" + id, bad);
                Check(rejected.Status == 400, "非法修改被拒绝：" + rejected.Body);
            }
            Check(File.ReadAllText(Path.Combine(dir, "records.json")) == before, "被拒绝的请求不会落盘");
            var ok = Req(backend, "PUT", "/api/records/" + id, "{\"rdpScreen\":\"fullscreen\",\"rdpMultiMonitor\":true}");
            Check(ok.Status == 200, "有效组合允许保存：" + ok.Body);
            string saved = File.ReadAllText(Path.Combine(dir, "records.json"));
            var clear = Req(backend, "PUT", "/api/records/" + id, "{\"rdpScreen\":\"1600x900\",\"rdpMultiMonitor\":false}");
            Check(clear.Status == 200 && Body(clear).GetProperty("record").GetProperty("rdpScreen").GetString() == "1600x900" && !Body(clear).GetProperty("record").GetProperty("rdpMultiMonitor").GetBoolean(), "切回窗口尺寸会同时关闭多显示器");
            var vnc = Req(backend, "POST", "/api/records", "{\"host\":\"0123456789ABCDEF\",\"kind\":\"adb-vnc\"}");
            Check(vnc.Status == 201 && Body(vnc).GetProperty("record").GetProperty("rdpScreen").GetString() == "default", "ADB 记录使用忽略的默认显示字段");
            Check(!saved.Contains("1600x900"), "保存前确为全屏配置");
        });
    }
}
