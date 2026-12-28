from __future__ import annotations

import base64
import hashlib
import io
import json
import sys
import tempfile
import types
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
from remote_helper.backend import Backend
from remote_helper.device_info import DeviceInfoError, DeviceInfoService, _build_report, _parse_probe
from remote_helper.vault import SecretVault

SAMPLE = "\n".join([
    "hostname=orin-nx-47", "os=Ubuntu 22.04.4 LTS", "kernel=5.15.148-tegra", "arch=aarch64",
    "l4t=35.6.0", "model=Jetson Orin NX 16GB", "board=OrinNX; OrinNX; unknown", "cpu_cores=8",
    "cpu_model=ARMv8 Processor rev 1 (v8l)", "mem_kb=16384000", "disk_total_kb=119000000",
    "disk_used_kb=47600000", "uptime_sec=90061", "ip=192.0.2.47", "serial=SHOULD_NOT_SURFACE", "probe=ok",
])


class FakeAdb:
    def __init__(self, stdout=SAMPLE, exitcode=0):
        self.stdout = stdout
        self.exitcode = exitcode
        self.calls = []

    def _discovery_execute(self, args, timeout, action):
        self.calls.append((list(args), timeout, action))
        return types.SimpleNamespace(exitcode=self.exitcode, stdout=self.stdout)


class FakeProvisioner:
    def __init__(self, keys=None):
        self.host_keys = dict(keys or {})
        self.pins = []

    def _pin(self, host, fingerprint):
        self.pins.append((host, fingerprint))
        self.host_keys[host] = fingerprint


class FakeKey:
    def __init__(self, raw):
        self.raw = raw

    def asbytes(self):
        return self.raw


class FakeChannel:
    def __init__(self, data, exitcode):
        self.data = data
        self.exitcode = exitcode
        self.timeout = None

    def settimeout(self, value):
        self.timeout = value

    def recv_exit_status(self):
        return self.exitcode


class FakeStdout:
    def __init__(self, data, exitcode):
        self.data = data
        self.channel = FakeChannel(data, exitcode)

    def read(self):
        return self.data


class FakeSsh:
    instances = []
    key_raw = b"orin-host-key"
    output = SAMPLE.encode()
    exitcode = 0
    connect_error = None

    def __init__(self):
        self.connect_args = None
        self.command = None
        self.closed = False
        self.policy = None
        FakeSsh.instances.append(self)

    def set_missing_host_key_policy(self, policy):
        self.policy = policy

    def connect(self, **kwargs):
        self.connect_args = kwargs
        if FakeSsh.connect_error is not None:
            raise FakeSsh.connect_error
        self.policy.missing_host_key(self, kwargs["hostname"], FakeKey(self.key_raw))

    def get_transport(self):
        return self

    def get_remote_server_key(self):
        return FakeKey(self.key_raw)

    def exec_command(self, command, timeout=None):
        self.command = command
        self.exec_timeout = timeout
        return io.BytesIO(), FakeStdout(self.output, self.exitcode), io.BytesIO()

    def close(self):
        self.closed = True


def fake_paramiko():
    return types.SimpleNamespace(MissingHostKeyPolicy=object, SSHClient=FakeSsh)


def fingerprint(raw):
    return "SHA256:" + base64.b64encode(hashlib.sha256(raw).digest()).decode().rstrip("=")


class DeviceInfoServiceTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.adb = FakeAdb()
        self.prov = FakeProvisioner()
        self.service = DeviceInfoService(self.adb, self.prov)
        FakeSsh.instances = []
        FakeSsh.connect_error = None
        FakeSsh.output = SAMPLE.encode()
        FakeSsh.exitcode = 0
        self.paramiko = mock.patch.dict(sys.modules, {"paramiko": fake_paramiko()})
        self.paramiko.start()
        self.addCleanup(self.paramiko.stop)

    def test_adb_vnc_serial_command_report_and_schema(self):
        report = self.service.collect({"kind": "adb-vnc", "host": "0123456789ABCDEF"}, None)
        self.assertEqual(report["transport"], "ADB")
        self.assertEqual(report["warnings"], [])
        self.assertEqual([s["id"] for s in report["sections"]], ["identity", "system", "hardware", "network", "connection"])
        args, timeout, action = self.adb.calls[0]
        self.assertEqual(args[:3], ["-s", "0123456789ABCDEF", "shell"])
        self.assertIn("base64 -d | sh", args[3])
        self.assertEqual(timeout, 25.0)
        self.assertEqual(action, "读取设备信息")
        self.assertNotIn("SHOULD_NOT_SURFACE", json.dumps(report))
        hardware = report["sections"][2]["items"]
        self.assertEqual(hardware[0]["value"], "8 × ARMv8 Processor rev 1 (v8l)")
        self.assertEqual(hardware[2]["value"], "45.4 / 113.5 GiB (40%)")
        self.assertIn("1d 01:01:01", json.dumps(report))
        self.assertIn("Jetson Orin NX 16GB", json.dumps(report, ensure_ascii=False))

    def test_ssh_success_uses_port_22_password_without_keys_or_agent_and_pins_first_key(self):
        report = self.service.collect({"kind": "rdp", "host": "192.0.2.47", "port": 3389, "username": "orbbec"}, "Pa55word!")
        self.assertEqual(report["transport"], "SSH")
        self.assertIn("orbbec@192.0.2.47:22", json.dumps(report))
        self.assertEqual(self.adb.calls, [])
        client = FakeSsh.instances[0]
        self.assertEqual(client.connect_args["port"], 22)
        self.assertEqual(client.connect_args["password"], "Pa55word!")
        self.assertFalse(client.connect_args["look_for_keys"])
        self.assertFalse(client.connect_args["allow_agent"])
        self.assertEqual(self.prov.pins, [("192.0.2.47", fingerprint(FakeSsh.key_raw))])
        self.assertIn("base64 -d | sh", client.command)
        self.assertEqual(client.exec_timeout, 25)
        self.assertEqual(client.closed, True)
        self.assertNotIn("Pa55word!", json.dumps(report))

    def test_host_key_change_refuses_without_adb_fallback(self):
        self.prov.host_keys["192.0.2.47"] = "SHA256:existing"
        with self.assertRaises(DeviceInfoError) as caught:
            self.service.collect({"kind": "rdp", "host": "192.0.2.47", "port": 3389, "username": "orbbec"}, "secret")
        self.assertEqual(caught.exception.code, "DEVICE_INFO_HOST_KEY_CHANGED")
        self.assertEqual(self.adb.calls, [])
        self.assertEqual(self.prov.pins, [])
        self.assertEqual(FakeSsh.instances[0].closed, True)

    def test_missing_password_or_ssh_failure_falls_back_only_same_host_5555_with_warning(self):
        report = self.service.collect({"kind": "rdp", "host": "192.0.2.47", "username": "orbbec"}, "")
        self.assertEqual(report["warnings"], ["SSH_CREDENTIALS_MISSING"])
        self.assertEqual(self.adb.calls[0][0][1], "192.0.2.47:5555")
        self.assertEqual(report["transport"], "ADB")
        FakeSsh.connect_error = OSError("offline")
        report = self.service.collect({"kind": "rdp", "host": "192.0.2.47", "port": 3389, "username": "orbbec"}, "saved")
        self.assertEqual(report["warnings"], ["DEVICE_INFO_SSH_FAILED"])
        self.assertEqual(self.adb.calls[1][0][1], "192.0.2.47:5555")

    def test_incomplete_malformed_or_failed_probe_never_returns_placeholder_report(self):
        for raw in ["probe=ok\n", "kernel=6.1\narch=arm64\n", "kernel=6.1\narch=arm64\nprobe=fail\n"]:
            with self.assertRaises(DeviceInfoError) as caught:
                _parse_probe(raw)
            self.assertEqual(caught.exception.code, "DEVICE_INFO_INCOMPLETE")
        self.assertEqual(_parse_probe("kernel=6.1\narch=arm64\nprobe=ok\n")["arch"], "arm64")
        bad_adb = FakeAdb(exitcode=1)
        with self.assertRaises(DeviceInfoError) as caught:
            DeviceInfoService(bad_adb)._read_adb("serial", "adb-vnc", [])
        self.assertEqual(caught.exception.code, "DEVICE_INFO_ADB_FAILED")
        output = _parse_probe("kernel=6.1\narch=arm64\nprobe=ok\nsecret=x\nmodel=  \x00 ") 
        self.assertNotIn("secret", output)
        self.assertNotIn("\x00", output["model"])

    def test_error_never_echoes_password_and_unknown_source_is_unavailable(self):
        FakeSsh.connect_error = OSError("offline")
        self.adb = FakeAdb(exitcode=1)
        service = DeviceInfoService(self.adb, self.prov)
        with self.assertRaises(DeviceInfoError) as caught:
            service.collect({"kind": "rdp", "host": "192.0.2.47", "username": "orbbec"}, "VerySecret!")
        self.assertEqual(caught.exception.code, "DEVICE_INFO_UNAVAILABLE")
        self.assertNotIn("VerySecret!", str(caught.exception))


class DeviceInfoBackendTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.vault = SecretVault(self.root, "file")

        class FixedService(DeviceInfoService):
            def __init__(self):
                self.calls = []

            def collect(self, record, password):
                self.calls.append((dict(record), password))
                return _build_report(_parse_probe(SAMPLE), "SSH", "orbbec@192.0.2.47:22", "rdp", [])

        self.service = FixedService()
        self.backend = Backend(self.root, vault=self.vault, launcher=object(), provisioner=False,
                               opener=lambda _url: None, device_info=self.service)
        self.backend.set_token("test-token")

    def request(self, method, path, body=None, token="test-token"):
        response = self.backend.handle(method, path, token, None if body is None else json.dumps(body))
        return response.status, json.loads(response.body)

    def test_authenticated_route_returns_info_without_leaking_saved_password(self):
        status, created = self.request("POST", "/api/records", {
            "kind": "rdp", "host": "192.0.2.47", "port": 3389, "username": "orbbec",
            "password": "Pa55word!", "alias": "只读测试", "autoPrepare": False,
        })
        self.assertEqual(status, 201, created)
        record_id = created["record"]["id"]
        status, data = self.request("POST", f"/api/records/{record_id}/device-info", {})
        self.assertEqual(status, 200, data)
        self.assertEqual(data["info"]["transport"], "SSH")
        self.assertEqual(len(self.service.calls), 1)
        self.assertEqual(self.service.calls[0][1], "Pa55word!")
        self.assertNotIn("Pa55word!", json.dumps(data))
        self.assertNotIn("Pa55word!", self.backend.log_path.read_text(encoding="utf-8"))

    def test_missing_record_method_and_invalid_token_do_not_collect(self):
        self.assertEqual(self.request("POST", "/api/records/missing/device-info", {})[0], 404)
        self.assertIn(self.request("GET", "/api/records/missing/device-info")[0], (404, 405))
        self.assertEqual(self.request("POST", "/api/records/missing/device-info", {}, token="wrong")[0], 401)
        self.assertEqual(self.service.calls, [])


if __name__ == "__main__":
    unittest.main(verbosity=2)
