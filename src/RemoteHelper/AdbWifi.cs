using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace RemoteHelper;

/// <summary>Wi-Fi 配置失败的可展示原因；消息和日志均不包含口令、密码或远端命令输出。</summary>
internal sealed class WifiOperationException : Exception
{
    public string Code { get; }
    public int Status { get; }
    public WifiOperationException(string code, string message, int status = 409) : base(message)
    {
        Code = code;
        Status = status;
    }
}

internal sealed record AdbWifiCommandResult(int ExitCode, string StandardOutput, string StandardError);

internal interface IAdbWifiTransport
{
    AdbWifiCommandResult Run(string serial, IReadOnlyList<string> arguments, string? standardInput = null, int timeoutMs = 10000);
}

/// <summary>仅调用内置 ADB 的 shell；不分配 PTY，不把原始输出写到日志。</summary>
internal sealed class AdbWifiProcessTransport : IAdbWifiTransport
{
    private readonly string _adbPath;

    public AdbWifiProcessTransport(string adbPath)
    {
        _adbPath = adbPath;
    }

    public AdbWifiCommandResult Run(string serial, IReadOnlyList<string> arguments, string? standardInput = null, int timeoutMs = 10000)
    {
        var start = new ProcessStartInfo(_adbPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add("-s");
        start.ArgumentList.Add(serial);
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        try
        {
            using Process? process = Process.Start(start);
            if (process is null) throw new WifiOperationException("WIFI_ADB_UNAVAILABLE", "无法启动 ADB 工具，请重新运行 RemoteHelper 后重试。", 502);
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            if (standardInput is not null) process.StandardInput.Write(standardInput);
            process.StandardInput.Close();
            if (!process.WaitForExit(timeoutMs))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw new WifiOperationException("WIFI_TIMEOUT", "设备响应超时，请稍后重试。", 504);
            }
            Task.WhenAll(stdout, stderr).GetAwaiter().GetResult();
            return new AdbWifiCommandResult(process.ExitCode, stdout.Result, stderr.Result);
        }
        catch (WifiOperationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            throw new WifiOperationException("WIFI_ADB_UNAVAILABLE", "无法启动 ADB 工具，请检查 USB 连接后重试。", 502);
        }
    }
}

internal sealed class WifiSnapshot
{
    public bool ok { get; set; } = true;
    public bool changed { get; set; }
    public string iface { get; set; } = "";
    public string state { get; set; } = "";
    public string ssid { get; set; } = "";
    public string ipv4 { get; set; } = "";
    public bool sshListening { get; set; }
    public bool sshReachable { get; set; }
    public List<WifiNetwork> networks { get; set; } = new();
}

internal sealed class WifiNetwork
{
    public string ssid { get; set; } = "";
    public int dbm { get; set; }
    public int signal { get; set; }
    public string security { get; set; } = "";
    public bool saved { get; set; }
    public bool connected { get; set; }
    public bool supported { get; set; }
}

internal sealed record WifiStatusInfo(string State, string Ssid);
internal sealed record WifiSavedNetwork(int Id, string Ssid, bool Disabled);
internal sealed record WifiScanNetwork(string Ssid, int Dbm, string Flags, string Security, bool Supported);

/// <summary>
/// 管理 RK 的已有 Wi-Fi STA 接口。只使用 ADB 管理通道；不创建热点、不改 SSH/显示服务，
/// 所有写入都在内存中先验证并保存，失败时撤销本次新增或临时选择。
/// </summary>
internal sealed class AdbWifi
{
    private readonly IAdbWifiTransport _transport;
    private readonly Action<string> _log;
    private readonly Func<string, int, CancellationToken, Task<bool>> _portProbe;
    private readonly int _connectTimeoutMs;
    private readonly int _dhcpTimeoutMs;
    private readonly int _pollMs;
    private const string WpaCli = "wpa_cli";

