from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from remote_helper.adb_wifi import (AdbWifi, AdbWifiError, classify_security, derive_psk_hex,
                                     is_ssh_listening, parse_ipv4, parse_managed_interface,
                                     parse_saved_networks, parse_scan_results, parse_status,
                                     validate_passphrase)
from remote_helper.backend import Backend
from remote_helper.vault import SecretVault


TARGET = "Lab Board 5G"
PASSWORD = "Correct' Honey \" 123"


class FakeWifi:
    def __init__(self):
        self.networks = [{"id": 0, "ssid": "Guest", "disabled": False}]
        self.scan_rows = [
            ("aa:bb:cc:dd:ee:01", 2412, -43, "[WPA2-PSK-CCMP][ESS]", TARGET),
            ("aa:bb:cc:dd:ee:02", 5180, -51, "[SAE-CCMP][ESS]", "WPA3 Only"),
        ]
        self.mode, self.events, self.inputs, self.calls, self.save_ok = "success", [], [], [], 0
        self.ipv4, self.next_id, self.selected = "", 1, None
        self.state, self.current, self._handshake = "DISCONNECTED", "", False
        self._pending = None

    def run(self, serial, args, input_text=None, timeout=10.0):
        self.calls.append(list(args))
        if input_text is not None:
            self.inputs.append(input_text)
        assert serial == "RK-FAKE-01"
        if args[:2] == ["shell", "iw"]:
            return 0, "phy#0\nInterface wlan1\n\ttype AP\nInterface wlan0\n\ttype managed\n", ""
        if args[:2] == ["shell", "ip"]:
            return 0, ("2: wlan0 inet " + self.ipv4 + "/24 brd 192.168.50.255 scope global wlan0\n") if self.ipv4 else "", ""
        if args[:2] == ["shell", "cat"]:
            return 0, "sl local_address rem_address st\n0: 00000000:0016 00000000:0000 0A x\n", ""
        if args[:2] == ["shell", "/sbin/dhcpcd"]:
            if args[2] == "-b":
                self.events.append("dhcp-start")
                if self.mode != "dhcpFail":
                    self.ipv4 = "192.168.50.20"
            elif args[2] == "-k":
                self.events.append("dhcp-stop")
                self.ipv4 = ""
            return 0, "", ""
        if args[:2] == ["shell", "wpa_cli"]:
            command = args[4] if len(args) > 4 else ""
            if command == "ping":
                return 0, "PONG\n", ""
            if command == "status":
                if self.selected is not None and any(n["id"] == self.selected for n in self.networks):
                    if self.mode == "authFail" and not self._handshake:
                        self._handshake = True
                        return 0, "wpa_state=4WAY_HANDSHAKE\nssid=" + self.current + "\n", ""
                    if self.mode == "authFail":
                        return 0, "wpa_state=DISCONNECTED\n", ""
                    if self.mode == "otherSsid":
                        return 0, "wpa_state=COMPLETED\nssid=Other\n", ""
                return 0, "wpa_state=" + self.state + "\n" + ("ssid=" + self.current + "\n" if self.state == "COMPLETED" else ""), ""
            if command == "list_networks":
                text = "network id / ssid / bssid / flags\n" + "".join(
                    f"{n['id']}\t{n['ssid']}\tany\t[CURRENT]" + (" [DISABLED]" if n["disabled"] else "") + "\n" for n in self.networks)
                return 0, text, ""
            if command == "scan":
                return 0, "OK\n", ""
            if command == "scan_results":
                text = "bssid / frequency / signal level / flags / ssid\n" + "".join(
                    f"{b}\t{f}\t{dbm}\t{flags}\t{ssid}\n" for b, f, dbm, flags, ssid in self.scan_rows)
                return 0, text, ""
            if command == "add_network":
                ident = self.next_id
                self.next_id += 1
                self.networks.append({"id": ident, "ssid": "", "disabled": False})
                self._pending = ident
                self.events.append("add")
                return 0, f"{ident}\n", ""
            if command == "set_network":
                if args[6] == "ssid":
                    assert self._pending == int(args[5])
                    next(n for n in self.networks if n["id"] == self._pending)["ssid"] = bytes.fromhex(args[7]).decode("utf-8")
                return 0, "OK\n", ""
            if command == "enable_network":
                ident = int(args[5])
                next(n for n in self.networks if n["id"] == ident)["disabled"] = False
                self.events.append(f"enable:{ident}")
                return 0, "OK\n", ""
            if command == "disable_network":
                ident = int(args[5])
                next(n for n in self.networks if n["id"] == ident)["disabled"] = True
                self.events.append(f"disable:{ident}")
                return 0, "OK\n", ""
            if command == "select_network":
                ident = int(args[5])
                target = next(n for n in self.networks if n["id"] == ident)
                self.selected, self.current, self._handshake = ident, target["ssid"], False
                self.events.append(f"select:{ident}")
                self.state = "DISCONNECTED" if self.mode in ("authFail", "otherSsid") else "COMPLETED"
                return 0, "OK\n", ""
            if command == "save_config":
                self.events.append("save")
                if self.mode == "saveFail":
                    return 0, "FAIL\n", ""
                self.save_ok += 1
                return 0, "OK\n", ""
            if command == "remove_network":
                ident = int(args[5])
                self.networks = [n for n in self.networks if n["id"] != ident]
                if self.selected == ident:
                    self.selected, self.state, self.current = None, "DISCONNECTED", ""
                self.events.append(f"remove:{ident}")
                return 0, "OK\n", ""
            if command == "reassociate":
                self.events.append("reassociate")
                return 0, "OK\n", ""
        if args[:2] == ["shell", "wpa_cli"] and input_text is not None:
            self.assert_stdin(input_text)
            return 0, "OK\n", ""
        raise AssertionError("未模拟 ADB：" + " ".join(args))

    def assert_stdin(self, text):
        if not (text.startswith("set_network ") and text.endswith("\n")):
            raise AssertionError("仅通过 stdin 设置派生 PSK")


