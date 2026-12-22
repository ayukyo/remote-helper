using System.ComponentModel;
using System.Text;
using System.Text.Json;
using RemoteHelper;

internal static class Program
{
    private const string Token = "native-test-token";
    private const string Host = Backend.ApiHost;
    private static int _passed;
    private static int _failed;

    private static string Check(bool ok, string name, string detail = "")
    {
        if (!ok) throw new Exception("断言失败：" + name + (detail.Length > 0 ? " [" + detail + "]" : ""));
        return name;
    }

    private static JsonElement Body(ApiResponse response) => JsonDocument.Parse(response.Body).RootElement;
    private static ApiResponse Req(Backend backend, string method, string path, string? body = null, string? token = Token, string? host = Host, string? origin = null)
        => backend.Handle(method, path, host, origin, token, body);

    private static string NewDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "remote-helper-native-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Run(string name, Action body)
    {
        try
        {
            body();
            _passed++;
            Console.WriteLine("  PASS  " + name);
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine("  FAIL  " + name);
            Console.WriteLine("        " + ex.GetType().Name + ": " + ex.Message.Replace("\r", "").Replace("\n", " | "));
        }
    }

    private static ApiResponse Add(Backend backend, string json) => Req(backend, "POST", "/api/records", json);

    private static string Id(ApiResponse response) => Body(response).GetProperty("record").GetProperty("id").GetString() ?? "";

    [STAThread]
    private static int Main()
    {
        Console.WriteLine("== Native backend: vault, DPAPI, records, credential lifecycle ==");
        Run("初始窗口是主显示屏的 2/3，最小尺寸不会撑大默认窗口", () =>
        {
            Check(WindowSizing.ComputeInitialSize(new Size(2880, 1800)) == new Size(1920, 1200), "2880×1800 → 1920×1200");
            Check(WindowSizing.ComputeInitialSize(new Size(1920, 1080)) == new Size(1280, 720), "1920×1080 → 1280×720");
            Check(WindowSizing.ComputeInitialSize(new Size(1366, 768)) == new Size(910, 512), "1366×768 → 向下取整 910×512");
            Check(WindowSizing.ComputeInitialSize(new Size(1, 1)) == new Size(1, 1), "极小正尺寸至少为 1");
            bool rejected = false;
            try { WindowSizing.ComputeInitialSize(new Size(0, 1080)); } catch (ArgumentOutOfRangeException) { rejected = true; }
            Check(rejected, "拒绝非正显示屏尺寸");
            foreach (Size display in new[] { new Size(3840, 2160), new Size(2880, 1800), new Size(1920, 1080), new Size(1366, 768), new Size(1024, 768), new Size(640, 480) })
            {
                Size initial = WindowSizing.ComputeInitialSize(display);
                Size minimum = WindowSizing.ComputeMinimumSize(initial);
                Check(initial.Width * 3 / 2 <= display.Width && initial.Height * 3 / 2 <= display.Height, "初始外框不超过显示屏的 2/3", $"{display.Width}×{display.Height} → {initial.Width}×{initial.Height}");
                Check(minimum.Width <= initial.Width && minimum.Height <= initial.Height, "下限不撑大初始外框", $"{minimum.Width}×{minimum.Height} <= {initial.Width}×{initial.Height}");
            }
        });

        Run("首次启动载入示例且磁盘不含明文密码", () =>
        {
            string dir = NewDir();
            string seed = Path.Combine(dir, "seed-input.json");
            File.WriteAllText(seed, "[{\"alias\":\"示例\",\"host\":\"sample.example\",\"username\":\"demo\",\"password\":\"SeedSecret!42\"}]", new UTF8Encoding(false));
            var backend = new Backend(dir, Token, seed, (_, _, _) => { }, _ => 1, _ => { });
            string disk = File.ReadAllText(Path.Combine(dir, "records.json"));
            Check(!disk.Contains("SeedSecret!42") && disk.Contains("passwordProtected"), "磁盘必须只保存密文");
            var boot = Body(Req(backend, "GET", "/api/bootstrap"));
            Check(boot.GetProperty("ok").GetBoolean() && boot.GetProperty("app").GetString() == "remote-helper", "bootstrap ok");
            var r = boot.GetProperty("records")[0];
            Check(r.GetProperty("hasPassword").GetBoolean() && !r.TryGetProperty("passwordProtected", out _), "返回记录仅含 hasPassword");
        });

        Run("健康检查公开；非法 Host/Origin/令牌均被拒绝", () =>
        {
            string dir = NewDir();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 1, _ => { });
            Check(Req(backend, "GET", "/api/health", token: null).Status == 200, "health 无需令牌");
            Check(Req(backend, "GET", "/api/bootstrap", token: null).Status == 401, "无令牌 401");
            Check(Req(backend, "GET", "/api/bootstrap", token: "wrong").Status == 401, "错误令牌 401");
            Check(Req(backend, "GET", "/api/bootstrap", host: "evil.example").Status == 403, "非法 Host 403");
            Check(Req(backend, "GET", "/api/bootstrap", host: "remote-helper.local").Status == 403, "界面源不能冒充 API Host");
            Check(Req(backend, "GET", "/api/bootstrap", host: null).Status == 403, "空 Host 403");
            Check(Req(backend, "GET", "/api/bootstrap", origin: "https://evil.example").Status == 403, "非法 Origin 403");
            Check(Req(backend, "GET", "/api/bootstrap", origin: "https://" + Host).Status == 403, "API 源不能冒充界面 Origin");
            Check(Req(backend, "POST", "/api/shutdown", origin: Backend.AppOrigin).Status == 200, "界面 Origin 访问 API 成功");
            Check(Req(backend, "GET", "/api/health?probe=1").Status == 200, "查询串被忽略");
            Check(Req(backend, "GET", "/api/nope").Status == 405, "未知 API 方法 405");
        });

