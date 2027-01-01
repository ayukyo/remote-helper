using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace RemoteHelper;

/// <summary>一次经 NVIDIA USB SSH 读取到的原始网络信息；不包含密码或 sudo 输出。</summary>
internal sealed record OrinWifiRemote(
    AdbWifiCommandResult Devices,
    AdbWifiCommandResult WifiList,
    AdbWifiCommandResult Connections,
    AdbWifiCommandResult Ipv4,
    AdbWifiCommandResult Tcp);

/// <summary>
/// Orin 配置 Wi‑Fi 的唯一传输边界。生产实现使用 USB 网关 192.168.55.1；
/// 单测注入假实现，不接触真实网络或修改设备。
/// </summary>
internal interface IOrinWifiTransport
{
    OrinWifiRemote Read(string username, string password);
    void ConnectNetwork(string username, string password, string ssid, string passphrase);
    void ConnectSavedNetwork(string username, string password, string profile);
    void RestoreNetwork(string username, string password, string profile);
}

/// <summary>通过 NVIDIA USB SSH 执行只读 nmcli 查询及隐藏输入的配网/恢复。</summary>
internal sealed class OrinWifiSshTransport : IOrinWifiTransport
{
    internal const string Gateway = "192.168.55.1";
    internal const int SshPort = 22;

    public OrinWifiRemote Read(string username, string password)
    {
        try
        {
            using SshClient client = Open(username, password);
            AdbWifiCommandResult devices = Run(client, "LC_ALL=C nmcli -t -f DEVICE,TYPE,STATE,CONNECTION device status");
            AdbWifiCommandResult wifi = Run(client, "LC_ALL=C nmcli -t -f IN-USE,SSID,SIGNAL,SECURITY device wifi list");
            AdbWifiCommandResult connections = Run(client, "LC_ALL=C nmcli -t -f NAME,TYPE,ACTIVE connection show");
            AdbWifiCommandResult ipv4 = Run(client, "ip -4 -o addr show");
            AdbWifiCommandResult tcp = Run(client, "cat /proc/net/tcp /proc/net/tcp6");
            return new OrinWifiRemote(devices, wifi, connections, ipv4, tcp);
        }
        catch (WifiOperationException) { throw; }
        catch (Exception ex) { throw TransportFailure(ex, false); }
    }

    public void ConnectNetwork(string username, string password, string ssid, string passphrase)
    {
        try
        {
            using SshClient client = Open(username, password);
            using ShellStream shell = client.CreateShellStream("dumb", 120, 40, 800, 600, 4096);
            RunShell(shell, "stty -echo", 5000);
            ShellResult auth = RunShell(shell, "sudo -S -p '' -v", 15000, passwordAfterDelay: password);
            if (auth.ExitCode != 0)
                throw new WifiOperationException("ORIN_WIFI_SUDO_DENIED", "设备没有接受 sudo 认证，请检查这台连接保存的用户名和密码。", 403);

            // PSK 只写入关闭回显的 PTY，由 root shell 的内建 read 接收，再经管道交给
            // nmcli --ask；不进入命令行参数、环境变量、文件或日志。
            string nonce = Guid.NewGuid().ToString("N");
            string prompt = "__RHOW_PSK_" + nonce + "__";
            const string script = "printf \"%s\\n\" \"$2\"; IFS= read -r -s RHOW_PSK; printf \"%s\\n\" \"$RHOW_PSK\" | LC_ALL=C nmcli --ask --wait 30 device wifi connect \"$1\"; rc=$?; unset RHOW_PSK; exit $rc";
            string command = "sudo -n sh -c " + Quote(script) + " rh-orin-wifi " + Quote(ssid) + " " + Quote(prompt);
            ShellResult result = RunShell(shell, command, 50000, waitText: prompt, sendAfterWait: passphrase);
            if (result.ExitCode != 0)
                throw new WifiOperationException("ORIN_WIFI_FAILED", "无法加入该 Wi‑Fi，请检查密码、信号和路由器状态后重试。", 502);
        }
        catch (WifiOperationException) { throw; }
        catch (Exception ex) { throw TransportFailure(ex, true); }
    }

