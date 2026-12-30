using System.Text.Json;
using RemoteHelper;

internal static class LiveDiagnosticsTests
{
    // Explicit opt-in: the normal suite never contacts a device or reads secrets.
    public static void RunAll(Action<string, Action> run)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("REMOTE_HELPER_DIAG_E2E"), "1", StringComparison.Ordinal)) return;
        run("真机只读连接诊断与脱敏导出：经生产 Backend 获取实际端口状态且产物不含凭据", () =>
        {
            string host = Environment.GetEnvironmentVariable("REMOTE_HELPER_DEVICE_HOST") ?? "";
            string expectedHost = Environment.GetEnvironmentVariable("REMOTE_HELPER_DEVICE_EXPECTED_HOST") ?? "";
            string user = Environment.GetEnvironmentVariable("REMOTE_HELPER_DEVICE_USER") ?? "";
            string password = Environment.GetEnvironmentVariable("REMOTE_HELPER_DEVICE_PASSWORD") ?? "";
            if (host.Length == 0 || expectedHost.Length == 0 || user.Length == 0 || password.Length == 0)
                throw new InvalidOperationException("Explicit diagnostics E2E requires host, expected host, user and password env vars.");
            if (!string.Equals(host, expectedHost, StringComparison.Ordinal))
                throw new InvalidOperationException("Diagnostics E2E host must exactly match the explicitly authorized host.");

            const string token = "live-diagnostics-e2e-token";
            string directory = Path.Combine(Path.GetTempPath(), "remote-helper-live-diagnostics-" + Guid.NewGuid().ToString("N"));
            try
            {
                var backend = new Backend(directory, token, Path.Combine(directory, "missing-seed.json"));
                ApiResponse created = backend.Handle("POST", "/api/records", Backend.ApiHost, null, token,
                    JsonSerializer.Serialize(new { host, alias = "Live diagnostics", username = user, password, autoPrepare = true }));
                if (created.Status != 201) throw new Exception("Live diagnostics record creation failed: HTTP " + created.Status);
                string id;
                using (JsonDocument createdJson = JsonDocument.Parse(created.Body))
                    id = createdJson.RootElement.GetProperty("record").GetProperty("id").GetString() ?? throw new Exception("Missing record id.");

                ApiResponse diagnosed = backend.Handle("POST", "/api/records/" + id + "/diagnose", Backend.ApiHost, null, token, "{}");
                if (diagnosed.Status != 200) throw new Exception("Live diagnostics failed: HTTP " + diagnosed.Status);
                ApiResponse exported = backend.Handle("POST", "/api/records/" + id + "/diagnostic-export", Backend.ApiHost, null, token, "{}");
                if (exported.Status != 200) throw new Exception("Live diagnostic export failed: HTTP " + exported.Status);

                using JsonDocument document = JsonDocument.Parse(diagnosed.Body);
                JsonElement report = document.RootElement.GetProperty("report");
                string summary = report.GetProperty("summary").GetString() ?? "";
                string checks = string.Join(",", report.GetProperty("checks").EnumerateArray()
                    .Select(item => item.GetProperty("id").GetString() + "=" + item.GetProperty("status").GetString()));
                if (summary != "ok") throw new Exception("Live authorized device was not healthy: summary=" + summary + " checks=" + checks);
                if (report.GetProperty("history").GetArrayLength() != 0) throw new Exception("Fresh diagnostics history should be empty before a connection attempt.");

                using JsonDocument export = JsonDocument.Parse(exported.Body);
                string path = export.RootElement.GetProperty("path").GetString() ?? "";
                if (!File.Exists(path)) throw new Exception("Live diagnostic export was not written.");
                string exportedText = export.RootElement.GetProperty("text").GetString() ?? "";
                foreach (string content in new[] { diagnosed.Body, exportedText, File.ReadAllText(path), File.ReadAllText(backend.LogPath) })
                {
                    if (content.Contains(host, StringComparison.Ordinal) || content.Contains(user, StringComparison.Ordinal) ||
                        content.Contains(password, StringComparison.Ordinal) || content.Contains("Live diagnostics", StringComparison.Ordinal))
                        throw new Exception("Live diagnostics output exposed sensitive record or credential data.");
                }
                Console.WriteLine("        verified live connection health: summary=" + summary + " checks=" + checks + "; redacted export written.");
            }
            finally
            {
                try { if (Directory.Exists(directory)) Directory.Delete(directory, true); } catch { }
            }
        });
    }
}
