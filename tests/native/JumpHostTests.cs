using System.Text.Json;
using RemoteHelper;

internal static class JumpHostTests
{
    private const string Token = "jump-test-token";
    private const string Host = Backend.ApiHost;

    private static JsonElement Body(ApiResponse response) => JsonDocument.Parse(response.Body).RootElement;

    private static ApiResponse Req(Backend backend, string method, string path, string? body = null)
        => backend.Handle(method, path, Host, null, Token, body);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("断言失败：" + message);
    }

    private static string AddRecord(Backend backend, string json)
    {
        ApiResponse response = Req(backend, "POST", "/api/records", json);
        Check(response.Status == 201, "创建记录成功：" + response.Body);
        return Body(response).GetProperty("record").GetProperty("id").GetString()!;
    }

    public static void RunAll(Action<string, Action> run)
    {
        run("SSH 跳板机：Windows 明确拒绝、配置校验、引用保护与清空后恢复直连", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "remote-helper-jump-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var captured = new List<(string host, string password, IReadOnlyList<SshWorkspaceHop> hops)>();
            var manager = new SshWorkspaceManager(jumpFactory: (host, port, user, password, pin, jumps, accept, ct) =>
            {
                captured.Add((host, password, jumps.ToArray()));
                return Task.FromResult<ISshWorkspaceSession>(null!);
            });
            manager.Opener = _ => { };
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"),
                (_, _, _) => { }, _ => 1, _ => { }, sshWorkspace: manager);

            string first = AddRecord(backend, JsonSerializer.Serialize(new { alias = "边界一", host = "192.0.2.61", username = "jump-one", password = "jump-password-one" }));
            string second = AddRecord(backend, JsonSerializer.Serialize(new { alias = "边界二", host = "192.0.2.62", username = "jump-two", password = "jump-password-two" }));
            ApiResponse created = Req(backend, "POST", "/api/records", JsonSerializer.Serialize(new
            {
                alias = "内网目标", host = "192.0.2.63", username = "target", password = "target-password",
                sshJumpHostIds = new[] { first, second },
            }));
            Check(created.Status == 201, "带跳板机的记录可以创建：" + created.Body);
            string target = Body(created).GetProperty("record").GetProperty("id").GetString()!;
            Check(created.Body.Contains(first) && created.Body.Contains(second) && !created.Body.Contains("jump-password"),
                "公开记录只返回跳板机顺序标识，不返回跳板机密码");

            ApiResponse opened = Req(backend, "POST", "/api/records/" + target + "/ssh-workspace");
            Check(opened.Status == 409 && Body(opened).GetProperty("error").GetProperty("code").GetString() == "SSH_JUMP_UNSUPPORTED" && captured.Count == 0,
                "Windows 客户端明确拒绝经跳板机打开且不启动连接：" + opened.Body);

            ApiResponse reordered = Req(backend, "PUT", "/api/records/" + target, JsonSerializer.Serialize(new { sshJumpHostIds = new[] { second, first } }));
            Check(reordered.Status == 200 && Body(reordered).GetProperty("record").GetProperty("sshJumpHostIds")[0].GetString() == second,
                "跳板机顺序可编辑并持久化");
            ApiResponse reopened = Req(backend, "POST", "/api/records/" + target + "/ssh-workspace");
            Check(reopened.Status == 409 && captured.Count == 0, "调整顺序后 Windows 仍不允许使用跳板机");

            ApiResponse duplicate = Req(backend, "PUT", "/api/records/" + target, JsonSerializer.Serialize(new { sshJumpHostIds = new[] { first, first } }));
            Check(duplicate.Status == 400 && Body(duplicate).GetProperty("error").GetProperty("message").GetString()!.Contains("重复"),
                "同一跳板机不可重复");
            ApiResponse self = Req(backend, "PUT", "/api/records/" + target, JsonSerializer.Serialize(new { sshJumpHostIds = new[] { target } }));
            Check(self.Status == 400 && Body(self).GetProperty("error").GetProperty("message").GetString()!.Contains("本身"),
                "连接不能引用自身作跳板机");
            ApiResponse missing = Req(backend, "PUT", "/api/records/" + target, JsonSerializer.Serialize(new { sshJumpHostIds = new[] { "r-missing" } }));
            Check(missing.Status == 400 && Body(missing).GetProperty("error").GetProperty("message").GetString()!.Contains("不存在"),
                "不存在的跳板机被拒绝");
            string uncredentialed = AddRecord(backend, JsonSerializer.Serialize(new { alias = "无凭据", host = "192.0.2.64", username = "jump-empty" }));
            ApiResponse noCreds = Req(backend, "PUT", "/api/records/" + target, JsonSerializer.Serialize(new { sshJumpHostIds = new[] { uncredentialed } }));
            Check(noCreds.Status == 400 && Body(noCreds).GetProperty("error").GetProperty("message").GetString()!.Contains("凭据"),
                "无登录凭据的跳板机被拒绝");
            ApiResponse malformed = Req(backend, "PUT", "/api/records/" + target, JsonSerializer.Serialize(new { sshJumpHostIds = "r-one" }));
            Check(malformed.Status == 400, "跳板机列表不是数组时被拒绝");

            ApiResponse removeUsed = Req(backend, "DELETE", "/api/records/" + first);
            Check(removeUsed.Status == 400 && Body(removeUsed).GetProperty("error").GetProperty("message").GetString()!.Contains("跳板机"),
                "被其他连接引用的跳板机记录不能删除");
            ApiResponse clearCreds = Req(backend, "PUT", "/api/records/" + first, JsonSerializer.Serialize(new { password = "" }));
            Check(clearCreds.Status == 400 && Body(clearCreds).GetProperty("error").GetProperty("message").GetString()!.Contains("跳板机"),
                "被引用的跳板机不能移除全部登录凭据");
            Check(Req(backend, "PUT", "/api/records/" + target, JsonSerializer.Serialize(new { sshJumpHostIds = Array.Empty<string>() })).Status == 200,
                "可清空目标连接的跳板机");
            Check(Req(backend, "DELETE", "/api/records/" + first).Status == 200, "解除引用后可删除跳板机记录");
            Check(Req(backend, "DELETE", "/api/records/" + second).Status == 200, "可删除另一台不再引用的跳板机");
            Check(Req(backend, "POST", "/api/records/" + target + "/ssh-workspace").Status == 200 && captured.Count == 1 && captured[0].hops.Count == 0,
                "清空跳板机后恢复直连目标");
            Check(!File.ReadAllText(backend.LogPath).Contains("jump-password") && !File.ReadAllText(backend.LogPath).Contains("target-password"),
                "日志不泄露目标或跳板机密码");
        });
    }
}