    public AdbWifi(string adbPath, Action<string>? log = null, IAdbWifiTransport? transport = null,
        Func<string, int, CancellationToken, Task<bool>>? portProbe = null,
        int connectTimeoutMs = 18000, int dhcpTimeoutMs = 20000, int pollMs = 450)
    {
        _transport = transport ?? new AdbWifiProcessTransport(adbPath);
        _log = log ?? (_ => { });
        _portProbe = portProbe ?? RemotePortProbe.IsOpenAsync;
        _connectTimeoutMs = connectTimeoutMs;
        _dhcpTimeoutMs = dhcpTimeoutMs;
        _pollMs = pollMs;
    }

    public WifiSnapshot Probe(string serial)
    {
        string iface = ReadManagedInterface(serial);
        WifiStatusInfo status = ReadStatus(serial, iface);
        List<WifiSavedNetwork> saved = ReadSavedNetworks(serial, iface);
        List<WifiScanNetwork> scan = ScanNetworks(serial, iface);
        return BuildSnapshot(serial, iface, status, saved, scan, false);
    }

    public WifiSnapshot Connect(string serial, string ssid, string? password)
    {
        ValidateSsid(ssid);
        string iface = ReadManagedInterface(serial);
        WifiStatusInfo before = ReadStatus(serial, iface);
        List<WifiSavedNetwork> saved = ReadSavedNetworks(serial, iface);
        WifiSavedNetwork? existing = saved.Where(item => string.Equals(item.Ssid, ssid, StringComparison.Ordinal))
            .OrderBy(item => item.Disabled).FirstOrDefault();
        string previousSsid = before.State == "COMPLETED" ? before.Ssid : "";

        if (existing is not null && !string.IsNullOrEmpty(password))
            throw new WifiOperationException("WIFI_PROFILE_EXISTS", "该 Wi‑Fi 已保存。如需更换密码，请先在设备上忘记该网络，再重新扫描连接。", 400);
        if (existing is null)
        {
            if (string.IsNullOrEmpty(password))
                throw new WifiOperationException("WIFI_PASSWORD_REQUIRED", "请输入 8–63 位 Wi‑Fi 密码。", 400);
            ValidatePassphrase(password);
            List<WifiScanNetwork> scan = ScanNetworks(serial, iface);
            WifiScanNetwork? selected = scan.FirstOrDefault(item => string.Equals(item.Ssid, ssid, StringComparison.Ordinal));
            if (selected is null)
                throw new WifiOperationException("WIFI_INVALID_NETWORK", "没有找到该 Wi‑Fi，请重新扫描后再试。", 400);
            if (!selected.Supported)
                throw new WifiOperationException("WIFI_UNSUPPORTED_SECURITY", "当前仅支持 WPA/WPA2 个人网络，请选择其他网络或调整路由器加密方式。", 409);
        }

        if (before.State == "COMPLETED" && string.Equals(before.Ssid, ssid, StringComparison.Ordinal))
        {
            if (!string.IsNullOrEmpty(ReadIpv4(serial, iface)))
                return BuildSnapshot(serial, iface, before, saved, new List<WifiScanNetwork>(), false);
            throw new WifiOperationException("WIFI_DHCP_FAILED", "已关联该 Wi‑Fi，但尚未获取到 IP 地址。请检查路由器 DHCP 后重试。", 502);
        }

        int? addedId = null;
        int? targetNetworkId = null;
        bool mutated = false;
        bool dhcpStarted = false;
        bool wasDisabled = false;
        try
        {
            int targetId;
            if (existing is null)
            {
                targetId = AddNewNetwork(serial, iface, ssid, password!);
                addedId = targetId;
            }
            else
            {
                targetId = existing.Id;
                wasDisabled = existing.Disabled;
            }
            targetNetworkId = targetId;

            mutated = true;
            WpaOk(serial, iface, "enable_network", targetId.ToString(CultureInfo.InvariantCulture));
            WpaOk(serial, iface, "select_network", targetId.ToString(CultureInfo.InvariantCulture));
            WaitForConnection(serial, iface, ssid);

            // select_network 只在内存中临时禁用其他网络。保存前恢复原先启用的配置，
            // 避免把用户其他 Wi-Fi 的自动连接状态一并持久化掉。
            RestoreEnabledNetworks(serial, iface, saved.Where(item => item.Id != targetId));
            if (_pollMs > 0) Thread.Sleep(_pollMs);
            WifiStatusInfo selectedStatus = ReadStatus(serial, iface);
            if (selectedStatus.State != "COMPLETED" || !string.Equals(selectedStatus.Ssid, ssid, StringComparison.Ordinal))
                throw new WifiOperationException("WIFI_FAILED", "无法保持到该 Wi‑Fi 的连接，请确认信号后重试。", 502);

            if (addedId is not null || wasDisabled)
            {
                if (!TryWpaOk(serial, iface, "save_config"))
                    throw new WifiOperationException("WIFI_SAVE_FAILED", "已关联 Wi‑Fi，但无法保存配置。已恢复原网络，请检查设备 Wi‑Fi 配置后重试。", 500);
            }

            if (!EnsureDhcp(serial, iface, ref dhcpStarted))
                throw new WifiOperationException("WIFI_DHCP_FAILED", "已关联 Wi‑Fi，但未获取到 IP 地址。已恢复原网络，请确认路由器 DHCP 后重试。", 502);

            WifiStatusInfo after = ReadStatus(serial, iface);
            if (after.State != "COMPLETED" || !string.Equals(after.Ssid, ssid, StringComparison.Ordinal))
            {
                throw new WifiOperationException("WIFI_FAILED", "连接未能保持，已恢复原网络。请确认信号后重试。", 502);
            }
            _log("WIFI connect succeeded interface=" + iface + " addedNetwork=" + (addedId is not null).ToString());
            WifiSnapshot result = BuildSnapshot(serial, iface, after, saved, new List<WifiScanNetwork>(), true);
            result.ssid = ssid;
            return result;
        }
        catch (WifiOperationException ex)
        {
            if (mutated)
            {
                RollbackNetwork(serial, iface, addedId, targetNetworkId, wasDisabled, previousSsid, dhcpStarted, saved);
                _log("WIFI connect rolled back code=" + ex.Code + " added=" + (addedId is not null).ToString());
            }
            throw;
        }
    }

