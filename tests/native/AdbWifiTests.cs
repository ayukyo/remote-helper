using System.Text;
using System.Text.Json;
using RemoteHelper;

/// <summary>RK Wi-Fi 配置：固定输入覆盖解析、个人网络校验、成功保存和失败回滚，不访问真实设备。</summary>
internal static class AdbWifiTests
{
    private const string Token = "native-test-token";
    private const string Target = "Lab Board 5G";
    private const string Password = "Correct' Honey \" 123";

    private static void Assert(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private sealed class FakeNetwork
    {
        public int Id { get; set; }
        public string Ssid { get; set; } = "";
        public bool Disabled { get; set; }
    }

    private sealed record ScanRow(string Ssid, int Dbm, string Flags);

    private sealed class FakeWifiTransport : IAdbWifiTransport
    {
        public readonly List<FakeNetwork> Networks = new();
        public readonly List<ScanRow> Scan = new();
        public readonly List<string> Events = new();
        public readonly List<string[]> Calls = new();
        public readonly List<string> Inputs = new();
        public string Mode = "success";
        public string Ipv4 = "";
        public int NextId = 1;
        public int? SelectedId;
        public string State = "DISCONNECTED";
        public string CurrentSsid = "";
        public int SaveOk;
        private int _pendingId = -1;
        private bool _handshakeSeen;

        public FakeWifiTransport()
        {
            Networks.Add(new FakeNetwork { Id = 0, Ssid = "Guest" });
            Scan.Add(new ScanRow(Target, -43, "[WPA2-PSK-CCMP][ESS]"));
            Scan.Add(new ScanRow("Neighbor", -67, "[WPA-PSK-TKIP][ESS]"));
            Scan.Add(new ScanRow("WPA3 Only", -50, "[SAE-CCMP][ESS]"));
            NextId = 1;
        }

        public AdbWifiCommandResult Run(string serial, IReadOnlyList<string> arguments, string? standardInput = null, int timeoutMs = 10000)
        {
            Calls.Add(arguments.ToArray());
            if (standardInput is not null) Inputs.Add(standardInput);
            Assert(serial == "RK-FAKE-01", "只允许调用指定序列号");
            if (arguments.Count >= 2 && arguments[0] == "shell" && arguments[1] == "iw")
            {
                return Ok("phy#0\nInterface wlan1\n\ttype AP\nInterface wlan0\n\ttype managed\n");
            }
            if (arguments.Count >= 2 && arguments[0] == "shell" && arguments[1] == "ip")
            {
                if (arguments.Contains("flush"))
                {
                    Events.Add("ip-flush");
                    Ipv4 = "";
                    return Ok("");
                }
                return Ok(Ipv4.Length == 0 ? "" : "2: wlan0    inet " + Ipv4 + "/24 brd 192.168.50.255 scope global wlan0\n");
            }
            if (arguments.Count >= 2 && arguments[0] == "shell" && arguments[1] == "cat")
                return Ok("  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n" +
                          "   0: 00000000:0016 00000000:0000 0A 00000000:00000000 00:00000000 00000000     0        0 12345 1\n");
            if (arguments.Count >= 2 && arguments[0] == "shell" && arguments[1] == "/sbin/dhcpcd")
            {
                string option = arguments[2];
                if (option == "-b")
                {
                    Events.Add("dhcp-start");
                    if (Mode != "dhcpFail") Ipv4 = "192.168.50.20";
                }
                else if (option == "-k")
                {
                    Events.Add("dhcp-stop");
                    Ipv4 = "";
                }
                return Ok("");
            }
            if (arguments.Count >= 2 && arguments[0] == "shell" && arguments[1] == "wpa_cli")
            {
                if (standardInput is not null)
                {
                    Assert(arguments.Count == 4 && arguments[2] == "-i" && arguments[3] == "wlan0", "只向 wlan0 的交互式 wpa_cli 输入 PSK");
                    Assert(standardInput.StartsWith("set_network ", StringComparison.Ordinal) && standardInput.EndsWith("\n", StringComparison.Ordinal), "仅通过标准输入设置派生 PSK");
                    return Ok("OK\n");
                }
                string command = arguments[4];
                if (command == "ping") return Ok("PONG\n");
                if (command == "status")
                {
                    if (SelectedId is int id && Networks.Any(item => item.Id == id))
                    {
                        if (Mode == "authFail" && !_handshakeSeen)
                        {
                            _handshakeSeen = true;
                            return Ok("wpa_state=4WAY_HANDSHAKE\nssid=" + CurrentSsid + "\n");
                        }
                        if (Mode == "authFail") return Ok("wpa_state=DISCONNECTED\n");
                        if (Mode == "otherSsid") return Ok("wpa_state=COMPLETED\nssid=Other\n");
                    }
                    return Ok("wpa_state=" + State + "\n" + (State == "COMPLETED" ? "ssid=" + CurrentSsid + "\n" : ""));
                }
                if (command == "list_networks")
                {
                    var text = new StringBuilder("network id / ssid / bssid / flags\n");
                    foreach (FakeNetwork item in Networks)
                        text.Append(item.Id).Append('\t').Append(item.Ssid).Append("\tany\t[CURRENT]").Append(item.Disabled ? " [DISABLED]" : "").Append('\n');
                    return Ok(text.ToString());
                }
                if (command == "scan") return Ok("OK\n");
                if (command == "scan_results")
                {
                    var text = new StringBuilder("bssid / frequency / signal level / flags / ssid\n");
                    for (int i = 0; i < Scan.Count; i++)
                    {
                        ScanRow row = Scan[i];
                        string bssid = "02:00:00:00:00:" + i.ToString("X2");
                        text.Append(bssid).Append('\t').Append("5180").Append('\t').Append(row.Dbm).Append('\t').Append(row.Flags).Append('\t').Append(row.Ssid).Append('\n');
                    }
                    return Ok(text.ToString());
                }
                if (command == "add_network")
                {
                    Events.Add("add");
                    int id = NextId++;
                    Networks.Add(new FakeNetwork { Id = id, Ssid = "" });
                    _pendingId = id;
                    return Ok(id + "\n");
                }
                if (command == "set_network")
                {
                    Assert(int.TryParse(arguments[5], out int id), "set_network id");
                    if (arguments[6] == "ssid")
                    {
                        Assert(_pendingId == id, "只设置本次新建的网络");
                        Networks.Find(item => item.Id == id)!.Ssid = Encoding.UTF8.GetString(Convert.FromHexString(arguments[7]));
                    }
                    return Ok("OK\n");
                }
                if (command == "enable_network")
                {
                    int id = int.Parse(arguments[5]);
                    FakeNetwork item = Networks.Find(net => net.Id == id) ?? throw new Exception("enable missing network");
                    item.Disabled = false;
                    Events.Add("enable:" + id);
                    return Ok("OK\n");
                }
                if (command == "disable_network")
                {
                    int id = int.Parse(arguments[5]);
                    Networks.Find(net => net.Id == id)!.Disabled = true;
                    Events.Add("disable:" + id);
                    return Ok("OK\n");
                }
                if (command == "select_network")
                {
                    int id = int.Parse(arguments[5]);
                    FakeNetwork target = Networks.Find(net => net.Id == id) ?? throw new Exception("select missing network");
                    SelectedId = id;
                    CurrentSsid = target.Ssid;
                    Events.Add("select:" + id);
                    _handshakeSeen = false;
                    State = Mode is "authFail" or "otherSsid" ? "DISCONNECTED" : "COMPLETED";
                    return Ok("OK\n");
                }
                if (command == "save_config")
                {
                    Events.Add("save");
                    if (Mode == "saveFail") return Ok("FAIL\n");
                    SaveOk++;
                    return Ok("OK\n");
                }
                if (command == "remove_network")
                {
                    int id = int.Parse(arguments[5]);
                    Networks.RemoveAll(item => item.Id == id);
                    if (SelectedId == id)
                    {
                        SelectedId = null;
                        State = "DISCONNECTED";
                        CurrentSsid = "";
                    }
                    Events.Add("remove:" + id);
                    return Ok("OK\n");
                }
                if (command == "reassociate")
                {
                    Events.Add("reassociate");
                    return Ok("OK\n");
                }
            }
            throw new Exception("未模拟的命令：" + string.Join(' ', arguments));
        }

        private static AdbWifiCommandResult Ok(string output) => new(0, output, "");
    }

    private static AdbWifi NewWifi(FakeWifiTransport fake, bool reachable = true)
        => new("unused-adb", transport: fake, portProbe: (_, _, _) => Task.FromResult(reachable), connectTimeoutMs: 35, dhcpTimeoutMs: 20, pollMs: 2);

    private static string ThrowsWifi(Action action)
    {
        try { action(); }
        catch (WifiOperationException ex) { return ex.Code; }
        throw new Exception("预期 Wi-Fi 操作失败");
    }

    public static void RunAll(Action<string, Action> run)
    {
        Console.WriteLine();
        Console.WriteLine("== RK USB 引导 Wi-Fi ==");

        run("Wi-Fi：解析 STA/状态/扫描结果，区分个人、企业和 WEP 网络及 SSH 监听", () =>
        {
            Assert(AdbWifi.ParseManagedInterface("phy#0\nInterface wlan1\n\ttype AP\nInterface wlan0\n\ttype managed\n") == "wlan0", "只选择 managed STA，不碰 AP 热点");
            Assert(AdbWifi.ParseManagedInterface("phy#0\nInterface wlan1\n\ttype AP\n") is null, "无 STA 返回空");
            WifiStatusInfo status = AdbWifi.ParseStatus("wpa_state=COMPLETED\r\nssid=My Office 5G\r\nip_address=192.168.50.7\r\n");
            Assert(status.State == "COMPLETED" && status.Ssid == "My Office 5G", "解析 SSID 内空格");
            string scan = "Selected interface 'wlan0'\nbssid / frequency / signal level / flags / ssid\n" +
                          "aa:bb:cc:dd:ee:01\t2412\t-42\t[WPA2-PSK-CCMP][ESS]\tOffice 2.4\n" +
                          "aa:bb:cc:dd:ee:02\t5180\t-51\t[WPA2-PSK+SAE-CCMP][ESS]\tOffice 5G\n" +
                          "aa:bb:cc:dd:ee:03\t5180\t-50\t[SAE-CCMP][ESS]\tWPA3 Only\n" +
                          "aa:bb:cc:dd:ee:04\t2412\t-70\t[WEP][ESS]\tOld\n" +
                          "aa:bb:cc:dd:ee:05\t2412\t-60\t[WPA-EAP-CCMP][ESS]\tCorp\n" +
                          "aa:bb:cc:dd:ee:06\t2412\t-40\t[ESS]\tOpen\n" +
                          "aa:bb:cc:dd:ee:07\t2412\t-45\t[WPA-PSK-TKIP][ESS]\t\t\n";
            List<WifiScanNetwork> rows = AdbWifi.ParseScanResults(scan);
            Assert(rows.Count >= 6 && rows.First().Ssid == "Office 2.4" && rows.First().Dbm == -42 && rows.First().Supported, "解析制表符扫描结果");
            Assert(rows.Single(x => x.Ssid == "Office 5G").Supported && rows.Single(x => x.Ssid == "Office 5G").Security == "WPA2/WPA3", "WPA2/WPA3 混合可由 PSK 连接");
            Assert(!rows.Single(x => x.Ssid == "WPA3 Only").Supported && !rows.Single(x => x.Ssid == "Old").Supported &&
                   !rows.Single(x => x.Ssid == "Corp").Supported && !rows.Single(x => x.Ssid == "Open").Supported, "SAE-only/WEP/企业/开放均不冒充个人 WPA2");
            Assert(AdbWifi.IsSshListening(new AdbWifiCommandResult(0, "sl local_address rem_address st\n0: 00000000:0016 00000000:0000 0A x\n", "")), "识别 0A 状态的 22 监听");
            Assert(!AdbWifi.IsSshListening(new AdbWifiCommandResult(0, "0: 00000000:0016 00000000:0000 01 x\n", "")), "非 LISTEN 不算 SSH 可用");
            Assert(AdbWifi.ParseIpv4("2: wlan0 inet 10.1.2.3/24 brd 10.1.2.255 scope global wlan0") == "10.1.2.3", "只取 IPv4 地址");
            Assert(AdbWifi.DerivePskHex("password", "IEEE") == "f42c6fc52df0ebef9ebb4b90b38a5f902e83fe1b135a70e23aed762e9710a12e", "WPA2 PBKDF2 标准向量");
            Assert(ThrowsWifi(() => AdbWifi.ValidatePassphrase("short")) == "WIFI_PASSWORD_INVALID" &&
                   ThrowsWifi(() => AdbWifi.ValidatePassphrase("密码密码密码")) == "WIFI_PASSWORD_INVALID", "拒绝过短和非 ASCII 口令");
        });

        run("Wi-Fi：只读扫描走 wlan0，不返回密码，SSH 可达性是独立于 IP 的探测结果", () =>
        {
            var fake = new FakeWifiTransport();
            WifiSnapshot snapshot = NewWifi(fake).Probe("RK-FAKE-01");
            Assert(snapshot.iface == "wlan0" && snapshot.state == "DISCONNECTED" && snapshot.networks.Count == 3 && snapshot.ipv4 == "", "探测不应修改状态");
            Assert(snapshot.networks.Count(x => x.supported) == 2 && snapshot.networks.All(x => x.connected == false), "仅两个个人网络可选");
            Assert(snapshot.sshListening && !snapshot.sshReachable, "无 IPv4 时不探测或者声称可达");
            Assert(!fake.Events.Any(x => x.StartsWith("enable", StringComparison.Ordinal) || x.StartsWith("select", StringComparison.Ordinal) ||
                                         x.StartsWith("save", StringComparison.Ordinal) || x.StartsWith("dhcp", StringComparison.Ordinal)), "只读探测不得写无线或 DHCP 状态");
        });

        run("Wi-Fi：新 WPA2 网络用派生密钥经 stdin 配置，成功后保存、DHCP 并恢复其他配置", () =>
        {
            var fake = new FakeWifiTransport();
            var logs = new List<string>();
            var wifi = new AdbWifi("unused-adb", logs.Add, fake, (_, _, _) => Task.FromResult(true), 60, 20, 2);
            WifiSnapshot result = wifi.Connect("RK-FAKE-01", Target, Password);
            Assert(result.changed && result.ok && result.ssid == Target && result.ipv4 == "192.168.50.20" && result.sshReachable, "成功后返回 IP 和 SSH 可用性");
            FakeNetwork added = fake.Networks.Single(x => x.Ssid == Target);
            Assert(added.Id == 1 && !added.Disabled && fake.Networks.Single(x => x.Id == 0).Ssid == "Guest" && !fake.Networks.Single(x => x.Id == 0).Disabled, "新网络保存，原有已启用网络恢复启用");
            string psk = AdbWifi.DerivePskHex(Password, Target);
            Assert(fake.Inputs.Count == 1 && fake.Inputs[0] == $"set_network {added.Id} psk {psk}\n", "PSK 仅通过 stdin 设置");
            Assert(fake.Calls.All(c => !c.Any(a => a.Contains(Password, StringComparison.Ordinal) || a.Contains(psk, StringComparison.Ordinal) || a.Contains("psk", StringComparison.Ordinal))), "命令行参数不得含原始密码、PSK 或 psk 子命令");
            Assert(logs.Count > 0 && logs.All(line => !line.Contains(Password, StringComparison.Ordinal) && !line.Contains(psk, StringComparison.Ordinal)), "日志不得含原始密码或派生 PSK");
            int select = fake.Events.IndexOf("select:1"), enableOld = fake.Events.IndexOf("enable:0"), save = fake.Events.IndexOf("save"), dhcp = fake.Events.IndexOf("dhcp-start");
            Assert(select >= 0 && select < enableOld && enableOld < save && save < dhcp, "先连接，再恢复旧网络启用，保存后启动 DHCP");
            Assert(fake.Events.Count(e => e == "enable:0") == 1, "只恢复一次原已启用网络");
            Assert(fake.SaveOk == 1 || fake.Events.Count(e => e == "save") == 1, "只保存一次");
        });

        run("Wi-Fi：已保存网络免密连接，不新增或保存其他配置，切换后恢复原网络启用", () =>
        {
            var fake = new FakeWifiTransport();
            fake.Networks.Add(new FakeNetwork { Id = 1, Ssid = Target });
            fake.State = "COMPLETED";
            fake.CurrentSsid = "Guest";
            fake.SelectedId = 0;
            fake.Ipv4 = "192.168.1.5";
            WifiSnapshot result = NewWifi(fake).Connect("RK-FAKE-01", Target, "");
            Assert(result.changed && result.ssid == Target, "复用已保存网络成功");
            Assert(result.ipv4 == "192.168.50.20" && fake.Events.Contains("dhcp-stop") && fake.Events.Contains("dhcp-start"), "切换已保存网络会释放旧租约并获取新网络地址");
            Assert(fake.Events.IndexOf("dhcp-stop") < fake.Events.IndexOf("dhcp-start") && fake.Ipv4 == "192.168.50.20", "不把 Guest 的旧 IP 当作新网络 DHCP 成功");
            Assert(fake.Networks.Count == 2 && fake.Networks.All(x => !x.Disabled) && fake.Networks.Single(x => x.Id == 1).Ssid == Target, "未新增配置且恢复 Guest");
            Assert(fake.Inputs.Count == 0 && fake.SaveOk == 0 && !fake.Events.Contains("add") && !fake.Events.Contains("save"), "已保存且原先启用的网络无需写 PSK 或保存配置");
            Assert(fake.Events.Contains("select:1") && fake.Events.Contains("enable:0"), "选择目标后恢复原先启用的网络");
            Assert(fake.Events.LastIndexOf("enable:0") > fake.Events.IndexOf("select:1"), "恢复操作发生在选择目标之后");
        });

        run("Wi-Fi：错误密码失败并回滚新增网络，恢复原启用状态", () =>
        {
            var fake = new FakeWifiTransport();
            fake.Mode = "authFail";
            string code = ThrowsWifi(() => NewWifi(fake).Connect("RK-FAKE-01", Target, Password));
            Assert(code == "WIFI_AUTH_FAILED", "握手失败应为可理解的认证错误");
            Assert(fake.Networks.Count == 1 && fake.Networks[0].Ssid == "Guest" && !fake.Networks[0].Disabled, "删除本次新增网络并恢复 Guest 启用");
            Assert(fake.Events.Contains("remove:1") && fake.Ipv4 == "" && !fake.Events.Contains("dhcp-start"), "失败不启动 DHCP，不留下新配置");
            Assert(fake.Events.LastIndexOf("remove:1") < fake.Events.LastIndexOf("save"), "恢复启用后才保存回滚状态");
        });

        run("Wi-Fi：DHCP 失败释放本次租约、删除已保存的新网络并恢复旧配置", () =>
        {
            var fake = new FakeWifiTransport();
            fake.Mode = "dhcpFail";
            string code = ThrowsWifi(() => NewWifi(fake).Connect("RK-FAKE-01", Target, Password));
            Assert(code == "WIFI_DHCP_FAILED", "无 IPv4 报告 DHCP 失败");
            Assert(fake.Networks.Count == 1 && fake.Networks[0].Ssid == "Guest" && !fake.Networks[0].Disabled, "删除失败的新网络并恢复 Guest");
            Assert(fake.Ipv4 == "" && fake.Events.Contains("dhcp-start") && fake.Events.Contains("dhcp-stop") && fake.Events.Count(x => x == "save") == 2, "释放 DHCP 并再次保存回滚后的配置");
            Assert(fake.Events.IndexOf("dhcp-stop") < fake.Events.IndexOf("remove:1") && fake.Events.LastIndexOf("enable:0") < fake.Events.LastIndexOf("save"), "先释放并恢复再保存");
        });

        run("Wi-Fi：保存失败撤回内存中的新网络，不留下未保存配置", () =>
        {
            var fake = new FakeWifiTransport();
            fake.Mode = "saveFail";
            string code = ThrowsWifi(() => NewWifi(fake).Connect("RK-FAKE-01", Target, Password));
            Assert(code == "WIFI_SAVE_FAILED", "保存失败为明确错误");
            Assert(fake.Networks.Count == 1 && fake.Networks[0].Ssid == "Guest" && !fake.Networks[0].Disabled, "移除临时网络并恢复原启用状态");
            Assert(fake.Ipv4 == "" && !fake.Events.Contains("dhcp-start") && fake.SaveOk == 0, "保存失败后不启动 DHCP");
        });

        run("Wi-Fi：拒绝弱口令、不支持的加密、缺失密码或已保存网络夹带新密码，无写入", () =>
        {
            var fake = new FakeWifiTransport();
            Assert(ThrowsWifi(() => NewWifi(fake).Connect("RK-FAKE-01", Target, "short")) == "WIFI_PASSWORD_INVALID", "拒绝短密码");
            Assert(ThrowsWifi(() => NewWifi(fake).Connect("RK-FAKE-01", Target, "")) == "WIFI_PASSWORD_REQUIRED", "新网络要求密码");
            Assert(ThrowsWifi(() => NewWifi(fake).Connect("RK-FAKE-01", "WPA3 Only", Password)) == "WIFI_UNSUPPORTED_SECURITY", "拒绝 WPA3-only");
            fake.Networks.Add(new FakeNetwork { Id = 1, Ssid = Target });
            Assert(ThrowsWifi(() => NewWifi(fake).Connect("RK-FAKE-01", Target, Password)) == "WIFI_PROFILE_EXISTS", "已保存网络不允许悄悄覆盖密码");
            Assert(!fake.Events.Any(x => x.StartsWith("add", StringComparison.Ordinal) || x.StartsWith("select", StringComparison.Ordinal) ||
                                         x.StartsWith("save", StringComparison.Ordinal) || x.StartsWith("enable", StringComparison.Ordinal)), "所有校验失败都无配置变更");
        });

        run("Wi-Fi API：仅 ADB 记录可用，令牌/来源校验沿用全局，响应和日志不回显密码", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "rh-wifi-api-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var fake = new FakeWifiTransport();
            var wifi = NewWifi(fake);
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing.json"), adbWifi: wifi);
            ApiResponse added = backend.Handle("POST", "/api/records", Backend.ApiHost, null, Token, "{\"kind\":\"adb-vnc\",\"host\":\"RK-FAKE-01\",\"alias\":\"RK Wi-Fi\"}");
            Assert(added.Status == 201, added.Body);
            string id = JsonDocument.Parse(added.Body).RootElement.GetProperty("record").GetProperty("id").GetString()!;
            Assert(backend.Handle("POST", "/api/records/" + id + "/wifi-probe", Backend.ApiHost, null, "wrong", "{}").Status == 401, "拒绝错误令牌");
            Assert(backend.Handle("POST", "/api/records/" + id + "/wifi-probe", "evil.invalid", null, Token, "{}").Status == 403, "拒绝错误 Host");
            ApiResponse probe = backend.Handle("POST", "/api/records/" + id + "/wifi-probe", Backend.ApiHost, null, Token, "{}");
            Assert(probe.Status == 200 && !probe.Body.Contains(Password, StringComparison.Ordinal), "探测成功响应不回显密码");
            ApiResponse connected = backend.Handle("POST", "/api/records/" + id + "/wifi-connect", Backend.ApiHost, null, Token,
                "{\"ssid\":\"" + Target + "\",\"password\":\"" + Password.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"}");
            Assert(connected.Status == 200, connected.Body);
            Assert(!connected.Body.Contains(Password, StringComparison.Ordinal) && !File.ReadAllText(backend.LogPath).Contains(Password, StringComparison.Ordinal), "API 响应与日志不泄露原始密码");
            Assert(!File.Exists(Path.Combine(dir, "records.json")) || !File.ReadAllText(Path.Combine(dir, "records.json")).Contains(Password, StringComparison.Ordinal), "Wi-Fi 密码不写入连接记录文件");
            ApiResponse wrongKind = backend.Handle("POST", "/api/records/r-rdp/wifi-probe", Backend.ApiHost, null, Token, "{}");
            Assert(wrongKind.Status == 404, "不存在记录返回 404");
            ApiResponse rdpAdded = backend.Handle("POST", "/api/records", Backend.ApiHost, null, Token,
                "{\"host\":\"192.0.2.50\",\"alias\":\"仅远程桌面\",\"username\":\"orbbec\",\"password\":\"ExamplePass1!\",\"autoPrepare\":false}");
            Assert(rdpAdded.Status == 201, rdpAdded.Body);
            string rdpId = JsonDocument.Parse(rdpAdded.Body).RootElement.GetProperty("record").GetProperty("id").GetString()!;
            ApiResponse rdp = backend.Handle("POST", "/api/records/" + rdpId + "/wifi-probe", Backend.ApiHost, null, Token, "{}");
            Assert(rdp.Status == 409 && JsonDocument.Parse(rdp.Body).RootElement.GetProperty("error").GetProperty("code").GetString() == "WIFI_ADB_ONLY", "RDP 记录不应走 Wi-Fi ADB 接口");
        });
    }
}
