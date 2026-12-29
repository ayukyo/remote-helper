using System.Text.Json;
using RemoteHelper;

internal static class UsbDiscoveryTests
{
    private static string Dir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "remote-helper-usb-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static JsonElement Body(ApiResponse response)
    {
        try { return JsonDocument.Parse(response.Body).RootElement; }
        catch { throw new Exception("API response is not JSON: status=" + response.Status + " body=" + response.Body); }
    }

    private static ApiResponse Req(Backend backend, string method, string path, string? body = null)
        => backend.Handle(method, path, Backend.ApiHost, null, "native-test-token", body);

    private static JsonElement Candidate(UsbDiscoveryResult result, string id)
        => result.Devices.First(item => item.Id == id) is { } found
            ? JsonDocument.Parse(JsonSerializer.Serialize(found)).RootElement
            : throw new Exception("candidate missing: " + id);

    public static void RunAll(Action<string, Action> run)
    {
        const string adbListing = "* daemon started successfully\nList of devices attached\n" +
            "7998RKUSBGEN\tdevice usb:1-1 product:rk3576_rk3588 model:Rockchip_RK3576 device:rk3576 transport:usb\n" +
            "lockedsn\tunauthorized usb:1-1 transport:usb\n" +
            "offlinesn\toffline usb:1-2 transport:usb\n" +
            "nosudousb\tno permissions (missing udev rules?) usb:1-3 transport:usb\n" +
            "unknownrk\tdevice model:RK3588 usb:1-4 transport:usb\n" +
            "otherusb\tdevice model:GenericAndroid usb:1-5 transport:usb\n" +
            "192.0.2.55:5555\tdevice product:wifi model:Remote device:wifi\n" +
            "emulator-5554\tdevice product:sdk\n" +
            "bad serial; rm -rf\tdevice usb:1-6\n";

        run("USB discovery: ADB listing parses physical transports and rejects shell-like serials", () =>
        {
            var rows = UsbDiscovery.ParseAdbDevices(adbListing);
            if (rows.Count != 6) throw new Exception("expected six physical rows, got " + rows.Count);
            if (rows.Any(row => row.Serial.Contains(':') || row.Serial.StartsWith("emulator-") || row.Serial.Contains(' ')))
                throw new Exception("network/emulator/invalid serials were not excluded");
            if (rows[0].Serial != "7998RKUSBGEN" || rows[0].State != "device" || rows[0].Attributes["usb"] != "1-1")
                throw new Exception("USB attributes were not retained");
            if (rows[3].State != "no-permissions")
                throw new Exception("no permissions state was misparsed: " + rows[3].State);
        });

        run("USB discovery: ADB roles, platform probe fallback and non-USB network ignored", () =>
        {
            var result = new UsbDiscoveryResult();
            var connector = new AdbVncConnector(Dir(), adbPathOverride: "fake-adb.exe", runner: (_, args, _) =>
            {
                if (string.Join(" ", args) == "devices -l") return new AdbCommandResult(0, adbListing, "");
                if (args.Count >= 5 && args[0] == "-s" && args[1] == "unknownrk") return new AdbCommandResult(0, "rk3588\n", "");
                if (args.Count >= 5 && args[0] == "-s" && args[1] == "otherusb") throw new AdbVncException(502, "ADB_TIMEOUT", "getprop timed out");
                return new AdbCommandResult(0, "\n", "");
            });
            var calls = new List<string>();
            var discovery = new UsbDiscovery(connector, Array.Empty<NetworkAdapterCandidate>, (_, _) => { throw new Exception("must not probe TCP"); },
                message => calls.Add(message));
            using (connector)
            {
                // A read-only listing must not retain a forward or open a viewer.
                result = discovery.Discover();
            }
            if (result.Devices.Count != 6) throw new Exception("expected six ADB candidates, got " + result.Devices.Count);
            if (Candidate(result, "adb:7998RKUSBGEN").GetProperty("device_type").GetString() != "rk3576" ||
                !Candidate(result, "adb:7998RKUSBGEN").GetProperty("available").GetBoolean())
                throw new Exception("RK3576 should be directly available");
            if (Candidate(result, "adb:unknownrk").GetProperty("device_type").GetString() != "rk-other" ||
                Candidate(result, "adb:otherusb").GetProperty("status").GetString() != "unsupported")
                throw new Exception("non-RK devices should not be offered for VNC");
            if (Candidate(result, "adb:lockedsn").GetProperty("status").GetString() != "unauthorized" ||
                Candidate(result, "adb:offlinesn").GetProperty("status").GetString() != "offline" ||
                Candidate(result, "adb:nosudousb").GetProperty("available").GetBoolean())
                throw new Exception("unavailable ADB states were misclassified");
            if (!result.Warnings.Any(w => w.Code == "ADB_PLATFORM_UNREADABLE"))
                throw new Exception("platform probe failure should produce a non-fatal warning");
        });

        run("USB discovery: NVIDIA link, generic reachable RDP, unreachable link and host-only/self addresses", () =>
        {
            var warnings = new List<UsbDiscoveryWarning>();
            string? probedHost = null;
            var adapters = new[]
            {
                new NetworkAdapterCandidate { Id = "n1", Name = "Orin", Description = "NVIDIA USB NCM", Addresses = new() { "192.168.55.100" }, Gateway = "192.168.55.1" },
                new NetworkAdapterCandidate { Id = "n2", Name = "Orin duplicate cellular", Description = "NVIDIA USB NCM Backup", Addresses = new() { "192.168.55.101" }, Gateway = "192.168.55.1" },
                new NetworkAdapterCandidate { Id = "u1", Name = "USB ethernet", Description = "USB GbE", Addresses = new() { "192.168.77.2" }, Gateway = "192.168.77.1" },
                new NetworkAdapterCandidate { Id = "u2", Name = "Unknown modem", Description = "RNDIS Gadget", Addresses = new() { "10.20.30.2" }, Gateway = "10.20.30.1" },
                new NetworkAdapterCandidate { Id = "u3", Name = "Self", Description = "CDC ECM", Addresses = new() { "172.16.8.1" }, Gateway = "172.16.8.1" },
                new NetworkAdapterCandidate { Id = "u4", Name = "No gateway", Description = "USB Ethernet", Addresses = new() { "172.16.9.2" }, Gateway = "" },
            };
            var devices = UsbDiscovery.ClassifyNetworkAdapters(adapters, (host, port) =>
            {
                if (port != 3389) throw new Exception("RDP discovery must probe 3389");
                probedHost = host;
                return host is "192.168.55.1" or "192.168.77.1";
            }, warnings);
            if (devices.Count != 3) throw new Exception("duplicate NICs should collapse to three targets, got " + devices.Count);
            var orin = devices.Single(d => d.UsbHost == "192.168.55.1");
            if (orin.Id != "usb-net:192.168.55.1" || orin.DeviceType != "nvidia-usb" || orin.Kind != Backend.RdpKind ||
                orin.Available || orin.Reachable || orin.Host != "" || orin.Address != "" ||
                orin.Status != "lan-address-required" || orin.Note.Split(" / ").Length != 2)
                throw new Exception("NVIDIA USB peer must not be presented as a ready LAN address: " + JsonSerializer.Serialize(orin));
            var generic = devices.Single(d => d.Address == "192.168.77.1");
            if (generic.DeviceType != "usb-rdp" || generic.Status != "ready" || generic.SuggestedAlias != "")
                throw new Exception("reachable generic USB RDP link should be available without asserting its hardware");
            var unknown = devices.Single(d => d.Address == "10.20.30.1");
            if (unknown.Available || unknown.Status != "unrecognized" || unknown.DeviceType != "usb-network")
                throw new Exception("unreachable non-NVIDIA adapter must not be offered as an Orin connection");
            if (!warnings.Any(w => w.Code == "USB_NETWORK_SHARED_TARGET") ||
                warnings.Count(w => w.Code == "USB_NETWORK_NO_ADDRESS") != 2)
                throw new Exception("network warnings were not reported accurately");
            if (probedHost != "10.20.30.1") throw new Exception("expected RDP probe of final grouped target");
        });

        run("USB discovery: NVIDIA subnet identifies an unresolved USB peer; ADB and network failures remain independent", () =>
        {
            var warnings = new List<UsbDiscoveryWarning>();
            string? probedHost = null;
            var devices = UsbDiscovery.ClassifyNetworkAdapters(new[]
            {
                new NetworkAdapterCandidate { Id = "orn", Name = "Orin", Description = "Remote USB RNDIS", Addresses = new() { "192.168.55.200" }, Gateway = "" },
            }, (host, _) => { probedHost = host; return false; }, warnings);
            var device = devices.Single();
            if (probedHost is not null || device.DeviceType != "nvidia-usb" || device.UsbHost != "192.168.55.1" ||
                device.Status != "lan-address-required" || device.Available || device.Host != "")
                throw new Exception("known NVIDIA USB subnet should identify the peer without claiming a LAN endpoint");
            if (warnings.Count != 0) throw new Exception("gateway fallback should not generate a warning");

            using var adb = new AdbVncConnector(Dir(), adbPathOverride: "fake-adb.exe", runner: (_, _, _) => throw new FileNotFoundException("package adb missing"));
            var result = new UsbDiscovery(adb, () => throw new InvalidOperationException("adapter API unavailable"), (_, _) => false).Discover();
            if (result.Devices.Count != 0 || !result.Warnings.Any(w => w.Code == "ADB_UNAVAILABLE") ||
                !result.Warnings.Any(w => w.Code == "USB_NETWORK_ENUM_FAILED"))
                throw new Exception("each unavailable source should produce a warning without hiding the other");

            using var failingAdb = new AdbVncConnector(Dir(), adbPathOverride: "fake-adb.exe",
                runner: (_, _, _) => new AdbCommandResult(1, "", "adb server could not start"));
            result = new UsbDiscovery(failingAdb, Array.Empty<NetworkAdapterCandidate>, (_, _) => false).Discover();
            if (result.Warnings.Single(w => w.Code == "ADB_DISCOVERY_FAILED").Message.Contains("could not start") == false)
                throw new Exception("adb failure should be surfaced without throwing from discovery");
        });

        run("USB discovery: managed Windows adapter enumeration ignores ordinary virtual and Wi-Fi NICs", () =>
        {
            var adapters = UsbDiscovery.EnumerateUsbNetworkAdapters();
            if (adapters.Any(adapter => adapter.Name.Contains("WLAN", StringComparison.OrdinalIgnoreCase) ||
                adapter.Description.Contains("MediaTek", StringComparison.OrdinalIgnoreCase) ||
                adapter.Description.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase) ||
                adapter.Name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase)))
                throw new Exception("ordinary host NIC was reported as a USB device: " + JsonSerializer.Serialize(adapters));
            foreach (var adapter in adapters)
            {
                if (adapter.Id.StartsWith("windows:", StringComparison.Ordinal) == false || adapter.Addresses.Any(IP => IP.Count(c => c == '.') != 3))
                    throw new Exception("managed enumeration returned an invalid candidate");
            }
        });

        run("USB discovery: spaced CDC and Remote NDIS adapter names are recognized", () =>
        {
            foreach (string description in new[]
            {
                "CDC NCM", "CDC - NCM", "CDC ECM", "CDC Ethernet",
                "Remote NDIS based Internet Sharing Device", "USB GbE", "远程 NDIS 兼容设备",
            })
            {
                if (!UsbDiscovery.IsUsbNetworkDescription(description))
                    throw new Exception("USB network adapter name was not recognized: " + description);
            }
            foreach (string description in new[]
            {
                "Intel(R) Wi-Fi 6 AX201", "Realtek PCIe GbE Family Controller",
                "Hyper-V Virtual Ethernet Adapter", "Apple Mobile Device Ethernet",
            })
            {
                if (UsbDiscovery.IsUsbNetworkDescription(description))
                    throw new Exception("ordinary network adapter name was misclassified: " + description);
            }
        });

        run("USB discovery API: duplicate hints, no side effects, and no false positives for ordinary NICs", () =>
        {
            string dir = Dir();
            int launches = 0;
            int credentialWrites = 0;
            using var connector = new AdbVncConnector(dir, adbPathOverride: "fake-adb.exe",
                runner: (_, _, _) => new AdbCommandResult(0, adbListing, ""));
            var adapter = new NetworkAdapterCandidate { Id = "n1", Name = "Orin", Description = "NVIDIA USB NCM", Addresses = new() { "192.168.55.100" }, Gateway = "192.168.55.1" };
            var discovery = new UsbDiscovery(connector, () => new[] { adapter }, (_, _) => true,
                lanQuery: (gateway, user, password) =>
                {
                    if (gateway != "192.168.55.1" || user != "nano" || password != "not-logged-secret")
                        throw new UsbLanException(422, "USB_LOGIN_FAILED", "bad test credentials");
                    return new[] { new DeviceLanAddress("10.9.150.50", "wlan0", true), new DeviceLanAddress("10.20.0.5", "eth0", false) };
                });
            var backend = new Backend(dir, "native-test-token", Path.Combine(dir, "missing.json"),
                credentialWriter: (_, _, _) => credentialWrites++, launcher: _ => { launches++; return 1; },
                credentialCleaner: _ => { }, tcpProbe: (_, _, _) => Task.FromResult(false),
                adbVnc: connector, usbDiscovery: discovery);
            ApiResponse response = Req(backend, "POST", "/api/usb-discovery", "{}");
            if (response.Status != 200) throw new Exception("discovery failed: " + response.Body);
            var found = Body(response);
            if (!found.GetProperty("ok").GetBoolean() || found.GetProperty("devices").GetArrayLength() != 7)
                throw new Exception("expected six USB ADB candidates plus one NVIDIA target, got " + response.Body);
            if (found.GetProperty("devices").EnumerateArray().Any(d => d.GetProperty("duplicateOf").ValueKind != JsonValueKind.Null))
                throw new Exception("empty vault cannot have duplicates");
            if (launches != 0 || credentialWrites != 0 || Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records").GetArrayLength() != 0)
                throw new Exception("discovery must not launch sessions, write credentials or create records");

            ApiResponse created = Req(backend, "POST", "/api/records", "{\"alias\":\"Nano over USB\",\"host\":\"10.9.150.50\"}");
            if (created.Status != 201) throw new Exception("could not create RDP record: " + created.Body);
            string id = Body(created).GetProperty("record").GetProperty("id").GetString()!;
            ApiResponse resolved = Req(backend, "POST", "/api/usb-lan-address",
                "{\"gateway\":\"192.168.55.1\",\"username\":\"nano\",\"password\":\"not-logged-secret\"}");
            if (resolved.Status != 200) throw new Exception("could not resolve LAN address: " + resolved.Body);
            var lan = Body(resolved).GetProperty("device");
            if (lan.GetProperty("host").GetString() != "10.9.150.50" || lan.GetProperty("address").GetString() != "10.9.150.50" ||
                lan.GetProperty("usbHost").GetString() != "192.168.55.1" || lan.GetProperty("device_type").GetString() != "nvidia-usb" ||
                !lan.GetProperty("available").GetBoolean() || !lan.GetProperty("reachable").GetBoolean() ||
                lan.GetProperty("status").GetString() != "ready" || lan.GetProperty("suggested_alias").GetString() != "NVIDIA USB 设备" ||
                !lan.GetProperty("note").GetString()!.Contains("wlan0") || !lan.GetProperty("note").GetString()!.Contains("默认路由"))
                throw new Exception("LAN result should use the board's routed address, not the USB gateway: " + resolved.Body);
            var hint = lan.GetProperty("duplicateOf");
            if (hint.GetProperty("id").GetString() != id || hint.GetProperty("alias").GetString() != "Nano over USB")
                throw new Exception("resolved LAN address should point to the saved card");
            if (credentialWrites != 0 || launches != 0 || backend.Handle("GET", "/api/bootstrap", Backend.ApiHost, null, "native-test-token", null).Body.Contains("not-logged-secret"))
                throw new Exception("USB lookup credentials must not be saved, logged or launch anything");
            foreach (string path in new[] { "POST /api/usb-lan-address" })
            {
                foreach (string payload in new[] { "{\"gateway\":\"192.168.55.1\",\"username\":\"nano\",\"password\":\"wrong\"}",
                    "{\"gateway\":\"192.0.2.99\",\"username\":\"nano\",\"password\":\"not-logged-secret\"}",
                    "{\"gateway\":\"192.168.55.1\",\"username\":\"\",\"password\":\"not-logged-secret\"}",
                    "{\"gateway\":\"192.168.55.1\",\"username\":\"nano\"}" })
                {
                    ApiResponse rejected = Req(backend, "POST", path.Replace("POST ", ""), payload);
                    if (rejected.Status != 400 && rejected.Status != 409 && rejected.Status != 422)
                        throw new Exception("malformed or unauthorized USB lookup was not rejected: " + rejected.Status + " " + rejected.Body);
                }
            }
            if (Req(backend, "POST", "/api/usb-lan-address", "{\"gateway\":\"192.168.55.1\"}").Body.Contains("not-logged-secret") ||
                backend.Handle("POST", "/api/usb-lan-address", Backend.ApiHost, null, "wrong-token",
                    "{\"gateway\":\"192.168.55.1\",\"username\":\"nano\",\"password\":\"not-logged-secret\"}").Status != 401)
                throw new Exception("LAN lookup must require the session and never echo a password");

            ApiResponse duplicate = Req(backend, "POST", "/api/records", "{\"alias\":\"Duplicate\",\"host\":\"10.9.150.50.\"}");
            if (duplicate.Status != 409 || Body(duplicate).GetProperty("error").GetProperty("code").GetString() != "DUPLICATE_CONNECTION")
                throw new Exception("equivalent RDP endpoint should be rejected: " + duplicate.Body);
            ApiResponse otherPort = Req(backend, "POST", "/api/records", "{\"alias\":\"Other port\",\"host\":\"10.9.150.50\",\"port\":3390}");
            if (otherPort.Status != 201) throw new Exception("RDP endpoint on another port should remain distinct: " + otherPort.Body);

            ApiResponse adb = Req(backend, "POST", "/api/records", "{\"kind\":\"adb-vnc\",\"alias\":\"RK A\",\"host\":\"7998RKUSBGEN\"}");
            if (adb.Status != 201) throw new Exception("could not create ADB record: " + adb.Body);
            string adbId = Body(adb).GetProperty("record").GetProperty("id").GetString()!;
            found = Body(Req(backend, "POST", "/api/usb-discovery", "{}"));
            var adbHint = found.GetProperty("devices").EnumerateArray().Single(d => d.GetProperty("id").GetString() == "adb:7998RKUSBGEN")
                .GetProperty("duplicateOf");
            if (adbHint.GetProperty("id").GetString() != adbId)
                throw new Exception("ADB serial should point to the saved RK card");
            ApiResponse adbDuplicate = Req(backend, "POST", "/api/records", "{\"kind\":\"adb-vnc\",\"alias\":\"RK again\",\"host\":\"7998RKUSBGEN\"}");
            if (adbDuplicate.Status != 409) throw new Exception("same ADB serial should be rejected: " + adbDuplicate.Body);
            if (launches != 0 || credentialWrites != 0)
                throw new Exception("saving and scanning alone must not launch or write Windows credentials");
        });

        run("USB discovery API: edit/restore cannot create duplicates; auth and malformed requests still fail closed", () =>
        {
            string dir = Dir();
            using var connector = new AdbVncConnector(dir, adbPathOverride: "fake-adb.exe",
                runner: (_, _, _) => new AdbCommandResult(0, "List of devices attached\n", ""));
            var backend = new Backend(dir, "native-test-token", Path.Combine(dir, "missing.json"),
                credentialWriter: (_, _, _) => { }, launcher: _ => 1, credentialCleaner: _ => { }, adbVnc: connector);
            ApiResponse one = Req(backend, "POST", "/api/records", "{\"alias\":\"One\",\"host\":\"[2001:DB8::1]\",\"port\":3390}");
            ApiResponse two = Req(backend, "POST", "/api/records", "{\"alias\":\"Two\",\"host\":\"2001:db8:0:0::1\",\"port\":3390}");
            if (one.Status != 201 || two.Status != 409)
                throw new Exception("equivalent IPv6 endpoints should not both be saved: " + one.Body + " / " + two.Body);
            string idOne = Body(one).GetProperty("record").GetProperty("id").GetString()!;
            ApiResponse three = Req(backend, "POST", "/api/records", "{\"alias\":\"Three\",\"host\":\"other.example.\"}");
            if (three.Status != 201) throw new Exception("second RDP record creation failed: " + three.Body);
            string idThree = Body(three).GetProperty("record").GetProperty("id").GetString()!;
            ApiResponse four = Req(backend, "POST", "/api/records", "{\"alias\":\"Four\",\"host\":\"OTHER.EXAMPLE\"}");
            if (four.Status != 409) throw new Exception("case/trailing-dot host variant should duplicate: " + four.Body);
            ApiResponse edit = Req(backend, "PUT", "/api/records/" + idThree, "{\"host\":\"[2001:db8::1]\",\"port\":3390}");
            if (edit.Status != 409) throw new Exception("editing to another card endpoint should be rejected: " + edit.Body);
            if (Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records")[1].GetProperty("host").GetString() != "other.example.")
                throw new Exception("rejected edit must leave original untouched");
            if (Req(backend, "DELETE", "/api/records/" + idThree).Status != 200 ||
                Req(backend, "POST", "/api/records", "{\"alias\":\"Replacement\",\"host\":\"OTHER.EXAMPLE\"}").Status != 201 ||
                Req(backend, "POST", "/api/records/" + idThree + "/restore", "{}").Status != 409)
                throw new Exception("undo restore must fail closed if another card now owns the endpoint");
            if (Req(backend, "DELETE", "/api/records/" + idOne).Status != 200 ||
                Req(backend, "POST", "/api/records/" + idOne + "/restore", "{}").Status != 200)
                throw new Exception("restoring a deleted record should still work when its endpoint is free");
            if (Req(backend, "POST", "/api/usb-discovery", "{}").Status != 200)
                throw new Exception("empty ADB listing should still return a valid, empty result");
            ApiResponse health = backend.Handle("POST", "/api/usb-discovery", Backend.ApiHost, null, "wrong-token", "{}");
            if (health.Status != 401) throw new Exception("USB discovery endpoint must require the session token");
        });

        run("USB discovery API: a slow scan never blocks vault requests and invalid auth never starts ADB", () =>
        {
            string dir = Dir();
            using var entered = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            int scans = 0;
            using var connector = new AdbVncConnector(dir, adbPathOverride: "fake-adb.exe", runner: (_, args, _) =>
            {
                if (string.Join(" ", args) == "devices -l")
                {
                    Interlocked.Increment(ref scans);
                    entered.Set();
                    if (!release.Wait(8000)) throw new TimeoutException("test did not release the fake ADB scan");
                    return new AdbCommandResult(0, "List of devices attached\n", "");
                }
                return new AdbCommandResult(0, "", "");
            });
            var discovery = new UsbDiscovery(connector, () => Array.Empty<NetworkAdapterCandidate>(), (_, _) => false);
            var backend = new Backend(dir, "native-test-token", Path.Combine(dir, "missing.json"),
                credentialWriter: (_, _, _) => { }, launcher: _ => 1, credentialCleaner: _ => { },
                adbVnc: connector, usbDiscovery: discovery);
            ApiResponse rejected = backend.Handle("POST", "/api/usb-discovery", Backend.ApiHost, Backend.AppOrigin, "wrong-token", "{}");
            if (rejected.Status != 401 || scans != 0)
                throw new Exception("unauthorized discovery must not launch ADB: " + rejected.Status + " scans=" + scans);

            Task<ApiResponse> scanning = Task.Run(() => Req(backend, "POST", "/api/usb-discovery", "{}"));
            if (!entered.Wait(3000)) throw new Exception("background discovery did not reach ADB");
            Task<ApiResponse> saving = Task.Run(() => Req(backend, "POST", "/api/records", "{\"alias\":\"While scanning\",\"host\":\"192.0.2.10\"}"));
            bool responsive = saving.Wait(2000);
            release.Set();
            if (!scanning.Wait(5000)) throw new Exception("discovery did not finish after ADB was released");
            if (!responsive) throw new Exception("saving a card was blocked by the in-flight USB scan");
            if (saving.Result.Status != 201 || scanning.Result.Status != 200)
                throw new Exception("concurrent save/scan failed: " + saving.Result.Body + " / " + scanning.Result.Body);
            if (scans != 1) throw new Exception("discovery should run exactly once, got " + scans);
        });
    }
}
