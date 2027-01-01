using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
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
    /// <summary>连接类型："rdp"（默认，Windows 远程桌面）或 "adb-vnc"（RK 设备 USB ADB → VNC）。</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = Backend.RdpKind;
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
    [JsonPropertyName("autoPrepare")] public bool AutoPrepare { get; set; }
    [JsonPropertyName("sshHostKey")] public string? SshHostKey { get; set; }
    [JsonPropertyName("sshPrivateKeyProtected")] public string? SshPrivateKeyProtected { get; set; }
    [JsonPropertyName("sshKeyPassphraseProtected")] public string? SshKeyPassphraseProtected { get; set; }
    [JsonPropertyName("sshJumpHostIds")] public List<string> SshJumpHostIds { get; set; } = new();
    [JsonPropertyName("sshForwards")] public List<SshForwardTemplate> SshForwards { get; set; } = new();
    [JsonPropertyName("rdpScreen")] public string RdpScreen { get; set; } = Backend.RdpScreenDefault;
    [JsonPropertyName("rdpMultiMonitor")] public bool RdpMultiMonitor { get; set; }

    public Record Clone()
    {
        var copy = (Record)MemberwiseClone();
        copy.SshJumpHostIds = new List<string>(SshJumpHostIds ?? new List<string>());
        copy.SshForwards = (SshForwards ?? new List<SshForwardTemplate>()).Select(item => item.Clone()).ToList();
        return copy;
    }
}

internal sealed class VaultState
{
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("records")] public List<Record> Records { get; set; } = new();
}