    public void RestoreNetwork(string username, string password, string profile)
    {
        try
        {
            using SshClient client = Open(username, password);
            using ShellStream shell = client.CreateShellStream("dumb", 120, 40, 800, 600, 4096);
            RunShell(shell, "stty -echo", 5000);
            ShellResult auth = RunShell(shell, "sudo -S -p '' -v", 15000, passwordAfterDelay: password);
            if (auth.ExitCode != 0)
                throw new WifiOperationException("ORIN_WIFI_SUDO_DENIED", "设备没有接受 sudo 认证，无法恢复原网络。", 403);
            ShellResult restored = RunShell(shell, "sudo -n nmcli connection up id " + Quote(profile), 45000);
            if (restored.ExitCode != 0)
                throw new WifiOperationException("ORIN_WIFI_RESTORE_FAILED", "尝试恢复原 Wi‑Fi 配置没有成功。", 502);
        }
        catch (WifiOperationException) { throw; }
        catch (Exception ex) { throw TransportFailure(ex, true); }
    }

    public void ConnectSavedNetwork(string username, string password, string profile)
    {
        try
        {
            using SshClient client = Open(username, password);
            using ShellStream shell = client.CreateShellStream("dumb", 120, 40, 800, 600, 4096);
            RunShell(shell, "stty -echo", 5000);
            ShellResult auth = RunShell(shell, "sudo -S -p '' -v", 15000, passwordAfterDelay: password);
            if (auth.ExitCode != 0)
                throw new WifiOperationException("ORIN_WIFI_SUDO_DENIED", "设备没有接受 sudo 认证，请检查这台连接保存的用户名和密码。", 403);
            ShellResult connected = RunShell(shell, "sudo -n nmcli --wait 30 connection up id " + Quote(profile), 45000);
            if (connected.ExitCode != 0)
                throw new WifiOperationException("ORIN_WIFI_FAILED", "无法连接已保存的 Wi‑Fi，请检查信号，或重新选择并输入密码。", 502);
        }
        catch (WifiOperationException) { throw; }
        catch (Exception ex) { throw TransportFailure(ex, true); }
    }