    private WifiSnapshot BuildSnapshot(string serial, string iface, WifiStatusInfo status, List<WifiSavedNetwork> saved,
        List<WifiScanNetwork> scan, bool changed)
    {
        string ipv4 = ReadIpv4(serial, iface);
        bool listening = IsSshListening(RunRequired(serial, new[] { "shell", "cat", "/proc/net/tcp", "/proc/net/tcp6" }));
        bool reachable = false;
        if (listening && ipv4.Length > 0)
        {
            try { reachable = _portProbe(ipv4, 22, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { reachable = false; }
            catch (SocketException) { reachable = false; }
        }
        var lookup = new Dictionary<string, WifiSavedNetwork>(StringComparer.Ordinal);
        foreach (WifiSavedNetwork item in saved)
        {
            if (!lookup.ContainsKey(item.Ssid)) lookup[item.Ssid] = item;
            else if (lookup[item.Ssid].Disabled && !item.Disabled) lookup[item.Ssid] = item;
        }
        var networks = scan
            .GroupBy(item => item.Ssid, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(item => item.Dbm).First())
            .Select(item => new WifiNetwork
            {
                ssid = item.Ssid,
                dbm = item.Dbm,
                signal = Math.Clamp(2 * (item.Dbm + 100), 0, 100),
                security = item.Security,
                supported = item.Supported,
                saved = lookup.ContainsKey(item.Ssid),
                connected = status.State == "COMPLETED" && string.Equals(status.Ssid, item.Ssid, StringComparison.Ordinal),
            })
            .OrderByDescending(item => item.supported)
            .ThenByDescending(item => item.connected)
            .ThenByDescending(item => item.dbm)
            .ToList();
        return new WifiSnapshot
        {
            changed = changed,
            iface = iface,
            state = status.State,
            ssid = status.State == "COMPLETED" ? status.Ssid : "",
            ipv4 = ipv4,
            sshListening = listening,
            sshReachable = reachable,
            networks = networks,
        };
    }

    private int AddNewNetwork(string serial, string iface, string ssid, string password)
    {
        byte[] ssidBytes = Encoding.UTF8.GetBytes(ssid);
        string psk = DerivePskHex(password, ssid);
        string output = Wpa(serial, iface, "add_network");
        string? idText = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim()).LastOrDefault();
        if (!int.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out int id) || id < 0)
            throw new WifiOperationException("WIFI_FAILED", "设备未能创建 Wi‑Fi 配置，请稍后重试。", 502);
        try
        {
            WpaOk(serial, iface, "set_network", id.ToString(CultureInfo.InvariantCulture), "ssid", Convert.ToHexString(ssidBytes));
            WpaOk(serial, iface, "set_network", id.ToString(CultureInfo.InvariantCulture), "key_mgmt", "WPA-PSK");
            string command = string.Create(CultureInfo.InvariantCulture, $"set_network {id} psk {psk}\n");
            AdbWifiCommandResult result = _transport.Run(serial, new[] { "shell", WpaCli, "-i", iface }, command, 12000);
            command = "";
            psk = "";
            if (result.ExitCode != 0 || !HasWpaOk(result.StandardOutput))
                throw new WifiOperationException("WIFI_FAILED", "设备未能应用 Wi‑Fi 密码，请稍后重试。", 502);
            return id;
        }
        catch (WifiOperationException)
        {
            TryRemoveNewNetwork(serial, iface, id, persist: false);
            throw;
        }
    }

