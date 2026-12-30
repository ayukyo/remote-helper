using System.Text.Json;
using RemoteHelper;

internal static class SshForwardTests
{
    private const string Token = "ssh-forward-test-token";
    private const string Host = Backend.ApiHost;

    private static JsonElement Body(ApiResponse response) => JsonDocument.Parse(response.Body).RootElement;
    private static ApiResponse Req(Backend backend, string method, string path, string? body = null)
        => backend.Handle(method, path, Host, null, Token, body);
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("断言失败：" + message);
    }

    private static string AddRecord(Backend backend, object data, int expected = 201)
    {
        ApiResponse response = Req(backend, "POST", "/api/records", JsonSerializer.Serialize(data));
        Check(response.Status == expected, "创建记录返回 " + expected + "：" + response.Body);
        return expected == 201 ? Body(response).GetProperty("record").GetProperty("id").GetString()! : "";
    }

    public static void RunAll(Action<string, Action> run)
    {
        run("SSH 本地转发：模板规范化、持久化、更新校验及 Windows 明确拒绝启用", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "remote-helper-forward-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            int opened = 0;
            IReadOnlyList<SshForwardTemplate>? received = null;
            string? receivedPassword = null;
            var manager = new SshWorkspaceManager(forwardFactory: (_, _, _, password, _, forwards, _, _) =>
            {
                opened++;
                receivedPassword = password;
                received = forwards.Select(item => item.Clone()).ToList();
                return Task.FromResult<ISshWorkspaceSession>(null!);
            });
            manager.Opener = _ => { };
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 1, _ => { }, sshWorkspace: manager);

            object first = new
            {
                name = "  相机 HTTP  ", localPort = "18080", remoteHost = " 192.0.2.10 ", remotePort = "80", ignored = "drop-me",
            };
            object second = new
            {
                name = "IPv6 HTTPS", localPort = 18443, remoteHost = "[2001:db8::9]", remotePort = 443,
            };
            string id = AddRecord(backend, new { host = "192.0.2.70", username = "orbbec", password = "route-password", sshForwards = new[] { first } });
            JsonElement created = Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records").EnumerateArray()
                .Single(item => item.GetProperty("id").GetString() == id);
            JsonElement one = created.GetProperty("sshForwards").EnumerateArray().Single();
            Check(one.GetProperty("name").GetString() == "相机 HTTP" && one.GetProperty("localPort").GetInt32() == 18080
                && one.GetProperty("remoteHost").GetString() == "192.0.2.10" && one.GetProperty("remotePort").GetInt32() == 80,
                "端口接受数字或数字字符串，名称与地址规范化");
            Check(!one.TryGetProperty("ignored", out _), "只公布并保存白名单字段");
            Check(!File.ReadAllText(Path.Combine(dir, "records.json")).Contains("route-password"), "转发配置不使密码落盘明文");

            ApiResponse route = Req(backend, "POST", "/api/records/" + id + "/ssh-workspace");
            Check(route.Status == 409 && Body(route).GetProperty("error").GetProperty("code").GetString() == "SSH_FORWARD_UNSUPPORTED"
                && opened == 0 && received is null && receivedPassword is null, "Windows 明确拒绝启用本地转发，不尝试监听或静默直连");

            ApiResponse changed = Req(backend, "PUT", "/api/records/" + id, JsonSerializer.Serialize(new { sshForwards = new[] { first, second } }));
            Check(changed.Status == 200, "更新多条转发：" + changed.Body);
            JsonElement updated = Body(changed).GetProperty("record").GetProperty("sshForwards").EnumerateArray().ToList()[1];
            Check(updated.GetProperty("remoteHost").GetString() == "2001:db8::9" && updated.GetProperty("localPort").GetInt32() == 18443,
                "IPv6 目标去方括号并保留整数端口");
            ApiResponse renamed = Req(backend, "PUT", "/api/records/" + id, JsonSerializer.Serialize(new { alias = "仅改别名" }));
            Check(renamed.Status == 200 && Body(renamed).GetProperty("record").GetProperty("sshForwards").GetArrayLength() == 2, "未提交 sshForwards 时保留原模板");

            string recordsPath = Path.Combine(dir, "records.json");
            string beforeInvalid = File.ReadAllText(recordsPath);
            object[] badLists =
            {
                new { name = "", localPort = 18081, remoteHost = "192.0.2.10", remotePort = 80 },
                new { name = "   ", localPort = 18081, remoteHost = "192.0.2.10", remotePort = 80 },
                new { name = "x" + new string('a', 40), localPort = 18081, remoteHost = "192.0.2.10", remotePort = 80 },
                new { name = "bad\u0001name", localPort = 18081, remoteHost = "192.0.2.10", remotePort = 80 },
                new object[] { new { name = "Duplicate", localPort = 18081, remoteHost = "192.0.2.10", remotePort = 80 },
                        new { name = "duplicate", localPort = 18082, remoteHost = "192.0.2.10", remotePort = 81 } },
                new object[] { new { name = "same-port", localPort = 18081, remoteHost = "192.0.2.10", remotePort = 80 },
                        new { name = "other", localPort = "18081", remoteHost = "192.0.2.11", remotePort = 81 } },
                new { name = "port-zero", localPort = 0, remoteHost = "192.0.2.10", remotePort = 80 },
                new { name = "port-high", localPort = 65536, remoteHost = "192.0.2.10", remotePort = 80 },
                new { name = "port-bool", localPort = true, remoteHost = "192.0.2.10", remotePort = 80 },
                new { name = "remote-zero", localPort = 18081, remoteHost = "192.0.2.10", remotePort = 0 },
                new { name = "space-host", localPort = 18081, remoteHost = "bad host", remotePort = 80 },
                new { name = "path-host", localPort = 18081, remoteHost = "a/b", remotePort = 80 },
                new { name = "user-host", localPort = 18081, remoteHost = "user@host", remotePort = 80 },
                new { name = "wildcard", localPort = 18081, remoteHost = "0.0.0.0", remotePort = 80 },
                new { name = "wildcard6", localPort = 18081, remoteHost = "::", remotePort = 80 },
                new { name = "empty-host", localPort = 18081, remoteHost = "", remotePort = 80 },
                "not-an-object",
                new { name = "missing-port", localPort = 18081, remoteHost = "192.0.2.10" },
            };
            foreach (object bad in badLists)
            {
                ApiResponse rejected = Req(backend, "PUT", "/api/records/" + id, JsonSerializer.Serialize(new { sshForwards = new[] { bad } }));
                Check(rejected.Status == 400 && File.ReadAllText(recordsPath) == beforeInvalid, "拒绝非法模板且不改变磁盘记录：" + rejected.Body);
            }
            object[] seventeen = Enumerable.Range(1, 17).Select(i => (object)new { name = "f" + i, localPort = 19000 + i, remoteHost = "192.0.2.10", remotePort = 8000 + i }).ToArray();
            foreach (object rawMalformed in new object[] { seventeen, "not-an-array", new { name = "object" }, new object?[] { null }, new { name = "one", localPort = 18081, remoteHost = "192.0.2.10", remotePort = 80, extra = "ok" } })
            {
                int expected = rawMalformed.GetType().GetProperty("extra") is not null ? 200 : 400;
                object malformed = expected == 200 ? new[] { rawMalformed } : rawMalformed;
                ApiResponse rejected = Req(backend, "PUT", "/api/records/" + id, JsonSerializer.Serialize(new { sshForwards = malformed }));
                Check(rejected.Status == expected, "拒绝格式错误或超出数量上限：" + rejected.Body);
            }

            ApiResponse cleared = Req(backend, "PUT", "/api/records/" + id, "{\"sshForwards\":[]}");
            Check(cleared.Status == 200 && Body(cleared).GetProperty("record").GetProperty("sshForwards").GetArrayLength() == 0, "空数组合法清除转发模板");
            string rk = AddRecord(backend, new { kind = "adb-vnc", host = "0123456789ABCDEF" });
            ApiResponse rkUpdate = Req(backend, "PUT", "/api/records/" + rk, JsonSerializer.Serialize(new { sshForwards = new[] { first } }));
            Check(rkUpdate.Status == 400 && rkUpdate.Body.Contains("不支持"), "RK 连接不能保存 SSH 本地转发");
            ApiResponse rkCreate = Req(backend, "POST", "/api/records", JsonSerializer.Serialize(new { kind = "adb-vnc", host = "0123456789ABCDEF", sshForwards = new[] { first } }));
            Check(rkCreate.Status == 400, "RK 创建请求含本地转发被拒绝");
            Check(!File.ReadAllText(backend.LogPath).Contains("route-password"), "日志不记录连接密码");
        });
    }
}
