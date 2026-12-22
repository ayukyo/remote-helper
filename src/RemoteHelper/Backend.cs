using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RemoteHelper;

internal sealed class CredentialUnavailableException : Exception
{
    public CredentialUnavailableException(string message, Exception inner) : base(message, inner) { }
}

internal sealed class Record
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("alias")] public string Alias { get; set; } = "";
    [JsonPropertyName("host")] public string Host { get; set; } = "";
    [JsonPropertyName("port")] public int Port { get; set; } = 3389;
    [JsonPropertyName("username")] public string Username { get; set; } = "";
    [JsonPropertyName("group")] public string Group { get; set; } = "未分组";
    [JsonPropertyName("pinned")] public bool Pinned { get; set; }
    [JsonPropertyName("lastConnectedAt")] public long? LastConnectedAt { get; set; }
    [JsonPropertyName("useCount")] public int UseCount { get; set; }
    [JsonPropertyName("createdAt")] public long CreatedAt { get; set; }
    [JsonPropertyName("passwordProtected")] public string? PasswordProtected { get; set; }
    [JsonPropertyName("credentialDeployed")] public bool CredentialDeployed { get; set; }
    [JsonPropertyName("credentialTarget")] public string? CredentialTarget { get; set; }

    public Record Clone() => (Record)MemberwiseClone();
}

internal sealed class VaultState
{
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("records")] public List<Record> Records { get; set; } = new();
}

public sealed class ApiResponse
{
    public int Status { get; init; }
    public string Body { get; init; } = "";
    public bool Shutdown { get; init; }
}

/// <summary>
/// 进程内 API。没有监听端口、没有回环 HTTP；WebView2 的虚拟主机请求把 /api/* 交给这里。
/// </summary>
public sealed class Backend
{
    public const string AppVersion = "1.1.1";
    /// <summary>只读界面所在的虚拟源；它由文件夹映射提供，不参与 API 请求拦截。</summary>
    public const string VirtualHost = "remote-helper.local";
    /// <summary>API 使用独立的未映射虚拟源，跨源请求由 WebResourceRequested 在进程内应答。</summary>
    public const string ApiHost = "api.remote-helper.local";
    public const string AppOrigin = "https://" + VirtualHost;

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("RemoteHelper.Credential.v1");
    private static readonly Regex HostPattern = new(@"^[A-Za-z0-9._:\-]+$", RegexOptions.CultureInvariant);
    private static readonly Regex RecordRoute = new(@"^/api/records/([^/]+)(?:/(restore|connect))?$", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions FileJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
    };
    private static readonly JsonSerializerOptions ApiJson = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly object _gate = new();
    private readonly object _logGate = new();
    private readonly string _token;
    private readonly Action<string, string, string> _credentialWriter;
    private readonly Func<string, int> _launcher;
    private readonly Action<string> _credentialCleaner;
    private readonly Dictionary<string, Record> _undo = new(StringComparer.Ordinal);
    private readonly VaultState _state;

    public string DataDir { get; }
    public string LogPath => Path.Combine(DataDir, "logs", "host.log");

    public Backend(
        string dataDir,
        string token,
        string? seedPath = null,
        Action<string, string, string>? credentialWriter = null,
        Func<string, int>? launcher = null,
        Action<string>? credentialCleaner = null)
    {
        DataDir = Path.GetFullPath(dataDir);
        _token = token ?? throw new ArgumentNullException(nameof(token));
        _credentialWriter = credentialWriter ?? NativeCred.WriteGeneric;
        _launcher = launcher ?? StartMstsc;
        _credentialCleaner = credentialCleaner ?? NativeCred.DeleteGeneric;
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(Path.Combine(DataDir, "logs"));
        _state = LoadState(seedPath ?? Path.Combine(AppContext.BaseDirectory, "seed.json"));
    }