    private void WaitForConnection(string serial, string iface, string ssid)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        bool handshakeStarted = false;
        string lastState = "";
        while (true)
        {
            WifiStatusInfo status = ReadStatus(serial, iface);
            lastState = status.State;
            if (status.State == "COMPLETED")
            {
                if (string.Equals(status.Ssid, ssid, StringComparison.Ordinal)) return;
                throw new WifiOperationException("WIFI_FAILED", "设备连接到了其他 Wi‑Fi，已恢复原网络。请重试。", 502);
            }
            if (status.State is "4WAY_HANDSHAKE" or "GROUP_HANDSHAKE") handshakeStarted = true;
            if (elapsed.ElapsedMilliseconds >= _connectTimeoutMs)
            {
                if (handshakeStarted && lastState != "ASSOCIATED")
                    throw new WifiOperationException("WIFI_AUTH_FAILED", "无法加入该 Wi‑Fi，请检查密码是否正确后重试。", 502);
                throw new WifiOperationException("WIFI_FAILED", "无法连接到该 Wi‑Fi，请确认信号和路由器状态后重试。", 502);
            }
            if (_pollMs > 0) Thread.Sleep(Math.Min(_pollMs, Math.Max(1, _connectTimeoutMs)));
        }
    }

    private bool EnsureDhcp(string serial, string iface, ref bool started)
    {
        // 同一网络且已有地址的情况已在 Connect 入口返回；走到这里必然发生过切换。
        // 先释放旧网络的租约并清掉残留的 IPv4，不能把旧地址误当作新网络已就绪。
        if (ReadIpv4(serial, iface).Length > 0)
        {
            started = true;
            _transport.Run(serial, new[] { "shell", "/sbin/dhcpcd", "-k", iface }, null, 8000);
            if (ReadIpv4(serial, iface).Length > 0)
                _transport.Run(serial, new[] { "shell", "ip", "-4", "addr", "flush", "dev", iface }, null, 8000);
        }
        started = true;
        _transport.Run(serial, new[] { "shell", "/sbin/dhcpcd", "-b", "-t", "20", iface }, null, 8000);
        Stopwatch elapsed = Stopwatch.StartNew();
        while (true)
        {
            if (ReadIpv4(serial, iface).Length > 0) return true;
            if (elapsed.ElapsedMilliseconds >= _dhcpTimeoutMs) return false;
            if (_pollMs > 0) Thread.Sleep(_pollMs);
        }
    }

    private void RollbackNetwork(string serial, string iface, int? addedId, int? targetId, bool wasDisabled,
        string previousSsid, bool releaseDhcp, List<WifiSavedNetwork> saved)
    {
        try
        {
            if (releaseDhcp) _transport.Run(serial, new[] { "shell", "/sbin/dhcpcd", "-k", iface }, null, 8000);
            if (addedId is not null) TryWpaOk(serial, iface, "remove_network", addedId.Value.ToString(CultureInfo.InvariantCulture));
            else if (targetId is not null && wasDisabled)
                TryWpaOk(serial, iface, "disable_network", targetId.Value.ToString(CultureInfo.InvariantCulture));
            // 先恢复原有启用状态，再写配置；不能在 select_network 的临时禁用状态上保存。
            RestoreEnabledNetworks(serial, iface, saved.Where(item => item.Id != targetId));
            if (addedId is not null || wasDisabled) TryWpaOk(serial, iface, "save_config");
            if (previousSsid.Length > 0 && TryWpa(serial, iface, "reassociate") && releaseDhcp)
                _transport.Run(serial, new[] { "shell", "/sbin/dhcpcd", "-b", "-t", "20", iface }, null, 8000);
        }
        catch (WifiOperationException ex)
        {
            _log("WIFI rollback incomplete code=" + ex.Code);
        }
    }

    private void TryRemoveNewNetwork(string serial, string iface, int id, bool persist)
    {
        try
        {
            TryWpaOk(serial, iface, "remove_network", id.ToString(CultureInfo.InvariantCulture));
            if (persist) TryWpaOk(serial, iface, "save_config");
        }
        catch (WifiOperationException ex)
        {
            _log("WIFI cleanup failed code=" + ex.Code);
        }
    }

    private void RestoreEnabledNetworks(string serial, string iface, IEnumerable<WifiSavedNetwork> saved)
    {
        foreach (WifiSavedNetwork item in saved.Where(item => !item.Disabled))
            TryWpaOk(serial, iface, "enable_network", item.Id.ToString(CultureInfo.InvariantCulture));
    }

    private string ReadManagedInterface(string serial)
    {
        AdbWifiCommandResult result = _transport.Run(serial, new[] { "shell", "iw", "dev" }, null, 8000);
        if (result.ExitCode != 0)
            throw new WifiOperationException("WIFI_ADB_UNAVAILABLE", "无法通过 ADB 读取无线网络，请检查 USB 连接后重试。", 502);
        string? iface = ParseManagedInterface(result.StandardOutput);
        if (iface is null)
            throw new WifiOperationException("WIFI_UNSUPPORTED", "当前设备没有可管理的 Wi‑Fi STA 接口，或暂时不支持通过本工具配置。", 409);
        AdbWifiCommandResult ping = _transport.Run(serial, new[] { "shell", WpaCli, "-i", iface, "ping" }, null, 8000);
        if (ping.ExitCode != 0 || !ping.StandardOutput.Contains("PONG", StringComparison.Ordinal))
            throw new WifiOperationException("WIFI_UNSUPPORTED", "当前设备的 Wi‑Fi 管理服务不可用，暂时无法通过本工具配置。", 409);
        return iface;
    }

    private WifiStatusInfo ReadStatus(string serial, string iface)
    {
        string output = Wpa(serial, iface, "status");
        WifiStatusInfo status = ParseStatus(output);
        if (status.State.Length == 0)
            throw new WifiOperationException("WIFI_UNSUPPORTED", "无法读取当前 Wi‑Fi 状态，请稍后重试。", 409);
        return status;
    }

    private List<WifiSavedNetwork> ReadSavedNetworks(string serial, string iface)
        => ParseSavedNetworks(Wpa(serial, iface, "list_networks"));

    private List<WifiScanNetwork> ScanNetworks(string serial, string iface)
    {
        AdbWifiCommandResult result = _transport.Run(serial, new[] { "shell", WpaCli, "-i", iface, "scan" }, null, 10000);
        string initial = result.StandardOutput;
        if (result.ExitCode != 0 || initial.Contains("FAIL", StringComparison.Ordinal))
        {
            // FAIL-BUSY 表示已有扫描正在进行，直接读取其结果即可。
            if (!initial.Contains("FAIL-BUSY", StringComparison.Ordinal))
                throw new WifiOperationException("WIFI_SCAN_FAILED", "无法扫描附近的 Wi‑Fi，请稍后重试。", 502);
        }
        Stopwatch elapsed = Stopwatch.StartNew();
        while (true)
        {
            AdbWifiCommandResult rows = _transport.Run(serial, new[] { "shell", WpaCli, "-i", iface, "scan_results" }, null, 10000);
            List<WifiScanNetwork> parsed = rows.ExitCode == 0 ? ParseScanResults(rows.StandardOutput) : new List<WifiScanNetwork>();
            if (parsed.Count > 0) return parsed;
            if (elapsed.ElapsedMilliseconds >= 6500)
                throw new WifiOperationException("WIFI_SCAN_FAILED", "没有扫描到 Wi‑Fi，请移近路由器后重试。", 502);
            if (_pollMs > 0) Thread.Sleep(_pollMs);
        }
    }

    private string ReadIpv4(string serial, string iface)
    {
        AdbWifiCommandResult result = _transport.Run(serial, new[] { "shell", "ip", "-4", "-o", "addr", "show", "dev", iface }, null, 8000);
        return result.ExitCode == 0 ? ParseIpv4(result.StandardOutput) : "";
    }

    private AdbWifiCommandResult RunRequired(string serial, IReadOnlyList<string> arguments)
    {
        AdbWifiCommandResult result = _transport.Run(serial, arguments, null, 8000);
        if (result.ExitCode != 0)
            throw new WifiOperationException("WIFI_ADB_UNAVAILABLE", "无法通过 ADB 读取设备状态，请检查 USB 连接后重试。", 502);
        return result;
    }

    private string Wpa(string serial, string iface, params string[] arguments)
    {
        var adbArgs = new List<string> { "shell", WpaCli, "-i", iface };
        adbArgs.AddRange(arguments);
        AdbWifiCommandResult result = _transport.Run(serial, adbArgs, null, 10000);
        if (result.ExitCode != 0)
            throw new WifiOperationException("WIFI_FAILED", "设备未能完成 Wi‑Fi 操作，请稍后重试。", 502);
        return result.StandardOutput;
    }

    private void WpaOk(string serial, string iface, params string[] arguments)
    {
        if (!TryWpaOk(serial, iface, arguments))
            throw new WifiOperationException("WIFI_FAILED", "设备拒绝了 Wi‑Fi 配置，请确认无线管理服务正常后重试。", 502);
    }

    private bool TryWpaOk(string serial, string iface, params string[] arguments)
    {
        try { return HasWpaOk(Wpa(serial, iface, arguments)); }
        catch (WifiOperationException) { return false; }
    }

    private bool TryWpa(string serial, string iface, params string[] arguments)
    {
        try { return _transport.Run(serial, new[] { "shell", WpaCli, "-i", iface }.Concat(arguments).ToArray(), null, 8000).ExitCode == 0; }
        catch (WifiOperationException) { return false; }
    }

    internal static string DerivePskHex(string password, string ssid)
    {
        ValidatePassphrase(password);
        byte[] bytes = Rfc2898DeriveBytes.Pbkdf2(Encoding.ASCII.GetBytes(password), Encoding.UTF8.GetBytes(ssid), 4096, HashAlgorithmName.SHA1, 32);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    internal static void ValidatePassphrase(string password)
    {
        if (password.Length is < 8 or > 63 || password.Any(ch => ch < 32 || ch > 126))
            throw new WifiOperationException("WIFI_PASSWORD_INVALID", "Wi‑Fi 密码需为 8–63 位英文字符、数字或常用符号。", 400);
    }

    internal static void ValidateSsid(string ssid)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(ssid);
        if (ssid.Length == 0 || bytes.Length > 32 || ssid.Any(ch => ch < 32 || ch == 127))
            throw new WifiOperationException("WIFI_INVALID_SSID", "Wi‑Fi 名称无效，请重新扫描后选择网络。", 400);
    }

    internal static string? ParseManagedInterface(string output)
    {
        var names = new List<string>();
        string? current = null;
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("Interface ", StringComparison.Ordinal))
                current = line["Interface ".Length..].Trim();
            else if (line == "type managed" && current is not null)
            {
                if (Regex.IsMatch(current, "^[A-Za-z0-9_.:-]{1,32}$") && !names.Contains(current, StringComparer.Ordinal)) names.Add(current);
                current = null;
            }
            else if (line.StartsWith("type ", StringComparison.Ordinal)) current = null;
        }
        return names.Count == 1 ? names[0] : names.Count > 1 ? names.FirstOrDefault(name => name == "wlan0") : null;
    }

    internal static WifiStatusInfo ParseStatus(string output)
    {
        string state = "", ssid = "";
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.StartsWith("wpa_state=", StringComparison.Ordinal)) state = line["wpa_state=".Length..].Trim();
            else if (line.StartsWith("ssid=", StringComparison.Ordinal)) ssid = line["ssid=".Length..];
        }
        return new WifiStatusInfo(state, ssid);
    }

    internal static List<WifiSavedNetwork> ParseSavedNetworks(string output)
    {
        var result = new List<WifiSavedNetwork>();
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.StartsWith("network id", StringComparison.OrdinalIgnoreCase)) continue;
            string[] parts = line.Split('\t');
            if (parts.Length < 4 || !int.TryParse(parts[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int id)) continue;
            string ssid = parts[1];
            if (ssid.Length == 0) continue;
            string flags = parts[^1];
            result.Add(new WifiSavedNetwork(id, ssid, flags.Contains("[DISABLED]", StringComparison.Ordinal)));
        }
        return result;
    }

    internal static List<WifiScanNetwork> ParseScanResults(string output)
    {
        var result = new List<WifiScanNetwork>();
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith("bssid /", StringComparison.OrdinalIgnoreCase) || line.StartsWith("Selected interface", StringComparison.OrdinalIgnoreCase)) continue;
            string[] parts = line.Contains('\t') ? line.Split('\t', 5) : new Regex(@"\s+").Split(line, 5);
            if (parts.Length < 5) continue;
            if (!Regex.IsMatch(parts[0].Trim(), "^[0-9A-Fa-f]{2}(:[0-9A-Fa-f]{2}){5}$")) continue;
            if (!int.TryParse(parts[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int dbm)) continue;
            if (!parts[1].Trim().All(char.IsDigit)) continue;
            string ssid = parts[4];
            if (ssid.Length == 0 || ssid.Any(ch => ch == '\0' || ch == '\r' || ch == '\n')) continue;
            (string security, bool supported) = ClassifySecurity(parts[3]);
            result.Add(new WifiScanNetwork(ssid, dbm, parts[3], security, supported));
        }
        return result;
    }

    internal static (string Security, bool Supported) ClassifySecurity(string flags)
    {
        string upper = flags.ToUpperInvariant();
        bool psk = upper.Contains("WPA2-PSK", StringComparison.Ordinal) || upper.Contains("WPA-PSK", StringComparison.Ordinal);
        if (upper.Contains("802.1X", StringComparison.Ordinal) || upper.Contains("WPA-EAP", StringComparison.Ordinal) || upper.Contains("WPA2-EAP", StringComparison.Ordinal))
            return ("企业网络", false);
        if (upper.Contains("WEP", StringComparison.Ordinal)) return ("WEP", false);
        if (upper.Contains("SAE", StringComparison.Ordinal))
        {
            if (psk) return ("WPA2/WPA3", true);
            return ("WPA3", false);
        }
        if (upper.Contains("WPA2-PSK", StringComparison.Ordinal)) return ("WPA2", true);
        if (upper.Contains("WPA-PSK", StringComparison.Ordinal)) return ("WPA", true);
        return ("开放网络", false);
    }

    internal static string ParseIpv4(string output)
    {
        foreach (Match match in Regex.Matches(output, @"\binet\s+(\d{1,3}(?:\.\d{1,3}){3})/"))
            if (IPAddress.TryParse(match.Groups[1].Value, out IPAddress? address) && address.AddressFamily == AddressFamily.InterNetwork)
                return address.ToString();
        return "";
    }

    internal static bool IsSshListening(AdbWifiCommandResult proc)
    {
        if (proc.ExitCode != 0) return false;
        foreach (string raw in proc.StandardOutput.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("sl", StringComparison.OrdinalIgnoreCase)) continue;
            string[] fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 4 || !string.Equals(fields[3], "0A", StringComparison.OrdinalIgnoreCase)) continue;
            int colon = fields[1].LastIndexOf(':');
            if (colon >= 0 && string.Equals(fields[1][(colon + 1)..], "0016", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool HasWpaOk(string output)
        => output.Split('\n').Any(line => string.Equals(line.Trim(), "OK", StringComparison.Ordinal));
}
