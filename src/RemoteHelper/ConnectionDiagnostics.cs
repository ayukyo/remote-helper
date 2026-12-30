using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RemoteHelper;

internal sealed class DiagnosticCheck
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("status")] public string Status { get; init; } = "info";
}

internal sealed class DiagnosticAttempt
{
    [JsonPropertyName("at")] public long At { get; init; }
    [JsonPropertyName("outcome")] public string Outcome { get; init; } = "failure";
    [JsonPropertyName("mode")] public string Mode { get; init; } = "direct";
    [JsonPropertyName("code")] public string Code { get; init; } = "";
    [JsonPropertyName("stage")] public string Stage { get; init; } = "";
    [JsonPropertyName("durationMs")] public long DurationMs { get; init; }
}

internal sealed class DiagnosticReport
{
    [JsonPropertyName("recordId")] public string RecordId { get; init; } = "";
    [JsonPropertyName("generatedAt")] public long GeneratedAt { get; init; }
    [JsonPropertyName("kind")] public string Kind { get; init; } = "";
    [JsonPropertyName("summary")] public string Summary { get; init; } = "ok";
    [JsonPropertyName("checks")] public List<DiagnosticCheck> Checks { get; init; } = new();
    [JsonPropertyName("history")] public List<DiagnosticAttempt> History { get; init; } = new();
}

internal sealed class DiagnosticExport
{
    [JsonPropertyName("path")] public string Path { get; init; } = "";
    [JsonPropertyName("text")] public string Text { get; init; } = "";
}

