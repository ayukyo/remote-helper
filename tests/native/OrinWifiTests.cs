using System.Text.Json;
using RemoteHelper;

/// <summary>Orin 经 NVIDIA USB SSH 配置 Wi‑Fi 的领域与 API 契约；全部使用内存传输。</summary>
internal static class OrinWifiTests
{
    private const string Token = "orin-wifi-test-token";
    private const string Target = "Lab:Board 5G";
    private const string LoginPassword = "UsbLogin#123";
    private const string WifiPassword = "Correct Honey 123";
    private const string TcpListening =
        "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n" +
        "   0: 00000000:0016 00000000:0000 0A 00000000:00000000 00:00000000 00000000     0        0 12345 1\n";

    private static void Assert(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace(":", "\\:");

    private sealed class FakeOrinTransport : IOrinWifiTransport
    {
        public string State = "disconnected";
        public string Ssid = "";
        public string Ip = "";
        public bool Listening = true;
        public string? FailCode;
        public bool RestoreFails;
        public bool NoIpAfterConnect;
        public bool NoAssociationAfterConnect;
        public bool SavedActivationFails;
        public readonly HashSet<string> Unsaved = new(StringComparer.Ordinal);
        public readonly List<(string Ssid, int Quality, string Security)> Networks = new()
        {
            ("Home", 72, "WPA2"),
            (Target, 93, "WPA2"),
            ("Guest", 55, "WPA-PSK"),
            ("WPA3 Only", 98, "SAE"),
            ("Office 6E", 90, "WPA2 WPA3"),
        };
        public readonly List<string> Events = new();
        public string LastUsername = "";
        public string LastPassword = "";
        public string LastSsid = "";
        public string LastPassphrase = "";

        public OrinWifiRemote Read(string username, string password)
        {
            Events.Add("read");
            LastUsername = username;
            LastPassword = password;
            bool connected = State == "connected" && Ssid.Length > 0;
            string devices = "eth0:ethernet:connected:Wired\n" +
                "wlan0:wifi:" + (connected ? "connected:" + Escape(Ssid) : "disconnected:") + "\n";
            var wifi = new System.Text.StringBuilder();
            foreach (var network in Networks)
            {
                bool here = connected && network.Ssid == Ssid;
                wifi.Append(here ? "*" : " ").Append(':').Append(Escape(network.Ssid)).Append(':')
                    .Append(network.Quality).Append(':').Append(network.Security).Append('\n');
            }
            var connections = new System.Text.StringBuilder();
            foreach (string name in Networks.Select(n => n.Ssid).Distinct())
            {
                if (Unsaved.Contains(name)) continue;
                bool active = connected && name == Ssid;
                connections.Append(Escape(name)).Append(":802-11-wireless:").Append(active ? "yes" : "no").Append('\n');
            }
            connections.Append("Wired:802-3-ethernet:yes\n");
            string ipv4 = Ip.Length == 0 ? "" : "2: wlan0    inet " + Ip + "/24 brd 192.168.50.255 scope global wlan0\n";
            return new OrinWifiRemote(
                new AdbWifiCommandResult(0, devices, ""),
                new AdbWifiCommandResult(0, wifi.ToString(), ""),
                new AdbWifiCommandResult(0, connections.ToString(), ""),
                new AdbWifiCommandResult(0, ipv4, ""),
                new AdbWifiCommandResult(0, Listening ? TcpListening : "header\n0: 00000000:0016 00000000:0000 01 x\n", ""));
        }

        public void ConnectNetwork(string username, string password, string ssid, string passphrase)
        {
            Events.Add("connect:" + ssid);
            LastUsername = username;
            LastPassword = password;
            LastSsid = ssid;
            LastPassphrase = passphrase;
            if (FailCode is not null) throw new WifiOperationException(FailCode, "模拟配网失败。", 502);
            if (NoAssociationAfterConnect)
            {
                State = "disconnected";
                Ssid = "";
                Ip = "";
                return;
            }
            State = "connected";
            Ssid = ssid;
            Ip = NoIpAfterConnect ? "" : "192.168.50.88";
        }

        public void RestoreNetwork(string username, string password, string profile)
        {
            Events.Add("restore:" + profile);
            LastUsername = username;
            LastPassword = password;
            if (RestoreFails) throw new WifiOperationException("ORIN_WIFI_RESTORE_FAILED", "模拟恢复失败。", 502);
            State = "connected";
            Ssid = profile;
            Ip = "192.168.50.77";
        }

        public void ConnectSavedNetwork(string username, string password, string profile)
        {
            Events.Add("activate-saved:" + profile);
            LastUsername = username;
            LastPassword = password;
            if (SavedActivationFails)
            {
                State = "disconnected";
                Ssid = "";
                Ip = "";
                throw new WifiOperationException("ORIN_WIFI_FAILED", "模拟已保存网络连接失败。", 502);
            }
            State = "connected";
            Ssid = profile;
            Ip = "192.168.50.88";
        }
    }

    private static OrinWifi NewWifi(FakeOrinTransport fake, List<string>? logs = null, bool reachable = true, int timeoutMs = 35)
        => new(fake, logs is null ? null : logs.Add, (_, _, _) => Task.FromResult(reachable), timeoutMs, 2);

    private static WifiOperationException Fails(Action action)
    {
        try { action(); }
        catch (WifiOperationException ex) { return ex; }
        throw new Exception("预期 Orin Wi‑Fi 操作失败");
    }

    private static string ErrorCode(ApiResponse response)
        => JsonDocument.Parse(response.Body).RootElement.GetProperty("error").GetProperty("code").GetString() ?? "";

    public static void RunAll(Action<string, Action> run)
    {
        Console.WriteLine();
        Console.WriteLine("== Orin USB SSH 引导 Wi-Fi ==");

        run("Orin Wi‑Fi：解析 terse 转义、STA 选择、信号质量、保存配置与加密方式", () =>
        {
            List<string[]> terse = OrinWifi.ParseTerse("wlan0:wifi:connected:Lab\\:Board\r\n\r\nA\\:B:C\\\\D:tail\n");
            Assert(terse.Count == 2 && terse[0][3] == "Lab:Board", "反转义冒号并忽略 CRLF 与空行");
            Assert(terse[1].Length == 3 && terse[1][0] == "A:B" && terse[1][1] == "C\\D", "反转义反斜杠后正确分列");
            OrinWifiStatus status = OrinWifi.ParseStatus("eth0:ethernet:connected:Wired\nwlan0:wifi:connected:Lab\\:Board\n");
            Assert(status.Iface == "wlan0" && status.State == "connected" && status.ActiveConnection == "Lab:Board", "只选 Wi‑Fi STA，不把有线网卡当无线");
            Assert(OrinWifi.ParseStatus("eth0:ethernet:connected:Wired\nwlan0:wifi:disconnected:\n").State == "disconnected", "保留未连接状态");
            Assert(Fails(() => OrinWifi.ParseStatus("eth0:ethernet:connected:Wired\nbad iface:wifi:connected:X")).Code == "ORIN_WIFI_UNSUPPORTED", "无可管理 STA 明确拒绝");
            var connections = OrinWifi.ParseConnections("Office\\ 5G:802-11-wireless:yes\nGuest:802-11-wireless:no\nWired:802-3-ethernet:yes\n");
            Assert(connections.Count == 3 && connections[0].Active && connections[0].Type == "802-11-wireless" && !connections[1].Active, "识别活动与已保存的连接");
            string scan = "*:Office 5G:93:WPA2\n" +
                          " :Office 5G:72:WPA2\n" +
                          " :Guest:55:WPA-PSK\n" +
                          " :Mixed:50:WPA-PSK WPA2-PSK\n" +
                          " :WPA3 Only:98:SAE\n" +
                          " :WPA2/WPA3:90:WPA2 SAE\n" +
                          " :Old:80:WEP\n" +
                          " :Corp:85:WPA-EAP WPA2-802.1X\n" +
                          " :Open:88:\n" +
                          " :BadQuality:101:WPA2\n";
            var view = new OrinWifiStatus("wlan0", "connected", "Office 5G");
            List<WifiNetwork> networks = OrinWifi.ParseNetworks(scan, view, connections);
            WifiNetwork office = networks.Single(n => n.ssid == "Office 5G");
            Assert(office.dbm == -54 && office.signal == 93 && office.saved && office.connected, "SIGNAL=93 保留质量并按近似 -54 dBm 排序文案");
            Assert(networks.Count == 8 && networks.First().connected && office.dbm > networks.Single(n => n.ssid == "Mixed").dbm, "同 SSID 取最强，当前连接优先且忽略越界质量");
            Assert(networks.Single(n => n.ssid == "Guest").supported && networks.Single(n => n.ssid == "Guest").security == "WPA", "WPA 个人网络可选");
            Assert(networks.Single(n => n.ssid == "Mixed").supported && networks.Single(n => n.ssid == "Mixed").security == "WPA2", "WPA/WPA2 混合归为 WPA2");
            Assert(networks.Single(n => n.ssid == "WPA2/WPA3").supported && networks.Single(n => n.ssid == "WPA2/WPA3").security == "WPA2/WPA3", "WPA2/WPA3 过渡模式可选");
            Assert(!networks.Single(n => n.ssid == "WPA3 Only").supported && !networks.Single(n => n.ssid == "Old").supported &&
                   !networks.Single(n => n.ssid == "Corp").supported && !networks.Single(n => n.ssid == "Open").supported, "SAE-only、WEP、企业、开放网络不冒充支持");
            Assert(OrinWifi.ParseIpv4("1: eth0 inet 10.0.0.8/24 brd x\n2: wlan0 inet 192.168.50.88/24 brd x\n", "wlan0") == "192.168.50.88", "只取 Wi‑Fi 接口 IPv4");
            Assert(OrinWifi.ParseIpv4("2: wlan0 inet 169.254.1.2/24 brd x\n", "wlan0") == "", "链路本地地址不当作 DHCP 成功");
            Assert(OrinWifi.ParseIpv4("2: wlan0 inet 999.1.1.1/24 brd x\n", "wlan0") == "", "拒绝不是 IPv4 的字段");
        });

        run("Orin Wi‑Fi：只读探测使用 USB 登录凭据，SSH 可达性独立于 IP", () =>
        {
            var fake = new FakeOrinTransport { State = "connected", Ssid = "Office 6E", Ip = "192.168.50.66" };
            var logs = new List<string>();
            WifiSnapshot connected = NewWifi(fake, logs).Probe("orbbec", LoginPassword);
            Assert(fake.LastUsername == "orbbec" && fake.LastPassword == LoginPassword, "复用已保存的登录凭据走传输边界");
            Assert(connected.ok && connected.changed == false && connected.iface == "wlan0" && connected.state == "COMPLETED" &&
                   connected.ssid == "Office 6E" && connected.ipv4 == "192.168.50.66", "返回当前 Wi‑Fi 状态与 IP");
            Assert(connected.sshListening && connected.sshReachable, "有 IP 且监听、可达时报告 SSH 可用");
            Assert(connected.networks.Count == 5 && connected.networks.Count(n => n.supported) == 4, "探测响应保留网络列表且标记可用加密方式");
            Assert(fake.Events.SequenceEqual(new[] { "read" }), "只读探测不得配置网络或恢复连接");
            Assert(logs.All(line => !line.Contains(LoginPassword, StringComparison.Ordinal)), "日志不得出现 USB 登录密码");

            fake.Listening = false;
            WifiSnapshot noListener = NewWifi(fake, reachable: true).Probe("orbbec", LoginPassword);
            Assert(!noListener.sshListening && !noListener.sshReachable, "未监听 22 时不声称 Wi‑Fi SSH 可达");

            OrinWifiRemote bad = new(new AdbWifiCommandResult(1, "", "nmcli missing"),
                new AdbWifiCommandResult(1, "", ""), new AdbWifiCommandResult(1, "", ""),
                new AdbWifiCommandResult(1, "", ""), new AdbWifiCommandResult(1, "", ""));
            Assert(Fails(() => OrinWifi.ParseRemote(bad)).Code == "ORIN_WIFI_UNSUPPORTED", "没有 nmcli 时返回明确不支持");
        });

        run("Orin Wi‑Fi：加入个人网络后等待 IP，完成时不保存本机口令", () =>
        {
            var fake = new FakeOrinTransport();
            var logs = new List<string>();
            WifiSnapshot result = NewWifi(fake, logs).Connect("orbbec", LoginPassword, Target, WifiPassword);
            Assert(result.changed && result.ok && result.ssid == Target && result.ipv4 == "192.168.50.88" &&
                   result.state == "COMPLETED" && result.sshListening && result.sshReachable, "成功后返回目标 SSID、DHCP 地址与 SSH 可达性");
            Assert(fake.LastUsername == "orbbec" && fake.LastPassword == LoginPassword, "只透传调用方提供的已保存登录凭据");
            Assert(fake.LastSsid == Target && fake.LastPassphrase == WifiPassword, "原始 Wi‑Fi 口令只交给传输边界");
            Assert(fake.Events.Count(e => e == "read") >= 2 && fake.Events.Single(e => e.StartsWith("connect:", StringComparison.Ordinal)) == "connect:" + Target &&
                   !fake.Events.Any(e => e.StartsWith("restore:", StringComparison.Ordinal)), "先读取并幂等检查，连接成功不触发恢复");
            Assert(logs.Count > 0 && logs.All(line => !line.Contains(WifiPassword, StringComparison.Ordinal) &&
                   !line.Contains(LoginPassword, StringComparison.Ordinal)), "操作日志不回显登录密码或 Wi‑Fi 口令");
        });

        run("Orin Wi‑Fi：已连接目标网络幂等成功，无地址时不重复写入", () =>
        {
            var fake = new FakeOrinTransport { State = "connected", Ssid = Target, Ip = "192.168.50.66" };
            WifiSnapshot same = NewWifi(fake).Connect("orbbec", LoginPassword, Target, "");
            Assert(!same.changed && same.ssid == Target && same.ipv4 == "192.168.50.66", "同网络同地址直接返回当前状态");
            Assert(fake.Events.SequenceEqual(new[] { "read" }), "幂等成功不重配网络");
            var noIp = new FakeOrinTransport { State = "connected", Ssid = Target, Ip = "" };
            WifiOperationException ex = Fails(() => NewWifi(noIp).Connect("orbbec", LoginPassword, Target, WifiPassword));
            Assert(ex.Code == "ORIN_WIFI_DHCP_FAILED" && ex.Status == 502 && noIp.Events.SequenceEqual(new[] { "read" }), "已关联但无 IP 明确报 DHCP，不能假成功或重配");
        });

        run("Orin Wi‑Fi：已保存网络免重输口令，失败尝试恢复原网络", () =>
        {
            var saved = new FakeOrinTransport();
            WifiSnapshot direct = NewWifi(saved).Connect("orbbec", LoginPassword, Target, "");
            Assert(direct.changed && direct.ssid == Target && direct.ipv4 == "192.168.50.88", "已保存网络无需口令即可连接并等待地址");
            Assert(saved.Events.Contains("activate-saved:" + Target) &&
                   !saved.Events.Any(e => e.StartsWith("connect:", StringComparison.Ordinal)), "改走激活已保存配置，不要求或重写口令");
            Assert(saved.LastPassphrase == "" && saved.LastPassword == LoginPassword, "只使用已保存的 USB 登录凭据");

            var savedFailure = new FakeOrinTransport
            {
                State = "connected", Ssid = "Home", Ip = "192.168.50.77", SavedActivationFails = true,
            };
            WifiOperationException ex = Fails(() => NewWifi(savedFailure).Connect("orbbec", LoginPassword, Target, ""));
            Assert(ex.Code == "ORIN_WIFI_FAILED" && ex.Message.EndsWith("已尝试恢复原网络。", StringComparison.Ordinal), "保存配置激活失败保留原因并尝试恢复");
            Assert(savedFailure.Events.Contains("activate-saved:" + Target) && savedFailure.Events.Last() == "restore:Home" &&
                   savedFailure.Ssid == "Home", "激活已保存网络失败后恢复先前活动配置");

            var unsaved = new FakeOrinTransport();
            unsaved.Unsaved.Add("Guest");
            WifiOperationException missing = Fails(() => NewWifi(unsaved).Connect("orbbec", LoginPassword, "Guest", ""));
            Assert(missing.Code == "ORIN_WIFI_PASSWORD_INVALID" && missing.Status == 400 &&
                   unsaved.Events.SequenceEqual(new[] { "read" }), "未保存网络仍必须提供口令且不写入");
        });

        run("Orin Wi‑Fi：缺失网络、不支持的加密或无效输入均不写入", () =>
        {
            var fake = new FakeOrinTransport();
            Assert(Fails(() => NewWifi(fake).Connect("orbbec", LoginPassword, "Hidden LAN", WifiPassword)).Code == "ORIN_WIFI_INVALID_NETWORK", "未扫描到的网络拒绝");
            Assert(Fails(() => NewWifi(fake).Connect("orbbec", LoginPassword, "WPA3 Only", WifiPassword)).Code == "ORIN_WIFI_UNSUPPORTED_SECURITY", "不支持的安全模式拒绝");
            Assert(Fails(() => NewWifi(fake).Connect("orbbec", LoginPassword, Target, "short")).Code == "ORIN_WIFI_PASSWORD_INVALID", "过短口令拒绝");
            Assert(Fails(() => NewWifi(fake).Connect("orbbec", LoginPassword, Target, "密码密码密码")).Code == "ORIN_WIFI_PASSWORD_INVALID", "非 ASCII 口令拒绝");
            Assert(Fails(() => NewWifi(fake).Connect("orbbec", LoginPassword, "", WifiPassword)).Code == "ORIN_WIFI_INVALID_SSID", "空 SSID 拒绝");
            Assert(!fake.Events.Any(e => e.StartsWith("connect:", StringComparison.Ordinal) || e.StartsWith("restore:", StringComparison.Ordinal)), "全部校验失败均不得写入无线配置");
        });

        run("Orin Wi‑Fi：加入失败、无 DHCP 或未关联时尝试恢复原网络并保留原因", () =>
        {
            var failed = new FakeOrinTransport { State = "connected", Ssid = "Home", Ip = "192.168.50.77", FailCode = "ORIN_WIFI_FAILED" };
            WifiOperationException failedEx = Fails(() => NewWifi(failed).Connect("orbbec", LoginPassword, Target, WifiPassword));
            Assert(failedEx.Code == "ORIN_WIFI_FAILED" && failedEx.Status == 502 && failedEx.Message.EndsWith("已尝试恢复原网络。", StringComparison.Ordinal), "保留加入失败原因并说明恢复动作");
            Assert(failed.Events.Count(e => e == "connect:" + Target) == 1 && failed.Events.Last() == "restore:Home" && failed.State == "connected" && failed.Ssid == "Home", "失败后恢复先去连接");

            var noIp = new FakeOrinTransport { State = "connected", Ssid = "Home", Ip = "192.168.50.77", NoIpAfterConnect = true };
            WifiOperationException dhcpEx = Fails(() => NewWifi(noIp).Connect("orbbec", LoginPassword, Target, WifiPassword));
            Assert(dhcpEx.Code == "ORIN_WIFI_DHCP_FAILED" && dhcpEx.Status == 502 && noIp.Events.Last() == "restore:Home", "关联后无地址报 DHCP 并尝试恢复");

            var timeout = new FakeOrinTransport { State = "connected", Ssid = "Home", Ip = "192.168.50.77", NoAssociationAfterConnect = true };
            WifiOperationException timeoutEx = Fails(() => NewWifi(timeout).Connect("orbbec", LoginPassword, Target, WifiPassword));
            Assert(timeoutEx.Code == "ORIN_WIFI_TIMEOUT" && timeoutEx.Status == 504 && timeout.Events.Last() == "restore:Home", "未关联超时并尝试恢复");
        });

        run("Orin Wi‑Fi：恢复失败或原网络未知时给出准确提示，不掩盖原错误", () =>
        {
            var restoreFail = new FakeOrinTransport { State = "connected", Ssid = "Home", Ip = "192.168.50.77", FailCode = "ORIN_WIFI_FAILED", RestoreFails = true };
            WifiOperationException ex = Fails(() => NewWifi(restoreFail).Connect("orbbec", LoginPassword, Target, WifiPassword));
            Assert(ex.Code == "ORIN_WIFI_FAILED" && ex.Status == 502 && ex.Message.EndsWith("尝试恢复原网络未成功，请在设备上确认网络状态。", StringComparison.Ordinal), "恢复失败明确要求人工确认设备状态");
            Assert(restoreFail.Events.Last() == "restore:Home" && restoreFail.Ssid == "Home", "确实尝试过恢复但不假称成功");

            var noProfile = new FakeOrinTransport { FailCode = "ORIN_WIFI_FAILED" };
            WifiOperationException unknown = Fails(() => NewWifi(noProfile).Connect("orbbec", LoginPassword, Target, WifiPassword));
            Assert(unknown.Code == "ORIN_WIFI_FAILED" && unknown.Message.EndsWith("无法自动恢复原网络，请在设备上确认网络状态。", StringComparison.Ordinal), "原本未连接时不伪造恢复目标");
            Assert(!noProfile.Events.Any(e => e.StartsWith("restore:", StringComparison.Ordinal)), "没有原活动配置时不执行恢复");
        });

        run("Orin Wi‑Fi API：仅已保存凭据的 RDP 记录可用，串行透传且响应/日志不泄露口令", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "rh-orin-wifi-api-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var fake = new FakeOrinTransport();
            var orin = new OrinWifi(fake, portProbe: (_, _, _) => Task.FromResult(true), connectTimeoutMs: 35, pollMs: 2);
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { },
                launcher: _ => 1, credentialCleaner: _ => { }, orinWifi: orin);
            ApiResponse added = backend.Handle("POST", "/api/records", Backend.ApiHost, null, Token,
                JsonSerializer.Serialize(new { host = "192.0.2.55", alias = "Orin USB Wi-Fi", username = "orbbec", password = LoginPassword, autoPrepare = false }));
            Assert(added.Status == 201, added.Body);
            string id = JsonDocument.Parse(added.Body).RootElement.GetProperty("record").GetProperty("id").GetString()!;
            string probePath = "/api/records/" + id + "/orin-wifi-probe";
            string connectPath = "/api/records/" + id + "/orin-wifi-connect";
            Assert(backend.Handle("POST", probePath, Backend.ApiHost, null, "wrong", "{}").Status == 401, "拒绝错误令牌");
            Assert(backend.Handle("POST", probePath, "evil.invalid", null, Token, "{}").Status == 403, "拒绝错误 Host");
            Assert(fake.Events.Count == 0, "认证失败不启动 USB SSH");
            ApiResponse probe = backend.Handle("POST", probePath, Backend.ApiHost, null, Token, "{}");
            Assert(probe.Status == 200 && JsonDocument.Parse(probe.Body).RootElement.GetProperty("changed").GetBoolean() == false &&
                   !probe.Body.Contains(LoginPassword, StringComparison.Ordinal), "探测成功不回显已保存登录密码");
            ApiResponse connected = backend.Handle("POST", connectPath, Backend.ApiHost, null, Token,
                JsonSerializer.Serialize(new { ssid = Target, password = WifiPassword }));
            Assert(connected.Status == 200, connected.Body);
            JsonElement result = JsonDocument.Parse(connected.Body).RootElement;
            Assert(result.GetProperty("changed").GetBoolean() && result.GetProperty("ssid").GetString() == Target &&
                   result.GetProperty("ipv4").GetString() == "192.168.50.88", "API 返回最终状态与地址");
            Assert(fake.LastUsername == "orbbec" && fake.LastPassword == LoginPassword && fake.LastSsid == Target && fake.LastPassphrase == WifiPassword, "后端只复制保存的登录凭据并使用请求 Wi‑Fi 口令");
            string allLogs = File.ReadAllText(backend.LogPath);
            Assert(!connected.Body.Contains(WifiPassword, StringComparison.Ordinal) && !connected.Body.Contains(LoginPassword, StringComparison.Ordinal), "响应不得包含登录或 Wi‑Fi 口令");
            Assert(!allLogs.Contains(WifiPassword, StringComparison.Ordinal) && !allLogs.Contains(LoginPassword, StringComparison.Ordinal), "日志不记录口令");
            Assert(!File.Exists(Path.Combine(dir, "records.json")) || !File.ReadAllText(Path.Combine(dir, "records.json")).Contains(WifiPassword, StringComparison.Ordinal), "Wi‑Fi 口令不落连接文件");

            int before = fake.Events.Count;
            ApiResponse adb = backend.Handle("POST", "/api/records", Backend.ApiHost, null, Token,
                "{\"kind\":\"adb-vnc\",\"host\":\"RK-FAKE-01\",\"alias\":\"RK Board\"}");
            Assert(adb.Status == 201, adb.Body);
            string adbId = JsonDocument.Parse(adb.Body).RootElement.GetProperty("record").GetProperty("id").GetString()!;
            ApiResponse wrongKind = backend.Handle("POST", "/api/records/" + adbId + "/orin-wifi-probe", Backend.ApiHost, null, Token, "{}");
            Assert(wrongKind.Status == 409 && ErrorCode(wrongKind) == "ORIN_WIFI_RDP_ONLY", "只有 RDP 记录可走 NVIDIA USB SSH 配网");
            ApiResponse noPassword = backend.Handle("POST", "/api/records", Backend.ApiHost, null, Token,
                "{\"host\":\"192.0.2.56\",\"alias\":\"No saved login\",\"username\":\"orbbec\",\"autoPrepare\":false}");
            Assert(noPassword.Status == 201, noPassword.Body);
            string noPasswordId = JsonDocument.Parse(noPassword.Body).RootElement.GetProperty("record").GetProperty("id").GetString()!;
            ApiResponse missing = backend.Handle("POST", "/api/records/" + noPasswordId + "/orin-wifi-probe", Backend.ApiHost, null, Token, "{}");
            Assert(missing.Status == 409 && ErrorCode(missing) == "ORIN_WIFI_LOGIN_UNAVAILABLE", "缺少已保存登录密码时明确要求保存");
            Assert(fake.Events.Count == before, "类型或凭据校验失败时不接触传输层");
        });
    }
}
