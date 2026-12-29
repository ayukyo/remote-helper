using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RemoteHelper;

internal sealed class UsbDiscoveryWarning
{
    [JsonPropertyName("code")] public string Code { get; init; } = "";
    [JsonPropertyName("message")] public string Message { get; init; } = "";
}

internal sealed class UsbDeviceCandidate
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("transport")] public string Transport { get; init; } = "";
    [JsonPropertyName("kind")] public string Kind { get; init; } = "";
    [JsonPropertyName("device_type")] public string DeviceType { get; init; } = "";
    [JsonPropertyName("host")] public string Host { get; init; } = "";
    [JsonPropertyName("address")] public string Address { get; init; } = "";
    [JsonPropertyName("usbHost")] public string UsbHost { get; init; } = "";
    [JsonPropertyName("port")] public int Port { get; init; }
    [JsonPropertyName("available")] public bool Available { get; init; }
    [JsonPropertyName("status")] public string Status { get; init; } = "";
    [JsonPropertyName("reachable")] public bool Reachable { get; init; }
    [JsonPropertyName("suggested_alias")] public string SuggestedAlias { get; init; } = "";
    [JsonPropertyName("note")] public string Note { get; init; } = "";
    [JsonPropertyName("duplicateOf")] public object? DuplicateOf { get; set; }
}

internal sealed class UsbDiscoveryResult
{
    [JsonPropertyName("devices")] public List<UsbDeviceCandidate> Devices { get; init; } = new();
    [JsonPropertyName("warnings")] public List<UsbDiscoveryWarning> Warnings { get; init; } = new();
}

internal sealed class NetworkAdapterCandidate
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public List<string> Addresses { get; init; } = new();
    public string Gateway { get; init; } = "";
}

/// <summary>
/// Read-only USB hints. Enumerates ADB transports and already configured USB network
/// adapters; never opens a remote session, adds a forward, or modifies a saved card.
/// </summary>
internal sealed class UsbDiscovery
{
    private readonly AdbVncConnector _connector;
    private readonly Func<IReadOnlyList<NetworkAdapterCandidate>> _adapterEnumerator;
    private readonly Func<string, int, bool> _portProbe;
    private readonly Func<string, string, string, IReadOnlyList<DeviceLanAddress>> _lanQuery;
    private readonly Action<string> _log;

    public UsbDiscovery(AdbVncConnector connector,
        Func<IReadOnlyList<NetworkAdapterCandidate>>? adapterEnumerator = null,
        Func<string, int, bool>? portProbe = null, Action<string>? log = null,
        Func<string, string, string, IReadOnlyList<DeviceLanAddress>>? lanQuery = null)
    {
        _connector = connector;
        _adapterEnumerator = adapterEnumerator ?? EnumerateUsbNetworkAdapters;
        _portProbe = portProbe ?? ProbeRdp;
        _lanQuery = lanQuery ?? NvidiaUsbLan.Query;
        _log = log ?? (_ => { });
    }

