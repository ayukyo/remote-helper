from __future__ import annotations

import json
import re
import shlex
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from remote_helper.backend import Backend
from remote_helper.orin_wifi import (OrinWifi, OrinWifiError, classify_security, map_network_state,
                                     merge_networks, ParamikoSshGateway, parse_device_status,
                                     parse_profile_ssid, parse_saved_profiles, parse_ssh_listening,
                                     parse_wifi_scan, select_ipv4, select_wifi_device, split_terse)
from remote_helper.vault import SecretVault


SSH_USER = "orin"
SSH_PASSWORD = "Ssh' Honey \" \\ 123"
WIFI_PASSWORD = "Wifi' Honey \" \\ 456"


def terse_escape(value: str) -> str:
    return value.replace("\\", "\\\\").replace(":", "\\:")


class FakeChannel:
    """Tiny pty emulator for the exact interactive command sequence used by OrinWifi."""

    def __init__(self, session):
        self.session = session
        self.gateway = session.gateway
        self.closed = False
        self.timeout = None
        self.echo_off = False
        self.buffer = ""
        self.out = bytearray()
        self.lines: list[str] = []
        self.stage = None
        self.pending_marker = None
        self.pending_prefix = None

    def settimeout(self, value):
        self.timeout = value

    def close(self):
        self.closed = True

    def exit_status_ready(self):
        return False

    def recv_ready(self):
        return bool(self.out)

    def recv(self, size):
        chunk = bytes(self.out[:size])
        del self.out[:size]
        return chunk

    def _emit(self, text: str):
        self.out.extend(text.encode("utf-8"))

    def sendall(self, data):
        if isinstance(data, bytes):
            data = data.decode("utf-8")
        self.buffer += data
        while "\r" in self.buffer:
            line, self.buffer = self.buffer.split("\r", 1)
            self._handle_line(line)

    def _handle_line(self, line: str):
        self.lines.append(line)
        self.gateway.pty_lines.append(line)
        if self.stage == "await_sudo":
            if self.gateway.connect_mode == "sudo_denied" or line != SSH_PASSWORD:
                self._emit("Sorry, try again.\r\nRH_SUDO_PROMPT: ")
                return
            self.stage = None
            self._emit("\r\n")
            self._start_nmcli()
            return
        if self.stage == "await_wifi":
            self.stage = None
            self._emit("\r\n")
            self._finish_connect(line == WIFI_PASSWORD)
            return
        marker_match = re.search(r"__RH_ORIN_[0-9a-f]+__", line)
        self.assert_marker(marker_match, line)
        marker = marker_match.group(0)
        prefix = line.split("; rc=$?; printf", 1)[0]
        if prefix == "stty -echo":
            self.echo_off = True
            self._emit(marker + ":0\r\n")
            return
        if prefix.startswith("sudo -S -p 'RH_SUDO_PROMPT: ' env LC_ALL=C nmcli --ask device wifi connect "):
            self.gateway.connect_commands.append(prefix)
            self.pending_marker = marker
            self.pending_prefix = prefix
            if self.gateway.connect_mode == "timeout":
                return
            if self.gateway.requires_sudo_prompt:
                self.stage = "await_sudo"
                self._emit("RH_SUDO_PROMPT: ")
            else:
                self._start_nmcli()
            return
        raise AssertionError("Unexpected interactive command: " + prefix)

    @staticmethod
    def assert_marker(match, line):
        if match is None:
            raise AssertionError("Missing interactive marker in: " + line)

    def _start_nmcli(self):
        if self.gateway.prompt_wifi:
            self.stage = "await_wifi"
            self._emit("Password (802-11-wireless-security.psk): ")
        else:
            self._finish_connect(True)

    def _finish_connect(self, auth_ok: bool):
        mode = self.gateway.connect_mode
        marker = self.pending_marker
        if mode == "fail_generic" or mode == "fail_auth" or not auth_ok:
            self.gateway.device_state = "disconnected"
            self.gateway.active_profile = ""
            self.gateway.ipv4 = ""
            for row in self.gateway.scan:
                row["in_use"] = ""
            if mode == "fail_generic":
                output = "Error: Connection activation failed.\r\n"
            else:
                output = "Error: Connection activation failed: Secrets were required, but not provided.\r\n"
            self._emit(output + marker + ":4\r\n")
            return
        target_ssid = shlex.split(self.pending_prefix)[-1]
        profile = next((p for p in self.gateway.saved_profiles if p["ssid"] == target_ssid), None)
        if profile is None:
            profile = {"name": target_ssid, "uuid": "33333333-3333-3333-3333-333333333333",
                       "ssid": target_ssid}
            self.gateway.saved_profiles.append(profile)
        first = True
        for row in self.gateway.scan:
            if row["ssid"] == target_ssid and first:
                row["in_use"] = "*"
                first = False
            else:
                row["in_use"] = ""
        self.gateway.device_state = "connected"
        self.gateway.active_profile = profile["name"]
        self.gateway.ipv4 = "" if mode == "fail_no_ipv4" else self.gateway.target_ipv4
        self._emit("Device successfully activated.\r\n" + marker + ":0\r\n")


