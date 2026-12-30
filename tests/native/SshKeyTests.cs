using System.Security.Cryptography;
using System.Text.Json;
using RemoteHelper;
using Renci.SshNet;

internal static class SshKeyTests
{
    private const string Token = "ssh-key-test-token";
    private const string Host = Backend.ApiHost;

    private static JsonElement Body(ApiResponse response) => JsonDocument.Parse(response.Body).RootElement;

    private static ApiResponse Req(Backend backend, string method, string path, string? body = null)
        => backend.Handle(method, path, Host, null, Token, body);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("断言失败：" + message);
    }

    public static void RunAll(Action<string, Action> run)
    {
        run("SSH 密钥：解析加密 PEM、错误口令脱敏、私钥认证类型与仅密钥连接", () =>
        {
            using RSA rsa = RSA.Create(2048);
            string clearPem = rsa.ExportRSAPrivateKeyPem();
            string encryptedPem = rsa.ExportEncryptedPkcs8PrivateKeyPem("key phrase",
                new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 10000));
            SshWorkspaceManager.ValidatePrivateKey(clearPem, "");
            SshWorkspaceManager.ValidatePrivateKey(encryptedPem, "key phrase");
            foreach ((string key, string phrase) in new[] { ("not a private key", ""), (encryptedPem, "wrong phrase") })
            {
                bool invalid = false;
                try { SshWorkspaceManager.ValidatePrivateKey(key, phrase); }
                catch (SshWorkspaceException ex) { invalid = ex.Code == "SSH_KEY_INVALID" && !ex.Message.Contains("BEGIN PRIVATE KEY") && !ex.Message.Contains("wrong phrase"); }
                Check(invalid, "无效私钥或错误口令映射为 SSH_KEY_INVALID 且不回显输入");
            }
            AuthenticationMethod auth = SshWorkspaceManager.BuildAuthentication("orbbec", "", encryptedPem, "key phrase");
            Check(auth is PrivateKeyAuthenticationMethod, "提供私钥时构造 PrivateKeyAuthenticationMethod");
            Check(SshWorkspaceManager.BuildAuthentication("orbbec", "password", "", "") is PasswordAuthenticationMethod,
                "未提供私钥时保持密码认证");

            int calls = 0;
            string? receivedPassword = null;
            var manager = new SshWorkspaceManager(factory: (_, _, _, password, _, _, _) =>
            {
                calls++;
                receivedPassword = password;
                return Task.FromResult<ISshWorkspaceSession>(null!);
            });
            manager.Opener = _ => { };
            var record = new Record { Kind = Backend.RdpKind, Host = "192.0.2.61", Username = "orbbec" };
            manager.OpenAsync(record, "", clearPem, "", _ => { }).GetAwaiter().GetResult();
            Check(calls == 1 && receivedPassword == "", "仅私钥且无密码可通过 SSH 凭据守卫，不把私钥当密码传递");
            bool missing = false;
            try { manager.OpenAsync(record, "", "", "", _ => { }).GetAwaiter().GetResult(); }
            catch (SshWorkspaceException ex) { missing = ex.Code == "SSH_CREDENTIALS_MISSING"; }
            Check(missing && calls == 1, "既无密码也无私钥仍拒绝");
        });

        run("SSH 密钥：后端校验、加密保存、只下发元数据、替换口令与清除", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "remote-helper-key-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            using RSA rsa = RSA.Create(2048);
            string clearPem = rsa.ExportRSAPrivateKeyPem();
            string encryptedPem = rsa.ExportEncryptedPkcs8PrivateKeyPem("key phrase",
                new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 10000));
            int routeCalls = 0;
            string? routePassword = null;
            var manager = new SshWorkspaceManager(factory: (_, _, _, password, _, _, _) =>
            {
                routeCalls++;
                routePassword = password;
                return Task.FromResult<ISshWorkspaceSession>(null!);
            });
            manager.Opener = _ => { };
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 1, _ => { }, sshWorkspace: manager);

            ApiResponse bad = Req(backend, "POST", "/api/records", JsonSerializer.Serialize(new { host = "192.0.2.62", username = "orbbec", sshPrivateKey = "not a private key" }));
            Check(bad.Status == 400 && !bad.Body.Contains("not a private key"), "无效私钥 400 且不返回内容");
            ApiResponse noUser = Req(backend, "POST", "/api/records", JsonSerializer.Serialize(new { host = "192.0.2.62", sshPrivateKey = clearPem }));
            Check(noUser.Status == 400 && noUser.Body.Contains("用户名"), "仅有私钥缺少用户名被拒绝");
            ApiResponse noKey = Req(backend, "POST", "/api/records", JsonSerializer.Serialize(new { host = "192.0.2.62", username = "orbbec", sshKeyPassphrase = "key phrase" }));
            Check(noKey.Status == 400 && noKey.Body.Contains("口令"), "口令不得脱离私钥保存");

            ApiResponse created = Req(backend, "POST", "/api/records", JsonSerializer.Serialize(new
            {
                host = "192.0.2.62", username = "orbbec", sshPrivateKey = encryptedPem, sshKeyPassphrase = "key phrase",
            }));
            Check(created.Status == 201, "加密私钥可创建记录：" + created.Body);
            JsonElement record = Body(created).GetProperty("record");
            string id = record.GetProperty("id").GetString()!;
            Check(record.GetProperty("hasSshKey").GetBoolean() && record.GetProperty("hasSshKeyPassphrase").GetBoolean()
                && !record.GetProperty("hasPassword").GetBoolean(), "公开元数据仅报告已保存标志");
            Check(!created.Body.Contains("PRIVATE KEY") && !created.Body.Contains("key phrase"), "创建响应不回传私钥或口令");
            string recordsPath = Path.Combine(dir, "records.json");
            string disk = File.ReadAllText(recordsPath);
            Check(!disk.Contains("PRIVATE KEY") && !disk.Contains("key phrase") && disk.Contains("sshPrivateKeyProtected"), "记录库只有加密密文");
            string boot = Req(backend, "GET", "/api/bootstrap").Body;
            Check(!boot.Contains("PRIVATE KEY") && !boot.Contains("key phrase"), "读取列表不回传私钥或口令");

            ApiResponse opened = Req(backend, "POST", "/api/records/" + id + "/ssh-workspace");
            Check(opened.Status == 200 && routeCalls == 1 && routePassword == "", "仅保存私钥的记录可打开 SSH 工作台且不解密出空密码报错");
            ApiResponse changed = Req(backend, "PUT", "/api/records/" + id, JsonSerializer.Serialize(new { sshPrivateKey = clearPem }));
            Check(changed.Status == 200 && !Body(changed).GetProperty("record").GetProperty("hasSshKeyPassphrase").GetBoolean(), "替换无口令私钥会清除旧口令");
            string beforeFailed = File.ReadAllText(recordsPath);
            ApiResponse phrase = Req(backend, "PUT", "/api/records/" + id, JsonSerializer.Serialize(new { sshKeyPassphrase = "new phrase" }));
            Check(phrase.Status == 400, "给未加密私钥添加口令被拒绝");
            string afterFailed = File.ReadAllText(recordsPath);
            Check(afterFailed == beforeFailed, "失败更新不改变磁盘记录");
            ApiResponse cleared = Req(backend, "PUT", "/api/records/" + id, JsonSerializer.Serialize(new { sshPrivateKey = "" }));
            JsonElement clearedRecord = Body(cleared).GetProperty("record");
            Check(cleared.Status == 200 && !clearedRecord.GetProperty("hasSshKey").GetBoolean() && !clearedRecord.GetProperty("hasSshKeyPassphrase").GetBoolean(), "清除私钥同时清除口令");
            ApiResponse missing = Req(backend, "POST", "/api/records/" + id + "/ssh-workspace");
            Check(missing.Status == 409 && Body(missing).GetProperty("error").GetProperty("code").GetString() == "SSH_CREDENTIALS_MISSING" && routeCalls == 1, "清除后无法仅凭密钥打开 SSH");
            ApiResponse rk = Req(backend, "POST", "/api/records", JsonSerializer.Serialize(new { kind = "adb-vnc", host = "0123456789ABCDEF", sshPrivateKey = clearPem }));
            Check(rk.Status == 400, "RK 记录不接受 SSH 私钥字段");
            string allLogs = File.ReadAllText(backend.LogPath);
            Check(!allLogs.Contains("PRIVATE KEY") && !allLogs.Contains("key phrase") && !allLogs.Contains("new phrase"), "日志不泄露私钥或口令");
            Check(!afterFailed.Contains("new phrase"), "失败更新不保存口令");
        });
    }
}
