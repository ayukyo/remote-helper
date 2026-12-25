from __future__ import annotations

import copy
import json
import tempfile
import threading
import time
import unittest
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from types import SimpleNamespace

from remote_helper.adb_vnc import AdbVncError
from remote_helper.backend import Backend
from remote_helper.discovery import (
    UsbDiscovery,
    classify_adb_devices,
    classify_network_adapters,
    enumerate_usb_network_adapters,
    is_usb_network_description,
    parse_adb_devices,
)
from remote_helper.vault import SecretVault


LISTING = (
    "* daemon started successfully\n"
    "List of devices attached\n"
    "7998RKUSBGEN\tdevice usb:1-1 product:rk3576_rk3588 model:Rockchip_RK3576 device:rk3576 transport:usb\n"
    "lockedsn\tunauthorized usb:1-1 transport:usb\n"
    "offlinesn\toffline usb:1-2 transport:usb\n"
    "nosudousb\tno permissions (missing udev rules?) usb:1-3 transport:usb\n"
    "unknownrk\tdevice model:RK3588 usb:1-4 transport:usb\n"
    "otherusb\tdevice model:GenericAndroid usb:1-5 transport:usb\n"
    "192.0.2.55:5555\tdevice product:wifi model:Remote device:wifi\n"
    "emulator-5554\tdevice product:sdk\n"
    "bad serial; rm -rf\tdevice usb:1-6\n"
)


class FakeConnector:
    def __init__(self, dispatch):
        self.dispatch = dispatch
        self.calls = []

    def _discovery_execute(self, args, timeout, action):
        self.calls.append((list(args), timeout, action))
        return self.dispatch(args)


def adb_ok(stdout):
    return SimpleNamespace(exitcode=0, stdout=stdout, stderr="")


class DiscoveryParsingTests(unittest.TestCase):
    def test_adb_listing_filters_non_usb_and_malformed_rows(self):
        rows = parse_adb_devices(LISTING)
        self.assertEqual([row["serial"] for row in rows], [
            "7998RKUSBGEN", "lockedsn", "offlinesn", "nosudousb", "unknownrk", "otherusb",
        ])
        self.assertEqual(rows[0]["state"], "device")
        self.assertEqual(rows[0]["attrs"]["usb"], "1-1")
        self.assertEqual(rows[3]["state"], "no-permissions")
        self.assertEqual(parse_adb_devices(""), [])
        self.assertEqual(parse_adb_devices("List of devices attached\n\n"), [])

    def test_adb_roles_and_one_unreadable_platform_does_not_hide_others(self):
        warnings = []

        def dispatch(args):
            if args == ["devices", "-l"]:
                return adb_ok(LISTING)
            if args[:4] == ["-s", "unknownrk", "shell", "getprop"]:
                return adb_ok("rk3588\n")
            if args[:4] == ["-s", "otherusb", "shell", "getprop"]:
                raise AdbVncError(502, "ADB_TIMEOUT", "getprop timed out")
            raise AssertionError("unexpected command: %r" % (args,))

        connector = FakeConnector(dispatch)
        discovery = UsbDiscovery(connector, adapter_enumerator=lambda: [], port_probe=lambda *_: False)
        result = discovery.discover()
        devices = {item["id"]: item for item in result["devices"]}
        self.assertEqual(len(devices), 6)
        self.assertEqual((devices["adb:7998RKUSBGEN"]["device_type"], devices["adb:7998RKUSBGEN"]["available"]), ("rk3576", True))
        self.assertEqual(devices["adb:unknownrk"]["device_type"], "rk-other")
        self.assertEqual(devices["adb:otherusb"]["status"], "unsupported")
        self.assertEqual(devices["adb:lockedsn"]["status"], "unauthorized")
        self.assertEqual(devices["adb:offlinesn"]["status"], "offline")
        self.assertEqual(devices["adb:nosudousb"]["status"], "no-permissions")
        self.assertFalse(devices["adb:nosudousb"]["available"])
        self.assertIn("ADB_PLATFORM_UNREADABLE", [warning["code"] for warning in result["warnings"]])
        # Read-only listing never opens a session or asks for a VNC port forward.
        joined = [" ".join(args) for args, _, _ in connector.calls]
        self.assertFalse(any("forward" in line or "get-state" in line for line in joined))

    def test_only_rk3576_is_auto_available(self):
        rows = parse_adb_devices(LISTING)
        devices = {item["id"]: item for item in classify_adb_devices(rows, lambda serial: "rk3576" if serial == "otherusb" else "")}
        self.assertEqual(devices["adb:otherusb"]["device_type"], "rk3576")
        self.assertTrue(devices["adb:otherusb"]["available"])
        self.assertEqual(devices["adb:unknownrk"]["device_type"], "rk-other")
        self.assertFalse(devices["adb:unknownrk"]["available"])