class FakeSession:
    def __init__(self, gateway):
        self.gateway = gateway
        self.closed = False

    def exec(self, command, timeout=10.0, input_text=None):
        gateway = self.gateway
        gateway.exec_commands.append((command, input_text))
        if "nmcli" in command and gateway.nmcli_missing:
            return 127, "", "sh: 1: nmcli: not found\n"
        if command.startswith("LC_ALL=C nmcli -t -f IN-USE,SSID,DBM,SIGNAL,SECURITY device wifi list --rescan "):
            if gateway.scan_plain_fail:
                return 1, "", "Error: Not authorized to control networking.\n"
            return 0, gateway.scan_output(), ""
        if command.startswith("sudo -S -p '' env LC_ALL=C nmcli -t -f IN-USE,SSID,DBM,SIGNAL,SECURITY device wifi list --rescan "):
            if input_text != SSH_PASSWORD + "\n" or gateway.sudo_scan_denied:
                return 1, "", "sudo: Sorry, try again.\nsudo: 1 incorrect password attempt\n"
            return 0, gateway.scan_output(), ""
        if command == "LC_ALL=C nmcli -t -f DEVICE,TYPE,STATE,CONNECTION device status":
            connection = gateway.active_profile if gateway.device_state == "connected" else ""
            lines = [
                "eth0:ethernet:disconnected:",
                f"{gateway.iface}:wifi:{gateway.device_state}:{terse_escape(connection)}",
                "docker0:bridge:unmanaged:",
                "lo:loopback:unmanaged:",
            ]
            return 0, "\n".join(lines) + "\n", ""
        if command == "LC_ALL=C nmcli -t -f NAME,TYPE,UUID connection show":
            lines = [f"{terse_escape(p['name'])}:802-11-wireless:{p['uuid']}" for p in gateway.saved_profiles]
            lines.append("Wired connection 1:802-3-ethernet:99999999-9999-9999-9999-999999999999")
            return 0, "\n".join(lines) + "\n", ""
        if command.startswith("LC_ALL=C nmcli -t -f 802-11-wireless.ssid connection show uuid "):
            uuid = command.rsplit(" ", 1)[-1]
            profile = next((p for p in gateway.saved_profiles if p["uuid"] == uuid), None)
            if profile is None:
                return 10, "", "Error: unknown connection\n"
            return 0, "802-11-wireless.ssid:" + terse_escape(profile["ssid"]) + "\n", ""
        if command.startswith("LC_ALL=C ip -4 -o addr show dev "):
            dev = shlex.split(command)[-1]
            if dev != gateway.iface or gateway.device_state != "connected" or not gateway.ipv4:
                return 0, "", ""
            lines = [
                f"2: {gateway.iface}    inet 192.168.55.9/24 brd 192.168.55.255 scope global {gateway.iface}",
                f"2: {gateway.iface}    inet 169.254.10.2/16 brd 169.254.255.255 scope link {gateway.iface}",
                f"2: {gateway.iface}    inet {gateway.ipv4}/24 brd 10.0.0.255 scope global dynamic {gateway.iface}",
                "4: docker0    inet 172.17.0.1/16 brd 172.17.255.255 scope global docker0",
            ]
            return 0, "\n".join(lines) + "\n", ""
        if command == "LC_ALL=C ip -4 route show default":
            if gateway.device_state != "connected" or not gateway.ipv4:
                return 0, "", ""
            base = gateway.ipv4.rsplit(".", 1)[0]
            lines = [
                "default via 192.168.1.1 dev eth0 proto dhcp src 192.168.1.5 metric 100",
                f"default via {base}.1 dev {gateway.iface} proto dhcp src {gateway.ipv4} metric 600",
            ]
            return 0, "\n".join(lines) + "\n", ""
        if command == "LC_ALL=C ss -ltn":
            return 0, gateway.ss_output, ""
        if command.startswith("sudo -S -p '' env LC_ALL=C nmcli connection up id "):
            if input_text != SSH_PASSWORD + "\n":
                return 1, "", "sudo: Sorry, try again.\n"
            if gateway.sudo_connect_denied:
                return 1, "", "sudo: Sorry, try again."
            profile_name = shlex.split(command)[-1]
            gateway.rollback_calls.append(profile_name)
            gateway.activation_calls.append(profile_name)
            if gateway.restore_fail:
                return 4, "", "Error: Connection activation failed.\n"
            profile = next((p for p in gateway.saved_profiles if p["name"] == profile_name), None)
            if profile is None:
                return 10, "", "Error: unknown connection\n"
            if profile["ssid"] == gateway.saved_fail_ssid:
                gateway.device_state = "disconnected"
                gateway.active_profile = ""
                gateway.ipv4 = ""
                for row in gateway.scan:
                    row["in_use"] = ""
                return 4, "", "Error: Connection activation failed.\\n"
            gateway.device_state = "connected"
            gateway.active_profile = profile_name
            gateway.ipv4 = gateway.home_ipv4
            first = True
            for row in gateway.scan:
                if row["ssid"] == profile["ssid"] and first:
                    row["in_use"] = "*"
                    first = False
                else:
                    row["in_use"] = ""
            return 0, "Connection successfully activated.\n", ""
        raise AssertionError("Unexpected exec command: " + command)

    def invoke_shell(self):
        return FakeChannel(self)

    def close(self):
        if not self.closed:
            self.closed = True
            self.gateway.active_connections -= 1


class FakeGateway:
    def __init__(self):
        self.iface = "wlP1p1s0"
        self.device_state = "connected"
        self.active_profile = "HomeNet"
        self.ipv4 = "10.0.0.25"
        self.home_ipv4 = "10.0.0.25"
        self.target_ipv4 = "10.0.0.88"
        self.saved_profiles = [
            {"name": "HomeNet", "uuid": "11111111-1111-1111-1111-111111111111", "ssid": "HomeNet"},
            {"name": "Spare", "uuid": "22222222-2222-2222-2222-222222222222", "ssid": "Spare"},
        ]
        self.scan = [
            {"in_use": "*", "ssid": "HomeNet", "dbm": -45, "signal": 87, "security": "WPA2"},
            {"in_use": "", "ssid": "Office5G", "dbm": -42, "signal": 92, "security": "WPA2"},
            {"in_use": "", "ssid": "Cafe:5G", "dbm": -40, "signal": 95, "security": "WPA1 WPA2"},
            {"in_use": "", "ssid": "Cafe:5G", "dbm": -75, "signal": 50, "security": "WPA3"},
            {"in_use": "", "ssid": "Back\\Slash", "dbm": -60, "signal": 66, "security": "WPA2 WPA3"},
            {"in_use": "", "ssid": "OpenNet", "dbm": -55, "signal": 70, "security": ""},
            {"in_use": "", "ssid": "WepNet", "dbm": -56, "signal": 68, "security": "WEP"},
            {"in_use": "", "ssid": "CorpNet", "dbm": -57, "signal": 67, "security": "WPA2 802.1X"},
            {"in_use": "", "ssid": "Wpa3Only", "dbm": -58, "signal": 65, "security": "WPA3"},
            {"in_use": "", "ssid": "", "dbm": -30, "signal": 99, "security": "WPA2"},
        ]
        self.gateway_connects = 0
        self.last_credentials = None
        self.exec_commands: list[tuple[str, str | None]] = []
        self.connect_commands: list[str] = []
        self.rollback_calls: list[str] = []
        self.activation_calls: list[str] = []
        self.saved_fail_ssid = ""
        self.sudo_connect_denied = False
        self.pty_lines: list[str] = []
        self.ss_output = (
            "State Recv-Q Send-Q Local Address:Port Peer Address:Port\n"
            "LISTEN 0 4096 0.0.0.0:22 0.0.0.0:*\n"
            "LISTEN 0 4096 [::]:22 [::]:*\n"
        )
        self.scan_plain_fail = False
        self.sudo_scan_denied = False
        self.nmcli_missing = False
        self.connect_mode = "success"
        self.prompt_wifi = True
        self.requires_sudo_prompt = True
        self.restore_fail = False
        self.active_connections = 0
        self.max_active_connections = 0

    def scan_output(self) -> str:
        lines = []
        for row in self.scan:
            lines.append(":".join([
                row["in_use"], terse_escape(row["ssid"]), str(row["dbm"]),
                str(row["signal"]), row["security"],
            ]))
        return "\n".join(lines) + "\n"

    def connect(self, username, password):
        self.gateway_connects += 1
        self.last_credentials = (username, password)
        self.active_connections += 1
        self.max_active_connections = max(self.max_active_connections, self.active_connections)
        # A tiny real sleep widens the race window for the serialization test.
        time.sleep(0.002)
        return FakeSession(self)


