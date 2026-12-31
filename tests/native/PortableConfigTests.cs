using System.Text.Json;
using RemoteHelper;

internal static class PortableConfigTests
{
    private const string Token = "portable-config-test-token";
    private const string Host = Backend.ApiHost;
    private static ApiResponse Req(Backend backend, string method, string path, string? body = null)
        => backend.Handle(method, path, Host, null, Token, body);
    private static JsonElement Body(ApiResponse response) => JsonDocument.Parse(response.Body).RootElement;
    private static void Check(bool condition, string message) { if (!condition) throw new Exception("断言失败：" + message); }
    private static Backend NewBackend(string dir)
        => new(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 1, _ => { });

    public static void RunAll(Action<string, Action> run)
    {
        run("便携配置：仅导出白名单字段，凭据和平台专属设置不泄漏", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "remote-helper-portable-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            Backend backend = NewBackend(dir);
            string password = "never-export-this-password";
            ApiResponse created = Req(backend, "POST", "/api/records", JsonSerializer.Serialize(new
            {
                alias = "Office Orin", host = "192.0.2.71", port = 3389, username = "orbbec", password,
                group = "Lab", pinned = true, autoPrepare = true, sshForwards = new[] { new { name = "Web", localPort = 18080, remoteHost = "127.0.0.1", remotePort = 80 } },
            }));
            Check(created.Status == 201, "创建导出测试记录：" + created.Body);
            string id = Body(created).GetProperty("record").GetProperty("id").GetString()!;
            Req(backend, "PUT", "/api/records/" + id, JsonSerializer.Serialize(new { sshHostKey = "fixture-fingerprint" }));
            ApiResponse adb = Req(backend, "POST", "/api/records", JsonSerializer.Serialize(new { kind = "adb-vnc", host = "0123456789ABCDEF", alias = "RK Board" }));
            Check(adb.Status == 201, "创建 RK 导出记录");
            ApiResponse exported = Req(backend, "GET", "/api/config/export");
            Check(exported.Status == 200, "导出成功");
            string text = exported.Body;
            foreach (string forbidden in new[] { password, "password", "secret", "Protected", "sshPrivateKey", "sshHostKey", "fixture-fingerprint", "sshJumpHostIds", "sshForwards", "Web", "autoPrepare", "lastConnectedAt", "useCount" })
                Check(!text.Contains(forbidden, StringComparison.Ordinal), "导出不含敏感或运行态字段：" + forbidden);
            JsonElement config = Body(exported).GetProperty("config");
            Check(config.GetProperty("format").GetString() == "remote-helper-config" && config.GetProperty("version").GetInt32() == 1
                && !config.GetProperty("containsSecrets").GetBoolean(), "导出格式和版本明确");
            Check(DateTimeOffset.TryParse(config.GetProperty("exportedAt").GetString(), out _), "导出时间有效");
            JsonElement rows = config.GetProperty("records");
            Check(rows.GetArrayLength() == 2, "导出全部记录");
            JsonElement office = rows[0];
            Check(office.GetProperty("kind").GetString() == "rdp" && office.GetProperty("alias").GetString() == "Office Orin"
                && office.GetProperty("host").GetString() == "192.0.2.71" && office.GetProperty("port").GetInt32() == 3389
                && office.GetProperty("username").GetString() == "orbbec" && office.GetProperty("group").GetString() == "Lab"
                && office.GetProperty("pinned").GetBoolean(), "导出通用连接字段");
            JsonElement rk = rows[1];
            Check(rk.GetProperty("kind").GetString() == "adb-vnc" && rk.GetProperty("host").GetString() == "0123456789ABCDEF"
                && rk.GetProperty("username").GetString() == "" && rk.GetProperty("port").GetInt32() == 5900, "导出 RK 通用字段且不含凭据状态");
        });