class DiscoveryNetworkTests(unittest.TestCase):
    def test_spaced_cdc_and_remote_ndis_names_match_without_generic_lan_false_positives(self):
        for description in ("CDC NCM", "CDC - NCM", "CDC ECM", "CDC Ethernet",
                            "Remote NDIS based Internet Sharing Device", "USB GbE", "远程 NDIS 兼容设备"):
            self.assertTrue(is_usb_network_description(description), description)
        for description in ("Intel(R) Wi-Fi 6 AX201", "Realtek PCIe GbE Family Controller",
                            "Hyper-V Virtual Ethernet Adapter", "Apple Mobile Device Ethernet"):
            self.assertFalse(is_usb_network_description(description), description)

    def test_nvidia_generic_unreachable_self_and_duplicate_gateway(self):
        warnings = []
        probes = []
        adapters = [
            {"id": "n1", "name": "Orin", "description": "NVIDIA USB NCM", "addresses": ["192.168.55.100"], "gateway": "192.168.55.1"},
            {"id": "n2", "name": "Orin backup", "description": "NVIDIA USB NCM Backup", "addresses": ["192.168.55.101"], "gateway": "192.168.55.1"},
            {"id": "u1", "name": "USB ethernet", "description": "USB GbE", "addresses": ["192.168.77.2"], "gateway": "192.168.77.1"},
            {"id": "u2", "name": "Unknown modem", "description": "RNDIS Gadget", "addresses": ["10.20.30.2"], "gateway": "10.20.30.1"},
            {"id": "u3", "name": "Self", "description": "CDC ECM", "addresses": ["172.16.8.1"], "gateway": "172.16.8.1"},
            {"id": "u4", "name": "No gateway", "description": "USB Ethernet", "addresses": ["172.16.9.2"], "gateway": ""},
        ]

        def probe(host, port):
            self.assertEqual(port, 3389)
            probes.append(host)
            return host in ("192.168.55.1", "192.168.77.1")

        devices = classify_network_adapters(adapters, probe, warnings)
        self.assertEqual(len(devices), 3)
        devices = {item["id"]: item for item in devices}
        orin = devices["usb-net:192.168.55.1"]
        self.assertEqual((orin["device_type"], orin["kind"], orin["available"], orin["status"], orin["reachable"]),
                         ("orin-usb", "rdp", True, "ready", True))
        self.assertEqual(orin["note"].count(" / "), 1)
        generic = devices["usb-net:192.168.77.1"]
        self.assertEqual((generic["device_type"], generic["status"], generic["suggested_alias"]), ("usb-rdp", "ready", ""))
        unknown = devices["usb-net:10.20.30.1"]
        self.assertEqual((unknown["device_type"], unknown["status"], unknown["available"]), ("usb-network", "unrecognized", False))
        self.assertEqual([w["code"] for w in warnings].count("USB_NETWORK_SHARED_TARGET"), 1)
        self.assertEqual([w["code"] for w in warnings].count("USB_NETWORK_NO_ADDRESS"), 2)
        self.assertEqual(probes[-1], "10.20.30.1")

    def test_nvidia_subnet_fallback_and_probe_exception(self):
        warnings = []
        probes = []

        def probe(host, port):
            probes.append((host, port))
            raise OSError("network is unreachable")

        devices = classify_network_adapters([{
            "id": "orn", "name": "Orin", "description": "Remote USB RNDIS", "addresses": ["192.168.55.200"], "gateway": "",
        }], probe, warnings)
        self.assertEqual(probes, [("192.168.55.1", 3389)])
        self.assertEqual((devices[0]["device_type"], devices[0]["status"], devices[0]["available"]),
                         ("orin-usb", "rdp-unreachable", True))
        self.assertEqual(warnings, [])

    def test_adb_and_network_failures_are_reported_independently(self):
        def unavailable(*_):
            raise FileNotFoundError("adb missing")

        def bad_adapters():
            raise OSError("no network API")

        result = UsbDiscovery(FakeConnector(unavailable), adapter_enumerator=bad_adapters).discover()
        self.assertEqual(result["devices"], [])
        self.assertEqual({w["code"] for w in result["warnings"]}, {"ADB_DISCOVERY_FAILED", "USB_NETWORK_ENUM_FAILED"})

        def nonzero(_):
            return SimpleNamespace(exitcode=1, stdout="", stderr="adb server could not start")

        result = UsbDiscovery(FakeConnector(nonzero), adapter_enumerator=lambda: []).discover()
        self.assertEqual(result["devices"], [])
        failure = next(w for w in result["warnings"] if w["code"] == "ADB_DISCOVERY_FAILED")
        self.assertIn("could not start", failure["message"])

        def no_daemon(_):
            raise AdbVncError(500, "ADB_UNAVAILABLE", "adb not executable")

        result = UsbDiscovery(FakeConnector(no_daemon), adapter_enumerator=lambda: []).discover()
        self.assertEqual(result["warnings"][0]["code"], "ADB_UNAVAILABLE")
        self.assertIsInstance(enumerate_usb_network_adapters(), list)