/// <summary>
/// 连接诊断只保存状态、错误码与耗时，不接触明文密码或密钥。
/// 最近历史与脱敏文本都按同一白名单字段生成，避免把异常消息或记录密文带出。
/// </summary>
internal sealed class ConnectionDiagnostics
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private static readonly Regex SafeToken = new("^[A-Z0-9_]{1,48}$", RegexOptions.CultureInvariant);
    private static readonly Regex SafeStageToken = new("^[a-z][a-z0-9_-]{0,31}$", RegexOptions.CultureInvariant);
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly string _file;
    private readonly Func<string, int, CancellationToken, Task<bool>> _tcpProbe;
    private readonly Func<Record, string>? _adbProbe;
    private readonly Func<long> _now;
    private readonly Dictionary<string, List<DiagnosticAttempt>> _history = new(StringComparer.Ordinal);

    private sealed class Persisted
    {
        [JsonPropertyName("version")] public int Version { get; set; } = 1;
        [JsonPropertyName("records")] public Dictionary<string, List<DiagnosticAttempt>> Records { get; set; } = new(StringComparer.Ordinal);
    }

    public ConnectionDiagnostics(string dataDir,
        Func<string, int, CancellationToken, Task<bool>> tcpProbe,
        Func<Record, string>? adbProbe = null,
        Func<long>? now = null)
    {
        _directory = System.IO.Path.Combine(dataDir, "diagnostics");
        _file = System.IO.Path.Combine(dataDir, "diagnostics.json");
        _tcpProbe = tcpProbe ?? throw new ArgumentNullException(nameof(tcpProbe));
        _adbProbe = adbProbe;
        _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        try
        {
            if (!File.Exists(_file)) return;
            Persisted? saved = JsonSerializer.Deserialize<Persisted>(File.ReadAllText(_file, Encoding.UTF8), JsonOptions);
            if (saved?.Records is null) return;
            foreach (var pair in saved.Records)
            {
                if (!string.IsNullOrWhiteSpace(pair.Key) && pair.Value is not null)
                    _history[pair.Key] = pair.Value.Take(10).Select(SafeAttempt).ToList();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 损坏的历史文件不能阻止应用启动；后续诊断会重新建立文件。
            _history.Clear();
        }
    }

    public void RecordAttempt(string recordId, bool success, string? code, string? stage, long durationMs, string mode)
    {
        if (string.IsNullOrWhiteSpace(recordId)) return;
        DiagnosticAttempt entry = SafeAttempt(new DiagnosticAttempt
        {
            At = _now(),
            Outcome = success ? "success" : "failure",
            Mode = mode,
            Code = success ? "" : Safe(code, "CONNECT_FAILED"),
            Stage = SafeStage(stage),
            DurationMs = Math.Max(0, durationMs),
        });
        lock (_gate)
        {
            if (!_history.TryGetValue(recordId, out List<DiagnosticAttempt>? entries))
                _history[recordId] = entries = new List<DiagnosticAttempt>();
            entries.Insert(0, entry);
            if (entries.Count > 10) entries.RemoveRange(10, entries.Count - 10);
            SaveLocked();
        }
    }

    public DiagnosticReport History(string recordId, string kind)
    {
        lock (_gate)
        {
            List<DiagnosticAttempt> entries = _history.TryGetValue(recordId, out List<DiagnosticAttempt>? found)
                ? found.ToList() : new List<DiagnosticAttempt>();
            return new DiagnosticReport { RecordId = recordId, GeneratedAt = _now(), Kind = kind, History = entries };
        }
    }

    public void RemoveHistory(string recordId)
    {
        lock (_gate)
        {
            if (!_history.Remove(recordId)) return;
            SaveLocked();
        }
    }

    public async Task<DiagnosticReport> DiagnoseAsync(Record record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        List<DiagnosticCheck> checks = new();
        if (record.Kind == Backend.AdbVncKind)
        {
            string status = "warn";
            if (_adbProbe is not null)
            {
                try
                {
                    string state = (_adbProbe(record) ?? "").Trim().ToLowerInvariant();
                    status = state == "device" ? "ok" : state is "offline" or "unauthorized" or "no devices" ? "error" : "warn";
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    status = "warn";
                }
            }
            checks.Add(new DiagnosticCheck { Id = "adb-device", Status = status });
        }
        else
        {
            bool savedPassword = !string.IsNullOrEmpty(record.PasswordProtected);
            checks.Add(new DiagnosticCheck { Id = "credentials", Status = savedPassword ? "ok" : "warn" });
            checks.Add(new DiagnosticCheck { Id = "auto-prepare", Status = record.AutoPrepare ? "ok" : "info" });
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(2800));
            Task<bool?> rdp = Probe(record.Host, record.Port, timeout.Token);
            Task<bool?> ssh = Probe(record.Host, 22, timeout.Token);
            bool? rdpOpen = await rdp.ConfigureAwait(false);
            bool? sshOpen = await ssh.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            checks.Add(new DiagnosticCheck { Id = "rdp-tcp", Status = rdpOpen == true ? "ok" : rdpOpen == false ? "error" : "warn" });
            checks.Add(new DiagnosticCheck { Id = "ssh-tcp", Status = sshOpen == true ? "ok" : sshOpen == false && record.AutoPrepare ? "error" : "warn" });
        }
        string summary = checks.Any(c => c.Status == "error") ? "error"
            : checks.Any(c => c.Status == "warn") ? "warning" : "ok";
        lock (_gate)
        {
            return new DiagnosticReport
            {
                RecordId = record.Id,
                GeneratedAt = _now(),
                Kind = record.Kind,
                Summary = summary,
                Checks = checks,
                History = _history.TryGetValue(record.Id, out List<DiagnosticAttempt>? entries)
                    ? entries.ToList() : new List<DiagnosticAttempt>(),
            };
        }
    }

    private async Task<bool?> Probe(string host, int port, CancellationToken ct)
    {
        try
        {
            if (port <= 0 || port > 65535) return false;
            return await _tcpProbe(host, port, ct).WaitAsync(ct).ConfigureAwait(false) ? true : false;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or SocketException or ArgumentException)
        {
            return null;
        }
    }

    public DiagnosticExport Export(Record record, DiagnosticReport report, string version)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(report);
        StringBuilder text = new();
        text.AppendLine("# Remote Helper 连接诊断报告（脱敏）");
        text.AppendLine();
        text.AppendLine("- 生成时间（UTC）：" + DateTimeOffset.FromUnixTimeMilliseconds(report.GeneratedAt).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        text.AppendLine("- 客户端版本：" + SafeVersion(version));
        text.AppendLine("- 连接类型：" + (record.Kind == Backend.AdbVncKind ? "RK USB ADB · VNC" : "Windows 远程桌面"));
        text.AppendLine("- 设备别名：" + MaskLabel(record.Alias));
        text.AppendLine("- 目标：" + MaskHost(record.Host) + ":" + record.Port);
        text.AppendLine("- 用户名：" + MaskLabel(record.Username));
        text.AppendLine("- 综合结论：" + SummaryLabel(report.Summary));
        text.AppendLine();
        text.AppendLine("## 检查项");
        foreach (DiagnosticCheck check in report.Checks)
            text.AppendLine("- [" + SummaryLabel(check.Status) + "] " + CheckLabel(check.Id));
        text.AppendLine();
        text.AppendLine("## 最近连接（最多 10 条，最新在前）");
        if (report.History.Count == 0) text.AppendLine("- 暂无记录");
        foreach (DiagnosticAttempt item in report.History.Take(10))
        {
            DateTime when = DateTimeOffset.FromUnixTimeMilliseconds(item.At).UtcDateTime;
            string outcome = item.Outcome == "success" ? "成功" : "失败";
            string mode = item.Mode switch { "prepare" => "自动准备", "adb" => "ADB", _ => "直接连接" };
            string code = string.IsNullOrEmpty(item.Code) ? "" : " · " + item.Code;
            string stage = string.IsNullOrEmpty(item.Stage) ? "" : " · " + item.Stage;
            text.AppendLine("- " + when.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC · " + outcome + " · " + mode + code + stage + " · " + item.DurationMs + " ms");
        }
        text.AppendLine();
        text.AppendLine("> 仅包含状态、固定错误码与耗时。不包含密码、凭据密文、私钥、令牌、完整地址或用户名。");
        Directory.CreateDirectory(_directory);
        string name = "diagnostic-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6] + ".md";
        string path = System.IO.Path.Combine(_directory, name);
        string content = text.ToString().Replace("\r\n", "\n");
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return new DiagnosticExport { Path = path, Text = content };
    }

    public static string Classify(Exception ex) => ex switch
    {
        CredentialUnavailableException => "CREDENTIAL_UNAVAILABLE",
        KeyNotFoundException => "RECORD_CHANGED",
        ProvisionException provision => Safe(provision.Code, "PREPARE_FAILED"),
        AdbVncException adb => Safe(adb.Code, "ADB_FAILED"),
        FileNotFoundException or System.ComponentModel.Win32Exception => "LAUNCH_FAILED",
        _ => "CONNECT_FAILED",
    };

    private static string CheckLabel(string id) => id switch
    {
        "credentials" => "已保存登录凭据",
        "auto-prepare" => "自动准备远程桌面已启用",
        "rdp-tcp" => "远程桌面 TCP 端口可达",
        "ssh-tcp" => "SSH 22/TCP 可达",
        "adb-device" => "USB ADB 设备就绪",
        _ => "未知检查项",
    };

    private static string SummaryLabel(string status) => status switch
    {
        "ok" => "正常",
        "warning" or "warn" => "需关注",
        "error" => "异常",
        _ => "信息",
    };

    private static string SafeVersion(string? version)
    {
        string value = version ?? "";
        return Regex.IsMatch(value, "^[0-9A-Za-z.+_-]{1,40}$", RegexOptions.CultureInvariant) ? value : "unknown";
    }

    private static string MaskLabel(string? value)
    {
        string clean = new((value ?? "").Where(ch => !char.IsControl(ch)).ToArray());
        if (clean.Length == 0) return "（未设置）";
        return clean[..1] + "***";
    }

    private static string MaskHost(string? host)
    {
        string value = (host ?? "").Trim().Trim('[', ']');
        if (IPAddress.TryParse(value, out IPAddress? address))
        {
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] bytes = address.GetAddressBytes();
                return bytes[0] + "." + bytes[1] + "." + bytes[2] + ".*";
            }
            byte[] groups = address.GetAddressBytes();
            return groups[0].ToString("x2", CultureInfo.InvariantCulture) + ":" +
                groups[1].ToString("x2", CultureInfo.InvariantCulture) + "::***";
        }
        return value.Length == 0 ? "（未设置）" : value[..1] + "***";
    }

    private static DiagnosticAttempt SafeAttempt(DiagnosticAttempt entry) => new()
    {
        At = Math.Max(0, entry.At),
        Outcome = entry.Outcome == "success" ? "success" : "failure",
        Mode = entry.Mode is "prepare" or "adb" or "direct" ? entry.Mode : "direct",
        Code = Safe(entry.Code, ""),
        Stage = SafeStage(entry.Stage),
        DurationMs = Math.Max(0, entry.DurationMs),
    };

    private static string Safe(string? value, string fallback) =>
        !string.IsNullOrEmpty(value) && SafeToken.IsMatch(value) ? value : fallback;

    private static string SafeStage(string? value)
    {
        string normalized = (value ?? "").ToLowerInvariant();
        return SafeStageToken.IsMatch(normalized) ? normalized : "";
    }

    private void SaveLocked()
    {
        try
        {
            Persisted persisted = new() { Records = new Dictionary<string, List<DiagnosticAttempt>>(_history, StringComparer.Ordinal) };
            string temp = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(persisted, JsonOptions), new UTF8Encoding(false));
            File.Move(temp, _file, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 历史只是便利信息，磁盘失败不能阻断连接或修改内存中的本次诊断。
        }
    }
}