    /// <summary>
    /// Explicit, user-triggered read of the board's LAN socket through the currently
    /// enumerated NVIDIA USB peer. Credentials are used for this lookup only.
    /// </summary>
    public UsbDeviceCandidate ResolveLan(string gateway, string username, string password)
    {
        gateway = ParseIPv4(gateway);
        username = (username ?? "").Trim();
        password ??= "";
        if (gateway.Length == 0) throw new UsbLanException(400, "INVALID_USB_GATEWAY", "未指定当前 USB 设备，请重新扫描。");
        if (username.Length == 0 || password.Length == 0) throw new UsbLanException(400, "MISSING_CREDENTIALS", "请输入这台设备的用户名和密码。");
        if (username.Length > 128 || password.Length > 1024) throw new UsbLanException(400, "INVALID_CREDENTIALS", "用户名或密码过长。");
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        var notes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        try
        {
            foreach (NetworkAdapterCandidate adapter in _adapterEnumerator())
            {
                var addresses = adapter.Addresses.Select(ParseIPv4).Where(value => value.Length > 0).ToList();
                string target = ParseIPv4(adapter.Gateway);
                if (target.Length == 0 && addresses.Any(IsNvidiaSubnet)) target = "192.168.55.1";
                if (target != gateway) continue;
                bool nvidia = addresses.Any(IsNvidiaSubnet) || target == "192.168.55.1" ||
                    (adapter.Description ?? "").Contains("nvidia", StringComparison.OrdinalIgnoreCase) ||
                    (adapter.Name ?? "").Contains("nvidia", StringComparison.OrdinalIgnoreCase);
                if (!nvidia || addresses.Contains(target, StringComparer.Ordinal)) continue;
                allowed.Add(target);
                if (!notes.TryGetValue(target, out List<string>? names))
                {
                    names = new List<string>();
                    notes[target] = names;
                }
                string name = string.IsNullOrWhiteSpace(adapter.Description) ? adapter.Name : adapter.Description;
                if (!string.IsNullOrWhiteSpace(name) && !names.Contains(name)) names.Add(name);
            }
        }
        catch (UsbLanException) { throw; }
        catch (Exception ex)
        {
            _log("USB-DISCOVERY adapter check failed: " + ex.GetType().Name);
            throw new UsbLanException(502, "USB_NETWORK_ENUM_FAILED", "无法读取当前 USB 网络接口，请重新连接 USB 后重试。");
        }
        if (!allowed.Contains(gateway))
            throw new UsbLanException(409, "USB_DEVICE_NOT_FOUND", "当前没有可读取地址的 NVIDIA USB 设备，请重新扫描。");
        IReadOnlyList<DeviceLanAddress> addressesFound;
        try { addressesFound = _lanQuery(gateway, username, password) ?? Array.Empty<DeviceLanAddress>(); }
        catch (UsbLanException ex)
        {
            _log("USB-LAN lookup failed code=" + ex.Code);
            throw;
        }
        catch (Exception ex)
        {
            _log("USB-LAN lookup failed error=" + ex.GetType().Name);
            throw new UsbLanException(502, "USB_LAN_UNAVAILABLE", "无法通过 USB 读取设备网络信息，请稍后重试。");
        }
        if (addressesFound.Count == 0)
            throw new UsbLanException(409, "USB_LAN_NOT_CONFIGURED", "已连接 USB，但设备没有可用的局域网 IPv4 地址。请先为设备配置 Wi-Fi 或以太网。");
        DeviceLanAddress primary = addressesFound[0];
        bool reachable;
        try { reachable = _portProbe(primary.Address, 3389); } catch { reachable = false; }
        string interfaceNote = primary.Interface + (primary.IsDefaultRoute ? " · 默认路由" : "") + " · 局域网 IPv4";
        string adapterNote = string.Join(" / ", notes.Values.SelectMany(value => value).Distinct(StringComparer.Ordinal));
        _log("USB-LAN lookup ok gateway=" + gateway + " address=" + primary.Address + " reachable=" + reachable);
        return new UsbDeviceCandidate
        {
            Id = "usb-net:" + gateway, Transport = "usb-network", Kind = Backend.RdpKind, DeviceType = "nvidia-usb",
            Host = primary.Address, Address = primary.Address, UsbHost = gateway, Port = 3389,
            Available = true, Status = reachable ? "ready" : "rdp-unreachable", Reachable = reachable,
            SuggestedAlias = "NVIDIA USB 设备", Note = string.Join(" · ", new[] { adapterNote, interfaceNote }.Where(text => text.Length > 0)),
        };
    }

    public UsbDiscoveryResult Discover()
    {
        var result = new UsbDiscoveryResult();
        try
        {
            AdbCommandResult listing = _connector.DiscoveryExecute(new[] { "devices", "-l" }, 8000, "枚举 USB ADB 设备");
            if (listing.ExitCode != 0)
            {
                string detail = FirstLine((listing.StdErr ?? "") + "\n" + (listing.StdOut ?? ""));
                throw new AdbVncException(502, "ADB_DISCOVERY_FAILED", detail.Length > 0 ? detail : "adb devices 返回失败");
            }
            foreach (AdbDeviceRow row in ParseAdbDevices(listing.StdOut ?? ""))
                result.Devices.Add(ClassifyAdbDevice(row, result.Warnings));
        }
        catch (AdbVncException ex)
        {
            result.Warnings.Add(new UsbDiscoveryWarning
            {
                Code = ex.Code is "ADB_UNAVAILABLE" or "ADB_TIMEOUT" ? "ADB_UNAVAILABLE" : "ADB_DISCOVERY_FAILED",
                Message = ex.Message,
            });
        }
        catch (Exception ex)
        {
            _log("USB-DISCOVERY adb failed: " + ex.GetType().Name + ": " + ex.Message);
            result.Warnings.Add(new UsbDiscoveryWarning { Code = "ADB_DISCOVERY_FAILED", Message = "ADB 设备扫描失败，仍可查看 USB 网络设备。" });
        }
        try
        {
            result.Devices.AddRange(ClassifyNetworkAdapters(_adapterEnumerator(), _portProbe, result.Warnings));
        }
        catch (Exception ex)
        {
            _log("USB-DISCOVERY network failed: " + ex.GetType().Name + ": " + ex.Message);
            result.Warnings.Add(new UsbDiscoveryWarning { Code = "USB_NETWORK_ENUM_FAILED", Message = "无法读取本机 USB 网络接口，仍可查看 ADB 设备。" });
        }
        result.Devices.Sort((a, b) =>
        {
            int order = a.Available == b.Available ? 0 : a.Available ? -1 : 1;
            if (order != 0) return order;
            order = (a.Transport == "adb").CompareTo(b.Transport == "adb");
            if (order != 0) return -order;
            return string.CompareOrdinal(a.Address, b.Address);
        });
        return result;
    }