def backend_for(gateway, command_timeout=0.6, connect_wait=0.08, restore_wait=0.08):
    tmp = tempfile.TemporaryDirectory()
    probe_calls: list[tuple[str, int]] = []
    service = OrinWifi(
        transport=gateway,
        probe=lambda host, port: probe_calls.append((host, port)) or True,
        command_timeout=command_timeout, connect_wait=connect_wait, restore_wait=restore_wait,
        poll_interval=0.001, tcp_timeout=0.05, restore_timeout=0.4,
    )
    backend = Backend(tmp.name, vault=SecretVault(Path(tmp.name), "file"), launcher=None,
                      provisioner=False, orin_wifi=service, rdp_wake=False)
    backend.set_token("test-token")
    return tmp, backend, service, probe_calls


def request(backend, method, target, body=None):
    response = backend.handle(method, target, "test-token", None if body is None else json.dumps(body))
    return response.status, json.loads(response.body)


def add_record(backend, *, host="192.0.2.50", alias="Orin", username=SSH_USER,
               password=SSH_PASSWORD, auto_prepare=False):
    payload = {"host": host, "alias": alias, "username": username, "autoPrepare": auto_prepare}
    if password is not None:
        payload["password"] = password
    status, data = request(backend, "POST", "/api/records", payload)
    assert status == 201, data
    return data["record"]["id"]


