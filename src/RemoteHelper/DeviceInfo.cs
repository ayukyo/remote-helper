using Renci.SshNet;
using Renci.SshNet.Common;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace RemoteHelper;

/// <summary>Bounded, read-only hardware lookup failure that is safe to show in the UI.</summary>
internal sealed class DeviceInfoException : Exception
{
    public int Status { get; }
    public string Code { get; }

    public DeviceInfoException(int status, string code, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
        Code = code;
    }
}

internal sealed class DeviceInfoItem
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("value")] public string Value { get; set; } = "";
}

internal sealed class DeviceInfoSection
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("items")] public List<DeviceInfoItem> Items { get; set; } = new();
}

internal sealed class DeviceInfoReport
{
    [JsonPropertyName("collectedAt")] public string CollectedAt { get; set; } = "";
    [JsonPropertyName("transport")] public string Transport { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("sections")] public List<DeviceInfoSection> Sections { get; set; } = new();
    [JsonPropertyName("warnings")] public List<string> Warnings { get; set; } = new();
}

/// <summary>
/// Reads a fixed allow-list of hardware/OS fields using the saved connection only.
/// No shell input comes from the renderer, no sudo is used, and no device state is changed.
/// </summary>
internal sealed class DeviceInfoCollector
{
    private const int SshPort = 22;

    internal delegate string SshProbe(string host, int port, string username, string password,
        string pin, Func<string, bool> acceptHostKey, CancellationToken cancellationToken);

    private readonly AdbVncConnector _adb;
    private readonly SshProbe _sshProbe;
    private readonly Action<string> _log;

    internal DeviceInfoCollector(AdbVncConnector adb, Action<string>? log = null, SshProbe? sshProbe = null)
    {
        _adb = adb;
        _log = log ?? (_ => { });
        _sshProbe = sshProbe ?? RunSshProbe;
    }

    internal DeviceInfoReport Collect(Record record, string? password, Func<string, bool> acceptHostKey,
        CancellationToken cancellationToken = default)
    {
        if (record.Kind == Backend.AdbVncKind)
        {
            return ReadAdb(record.Host, record.Kind, new List<string>(), cancellationToken);
        }

        string? sshFailure = null;
        if (string.IsNullOrWhiteSpace(record.Username) || string.IsNullOrEmpty(password))
        {
            sshFailure = "SSH_CREDENTIALS_MISSING";
        }
        else
        {
            try
            {
                string raw = _sshProbe(record.Host, SshPort, record.Username, password,
                    record.SshHostKey ?? "", acceptHostKey, cancellationToken);
                string endpoint = record.Username + "@" + record.Host + ":" + SshPort.ToString(CultureInfo.InvariantCulture);
                return BuildReport(ParseProbe(raw), "SSH", endpoint, record.Kind,
                    new List<string>(), DateTimeOffset.Now);
            }
            catch (DeviceInfoException ex) when (ex.Code == "DEVICE_INFO_HOST_KEY_CHANGED")
            {
                throw;
            }
            catch (DeviceInfoException ex)
            {
                sshFailure = ex.Code;
                _log("DEVICE_INFO ssh failed kind=" + record.Kind + " code=" + ex.Code +
                     (ex.InnerException is null ? "" : " type=" + ex.InnerException.GetType().Name));
            }
            catch (OperationCanceledException)
            {
                sshFailure = "SSH_TIMEOUT";
                _log("DEVICE_INFO ssh cancelled kind=" + record.Kind);
            }
            catch (Exception ex)
            {
                sshFailure = "SSH_READ_FAILED";
                _log("DEVICE_INFO ssh failed kind=" + record.Kind + " type=" + ex.GetType().Name);
            }
        }

        // An RDP record may have a matching network-ADB endpoint on the same host. It is
        // only a same-address fallback; never enumerate or choose another ADB device.
        string adbSerial = record.Host.Contains(':', StringComparison.Ordinal) ? record.Host : record.Host + ":5555";
        try
        {
            var warnings = new List<string> { sshFailure ?? "SSH_READ_FAILED" };
            return ReadAdb(adbSerial, record.Kind, warnings, cancellationToken);
        }
        catch (AdbVncException ex)
        {
            _log("DEVICE_INFO adb fallback failed kind=" + record.Kind + " code=" + ex.Code);
        }
        catch (DeviceInfoException ex)
        {
            _log("DEVICE_INFO adb fallback failed kind=" + record.Kind + " code=" + ex.Code);
        }
        throw new DeviceInfoException(502, "DEVICE_INFO_UNAVAILABLE",
            sshFailure == "SSH_CREDENTIALS_MISSING"
                ? "无法读取设备信息。此连接没有可用的已保存密码，且未能通过同一地址的 ADB 读取；请检查连接信息后重试。"
                : "无法读取设备信息，请确认设备在线、用户名和密码正确后重试。");
    }