internal sealed class PrepareJob
{
    public string Id { get; init; } = "";
    public string RecordId { get; init; } = "";
    public string Host { get; init; } = "";
    public int Port { get; init; }
    public string Status { get; set; } = "running";
    public string Stage { get; set; } = "detect";
    public string Message { get; set; } = "正在通过 SSH 检查系统与远程桌面状态…";
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public bool Changed { get; set; }
    public bool Installed { get; set; }
    public bool AlreadyReady { get; set; }
    public Dictionary<string, object?>? Launch { get; set; }
    public long UpdatedAt { get; set; }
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
    public const string AppVersion = "1.28.0";
    public const string RdpKind = "rdp";
    public const string AdbVncKind = "adb-vnc";
    public const string RdpScreenDefault = "default";
    private static readonly HashSet<string> RdpScreenModes = new(StringComparer.Ordinal) { RdpScreenDefault, "1280x800", "1600x900", "1920x1080", "fullscreen" };
    /// <summary>关于对话框里的项目主页；固定常量，不接受界面传入的地址。</summary>
    public const string ProjectUrl = "https://github.com/ayukyo/remote-helper";
    /// <summary>只读界面所在的虚拟源；由进程内资源拦截提供内嵌页面，不访问本地文件夹。</summary>
    public const string VirtualHost = "remote-helper.local";
    /// <summary>API 使用独立的未映射虚拟源，跨源请求由 WebResourceRequested 在进程内应答。</summary>
    public const string ApiHost = "api.remote-helper.local";
    public const string AppOrigin = "https://" + VirtualHost;

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("RemoteHelper.Credential.v1");
    private static readonly Regex HostPattern = new(@"^[A-Za-z0-9._:\-]+$", RegexOptions.CultureInvariant);
    private static readonly Regex AdbSerialPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._:\-]{0,127}$", RegexOptions.CultureInvariant);
    private static readonly Regex RecordRoute = new(@"^/api/records/([^/]+)(?:/(restore|connect|screenshot|reboot))?$", RegexOptions.CultureInvariant);
    private static readonly Regex PrepareRoute = new(@"^/api/prepares/([^/]+)$", RegexOptions.CultureInvariant);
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
    private static readonly JsonSerializerOptions ReportJson = new(ApiJson)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly object _gate = new();
    private readonly object _prepareGate = new();
    private readonly object _wifiGate = new();
    private readonly object _orinWifiGate = new();
    private readonly object _logGate = new();
    private readonly object _updateGate = new();
    private readonly string _token;
    private readonly Action<string, string, string> _credentialWriter;
    private Func<string, int> _launcher;
    private readonly RdpDesktopWake? _desktopWake;
    private readonly Action<string> _credentialCleaner;
    private readonly Func<string, int, CancellationToken, Task<bool>> _tcpProbe;
    private readonly IRemotePreparer _preparer;
    private readonly Action<string> _externalOpener;
    private readonly UsbDiscovery _usbDiscovery;
    private readonly DeviceActions _deviceActions;
    private readonly SshWorkspaceManager _sshWorkspace;
    private readonly DeviceInfoCollector _deviceInfo;
    private readonly AdbWifi _adbWifi;
    private readonly OrinWifi _orinWifi;
    private readonly Func<CancellationToken, string> _releaseFeed;
    private string? _verifiedReleaseUrl;
    internal AdbVncConnector AdbVnc { get; }
    internal Action<ISshWorkspaceSession>? SshWorkspaceOpener
    {
        get => _sshWorkspace.Opener;
        set => _sshWorkspace.Opener = value;
    }
    // 界面实例可把启动动作切回 UI 线程；后台测试和未接入窗口的应用仍使用默认启动器。
    internal void UseRdpLauncher(Func<string, int> launcher) =>
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
    private readonly Dictionary<string, Record> _undo = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PrepareJob> _prepares = new(StringComparer.Ordinal);
    private readonly VaultState _state;
    private readonly ConnectionDiagnostics _diagnostics;

    public string DataDir { get; }
    public string LogPath => Path.Combine(DataDir, "logs", "host.log");

    internal Backend(
        string dataDir,
        string token,
        string? seedPath = null,
        Action<string, string, string>? credentialWriter = null,
        Func<string, int>? launcher = null,
        Action<string>? credentialCleaner = null,
        Func<string, int, CancellationToken, Task<bool>>? tcpProbe = null,
        IRemotePreparer? preparer = null,
        Action<string>? externalOpener = null,
        AdbVncConnector? adbVnc = null,
        UsbDiscovery? usbDiscovery = null,
        Func<CancellationToken, string>? releaseFeed = null,
        DeviceActions? deviceActions = null,
        SshWorkspaceManager? sshWorkspace = null,
        DeviceInfoCollector? deviceInfo = null,
        RdpDesktopWake? desktopWake = null,
        ConnectionDiagnostics? diagnostics = null,
        AdbWifi? adbWifi = null,
        OrinWifi? orinWifi = null)
    {
        DataDir = Path.GetFullPath(dataDir);
        _token = token ?? throw new ArgumentNullException(nameof(token));
        _credentialWriter = credentialWriter ?? NativeCred.WriteGeneric;
        _launcher = launcher ?? StartMstsc;
        // 注入假启动器的单测默认不访问网络；需要验证解锁契约时显式传入 desktopWake。
        _desktopWake = desktopWake ?? (launcher is null ? new RdpDesktopWake() : null);
        _credentialCleaner = credentialCleaner ?? NativeCred.DeleteGeneric;
        _tcpProbe = tcpProbe ?? RemotePortProbe.IsOpenAsync;
        _preparer = preparer ?? new RemoteProvisioner();
        _externalOpener = externalOpener ?? OpenExternal;
        _releaseFeed = releaseFeed ?? ReleaseUpdater.FetchLatestReleaseJson;
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(Path.Combine(DataDir, "logs"));
        AdbVnc = adbVnc ?? new AdbVncConnector(DataDir);
        AdbVnc.Log = Log;
        _diagnostics = diagnostics ?? new ConnectionDiagnostics(DataDir, _tcpProbe, record => AdbVnc.ProbeState(record.Host));
        _deviceActions = deviceActions ?? new DeviceActions(DataDir, AdbVnc);
        _sshWorkspace = sshWorkspace ?? new SshWorkspaceManager(Log);
        _deviceInfo = deviceInfo ?? new DeviceInfoCollector(AdbVnc, Log);
        _adbWifi = adbWifi ?? new AdbWifi(AdbVnc.WorkspaceAdbPath, Log);
        _orinWifi = orinWifi ?? new OrinWifi(log: Log);
        _usbDiscovery = usbDiscovery ?? new UsbDiscovery(AdbVnc, log: Log);
        _state = LoadState(seedPath);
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

    private void RememberAttempt(string recordId, bool success, string? code, string? stage, long durationMs, string mode)
    {
        try { _diagnostics.RecordAttempt(recordId, success, code, stage, durationMs, mode); }
        catch (Exception ex) { Log("DIAGNOSTIC history failed type=" + ex.GetType().Name); }
    }

    private VaultState LoadState(string? seedPath)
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

        if (seedPath is null)
        {
            using var doc = JsonDocument.Parse(EmbeddedAssets.ReadText("seed.json"));
            AppendSeedRecords(state, doc);
        }
        else if (File.Exists(seedPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(seedPath, Encoding.UTF8));
            AppendSeedRecords(state, doc);
        }
        SaveState(state);
        return state;
    }

    private void AppendSeedRecords(VaultState state, JsonDocument doc)
    {
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidDataException("seed.json 必须是数组。");
        foreach (JsonElement item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new ArgumentException("请求内容不是有效的 JSON。");
            state.Records.Add(NewRecordFromData(item, NowMs(), null));
        }
    }

    private static void NormalizeLoaded(Record r)
    {
        r.Id ??= "";
        if (r.Kind != AdbVncKind && r.Kind != RdpKind) r.Kind = RdpKind;
        r.Alias ??= "";
        r.Host ??= "";
        r.Username ??= "";
        r.Group ??= "未分组";
        if (r.Port == 0) r.Port = r.Kind == AdbVncKind ? 5900 : 3389;
        r.CreatedAt = r.CreatedAt == 0 ? NowMs() : r.CreatedAt;
        r.RdpScreen = string.IsNullOrWhiteSpace(r.RdpScreen) ? RdpScreenDefault : r.RdpScreen.Trim().ToLowerInvariant();
        if (!RdpScreenModes.Contains(r.RdpScreen)) r.RdpScreen = RdpScreenDefault;
        if (r.Kind == AdbVncKind || r.RdpScreen != "fullscreen") r.RdpMultiMonitor = false;
    }

    private static string NormalizeKind(string? value)
    {
        string kind = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (kind.Length == 0 || kind == RdpKind) return RdpKind;
        if (kind == AdbVncKind) return AdbVncKind;
        throw new ArgumentException("不支持的连接类型：" + value);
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

    private static List<string> GetStringList(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement el) || el.ValueKind == JsonValueKind.Null) return new List<string>();
        if (el.ValueKind != JsonValueKind.Array) throw new ArgumentException("SSH 跳板机列表格式不正确。");
        var values = new List<string>();
        foreach (JsonElement item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) throw new ArgumentException("SSH 跳板机列表格式不正确。");
            string id = (item.GetString() ?? "").Trim();
            if (id.Length == 0 || id.Length > 80) throw new ArgumentException("SSH 跳板机标识格式不正确。");
            values.Add(id);
        }
        if (values.Count > 8) throw new ArgumentException("SSH 跳板机最多支持 8 台。");
        if (values.Distinct(StringComparer.Ordinal).Count() != values.Count)
            throw new ArgumentException("同一个连接不能重复设为 SSH 跳板机。");
        return values;
    }

    private static List<SshForwardTemplate> GetSshForwards(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
            return new List<SshForwardTemplate>();
        if (el.ValueKind != JsonValueKind.Array) throw new ArgumentException("SSH 本地转发模板格式不正确。");
        if (el.GetArrayLength() > 16) throw new ArgumentException("SSH 本地转发模板最多支持 16 条。");
        var result = new List<SshForwardTemplate>();
        foreach (JsonElement item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new ArgumentException("SSH 本地转发模板格式不正确。");
            if (!item.TryGetProperty("localPort", out JsonElement localPort) || !item.TryGetProperty("remotePort", out JsonElement remotePort))
                throw new ArgumentException("SSH 本地转发模板需要填写本地端口和远端端口。");
            result.Add(new SshForwardTemplate
            {
                Name = GetString(item, "name", "").Trim(),
                LocalPort = ParsePort(localPort),
                RemoteHost = GetString(item, "remoteHost", "").Trim().Trim('[', ']'),
                RemotePort = ParsePort(remotePort),
            });
        }
        return result;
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
        if (record.Kind != RdpKind && record.Kind != AdbVncKind) throw new ArgumentException("不支持的连接类型。");
        if (string.IsNullOrWhiteSpace(record.Host) || record.Host.Length > 253)
            throw new ArgumentException(record.Kind == AdbVncKind
                ? "ADB 设备标识（序列号）不能为空，且不能超过 253 个字符。"
                : "主机地址不能为空，且不能超过 253 个字符。");
        record.Host = record.Host.Trim().Trim('[', ']');
        if (record.Kind == AdbVncKind && !AdbSerialPattern.IsMatch(record.Host))
            throw new ArgumentException("ADB 设备标识（序列号）格式不正确：仅支持字母、数字以及 . _ : -，且必须以字母或数字开头。");
        if (!HostPattern.IsMatch(record.Host)) throw new ArgumentException("主机地址包含不支持的字符。");
        if (record.Port < 1 || record.Port > 65535) throw InvalidPort();

        foreach ((string value, int max, string label) in new[] { (record.Alias, 80, "连接名称"), (record.Username, 256, "用户名"), (record.Group, 30, "分组") })
        {
            if (value.Length > max) throw new ArgumentException(label + "过长。");
            if (value.Any(c => c <= 0x1F || c == 0x7F)) throw new ArgumentException(label + "包含控制字符。");
        }
        if (record.Kind == AdbVncKind)
        {
            if (record.Username.Length > 0) throw new ArgumentException("USB ADB 远程连接使用设备序列号，不需要用户名。");
            if (record.AutoPrepare) throw new ArgumentException("USB ADB 远程连接无需自动准备远程桌面。");
            if (!string.IsNullOrEmpty(record.PasswordProtected)) throw new ArgumentException("USB ADB 远程连接不会保存密码。");
            if (!string.IsNullOrEmpty(record.SshPrivateKeyProtected) || !string.IsNullOrEmpty(record.SshKeyPassphraseProtected))
                throw new ArgumentException("USB ADB 远程连接不会保存 SSH 密钥。");
            if (record.RdpScreen != RdpScreenDefault || record.RdpMultiMonitor)
                throw new ArgumentException("USB ADB 远程连接不使用 RDP 显示选项。");
        }
        if (!RdpScreenModes.Contains(record.RdpScreen ?? "")) throw new ArgumentException("不支持的远程桌面显示模式。");
        if (record.RdpMultiMonitor && record.RdpScreen != "fullscreen")
            throw new ArgumentException("使用全部显示器需要先将远程桌面显示模式设为全屏。");
        if (!string.IsNullOrEmpty(record.SshPrivateKeyProtected) && string.IsNullOrWhiteSpace(record.Username))
            throw new ArgumentException("使用 SSH 私钥前，请填写设备登录用户名。");
        if (string.IsNullOrEmpty(record.SshPrivateKeyProtected) && !string.IsNullOrEmpty(record.SshKeyPassphraseProtected))
            throw new ArgumentException("SSH 私钥口令需要同时提供私钥。");
        if (record.Kind == AdbVncKind && (record.SshJumpHostIds?.Count ?? 0) > 0)
            throw new ArgumentException("USB ADB 远程连接不支持 SSH 跳板机。");
        string[] jumpIds = record.SshJumpHostIds?.ToArray() ?? Array.Empty<string>();
        if (jumpIds.Length > 8) throw new ArgumentException("SSH 跳板机最多支持 8 台。");
        if (jumpIds.Any(string.IsNullOrWhiteSpace) || jumpIds.Any(id => id.Length > 80))
            throw new ArgumentException("SSH 跳板机标识格式不正确。");
        if (jumpIds.Distinct(StringComparer.Ordinal).Count() != jumpIds.Length)
            throw new ArgumentException("SSH 跳板机列表包含重复的连接。");
        List<SshForwardTemplate> forwards = record.SshForwards ?? new List<SshForwardTemplate>();
        if (record.Kind == AdbVncKind && forwards.Count > 0)
            throw new ArgumentException("USB ADB 远程连接不支持 SSH 本地转发。");
        if (forwards.Count > 16) throw new ArgumentException("SSH 本地转发模板最多支持 16 条。");
        if (forwards.Any(item => item.Name.Length < 1 || item.Name.Length > 40 || item.Name.Any(c => c <= 0x1F || c == 0x7F)))
            throw new ArgumentException("SSH 本地转发模板名称应为 1 到 40 个字符，且不能包含控制字符。");
        if (forwards.Select(item => item.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != forwards.Count)
            throw new ArgumentException("SSH 本地转发模板名称不能重复。");
        if (forwards.Any(item => item.LocalPort < 1 || item.LocalPort > 65535 || item.RemotePort < 1 || item.RemotePort > 65535))
            throw new ArgumentException("SSH 本地转发端口必须在 1–65535 之间。");
        if (forwards.Select(item => item.LocalPort).Distinct().Count() != forwards.Count)
            throw new ArgumentException("SSH 本地转发模板的本地端口不能重复。");
        if (forwards.Any(item => item.RemoteHost.Length < 1 || item.RemoteHost.Length > 253
            || item.RemoteHost.Any(c => c <= 0x20 || c == 0x7F || "/\\@[]*".Contains(c))
            || item.RemoteHost is "0.0.0.0" or "::"))
            throw new ArgumentException("SSH 本地转发的目标地址格式不正确。");
    }

    private static void AssertAutoPrepare(Record record, bool hasPassword)
    {
        if (!record.AutoPrepare) return;
        if (record.Kind != RdpKind) throw new ArgumentException("只有 Windows 远程桌面（RDP）连接支持自动准备。");
        if (string.IsNullOrWhiteSpace(record.Username))
            throw new ArgumentException("开启自动准备前，请填写设备登录用户名。");
        if (!hasPassword)
            throw new ArgumentException("开启自动准备需要保存设备登录密码，用于 SSH 安装和配置远程桌面。");
        if (record.Port != 3389)
            throw new ArgumentException("自动准备目前仅支持默认的 RDP 端口 3389。");
    }

    private static void AssertAutoPreparePassword(Record record, string plain)
    {
        if (record.AutoPrepare && plain.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
            throw new ArgumentException("自动准备暂不支持包含换行符或空字符的密码。");
    }

    private Record NewRecordFromData(JsonElement data, long now, string? id)
    {
        string kind = NormalizeKind(GetString(data, "kind", RdpKind));
        string password = GetString(data, "password", "");
        string alias = GetString(data, "alias", "").Trim();
        string host = GetString(data, "host", "").Trim();
        string sshPrivateKey = GetString(data, "sshPrivateKey", "");
        string sshKeyPassphrase = GetString(data, "sshKeyPassphrase", "");
        string rdpScreen = GetString(data, "rdpScreen", RdpScreenDefault).Trim().ToLowerInvariant();
        if (rdpScreen.Length == 0) rdpScreen = RdpScreenDefault;
        bool rdpMultiMonitor = GetBool(data, "rdpMultiMonitor", false);
        if (string.IsNullOrWhiteSpace(alias)) alias = host;
        string group = GetString(data, "group", "").Trim();
        if (string.IsNullOrWhiteSpace(group)) group = "未分组";

        if (kind == AdbVncKind)
        {
            if (GetString(data, "username", "").Trim().Length > 0)
                throw new ArgumentException("USB ADB 远程连接使用设备序列号，不需要用户名。");
            if (password.Length > 0) throw new ArgumentException("USB ADB 远程连接不需要密码，也不会保存密码。");
            if (GetBool(data, "autoPrepare", false))
                throw new ArgumentException("USB ADB 远程连接无需自动准备远程桌面。");
            if (sshPrivateKey.Length > 0 || sshKeyPassphrase.Length > 0)
                throw new ArgumentException("USB ADB 远程连接不需要 SSH 私钥。");
            if (rdpScreen != RdpScreenDefault || rdpMultiMonitor)
                throw new ArgumentException("USB ADB 远程连接不需要 RDP 显示选项。");
        }
        string username = kind == AdbVncKind ? "" : GetString(data, "username", "").Trim();
        if (sshPrivateKey.Length > 65536) throw new ArgumentException("SSH 私钥文件不能超过 64 KiB。");
        if (sshKeyPassphrase.Length > 1024) throw new ArgumentException("SSH 私钥口令过长。");
        if (sshKeyPassphrase.Length > 0 && sshPrivateKey.Length == 0)
            throw new ArgumentException("SSH 私钥口令需要同时提供私钥。");
        if (sshPrivateKey.Length > 0)
        {
            if (string.IsNullOrWhiteSpace(username)) throw new ArgumentException("使用 SSH 私钥前，请填写设备登录用户名。");
            ValidateSshPrivateKey(sshPrivateKey, sshKeyPassphrase);
        }

        int port = kind == AdbVncKind ? 5900 : 3389;
        if (data.TryGetProperty("port", out JsonElement portEl))
        {
            if (portEl.ValueKind != JsonValueKind.Null && !(portEl.ValueKind == JsonValueKind.String && portEl.GetString() == ""))
                port = ParsePort(portEl);
        }

        var record = new Record
        {
            Id = string.IsNullOrEmpty(id) ? "r-" + Guid.NewGuid().ToString("N")[..12] : id,
            Kind = kind,
            Alias = alias,
            Host = host,
            Port = port,
            Username = username,
            Group = group,
            Pinned = GetBool(data, "pinned", false),
            LastConnectedAt = null,
            UseCount = 0,
            CreatedAt = now,
            PasswordProtected = null,
            CredentialDeployed = false,
            CredentialTarget = null,
            AutoPrepare = kind == AdbVncKind ? false : GetBool(data, "autoPrepare", false),
            SshPrivateKeyProtected = sshPrivateKey.Length > 0 ? ProtectSecret(sshPrivateKey) : null,
            SshKeyPassphraseProtected = sshKeyPassphrase.Length > 0 ? ProtectSecret(sshKeyPassphrase) : null,
            SshJumpHostIds = GetStringList(data, "sshJumpHostIds"),
            SshForwards = GetSshForwards(data, "sshForwards"),
            RdpScreen = rdpScreen,
            RdpMultiMonitor = rdpMultiMonitor,
        };
        AssertRecordFields(record);
        AssertAutoPreparePassword(record, password);
        if (password.Length > 0) record.PasswordProtected = ProtectSecret(password);
        AssertAutoPrepare(record, !string.IsNullOrEmpty(record.PasswordProtected));
        return record;
    }

    private Record AddRecord(JsonElement data, string? aliasOverride)
    {
        var record = NewRecordFromData(data, NowMs(), null);
        if (!string.IsNullOrEmpty(aliasOverride)) { record.Alias = aliasOverride; AssertRecordFields(record); }
        AssertUnique(record);
        AssertSshJumpHosts(record);
        _state.Records.Add(record);
        SaveState(_state);
        return record;
    }

    private ApiResponse ExportPortableConfig()
    {
        lock (_gate)
        {
            var records = _state.Records.Select(record => new Dictionary<string, object?>
            {
                ["kind"] = record.Kind,
                ["alias"] = record.Alias,
                ["host"] = record.Host,
                ["port"] = record.Port,
                ["username"] = record.Kind == AdbVncKind ? "" : record.Username,
                ["group"] = record.Group,
                ["pinned"] = record.Pinned,
            }).ToList();
            return Json(200, new
            {
                ok = true,
                config = new
                {
                    format = "remote-helper-config",
                    version = 1,
                    exportedAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                    containsSecrets = false,
                    records,
                },
            });
        }
    }

    private ApiResponse ImportPortableConfig(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) throw new ArgumentException("请粘贴要导入的 Remote Helper 配置。");
        if (raw.Length > 512 * 1024) throw new ArgumentException("配置文本不能超过 512 KB。");
        JsonDocument document;
        try { document = JsonDocument.Parse(raw); }
        catch (JsonException) { throw new ArgumentException("配置文本不是有效的 JSON。"); }
        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || GetString(root, "format", "") != "remote-helper-config"
                || !root.TryGetProperty("version", out JsonElement versionElement)
                || versionElement.ValueKind != JsonValueKind.Number
                || !versionElement.TryGetInt32(out int version) || version != 1)
                throw new ArgumentException("这不是受支持的 Remote Helper 无凭据配置（format=remote-helper-config, version=1）。");
            if (root.TryGetProperty("containsSecrets", out JsonElement secretsElement)
                && secretsElement.ValueKind != JsonValueKind.False)
                throw new ArgumentException("便携配置导入只接受不含密码、私钥或口令的文本。");
            if (!root.TryGetProperty("records", out JsonElement recordsElement) || recordsElement.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("配置缺少 records 列表。");
            int sourceCount = recordsElement.GetArrayLength();
            if (sourceCount > 500) throw new ArgumentException("一次最多导入 500 条连接配置。");
            lock (_gate)
            {
                var pending = new HashSet<string>(_state.Records.Select(record => record.Kind + "\0" + record.Host.ToLowerInvariant() + "\0" + record.Port.ToString(CultureInfo.InvariantCulture)), StringComparer.Ordinal);
                var added = new List<Record>();
                int skipped = 0;
                int index = 0;
                foreach (JsonElement item in recordsElement.EnumerateArray())
                {
                    index++;
                    try
                    {
                        if (item.ValueKind != JsonValueKind.Object) throw new ArgumentException("必须是对象。");
                        foreach (string forbidden in new[] { "password", "secret", "sshPrivateKey", "sshKeyPassphrase", "passwordProtected", "sshPrivateKeyProtected", "sshKeyPassphraseProtected", "sshPrivateKeyEncrypted", "sshKeyPassphraseEncrypted" })
                        {
                            if (item.TryGetProperty(forbidden, out JsonElement credential)
                                && credential.ValueKind is not JsonValueKind.Null
                                && !(credential.ValueKind == JsonValueKind.String && credential.GetString() == ""))
                                throw new ArgumentException("只接受无凭据配置，请先移除敏感字段。");
                        }
                        string kind = NormalizeKind(GetString(item, "kind", RdpKind));
                        string host = GetString(item, "host", "").Trim();
                        string alias = GetString(item, "alias", "").Trim();
                        string username = kind == AdbVncKind ? "" : GetString(item, "username", "").Trim();
                        string group = GetString(item, "group", "").Trim();
                        var sanitized = new Dictionary<string, object?>
                        {
                            ["kind"] = kind, ["host"] = host, ["alias"] = alias, ["username"] = username,
                            ["group"] = group, ["pinned"] = GetBool(item, "pinned", false), ["autoPrepare"] = false,
                        };
                        if (item.TryGetProperty("port", out JsonElement portablePort)) sanitized["port"] = ParsePort(portablePort);
                        JsonElement safe = JsonSerializer.SerializeToElement(sanitized, ApiJson);
                        Record candidate = NewRecordFromData(safe, NowMs(), null);
                        AssertRecordFields(candidate);
                        string identity = candidate.Kind + "\0" + candidate.Host.ToLowerInvariant() + "\0" + candidate.Port.ToString(CultureInfo.InvariantCulture);
                        if (!pending.Add(identity)) { skipped++; continue; }
                        added.Add(candidate);
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                    {
                        throw new ArgumentException("第 " + index + " 条配置无效：" + ex.Message);
                    }
                }
                if (added.Count > 0)
                {
                    int originalCount = _state.Records.Count;
                    _state.Records.AddRange(added);
                    try { SaveState(_state); }
                    catch
                    {
                        // 保存失败时 API 返回错误；内存也不得留下未落盘的新增项。
                        _state.Records.RemoveRange(originalCount, added.Count);
                        throw;
                    }
                }
                Log("CONFIG_IMPORT added=" + added.Count + " skipped=" + skipped);
                return Json(200, new { ok = true, added = added.Count, skipped, records = _state.Records.Select(PublicRecord).ToList() });
            }
        }
    }

    private ApiResponse ExportCredentialBackup(string passphrase)
    {
        byte[] plaintext;
        lock (_gate)
        {
            if (_state.Records.Count > 500) throw new ArgumentException("一次最多备份 500 条连接凭据，请减少连接后再试。");
            try
            {
                var records = _state.Records.Select(record => new Dictionary<string, object?>
                {
                    ["kind"] = record.Kind,
                    ["alias"] = record.Alias,
                    ["host"] = record.Host,
                    ["port"] = record.Port,
                    ["username"] = record.Kind == AdbVncKind ? "" : record.Username,
                    ["group"] = record.Group,
                    ["pinned"] = record.Pinned,
                    ["autoPrepare"] = record.AutoPrepare,
                    ["password"] = string.IsNullOrEmpty(record.PasswordProtected) ? "" : UnprotectSecret(record.PasswordProtected),
                    ["sshPrivateKey"] = string.IsNullOrEmpty(record.SshPrivateKeyProtected) ? "" : UnprotectSecret(record.SshPrivateKeyProtected),
                    ["sshKeyPassphrase"] = string.IsNullOrEmpty(record.SshKeyPassphraseProtected) ? "" : UnprotectSecret(record.SshKeyPassphraseProtected),
                }).ToList();
                plaintext = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    version = 1,
                    exportedAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                    records,
                }, ApiJson);
            }
            catch (CredentialUnavailableException ex)
            {
                throw new CredentialUnavailableException("有连接的本机凭据无法由当前账户解密，请重新保存对应凭据后再导出。", ex);
            }
        }
        try
        {
            string envelope = CredentialBackup.Create(passphrase, plaintext);
            using JsonDocument document = JsonDocument.Parse(envelope);
            Log("BACKUP_EXPORT ok");
            return Json(200, new { ok = true, backup = document.RootElement.Clone() });
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private ApiResponse RestoreCredentialBackup(string raw, string passphrase, bool confirmed)
    {
        byte[] plaintext = CredentialBackup.Open(raw, passphrase);
        try
        {
            JsonDocument document;
            try { document = JsonDocument.Parse(plaintext); }
            catch (JsonException) { throw new ArgumentException("解密后的备份内容无效，未恢复任何连接。"); }
            using (document)
            {
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("version", out JsonElement versionElement)
                    || versionElement.ValueKind != JsonValueKind.Number || !versionElement.TryGetInt32(out int version) || version != 1
                    || !root.TryGetProperty("records", out JsonElement recordsElement) || recordsElement.ValueKind != JsonValueKind.Array)
                    throw new ArgumentException("解密后的备份格式不受支持，未恢复任何连接。");
                int sourceCount = recordsElement.GetArrayLength();
                if (sourceCount > 500) throw new ArgumentException("备份中超过 500 条连接，未恢复任何连接。");
                lock (_gate)
                {
                    var pending = new HashSet<string>(_state.Records.Select(record => record.Kind + "\\0" + record.Host.ToLowerInvariant() + "\\0" + record.Port.ToString(CultureInfo.InvariantCulture)), StringComparer.Ordinal);
                    var seenInBackup = new HashSet<string>(StringComparer.Ordinal);
                    var additions = new List<Record>();
                    int skipped = 0;
                    int index = 0;
                    foreach (JsonElement item in recordsElement.EnumerateArray())
                    {
                        index++;
                        try
                        {
                            if (item.ValueKind != JsonValueKind.Object) throw new ArgumentException("必须是对象。");
                            string kind = NormalizeKind(GetString(item, "kind", RdpKind));
                            string password = GetString(item, "password", "");
                            string privateKey = GetString(item, "sshPrivateKey", "");
                            string passphraseForKey = GetString(item, "sshKeyPassphrase", "");
                            var sanitized = new Dictionary<string, object?>
                            {
                                ["kind"] = kind,
                                ["host"] = GetString(item, "host", "").Trim(),
                                ["alias"] = GetString(item, "alias", "").Trim(),
                                ["username"] = kind == AdbVncKind ? "" : GetString(item, "username", "").Trim(),
                                ["group"] = GetString(item, "group", "").Trim(),
                                ["pinned"] = GetBool(item, "pinned", false),
                                ["autoPrepare"] = GetBool(item, "autoPrepare", false),
                                ["password"] = password,
                                ["sshPrivateKey"] = privateKey,
                                ["sshKeyPassphrase"] = passphraseForKey,
                            };
                            if (item.TryGetProperty("port", out JsonElement portElement)) sanitized["port"] = ParsePort(portElement);
                            Record candidate = NewRecordFromData(JsonSerializer.SerializeToElement(sanitized, ApiJson), NowMs(), null);
                            AssertRecordFields(candidate);
                            string identity = candidate.Kind + "\\0" + candidate.Host.ToLowerInvariant() + "\\0" + candidate.Port.ToString(CultureInfo.InvariantCulture);
                            if (!seenInBackup.Add(identity)) throw new ArgumentException("备份内有重复的连接目标。");
                            if (!pending.Add(identity)) { skipped++; continue; }
                            additions.Add(candidate);
                        }
                        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                        {
                            throw new ArgumentException("备份内第 " + index + " 条连接无效，未恢复任何连接：" + ex.Message);
                        }
                    }
                    if (confirmed && additions.Count > 0)
                    {
                        int originalCount = _state.Records.Count;
                        _state.Records.AddRange(additions);
                        try { SaveState(_state); }
                        catch
                        {
                            _state.Records.RemoveRange(originalCount, additions.Count);
                            throw;
                        }
                    }
                    Log("BACKUP_RESTORE confirmed=" + (confirmed ? "true" : "false") + " added=" + (confirmed ? additions.Count : 0) + " skipped=" + skipped);
                    return Json(200, new
                    {
                        ok = true, confirmed, added = confirmed ? additions.Count : 0, willAdd = additions.Count, skipped, total = sourceCount,
                        records = confirmed ? _state.Records.Select(PublicRecord).ToList() : null,
                    });
                }
            }
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private Record? Find(string id) => _state.Records.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));

    private static void TryCleanup(Action<string> cleaner, string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return;
        try { cleaner(target); } catch { /* 凭据可能已被用户手工移除 */ }
    }

    private Record UpdateRecord(string id, JsonElement patch)
    {
        if (HasActivePrepare(id)) throw new ArgumentException("该连接正在准备远程桌面，请等待完成后再修改。");
        Record original = Find(id) ?? throw new KeyNotFoundException("找不到这条连接。");
        Record candidate = original.Clone();
        if (patch.TryGetProperty("kind", out _))
        {
            string requested = NormalizeKind(GetString(patch, "kind", ""));
            if (!string.Equals(requested, original.Kind, StringComparison.Ordinal))
                throw new ArgumentException("连接类型创建后不能修改，请新建连接。");
        }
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
        if (patch.TryGetProperty("autoPrepare", out _)) candidate.AutoPrepare = GetBool(patch, "autoPrepare", false);
        if (patch.TryGetProperty("sshJumpHostIds", out _)) candidate.SshJumpHostIds = GetStringList(patch, "sshJumpHostIds");
        if (patch.TryGetProperty("sshForwards", out _)) candidate.SshForwards = GetSshForwards(patch, "sshForwards");
        if (patch.TryGetProperty("rdpScreen", out _))
        {
            candidate.RdpScreen = GetString(patch, "rdpScreen", RdpScreenDefault).Trim().ToLowerInvariant();
            if (candidate.RdpScreen.Length == 0) candidate.RdpScreen = RdpScreenDefault;
        }
        if (patch.TryGetProperty("rdpMultiMonitor", out _)) candidate.RdpMultiMonitor = GetBool(patch, "rdpMultiMonitor", false);
        candidate.Alias = candidate.Alias.Trim();
        candidate.Host = candidate.Host.Trim();
        candidate.Username = candidate.Username.Trim();
        candidate.Group = candidate.Group.Trim();
        if (string.IsNullOrWhiteSpace(candidate.Alias)) candidate.Alias = candidate.Host;
        if (string.IsNullOrWhiteSpace(candidate.Group)) candidate.Group = "未分组";

        if (patch.TryGetProperty("sshPrivateKey", out _))
        {
            string privateKey = GetString(patch, "sshPrivateKey", "");
            string passphrase = GetString(patch, "sshKeyPassphrase", "");
            if (privateKey.Length > 65536) throw new ArgumentException("SSH 私钥文件不能超过 64 KiB。");
            if (passphrase.Length > 1024) throw new ArgumentException("SSH 私钥口令过长。");
            if (privateKey.Length > 0)
            {
                if (string.IsNullOrWhiteSpace(candidate.Username)) throw new ArgumentException("使用 SSH 私钥前，请填写设备登录用户名。");
                ValidateSshPrivateKey(privateKey, passphrase);
                candidate.SshPrivateKeyProtected = ProtectSecret(privateKey);
                candidate.SshKeyPassphraseProtected = passphrase.Length > 0 ? ProtectSecret(passphrase) : null;
            }
            else
            {
                if (passphrase.Length > 0) throw new ArgumentException("SSH 私钥口令需要同时提供私钥。");
                candidate.SshPrivateKeyProtected = null;
                candidate.SshKeyPassphraseProtected = null;
            }
        }
        else if (patch.TryGetProperty("sshKeyPassphrase", out _))
        {
            string passphrase = GetString(patch, "sshKeyPassphrase", "");
            if (passphrase.Length > 1024) throw new ArgumentException("SSH 私钥口令过长。");
            if (passphrase.Length > 0 && string.IsNullOrEmpty(original.SshPrivateKeyProtected))
                throw new ArgumentException("SSH 私钥口令需要同时提供私钥。");
            if (passphrase.Length > 0 && string.IsNullOrEmpty(original.SshKeyPassphraseProtected))
                throw new ArgumentException("当前保存的 SSH 私钥未设置口令，请重新选择私钥文件并填写口令。");
            if (!string.IsNullOrEmpty(original.SshPrivateKeyProtected))
            {
                ValidateSshPrivateKey(UnprotectSecret(original.SshPrivateKeyProtected), passphrase);
                candidate.SshKeyPassphraseProtected = passphrase.Length > 0 ? ProtectSecret(passphrase) : null;
            }
        }

        bool passwordChanged = false;
        if (patch.TryGetProperty("password", out _))
        {
            string plain = GetString(patch, "password", "");
            AssertAutoPreparePassword(candidate, plain);
            string? newProtected = plain.Length > 0 ? ProtectSecret(plain) : null;
            if (!string.Equals(newProtected, original.PasswordProtected, StringComparison.Ordinal))
            {
                passwordChanged = true;
                candidate.PasswordProtected = newProtected;
            }
        }
        AssertRecordFields(candidate);
        AssertAutoPrepare(candidate, !string.IsNullOrEmpty(candidate.PasswordProtected));
        AssertUnique(candidate, id);
        AssertSshJumpHosts(candidate);
        Record? dependent = _state.Records.FirstOrDefault(r => !string.Equals(r.Id, id, StringComparison.Ordinal)
            && (r.SshJumpHostIds?.Contains(id) ?? false));
        if (dependent is not null && (candidate.Kind != RdpKind || string.IsNullOrWhiteSpace(candidate.Username)
            || (string.IsNullOrEmpty(candidate.PasswordProtected) && string.IsNullOrEmpty(candidate.SshPrivateKeyProtected))))
            throw new ArgumentException("该连接正用作“" + dependent.Alias + "”的 SSH 跳板机，不能移除其用户名或全部登录凭据。");
        bool endpointChanged = !string.Equals(candidate.Host, original.Host, StringComparison.Ordinal) || candidate.Port != original.Port;
        if (!string.Equals(candidate.Host, original.Host, StringComparison.Ordinal)) candidate.SshHostKey = null;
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
        if (HasActivePrepare(id)) throw new ArgumentException("该连接正在准备远程桌面，请等待完成后再删除。");
        Record? record = Find(id) ?? throw new KeyNotFoundException("找不到这条连接。");
        Record? dependent = _state.Records.FirstOrDefault(r => !string.Equals(r.Id, id, StringComparison.Ordinal)
            && (r.SshJumpHostIds?.Contains(id) ?? false));
        if (dependent is not null)
            throw new ArgumentException("该连接正用作“" + dependent.Alias + "”的 SSH 跳板机，请先调整相关连接的跳板机设置。");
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

    private void AssertSshJumpHosts(Record record)
    {
        AssertRecordFields(record);
        if (record.Kind != RdpKind || record.SshJumpHostIds.Count == 0) return;
        if (record.SshJumpHostIds.Contains(record.Id, StringComparer.Ordinal))
            throw new ArgumentException("不能把当前连接本身设为 SSH 跳板机。");
        foreach (string id in record.SshJumpHostIds)
        {
            Record? jump = Find(id);
            if (jump is null) throw new ArgumentException("所选 SSH 跳板机连接不存在，请重新选择。");
            if (jump.Kind != RdpKind) throw new ArgumentException("SSH 跳板机必须是已保存的远程桌面连接。");
            if (string.IsNullOrWhiteSpace(jump.Username) || (string.IsNullOrEmpty(jump.PasswordProtected) && string.IsNullOrEmpty(jump.SshPrivateKeyProtected)))
                throw new ArgumentException("跳板机“" + jump.Alias + "”缺少可用的用户名和登录凭据。");
        }
    }

    private Record RestoreRecord(string id)
    {
        if (!_undo.TryGetValue(id, out Record? record)) throw new KeyNotFoundException("这条连接已经恢复，或撤销机会已失效。");
        if (Find(record.Id) is not null) throw new ArgumentException("这条连接已经存在。");
        AssertUnique(record);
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

    internal static string RdpArguments(Record record)
    {
        string arguments = "/v:" + FormatRemoteTarget(record.Host, record.Port);
        if (record.RdpScreen == "fullscreen") arguments += " /f";
        else if (record.RdpScreen != RdpScreenDefault)
        {
            string[] size = record.RdpScreen.Split('x');
            arguments += " /w:" + size[0] + " /h:" + size[1];
        }
        if (record.RdpMultiMonitor) arguments += " /multimon";
        return arguments;
    }

    internal static Process StartMstscProcess(string arguments)
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "mstsc.exe");
        if (!File.Exists(path)) throw new FileNotFoundException("找不到 Windows 远程桌面程序 mstsc.exe。", path);
        Process? process = Process.Start(new ProcessStartInfo
        {
            FileName = path,
            Arguments = arguments,
            UseShellExecute = true,
        });
        if (process is null) throw new Win32Exception("无法启动 Windows 远程桌面程序 mstsc.exe。");
        return process;
    }

    private int StartMstsc(string arguments)
    {
        using Process process = StartMstscProcess(arguments);
        return process.Id;
    }

    private static void OpenExternal(string url)
    {
        Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
    }

    private Record ConnectRecord(string id)
    {
        Record snapshot;
        string arguments;
        string target;
        string? password = null;
        lock (_gate)
        {
            // 写本机凭据和启动 mstsc 可能同步切回界面线程。这里只取一份快照，
            // 让自动准备的后台线程在等待界面时能够继续响应状态查询。
            snapshot = (Find(id) ?? throw new KeyNotFoundException("找不到这条连接。")).Clone();
            arguments = RdpArguments(snapshot);
            target = CredentialTarget(snapshot);
            if (!string.IsNullOrEmpty(snapshot.PasswordProtected)) password = UnprotectSecret(snapshot.PasswordProtected);
        }
        bool wroteCredential = false;
        try
        {
            if (!string.IsNullOrEmpty(password))
            {
                if (_desktopWake is not null && !string.IsNullOrWhiteSpace(snapshot.Username))
                {
                    RdpWakeResult wake = _desktopWake.TryWake(snapshot.Host, snapshot.Username, password);
                    Log("RDP_WAKE host=" + snapshot.Host + " outcome=" + wake.Outcome);
                }
                _credentialWriter(target, snapshot.Username, password);
                wroteCredential = true;
            }
            _launcher(arguments);
        }
        catch
        {
            if (wroteCredential && !snapshot.CredentialDeployed) TryCleanup(_credentialCleaner, target);
            throw;
        }
        finally
        {
            password = null;
        }
        lock (_gate)
        {
            Record record = Find(id) ?? throw new KeyNotFoundException("找不到这条连接。");
            if (!string.Equals(record.Host, snapshot.Host, StringComparison.Ordinal) || record.Port != snapshot.Port ||
                !string.Equals(record.Username, snapshot.Username, StringComparison.Ordinal) ||
                !string.Equals(record.PasswordProtected, snapshot.PasswordProtected, StringComparison.Ordinal))
            {
                if (wroteCredential && !snapshot.CredentialDeployed) TryCleanup(_credentialCleaner, target);
                throw new ProvisionException("RECORD_CHANGED", "连接信息已发生变化，未保存本次连接结果。");
            }
            if (wroteCredential)
            {
                record.CredentialDeployed = true;
                record.CredentialTarget = target;
            }
            record.LastConnectedAt = NowMs();
            record.UseCount++;
            SaveState(_state);
            return record.Clone();
        }
    }

    private static bool IsTerminal(PrepareJob job) => job.Status is "succeeded" or "failed";

    private bool HasActivePrepare(string recordId)
    {
        lock (_prepareGate)
        {
            return _prepares.Values.Any(j => string.Equals(j.RecordId, recordId, StringComparison.Ordinal) && !IsTerminal(j));
        }
    }

    private bool AcceptHostKey(string recordId, string expectedHost, string fingerprint)
    {
        lock (_gate)
        {
            Record? record = Find(recordId);
            if (record is null || !string.Equals(record.Host, expectedHost, StringComparison.Ordinal)) return false;
            if (string.IsNullOrEmpty(record.SshHostKey))
            {
                record.SshHostKey = fingerprint;
                SaveState(_state);
                Log("SSH host key recorded for record=" + recordId + " fingerprint=SHA256:" + fingerprint);
                return true;
            }
            bool same = FixedEquals(record.SshHostKey, fingerprint);
            if (!same) Log("SSH host key mismatch for record=" + recordId + "; connection rejected");
            return same;
        }
    }

    private PrepareJob StartPrepareJob(Record record)
    {
        lock (_prepareGate)
        {
            PrepareJob? active = _prepares.Values
                .Where(j => string.Equals(j.RecordId, record.Id, StringComparison.Ordinal) && !IsTerminal(j))
                .OrderByDescending(j => j.UpdatedAt).FirstOrDefault();
            if (active is not null) return active;

            List<PrepareJob> finished = _prepares.Values.Where(IsTerminal).OrderBy(j => j.UpdatedAt).ToList();
            while (_prepares.Count >= 32 && finished.Count > 0)
            {
                _prepares.Remove(finished[0].Id);
                finished.RemoveAt(0);
            }
            var job = new PrepareJob
            {
                Id = "p-" + Guid.NewGuid().ToString("N"), RecordId = record.Id, Host = record.Host, Port = record.Port, UpdatedAt = NowMs(),
            };
            _prepares[job.Id] = job;
            _ = Task.Run(() => RunPrepareJob(job));
            return job;
        }
    }

    private void UpdatePrepareProgress(PrepareJob job, string stage, string message)
    {
        lock (_prepareGate)
        {
            if (IsTerminal(job)) return;
            job.Stage = stage;
            job.Message = message;
            job.UpdatedAt = NowMs();
        }
    }

    private void CompletePrepare(PrepareJob job, PrepareOutcome outcome, Dictionary<string, object?>? launch)
    {
        lock (_prepareGate)
        {
            if (IsTerminal(job)) return;
            job.Status = "succeeded";
            job.Stage = outcome.Stage;
            job.Message = outcome.Message;
            job.Changed = outcome.Changed;
            job.Installed = outcome.Installed;
            job.AlreadyReady = outcome.AlreadyReady;
            job.Launch = launch;
            job.UpdatedAt = NowMs();
        }
    }

    private void FailPrepare(PrepareJob job, string code, string message, string? stage = null)
    {
        lock (_prepareGate)
        {
            if (IsTerminal(job)) return;
            job.Status = "failed";
            if (!string.IsNullOrEmpty(stage)) job.Stage = stage;
            job.ErrorCode = code;
            job.ErrorMessage = message;
            job.UpdatedAt = NowMs();
        }
    }

    private async Task RunPrepareJob(PrepareJob job)
    {
        string? password = null;
        Stopwatch historyTimer = Stopwatch.StartNew();
        try
        {
            PrepareOutcome outcome;
            PrepareRequest request;
            lock (_gate)
            {
                Record record = Find(job.RecordId) ?? throw new ProvisionException("RECORD_CHANGED", "这条连接已不存在，未准备远程桌面。");
                if (!record.AutoPrepare || !string.Equals(record.Host, job.Host, StringComparison.Ordinal) || record.Port != job.Port || string.IsNullOrEmpty(record.PasswordProtected) || string.IsNullOrWhiteSpace(record.Username))
                    throw new ProvisionException("RECORD_CHANGED", "连接信息已发生变化，未准备远程桌面。请重新保存并连接。");
                password = UnprotectSecret(record.PasswordProtected);
                request = new PrepareRequest(record.Host, record.Port, record.Username, password, record.SshHostKey);
            }
            outcome = await _preparer.PrepareAsync(
                request,
                (stage, message) => UpdatePrepareProgress(job, stage, message),
                fingerprint => AcceptHostKey(job.RecordId, job.Host, fingerprint),
                CancellationToken.None).ConfigureAwait(false);
            request = null!;

            UpdatePrepareProgress(job, outcome.Stage, outcome.Message);
            lock (_gate)
            {
                Record record = Find(job.RecordId) ?? throw new ProvisionException("RECORD_CHANGED", "这条连接已不存在，未启动远程桌面。");
                if (!record.AutoPrepare || !string.Equals(record.Host, job.Host, StringComparison.Ordinal) || record.Port != job.Port)
                    throw new ProvisionException("RECORD_CHANGED", "连接信息已发生变化，未启动远程桌面。");
            }
            // ConnectRecord 在锁外写凭据并启动 RDP，避免界面线程等待 _gate 时
            // 与后台的同步 Invoke 相互等待。活动准备任务仍会阻止编辑或删除记录。
            Record connected = ConnectRecord(job.RecordId);
            string remote = FormatRemoteTarget(connected.Host, connected.Port);
            string mstscArguments = RdpArguments(connected);
            var launch = new Dictionary<string, object?>
            {
                ["record"] = PublicRecord(connected),
                ["command"] = "mstsc " + mstscArguments,
                ["target"] = remote,
            };
            Log("PREPARE succeeded job=" + job.Id + " record=" + job.RecordId + " target=" + remote +
                " alreadyReady=" + outcome.AlreadyReady.ToString() + " changed=" + outcome.Changed.ToString());
            CompletePrepare(job, outcome, launch);
            RememberAttempt(job.RecordId, true, "", "", historyTimer.ElapsedMilliseconds, "prepare");
        }
        catch (ProvisionException ex)
        {
            FailPrepare(job, ex.Code, ex.Message);
            RememberAttempt(job.RecordId, false, ex.Code, job.Stage, historyTimer.ElapsedMilliseconds, "prepare");
            Log("PREPARE failed job=" + job.Id + " code=" + ex.Code + " stage=" + job.Stage);
        }
        catch (CredentialUnavailableException ex)
        {
            FailPrepare(job, "CREDENTIAL_UNAVAILABLE", ex.Message);
            RememberAttempt(job.RecordId, false, "CREDENTIAL_UNAVAILABLE", job.Stage, historyTimer.ElapsedMilliseconds, "prepare");
            Log("PREPARE failed job=" + job.Id + " code=CREDENTIAL_UNAVAILABLE");
        }
        catch (Exception ex)
        {
            string code;
            string message;
            string? stage = null;
            if (ex is KeyNotFoundException)
            {
                code = "RECORD_CHANGED";
                message = "这条连接已不存在，未启动远程桌面。";
            }
            else if (ex is FileNotFoundException or Win32Exception || ex.Message.Contains("mstsc", StringComparison.Ordinal) || ex.Message.Contains("远程桌面", StringComparison.Ordinal))
            {
                code = "LAUNCH_FAILED";
                stage = "launch";
                message = ex is FileNotFoundException or Win32Exception ? ex.Message : "Windows 远程桌面启动失败。";
            }
            else
            {
                code = "PREPARE_FAILED";
                message = "准备或启动远程桌面时发生内部错误，请稍后重试。";
            }
            FailPrepare(job, code, message, stage);
            RememberAttempt(job.RecordId, false, code, stage ?? job.Stage, historyTimer.ElapsedMilliseconds, "prepare");
            Log("PREPARE failed job=" + job.Id + " code=" + code + " type=" + ex.GetType().Name);
        }
        finally
        {
            password = null;
        }
    }

    private Dictionary<string, object?> PublicPrepareJob(PrepareJob job)
    {
        lock (_prepareGate)
        {
            return new Dictionary<string, object?>
            {
                ["id"] = job.Id,
                ["recordId"] = job.RecordId,
                ["status"] = job.Status,
                ["stage"] = job.Stage,
                ["message"] = job.Message,
                ["changed"] = job.Changed,
                ["installed"] = job.Installed,
                ["alreadyReady"] = job.AlreadyReady,
                ["error"] = job.ErrorCode is null ? null : new Dictionary<string, object?> { ["code"] = job.ErrorCode, ["message"] = job.ErrorMessage },
                ["launch"] = job.Launch,
            };
        }
    }

    private static Dictionary<string, object?> PublicRecord(Record r) => new()
    {
        ["id"] = r.Id, ["kind"] = r.Kind, ["alias"] = r.Alias, ["host"] = r.Host, ["port"] = r.Port, ["username"] = r.Username,
        ["group"] = r.Group, ["pinned"] = r.Pinned, ["lastConnectedAt"] = r.LastConnectedAt, ["useCount"] = r.UseCount,
        ["createdAt"] = r.CreatedAt, ["hasPassword"] = !string.IsNullOrEmpty(r.PasswordProtected), ["autoPrepare"] = r.AutoPrepare,
        ["hasSshKey"] = !string.IsNullOrEmpty(r.SshPrivateKeyProtected), ["hasSshKeyPassphrase"] = !string.IsNullOrEmpty(r.SshKeyPassphraseProtected),
        ["rdpScreen"] = r.RdpScreen, ["rdpMultiMonitor"] = r.RdpMultiMonitor,
        ["sshJumpHostIds"] = (r.SshJumpHostIds ?? new List<string>()).ToArray(),
        ["sshForwards"] = (r.SshForwards ?? new List<SshForwardTemplate>()).Select(item => new Dictionary<string, object?>
        {
            ["name"] = item.Name, ["localPort"] = item.LocalPort, ["remoteHost"] = item.RemoteHost, ["remotePort"] = item.RemotePort,
        }).ToArray(),
    };

    private static void ValidateSshPrivateKey(string privateKey, string keyPassphrase)
    {
        try { SshWorkspaceManager.ValidatePrivateKey(privateKey, keyPassphrase); }
        catch (SshWorkspaceException ex) { throw new ArgumentException(ex.Message); }
    }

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
        string verb = method.ToUpperInvariant();
        int query = target.IndexOf('?');
        string path = query >= 0 ? target[..query] : target;
        // Discovery may wait for ADB and a TCP probe. Run only its read-only probing
        // outside the vault lock so typing, saving and other API requests never
        // wait on a slow or disconnected USB device. The candidate hints are
        // attached afterwards under the lock against the current saved records.
        if (verb == "POST" && path == "/api/usb-discovery")
        {
            ApiResponse? rejected;
            lock (_gate) rejected = ValidateUsbDiscoveryRequest(host, origin, token);
            if (rejected is not null) return rejected;
            UsbDiscoveryResult discovered;
            try
            {
                discovered = _usbDiscovery.Discover();
            }
            catch (Exception ex)
            {
                return FailureResponse(ex);
            }
            lock (_gate)
            {
                try
                {
                    return CompleteUsbDiscovery(discovered);
                }
                catch (Exception ex)
                {
                    return FailureResponse(ex);
                }
            }
        }
        if (verb == "POST" && path == "/api/usb-lan-address")
        {
            ApiResponse? rejected;
            lock (_gate) rejected = ValidateUsbDiscoveryRequest(host, origin, token);
            if (rejected is not null) return rejected;
            try
            {
                return ResolveUsbLanAddress(body);
            }
            catch (Exception ex)
            {
                return FailureResponse(ex);
            }
        }
        // Update metadata comes from the public internet and must never hold the
        // vault lock or freeze editing while GitHub is slow or unreachable.
        if (verb == "GET" && path == "/api/update-check")
        {
            lock (_gate)
            {
                ApiResponse? rejected = ValidateUsbDiscoveryRequest(host, origin, token);
                if (rejected is not null) return rejected;
            }
            return CheckForUpdates();
        }
        // 在线检测复用只读 TCP/ADB 状态查询；不进入 SSH、不启动远程桌面，
        // 也不持有记录锁，因此离线路由的超时不会阻塞界面编辑。
        if (verb == "GET" && path == "/api/statuses")
        {
            lock (_gate)
            {
                ApiResponse? rejected = ValidateUsbDiscoveryRequest(host, origin, token);
                if (rejected is not null) return rejected;
            }
            return CheckRecordStatuses();
        }
        // Capability inspection performs bounded SSH/TCP probes only. Keep it outside
        // the vault lock so an offline board never blocks card editing or shutdown.
        if (verb == "POST" && path.StartsWith("/api/records/", StringComparison.Ordinal) && path.EndsWith("/inspect", StringComparison.Ordinal))
        {
            lock (_gate)
            {
                ApiResponse? rejected = ValidateUsbDiscoveryRequest(host, origin, token);
                if (rejected is not null) return rejected;
            }
            try
            {
                return InspectRecord(path, token);
            }
            catch (ProvisionException ex)
            {
                int status = ex.Code.StartsWith("SSH_", StringComparison.Ordinal) ? 502 : ex.Code == "NOT_FOUND" ? 404 : 409;
                Log("INSPECT failed code=" + ex.Code);
                return Error(status, ex.Code, ex.Message);
            }
            catch (CredentialUnavailableException ex)
            {
                return Error(409, "CREDENTIAL_UNAVAILABLE", ex.Message);
            }
            catch (Exception ex)
            {
                return FailureResponse(ex is KeyNotFoundException ? ex : new ProvisionException("INSPECT_FAILED", "体检时发生内部错误，请稍后重试。"));
            }
        }
        // Hardware information is a bounded read-only query over the saved connection.
        // Like inspection it runs outside the vault lock so a slow device cannot block editing.
        if (verb == "POST" && path.StartsWith("/api/records/", StringComparison.Ordinal) && path.EndsWith("/device-info", StringComparison.Ordinal))
        {
            lock (_gate)
            {
                ApiResponse? rejected = ValidateUsbDiscoveryRequest(host, origin, token);
                if (rejected is not null) return rejected;
            }
            try
            {
                return DeviceInfoRecord(path, token);
            }
            catch (DeviceInfoException ex)
            {
                Log("DEVICE_INFO failed code=" + ex.Code);
                return Error(ex.Status, ex.Code, ex.Message);
            }
            catch (Exception ex)
            {
                Log("DEVICE_INFO failed type=" + ex.GetType().Name);
                return Error(500, "DEVICE_INFO_FAILED", "读取设备信息时发生内部错误，请稍后重试。");
            }
        }
        // Orin 的 Wi‑Fi 配置经 USB SSH 网关进行，不占用局域网地址或修改记录。
        // 只复制本地保存的登录凭据；网络操作在记录锁外串行执行。
        if (verb == "POST" && path.StartsWith("/api/records/", StringComparison.Ordinal) &&
            (path.EndsWith("/orin-wifi-probe", StringComparison.Ordinal) || path.EndsWith("/orin-wifi-connect", StringComparison.Ordinal)))
        {
            bool connect = path.EndsWith("/orin-wifi-connect", StringComparison.Ordinal);
            string suffix = connect ? "/orin-wifi-connect" : "/orin-wifi-probe";
            string recordId = "";
            string username = "";
            string password = "";
            lock (_gate)
            {
                ApiResponse? rejected = ValidateUsbDiscoveryRequest(host, origin, token);
                if (rejected is not null) return rejected;
                const string prefix = "/api/records/";
                recordId = Uri.UnescapeDataString(path[prefix.Length..^suffix.Length]);
                if (recordId.Length == 0 || recordId.Contains('/')) return Error(404, "NOT_FOUND", "没有这个连接记录。");
                Record? wifiRecord = Find(recordId);
                if (wifiRecord is null) return Error(404, "NOT_FOUND", "没有这个连接记录。");
                if (wifiRecord.Kind != RdpKind) return Error(409, "ORIN_WIFI_RDP_ONLY", "通过 NVIDIA USB 配置 Wi‑Fi 仅适用于已保存的 RDP 连接。");
                if (string.IsNullOrWhiteSpace(wifiRecord.Username) || string.IsNullOrEmpty(wifiRecord.PasswordProtected))
                    return Error(409, "ORIN_WIFI_LOGIN_UNAVAILABLE", "请先在这台连接中保存用于 USB SSH 的用户名和密码。");
                username = wifiRecord.Username;
                try { password = UnprotectSecret(wifiRecord.PasswordProtected); }
                catch (CredentialUnavailableException)
                {
                    return Error(409, "ORIN_WIFI_LOGIN_UNAVAILABLE", "无法读取已保存的密码，请重新保存这台连接的密码后再试。");
                }
            }
            try
            {
                lock (_orinWifiGate)
                {
                    if (!connect)
                    {
                        WifiSnapshot snapshot = _orinWifi.Probe(username, password);
                        Log("ORIN_WIFI probe succeeded record=" + recordId);
                        return Json(200, snapshot);
                    }
                    string ssid;
                    string wifiPassword;
                    try
                    {
                        using JsonDocument wifiDoc = ParseBody(body);
                        ssid = GetString(wifiDoc.RootElement, "ssid", "");
                        wifiPassword = GetString(wifiDoc.RootElement, "password", "");
                    }
                    catch (ArgumentException ex)
                    {
                        return Error(400, "ORIN_WIFI_INVALID_REQUEST", ex.Message);
                    }
                    WifiSnapshot connected = _orinWifi.Connect(username, password, ssid, wifiPassword);
                    wifiPassword = "";
                    Log("ORIN_WIFI connect succeeded record=" + recordId + " changed=" + connected.changed.ToString());
                    return Json(200, connected);
                }
            }
            catch (WifiOperationException ex)
            {
                Log("ORIN_WIFI " + (connect ? "connect" : "probe") + " failed record=" + recordId + " code=" + ex.Code);
                return Error(ex.Status, ex.Code, ex.Message);
            }
            catch (Exception ex)
            {
                Log("ORIN_WIFI " + (connect ? "connect" : "probe") + " failed record=" + recordId + " type=" + ex.GetType().Name);
                return Error(500, "ORIN_WIFI_FAILED", "操作未完成，请稍后重试。");
            }
            finally { password = ""; }
        }
        // Wi-Fi 配置只走 RK 的 ADB 管理通道；扫描/关联/DHCP 可能耗时较久，
        // 因此仅复制序列号后释放记录锁，并用独立的串行锁避免并发改写无线配置。
        if (verb == "POST" && path.StartsWith("/api/records/", StringComparison.Ordinal) &&
            (path.EndsWith("/wifi-probe", StringComparison.Ordinal) || path.EndsWith("/wifi-connect", StringComparison.Ordinal)))
        {
            bool connect = path.EndsWith("/wifi-connect", StringComparison.Ordinal);
            string suffix = connect ? "/wifi-connect" : "/wifi-probe";
            string recordId = "";
            string serial = "";
            lock (_gate)
            {
                ApiResponse? rejected = ValidateUsbDiscoveryRequest(host, origin, token);
                if (rejected is not null) return rejected;
                const string prefix = "/api/records/";
                recordId = Uri.UnescapeDataString(path[prefix.Length..^suffix.Length]);
                if (recordId.Length == 0 || recordId.Contains('/')) return Error(404, "NOT_FOUND", "没有这个连接记录。");
                Record? wifiRecord = Find(recordId);
                if (wifiRecord is null) return Error(404, "NOT_FOUND", "没有这个连接记录。");
                if (wifiRecord.Kind != AdbVncKind) return Error(409, "WIFI_ADB_ONLY", "通过 USB 配置 Wi‑Fi 仅适用于已保存的 RK ADB 连接。");
                serial = wifiRecord.Host;
            }
            try
            {
                lock (_wifiGate)
                {
                    if (!connect)
                    {
                        WifiSnapshot snapshot = _adbWifi.Probe(serial);
                        Log("WIFI probe succeeded record=" + recordId);
                        return Json(200, snapshot);
                    }
                    string ssid;
                    string password;
                    using (JsonDocument wifiDoc = ParseBody(body))
                    {
                        ssid = GetString(wifiDoc.RootElement, "ssid", "");
                        password = GetString(wifiDoc.RootElement, "password", "");
                    }
                    WifiSnapshot connected = _adbWifi.Connect(serial, ssid, password);
                    password = "";
                    Log("WIFI connect succeeded record=" + recordId);
                    return Json(200, connected);
                }
            }
            catch (WifiOperationException ex)
            {
                Log("WIFI " + (connect ? "connect" : "probe") + " failed record=" + recordId + " code=" + ex.Code);
                return Error(ex.Status, ex.Code, ex.Message);
            }
            catch (Exception ex)
            {
                Log("WIFI " + (connect ? "connect" : "probe") + " failed record=" + recordId + " type=" + ex.GetType().Name);
                return Error(500, "WIFI_FAILED", "Wi‑Fi 操作未完成，请稍后重试。");
            }
        }
        // 连接诊断仅探测 TCP/ADB 并读取本地历史；不进行 SSH 登录、不改设备。
        if (verb == "POST" && path.StartsWith("/api/records/", StringComparison.Ordinal) &&
            (path.EndsWith("/diagnose", StringComparison.Ordinal) || path.EndsWith("/diagnostic-export", StringComparison.Ordinal)))
        {
            lock (_gate)
            {
                ApiResponse? rejected = ValidateUsbDiscoveryRequest(host, origin, token);
                if (rejected is not null) return rejected;
            }
            return path.EndsWith("/diagnostic-export", StringComparison.Ordinal)
                ? ExportDiagnosticRecord(path, token)
                : DiagnoseRecord(path, token);
        }
        // SSH authenticates and negotiates host keys outside the vault lock. The
        // terminal/SFTP window owns its session and closes it when dismissed.
        if (verb == "POST" && path.StartsWith("/api/records/", StringComparison.Ordinal) && path.EndsWith("/ssh-workspace", StringComparison.Ordinal))
        {
            ApiResponse? rejected;
            Record? sessionRecord = null;
            string sessionPassword = "";
            string sessionPrivateKey = "";
            string sessionKeyPassphrase = "";
            string sessionId = "";
            bool sessionIsAdb = false;
            List<SshWorkspaceHop> sessionJumps = new();
            List<SshForwardTemplate> sessionForwards = new();
            try
            {
                lock (_gate)
                {
                    rejected = ValidateUsbDiscoveryRequest(host, origin, token);
                    if (rejected is not null) return rejected;
                    const string prefix = "/api/records/";
                    sessionId = Uri.UnescapeDataString(path[prefix.Length..^"/ssh-workspace".Length]);
                    if (sessionId.Length == 0 || sessionId.Contains('/')) return Error(404, "NOT_FOUND", "没有这个连接记录。");
                    Record found = Find(sessionId) ?? throw new KeyNotFoundException("没有这个连接记录。");
                    if (found.Kind == AdbVncKind)
                    {
                        sessionIsAdb = true;
                        sessionRecord = found.Clone();
                        goto WorkspaceSessionReady;
                    }
                    if (found.Kind != RdpKind) return Error(409, "SSH_RDP_ONLY", "终端与文件互传仅用于已保存的远程桌面或 RK ADB 连接。");
                    if (string.IsNullOrWhiteSpace(found.Username)
                        || (string.IsNullOrEmpty(found.PasswordProtected) && string.IsNullOrEmpty(found.SshPrivateKeyProtected)))
                        return Error(409, "SSH_CREDENTIALS_MISSING", "SSH 终端和文件互传需要远程桌面连接中的用户名，以及密码或 SSH 私钥。");
                    if ((found.SshJumpHostIds ?? new List<string>()).Count > 0)
                        return Error(409, "SSH_JUMP_UNSUPPORTED", "Windows 客户端暂不支持 SSH 跳板机，请使用 Linux 客户端，或先从连接中移除跳板机后直连目标设备。");
                    if ((found.SshForwards ?? new List<SshForwardTemplate>()).Count > 0)
                        return Error(409, "SSH_FORWARD_UNSUPPORTED", "Windows 客户端暂不支持 SSH 本地端口转发，请使用 Linux 客户端，或先移除本地转发设置后直连目标设备。");
                    sessionRecord = found.Clone();
                    sessionForwards = (found.SshForwards ?? new List<SshForwardTemplate>()).Select(item => item.Clone()).ToList();
                    if (!string.IsNullOrEmpty(found.PasswordProtected)) sessionPassword = UnprotectSecret(found.PasswordProtected);
                    if (!string.IsNullOrEmpty(found.SshPrivateKeyProtected))
                    {
                        sessionPrivateKey = UnprotectSecret(found.SshPrivateKeyProtected);
                        if (!string.IsNullOrEmpty(found.SshKeyPassphraseProtected)) sessionKeyPassphrase = UnprotectSecret(found.SshKeyPassphraseProtected);
                    }
                    foreach (string jumpId in found.SshJumpHostIds ?? new List<string>())
                    {
                        Record? jump = Find(jumpId);
                        if (jump is null || jump.Kind != RdpKind || string.Equals(jump.Id, found.Id, StringComparison.Ordinal)
                            || string.IsNullOrWhiteSpace(jump.Username)
                            || (string.IsNullOrEmpty(jump.PasswordProtected) && string.IsNullOrEmpty(jump.SshPrivateKeyProtected)))
                        {
                            rejected = Error(409, "SSH_JUMP_UNAVAILABLE", "SSH 跳板机连接不可用，请检查其地址、用户名和登录凭据。");
                            return rejected;
                        }
                        string jumpPassword = string.IsNullOrEmpty(jump.PasswordProtected) ? "" : UnprotectSecret(jump.PasswordProtected);
                        string jumpKey = string.IsNullOrEmpty(jump.SshPrivateKeyProtected) ? "" : UnprotectSecret(jump.SshPrivateKeyProtected);
                        string jumpPassphrase = string.IsNullOrEmpty(jump.SshKeyPassphraseProtected) ? "" : UnprotectSecret(jump.SshKeyPassphraseProtected);
                        string jumpHost = jump.Host;
                        string jumpPin = jump.SshHostKey ?? "";
                        sessionJumps.Add(new SshWorkspaceHop
                        {
                            Host = jumpHost,
                            Username = jump.Username,
                            Password = jumpPassword,
                            PrivateKey = jumpKey,
                            KeyPassphrase = jumpPassphrase,
                            HostKey = jumpPin,
                            Label = jump.Alias,
                            AcceptHostKey = fp => AcceptHostKey(jumpId, jumpHost, fp),
                        });
                    }
                }
            WorkspaceSessionReady:
                ;
            }
            catch (Exception ex)
            {
                return FailureResponse(ex);
            }
            try
            {
                if (sessionIsAdb)
                {
                    var adbSession = new AdbWorkspaceSession(AdbVnc.WorkspaceAdbPath, sessionRecord!.Host, sessionRecord.Alias, Log);
                    Action<ISshWorkspaceSession>? opener = SshWorkspaceOpener;
                    if (opener is null) { adbSession.Dispose(); throw new SshWorkspaceException("SSH_UI_UNAVAILABLE", "当前窗口无法打开 ADB 工作台。"); }
                    try { opener(adbSession); }
                    catch { adbSession.Dispose(); throw; }
                }
                else
                {
                    _sshWorkspace.OpenAsync(sessionRecord!, sessionPassword, sessionPrivateKey, sessionKeyPassphrase, sessionJumps, sessionForwards,
                        fp => AcceptHostKey(sessionId, sessionRecord!.Host, fp), CancellationToken.None).GetAwaiter().GetResult();
                }
                sessionPassword = "";
                sessionPrivateKey = "";
                sessionKeyPassphrase = "";
                sessionJumps.Clear();
                Log("POST /api/records/" + sessionId + "/ssh-workspace -> 200");
                return Json(200, new { ok = true });
            }
            catch (SshWorkspaceException ex)
            {
                int status = ex.Code.StartsWith("SSH_", StringComparison.Ordinal) ? 502 : 409;
                Log("POST /api/records/" + sessionId + "/ssh-workspace failed code=" + ex.Code);
                return Error(status, ex.Code, ex.Message);
            }
            catch (CredentialUnavailableException ex)
            {
                return Error(503, "CREDENTIAL_UNAVAILABLE", ex.Message);
            }
            catch (Exception ex)
            {
                Log("POST /api/records/" + sessionId + "/ssh-workspace failed type=" + ex.GetType().Name);
                return Error(500, "SSH_WORKSPACE_FAILED", "无法打开 SSH 工作台，请稍后重试。");
            }
        }
        lock (_gate)
        {
            try
            {
                return Route(verb, target, host, origin, token, body);
            }
            catch (Exception ex)
            {
                return FailureResponse(ex);
            }
        }
    }

    private ApiResponse? ValidateUsbDiscoveryRequest(string? host, string? origin, string? token)
    {
        if (!string.Equals(host, ApiHost, StringComparison.OrdinalIgnoreCase))
            return Error(403, "BAD_HOST", "请求来源无效。");
        if (!string.IsNullOrEmpty(origin) && !string.Equals(origin, AppOrigin, StringComparison.OrdinalIgnoreCase))
            return Error(403, "BAD_ORIGIN", "请求来源无效。");
        if (!FixedEquals(token, _token))
            return Error(401, "UNAUTHORIZED", "会话已失效，请重新运行 RemoteHelper。");
        return null;
    }

    private ApiResponse InspectRecord(string path, string? token)
    {
        const string prefix = "/api/records/";
        string id = Uri.UnescapeDataString(path[prefix.Length..^"/inspect".Length]);
        if (id.Contains('/')) throw new KeyNotFoundException("没有这个连接记录。");
        if (_preparer is not IRemotePreparerInspector inspector)
            throw new ProvisionException("INSPECT_UNSUPPORTED", "当前准备器不支持只读能力体检。");
        PrepareRequest request;
        lock (_gate)
        {
            if (!FixedEquals(token, _token)) throw new ProvisionException("UNAUTHORIZED", "会话已失效，请重新运行 RemoteHelper。");
            Record record = Find(id) ?? throw new ProvisionException("NOT_FOUND", "没有这个连接记录。");
            if (record.Kind != RdpKind)
                throw new ProvisionException("INSPECT_UNSUPPORTED", "能力体检目前仅适用于 Ubuntu RDP 连接；RK 远程桌面继续使用 USB ADB 内置预览。");
            if (record.Port != ProvisioningPolicy.Instance.RdpPort)
                throw new ProvisionException("UNSUPPORTED_RDP_PORT", "体检仅支持默认 RDP 端口 3389。");
            if (string.IsNullOrWhiteSpace(record.Username))
                throw new ProvisionException("MISSING_USERNAME", "请先在此连接中填写用于 SSH 登录的用户名。");
            if (string.IsNullOrEmpty(record.PasswordProtected))
                throw new ProvisionException("MISSING_PASSWORD", "此连接没有已保存的密码。请编辑连接、保存密码后再体检。");
            request = new PrepareRequest(record.Host, record.Port, record.Username, UnprotectSecret(record.PasswordProtected), record.SshHostKey);
        }
        ProvisionReport report = inspector.InspectAsync(request, fingerprint => AcceptHostKey(id, request.Host, fingerprint), CancellationToken.None).GetAwaiter().GetResult();
        request = null!;
        Log("INSPECT ok record=" + id + " supported=" + report.Supported.ToString() + " ready=" + report.Ready.ToString());
        return new ApiResponse { Status = 200, Body = JsonSerializer.Serialize(new { ok = true, report }, ReportJson) };
    }

    private ApiResponse DeviceInfoRecord(string path, string? token)
    {
        const string prefix = "/api/records/";
        const string suffix = "/device-info";
        string id = Uri.UnescapeDataString(path[prefix.Length..^suffix.Length]);
        if (id.Length == 0 || id.Contains('/')) throw new DeviceInfoException(404, "NOT_FOUND", "没有这个连接记录。");
        Record snapshot;
        string? password = null;
        lock (_gate)
        {
            if (!FixedEquals(token, _token)) throw new DeviceInfoException(401, "UNAUTHORIZED", "会话已失效，请重新运行 RemoteHelper。");
            Record? record = Find(id) ?? throw new DeviceInfoException(404, "NOT_FOUND", "没有这个连接记录。");
            snapshot = record.Clone();
            if (snapshot.Kind == RdpKind && !string.IsNullOrEmpty(snapshot.PasswordProtected))
            {
                try { password = UnprotectSecret(snapshot.PasswordProtected); }
                catch (CredentialUnavailableException ex)
                {
                    // The same-address ADB fallback can still provide read-only hardware data.
                    Log("DEVICE_INFO credential unavailable record=" + id + " type=" + ex.GetType().Name);
                }
            }
        }
        try
        {
            DeviceInfoReport info = _deviceInfo.Collect(snapshot, password,
                fingerprint => AcceptHostKey(id, snapshot.Host, fingerprint), CancellationToken.None);
            Log("DEVICE_INFO ok record=" + id + " transport=" + info.Transport + " warnings=" + info.Warnings.Count);
            return Json(200, new { ok = true, info });
        }
        finally { password = null; }
    }

    private (Record? Record, ApiResponse? Error) DiagnosticRecordSnapshot(string path, string suffix, string? token)
    {
        const string prefix = "/api/records/";
        string id = Uri.UnescapeDataString(path[prefix.Length..^suffix.Length]);
        if (id.Length == 0 || id.Contains('/')) return (null, Error(404, "NOT_FOUND", "没有这个连接记录。"));
        lock (_gate)
        {
            if (!FixedEquals(token, _token)) return (null, Error(401, "UNAUTHORIZED", "会话已失效，请重新运行 RemoteHelper。"));
            Record? record = Find(id);
            return record is null ? (null, Error(404, "NOT_FOUND", "没有这个连接记录。")) : (record.Clone(), null);
        }
    }

    private ApiResponse DiagnoseRecord(string path, string? token)
    {
        var (record, failure) = DiagnosticRecordSnapshot(path, "/diagnose", token);
        if (failure is not null) return failure;
        try
        {
            DiagnosticReport report = _diagnostics.DiagnoseAsync(record!).GetAwaiter().GetResult();
            Log("DIAGNOSE ok record=" + record!.Id + " summary=" + report.Summary + " checks=" + report.Checks.Count);
            return Json(200, new { ok = true, report });
        }
        catch (Exception ex)
        {
            Log("DIAGNOSE failed record=" + record!.Id + " type=" + ex.GetType().Name);
            return Error(502, "DIAGNOSE_FAILED", "暂时无法完成连接诊断，请稍后重试。");
        }
    }

    private ApiResponse ExportDiagnosticRecord(string path, string? token)
    {
        var (record, failure) = DiagnosticRecordSnapshot(path, "/diagnostic-export", token);
        if (failure is not null) return failure;
        try
        {
            DiagnosticReport report = _diagnostics.DiagnoseAsync(record!).GetAwaiter().GetResult();
            DiagnosticExport exported = _diagnostics.Export(record!, report, AppVersion);
            Log("DIAGNOSTIC export record=" + record!.Id + " chars=" + exported.Text.Length);
            return Json(200, new { ok = true, path = exported.Path, text = exported.Text });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log("DIAGNOSTIC export failed record=" + record!.Id + " type=" + ex.GetType().Name);
            return Error(500, "DIAGNOSTIC_EXPORT_FAILED", "无法保存脱敏报告，请检查应用数据目录的写入权限。");
        }
    }

    private ApiResponse CompleteUsbDiscovery(UsbDiscoveryResult result)
    {
        foreach (UsbDeviceCandidate candidate in result.Devices) candidate.DuplicateOf = FindUsbDuplicate(candidate);
        Log("USB_DISCOVERY devices=" + result.Devices.Count + " duplicates=" + result.Devices.Count(item => item.DuplicateOf is not null));
        return Json(200, new { ok = true, devices = result.Devices, warnings = result.Warnings });
    }

    private ApiResponse ResolveUsbLanAddress(string? body)
    {
        string gateway, username, password;
        using (JsonDocument doc = ParseBody(body))
        {
            gateway = GetString(doc.RootElement, "gateway", "");
            username = GetString(doc.RootElement, "username", "");
            password = GetString(doc.RootElement, "password", "");
        }
        try
        {
            UsbDeviceCandidate candidate = _usbDiscovery.ResolveLan(gateway, username, password);
            lock (_gate)
            {
                candidate.DuplicateOf = FindUsbDuplicate(candidate);
                Log("USB_LAN devices=1 duplicate=" + (candidate.DuplicateOf is not null).ToString());
                return Json(200, new { ok = true, device = candidate });
            }
        }
        finally { password = ""; }
    }

    private ApiResponse CheckForUpdates()
    {
        ReleaseUpdateInfo info;
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6)))
        {
            try
            {
                info = ReleaseUpdater.Evaluate(_releaseFeed(timeout.Token), AppVersion);
            }
            catch (OperationCanceledException)
            {
                info = ReleaseUpdater.UnavailableResult(AppVersion);
            }
            catch (Exception ex)
            {
                info = ReleaseUpdater.UnavailableResult(AppVersion);
                Log("UPDATE_CHECK unavailable error=" + ex.GetType().Name);
            }
        }
        lock (_updateGate)
        {
            if (info.Status == ReleaseUpdater.Available) _verifiedReleaseUrl = info.ReleaseUrl;
            else if (info.Status == ReleaseUpdater.UpToDate) _verifiedReleaseUrl = null;
        }
        Log("UPDATE_CHECK status=" + info.Status + " current=" + info.CurrentVersion +
            " latest=" + (info.LatestVersion ?? "-"));
        return Json(200, new
        {
            ok = true,
            status = info.Status,
            currentVersion = info.CurrentVersion,
            latestVersion = info.LatestVersion,
            releaseUrl = info.ReleaseUrl,
        });
    }

    /// <summary>
    /// 批量查看已保存卡片的在线状态。RDP 仅探测对应 TCP 端口；RK 仅执行一次
    /// adb get-state，不读取画面、不唤醒桌面。并发探测且每项均有超时。
    /// </summary>
    private ApiResponse CheckRecordStatuses()
    {
        List<(string Id, string Kind, string Host, int Port)> targets;
        lock (_gate)
        {
            targets = _state.Records.Select(r => (r.Id, r.Kind, r.Host, r.Port)).ToList();
        }
        Task<(string id, string status)>[] probes = targets.Select(async target =>
        {
            string status;
            if (target.Kind == AdbVncKind)
            {
                status = AdbVnc.ProbeState(target.Host);
            }
            else
            {
                try
                {
                    status = await _tcpProbe(target.Host, target.Port, CancellationToken.None).ConfigureAwait(false) ? "online" : "offline";
                }
                catch { status = "unknown"; }
            }
            return (target.Id, status);
        }).ToArray();
        try { Task.WhenAll(probes).GetAwaiter().GetResult(); }
        catch { /* 每项已独立归类，单项失败不影响其它卡片 */ }
        var statuses = probes.Select(p => new { id = p.Result.id, status = p.Result.status }).ToArray();
        return Json(200, new { ok = true, statuses, intervalSeconds = 60 });
    }

    private ApiResponse FailureResponse(Exception ex)
    {
        int status;
        string code;
        string display;
        if (ex is AdbVncException adbVncError)
        {
            status = adbVncError.Status; code = adbVncError.Code; display = adbVncError.Message;
        }
        else if (ex is CredentialUnavailableException)
        {
            status = 409; code = "CREDENTIAL_UNAVAILABLE"; display = ex.Message;
        }
        else if (ex is DuplicateConnectionException)
        {
            status = 409; code = "DUPLICATE_CONNECTION"; display = ex.Message;
        }
        else if (ex is UsbLanException usbLanError)
        {
            status = usbLanError.Status; code = usbLanError.Code; display = usbLanError.Message;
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
        if (method == "GET" && path == "/api/config/export")
        {
            return ExportPortableConfig();
        }
        if (method == "POST" && path == "/api/config/import")
        {
            string raw;
            using (JsonDocument importDocument = ParseBody(body)) raw = GetString(importDocument.RootElement, "config", "");
            ApiResponse imported = ImportPortableConfig(raw);
            Log("POST /api/config/import -> 200");
            return imported;
        }
        if (method == "POST" && path == "/api/backup/export")
        {
            string passphrase;
            using (JsonDocument backupDocument = ParseBody(body)) passphrase = GetString(backupDocument.RootElement, "passphrase", "");
            return ExportCredentialBackup(passphrase);
        }
        if (method == "POST" && path == "/api/backup/restore")
        {
            using JsonDocument backupDocument = ParseBody(body);
            return RestoreCredentialBackup(GetString(backupDocument.RootElement, "backup", ""),
                GetString(backupDocument.RootElement, "passphrase", ""), GetBool(backupDocument.RootElement, "confirmed", false));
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
        if (method == "POST" && path == "/api/open-project")
        {
            try
            {
                _externalOpener(ProjectUrl);
                Log("POST /api/open-project -> 200");
                return Json(200, new { ok = true, url = ProjectUrl });
            }
            catch (Exception ex)
            {
                Log("POST /api/open-project -> 500 " + ex.GetType().Name);
                return Error(500, "OPEN_FAILED", "无法打开项目主页，请在浏览器中访问 " + ProjectUrl + "。");
            }
        }
        if (method == "POST" && path == "/api/open-release")
        {
            string? url;
            lock (_updateGate) url = _verifiedReleaseUrl;
            if (url is null) return Error(409, "NO_UPDATE_AVAILABLE", "当前没有可用的新版本发布页，请先检查更新。");
            try
            {
                _externalOpener(url);
                Log("POST /api/open-release -> 200");
                return Json(200, new { ok = true, url });
            }
            catch (Exception ex)
            {
                Log("POST /api/open-release -> 500 " + ex.GetType().Name);
                return Error(500, "OPEN_RELEASE_FAILED", "无法打开浏览器，请手动访问 " + url + "。");
            }
        }
        if (method == "POST" && path == "/api/usb-discovery")
        {
            UsbDiscoveryResult result = _usbDiscovery.Discover();
            return CompleteUsbDiscovery(result);
        }
        if (method == "POST" && path == "/api/usb-lan-address")
            return ResolveUsbLanAddress(body);

        Match prepare = PrepareRoute.Match(path);
        if (prepare.Success)
        {
            string jobId = Uri.UnescapeDataString(prepare.Groups[1].Value);
            if (method != "GET") return Error(405, "METHOD_NOT_ALLOWED", "不支持这个请求方法。");
            PrepareJob? job;
            lock (_prepareGate) _prepares.TryGetValue(jobId, out job);
            if (job is null) return Error(404, "NOT_FOUND", "找不到这次环境准备任务。");
            return Json(200, new { ok = true, job = PublicPrepareJob(job) });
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
                using JsonDocument connectDoc = ParseBody(body);
                Record record = Find(id) ?? throw new KeyNotFoundException("找不到这条连接。");
                if (record.Kind == AdbVncKind)
                {
                    string language = GetString(connectDoc.RootElement, "lang", "zh").StartsWith("en", StringComparison.OrdinalIgnoreCase) ? "en" : "zh";
                    Stopwatch started = Stopwatch.StartNew();
                    string adbCommand;
                    try
                    {
                        adbCommand = AdbVnc.Connect(record.Host, record.Port, record.Alias, language);
                    }
                    catch (Exception ex)
                    {
                        RememberAttempt(record.Id, false, ConnectionDiagnostics.Classify(ex), "", started.ElapsedMilliseconds, "adb");
                        throw;
                    }
                    record.LastConnectedAt = NowMs();
                    record.UseCount++;
                    SaveState(_state);
                    RememberAttempt(record.Id, true, "", "", started.ElapsedMilliseconds, "adb");
                    Log("POST /api/records/" + id + "/connect -> 200 adb-vnc serial=" + record.Host);
                    return Json(200, new { ok = true, record = PublicRecord(record), command = adbCommand, target = record.Host });
                }
                if (record.AutoPrepare)
                {
                    AssertAutoPrepare(record, !string.IsNullOrEmpty(record.PasswordProtected));
                    PrepareJob job = StartPrepareJob(record);
                    Log("POST /api/records/" + id + "/connect -> 202 job=" + job.Id);
                    return Json(202, new { ok = true, preparing = true, jobId = job.Id, record = PublicRecord(record) });
                }
                Stopwatch directStarted = Stopwatch.StartNew();
                Record connected;
                try
                {
                    connected = ConnectRecord(id);
                }
                catch (Exception ex)
                {
                    RememberAttempt(id, false, ConnectionDiagnostics.Classify(ex), "", directStarted.ElapsedMilliseconds, "direct");
                    throw;
                }
                RememberAttempt(id, true, "", "", directStarted.ElapsedMilliseconds, "direct");
                string remote = FormatRemoteTarget(connected.Host, connected.Port);
                string mstscArguments = RdpArguments(connected);
                Log("POST /api/records/" + id + "/connect -> 200 target=" + remote);
                return Json(200, new { ok = true, record = PublicRecord(connected), command = "mstsc " + mstscArguments, target = remote });
            }
            if (method == "POST" && (action == "screenshot" || action == "reboot"))
            {
                Record record = Find(id) ?? throw new KeyNotFoundException("找不到这条连接。");
                if (action == "reboot")
                {
                    using JsonDocument confirm = ParseBody(body);
                    if (!confirm.RootElement.TryGetProperty("confirmed", out JsonElement flag) || flag.ValueKind != JsonValueKind.True)
                        return Error(409, "REBOOT_CONFIRMATION_REQUIRED", "重启设备前必须先在确认弹窗中确认。");
                }
                string? password = string.IsNullOrEmpty(record.PasswordProtected) ? null : UnprotectSecret(record.PasswordProtected);
                try
                {
                    if (action == "screenshot")
                    {
                        DeviceScreenshot shot = _deviceActions.Screenshot(record, password ?? string.Empty);
                        Log("POST /api/records/" + id + "/screenshot -> 200 bytes=" + shot.Bytes);
                        // 小截图直接内嵌预览，大图仍可在本机图片查看器中打开，避免 WebView 消息过大。
                        string? preview = shot.Bytes <= 6 * 1024 * 1024
                            ? "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes(shot.Path))
                            : null;
                        return Json(200, new { ok = true, path = shot.Path, width = shot.Width, height = shot.Height, bytes = shot.Bytes, preview });
                    }
                    _deviceActions.Reboot(record, password ?? string.Empty);
                    Log("POST /api/records/" + id + "/reboot -> 200 kind=" + record.Kind);
                    return Json(200, new { ok = true, accepted = true, message = "重启请求已发送，设备可能暂时断开。" });
                }
                catch (DeviceOperationException ex)
                {
                    Log("POST /api/records/" + id + "/" + action + " failed code=" + ex.Code);
                    return Error(ex.Status, ex.Code, ex.Message);
                }
                catch (AdbVncException ex)
                {
                    Log("POST /api/records/" + id + "/" + action + " failed code=" + ex.Code);
                    return Error(ex.Status, ex.Code, ex.Message);
                }
            }
        }
        if (method == "POST" && path == "/api/screenshots/open")
        {
            using JsonDocument openDoc = ParseBody(body);
            string file = GetString(openDoc.RootElement, "path", "");
            bool folder = openDoc.RootElement.TryGetProperty("folder", out JsonElement asFolder) && asFolder.ValueKind == JsonValueKind.True;
            try { _deviceActions.Open(file, folder); }
            catch (DeviceOperationException ex) { return Error(ex.Status, ex.Code, ex.Message); }
            catch (Exception ex) { Log("POST /api/screenshots/open failed " + ex.GetType().Name); return Error(500, "OPEN_SCREENSHOT_FAILED", "无法打开截图，请检查文件是否仍存在以及系统默认图片查看器是否可用。"); }
            return Json(200, new { ok = true });
        }
        if (method == "POST" && path == "/api/diagnostics/open")
        {
            using JsonDocument openDoc = ParseBody(body);
            string file = GetString(openDoc.RootElement, "path", "");
            bool folder = openDoc.RootElement.TryGetProperty("folder", out JsonElement asFolder) && asFolder.ValueKind == JsonValueKind.True;
            try { _deviceActions.OpenDiagnostic(file, folder); }
            catch (DeviceOperationException ex) { return Error(ex.Status, ex.Code, ex.Message); }
            catch (Exception ex) { Log("POST /api/diagnostics/open failed " + ex.GetType().Name); return Error(500, "OPEN_DIAGNOSTIC_FAILED", "无法打开诊断目录，请检查文件是否仍存在。"); }
            return Json(200, new { ok = true });
        }
        if (path.StartsWith("/api/records", StringComparison.Ordinal))
            return Error(404, "NOT_FOUND", "没有这个接口或连接记录。");
        return Error(405, "METHOD_NOT_ALLOWED", "不支持这个请求方法。");
    }

    private object? FindUsbDuplicate(UsbDeviceCandidate candidate)
    {
        Record? match = FindDuplicate(candidate.Kind, candidate.Host, candidate.Port);
        return match is null ? null : new { id = match.Id, alias = string.IsNullOrWhiteSpace(match.Alias) ? match.Host : match.Alias, host = match.Host, port = match.Port };
    }

    private Record? FindDuplicate(string kind, string host, int port, string? excludeId = null)
    {
        if (kind is not (Backend.RdpKind or Backend.AdbVncKind) || string.IsNullOrWhiteSpace(host)) return null;
        static string RdpKey(string value)
        {
            string normalized = value.Trim().Trim('[', ']');
            return IPAddress.TryParse(normalized, out IPAddress? ip) ? ip.ToString() : normalized.TrimEnd('.').ToLowerInvariant();
        }
        string key = kind == Backend.AdbVncKind ? host.Trim() : RdpKey(host);
        return _state.Records.FirstOrDefault(record =>
            !string.Equals(record.Id, excludeId, StringComparison.Ordinal) && record.Kind == kind && record.Port == port &&
            (kind == Backend.AdbVncKind ? record.Host.Trim() == key : RdpKey(record.Host) == key));
    }

    private void AssertUnique(Record record, string? excludeId = null)
    {
        Record? duplicate = FindDuplicate(record.Kind, record.Host, record.Port, excludeId);
        if (duplicate is not null)
            throw new DuplicateConnectionException("这台设备已经保存在卡片「" + (string.IsNullOrWhiteSpace(duplicate.Alias) ? duplicate.Host : duplicate.Alias) + "」中，请直接使用已有卡片。");
    }
}

internal sealed class DuplicateConnectionException : Exception
{
    public DuplicateConnectionException(string message) : base(message) { }
}