    internal sealed record AdbDeviceRow(string Serial, string State, Dictionary<string, string> Attributes);

    private static readonly Regex SerialPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._:\-]{0,127}$", RegexOptions.CultureInvariant);
    private static readonly Regex Rk3576Pattern = new(@"(?<![a-z0-9])rk3576(?![0-9])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex RockchipPattern = new(@"(?<![a-z0-9])(?:rk\d{4}|rockchip)(?![a-z0-9])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex UsbNetworkPattern = new(@"rndis|remote\s+ndis|cdc[\s_-]*(?:ncm|ecm|ether)|usb[^\n]{0,40}(?:ncm|ecm|ethernet|gadget|gbe)|(?:ncm|ecm|ethernet)[^\n]{0,40}usb|nvidia[^\n]{0,40}usb|远程[^\n]{0,12}ndis", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex AttributePattern = new(@"([a-z_]+):(\S+)", RegexOptions.CultureInvariant);

    internal static List<AdbDeviceRow> ParseAdbDevices(string output)
    {
        var rows = new List<AdbDeviceRow>();
        bool started = false;
        foreach (string raw in (output ?? "").Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("List of devices attached", StringComparison.Ordinal)) { started = true; continue; }
            if (line.Length == 0 || line.StartsWith("*") || line.StartsWith("adb ") || line.StartsWith("adb.")) continue;
            int split = 0;
            while (split < line.Length && !char.IsWhiteSpace(line[split])) split++;
            if (split == 0 || split >= line.Length) continue;
            string serial = line[..split];
            if (!started && split == 0) continue;
            if (!SerialPattern.IsMatch(serial)) continue;
            string rest = line[split..].Trim();
            string state, tail;
            if (rest.StartsWith("no permissions", StringComparison.Ordinal))
            {
                state = "no-permissions";
                tail = rest["no permissions".Length..];
            }
            else
            {
                int end = 0;
                while (end < rest.Length && !char.IsWhiteSpace(rest[end])) end++;
                state = rest[..end].ToLowerInvariant();
                tail = end < rest.Length ? rest[end..] : "";
            }
            // Ignore malformed/unexpected rows rather than presenting an arbitrary
            // token as a USB board. These are the states emitted by adb devices.
            if (state is not ("device" or "offline" or "unauthorized" or "no-permissions" or "recovery" or "sideload" or "bootloader")) continue;
            var attrs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match match in AttributePattern.Matches(tail)) attrs[match.Groups[1].Value] = match.Groups[2].Value;
            // Wi-Fi/TCP ADB serials are host:port; emulators are not USB boards.
            if (!attrs.ContainsKey("usb") && (serial.Contains(':') || serial.StartsWith("emulator-", StringComparison.Ordinal))) continue;
            rows.Add(new AdbDeviceRow(serial, state, attrs));
        }
        return rows;
    }

    private static string RowDetail(AdbDeviceRow row)
    {
        foreach (string key in new[] { "model", "product", "device" })
            if (row.Attributes.TryGetValue(key, out string? value)) return value.Trim();
        return "";
    }

    private static string KnownRk(string detail, string platform = "")
    {
        string text = (detail + " " + platform).ToLowerInvariant();
        if (Rk3576Pattern.IsMatch(text)) return "rk3576";
        if (RockchipPattern.IsMatch(text)) return "rk-other";
        return "";
    }

    private static UsbDeviceCandidate AdbDevice(string serial, string state, string type, bool available,
        string status, string note = "", string platform = "")
    {
        string model = note.Length > 0 ? note : platform.StartsWith("rk", StringComparison.OrdinalIgnoreCase) ? platform.ToUpperInvariant() : "";
        string alias = model.Length > 0 ? model : type is "rk3576" or "rk-other" ? "RK 设备" : "";
        string joinedNote = string.Join(" · ", new[] { note, platform.Length > 0 ? platform.ToUpperInvariant() : "" }.Where(value => value.Length > 0));
        return new UsbDeviceCandidate
        {
            Id = "adb:" + serial, Transport = "adb", Kind = Backend.AdbVncKind, DeviceType = type,
            Host = serial, Address = serial, Port = 5900, Available = available, Status = status,
            Reachable = state == "device", SuggestedAlias = alias, Note = joinedNote,
        };
    }

    private UsbDeviceCandidate ClassifyAdbDevice(AdbDeviceRow row, List<UsbDiscoveryWarning> warnings)
    {
        string detail = RowDetail(row);
        if (row.State == "unauthorized") return AdbDevice(row.Serial, row.State, "adb-pending", false, "unauthorized", detail);
        if (row.State == "offline") return AdbDevice(row.Serial, row.State, "adb-pending", false, "offline", detail);
        if (row.State == "no-permissions") return AdbDevice(row.Serial, row.State, "adb-pending", false, "no-permissions", detail);
        if (row.State != "device") return AdbDevice(row.Serial, row.State, "adb-pending", false, "unsupported-state", detail);
        string platform = "";
        string kind = KnownRk(detail);
        if (kind != "rk3576")
        {
            try
            {
                AdbCommandResult prop = _connector.DiscoveryExecute(new[] { "-s", row.Serial, "shell", "getprop", "ro.board.platform" }, 2500, "读取板卡平台");
                if (prop.ExitCode == 0) platform = FirstLine(prop.StdOut ?? "").Trim().ToLowerInvariant();
            }
            catch (Exception ex)
            {
                warnings.Add(new UsbDiscoveryWarning { Code = "ADB_PLATFORM_UNREADABLE", Message = $"无法读取 ADB 设备 {row.Serial} 的板卡平台信息：{ex.Message}" });
            }
            kind = KnownRk(detail, platform) is { Length: > 0 } detected ? detected : kind;
        }
        if (kind is "rk3576") return AdbDevice(row.Serial, row.State, kind, true, "ready", detail, platform);
        if (kind is "rk-other") return AdbDevice(row.Serial, row.State, kind, false, "unsupported", detail, platform);
        return AdbDevice(row.Serial, row.State, "adb-other", false, "unsupported", detail, platform);
    }

    internal static List<UsbDeviceCandidate> ClassifyNetworkAdapters(IReadOnlyList<NetworkAdapterCandidate> adapters,
        Func<string, int, bool> probe, List<UsbDiscoveryWarning> warnings)
    {
        var grouped = new Dictionary<string, List<NetworkAdapterCandidate>>(StringComparer.Ordinal);
        foreach (NetworkAdapterCandidate adapter in adapters)
        {
            var addresses = adapter.Addresses.Select(ParseIPv4).Where(value => value.Length > 0).ToList();
            string gateway = ParseIPv4(adapter.Gateway);
            bool nvidiaSubnet = addresses.Any(IsNvidiaSubnet);
            string target = gateway.Length > 0 ? gateway : nvidiaSubnet ? "192.168.55.1" : "";
            if (target.Length == 0 || addresses.Contains(target, StringComparer.Ordinal))
            {
                warnings.Add(new UsbDiscoveryWarning { Code = "USB_NETWORK_NO_ADDRESS", Message = $"USB 网络接口 {adapter.Name} 尚无可用设备地址。" });
                continue;
            }
            if (!grouped.TryGetValue(target, out List<NetworkAdapterCandidate>? group)) grouped[target] = group = new();
            group.Add(adapter);
        }
        var devices = new List<UsbDeviceCandidate>();
        foreach (KeyValuePair<string, List<NetworkAdapterCandidate>> pair in grouped)
        {
            string target = pair.Key;
            List<NetworkAdapterCandidate> group = pair.Value;
            if (group.Count > 1)
                warnings.Add(new UsbDiscoveryWarning { Code = "USB_NETWORK_SHARED_TARGET", Message = $"检测到 {group.Count} 个 USB 网络接口指向 {target}，无法据此区分物理设备；请一次只连接一台。" });
            var descriptions = group.Select(item => item.Description.Length > 0 ? item.Description : item.Name).Where(text => text.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            string note = string.Join(" / ", descriptions);
            bool nvidia = descriptions.Any(text => text.Contains("nvidia", StringComparison.OrdinalIgnoreCase)) || target == "192.168.55.1"
                || group.Any(item => item.Addresses.Select(ParseIPv4).Any(IsNvidiaSubnet));
            bool reachable = false;
            if (nvidia)
            {
                // RNDIS gateway is the USB peer, not a LAN address of the board.
                // The UI reads the board's real LAN IPv4 through an explicit SSH lookup.
                devices.Add(new UsbDeviceCandidate
                {
                    Id = "usb-net:" + target, Transport = "usb-network", Kind = Backend.RdpKind, DeviceType = "nvidia-usb",
                    Host = "", Address = "", UsbHost = target, Port = 3389, Available = false, Status = "lan-address-required",
                    Reachable = false, SuggestedAlias = "NVIDIA USB 设备", Note = note,
                });
                continue;
            }
            try { reachable = probe(target, 3389); } catch { reachable = false; }
            string role, status;
            bool available;
            if (reachable) { role = "usb-rdp"; available = true; status = "ready"; }
            else { role = "usb-network"; available = false; status = "unrecognized"; }
            devices.Add(new UsbDeviceCandidate
            {
                Id = "usb-net:" + target, Transport = "usb-network", Kind = Backend.RdpKind, DeviceType = role,
                Host = target, Address = target, Port = 3389, Available = available, Status = status,
                Reachable = reachable, SuggestedAlias = "", Note = note,
            });
        }
        return devices;
    }

    private static string FirstLine(string value)
    {
        foreach (string line in (value ?? "").Split('\n'))
            if (line.Trim().Length > 0) return line.Trim();
        return "";
    }

    private static bool IsNvidiaSubnet(string address)
    {
        byte[] bytes = IPAddress.Parse(address).GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == 192 && bytes[1] == 168 && bytes[2] == 55;
    }

    private static string ParseIPv4(string? value)
    {
        string text = (value ?? "").Split('%')[0].Trim();
        return IPAddress.TryParse(text, out IPAddress? parsed) && parsed.AddressFamily == AddressFamily.InterNetwork ? parsed.ToString() : "";
    }

    internal static bool IsUsbNetworkDescription(string value)
        => UsbNetworkPattern.IsMatch(value ?? "");

    private static bool ProbeRdp(string host, int port)
    {
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            using var timeout = new CancellationTokenSource(450);
            client.ConnectAsync(host, port, timeout.Token).AsTask().GetAwaiter().GetResult();
            return client.Connected;
        }
        catch { return false; }
    }

    // The managed network API owns the native adapter-list memory and exposes the
    // same description, IPv4 and gateway data without launching a shell.
    internal static IReadOnlyList<NetworkAdapterCandidate> EnumerateUsbNetworkAdapters()
    {
        var found = new List<NetworkAdapterCandidate>();
        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            string description = nic.Description ?? "";
            string friendly = nic.Name ?? "";
            if (!UsbNetworkPattern.IsMatch(description + "\n" + friendly)) continue;
            try
            {
                IPInterfaceProperties properties = nic.GetIPProperties();
                var addresses = properties.UnicastAddresses.Select(item => ParseIPv4(item.Address.ToString()))
                    .Where(value => value.Length > 0).Distinct(StringComparer.Ordinal).ToList();
                // NDIS filter/miniport layers can repeat the RNDIS description.
                // Only the interface owning IPv4 addresses is a usable USB peer.
                if (addresses.Count == 0) continue;
                string gateway = properties.GatewayAddresses.Select(item => ParseIPv4(item.Address.ToString()))
                    .FirstOrDefault(value => value.Length > 0) ?? "";
                found.Add(new NetworkAdapterCandidate
                {
                    Id = "windows:" + nic.Id, Name = friendly, Description = description,
                    Addresses = addresses, Gateway = gateway,
                });
            }
            catch (NetworkInformationException) { continue; }
        }
        return found;
    }
}