class OrinWifiParsingTests(unittest.TestCase):
    def test_terse_unescapes_only_colon_and_backslash(self):
        self.assertEqual(split_terse("a\\:b:c\\\\d:"), ["a:b", "c\\d", ""])
        self.assertEqual(split_terse("Cafe\\:5G:-40:95:WPA2"), ["Cafe:5G", "-40", "95", "WPA2"])
        self.assertEqual(split_terse("plain\\q:value"), ["plain\\q", "value"])
        self.assertEqual(split_terse(""), [""])

    def test_device_status_and_dynamic_interface(self):
        rows = parse_device_status(
            "eth0:ethernet:connected:Wired\n"
            "wlP1p1s0:wifi:connected:Office\\:5G\n"
            "wlan1:wifi:disconnected:Old\n"
            "lo:loopback:unmanaged:\n"
        )
        self.assertEqual([row["iface"] for row in rows], ["eth0", "wlP1p1s0", "wlan1", "lo"])
        self.assertEqual(rows[1]["active_profile"], "Office:5G")
        device = select_wifi_device(rows)
        self.assertEqual((device["iface"], device["raw_state"]), ("wlP1p1s0", "connected"))
        self.assertEqual(map_network_state("connected"), "COMPLETED")
        self.assertEqual(map_network_state("disconnected"), "DISCONNECTED")
        self.assertEqual(map_network_state("connecting (getting IP configuration)"),
                         "CONNECTING_GETTING_IP_CONFIGURATION")
        fallback = select_wifi_device(parse_device_status("wlan1:wifi:disconnected:Old\n"))
        self.assertEqual(fallback["iface"], "wlan1")
        self.assertIsNone(select_wifi_device(parse_device_status("eth0:ethernet:connected:Wired\n")))

    def test_security_classification(self):
        expected = {
            "": ("开放网络", False),
            "--": ("开放网络", False),
            "WEP": ("WEP", False),
            "WPA2 802.1X": ("企业网络", False),
            "WPA1 WPA2 802.1X": ("企业网络", False),
            "SAE": ("WPA3", False),
            "WPA3": ("WPA3", False),
            "WPA3 802.1X": ("企业网络", False),
            "WPA": ("WPA", True),
            "WPA1": ("WPA", True),
            "WPA2": ("WPA2", True),
            "WPA1 WPA2": ("WPA2", True),
            "WPA2 WPA3": ("WPA2/WPA3", True),
            "WPA2-PSK-CCMP": ("WPA2", True),
            "WPA2 SAE": ("WPA2/WPA3", True),
            "UNKNOWN": ("未知网络", False),
        }
        for security, result in expected.items():
            with self.subTest(security=security):
                self.assertEqual(classify_security(security), result)

    def test_scan_fields_dedupe_and_flags(self):
        output = "\n".join([
            "*:Home\\:Net:-45:87:WPA2",
            ":Cafe\\:5G:-70:44:WPA3",
            ":Cafe\\:5G:-41:94:WPA1 WPA2",
            ":Back\\\\Slash:-60:66:WPA2 WPA3",
            ":: -30:99:WPA2".replace(": -30", ":-30"),
            ":Open:-55:70:",
            ":Wpa3Only:-58:65:WPA3",
        ]) + "\n"
        rows = parse_wifi_scan(output)
        self.assertEqual(len(rows), 6)
        self.assertTrue(rows[0]["active"])
        self.assertEqual((rows[0]["ssid"], rows[0]["dbm"], rows[0]["signal"]), ("Home:Net", -45, 87))
        self.assertEqual(rows[1]["ssid"], "Cafe:5G")
        self.assertEqual(rows[2]["security"], "WPA2")
        self.assertTrue(rows[2]["supported"])
        self.assertEqual(rows[3]["ssid"], "Back\\Slash")
        self.assertEqual(rows[3]["security"], "WPA2/WPA3")
        self.assertTrue(rows[3]["supported"])
        self.assertEqual(rows[4]["security"], "开放网络")
        self.assertFalse(rows[4]["supported"])
        self.assertEqual(rows[5]["supported"], False)
        networks = merge_networks(rows, {"Home:Net", "SavedOnly"}, "Home:Net")
        by_ssid = {network["ssid"]: network for network in networks}
        self.assertEqual(set(by_ssid), {"Home:Net", "Cafe:5G", "Back\\Slash", "Open", "Wpa3Only"})
        cafe = by_ssid["Cafe:5G"]
        self.assertEqual((cafe["dbm"], cafe["signal"], cafe["security"], cafe["supported"]),
                         (-41, 94, "WPA2", True))
        self.assertTrue(by_ssid["Home:Net"]["connected"])
        self.assertTrue(by_ssid["Home:Net"]["saved"])
        self.assertFalse(cafe["connected"])
        self.assertFalse(cafe["saved"])
        self.assertEqual(networks[0]["ssid"], "Home:Net")
        for network in networks:
            self.assertEqual(set(network), {"ssid", "dbm", "signal", "security", "saved", "connected", "supported"})
            self.assertNotIn("bssid", network)

    def test_signal_clamps_and_hidden_ssid_is_skipped(self):
        rows = parse_wifi_scan(":Weak:-95:3:WPA2\n:Strong:-20:150:WPA2\n:: -40:99:WPA2\n".replace(": -40", ":-40"))
        self.assertEqual([row["signal"] for row in rows], [3, 100])
        rows = parse_wifi_scan(":NoSignal:-50:--:WPA2\n:BadDbm:--:80:WPA2\n")
        self.assertEqual(len(rows), 1)
        self.assertEqual(rows[0]["signal"], 100)

    def test_ipv4_filtering_and_default_route_preference(self):
        addresses = "\n".join([
            "2: wlP1p1s0    inet 192.168.55.9/24 brd 192.168.55.255 scope global wlP1p1s0",
            "2: wlP1p1s0    inet 169.254.10.2/16 brd 169.254.255.255 scope link wlP1p1s0",
            "2: wlP1p1s0    inet 127.0.0.1/8 scope host lo",
            "2: wlP1p1s0    inet 10.20.0.7/24 brd 10.20.0.255 scope global wlP1p1s0",
            "2: wlP1p1s0    inet 10.30.0.8/24 brd 10.30.0.255 scope global wlP1p1s0",
            "4: docker0    inet 172.17.0.1/16 brd 172.17.255.255 scope global docker0",
            "5: veth12@if6    inet 172.18.0.1/16 scope global veth12",
        ]) + "\n"
        route = "default via 10.30.0.1 dev wlP1p1s0 proto dhcp src 10.30.0.8 metric 600\n"
        self.assertEqual(select_ipv4(addresses, route, "wlP1p1s0"), "10.30.0.8")
        route_without_src = "default via 10.30.0.1 dev wlP1p1s0 metric 600\n"
        self.assertEqual(select_ipv4(addresses, route_without_src, "wlP1p1s0"), "10.30.0.8")
        other_route = "default via 192.168.1.1 dev eth0 proto dhcp src 192.168.1.5\n"
        self.assertEqual(select_ipv4(addresses, other_route, "wlP1p1s0"), "10.20.0.7")
        self.assertEqual(select_ipv4("2: wlP1p1s0 inet 192.168.55.9/24 scope global wlP1p1s0\n", "", "wlP1p1s0"), "")
        self.assertEqual(select_ipv4("2: eth0 inet 10.0.0.5/24 scope global eth0\n", "", "wlP1p1s0"), "")

    def test_saved_profiles_and_ssid_parsing(self):
        profiles = parse_saved_profiles(
            "Home\\:Net:802-11-wireless:11111111-1111-1111-1111-111111111111\n"
            "Wired:802-3-ethernet:22222222-2222-2222-2222-222222222222\n"
            "Cafe:802-11-wireless:33333333-3333-3333-3333-333333333333\n"
            "Bad:802-11-wireless:../../etc/passwd\n"
        )
        self.assertEqual([p["name"] for p in profiles], ["Home:Net", "Cafe"])
        self.assertEqual(parse_profile_ssid("802-11-wireless.ssid:Cafe\\:5G\n"), "Cafe:5G")
        self.assertEqual(parse_profile_ssid("802-11-wireless.ssid:Plain\n"), "Plain")
        self.assertEqual(parse_profile_ssid(""), "")

    def test_ssh_listening_targets_wireless_address(self):
        listing = "\n".join([
            "State Recv-Q Send-Q Local Address:Port Peer Address:Port",
            "LISTEN 0 4096 127.0.0.1:22 0.0.0.0:*",
            "LISTEN 0 4096 192.168.55.1:22 0.0.0.0:*",
            "LISTEN 0 4096 10.0.0.25:22 0.0.0.0:*",
        ]) + "\n"
        self.assertTrue(parse_ssh_listening(listing, "10.0.0.25"))
        self.assertFalse(parse_ssh_listening(listing, "10.0.0.26"))
        self.assertFalse(parse_ssh_listening("LISTEN 0 4096 0.0.0.0:2222 0.0.0.0:*\n", "10.0.0.25"))
        self.assertFalse(parse_ssh_listening("LISTEN 0 4096 127.0.0.1:22 0.0.0.0:*\n", "10.0.0.25"))
        self.assertTrue(parse_ssh_listening("LISTEN 0 4096 0.0.0.0:22 0.0.0.0:*\n", "10.0.0.25"))
        self.assertTrue(parse_ssh_listening("LISTEN 0 4096 [::]:22 [::]:*\n", "10.0.0.25"))