def backend_for(fake):
    tmp = tempfile.TemporaryDirectory()
    wifi = AdbWifi(log=lambda _message: None, transport=fake, probe=lambda _host, _port: True, connect_timeout=0.03, dhcp_timeout=0.02, poll_interval=0.001)
    backend = Backend(tmp.name, vault=SecretVault(Path(tmp.name), "file"), launcher=None,
                      provisioner=False, wifi=wifi, rdp_wake=False)
    backend.set_token("test-token")
    return tmp, wifi, backend


def request(backend, method, target, body=None):
    response = backend.handle(method, target, "test-token", None if body is None else json.dumps(body))
    return response.status, json.loads(response.body)


class WifiParsingTests(unittest.TestCase):
    def test_interfaces_and_security(self):
        self.assertEqual(parse_managed_interface("phy#0\nInterface wlan1\n\ttype AP\nInterface wlan0\n\ttype managed\n"), "wlan0")
        self.assertIsNone(parse_managed_interface("phy#0\nInterface wlan1\n\ttype AP\n"))
        self.assertEqual(parse_status("wpa_state=COMPLETED\r\nssid=My Office 5G\r\n"), ("COMPLETED", "My Office 5G"))
        self.assertEqual(parse_saved_networks("network id / ssid\n0\tGuest\tany\t[CURRENT]\n1\t旧网\tany\t[DISABLED]\n"), [{"id": 0, "ssid": "Guest", "disabled": False}, {"id": 1, "ssid": "旧网", "disabled": True}])
        rows = parse_scan_results(
            "bssid / frequency / signal level / flags / ssid\n"
            "aa:bb:cc:dd:ee:01\t2412\t-42\t[WPA2-PSK-CCMP][ESS]\tOffice 2.4\n"
            "aa:bb:cc:dd:ee:02\t5180\t-51\t[WPA2-PSK+SAE-CCMP][ESS]\tOffice 5G\n"
            "aa:bb:cc:dd:ee:03\t5180\t-50\t[SAE-CCMP][ESS]\tWPA3 Only\n")
        self.assertEqual([x["ssid"] for x in rows], ["Office 2.4", "Office 5G", "WPA3 Only"])
        self.assertEqual([x["supported"] for x in rows], [True, True, False])
        self.assertEqual(classify_security("[WPA-EAP-CCMP][ESS]"), ("企业网络", False))
        self.assertEqual(classify_security("[WEP][ESS]"), ("WEP", False))
        self.assertEqual(classify_security("[ESS]"), ("开放网络", False))
        self.assertTrue(is_ssh_listening(0, "0: 00000000:0016 00000000:0000 0A x\n"))
        self.assertFalse(is_ssh_listening(0, "0: 00000000:0016 00000000:0000 01 x\n"))
        self.assertEqual(parse_ipv4("2: wlan0 inet 10.1.2.3/24 brd 10.1.2.255 scope global wlan0"), "10.1.2.3")

    def test_wpa2_vector_and_password_validation(self):
        self.assertEqual(derive_psk_hex("password", "IEEE"), "f42c6fc52df0ebef9ebb4b90b38a5f902e83fe1b135a70e23aed762e9710a12e")
        for value in ("short", "密码密码密码", "a" * 64):
            with self.assertRaises(AdbWifiError) as caught:
                validate_passphrase(value)
            self.assertEqual(caught.exception.code, "WIFI_PASSWORD_INVALID")


