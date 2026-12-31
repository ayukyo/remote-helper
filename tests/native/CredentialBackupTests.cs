using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RemoteHelper;

internal static class CredentialBackupTests
{
    private const string Token = "credential-backup-test-token";
    private const string Host = Backend.ApiHost;
    private static ApiResponse Req(Backend backend, string method, string path, string? body = null)
        => backend.Handle(method, path, Host, null, Token, body);
    private static JsonElement Body(ApiResponse response) => JsonDocument.Parse(response.Body).RootElement;
    private static void Check(bool condition, string message) { if (!condition) throw new Exception("断言失败：" + message); }
    private static Backend NewBackend(string dir)
        => new(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 1, _ => { });
    private static string NewDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "remote-helper-backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static void RunAll(Action<string, Action> run)
    {
        run("加密备份：口令封装往返、随机盐值、篡改与错误口令均拒绝", () =>
        {
            string passphrase = "correct horse battery staple";
            byte[] plaintext = Encoding.UTF8.GetBytes("private-payload-测试-7");
            string vector = CredentialBackup.Create("remote-helper-cross-language-pass",
                Encoding.UTF8.GetBytes("RemoteHelper cross-language 备份向量 7"),
                Enumerable.Range(0, 16).Select(i => (byte)i).ToArray(), Enumerable.Range(16, 12).Select(i => (byte)i).ToArray());
            Check(vector == "{\"format\":\"remote-helper-backup\",\"version\":1,\"kdf\":\"pbkdf2-sha256\",\"iterations\":600000,\"cipher\":\"aes-256-gcm\",\"salt\":\"AAECAwQFBgcICQoLDA0ODw==\",\"nonce\":\"EBESExQVFhcYGRob\",\"ciphertext\":\"FfOwSgIa7XJuFN48vGqKFlJ4q77m6GiKMBjhecyyPzxdUclawZzoVvPYjmrB/35thYTs3IOrKylvAA==\"}",
                "固定口令/盐值/随机数得到与 Linux 相同的信封");
            Check(Encoding.UTF8.GetString(CredentialBackup.Open(vector, "remote-helper-cross-language-pass"))
                == "RemoteHelper cross-language 备份向量 7", "Windows 可打开 Linux 约定的备份向量");
            string first = CredentialBackup.Create(passphrase, plaintext);
            string second = CredentialBackup.Create(passphrase, plaintext);
            Check(first != second, "每次导出使用新的盐值和随机数");
            Check(!first.Contains("private-payload") && !first.Contains(passphrase), "信封不含明文或口令");
            byte[] opened = CredentialBackup.Open(first, passphrase);
            Check(opened.SequenceEqual(plaintext), "正确口令恢复原字节");
            foreach (string wrong in new[] { "wrong passphrase long enough", "short", new string('x', 1025) })
            {
                bool rejected = false;
                try { CredentialBackup.Open(first, wrong); } catch (ArgumentException) { rejected = true; }
                Check(rejected, "错误或越界口令拒绝");
            }
            using JsonDocument document = JsonDocument.Parse(first);
            var fields = document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetRawText());
            string ciphertextText = fields["ciphertext"].Trim('"');
            int middle = ciphertextText.Length / 2;
            string changed = ciphertextText[..middle] + (ciphertextText[middle] == 'A' ? 'B' : 'A') + ciphertextText[(middle + 1)..];
            fields["ciphertext"] = JsonSerializer.Serialize(changed);
            string tampered = "{" + string.Join(",", fields.Select(pair => JsonSerializer.Serialize(pair.Key) + ":" + pair.Value)) + "}";
            bool tamperRejected = false;
            try { CredentialBackup.Open(tampered, passphrase); } catch (ArgumentException) { tamperRejected = true; }
            Check(tamperRejected, "密文被篡改时认证失败");
        });