class FakeDiscovery:
    def __init__(self):
        self.calls = 0
        self.candidates = [
            {
                "id": "usb-net:192.168.55.1", "transport": "usb-network", "kind": "rdp",
                "device_type": "orin-usb", "host": "192.168.55.1", "address": "192.168.55.1",
                "port": 3389, "available": True, "status": "ready", "reachable": True,
                "suggested_alias": "Orin USB", "note": "NVIDIA USB NCM",
            },
            {
                "id": "adb:RKUpper", "transport": "adb", "kind": "adb-vnc",
                "device_type": "rk3576", "host": "RKUpper", "address": "RKUpper",
                "port": 5900, "available": True, "status": "ready", "reachable": True,
                "suggested_alias": "RKUpper", "note": "RKUpper",
            },
        ]

    def discover(self):
        self.calls += 1
        return {"devices": copy.deepcopy(self.candidates), "warnings": []}


class DiscoveryBackendTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.launches = []
        self.opened = []
        self.discovery = FakeDiscovery()
        self.backend = Backend(
            self.tmp.name, vault=SecretVault(Path(self.tmp.name), "file"),
            launcher=SimpleNamespace(public_command=lambda *a, **k: "xfreerdp", launch=lambda *a: self.launches.append(a)),
            provisioner=False, opener=self.opened.append, discovery=self.discovery,
            adb_vnc=SimpleNamespace(close_all=lambda: None),
        )
        self.backend.set_token("test-token")

    def call(self, method, target, body=None, token="test-token"):
        response = self.backend.handle(method, target, token, None if body is None else json.dumps(body))
        return response.status, json.loads(response.body)

    def add(self, **fields):
        return self.call("POST", "/api/records", fields)

    def test_discovery_hints_and_no_session_side_effects(self):
        status, data = self.call("POST", "/api/usb-discovery")
        self.assertEqual(status, 200)
        self.assertEqual(len(data["devices"]), 2)
        self.assertTrue(all(candidate["duplicateOf"] is None for candidate in data["devices"]))
        self.assertEqual((self.launches, self.opened, self.backend._state["records"]), ([], [], []))
        self.assertEqual(self.call("POST", "/api/usb-discovery", token="wrong")[0], 401)

        status, created = self.add(alias="Orin NX USB", host="192.168.55.1")
        self.assertEqual(status, 201)
        rid = created["record"]["id"]
        status, data = self.call("POST", "/api/usb-discovery")
        rdp = next(item for item in data["devices"] if item["id"] == "usb-net:192.168.55.1")
        self.assertEqual(rdp["duplicateOf"], {"id": rid, "alias": "Orin NX USB", "host": "192.168.55.1", "port": 3389})
        status, duplicate = self.add(alias="Duplicate", host="192.168.55.1.")
        self.assertEqual((status, duplicate["error"]["code"]), (409, "DUPLICATE_CONNECTION"))
        self.assertIn("Orin NX USB", duplicate["error"]["message"])
        self.assertEqual(self.add(alias="Other port", host="192.168.55.1", port=3390)[0], 201)
        self.assertEqual((self.launches, self.opened), ([], []))

    def test_adb_duplicate_hints_preserve_serial_case_sensitivity(self):
        status, created = self.add(kind="adb-vnc", alias="RK upper", host="RKUpper")
        self.assertEqual(status, 201)
        rid = created["record"]["id"]
        status, data = self.call("POST", "/api/usb-discovery")
        adb = next(item for item in data["devices"] if item["id"] == "adb:RKUpper")
        self.assertEqual(adb["duplicateOf"]["id"], rid)
        self.assertEqual(self.add(kind="adb-vnc", alias="same serial", host="RKUpper")[0], 409)
        # Serial is opaque: a different case is a different identifier, matching Windows.
        self.assertEqual(self.add(kind="adb-vnc", alias="RK lower", host="rkupper")[0], 201)
        self.assertEqual(self.add(kind="adb-vnc", alias="lower again", host="rkupper")[0], 409)
        self.assertEqual(self.add(kind="adb-vnc", alias="dot suffix", host="RKUpper.")[0], 201)

    def test_slow_discovery_does_not_block_records_and_invalid_auth_never_scans(self):
        self.assertEqual(self.call("POST", "/api/usb-discovery", token="wrong")[0], 401)
        self.assertEqual(self.discovery.calls, 0)
        entered = threading.Event()
        release = threading.Event()

        def slow_discovery():
            entered.set()
            if not release.wait(8):
                raise TimeoutError("test did not release discovery")
            return {"devices": copy.deepcopy(self.discovery.candidates), "warnings": []}

        self.discovery.discover = slow_discovery
        with ThreadPoolExecutor(max_workers=2) as pool:
            pending = pool.submit(self.call, "POST", "/api/usb-discovery")
            try:
                self.assertTrue(entered.wait(2), "discovery did not start")
                started = time.monotonic()
                status, created = self.add(alias="Still responsive", host="192.168.55.1")
                elapsed = time.monotonic() - started
                self.assertEqual(status, 201)
                self.assertLess(elapsed, 1.0, "record save waited for discovery")
                self.assertTrue(pending.done() is False)
            finally:
                release.set()
            status, data = pending.result(timeout=5)
        self.assertEqual(status, 200)
        self.assertEqual(len(data["devices"]), 2)
        # The slow scan's duplicate hints are computed against records saved while it ran.
        self.assertEqual(len(self.backend._state["records"]), 1)
        rdp = next(item for item in data["devices"] if item["id"] == "usb-net:192.168.55.1")
        self.assertEqual(rdp["duplicateOf"]["id"], created["record"]["id"])

    def test_edit_restore_and_ipv6_duplicate_contract(self):
        status, one = self.add(alias="One", host="[2001:DB8::1]", port=3390)
        self.assertEqual(status, 201)
        one_id = one["record"]["id"]
        self.assertEqual(self.add(alias="Two", host="2001:db8:0:0::1", port=3390)[0], 409)
        status, three = self.add(alias="Three", host="other.example.")
        self.assertEqual(status, 201)
        three_id = three["record"]["id"]
        self.assertEqual(self.add(alias="Four", host="OTHER.EXAMPLE")[0], 409)
        status, rejected = self.call("PUT", "/api/records/" + three_id, {"host": "[2001:db8::1]", "port": 3390})
        self.assertEqual((status, rejected["error"]["code"]), (409, "DUPLICATE_CONNECTION"))
        _, bootstrap = self.call("GET", "/api/bootstrap")
        original = next(item for item in bootstrap["records"] if item["id"] == three_id)
        self.assertEqual((original["host"], original["alias"], original["port"]), ("other.example.", "Three", 3389))

        self.assertEqual(self.call("DELETE", "/api/records/" + three_id)[0], 200)
        status, replacement = self.add(alias="Replacement", host="OTHER.EXAMPLE")
        self.assertEqual(status, 201)
        replacement_id = replacement["record"]["id"]
        # A rejected undo must not consume it; retrying after freeing the endpoint succeeds.
        self.assertEqual(self.call("POST", "/api/records/" + three_id + "/restore")[0], 409)
        self.assertEqual(self.call("POST", "/api/records/" + three_id + "/restore")[0], 409)
        self.assertEqual(self.call("DELETE", "/api/records/" + replacement_id)[0], 200)
        status, restored = self.call("POST", "/api/records/" + three_id + "/restore")
        self.assertEqual((status, restored["record"]["id"]), (200, three_id))
        self.assertEqual(self.call("POST", "/api/records/" + three_id + "/restore")[0], 404)
        self.assertEqual(self.call("DELETE", "/api/records/" + one_id)[0], 200)
        self.assertEqual(self.call("POST", "/api/records/" + one_id + "/restore")[0], 200)


if __name__ == "__main__":
    unittest.main()