        Run("新增、编辑保留/更新/清除密码与置顶；非法输入不破坏记录", () =>
        {
            string dir = NewDir();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 1, _ => { });
            string secret = "新密码-Native#73";
            var created = Add(backend, JsonSerializer.Serialize(new { alias = " 新机器 ", host = "box.example", port = 3390, username = " alice ", password = secret, group = " ", pinned = true }));
            Check(created.Status == 201, "新增 201");
            string id = Id(created);
            var r = Body(created).GetProperty("record");
            Check(r.GetProperty("alias").GetString() == "新机器" && r.GetProperty("group").GetString() == "未分组" && r.GetProperty("pinned").GetBoolean(), "默认值与裁剪");
            Check(r.GetProperty("hasPassword").GetBoolean() && !Body(created).GetRawText().Contains(secret), "创建响应不泄露密码");
            Check(!File.ReadAllText(Path.Combine(dir, "records.json")).Contains(secret), "磁盘无明文");
            var updated = Req(backend, "PUT", "/api/records/" + id, "{\"alias\":\"已改名\",\"pinned\":false}");
            Check(updated.Status == 200 && Body(updated).GetProperty("record").GetProperty("alias").GetString() == "已改名" && Body(updated).GetProperty("record").GetProperty("hasPassword").GetBoolean(), "省略 password 时保留");
            var pinned = Req(backend, "PUT", "/api/records/" + id, "{\"pinned\":true}");
            Check(Body(pinned).GetProperty("record").GetProperty("pinned").GetBoolean(), "置顶更新");
            string before = File.ReadAllText(Path.Combine(dir, "records.json"));
            var invalid = Req(backend, "PUT", "/api/records/" + id, "{\"port\":70000}");
            Check(invalid.Status == 400 && Body(invalid).GetProperty("error").GetProperty("code").GetString() == "INVALID_INPUT", "非法端口 400");
            Check(File.ReadAllText(Path.Combine(dir, "records.json")) == before, "非法输入不落盘");
            Check(Req(backend, "POST", "/api/records", "{\"host\":\"bad host\"}").Status == 400, "非法主机 400");
            Check(Add(backend, "not json").Status == 400, "非 JSON 400");
            Check(Add(backend, "{\"host\":\"ok.example\",\"alias\":\"" + new string('a', 81) + "\"}").Status == 400, "过长名称 400");
            var cleared = Req(backend, "PUT", "/api/records/" + id, "{\"password\":\"\"}");
            Check(!Body(cleared).GetProperty("record").GetProperty("hasPassword").GetBoolean(), "空密码清除");
            var reset = Req(backend, "PUT", "/api/records/" + id, JsonSerializer.Serialize(new { password = "second-secret" }));
            Check(Body(reset).GetProperty("record").GetProperty("hasPassword").GetBoolean(), "重新设置密码");
        });

        Run("连接计划：凭据写入、mstsc 参数、仅启动成功后计数", () =>
        {
            string dir = NewDir();
            var writes = new List<(string target, string user, string password)>();
            var launches = new List<string>();
            var cleaned = new List<string>();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (t, u, p) => writes.Add((t, u, p)), r => { launches.Add(r); return 123; }, cleaned.Add);
            string secret = "Connect-Secret!88";
            var created = Add(backend, JsonSerializer.Serialize(new { alias = "工作站", host = "target.example", username = "bob", password = secret }));
            string id = Id(created);
            var connected = Req(backend, "POST", "/api/records/" + id + "/connect", "{}");
            Check(connected.Status == 200, "connect 200", connected.Body);
            Check(writes.Count == 1 && writes[0].target == "TERMSRV/target.example" && writes[0].user == "bob" && writes[0].password == secret, "凭据写入 TERMSRV");
            Check(launches.Count == 1 && launches[0] == "target.example:3389", "mstsc 默认端口");
            var r = Body(connected).GetProperty("record");
            Check(r.GetProperty("useCount").GetInt32() == 1 && r.GetProperty("lastConnectedAt").ValueKind == JsonValueKind.Number, "成功才计数");
            Check(connected.Body.Contains("mstsc /v:target.example:3389") && !connected.Body.Contains(secret), "返回命令且不泄露密码");
            string disk = File.ReadAllText(Path.Combine(dir, "records.json"));
            Check(disk.Contains("\"credentialDeployed\": true") && disk.Contains("TERMSRV/target.example"), "部署状态已持久化");
            Check(cleaned.Count == 0, "成功不清理");
        });

        Run("非默认端口、IPv6 与无密码直连", () =>
        {
            string dir = NewDir();
            var writes = new List<(string target, string user, string password)>();
            var launches = new List<string>();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (t, u, p) => writes.Add((t, u, p)), r => { launches.Add(r); return 1; }, _ => { });
            string ipv6 = Id(Add(backend, "{\"host\":\"fd00::47\",\"port\":3390,\"username\":\"u\",\"password\":\"pw\"}"));
            var res = Req(backend, "POST", "/api/records/" + ipv6 + "/connect", "{}");
            Check(res.Status == 200 && Body(res).GetProperty("target").GetString() == "[fd00::47]:3390", "IPv6 target 加方括号", res.Body);
            Check(writes[0].target == "TERMSRV/[fd00::47]:3390" && launches[0] == "[fd00::47]:3390", "IPv6 凭据目标与命令");
            Check(Body(res).GetProperty("command").GetString() == "mstsc /v:[fd00::47]:3390", "mstsc IPv6");
            string nobody = Id(Add(backend, "{\"host\":\"plain.example\",\"username\":\"u\"}"));
            int before = writes.Count;
            var res2 = Req(backend, "POST", "/api/records/" + nobody + "/connect", "{}");
            Check(res2.Status == 200 && writes.Count == before && Body(res2).GetProperty("record").GetProperty("useCount").GetInt32() == 1, "无密码不写凭据");
        });

        Run("首次启动失败清理本次新写凭据且不计数", () =>
        {
            string dir = NewDir();
            bool fail = true;
            var cleaned = new List<string>();
            var launched = 0;
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => { launched++; if (fail) throw new FileNotFoundException("找不到 Windows 远程桌面程序 mstsc.exe。"); return 1; }, cleaned.Add);
            string id = Id(Add(backend, "{\"host\":\"new.example\",\"port\":3391,\"username\":\"u\",\"password\":\"secret\"}"));
            var res = Req(backend, "POST", "/api/records/" + id + "/connect", "{}");
            Check(res.Status == 500 && Body(res).GetProperty("error").GetProperty("code").GetString() == "LAUNCH_FAILED", "失败映射 LAUNCH_FAILED", res.Body);
            Check(launched == 1 && cleaned.SequenceEqual(new[] { "TERMSRV/new.example:3391" }), "清理本次凭据");
            var r = Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records")[0];
            Check(r.GetProperty("useCount").GetInt32() == 0 && string.IsNullOrEmpty(r.GetProperty("lastConnectedAt").ToString()), "失败不计数");
            fail = false;
            Check(Req(backend, "POST", "/api/records/" + id + "/connect", "{}").Status == 200 && cleaned.Count == 1, "重试成功后不再清理");
        });

        Run("已部署记录启动失败不误删既有凭据", () =>
        {
            string dir = NewDir();
            bool fail = false;
            var cleaned = new List<string>();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => { if (fail) throw new InvalidOperationException("mstsc 启动失败"); return 1; }, cleaned.Add);
            string id = Id(Add(backend, "{\"host\":\"keep.example\",\"username\":\"u\",\"password\":\"secret\"}"));
            Check(Req(backend, "POST", "/api/records/" + id + "/connect", "{}").Status == 200 && cleaned.Count == 0, "首次部署成功");
            fail = true;
            var res = Req(backend, "POST", "/api/records/" + id + "/connect", "{}");
            Check(res.Status == 500 && cleaned.Count == 0, "既有部署失败不清理", res.Body);
            var r = Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records")[0];
            Check(r.GetProperty("useCount").GetInt32() == 1, "失败不增加计数");
        });

        Run("更新端点/密码/删除会清理已部署凭据；撤销恢复需重新部署", () =>
        {
            string dir = NewDir();
            var cleaned = new List<string>();
            var writes = new List<string>();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (t, _, _) => writes.Add(t), _ => 1, cleaned.Add);
            string id = Id(Add(backend, "{\"host\":\"old.example\",\"username\":\"u\",\"password\":\"first\"}"));
            Check(Req(backend, "POST", "/api/records/" + id + "/connect", "{}").Status == 200, "首次部署");
            Check(Req(backend, "PUT", "/api/records/" + id, "{\"password\":\"second\"}").Status == 200 && cleaned.SequenceEqual(new[] { "TERMSRV/old.example" }), "改密码清理旧凭据");
            Check(Req(backend, "POST", "/api/records/" + id + "/connect", "{}").Status == 200 && writes.Count == 2, "再次部署");
            Check(Req(backend, "PUT", "/api/records/" + id, "{\"port\":3390}").Status == 200 && cleaned.Count == 2 && cleaned[1] == "TERMSRV/old.example", "改端口清理旧目标");
            Check(Req(backend, "POST", "/api/records/" + id + "/connect", "{}").Status == 200 && writes[^1] == "TERMSRV/old.example:3390", "新端点重新部署");
            int cleanBefore = cleaned.Count;
            Check(Req(backend, "DELETE", "/api/records/" + id).Status == 200 && cleaned.Count == cleanBefore + 1, "删除清理已部署凭据");
            Check(Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records").GetArrayLength() == 0, "已从列表移除");
            Check(Req(backend, "POST", "/api/records/" + id + "/restore", "{}").Status == 200, "撤销恢复");
            var restored = Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records")[0];
            Check(restored.GetProperty("hasPassword").GetBoolean() && restored.GetProperty("useCount").GetInt32() == 3, "撤销保留记录与计数");
            Check(Req(backend, "POST", "/api/records/" + id + "/restore", "{}").Status == 404, "不可重复撤销");
            Check(Req(backend, "DELETE", "/api/records/" + id).Status == 200 && cleaned.Count == cleanBefore + 1, "恢复后未重新部署，删除不误报清理");
            Check(Req(backend, "POST", "/api/records/" + id + "/restore", "{}").Status == 200, "再次撤销恢复");
            Check(Req(backend, "POST", "/api/records/" + id + "/connect", "{}").Status == 200 && writes.Count == 4, "撤销恢复后连接重新写凭据");
            Check(Req(backend, "DELETE", "/api/records/" + id).Status == 200 && cleaned.Count == cleanBefore + 2, "重新部署后的凭据随删除再次清理");
        });

        Run("损坏的密文给出可操作错误且不启动", () =>
        {
            string dir = NewDir();
            File.WriteAllText(Path.Combine(dir, "records.json"), "{\"version\":1,\"records\":[{\"id\":\"r-broken\",\"alias\":\"旧电脑\",\"host\":\"broken.example\",\"port\":3389,\"username\":\"u\",\"passwordProtected\":\"not-valid-cipher\",\"group\":\"测试\"}]}", new UTF8Encoding(false));
            bool launched = false;
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => { launched = true; return 1; }, _ => { });
            var res = Req(backend, "POST", "/api/records/r-broken/connect", "{}");
            Check(res.Status == 409 && Body(res).GetProperty("error").GetProperty("code").GetString() == "CREDENTIAL_UNAVAILABLE" && Body(res).GetProperty("error").GetProperty("message").GetString()!.Contains("重新输入密码"), "409 凭据不可用", res.Body);
            Check(!launched, "不得启动 mstsc");
        });

        Run("关机请求返回 ok 并标记 Shutdown", () =>
        {
            string dir = NewDir();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 1, _ => { });
            var res = Req(backend, "POST", "/api/shutdown", "{}");
            Check(res.Status == 200 && res.Shutdown && Body(res).GetProperty("ok").GetBoolean(), "shutdown");
        });

        Run("真实 Windows 凭据写入/读取/删除（临时目标，不触碰 TERMSRV）", () =>
        {
            string target = "RemoteHelper.SelfTest." + Guid.NewGuid().ToString("N");
            try
            {
                NativeCred.WriteGeneric(target, "self-test-user", "自测口令-123");
                string secret = NativeCred.ReadGeneric(target, out string user);
                Check(user == "self-test-user" && secret == "自测口令-123", "CredWrite/CredRead 往返");
                NativeCred.DeleteGeneric(target);
                bool gone = false;
                try { NativeCred.ReadGeneric(target, out _); } catch (Win32Exception) { gone = true; }
                Check(gone, "CredDelete 后读取不到");
            }
            finally
            {
                try { NativeCred.DeleteGeneric(target); } catch { }
            }
        });

        Console.WriteLine();
        Console.WriteLine("Native backend: " + _passed + " passed, " + _failed + " failed");
        return _failed == 0 ? 0 : 1;
    }
}