        run("加密备份：凭据整批加密导出、预览不写入、确认恢复并保持本地加密", () =>
        {
            string sourceDir = NewDir();
            string targetDir = NewDir();
            Backend source = NewBackend(sourceDir);
            string secret = "backup-only-password-91";
            Check(Req(source, "POST", "/api/records", JsonSerializer.Serialize(new
            {
                alias = "备份 Orin", host = "192.0.2.91", port = 3391, username = "orbbec", password = secret,
                group = "Lab", pinned = true, autoPrepare = false,
            })).Status == 201, "创建源 RDP 凭据");
            Check(Req(source, "POST", "/api/records", JsonSerializer.Serialize(new
            {
                alias = "无密 Win", host = "192.0.2.92", username = "administrator",
            })).Status == 201, "创建无密记录");
            Check(Req(source, "POST", "/api/records", JsonSerializer.Serialize(new
            {
                kind = "adb-vnc", host = "RK-SERIAL-91", alias = "RK 板", pinned = true,
            })).Status == 201, "创建 RK 记录");
            string passphrase = "backup-export-pass-123";
            ApiResponse exported = Req(source, "POST", "/api/backup/export", JsonSerializer.Serialize(new { passphrase }));
            Check(exported.Status == 200, "导出加密备份：" + exported.Body);
            Check(!exported.Body.Contains(secret) && !exported.Body.Contains(passphrase), "响应不回显凭据或独立口令");
            JsonElement envelope = Body(exported).GetProperty("backup");
            Check(envelope.GetProperty("format").GetString() == "remote-helper-backup"
                && envelope.GetProperty("version").GetInt32() == 1
                && envelope.GetProperty("kdf").GetString() == "pbkdf2-sha256"
                && envelope.GetProperty("iterations").GetInt32() == 600000
                && envelope.GetProperty("cipher").GetString() == "aes-256-gcm", "信封算法与版本明确");
            byte[] payload = CredentialBackup.Open(envelope.GetRawText(), passphrase);
            try
            {
                using JsonDocument document = JsonDocument.Parse(payload);
                JsonElement rows = document.RootElement.GetProperty("records");
                Check(rows.GetArrayLength() == 3, "加密载荷包含全部连接");
                JsonElement first = rows[0];
                Check(first.GetProperty("password").GetString() == secret && first.GetProperty("port").GetInt32() == 3391
                    && first.GetProperty("autoPrepare").GetBoolean() == false, "载荷保留连接设置与凭据");
                Check(rows[1].GetProperty("password").GetString() == "" && rows[2].GetProperty("password").GetString() == "", "无凭据记录明确为空");
            }
            finally { CryptographicOperations.ZeroMemory(payload); }

            string backupText = envelope.GetRawText();
            Backend target = NewBackend(targetDir);
            Check(Req(target, "POST", "/api/records", JsonSerializer.Serialize(new
            {
                alias = "已有同目标", host = "192.0.2.92", username = "other", password = "keep-existing-password",
            })).Status == 201, "目标已有同目标连接");
            string restoreBody(bool confirmed) => JsonSerializer.Serialize(new { backup = backupText, passphrase, confirmed });
            ApiResponse preview = Req(target, "POST", "/api/backup/restore", restoreBody(false));
            Check(preview.Status == 200, "预览恢复成功：" + preview.Body);
            JsonElement previewBody = Body(preview);
            Check(!previewBody.GetProperty("confirmed").GetBoolean() && previewBody.GetProperty("added").GetInt32() == 0
                && previewBody.GetProperty("willAdd").GetInt32() == 2 && previewBody.GetProperty("skipped").GetInt32() == 1
                && previewBody.GetProperty("total").GetInt32() == 3 && previewBody.GetProperty("records").ValueKind == JsonValueKind.Null,
                "预览返回计数但不返回新记录");
            Check(Body(Req(target, "GET", "/api/bootstrap")).GetProperty("records").GetArrayLength() == 1, "预览不写入状态");
            ApiResponse confirmed = Req(target, "POST", "/api/backup/restore", restoreBody(true));
            Check(confirmed.Status == 200, "确认恢复成功：" + confirmed.Body);
            JsonElement confirmedBody = Body(confirmed);
            Check(confirmedBody.GetProperty("confirmed").GetBoolean() && confirmedBody.GetProperty("added").GetInt32() == 2
                && confirmedBody.GetProperty("skipped").GetInt32() == 1 && confirmedBody.GetProperty("records").GetArrayLength() == 3,
                "确认后只新增缺失目标");
            Check(confirmedBody.GetProperty("records").EnumerateArray().Count(r => r.GetProperty("hasPassword").GetBoolean()) == 2,
                "凭据加密保存在本机");
            string disk = File.ReadAllText(Path.Combine(targetDir, "records.json"));
            Check(!disk.Contains(secret) && !disk.Contains("keep-existing-password") && !disk.Contains(backupText), "目标磁盘无明文密码或可移植备份信封");
            Check(!Body(confirmed).ToString().Contains(secret), "恢复响应不回显密码");

            string secondPassphrase = "verify-target-pass-456";
            ApiResponse reexport = Req(target, "POST", "/api/backup/export", JsonSerializer.Serialize(new { passphrase = secondPassphrase }));
            Check(reexport.Status == 200, "目标可重新导出解密验证");
            byte[] verify = CredentialBackup.Open(Body(reexport).GetProperty("backup").GetRawText(), secondPassphrase);
            try
            {
                using JsonDocument document = JsonDocument.Parse(verify);
                JsonElement[] rows = document.RootElement.GetProperty("records").EnumerateArray().ToArray();
                Check(rows.Any(r => r.TryGetProperty("alias", out JsonElement a) && a.GetString() == "已有同目标"),
                    "重新导出的记录保留别名：" + string.Join(",", rows.Select(r => r.ToString())));
                Check(rows.Any(r => r.GetProperty("alias").GetString() == "备份 Orin"),
                    "恢复的记录保留别名：" + string.Join(",", rows.Select(r => r.GetProperty("alias").GetString())));
                Check(rows.Single(r => r.GetProperty("alias").GetString() == "已有同目标").GetProperty("password").GetString() == "keep-existing-password",
                    "重复目标不覆盖已有凭据");
                JsonElement restored = rows.Single(r => r.GetProperty("alias").GetString() == "备份 Orin");
                Check(restored.GetProperty("password").GetString() == secret && restored.GetProperty("pinned").GetBoolean()
                    && restored.GetProperty("group").GetString() == "Lab" && restored.GetProperty("port").GetInt32() == 3391,
                    "恢复的密码和设置可用于后续本机解密");
            }
            finally { CryptographicOperations.ZeroMemory(verify); }
            ApiResponse again = Req(target, "POST", "/api/backup/restore", restoreBody(true));
            Check(again.Status == 200 && Body(again).GetProperty("added").GetInt32() == 0
                && Body(again).GetProperty("skipped").GetInt32() == 3, "重复恢复全部跳过");
            string log = File.ReadAllText(target.LogPath);
            Check(!log.Contains(secret) && !log.Contains(passphrase) && !log.Contains(secondPassphrase), "日志不记录凭据或备份口令");

            ApiResponse wrong = Req(target, "POST", "/api/backup/restore", JsonSerializer.Serialize(new { backup = backupText, passphrase = "incorrect-backup-pass-789", confirmed = true }));
            Check(wrong.Status == 400 && wrong.Body.Contains("口令不正确") && !wrong.Body.Contains("incorrect-backup-pass-789")
                && Body(Req(target, "GET", "/api/bootstrap")).GetProperty("records").GetArrayLength() == 3, "错误口令不恢复且不回显输入");
            Check(Req(target, "POST", "/api/backup/export", JsonSerializer.Serialize(new { passphrase = "too-short" })).Status == 400,
                "导出拒绝弱长度口令");
            Check(Req(target, "POST", "/api/backup/export", "not-json").Status == 400, "非法请求拒绝");
        });
    }
}