        run("便携配置：跨实例幂等导入、去重与不恢复凭据或自动准备", () =>
        {
            string sourceDir = Path.Combine(Path.GetTempPath(), "remote-helper-portable-src-" + Guid.NewGuid().ToString("N"));
            string targetDir = Path.Combine(Path.GetTempPath(), "remote-helper-portable-dst-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(sourceDir);
            Directory.CreateDirectory(targetDir);
            Backend source = NewBackend(sourceDir);
            Check(Req(source, "POST", "/api/records", JsonSerializer.Serialize(new { alias = "Orin", host = "192.0.2.72", port = 3391, username = "orbbec", password = "source-only-password", group = "Lab", pinned = true, autoPrepare = false })).Status == 201, "源 RDP");
            Check(Req(source, "POST", "/api/records", JsonSerializer.Serialize(new { alias = "RK", kind = "adb-vnc", host = "RK-SERIAL-001" })).Status == 201, "源 RK");
            string configText = JsonSerializer.Serialize(Body(Req(source, "GET", "/api/config/export")).GetProperty("config"));
            string payload = JsonSerializer.Serialize(new { config = configText });
            Backend target = NewBackend(targetDir);
            ApiResponse first = Req(target, "POST", "/api/config/import", payload);
            Check(first.Status == 200, "目标导入成功：" + first.Body);
            JsonElement firstBody = Body(first);
            Check(firstBody.GetProperty("added").GetInt32() == 2 && firstBody.GetProperty("skipped").GetInt32() == 0, "首次新增两条");
            JsonElement records = firstBody.GetProperty("records");
            JsonElement rdp = records.EnumerateArray().Single(item => item.GetProperty("kind").GetString() == "rdp");
            Check(rdp.GetProperty("alias").GetString() == "Orin" && rdp.GetProperty("port").GetInt32() == 3391 && rdp.GetProperty("pinned").GetBoolean()
                && !rdp.GetProperty("hasPassword").GetBoolean() && !rdp.GetProperty("hasSshKey").GetBoolean()
                && !rdp.GetProperty("autoPrepare").GetBoolean() && rdp.GetProperty("sshForwards").GetArrayLength() == 0, "导入不复活凭据或需密码的自动准备");
            ApiResponse second = Req(target, "POST", "/api/config/import", payload);
            Check(second.Status == 200 && Body(second).GetProperty("added").GetInt32() == 0 && Body(second).GetProperty("skipped").GetInt32() == 2, "重复导入全部跳过");
            Check(Body(Req(target, "GET", "/api/bootstrap")).GetProperty("records").GetArrayLength() == 2, "重复导入不新增卡片");
            string disk = File.ReadAllText(Path.Combine(targetDir, "records.json"));
            Check(!disk.Contains("source-only-password") && !disk.Contains("PRIVATE KEY"), "目标磁盘没有导入任何凭据内容");
        });

        run("便携配置：格式错误、敏感字段、越界数量与非法记录拒绝且不部分写入", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "remote-helper-portable-invalid-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            Backend backend = NewBackend(dir);
            string Import(string config) => JsonSerializer.Serialize(new { config });
            Check(Req(backend, "POST", "/api/config/import", Import("not json")).Status == 400, "无效 JSON 拒绝");
            Check(Req(backend, "POST", "/api/config/import", Import("{\"format\":\"other\",\"version\":1,\"records\":[]}")).Status == 400, "错误格式拒绝");
            Check(Req(backend, "POST", "/api/config/import", Import("{\"format\":\"remote-helper-config\",\"version\":2,\"records\":[]}")).Status == 400, "错误版本拒绝");
            Check(Req(backend, "POST", "/api/config/import", Import("{\"format\":\"remote-helper-config\",\"version\":1,\"containsSecrets\":true,\"records\":[]}")).Status == 400, "声明含密拒绝");
            Check(Req(backend, "POST", "/api/config/import", Import("{\"format\":\"remote-helper-config\",\"version\":1,\"records\":{}}")).Status == 400, "非数组 records 拒绝");
            Check(Req(backend, "POST", "/api/config/import", Import("{\"format\":\"remote-helper-config\",\"version\":1,\"records\":[],\"padding\":\"" + new string('x', 524289) + "\"}")).Status == 400, "超长文本拒绝");
            string many = JsonSerializer.Serialize(new { format = "remote-helper-config", version = 1, containsSecrets = false, records = Enumerable.Range(0, 501).Select(i => new { alias = "N" + i, host = "192.0.2.1" }).ToArray() });
            Check(Req(backend, "POST", "/api/config/import", Import(many)).Status == 400, "超过500条拒绝");
            string withPassword = JsonSerializer.Serialize(new
            {
                format = "remote-helper-config", version = 1, containsSecrets = false,
                records = new[] { new { alias = "Leak", host = "192.0.2.74", password = "do-not-import" } },
            });
            ApiResponse cred = Req(backend, "POST", "/api/config/import", Import(withPassword));
            Check(cred.Status == 400 && !cred.Body.Contains("do-not-import"), "敏感字段拒绝且不回显");
            foreach (string field in new[] { "passwordProtected", "sshPrivateKeyProtected", "sshKeyPassphraseProtected", "sshPrivateKeyEncrypted", "sshKeyPassphraseEncrypted" })
            {
                string encrypted = JsonSerializer.Serialize(new
                {
                    format = "remote-helper-config", version = 1, containsSecrets = false,
                    records = new Dictionary<string, object> { ["alias"] = "Encrypted", ["host"] = "192.0.2.78", [field] = "ciphertext-from-other-client" },
                });
                ApiResponse rejected = Req(backend, "POST", "/api/config/import", Import(encrypted));
                Check(rejected.Status == 400 && !rejected.Body.Contains("ciphertext-from-other-client"), "跨平台密文字段拒绝且不回显：" + field);
            }
            string partial = JsonSerializer.Serialize(new
            {
                format = "remote-helper-config", version = 1, containsSecrets = false,
                records = new object[] { new { alias = "Should Not Commit", host = "192.0.2.75" }, new { alias = "Broken", host = "bad host" } },
            });
            Check(Req(backend, "POST", "/api/config/import", Import(partial)).Status == 400, "后续非法记录使整批失败");
            Check(Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records").GetArrayLength() == 0, "失败批次不部分写入");
            string duplicates = JsonSerializer.Serialize(new
            {
                format = "remote-helper-config", version = 1, containsSecrets = false,
                records = new[] { new { alias = "A", host = "192.0.2.76" }, new { alias = "B", host = "192.0.2.76" } },
            });
            ApiResponse dedup = Req(backend, "POST", "/api/config/import", Import(duplicates));
            Check(dedup.Status == 200 && Body(dedup).GetProperty("added").GetInt32() == 1 && Body(dedup).GetProperty("skipped").GetInt32() == 1, "批内重复只新增首条");
            ApiResponse extras = Req(backend, "POST", "/api/config/import", Import(JsonSerializer.Serialize(new
            {
                format = "remote-helper-config", version = 1, containsSecrets = false,
                records = new[] { new { alias = "Extras", host = "192.0.2.77", username = "orbbec", autoPrepare = true, sshJumpHostIds = new[] { "missing" }, sshForwards = new[] { new { name = "Ignored", localPort = 18080, remoteHost = "127.0.0.1", remotePort = 80 } }, sshHostKey = "untrusted-pin" } },
            })));
            Check(extras.Status == 200 && Body(extras).GetProperty("added").GetInt32() == 1, "白名单导入不加载平台专属或信任设置");
            JsonElement extra = Body(extras).GetProperty("records").EnumerateArray().Single(item => item.GetProperty("alias").GetString() == "Extras");
            Check(!extra.GetProperty("autoPrepare").GetBoolean() && extra.GetProperty("sshJumpHostIds").GetArrayLength() == 0
                && extra.GetProperty("sshForwards").GetArrayLength() == 0, "导入丢弃自动准备、跳板引用与转发模板");
            Check(!File.ReadAllText(backend.LogPath).Contains("do-not-import"), "日志不记录被拒绝的敏感内容");
            // 在导入前占用临时文件路径，实际触发 SaveState 写入失败；验证磁盘与内存都保持原状。
            int beforeFailedSave = Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records").GetArrayLength();
            string blocker = Path.Combine(dir, "records.json." + Environment.ProcessId + ".tmp");
            Directory.CreateDirectory(blocker);
            ApiResponse failedSave = Req(backend, "POST", "/api/config/import", Import(JsonSerializer.Serialize(new
            {
                format = "remote-helper-config", version = 1, containsSecrets = false,
                records = new[] { new { alias = "Not Persisted", host = "192.0.2.79" } },
            })));
            Check(failedSave.Status == 500, "保存失败以服务端错误返回");
            JsonElement afterFailedSave = Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records");
            Check(afterFailedSave.GetArrayLength() == beforeFailedSave
                && !afterFailedSave.EnumerateArray().Any(item => item.GetProperty("alias").GetString() == "Not Persisted"), "保存失败回滚内存新增项");
            Directory.Delete(blocker);
        });
    }
}