    public void Log(string message)
    {
        try
        {
            lock (_logGate)
            {
                File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + message + "\r\n", new UTF8Encoding(false));
            }
        }
        catch { /* 日志不可写不能阻断连接 */ }
    }

    private VaultState LoadState(string seedPath)
    {
        string path = Path.Combine(DataDir, "records.json");
        var state = new VaultState();
        if (File.Exists(path))
        {
            string raw = File.ReadAllText(path, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<VaultState>(raw, FileJson) ?? throw new InvalidDataException("连接记录文件为空或格式不正确。");
            state.Records = loaded.Records ?? new List<Record>();
            foreach (Record record in state.Records)
            {
                NormalizeLoaded(record);
            }
            return state;
        }

        if (File.Exists(seedPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(seedPath, Encoding.UTF8));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("seed.json 必须是数组。");
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) throw new ArgumentException("请求内容不是有效的 JSON。");
                state.Records.Add(NewRecordFromData(item, NowMs(), null));
            }
        }
        SaveState(state);
        return state;
    }

    private static void NormalizeLoaded(Record r)
    {
        r.Id ??= "";
        r.Alias ??= "";
        r.Host ??= "";
        r.Username ??= "";
        r.Group ??= "未分组";
        if (r.Port == 0) r.Port = 3389;
        r.CreatedAt = r.CreatedAt == 0 ? NowMs() : r.CreatedAt;
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string ProtectSecret(string plainText)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(plainText);
        try
        {
            return Convert.ToBase64String(ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser));
        }
        finally
        {
            Array.Clear(bytes, 0, bytes.Length);
        }
    }

    private static string UnprotectSecret(string protectedText)
    {
        try
        {
            byte[] cipher = Convert.FromBase64String(protectedText);
            byte[] bytes = ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(bytes); }
            finally { Array.Clear(bytes, 0, bytes.Length); }
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or NotSupportedException)
        {
            throw new CredentialUnavailableException("已保存的密码无法用当前 Windows 账户解密（可能换了用户或电脑）。请编辑该连接并重新输入密码。", ex);
        }
    }

    private void SaveState(VaultState state)
    {
        string path = Path.Combine(DataDir, "records.json");
        string tmp = path + "." + PID + ".tmp";
        string json = JsonSerializer.Serialize(state, FileJson);
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, path, true);
    }

    private static int PID => Environment.ProcessId;

    private static string GetString(JsonElement obj, string name, string fallback)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement el)) return fallback;
        return el.ValueKind switch
        {
            JsonValueKind.Null => "",
            JsonValueKind.String => el.GetString() ?? "",
            JsonValueKind.True => "True",
            JsonValueKind.False => "False",
            _ => el.GetRawText(),
        };
    }

    private static bool GetBool(JsonElement obj, string name, bool fallback)
    {
        if (!obj.TryGetProperty(name, out JsonElement el)) return fallback;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => el.TryGetDouble(out double d) && d != 0,
            JsonValueKind.String => bool.TryParse(el.GetString(), out bool b) && b,
            _ => false,
        };
    }

    private static ArgumentException InvalidPort() => new("端口必须是 1–65535 的整数。");

    private static int ParsePort(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int number)) return number;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)) return parsed;
        throw InvalidPort();
    }

    private static void AssertRecordFields(Record record)
    {
        if (string.IsNullOrWhiteSpace(record.Host) || record.Host.Length > 253)
            throw new ArgumentException("主机地址不能为空，且不能超过 253 个字符。");
        record.Host = record.Host.Trim().Trim('[', ']');
        if (!HostPattern.IsMatch(record.Host)) throw new ArgumentException("主机地址包含不支持的字符。");
        if (record.Port < 1 || record.Port > 65535) throw InvalidPort();

        foreach ((string value, int max, string label) in new[] { (record.Alias, 80, "连接名称"), (record.Username, 256, "用户名"), (record.Group, 30, "分组") })
        {
            if (value.Length > max) throw new ArgumentException(label + "过长。");
            if (value.Any(c => c <= 0x1F || c == 0x7F)) throw new ArgumentException(label + "包含控制字符。");
        }
    }

    private Record NewRecordFromData(JsonElement data, long now, string? id)
    {
        string password = GetString(data, "password", "");
        string alias = GetString(data, "alias", "").Trim();
        string host = GetString(data, "host", "").Trim();
        if (string.IsNullOrWhiteSpace(alias)) alias = host;
        string group = GetString(data, "group", "").Trim();
        if (string.IsNullOrWhiteSpace(group)) group = "未分组";

        int port = 3389;
        if (data.TryGetProperty("port", out JsonElement portEl))
        {
            if (portEl.ValueKind != JsonValueKind.Null && !(portEl.ValueKind == JsonValueKind.String && portEl.GetString() == ""))
                port = ParsePort(portEl);
        }

        var record = new Record
        {
            Id = string.IsNullOrEmpty(id) ? "r-" + Guid.NewGuid().ToString("N")[..12] : id,
            Alias = alias,
            Host = host,
            Port = port,
            Username = GetString(data, "username", "").Trim(),
            Group = group,
            Pinned = GetBool(data, "pinned", false),
            LastConnectedAt = null,
            UseCount = 0,
            CreatedAt = now,
            PasswordProtected = null,
            CredentialDeployed = false,
            CredentialTarget = null,
        };
        AssertRecordFields(record);
        if (password.Length > 0) record.PasswordProtected = ProtectSecret(password);
        return record;
    }

    private Record AddRecord(JsonElement data, string? aliasOverride)
    {
        var record = NewRecordFromData(data, NowMs(), null);
        if (!string.IsNullOrEmpty(aliasOverride)) { record.Alias = aliasOverride; AssertRecordFields(record); }
        _state.Records.Add(record);
        SaveState(_state);
        return record;
    }

    private Record? Find(string id) => _state.Records.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));

    private static void TryCleanup(Action<string> cleaner, string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return;
        try { cleaner(target); } catch { /* 凭据可能已被用户手工移除 */ }
    }

    private Record UpdateRecord(string id, JsonElement patch)
    {
        Record original = Find(id) ?? throw new KeyNotFoundException("找不到这条连接。");
        Record candidate = original.Clone();
        foreach (string field in new[] { "alias", "host", "port", "username", "group" })
        {
            if (!patch.TryGetProperty(field, out JsonElement el)) continue;
            switch (field)
            {
                case "alias": candidate.Alias = GetString(patch, field, ""); break;
                case "host": candidate.Host = GetString(patch, field, ""); break;
                case "port": candidate.Port = ParsePort(el); break;
                case "username": candidate.Username = GetString(patch, field, ""); break;
                case "group": candidate.Group = GetString(patch, field, ""); break;
            }
        }
        if (patch.TryGetProperty("pinned", out _)) candidate.Pinned = GetBool(patch, "pinned", false);
        candidate.Alias = candidate.Alias.Trim();
        candidate.Host = candidate.Host.Trim();
        candidate.Username = candidate.Username.Trim();
        candidate.Group = candidate.Group.Trim();
        if (string.IsNullOrWhiteSpace(candidate.Alias)) candidate.Alias = candidate.Host;
        if (string.IsNullOrWhiteSpace(candidate.Group)) candidate.Group = "未分组";

        bool passwordChanged = false;
        if (patch.TryGetProperty("password", out _))
        {
            string plain = GetString(patch, "password", "");
            string? newProtected = plain.Length > 0 ? ProtectSecret(plain) : null;
            if (!string.Equals(newProtected, original.PasswordProtected, StringComparison.Ordinal))
            {
                passwordChanged = true;
                candidate.PasswordProtected = newProtected;
            }
        }
        AssertRecordFields(candidate);
        bool endpointChanged = !string.Equals(candidate.Host, original.Host, StringComparison.Ordinal) || candidate.Port != original.Port;
        if (original.CredentialDeployed && (passwordChanged || endpointChanged))
        {
            TryCleanup(_credentialCleaner, original.CredentialTarget);
            candidate.CredentialDeployed = false;
            candidate.CredentialTarget = null;
        }
        int index = _state.Records.FindIndex(r => string.Equals(r.Id, id, StringComparison.Ordinal));
        _state.Records[index] = candidate;
        SaveState(_state);
        return candidate;
    }

    private Record RemoveRecord(string id)
    {
        Record? record = Find(id) ?? throw new KeyNotFoundException("找不到这条连接。");
        if (record.CredentialDeployed)
        {
            TryCleanup(_credentialCleaner, record.CredentialTarget);
            // 撤销时记录的只是连接信息，Windows 凭据已经清除；恢复后必须重新部署。
            record.CredentialDeployed = false;
            record.CredentialTarget = null;
        }
        _state.Records.Remove(record);
        SaveState(_state);
        return record;
    }

    private Record RestoreRecord(string id)
    {
        if (!_undo.TryGetValue(id, out Record? record)) throw new KeyNotFoundException("这条连接已经恢复，或撤销机会已失效。");
        if (Find(record.Id) is not null) throw new ArgumentException("这条连接已经存在。");
        _state.Records.Add(record);
        SaveState(_state);
        _undo.Remove(id);
        return record;
    }

    private static string FormatHost(string host) => host.Contains(':') && !host.StartsWith('[') ? "[" + host + "]" : host;

    private static string FormatRemoteTarget(string host, int port) => FormatHost(host) + ":" + port.ToString(CultureInfo.InvariantCulture);

    private static string CredentialTarget(Record record)
    {
        string hostPart = FormatHost(record.Host);
        if (record.Port != 3389) hostPart += ":" + record.Port.ToString(CultureInfo.InvariantCulture);
        return "TERMSRV/" + hostPart;
    }

    private int StartMstsc(string remote)
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "mstsc.exe");
        if (!File.Exists(path)) throw new FileNotFoundException("找不到 Windows 远程桌面程序 mstsc.exe。", path);
        Process? process = Process.Start(new ProcessStartInfo
        {
            FileName = path,
            Arguments = "/v:" + remote,
            UseShellExecute = true,
        });
        if (process is null) throw new Win32Exception("无法启动 Windows 远程桌面程序 mstsc.exe。");
        return process.Id;
    }

    private Record ConnectRecord(string id)
    {
        Record record = Find(id) ?? throw new KeyNotFoundException("找不到这条连接。");
        string remote = FormatRemoteTarget(record.Host, record.Port);
        string target = CredentialTarget(record);
        string? password = null;
        if (!string.IsNullOrEmpty(record.PasswordProtected)) password = UnprotectSecret(record.PasswordProtected);
        bool wroteCredential = false;
        try
        {
            if (!string.IsNullOrEmpty(password))
            {
                _credentialWriter(target, record.Username, password);
                wroteCredential = true;
            }
            _launcher(remote);
        }
        catch
        {
            if (wroteCredential && !record.CredentialDeployed) TryCleanup(_credentialCleaner, target);
            throw;
        }
        finally
        {
            password = null;
        }
        if (wroteCredential)
        {
            record.CredentialDeployed = true;
            record.CredentialTarget = target;
        }
        record.LastConnectedAt = NowMs();
        record.UseCount++;
        SaveState(_state);
        return record;
    }

    private static Dictionary<string, object?> PublicRecord(Record r) => new()
    {
        ["id"] = r.Id, ["alias"] = r.Alias, ["host"] = r.Host, ["port"] = r.Port, ["username"] = r.Username,
        ["group"] = r.Group, ["pinned"] = r.Pinned, ["lastConnectedAt"] = r.LastConnectedAt, ["useCount"] = r.UseCount,
        ["createdAt"] = r.CreatedAt, ["hasPassword"] = !string.IsNullOrEmpty(r.PasswordProtected),
    };

    private static ApiResponse Json(int status, object payload) => new() { Status = status, Body = JsonSerializer.Serialize(payload, ApiJson) };

    private static ApiResponse Error(int status, string code, string message) => Json(status, new { ok = false, error = new { code, message } });

    private static bool FixedEquals(string? a, string b)
    {
        if (a is null) return false;
        byte[] left = Encoding.UTF8.GetBytes(a);
        byte[] right = Encoding.UTF8.GetBytes(b);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }

    private static JsonDocument ParseBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return JsonDocument.Parse("{}");
        try
        {
            var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                doc.Dispose();
                throw new ArgumentException("请求内容不是有效的 JSON。");
            }
            return doc;
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("请求内容不是有效的 JSON。", ex);
        }
    }

    public ApiResponse Handle(string method, string target, string? host, string? origin, string? token, string? body)
    {
        lock (_gate)
        {
            try
            {
                return Route(method.ToUpperInvariant(), target, host, origin, token, body);
            }
            catch (Exception ex)
            {
                int status;
                string code;
                string display;
                if (ex is CredentialUnavailableException)
                {
                    status = 409; code = "CREDENTIAL_UNAVAILABLE"; display = ex.Message;
                }
                else if (ex is KeyNotFoundException)
                {
                    status = 404; code = "NOT_FOUND"; display = ex.Message;
                }
                else if (ex is ArgumentException)
                {
                    status = 400; code = "INVALID_INPUT"; display = ex.Message;
                }
                else if (ex is FileNotFoundException || ex is Win32Exception || ex.Message.Contains("mstsc") || ex.Message.Contains("远程桌面"))
                {
                    status = 500; code = "LAUNCH_FAILED"; display = ex.Message;
                }
                else
                {
                    status = 500; code = "INTERNAL_ERROR"; display = "服务内部错误，请查看日志。";
                }
                Log("ERROR status=" + status + " code=" + code + " message=" + ex.Message);
                return Error(status, code, display);
            }
        }
    }

    private ApiResponse Route(string method, string target, string? host, string? origin, string? token, string? body)
    {
        int query = target.IndexOf('?');
        string path = query >= 0 ? target[..query] : target;
        if (!string.Equals(host, ApiHost, StringComparison.OrdinalIgnoreCase)) return Error(403, "BAD_HOST", "请求来源无效。");
        if (!string.IsNullOrEmpty(origin) && !string.Equals(origin, AppOrigin, StringComparison.OrdinalIgnoreCase))
            return Error(403, "BAD_ORIGIN", "请求来源无效。");

        if (method == "GET" && path == "/api/health")
            return Json(200, new { ok = true, app = "remote-helper", version = AppVersion, platform = "windows" });
        if (!path.StartsWith("/api/", StringComparison.Ordinal)) return Error(404, "NOT_FOUND", "资源不存在。");
        if (!FixedEquals(token, _token)) return Error(401, "UNAUTHORIZED", "会话已失效，请重新运行 RemoteHelper。");

        if (method == "GET" && path == "/api/bootstrap")
        {
            var records = _state.Records.Select(PublicRecord).ToList();
            return Json(200, new { ok = true, app = "remote-helper", version = AppVersion, platform = "windows", engine = "mstsc", records, testMode = false });
        }
        if (method == "POST" && path == "/api/records")
        {
            using JsonDocument doc = ParseBody(body);
            Record record = AddRecord(doc.RootElement, null);
            Log("POST /api/records -> 201 id=" + record.Id);
            return Json(201, new { ok = true, record = PublicRecord(record) });
        }
        if (method == "POST" && path == "/api/shutdown")
        {
            return new ApiResponse { Status = 200, Body = JsonSerializer.Serialize(new { ok = true }, ApiJson), Shutdown = true };
        }

        Match match = RecordRoute.Match(path);
        if (match.Success)
        {
            string id = Uri.UnescapeDataString(match.Groups[1].Value);
            string action = match.Groups[2].Value;
            if (method == "PUT" && action.Length == 0)
            {
                using JsonDocument doc = ParseBody(body);
                Record updated = UpdateRecord(id, doc.RootElement);
                Log("PUT /api/records/" + id + " -> 200");
                return Json(200, new { ok = true, record = PublicRecord(updated) });
            }
            if (method == "DELETE" && action.Length == 0)
            {
                Record removed = RemoveRecord(id);
                _undo[id] = removed;
                Log("DELETE /api/records/" + id + " -> 200");
                return Json(200, new { ok = true, id });
            }
            if (method == "POST" && action == "restore")
            {
                Record restored = RestoreRecord(id);
                Log("POST /api/records/" + id + "/restore -> 200");
                return Json(200, new { ok = true, record = PublicRecord(restored) });
            }
            if (method == "POST" && action == "connect")
            {
                using JsonDocument _ = ParseBody(body);
                Record connected = ConnectRecord(id);
                string remote = FormatRemoteTarget(connected.Host, connected.Port);
                Log("POST /api/records/" + id + "/connect -> 200 target=" + remote);
                return Json(200, new { ok = true, record = PublicRecord(connected), command = "mstsc /v:" + remote, target = remote });
            }
        }
        if (path.StartsWith("/api/records", StringComparison.Ordinal))
            return Error(404, "NOT_FOUND", "没有这个接口或连接记录。");
        return Error(405, "METHOD_NOT_ALLOWED", "不支持这个请求方法。");
    }
}