class WifiFlowTests(unittest.TestCase):
    def test_probe_is_read_only(self):
        fake = FakeWifi()
        tmp, wifi, _backend = backend_for(fake)
        self.addCleanup(tmp.cleanup)
        snapshot = wifi.probe("RK-FAKE-01")
        self.assertEqual((snapshot["iface"], snapshot["state"], snapshot["ipv4"]), ("wlan0", "DISCONNECTED", ""))
        self.assertTrue(snapshot["ok"] and snapshot["sshListening"] and not snapshot["sshReachable"])
        self.assertEqual([x["supported"] for x in snapshot["networks"]], [True, False])
        self.assertFalse(any(e.startswith(("enable", "select", "save", "dhcp")) for e in fake.events))

    def test_new_network_uses_stdin_and_saves_after_restore(self):
        fake = FakeWifi()
        logs = []
        tmp, _, _backend = backend_for(fake)
        self.addCleanup(tmp.cleanup)
        wifi = AdbWifi(log=logs.append, transport=fake, probe=lambda _h, _p: True, poll_interval=0.001)
        result = wifi.connect("RK-FAKE-01", TARGET, PASSWORD)
        self.assertTrue(result["ok"] and result["changed"] and result["sshReachable"])
        self.assertEqual((result["ssid"], result["ipv4"]), (TARGET, "192.168.50.20"))
        self.assertEqual([n["ssid"] for n in fake.networks], ["Guest", TARGET])
        self.assertTrue(all(not n["disabled"] for n in fake.networks))
        psk = derive_psk_hex(PASSWORD, TARGET)
        self.assertEqual(fake.inputs, [f"set_network 1 psk {psk}\n"])
        self.assertFalse(any(PASSWORD in arg or psk in arg or arg == "psk" for call in fake.calls for arg in call))
        self.assertFalse(any(PASSWORD in line or psk in line for line in logs))
        self.assertEqual([e for e in fake.events if e.startswith(("select", "enable", "save", "dhcp"))],
                         ["enable:1", "select:1", "enable:0", "save", "dhcp-start"])
        self.assertEqual(fake.save_ok, 1)

    def test_saved_network_connects_without_secret_or_save(self):
        fake = FakeWifi()
        fake.networks.append({"id": 1, "ssid": TARGET, "disabled": False})
        fake.selected, fake.current, fake.state, fake.ipv4 = 0, "Guest", "COMPLETED", "192.168.1.5"
        tmp, wifi, _backend = backend_for(fake)
        self.addCleanup(tmp.cleanup)
        result = wifi.connect("RK-FAKE-01", TARGET, "")
        self.assertTrue(result["changed"] and result["ssid"] == TARGET)
        self.assertEqual(fake.inputs, [])
        self.assertEqual(fake.save_ok, 0)
        self.assertNotIn("add", fake.events)
        self.assertNotIn("save", fake.events)
        self.assertGreater(fake.events.index("enable:0"), fake.events.index("select:1"))

    def test_failure_rolls_back_every_temporary_change(self):
        for mode, code, releases in (("authFail", "WIFI_AUTH_FAILED", False), ("dhcpFail", "WIFI_DHCP_FAILED", True), ("saveFail", "WIFI_SAVE_FAILED", False)):
            with self.subTest(mode=mode):
                fake = FakeWifi()
                fake.mode = mode
                tmp, wifi, _backend = backend_for(fake)
                self.addCleanup(tmp.cleanup)
                with self.assertRaises(AdbWifiError) as caught:
                    wifi.connect("RK-FAKE-01", TARGET, PASSWORD)
                self.assertEqual(caught.exception.code, code)
                self.assertEqual(fake.networks, [{"id": 0, "ssid": "Guest", "disabled": False}])
                self.assertEqual(fake.ipv4, "")
                self.assertEqual("dhcp-stop" in fake.events, releases)
                self.assertLess(fake.events.index("remove:1"), max(i for i, e in enumerate(fake.events) if e == "save" or e == "enable:0"))
                self.assertEqual(fake.save_ok, {"authFail": 1, "dhcpFail": 2, "saveFail": 0}[mode])

    def test_invalid_inputs_do_not_write(self):
        fake = FakeWifi()
        tmp, wifi, _backend = backend_for(fake)
        self.addCleanup(tmp.cleanup)
        for ssid, password, code in ((TARGET, "short", "WIFI_PASSWORD_INVALID"), (TARGET, "", "WIFI_PASSWORD_REQUIRED"), ("WPA3 Only", PASSWORD, "WIFI_UNSUPPORTED_SECURITY")):
            with self.assertRaises(AdbWifiError) as caught:
                wifi.connect("RK-FAKE-01", ssid, password)
            self.assertEqual(caught.exception.code, code)
        fake.networks.append({"id": 1, "ssid": TARGET, "disabled": True})
        with self.assertRaises(AdbWifiError) as caught:
            wifi.connect("RK-FAKE-01", TARGET, PASSWORD)
        self.assertEqual(caught.exception.code, "WIFI_PROFILE_EXISTS")
        self.assertFalse(any(e.startswith(("add", "select", "save", "enable")) for e in fake.events))

    def test_backend_only_allows_adb_records_and_never_echoes_password(self):
        fake = FakeWifi()
        tmp, _, backend = backend_for(fake)
        self.addCleanup(tmp.cleanup)
        status, data = request(backend, "POST", "/api/records", {"kind": "adb-vnc", "host": "RK-FAKE-01", "alias": "RK Wi-Fi"})
        self.assertEqual(status, 201, data)
        rid = data["record"]["id"]
        unauthorized = backend.handle("POST", f"/api/records/{rid}/wifi-probe", "wrong", None)
        self.assertEqual(unauthorized.status, 401)
        status, data = request(backend, "POST", f"/api/records/{rid}/wifi-probe")
        self.assertEqual(status, 200, data)
        status, data = request(backend, "POST", f"/api/records/{rid}/wifi-connect", {"ssid": TARGET, "password": PASSWORD})
        self.assertEqual(status, 200, data)
        self.assertNotIn(PASSWORD, json.dumps(data))
        self.assertNotIn(PASSWORD, backend.log_path.read_text(encoding="utf-8"))
        self.assertNotIn(PASSWORD, (Path(tmp.name) / "records.json").read_text(encoding="utf-8") if (Path(tmp.name) / "records.json").exists() else "")
        status, data = request(backend, "POST", "/api/records", {"host": "192.0.2.50", "alias": "仅远程桌面", "username": "orbbec", "password": "ExamplePass1!", "autoPrepare": False})
        self.assertEqual(status, 201, data)
        rdp_id = data["record"]["id"]
        status, data = request(backend, "POST", f"/api/records/{rdp_id}/wifi-probe")
        self.assertEqual((status, data["error"]["code"]), (409, "WIFI_ADB_ONLY"))


if __name__ == "__main__":
    unittest.main(verbosity=2)