class OrinWifiBackendTests(unittest.TestCase):
    def setUp(self):
        self.gateway = FakeGateway()
        tmp, self.backend, self.service, self.probes = backend_for(self.gateway)
        self.addCleanup(tmp.cleanup)
        self.record_id = add_record(self.backend)

    def records_text(self):
        return (Path(self.backend.data_dir) / "records.json").read_text(encoding="utf-8")

    def test_probe_snapshot_shape_and_read_only(self):
        records_before = self.records_text()
        status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-probe")
        self.assertEqual(status, 200, data)
        self.assertEqual(set(data), {"ok", "changed", "iface", "state", "ssid", "ipv4",
                                     "sshListening", "sshReachable", "networks"})
        self.assertEqual((data["ok"], data["changed"], data["iface"], data["state"]),
                         (True, False, "wlP1p1s0", "COMPLETED"))
        self.assertEqual((data["ssid"], data["ipv4"], data["sshListening"], data["sshReachable"]),
                         ("HomeNet", "10.0.0.25", True, True))
        self.assertEqual(self.probes, [("10.0.0.25", 22)])
        self.assertEqual(self.gateway.gateway_connects, 1)
        self.assertEqual(self.gateway.connect_commands, [])
        self.assertEqual(self.gateway.rollback_calls, [])
        self.assertEqual(self.gateway.saved_profiles[0]["name"], "HomeNet")
        self.assertEqual(self.records_text(), records_before)
        self.assertNotIn("sshHostKey", records_before)
        text = json.dumps(data, ensure_ascii=False)
        self.assertNotIn("bssid", text.lower())
        self.assertNotIn(WIFI_PASSWORD, text)
        self.assertNotIn(SSH_PASSWORD, text)
        log_text = self.backend.log_path.read_text(encoding="utf-8")
        self.assertNotIn(SSH_PASSWORD, log_text)
        self.assertNotIn(WIFI_PASSWORD, log_text)
        networks = {item["ssid"]: item for item in data["networks"]}
        self.assertEqual(set(networks), {"HomeNet", "Office5G", "Cafe:5G", "Back\\Slash",
                                         "OpenNet", "WepNet", "CorpNet", "Wpa3Only"})
        self.assertEqual(networks["Cafe:5G"]["dbm"], -40)
        self.assertEqual(networks["Cafe:5G"]["signal"], 95)
        self.assertEqual(networks["Cafe:5G"]["security"], "WPA2")
        self.assertTrue(networks["Back\\Slash"]["supported"])
        self.assertEqual(networks["Back\\Slash"]["security"], "WPA2/WPA3")
        for ssid in ("OpenNet", "WepNet", "CorpNet", "Wpa3Only"):
            self.assertFalse(networks[ssid]["supported"])
        self.assertTrue(networks["HomeNet"]["connected"])
        self.assertTrue(networks["HomeNet"]["saved"])
        self.assertFalse(networks["Office5G"]["connected"])
        self.assertTrue(networks["Office5G"]["supported"])
        # Empty object is accepted for probe as well.
        status, data2 = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-probe", {})
        self.assertEqual(status, 200, data2)
        self.assertEqual(data2, data)

    def test_probe_scan_sudo_fallback_and_sudo_denied(self):
        self.gateway.scan_plain_fail = True
        status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-probe")
        self.assertEqual(status, 200, data)
        sudo_calls = [(cmd, stdin) for cmd, stdin in self.gateway.exec_commands if cmd.startswith("sudo -S")]
        self.assertEqual(len(sudo_calls), 1)
        self.assertNotIn(SSH_PASSWORD, sudo_calls[0][0])
        self.assertEqual(sudo_calls[0][1], SSH_PASSWORD + "\n")
        self.gateway.exec_commands.clear()
        self.gateway.sudo_scan_denied = True
        status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-probe")
        self.assertEqual((status, data["error"]["code"]), (409, "ORIN_WIFI_SUDO_DENIED"))
        self.assertNotIn(SSH_PASSWORD, json.dumps(data, ensure_ascii=False))
        self.assertEqual(self.gateway.connect_commands, [])

    def test_missing_nmcli_reports_unsupported(self):
        self.gateway.nmcli_missing = True
        status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-probe")
        self.assertEqual((status, data["error"]["code"]), (409, "ORIN_WIFI_UNSUPPORTED"))
        sudo_calls = [(cmd, stdin) for cmd, stdin in self.gateway.exec_commands if cmd.startswith("sudo")]
        self.assertEqual(sudo_calls, [])
        status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-connect",
                               {"ssid": "Office5G", "password": WIFI_PASSWORD})
        self.assertEqual((status, data["error"]["code"]), (409, "ORIN_WIFI_UNSUPPORTED"))
        self.assertEqual(self.gateway.connect_commands, [])

    def test_wrong_kind_missing_record_and_login_required(self):
        status, data = request(self.backend, "POST", "/api/records", {
            "kind": "adb-vnc", "host": "RK-FAKE-01", "alias": "RK"})
        self.assertEqual(status, 201, data)
        rk_id = data["record"]["id"]
        for action in ("orin-wifi-probe", "orin-wifi-connect"):
            status, data = request(self.backend, "POST", f"/api/records/{rk_id}/{action}",
                                   {"ssid": "Office5G", "password": WIFI_PASSWORD})
            self.assertEqual((status, data["error"]["code"]), (409, "ORIN_WIFI_RDP_ONLY"))
        for action in ("orin-wifi-probe", "orin-wifi-connect"):
            status, data = request(self.backend, "POST", f"/api/records/missing-id/{action}",
                                   {"ssid": "Office5G", "password": WIFI_PASSWORD})
            self.assertEqual((status, data["error"]["code"]), (404, "NOT_FOUND"))
        no_password_id = add_record(self.backend, host="192.0.2.51", alias="NoPassword",
                                    username=SSH_USER, password=None)
        no_username_id = add_record(self.backend, host="192.0.2.52", alias="NoUsername",
                                    username="", password=SSH_PASSWORD)
        for rid in (no_password_id, no_username_id):
            for action in ("orin-wifi-probe", "orin-wifi-connect"):
                status, data = request(self.backend, "POST", f"/api/records/{rid}/{action}",
                                       {"ssid": "Office5G", "password": WIFI_PASSWORD})
                self.assertEqual((status, data["error"]["code"]), (409, "ORIN_WIFI_LOGIN_UNAVAILABLE"))
        self.assertEqual(self.gateway.gateway_connects, 0)
        self.assertEqual(self.gateway.connect_commands, [])

    def test_unreadable_saved_password_reports_login_unavailable(self):
        vault_key = Path(self.backend.data_dir) / "vault.key"
        vault_key.write_bytes(b"broken-key")
        for action, body in (("orin-wifi-probe", None),
                             ("orin-wifi-connect", {"ssid": "Office5G", "password": WIFI_PASSWORD})):
            with self.subTest(action=action):
                status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/{action}", body)
                self.assertEqual((status, data["error"]["code"]), (409, "ORIN_WIFI_LOGIN_UNAVAILABLE"))
                self.assertIn("重新保存密码", data["error"]["message"])
                serialized = json.dumps(data, ensure_ascii=False)
                self.assertNotIn(SSH_PASSWORD, serialized)
                self.assertNotIn(WIFI_PASSWORD, serialized)
        self.assertEqual(self.gateway.gateway_connects, 0)
        self.assertEqual(self.gateway.connect_commands, [])
        self.assertEqual(self.gateway.rollback_calls, [])

    def test_connect_success_changed_and_secret_never_in_argv_or_logs(self):
        records_before = self.records_text()
        status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-connect",
                               {"ssid": "Office5G", "password": WIFI_PASSWORD})
        self.assertEqual(status, 200, data)
        self.assertEqual((data["ok"], data["changed"], data["ssid"], data["state"], data["ipv4"]),
                         (True, True, "Office5G", "COMPLETED", "10.0.0.88"))
        self.assertEqual(self.gateway.gateway_connects, 1)
        self.assertEqual(self.gateway.active_profile, "Office5G")
        self.assertEqual(self.gateway.ipv4, "10.0.0.88")
        self.assertEqual(self.probes, [("10.0.0.88", 22)])
        self.assertEqual(self.gateway.rollback_calls, [])
        self.assertEqual(self.gateway.connect_commands, [
            "sudo -S -p 'RH_SUDO_PROMPT: ' env LC_ALL=C nmcli --ask device wifi connect Office5G"])
        self.assertNotIn("password", self.gateway.connect_commands[0].lower())
        for command, stdin in self.gateway.exec_commands:
            self.assertNotIn(SSH_PASSWORD, command)
            self.assertNotIn(WIFI_PASSWORD, command)
        self.assertIsNone(next((stdin for command, stdin in self.gateway.exec_commands
                                if WIFI_PASSWORD in (stdin or "")), None))
        self.assertEqual(self.records_text(), records_before)
        self.assertNotIn("sshHostKey", records_before)
        # Existing profiles are never deleted; NM may create/update the target profile.
        names = [profile["name"] for profile in self.gateway.saved_profiles]
        self.assertIn("HomeNet", names)
        self.assertIn("Spare", names)
        self.assertIn("Office5G", names)
        serialized = json.dumps(data, ensure_ascii=False)
        log_text = self.backend.log_path.read_text(encoding="utf-8")
        for secret in (SSH_PASSWORD, WIFI_PASSWORD):
            self.assertNotIn(secret, serialized)
            self.assertNotIn(secret, log_text)
        self.assertIn("ORIN_WIFI connect succeeded", log_text)

    def test_connect_can_succeed_without_nmcli_password_prompt(self):
        # Existing saved profile: nmcli may activate without asking for a PSK. The
        # pending password must not be written to the shell as a stray command.
        self.gateway.prompt_wifi = False
        self.gateway.requires_sudo_prompt = False
        status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-connect",
                               {"ssid": "Office5G", "password": WIFI_PASSWORD})
        self.assertEqual(status, 200, data)
        self.assertTrue(data["changed"])
        self.assertEqual(self.gateway.rollback_calls, [])
        # FakeChannel records every line sent to the pty; no secret line was sent.
        self.assertEqual(len(self.gateway.connect_commands), 1)
        for secret in (SSH_PASSWORD, WIFI_PASSWORD):
            self.assertFalse(any(secret in line for line in self.gateway.pty_lines))
        self.assertEqual(len(self.gateway.pty_lines), 2)
        self.assertTrue(self.gateway.pty_lines[0].startswith("stty -echo; rc=$?; printf"))
        self.assertTrue(self.gateway.pty_lines[1].startswith(self.gateway.connect_commands[0] + "; rc=$?; printf"))

    def test_same_ssid_with_lan_ipv4_is_idempotent(self):
        status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-connect",
                               {"ssid": "HomeNet", "password": ""})
        self.assertEqual(status, 200, data)
        self.assertEqual((data["changed"], data["ssid"], data["ipv4"], data["state"]),
                         (False, "HomeNet", "10.0.0.25", "COMPLETED"))
        self.assertEqual(self.gateway.gateway_connects, 1)
        self.assertEqual(self.gateway.connect_commands, [])
        self.assertEqual(self.gateway.rollback_calls, [])
        self.assertEqual(self.probes, [("10.0.0.25", 22)])

    def test_saved_network_activates_without_passphrase(self):
        status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-connect",
                               {"ssid": "Spare", "password": ""})
        self.assertEqual(status, 200, data)
        self.assertEqual((data["changed"], data["ssid"], data["state"]), (True, "Spare", "COMPLETED"))
        self.assertEqual(self.gateway.gateway_connects, 1)
        self.assertEqual(self.gateway.connect_commands, [])
        self.assertEqual(self.gateway.activation_calls, ["Spare"])
        self.assertEqual(self.gateway.rollback_calls, ["Spare"])
        self.assertEqual(self.gateway.pty_lines, [])
        commands = [command for command, _stdin in self.gateway.exec_commands]
        activation = [command for command in commands if "nmcli connection up id Spare" in command]
        self.assertEqual(len(activation), 1)
        self.assertTrue(all(SSH_PASSWORD not in command and WIFI_PASSWORD not in command
                            for command in commands))
        log_text = self.backend.log_path.read_text(encoding="utf-8")
        self.assertNotIn(SSH_PASSWORD, json.dumps(data, ensure_ascii=False) + log_text)
        self.assertNotIn(WIFI_PASSWORD, json.dumps(data, ensure_ascii=False) + log_text)

    def test_saved_network_failure_restores_previous_profile(self):
        self.gateway.saved_fail_ssid = "Spare"
        status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-connect",
                               {"ssid": "Spare", "password": ""})
        self.assertEqual((status, data["error"]["code"]), (502, "ORIN_WIFI_FAILED"))
        self.assertIn("无法连接已保存的 Wi‑Fi", data["error"]["message"])
        self.assertIn("已恢复原 Wi‑Fi 配置", data["error"]["message"])
        self.assertEqual(self.gateway.activation_calls, ["Spare", "HomeNet"])
        self.assertEqual((self.gateway.device_state, self.gateway.active_profile, self.gateway.ipv4),
                         ("connected", "HomeNet", "10.0.0.25"))
        self.assertEqual(self.gateway.connect_commands, [])
        self.assertNotIn(SSH_PASSWORD, json.dumps(data, ensure_ascii=False))

    def test_saved_network_sudo_denied_does_not_rollback(self):
        self.gateway.sudo_connect_denied = True
        status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-connect",
                               {"ssid": "Spare", "password": ""})
        self.assertEqual((status, data["error"]["code"]), (409, "ORIN_WIFI_SUDO_DENIED"))
        self.assertEqual((self.gateway.device_state, self.gateway.active_profile),
                         ("connected", "HomeNet"))
        self.assertEqual(self.gateway.rollback_calls, [])
        self.assertEqual(self.gateway.connect_commands, [])

    def test_password_and_network_validation_before_write(self):
        cases = [
            ({}, 400, "ORIN_WIFI_INVALID_NETWORK"),
            ({"ssid": "Office5G"}, 400, "ORIN_WIFI_PASSWORD_REQUIRED"),
            ({"ssid": "Office5G", "password": ""}, 400, "ORIN_WIFI_PASSWORD_REQUIRED"),
            ({"ssid": "Office5G", "password": "short"}, 400, "ORIN_WIFI_PASSWORD_REQUIRED"),
            ({"ssid": "Office5G", "password": "密码密码密码"}, 400, "ORIN_WIFI_PASSWORD_REQUIRED"),
            ({"ssid": "Office5G", "password": "a" * 64}, 400, "ORIN_WIFI_PASSWORD_REQUIRED"),
            ({"ssid": "Office5G", "password": "has\nnewline"}, 400, "ORIN_WIFI_PASSWORD_REQUIRED"),
            ({"ssid": "", "password": WIFI_PASSWORD}, 400, "ORIN_WIFI_INVALID_NETWORK"),
            ({"ssid": "x" * 33, "password": WIFI_PASSWORD}, 400, "ORIN_WIFI_INVALID_NETWORK"),
            ({"ssid": "bad\nssid", "password": WIFI_PASSWORD}, 400, "ORIN_WIFI_INVALID_NETWORK"),
        ]
        for body, status_expected, code in cases:
            with self.subTest(body=body):
                status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-connect", body)
                self.assertEqual((status, data["error"]["code"]), (status_expected, code))
                self.assertNotIn(WIFI_PASSWORD, json.dumps(data, ensure_ascii=False))
        # 新网络的空口令只有在读取目标是否已保存之后才能确定，期间不执行任何写入。
        self.assertEqual(self.gateway.gateway_connects, 2)
        self.assertEqual(self.gateway.activation_calls, [])
        self.assertEqual(self.gateway.rollback_calls, [])
        self.assertEqual(self.gateway.connect_commands, [])

    def test_connect_rejects_unsupported_security_and_unknown_ssid(self):
        for ssid in ("OpenNet", "WepNet", "CorpNet", "Wpa3Only"):
            with self.subTest(ssid=ssid):
                status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-connect",
                                       {"ssid": ssid, "password": WIFI_PASSWORD})
                self.assertEqual((status, data["error"]["code"]), (409, "ORIN_WIFI_UNSUPPORTED_SECURITY"))
        status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-connect",
                               {"ssid": "DoesNotExist", "password": WIFI_PASSWORD})
        self.assertEqual((status, data["error"]["code"]), (400, "ORIN_WIFI_INVALID_NETWORK"))
        self.assertEqual(self.gateway.connect_commands, [])
        self.assertEqual(self.gateway.rollback_calls, [])
        self.assertEqual([p["name"] for p in self.gateway.saved_profiles], ["HomeNet", "Spare"])

    def test_failed_connect_restores_previous_saved_profile(self):
        self.gateway.connect_mode = "fail_auth"
        before_profiles = [dict(profile) for profile in self.gateway.saved_profiles]
        status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-connect",
                               {"ssid": "Office5G", "password": WIFI_PASSWORD})
        self.assertEqual((status, data["error"]["code"]), (502, "ORIN_WIFI_FAILED"))
        self.assertIn("无法加入该 Wi‑Fi", data["error"]["message"])
        self.assertIn("已恢复原 Wi‑Fi 配置", data["error"]["message"])
        self.assertEqual(self.gateway.rollback_calls, ["HomeNet"])
        self.assertEqual((self.gateway.device_state, self.gateway.active_profile, self.gateway.ipv4),
                         ("connected", "HomeNet", "10.0.0.25"))
        self.assertEqual(self.gateway.saved_profiles, before_profiles)
        rollback_exec = [(cmd, stdin) for cmd, stdin in self.gateway.exec_commands
                         if cmd.startswith("sudo -S -p '' env LC_ALL=C nmcli connection up id ")]
        self.assertEqual(len(rollback_exec), 1)
        self.assertNotIn(SSH_PASSWORD, rollback_exec[0][0])
        self.assertNotIn(WIFI_PASSWORD, rollback_exec[0][0])
        self.assertEqual(rollback_exec[0][1], SSH_PASSWORD + "\n")
        serialized = json.dumps(data, ensure_ascii=False)
        log_text = self.backend.log_path.read_text(encoding="utf-8")
        for secret in (SSH_PASSWORD, WIFI_PASSWORD):
            self.assertNotIn(secret, serialized)
            self.assertNotIn(secret, log_text)
        self.assertIn("ORIN_WIFI connect failed", log_text)
        # Rollback uses only `connection up id`; nothing is deleted or modified.
        self.assertFalse(any("delete" in cmd or "connection modify" in cmd
                             for cmd, _stdin in self.gateway.exec_commands))

    def test_failed_connect_reports_restore_failure(self):
        self.gateway.connect_mode = "fail_generic"
        self.gateway.restore_fail = True
        status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-connect",
                               {"ssid": "Office5G", "password": WIFI_PASSWORD})
        self.assertEqual((status, data["error"]["code"]), (502, "ORIN_WIFI_FAILED"))
        self.assertIn("恢复原 Wi‑Fi 配置失败", data["error"]["message"])
        self.assertEqual(self.gateway.rollback_calls, ["HomeNet"])
        self.assertEqual(self.gateway.device_state, "disconnected")
        self.assertEqual([p["name"] for p in self.gateway.saved_profiles], ["HomeNet", "Spare"])
        self.assertNotIn(WIFI_PASSWORD, json.dumps(data, ensure_ascii=False))

    def test_failed_connect_without_saved_previous_profile_is_explicit(self):
        self.gateway.active_profile = "MysteryNet"
        self.gateway.saved_profiles = [{"name": "Spare", "uuid": "22222222-2222-2222-2222-222222222222",
                                        "ssid": "Spare"}]
        self.gateway.connect_mode = "fail_generic"
        status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-connect",
                               {"ssid": "Office5G", "password": WIFI_PASSWORD})
        self.assertEqual((status, data["error"]["code"]), (502, "ORIN_WIFI_FAILED"))
        self.assertIn("无法确认切换前的已保存 Wi‑Fi 配置", data["error"]["message"])
        self.assertEqual(self.gateway.rollback_calls, [])

    def test_failed_connect_without_prior_connection_does_not_rollback(self):
        self.gateway.device_state = "disconnected"
        self.gateway.active_profile = ""
        self.gateway.ipv4 = ""
        for row in self.gateway.scan:
            row["in_use"] = ""
        self.gateway.connect_mode = "fail_auth"
        status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-connect",
                               {"ssid": "Office5G", "password": WIFI_PASSWORD})
        self.assertEqual((status, data["error"]["code"]), (502, "ORIN_WIFI_FAILED"))
        self.assertNotIn("恢复原", data["error"]["message"])
        self.assertEqual(self.gateway.rollback_calls, [])

    def test_connect_timeout_is_bounded_and_rolls_back(self):
        tmp, backend, _service, _probes = backend_for(self.gateway, command_timeout=0.06)
        self.addCleanup(tmp.cleanup)
        backend.set_token("test-token")
        rid = add_record(backend)
        self.gateway.connect_mode = "timeout"
        started = time.monotonic()
        status, data = request(backend, "POST", f"/api/records/{rid}/orin-wifi-connect",
                               {"ssid": "Office5G", "password": WIFI_PASSWORD})
        elapsed = time.monotonic() - started
        self.assertEqual((status, data["error"]["code"]), (504, "ORIN_WIFI_TIMEOUT"))
        self.assertIn("已恢复原 Wi‑Fi 配置", data["error"]["message"])
        self.assertLess(elapsed, 2.0)
        self.assertEqual(self.gateway.rollback_calls, ["HomeNet"])
        self.assertEqual(self.gateway.active_profile, "HomeNet")

    def test_connect_without_lan_ipv4_is_not_reported_as_success(self):
        self.gateway.connect_mode = "fail_no_ipv4"
        status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-connect",
                               {"ssid": "Office5G", "password": WIFI_PASSWORD})
        self.assertEqual((status, data["error"]["code"]), (504, "ORIN_WIFI_TIMEOUT"))
        self.assertIn("IPv4", data["error"]["message"])
        self.assertIn("已恢复原 Wi‑Fi 配置", data["error"]["message"])
        self.assertEqual(self.gateway.rollback_calls, ["HomeNet"])
        self.assertEqual(self.gateway.active_profile, "HomeNet")

    def test_sudo_denied_during_connect_does_not_write(self):
        self.gateway.connect_mode = "sudo_denied"
        status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-connect",
                               {"ssid": "Office5G", "password": WIFI_PASSWORD})
        self.assertEqual((status, data["error"]["code"]), (409, "ORIN_WIFI_SUDO_DENIED"))
        self.assertEqual(self.gateway.rollback_calls, [])
        self.assertEqual(self.gateway.saved_profiles[0]["name"], "HomeNet")
        self.assertNotIn(SSH_PASSWORD, json.dumps(data, ensure_ascii=False))
        self.assertNotIn(WIFI_PASSWORD, json.dumps(data, ensure_ascii=False))

    def test_orin_operations_are_serialized(self):
        errors = []

        def worker():
            try:
                status, data = request(self.backend, "POST", f"/api/records/{self.record_id}/orin-wifi-probe")
                if status != 200:
                    errors.append(data)
            except Exception as exc:  # pragma: no cover - only reached on a test bug
                errors.append(repr(exc))

        threads = [threading.Thread(target=worker) for _ in range(3)]
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join(timeout=5)
        self.assertFalse(any(thread.is_alive() for thread in threads))
        self.assertEqual(errors, [])
        self.assertEqual(self.gateway.gateway_connects, 3)
        self.assertEqual(self.gateway.max_active_connections, 1)

    def test_paramiko_gateway_uses_fixed_usb_host_and_temporary_host_key(self):
        events = []

        class AuthenticationException(Exception):
            pass

        class SSHException(Exception):
            pass

        class FakePolicy:
            pass

        class FakeClient:
            def __init__(self):
                self.closed = False
                self.policy = None

            def set_missing_host_key_policy(self, policy):
                self.policy = policy

            def connect(self, **kwargs):
                events.append(("connect", kwargs, isinstance(self.policy, FakePolicy)))

            def close(self):
                self.closed = True

            def save_host_keys(self, *_args, **_kwargs):
                events.append(("save_host_keys",))

        clients = []

        def make_client():
            client = FakeClient()
            clients.append(client)
            return client

        fake_paramiko = type("FakeParamiko", (), {
            "SSHClient": staticmethod(make_client), "AutoAddPolicy": FakePolicy,
            "AuthenticationException": AuthenticationException, "SSHException": SSHException,
        })
        gateway = ParamikoSshGateway()
        old = sys.modules.get("paramiko")
        sys.modules["paramiko"] = fake_paramiko
        try:
            gateway.connect(SSH_USER, SSH_PASSWORD)
        finally:
            if old is None:
                sys.modules.pop("paramiko", None)
            else:
                sys.modules["paramiko"] = old
        self.assertEqual(len(events), 1)
        kind, kwargs, temporary_key = events[0]
        self.assertEqual(kind, "connect")
        self.assertEqual((kwargs["hostname"], kwargs["port"], kwargs["username"], kwargs["password"]),
                         ("192.168.55.1", 22, SSH_USER, SSH_PASSWORD))
        self.assertEqual(kwargs["timeout"], 8.0)
        self.assertFalse(kwargs["look_for_keys"])
        self.assertFalse(kwargs["allow_agent"])
        self.assertTrue(temporary_key)

        class AuthFailClient(FakeClient):
            def connect(self, **kwargs):
                raise AuthenticationException("denied")

        fake_auth_fail = type("FakeParamikoAuthFail", (), {
            "SSHClient": staticmethod(AuthFailClient), "AutoAddPolicy": FakePolicy,
            "AuthenticationException": AuthenticationException, "SSHException": SSHException,
        })
        sys.modules["paramiko"] = fake_auth_fail
        try:
            with self.assertRaises(OrinWifiError) as caught:
                gateway.connect(SSH_USER, "wrong")
        finally:
            if old is None:
                sys.modules.pop("paramiko", None)
            else:
                sys.modules["paramiko"] = old
        self.assertEqual((caught.exception.status, caught.exception.code), (422, "ORIN_WIFI_LOGIN_FAILED"))
        self.assertNotIn("wrong", str(caught.exception))


if __name__ == "__main__":
    unittest.main(verbosity=2)