    private DeviceInfoReport ReadAdb(string serial, string kind, List<string> warnings, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(DeviceInfoProbe.Script));
        // adb joins shell arguments into one remote command. Pass a single pre-quoted command;
        // the base64 alphabet contains no single quote so the saved serial cannot alter it.
        string command = "printf '%s' '" + encoded + "' | base64 -d | sh";
        AdbCommandResult result;
        try
        {
            result = _adb.DiscoveryExecute(new[] { "-s", serial, "shell", command }, 25000, "读取设备信息");
        }
        catch (AdbVncException ex)
        {
            throw new DeviceInfoException(ex.Status == 503 ? 503 : 502, "DEVICE_INFO_ADB_FAILED",
                "无法通过 ADB 读取设备信息，请确认设备在线且 ADB 已授权后重试。", ex);
        }
        if (result.ExitCode != 0)
            throw new DeviceInfoException(502, "DEVICE_INFO_ADB_FAILED",
                "设备未接受只读信息查询，请确认设备在线且 ADB 已授权后重试。");
        return BuildReport(ParseProbe(result.StdOut), "ADB", serial, kind, warnings, DateTimeOffset.Now);
    }

    internal static DeviceInfoReport BuildReport(Dictionary<string, string> values, string transport,
        string endpoint, string kind, List<string> warnings, DateTimeOffset collectedAt)
    {
        var report = new DeviceInfoReport
        {
            CollectedAt = collectedAt.ToString("O", CultureInfo.InvariantCulture),
            Transport = transport,
            Kind = kind,
            Warnings = warnings,
        };

        var identity = new DeviceInfoSection { Id = "identity" };
        AddAllowed(identity, "model", BoardText(values.GetValueOrDefault("model", "")));
        AddAllowed(identity, "board", BoardText(values.GetValueOrDefault("board", "")));
        AddSection(report, identity);

        var system = new DeviceInfoSection { Id = "system" };
        AddAllowed(system, "os", Scalar(values.GetValueOrDefault("os", ""), 160));
        AddAllowed(system, "kernel", Scalar(values.GetValueOrDefault("kernel", ""), 96));
        AddAllowed(system, "arch", Scalar(values.GetValueOrDefault("arch", ""), 32));
        AddAllowed(system, "l4t", Scalar(values.GetValueOrDefault("l4t", ""), 96));
        AddAllowed(system, "hostname", Scalar(values.GetValueOrDefault("hostname", ""), 128));
        AddAllowed(system, "uptime", FormatUptime(values.GetValueOrDefault("uptime_sec", "")));
        AddSection(report, system);

        var hardware = new DeviceInfoSection { Id = "hardware" };
        AddAllowed(hardware, "cpu", FormatCpu(values.GetValueOrDefault("cpu_cores", ""), values.GetValueOrDefault("cpu_model", "")));
        AddAllowed(hardware, "memory", FormatBytesFromKb(values.GetValueOrDefault("mem_kb", ""), null));
        AddAllowed(hardware, "storage", FormatBytesFromKb(values.GetValueOrDefault("disk_total_kb", ""),
            values.GetValueOrDefault("disk_used_kb", "")));
        AddSection(report, hardware);

        var network = new DeviceInfoSection { Id = "network" };
        AddAllowed(network, "ip", Scalar(values.GetValueOrDefault("ip", ""), 64));
        AddSection(report, network);

        var connection = new DeviceInfoSection { Id = "connection" };
        AddAllowed(connection, "transport", transport);
        AddAllowed(connection, "endpoint", Scalar(endpoint, 200));
        AddSection(report, connection);
        return report;
    }

    internal static Dictionary<string, string> ParseProbe(string raw)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in (raw ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            int equals = line.IndexOf('=');
            if (equals <= 0) continue;
            string key = line[..equals].Trim();
            if (key.Length == 0 || key.Length > 32) continue;
            bool validKey = key.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
            if (!validKey) continue;
            // Only allow the fixed protocol keys; remote output cannot inject extra presentation fields.
            if (key is not ("probe" or "hostname" or "os" or "kernel" or "arch" or "l4t" or "model" or
                "board" or "cpu_cores" or "cpu_model" or "mem_kb" or "disk_total_kb" or
                "disk_used_kb" or "uptime_sec" or "ip")) continue;
            values[key.ToLowerInvariant()] = Scalar(line[(equals + 1)..], 1024);
        }
        if (!values.TryGetValue("probe", out string? marker) || marker != "ok")
            throw new DeviceInfoException(502, "DEVICE_INFO_INCOMPLETE", "设备没有返回完整的只读信息，请稍后重试。");
        if (string.IsNullOrWhiteSpace(values.GetValueOrDefault("kernel", "")) ||
            string.IsNullOrWhiteSpace(values.GetValueOrDefault("arch", "")))
            throw new DeviceInfoException(502, "DEVICE_INFO_INCOMPLETE", "设备没有返回足够的系统信息，请稍后重试。");
        return values;
    }

    private static void AddSection(DeviceInfoReport report, DeviceInfoSection section)
    {
        if (section.Items.Count > 0) report.Sections.Add(section);
    }

    private static void AddAllowed(DeviceInfoSection section, string id, string value)
    {
        value = Scalar(value, 320);
        if (value.Length > 0) section.Items.Add(new DeviceInfoItem { Id = id, Value = value });
    }

    private static bool IsPlaceholder(string value)
    {
        if (value.Length == 0) return true;
        string v = value.Trim().ToLowerInvariant();
        return v is "none" or "n/a" or "unknown" or "not specified" or "not available" or
            "default string" or "to be filled by o.e.m." or "to be filled by oem" ||
            v.All(c => c is '0' or '-' or ' ') || v.StartsWith("00000000-0000-0000-0000", StringComparison.Ordinal);
    }

    private static string BoardText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var parts = new List<string>();
        foreach (string candidate in raw.Split(';'))
        {
            string part = Scalar(candidate, 160);
            if (part.Length == 0 || IsPlaceholder(part) || parts.Contains(part, StringComparer.OrdinalIgnoreCase)) continue;
            parts.Add(part);
        }
        return Scalar(string.Join(" · ", parts), 320);
    }

    private static string FormatCpu(string rawCores, string rawModel)
    {
        int.TryParse(rawCores.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int cores);
        string model = Scalar(rawModel, 160);
        if (cores > 0 && cores <= 4096)
            return Scalar(model.Length > 0 ? $"{cores} × {model}" : $"{cores} × CPU", 200);
        return model;
    }

    private static string FormatBytesFromKb(string rawTotal, string? rawUsed)
    {
        if (!TryParseKb(rawTotal, out double total) || total <= 0) return "";
        if (rawUsed is null) return total >= 1024d * 1024d * 1024d
            ? (total / 1024d / 1024d).ToString("0.0", CultureInfo.InvariantCulture) + " GiB"
            : (total / 1024d / 1024d).ToString("0.##", CultureInfo.InvariantCulture) + " GiB";
        if (!TryParseKb(rawUsed, out double used) || used < 0 || used > total)
            return (total / 1024d / 1024d).ToString("0.0", CultureInfo.InvariantCulture) + " GiB";
        return (used / 1024d / 1024d).ToString("0.0", CultureInfo.InvariantCulture) + " / " +
               (total / 1024d / 1024d).ToString("0.0", CultureInfo.InvariantCulture) +
               " GiB (" + (used / total * 100d).ToString("0", CultureInfo.InvariantCulture) + "%)";
    }

    private static bool TryParseKb(string raw, out double value) =>
        double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
        double.IsFinite(value);

    private static string FormatUptime(string raw)
    {
        if (!long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long seconds) ||
            seconds < 0 || seconds > 36500L * 86400L) return "";
        TimeSpan span = TimeSpan.FromSeconds(seconds);
        string clock = string.Create(CultureInfo.InvariantCulture,
            $"{(int)span.TotalHours % 24:00}:{span.Minutes:00}:{span.Seconds:00}");
        return span.Days > 0 ? $"{span.Days}d {clock}" : clock;
    }

    private static string Scalar(string? raw, int maxLength)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new StringBuilder(Math.Min(raw.Length, maxLength));
        bool pendingSpace = false;
        foreach (char c in raw)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c is '\u2028' or '\u2029')
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace && sb.Length < maxLength)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            if (sb.Length >= maxLength) continue;
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    internal static string RunSshProbe(string host, int port, string username, string password,
        string pin, Func<string, bool> acceptHostKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = new ConnectionInfo(host, port, username, new PasswordAuthenticationMethod(username, password))
        {
            Timeout = TimeSpan.FromSeconds(10),
        };
        using var client = new SshClient(info);
        string accepted = pin ?? "";
        bool changed = false;
        bool hostKeyChanged = false;
        bool invalidFingerprint = false;
        client.HostKeyReceived += (_, e) =>
        {
            string fp = e.FingerPrintSHA256 ?? "";
            if (fp.Length == 0) { e.CanTrust = false; invalidFingerprint = true; return; }
            if (accepted.Length == 0)
            {
                accepted = fp;
                changed = true;
                e.CanTrust = true;
                return;
            }
            e.CanTrust = string.Equals(accepted, fp, StringComparison.Ordinal);
            if (!e.CanTrust) hostKeyChanged = true;
        };
        try
        {
            client.Connect();
            if (!client.IsConnected) throw new SshException("SSH connection was not established.");
            if (hostKeyChanged) throw HostKeyChanged();
            if (invalidFingerprint) throw new DeviceInfoException(502, "DEVICE_INFO_SSH_FAILED", "设备没有提供可校验的 SSH 主机密钥，已拒绝读取设备信息。");
            // Commit a first-seen key only after authentication succeeds, matching the SSH workspace.
            if (changed && !acceptHostKey(accepted)) throw HostKeyChanged();
            cancellationToken.ThrowIfCancellationRequested();
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(DeviceInfoProbe.Script));
            using SshCommand command = client.CreateCommand("printf '%s' '" + encoded + "' | base64 -d | sh");
            command.CommandTimeout = TimeSpan.FromSeconds(25);
            string output = command.Execute();
            if (command.ExitStatus != 0)
                throw new DeviceInfoException(502, "DEVICE_INFO_SSH_FAILED", "SSH 已连接，但设备没有完成只读信息查询，请稍后重试。");
            return output;
        }
        catch (DeviceInfoException) { throw; }
        catch (Exception ex)
        {
            if (hostKeyChanged) throw HostKeyChanged();
            if (invalidFingerprint)
                throw new DeviceInfoException(502, "DEVICE_INFO_SSH_FAILED", "设备没有提供可校验的 SSH 主机密钥，已拒绝读取设备信息。", ex);
            if (ex is OperationCanceledException) throw;
            throw new DeviceInfoException(502, "DEVICE_INFO_SSH_FAILED",
                "无法通过 SSH 读取设备信息，请确认设备在线、用户名和密码正确后重试。", ex);
        }
    }

    private static DeviceInfoException HostKeyChanged() => new(409, "DEVICE_INFO_HOST_KEY_CHANGED",
        "设备 SSH 主机密钥发生变化，已拒绝读取设备信息。请先核实设备身份。");
}
