from __future__ import annotations

import json
import os
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from remote_helper.adb_vnc import AdbVncError
from remote_helper.backend import Backend
from remote_helper.device_actions import DeviceActions, DeviceOperationError
from remote_helper.diagnostics import ConnectionDiagnostics
from remote_helper.provisioner import ProvisionFailure, SshProvisioner
from remote_helper.rdp import LaunchError
from remote_helper.vault import SecretVault


class FakeAdb:
    def __init__(self, mode="online"):
        self.mode = mode
        self.error = None

    def probe_state(self, _serial):
        return self.mode

    def connect(self, *_args):
        if self.error is not None:
            raise self.error
        return "fake-vnc"


class FakeLauncher:
    def __init__(self, failure=None):
        self.failure = failure
        self.calls = []

    @staticmethod
    def public_command(host, port, username, *, has_password=True):
        return f"fake-rdp {host}:{port} {username}"

    def launch(self, *args):
        self.calls.append(args)
        if self.failure is not None:
            raise self.failure


class DiagnosticsTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)

    def test_read_only_parallel_checks_and_summary(self):
        entered = []
        both = threading.Event()
        gate = threading.Lock()

        def probe(host, port):
            with gate:
                entered.append((host, port))
                if len(entered) == 2:
                    both.set()
            self.assertTrue(both.wait(1.0))
            return port == 3389

        diagnostics = ConnectionDiagnostics(self.root, probe, probe_timeout=1.0, now=lambda: 1700000000123)
        report = diagnostics.diagnose({"id": "r-1", "kind": "rdp", "host": "192.0.2.50", "port": 3389,
                                       "secret": "encrypted-not-a-password", "autoPrepare": True,
                                       "username": "orbbec", "alias": "Nano", "password": "never-copy-this"})
        self.assertEqual(report["recordId"], "r-1")
        self.assertEqual(report["generatedAt"], 1700000000123)
        self.assertEqual(report["kind"], "rdp")
        self.assertEqual(report["summary"], "error")
        self.assertEqual(report["checks"], [
            {"id": "credentials", "status": "ok"}, {"id": "auto-prepare", "status": "ok"},
            {"id": "rdp-tcp", "status": "ok"}, {"id": "ssh-tcp", "status": "error"},
        ])
        self.assertEqual(report["history"], [])
        self.assertEqual(sorted(entered), [("192.0.2.50", 22), ("192.0.2.50", 3389)])
        encoded = json.dumps(report, ensure_ascii=False)
        for private in ("192.0.2.50", "orbbec", "Nano", "never-copy-this", "encrypted-not-a-password"):
            self.assertNotIn(private, encoded)

    def test_indeterminate_probe_is_bounded_and_warning(self):
        release = threading.Event()
        self.addCleanup(release.set)

        def probe(_host, port):
            if port == 22:
                release.wait(2.0)
                return False
            return True

        diagnostics = ConnectionDiagnostics(self.root, probe, probe_timeout=0.06)
        started = time.monotonic()
        report = diagnostics.diagnose({"id": "r-delay", "kind": "rdp", "host": "192.0.2.8", "port": 3389,
                                       "autoPrepare": False})
        elapsed = time.monotonic() - started
        self.assertLess(elapsed, 1.0)
        statuses = {check["id"]: check["status"] for check in report["checks"]}
        self.assertEqual(statuses, {"credentials": "warn", "auto-prepare": "info", "rdp-tcp": "ok", "ssh-tcp": "warn"})
        self.assertEqual(report["summary"], "warning")

    def test_false_and_raising_probe_have_distinct_status(self):
        def probe(_host, port):
            if port == 22:
                raise OSError("must not be reported as a closed port")
            return False

        report = ConnectionDiagnostics(self.root, probe, probe_timeout=0.3).diagnose(
            {"id": "r-closed", "kind": "rdp", "host": "192.0.2.7", "port": 3389, "autoPrepare": True})
        self.assertEqual(report["checks"][2], {"id": "rdp-tcp", "status": "error"})
        self.assertEqual(report["checks"][3], {"id": "ssh-tcp", "status": "warn"})

    def test_adb_state_diagnostic_never_calls_tcp(self):
        def tcp(*_args):
            self.fail("ADB diagnostic must not probe TCP")

        for state, expected in (("online", "ok"), ("offline", "error"), ("unauthorized", "error"), ("unknown", "warn")):
            diagnostics = ConnectionDiagnostics(self.root, tcp, adb_probe=lambda _record, value=state: value)
            report = diagnostics.diagnose({"id": "rk-1", "kind": "adb-vnc", "host": "0123456789ABCDEF", "port": 5900})
            self.assertEqual(report["checks"], [{"id": "adb-device", "status": expected}])
            self.assertEqual(report["summary"], {"ok": "ok", "warn": "warning", "error": "error"}[expected])

        def broken(_record):
            raise OSError("adb vanished")

        report = ConnectionDiagnostics(self.root, tcp, adb_probe=broken).diagnose({"id": "rk-2", "kind": "adb-vnc", "host": "serial", "port": 5900})
        self.assertEqual(report["checks"], [{"id": "adb-device", "status": "warn"}])

    def test_attempts_are_sanitized_limited_and_persisted(self):
        ticks = iter(range(1000, 1020))
        diagnostics = ConnectionDiagnostics(self.root, lambda *_: False, now=lambda: next(ticks))
        diagnostics.record_attempt("r-1", False, "bad token\nSECRET", "BAD STAGE!", -5, "invalid")
        diagnostics.record_attempt("r-1", True, "SHOULD_DROP", None, 7, "direct")
        for _ in range(11):
            diagnostics.record_attempt("r-1", False, "PREPARE_TIMEOUT", "configure", 1234, "prepare")
        history = diagnostics.history("r-1")
        self.assertEqual(len(history), 10)
        self.assertEqual(history[0]["mode"], "prepare")
        self.assertEqual(history[0]["code"], "PREPARE_TIMEOUT")
        self.assertEqual(history[0]["stage"], "configure")
        self.assertEqual(history[0]["durationMs"], 1234)
        self.assertEqual(history[-1], {"at": 1003, "outcome": "failure", "mode": "prepare", "code": "PREPARE_TIMEOUT", "stage": "configure", "durationMs": 1234})
        self.assertTrue(all(entry["at"] >= 1003 for entry in history))
        history[0]["code"] = "MUTATED"
        self.assertEqual(diagnostics.history("r-1")[0]["code"], "PREPARE_TIMEOUT")
        raw = (self.root / "diagnostics.json").read_text(encoding="utf-8")
        self.assertNotIn("SECRET", raw)
        self.assertNotIn("BAD STAGE", raw)
        self.assertNotIn("SHOULD_DROP", raw)
        self.assertNotIn("bad token", raw)
        self.assertEqual((self.root / "diagnostics.json").stat().st_mode & 0o777, 0o600)
        reopened = ConnectionDiagnostics(self.root, lambda *_: False)
        self.assertEqual(reopened.history("r-1"), diagnostics.history("r-1"))
        self.assertEqual(len(reopened.history("r-1")), 10)

    def test_damaged_or_hostile_history_is_ignored_or_sanitized(self):
        path = self.root / "diagnostics.json"
        path.write_text("{not json", encoding="utf-8")
        self.assertEqual(ConnectionDiagnostics(self.root, lambda *_: False).history("r-1"), [])
        path.write_text(json.dumps({"records": {"r-1": [{"at": "many", "outcome": "success", "mode": "evil",
                                                          "code": "bad\ncode", "stage": "BAD!", "durationMs": "slow"},
                                                         {"at": 42, "outcome": "success", "mode": "direct",
                                                          "code": "OK", "stage": "verify", "durationMs": 8}]}}), encoding="utf-8")
        loaded = ConnectionDiagnostics(self.root, lambda *_: False).history("r-1")
        self.assertEqual(loaded, [
            {"at": 0, "outcome": "success", "mode": "direct", "code": "", "stage": "", "durationMs": 0},
            {"at": 42, "outcome": "success", "mode": "direct", "code": "OK", "stage": "verify", "durationMs": 8},
        ])

    def test_export_is_masked_and_opens_only_within_report_directory(self):
        diagnostics = ConnectionDiagnostics(self.root, lambda *_: True, now=lambda: 1700000000000)
        diagnostics.record_attempt("r-1", False, "RDP_CONFIGURE_FAILED", "configure", 321, "prepare")
        record = {"id": "r-1", "kind": "rdp", "host": "10.9.150.50", "port": 3389,
                  "username": "orbbec", "alias": "Nano 测试板", "password": "plain-secret"}
        report = diagnostics.diagnose(record)
        exported = diagnostics.export(record, report, "1.16.0-test")
        path = Path(exported["path"])
        self.addCleanup(lambda: path.unlink(missing_ok=True))
        self.assertEqual(path.resolve().parent, (self.root / "diagnostics").resolve())
        self.assertEqual(path.stat().st_mode & 0o777, 0o600)
        self.assertEqual(self.root.stat().st_mode & 0o777, 0o700)
        self.assertEqual(path.read_text(encoding="utf-8"), exported["text"])
        for private in ("10.9.150.50", "orbbec", "plain-secret", "Nano 测试板"):
            self.assertNotIn(private, exported["text"])
            self.assertNotIn(private, json.dumps(report, ensure_ascii=False))
        for expected in ("10.9.150.*", "N***", "o***", "RDP_CONFIGURE_FAILED", "configure", "321 ms", "自动准备", "Linux 远程桌面"):
            self.assertIn(expected, exported["text"])

        opened = []
        actions = DeviceActions(self.root, FakeAdb(), opener=opened.append)
        self.assertEqual(actions.open_diagnostic(str(path), False), {"ok": True})
        self.assertEqual(opened, [str(path)])
        actions.open_diagnostic(str(path), True)
        self.assertEqual(Path(opened[-1]), path.parent)
        outside = self.root / "outside.md"
        outside.write_text("private", encoding="utf-8")
        for bad in (str(outside), str(path.parent / "not-a-report.md"), "", None):
            with self.assertRaises(DeviceOperationError) as captured:
                actions.open_diagnostic(bad, False)
            self.assertEqual((captured.exception.status, captured.exception.code), (404, "DIAGNOSTIC_NOT_FOUND"))


class BackendDiagnosticsTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.adb = FakeAdb()
        self.opened = []

    def backend(self, launcher=None, provisioner=False):
        return Backend(self.root, vault=SecretVault(self.root, "file"), launcher=launcher or FakeLauncher(),
                       provisioner=provisioner, adb_vnc=self.adb,
                       device_actions=DeviceActions(self.root, self.adb, opener=self.opened.append),
                       status_probe=lambda _host, port: port == 3389)

    @staticmethod
    def request(backend, method, path, body=None, token="test-token"):
        response = backend.handle(method, path, token, None if body is None else json.dumps(body))
        return response.status, json.loads(response.body)

    def add(self, backend, *, kind="rdp", auto_prepare=False):
        body = {"alias": "Nano 测试板", "host": "192.0.2.50" if kind == "rdp" else "0123456789ABCDEF",
                "port": 3389 if kind == "rdp" else 5900, "kind": kind, "autoPrepare": auto_prepare,
                "username": "orbbec", "password": "plain-secret-password"}
        if kind == "adb-vnc":
            body["username"] = ""
            body["password"] = ""
        status, created = self.request(backend, "POST", "/api/records", body)
        self.assertEqual(status, 201, created)
        return created["record"]["id"]

    def wait_for_job(self, backend, record_id, job_id, status, history_count):
        deadline = time.monotonic() + 2.0
        while time.monotonic() < deadline:
            _, result = self.request(backend, "GET", f"/api/prepares/{job_id}")
            if result["job"]["status"] == status:
                if len(backend.diagnostics.history(record_id)) >= history_count:
                    return result
            time.sleep(0.01)
        self.fail("job did not reach its terminal state with diagnostic history")

    def test_direct_connect_diagnose_export_and_open(self):
        backend = self.backend()
        backend.set_token("test-token")
        rid = self.add(backend)
        status, result = self.request(backend, "POST", f"/api/records/{rid}/connect")
        self.assertEqual(status, 200, result)
        self.assertEqual(len(backend.diagnostics.history(rid)), 1)
        self.assertEqual(backend.diagnostics.history(rid)[0]["mode"], "direct")
        self.assertEqual(backend.diagnostics.history(rid)[0]["outcome"], "success")
        status, result = self.request(backend, "POST", f"/api/records/{rid}/diagnose")
        self.assertEqual(status, 200, result)
        report = result["report"]
        self.assertEqual(report["summary"], "warning")
        self.assertEqual([check["id"] for check in report["checks"]], ["credentials", "auto-prepare", "rdp-tcp", "ssh-tcp"])
        self.assertEqual(report["history"][0]["outcome"], "success")
        for private in ("192.0.2.50", "orbbec", "plain-secret-password", "Nano"):
            self.assertNotIn(private, json.dumps(result, ensure_ascii=False))
        self.assertEqual(self.request(backend, "POST", f"/api/records/{rid}/diagnose", token="wrong")[0], 401)
        self.assertEqual(self.request(backend, "GET", f"/api/records/{rid}/diagnose")[0], 405)
        self.assertEqual(self.request(backend, "POST", "/api/records/missing/diagnose")[0], 404)
        status, exported = self.request(backend, "POST", f"/api/records/{rid}/diagnostic-export")
        self.assertEqual(status, 200, exported)
        path = Path(exported["path"])
        self.addCleanup(lambda: path.unlink(missing_ok=True))
        self.assertEqual(path.read_text(encoding="utf-8"), exported["text"])
        self.assertNotIn("plain-secret-password", exported["text"])
        self.assertNotIn("192.0.2.50", exported["text"])
        self.assertIn("192.0.2.*", exported["text"])
        status, opened = self.request(backend, "POST", "/api/diagnostics/open", {"path": str(path)})
        self.assertEqual((status, opened), (200, {"ok": True}))
        self.assertEqual(self.opened, [str(path)])
        self.assertEqual(self.request(backend, "POST", "/api/diagnostics/open", {"path": str(path)}, token="wrong")[0], 401)
        self.assertEqual(self.request(backend, "POST", "/api/diagnostics/open", {"path": str(self.root / "records.json")})[0], 404)

    def test_failed_launch_is_recorded_without_password_or_plaintext(self):
        backend = self.backend(FakeLauncher(LaunchError("RDP client missing")))
        backend.set_token("test-token")
        rid = self.add(backend)
        status, result = self.request(backend, "POST", f"/api/records/{rid}/connect")
        self.assertEqual((status, result["error"]["code"]), (502, "LAUNCH_FAILED"))
        entry = backend.diagnostics.history(rid)[0]
        self.assertEqual((entry["outcome"], entry["code"], entry["stage"], entry["mode"]),
                         ("failure", "LAUNCH_FAILED", "launch", "direct"))
        self.assertGreaterEqual(entry["durationMs"], 0)
        raw = (self.root / "diagnostics.json").read_text(encoding="utf-8")
        self.assertNotIn("plain-secret-password", raw)
        self.assertNotIn("192.0.2.50", raw)

    def test_adb_connect_success_and_failure_history(self):
        backend = self.backend()
        backend.set_token("test-token")
        rid = self.add(backend, kind="adb-vnc")
        status, result = self.request(backend, "POST", f"/api/records/{rid}/connect", {"lang": "zh"})
        self.assertEqual(status, 200, result)
        self.assertEqual(backend.diagnostics.history(rid)[0]["mode"], "adb")
        self.assertEqual(backend.diagnostics.history(rid)[0]["outcome"], "success")
        self.adb.mode = "offline"
        self.adb.error = AdbVncError(503, "ADB_OFFLINE", "device offline")
        status, result = self.request(backend, "POST", f"/api/records/{rid}/connect")
        self.assertEqual(status, 503)
        entry = backend.diagnostics.history(rid)[0]
        self.assertEqual((entry["outcome"], entry["code"], entry["stage"], entry["mode"]),
                         ("failure", "ADB_OFFLINE", "connect", "adb"))
        status, result = self.request(backend, "POST", f"/api/records/{rid}/diagnose")
        self.assertEqual(status, 200, result)
        self.assertEqual(result["report"]["checks"], [{"id": "adb-device", "status": "error"}])

    def test_auto_prepare_failure_and_launch_attempt_are_observed(self):
        provisioner = SshProvisioner(self.root)
        backend = self.backend(provisioner=provisioner)
        backend.set_token("test-token")
        rid = self.add(backend, auto_prepare=True)
        attempts = []

        def reject(job, *_args):
            job.progress("detect", "checking")
            raise ProvisionFailure("SSH_AUTH_FAILED", "must not show details")

        provisioner._prepare = reject
        status, result = self.request(backend, "POST", f"/api/records/{rid}/connect")
        self.assertEqual(status, 202, result)
        job_id = result["jobId"]
        status_result = self.wait_for_job(backend, rid, job_id, "failed", 1)
        self.assertEqual(status_result["job"]["status"], "failed")
        entry = backend.diagnostics.history(rid)[0]
        self.assertEqual((entry["outcome"], entry["code"], entry["stage"], entry["mode"]),
                         ("failure", "SSH_AUTH_FAILED", "detect", "prepare"))
        self.assertGreaterEqual(entry["durationMs"], 0)
        self.assertNotIn("must not show details", (self.root / "diagnostics.json").read_text(encoding="utf-8"))

        provisioner._prepare = lambda job, *_args: "ready"
        status, result = self.request(backend, "POST", f"/api/records/{rid}/connect", {"autoPrepare": True})
        self.assertEqual(status, 202, result)
        job_id = result["jobId"]
        status_result = self.wait_for_job(backend, rid, job_id, "succeeded", 2)
        self.assertEqual(status_result["job"]["status"], "succeeded", status_result)
        history = backend.diagnostics.history(rid)
        self.assertEqual(len(history), 2)
        self.assertEqual((history[0]["outcome"], history[0]["mode"]), ("success", "prepare"))
        self.assertEqual(backend.launcher.calls[0][0], "192.0.2.50")

    def test_prepare_launch_failure_is_one_prepare_failure(self):
        provisioner = SshProvisioner(self.root)
        backend = self.backend(FakeLauncher(LaunchError("client missing")), provisioner=provisioner)
        backend.set_token("test-token")
        rid = self.add(backend, auto_prepare=True)
        provisioner._prepare = lambda job, *_args: "ready"
        status, result = self.request(backend, "POST", f"/api/records/{rid}/connect")
        self.assertEqual(status, 202, result)
        job_id = result["jobId"]
        status_result = self.wait_for_job(backend, rid, job_id, "failed", 1)
        self.assertEqual(status_result["job"]["status"], "failed", status_result)
        history = backend.diagnostics.history(rid)
        self.assertEqual(len(history), 1)
        self.assertEqual((history[0]["outcome"], history[0]["code"], history[0]["stage"], history[0]["mode"]),
                         ("failure", "LAUNCH_FAILED", "launch", "prepare"))


if __name__ == "__main__":
    unittest.main()