    private static SshClient Open(string username, string password)
    {
        var info = new ConnectionInfo(Gateway, SshPort, username, new PasswordAuthenticationMethod(username, password))
        {
            Timeout = TimeSpan.FromSeconds(8),
        };
        var client = new SshClient(info) { KeepAliveInterval = TimeSpan.FromSeconds(2) };
        // USB 网关不是 LAN 卡身份，临时信任且不写入已知主机或连接记录。
        client.HostKeyReceived += (_, e) => e.CanTrust = true;
        try
        {
            client.Connect();
            if (!client.IsConnected)
            {
                client.Dispose();
                throw new WifiOperationException("ORIN_WIFI_USB_UNAVAILABLE", "无法通过 USB SSH 连接设备，请检查数据线、用户名和密码后重试。", 502);
            }
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static AdbWifiCommandResult Run(SshClient client, string command)
    {
        using SshCommand ssh = client.CreateCommand(command);
        ssh.CommandTimeout = TimeSpan.FromSeconds(15);
        string output = ssh.Execute() ?? "";
        string error = ssh.Error ?? "";
        int code = ssh.ExitStatus ?? -1;
        return new AdbWifiCommandResult(code, output, error);
    }

    private sealed record ShellResult(int ExitCode);

    /// <summary>
    /// 在已关闭回显的 PTY 内执行命令并等待随机退出码标记。secret 在超时保护下
    /// 发送；PSK 只在目标脚本输出独特 prompt 后才发送。
    /// </summary>
    private static ShellResult RunShell(ShellStream shell, string command, int timeoutMs,
        string? passwordAfterDelay = null, string? waitText = null, string? sendAfterWait = null)
    {
        string id = Guid.NewGuid().ToString("N");
        string marker = "__RHOW_" + id + "__";
        string line = command + "; rc=$?; printf '\\n%s:%s\\n' '" + marker + "' \"$rc\"";
        shell.WriteLine(line);
        var output = new StringBuilder();
        var elapsed = Stopwatch.StartNew();
        bool sent = passwordAfterDelay is null && sendAfterWait is null;
        while (elapsed.ElapsedMilliseconds < timeoutMs)
        {
            bool readAny = false;
            while (shell.DataAvailable)
            {
                string chunk = shell.Read();
                if (chunk.Length == 0) break;
                output.Append(chunk);
                if (output.Length > 131072) output.Remove(0, output.Length - 65536);
                readAny = true;
            }
            if (!sent)
            {
                // prompt 来自远端脚本真正执行后的输出，不是输入回显（回显已关闭）。
                if (waitText is not null && sendAfterWait is not null && passwordAfterDelay is null)
                {
                    if (output.ToString().Contains(waitText, StringComparison.Ordinal))
                    {
                        shell.WriteLine(sendAfterWait!);
                        sent = true;
                    }
                }
                else if (passwordAfterDelay is not null && elapsed.ElapsedMilliseconds >= 450)
                {
                    shell.WriteLine(passwordAfterDelay);
                    sent = true;
                }
            }
            Match status = Regex.Match(output.ToString(), Regex.Escape(marker) + @":(?<rc>\d+)\s*\n", RegexOptions.CultureInvariant);
            if (status.Success && int.TryParse(status.Groups["rc"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int code))
                return new ShellResult(code);
            if (!readAny) Thread.Sleep(30);
        }
        throw new WifiOperationException("ORIN_WIFI_TIMEOUT", "设备配网操作超时，请稍后重试。", 504);
    }

    private static WifiOperationException TransportFailure(Exception ex, bool afterConnect)
    {
        if (ex is SshAuthenticationException or AuthenticationException)
            return new WifiOperationException("ORIN_WIFI_LOGIN_FAILED", "无法登录 USB SSH，请检查这台连接保存的用户名和密码。", 422);
        if (ex is SshOperationTimeoutException or TimeoutException)
            return new WifiOperationException("ORIN_WIFI_TIMEOUT", "设备响应超时，请稍后重试。", 504);
        if (ex is SocketException or SshConnectionException or SshException)
            return new WifiOperationException("ORIN_WIFI_USB_UNAVAILABLE", "无法通过 USB SSH 连接设备，请检查数据线、用户名和密码后重试。", 502);
        return new WifiOperationException("ORIN_WIFI_FAILED", afterConnect ? "配网操作未完成，请检查设备状态后重试。" : "读取无线网络时发生内部错误，请稍后重试。", 502);
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}

internal sealed class OrinWifiView
{
    public string Iface { get; init; } = "";
    public string State { get; init; } = "";
    public string Ssid { get; init; } = "";
    public string Ipv4 { get; init; } = "";
    public string ActiveProfile { get; init; } = "";
    public List<WifiNetwork> Networks { get; init; } = new();
}

internal sealed record OrinWifiStatus(string Iface, string State, string ActiveConnection);
internal sealed record OrinWifiConnection(string Name, string Type, bool Active);

/// <summary>
/// Orin 的 Wi‑Fi 业务规则：只读解析、幂等成功、WPA/WPA2 个人网络校验以及失败后
/// 恢复原有活动连接。网络传输可注入；不保存凭据、不修改连接记录、不启动 RDP。
/// </summary>
internal sealed class OrinWifi
{
    private readonly IOrinWifiTransport _transport;
    private readonly Func<string, int, CancellationToken, Task<bool>> _portProbe;
    private readonly Action<string> _log;
    private readonly int _connectTimeoutMs;
    private readonly int _pollMs;

    public OrinWifi(IOrinWifiTransport? transport = null, Action<string>? log = null,
        Func<string, int, CancellationToken, Task<bool>>? portProbe = null,
        int connectTimeoutMs = 30000, int pollMs = 400)
    {
        _transport = transport ?? new OrinWifiSshTransport();
        _log = log ?? (_ => { });
        _portProbe = portProbe ?? RemotePortProbe.IsOpenAsync;
        _connectTimeoutMs = connectTimeoutMs;
        _pollMs = pollMs;
    }

    public WifiSnapshot Probe(string username, string password)
    {
        OrinWifiRemote remote = _transport.Read(username, password);
        return BuildSnapshot(ParseRemote(remote), remote, false);
    }

    public WifiSnapshot Connect(string username, string password, string ssid, string passphrase)
    {
        ValidateSsid(ssid);
        passphrase ??= "";
        if (passphrase.Length > 0) ValidatePassphrase(passphrase);
        OrinWifiRemote initialRemote = _transport.Read(username, password);
        OrinWifiView before = ParseRemote(initialRemote);
        WifiNetwork? selected = before.Networks.FirstOrDefault(item => string.Equals(item.ssid, ssid, StringComparison.Ordinal));
        if (selected is null)
            throw new WifiOperationException("ORIN_WIFI_INVALID_NETWORK", "没有找到该 Wi‑Fi，请重新扫描后再试。", 400);
        if (!selected.supported)
            throw new WifiOperationException("ORIN_WIFI_UNSUPPORTED_SECURITY", "当前仅支持 WPA/WPA2 个人网络，请选择其他网络或调整路由器加密方式。", 409);

        if (before.State == "COMPLETED" && string.Equals(before.Ssid, ssid, StringComparison.Ordinal))
        {
            if (before.Ipv4.Length > 0) return BuildSnapshot(before, initialRemote, false);
            throw new WifiOperationException("ORIN_WIFI_DHCP_FAILED", "已连接该 Wi‑Fi，但尚未获取到 IP 地址。请检查路由器 DHCP 后重试。", 502);
        }
        if (passphrase.Length == 0 && !selected.saved)
            throw new WifiOperationException("ORIN_WIFI_PASSWORD_INVALID", "请输入这个 Wi‑Fi 的密码。", 400);

        bool attempted = false;
        try
        {
            attempted = true;
            if (passphrase.Length == 0)
                _transport.ConnectSavedNetwork(username, password, ssid);
            else
                _transport.ConnectNetwork(username, password, ssid, passphrase);
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                OrinWifiRemote remote = _transport.Read(username, password);
                OrinWifiView current = ParseRemote(remote);
                if (current.State == "COMPLETED" && string.Equals(current.Ssid, ssid, StringComparison.Ordinal) && current.Ipv4.Length > 0)
                {
                    _log("ORIN_WIFI connect succeeded interface=" + current.Iface);
                    return BuildSnapshot(current, remote, true);
                }
                if (elapsed.ElapsedMilliseconds >= _connectTimeoutMs)
                {
                    bool associated = current.State == "COMPLETED" && string.Equals(current.Ssid, ssid, StringComparison.Ordinal);
                    throw associated
                        ? new WifiOperationException("ORIN_WIFI_DHCP_FAILED", "已加入该 Wi‑Fi，但未获取到 IP 地址。", 502)
                        : new WifiOperationException("ORIN_WIFI_TIMEOUT", "连接该 Wi‑Fi 超时。", 504);
                }
                if (_pollMs > 0) Thread.Sleep(_pollMs);
            }
        }
        catch (WifiOperationException ex) when (attempted)
        {
            string note = "";
            if (before.ActiveProfile.Length > 0)
            {
                try
                {
                    _transport.RestoreNetwork(username, password, before.ActiveProfile);
                    note = "已尝试恢复原网络。";
                    _log("ORIN_WIFI restore attempted profile=" + before.ActiveProfile);
                }
                catch (WifiOperationException restoreError)
                {
                    note = "尝试恢复原网络未成功，请在设备上确认网络状态。";
                    _log("ORIN_WIFI restore failed code=" + restoreError.Code);
                }
            }
            else note = "无法自动恢复原网络，请在设备上确认网络状态。";
            throw new WifiOperationException(ex.Code, ex.Message + note, ex.Status);
        }
    }

    internal static OrinWifiView ParseRemote(OrinWifiRemote remote)
    {
        if (remote.Devices.ExitCode != 0)
            throw new WifiOperationException("ORIN_WIFI_UNSUPPORTED", "设备未提供 NetworkManager（nmcli），暂时无法通过此工具配置 Wi‑Fi。", 409);
        OrinWifiStatus status = ParseStatus(remote.Devices.StandardOutput);
        List<OrinWifiConnection> connections = ParseConnections(remote.Connections.ExitCode == 0 ? remote.Connections.StandardOutput : "");
        List<WifiNetwork> networks = ParseNetworks(remote.WifiList.ExitCode == 0 ? remote.WifiList.StandardOutput : "", status, connections);
        bool connected = status.State == "connected";
        string activeProfile = connected
            ? connections.FirstOrDefault(item => item.Active && item.Type == "802-11-wireless")?.Name ?? ""
            : "";
        return new OrinWifiView
        {
            Iface = status.Iface,
            State = connected ? "COMPLETED" : status.State.ToUpperInvariant(),
            Ssid = connected ? FindCurrentSsid(remote.WifiList.ExitCode == 0 ? remote.WifiList.StandardOutput : "") : "",
            Ipv4 = remote.Ipv4.ExitCode == 0 ? ParseIpv4(remote.Ipv4.StandardOutput, status.Iface) : "",
            ActiveProfile = activeProfile,
            Networks = networks,
        };
    }

    internal static OrinWifiStatus ParseStatus(string output)
    {
        var candidates = new List<OrinWifiStatus>();
        foreach (string[] fields in ParseTerse(output))
        {
            if (fields.Length < 3 || fields[1] != "wifi") continue;
            string iface = fields[0];
            if (!Regex.IsMatch(iface, "^[A-Za-z0-9_.:-]{1,64}$", RegexOptions.CultureInvariant)) continue;
            string state = fields[2];
            if (state.Length == 0) continue;
            candidates.Add(new OrinWifiStatus(iface, state, fields.Length > 3 ? fields[3] : ""));
        }
        OrinWifiStatus? chosen = candidates.FirstOrDefault(item => item.State == "connected") ?? candidates.FirstOrDefault();
        if (chosen is null)
            throw new WifiOperationException("ORIN_WIFI_UNSUPPORTED", "当前设备没有可管理的 Wi‑Fi STA 接口，或暂时不支持通过本工具配置。", 409);
        return chosen;
    }

    internal static List<OrinWifiConnection> ParseConnections(string output)
    {
        var result = new List<OrinWifiConnection>();
        foreach (string[] fields in ParseTerse(output))
        {
            if (fields.Length < 2 || fields[0].Length == 0) continue;
            result.Add(new OrinWifiConnection(fields[0], fields[1], fields.Length > 2 && fields[2] == "yes"));
        }
        return result;
    }

    /// <summary>反转义 nmcli 的 terse 格式（反斜杠转义冒号与反斜杠）并按冒号分列。</summary>
    internal static List<string[]> ParseTerse(string output)
    {
        var rows = new List<string[]>();
        foreach (string raw in (output ?? "").Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            var fields = new List<string>();
            var value = new StringBuilder();
            for (int i = 0; i < line.Length; i++)
            {
                char ch = line[i];
                if (ch == '\\' && i + 1 < line.Length) { value.Append(line[++i]); continue; }
                if (ch == ':') { fields.Add(value.ToString()); value.Clear(); continue; }
                value.Append(ch);
            }
            fields.Add(value.ToString());
            rows.Add(fields.ToArray());
        }
        return rows;
    }

    private static string FindCurrentSsid(string output)
    {
        foreach (string[] fields in ParseTerse(output))
            if (fields.Length >= 2 && fields[0].Trim() == "*") return fields[1];
        return "";
    }

    internal static List<WifiNetwork> ParseNetworks(string output, OrinWifiStatus status, List<OrinWifiConnection> connections)
    {
        var saved = new HashSet<string>(connections.Where(item => item.Type == "802-11-wireless").Select(item => item.Name), StringComparer.Ordinal);
        var rows = new List<(string Ssid, int Dbm, int Signal, string Security, bool Supported, bool Connected)>();
        foreach (string[] fields in ParseTerse(output))
        {
            if (fields.Length < 4) continue;
            string ssid = fields[1];
            if (ssid.Length == 0 || ssid == "--") continue;
            // nmcli 的 SIGNAL 是 0–100 的信号质量，不是 dBm。转换为近似 dBm
            // 以便复用信号强度文案，同时保留原始质量值作为 signal。
            if (!int.TryParse(fields[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int quality) ||
                quality is < 0 or > 100) continue;
            int dbm = Math.Clamp(quality / 2 - 100, -100, 0);
            (string security, bool supported) = ClassifySecurity(fields[3]);
            bool connected = status.State == "connected" &&
                (fields[0].Trim() == "*" || string.Equals(ssid, FindCurrentSsid(output), StringComparison.Ordinal));
            rows.Add((ssid, dbm, quality, security, supported, connected));
        }
        return rows
            .GroupBy(item => item.Ssid, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(item => item.Dbm).First())
            .Select(item => new WifiNetwork
            {
                ssid = item.Ssid,
                dbm = item.Dbm,
                signal = item.Signal,
                security = item.Security,
                supported = item.Supported,
                saved = saved.Contains(item.Ssid),
                connected = item.Connected,
            })
            .OrderByDescending(item => item.supported)
            .ThenByDescending(item => item.connected)
            .ThenByDescending(item => item.dbm)
            .ToList();
    }

    internal static (string Security, bool Supported) ClassifySecurity(string flags)
    {
        string upper = (flags ?? "").Trim().ToUpperInvariant();
        if (upper.Length == 0 || upper == "--") return ("开放网络", false);
        if (upper.Contains("WEP", StringComparison.Ordinal) || upper.Contains("802.1X", StringComparison.Ordinal) ||
            upper.Contains("EAP", StringComparison.Ordinal)) return ("企业或旧式加密", false);
        bool wpa3 = upper.Contains("SAE", StringComparison.Ordinal) || upper.Contains("WPA3", StringComparison.Ordinal);
        bool wpa2 = upper.Contains("WPA2", StringComparison.Ordinal);
        bool wpa = Regex.IsMatch(upper, @"\bWPA(?:1)?\b", RegexOptions.CultureInvariant) || upper.Contains("WPA1", StringComparison.Ordinal);
        if (wpa3)
        {
            if (wpa2 || wpa) return ("WPA2/WPA3", true);
            return ("WPA3", false);
        }
        if (wpa2) return ("WPA2", true);
        if (wpa) return ("WPA", true);
        return ("其他加密", false);
    }

    internal static string ParseIpv4(string output, string iface)
    {
        foreach (string raw in (output ?? "").Split('\n'))
        {
            Match match = Regex.Match(raw.TrimEnd('\r'), @"^\d+:\s+(\S+)\s+inet\s+(\d{1,3}(?:\.\d{1,3}){3})/");
            if (!match.Success || !string.Equals(match.Groups[1].Value, iface, StringComparison.Ordinal)) continue;
            if (IPAddress.TryParse(match.Groups[2].Value, out IPAddress? address) &&
                address.AddressFamily == AddressFamily.InterNetwork &&
                !match.Groups[2].Value.StartsWith("169.254.", StringComparison.Ordinal)) return address.ToString();
        }
        return "";
    }

    private WifiSnapshot BuildSnapshot(OrinWifiView view, OrinWifiRemote remote, bool changed)
    {
        bool listening = AdbWifi.IsSshListening(new AdbWifiCommandResult(0, remote.Tcp.StandardOutput ?? "", ""));
        bool reachable = false;
        if (listening && view.Ipv4.Length > 0)
        {
            try { reachable = _portProbe(view.Ipv4, 22, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { reachable = false; }
            catch (SocketException) { reachable = false; }
        }
        return new WifiSnapshot
        {
            changed = changed,
            iface = view.Iface,
            state = view.State,
            ssid = view.Ssid,
            ipv4 = view.Ipv4,
            sshListening = listening,
            sshReachable = reachable,
            networks = view.Networks,
        };
    }

    internal static void ValidateSsid(string ssid)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(ssid ?? "");
        if (ssid is null || ssid.Length == 0 || bytes.Length > 32 || ssid.Any(ch => ch < 32 || ch == 127))
            throw new WifiOperationException("ORIN_WIFI_INVALID_SSID", "Wi‑Fi 名称无效，请重新扫描后选择网络。", 400);
    }

    internal static void ValidatePassphrase(string passphrase)
    {
        if (passphrase is null || passphrase.Length is < 8 or > 63 || passphrase.Any(ch => ch < 32 || ch > 126))
            throw new WifiOperationException("ORIN_WIFI_PASSWORD_INVALID", "Wi‑Fi 密码需为 8–63 位英文字符、数字或常用符号。", 400);
    }
}
