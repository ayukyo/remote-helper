from __future__ import annotations

import base64
import hashlib
import json
import os
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from remote_helper.backend import Backend, BackendError
from remote_helper.provisioner import SshProvisioner, _HostKeyPolicy
from remote_helper.rdp import FreeRdpLauncher, LaunchError, display_host
from remote_helper.vault import SecretVault, VaultUnavailable


class VaultTests(unittest.TestCase):
    def test_file_vault_round_trip_and_tamper(self):
        with tempfile.TemporaryDirectory() as tmp:
            vault = SecretVault(Path(tmp), "file")
            token = vault.protect("p@ss word 中文")
            self.assertTrue(token.startswith("f1."))
            self.assertNotIn("p@ss", token)
            self.assertEqual(vault.unprotect(token), "p@ss word 中文")
            raw = bytearray(base64.urlsafe_b64decode(token[3:]))
            raw[-1] ^= 1
            with self.assertRaises(VaultUnavailable):
                vault.unprotect("f1." + base64.urlsafe_b64encode(raw).decode())
            self.assertEqual((vault.key_path.stat().st_mode & 0o777), 0o600)


class BackendTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.vault = SecretVault(Path(self.tmp.name), "file")
        self.calls = []

        class Launcher:
            def __init__(self):
                self.calls = []

            @staticmethod
            def public_command(host, port, username, *, has_password=True):
                return f"xfreerdp /v:{host}:{port} /u:{username}"

            def launch(self, host, port, username, password):
                self.calls.append((host, port, username, password))

        self.addCleanup(setattr, self, "vault", self.vault)
        self.launcher = Launcher()
        self.backend = Backend(self.tmp.name, vault=self.vault, launcher=self.launcher, provisioner=False)
        self.backend.set_token("test-token")

    def request(self, method, target, body=None):
        response = self.backend.handle(method, target, "test-token", None if body is None else json.dumps(body))
        return response.status, json.loads(response.body)

    def test_bootstrap_auth_and_crud_persistence(self):
        status, health = self.request("GET", "/api/health")
        self.assertEqual(status, 200)
        self.assertEqual(health["platform"], "linux")
        status, _ = self.backend.handle("GET", "/api/bootstrap", "wrong", None), None
        self.assertEqual(status.status, 401)
        status, data = self.request("GET", "/api/bootstrap")
        self.assertEqual((status, data["engine"], data["platform"]), (200, "FreeRDP", "linux"))
        status, result = self.request("POST", "/api/records", {
            "alias": "board", "host": "192.0.2.47", "username": "nvidia",
            "password": "s3cret", "autoPrepare": False,
        })
        self.assertEqual(status, 201)
        record = result["record"]
        self.assertTrue(record["hasPassword"])
        self.assertNotIn("password", record)
        self.assertNotIn("secret", record)
        record_id = record["id"]
        self.assertNotIn("s3cret", self.backend.records_path.read_text(encoding="utf-8"))
        status, _ = self.request("DELETE", f"/api/records/{record_id}")
        self.assertEqual(status, 200)
        status, _ = self.request("POST", f"/api/records/{record_id}/restore")
        self.assertEqual(status, 200)
        reopened = Backend(self.tmp.name, vault=self.vault, launcher=self.launcher, provisioner=False)
        self.assertEqual(len(reopened._state["records"]), 1)

    def test_connect_is_public_and_counts(self):
        _, created = self.request("POST", "/api/records", {
            "host": "192.0.2.47", "username": "nvidia", "password": "pw",
        })
        rid = created["record"]["id"]
        status, result = self.request("POST", f"/api/records/{rid}/connect")
        self.assertEqual(status, 200)
        self.assertEqual(self.launcher.calls, [("192.0.2.47", 3389, "nvidia", "pw")])
        self.assertEqual(result["record"]["useCount"], 1)
        self.assertEqual(result["command"], "xfreerdp /v:192.0.2.47:3389 /u:nvidia")
        self.assertNotIn("password", result)
        status, missing = self.request("POST", "/api/records", {
            "alias": "nopass", "host": "192.0.2.8", "username": "nvidia",
        })
        self.assertEqual(status, 201)
        status, result = self.request("POST", f"/api/records/{missing['record']['id']}/connect")
        self.assertEqual(status, 200)
        self.assertEqual(self.launcher.calls[-1], ("192.0.2.8", 3389, "nvidia", ""))
        self.assertEqual(result["command"], "xfreerdp /v:192.0.2.8:3389 /u:nvidia")
        self.assertEqual(result["record"]["useCount"], 1)
        # Ordinary connections may ask FreeRDP for missing credentials; the
        # stored public payload and host log still contain no password.
        self.assertFalse(result["record"]["hasPassword"])
        self.assertNotIn("pw", self.backend.log_path.read_text(encoding="utf-8"))

    def test_toggle_auto_prepare_rejects_stored_control_char_password(self):
        status, created = self.request("POST", "/api/records", {
            "host": "192.0.2.50", "username": "nvidia", "password": "bad\npw", "autoPrepare": False,
        })
        self.assertEqual(status, 201)
        rid = created["record"]["id"]
        status, error = self.request("PUT", f"/api/records/{rid}", {"autoPrepare": True})
        self.assertEqual((status, error["error"]["code"]), (400, "INVALID_ARGUMENT"))
        self.assertIn("换行符", error["error"]["message"])
        status, _ = self.request("PUT", f"/api/records/{rid}", {"password": "safe-pw", "autoPrepare": True})
        self.assertEqual(status, 200)

    def test_auto_prepare_and_completion_launch(self):
        class FakeProvisioner:
            def __init__(self):
                self.completion = None
                self.started = []

            def set_completion(self, callback):
                self.completion = callback

            def has_active(self, record_id):
                return False

            def start(self, public, password, raw):
                from types import SimpleNamespace
                self.started.append((public["id"], password))
                return SimpleNamespace(id="p-test")

        fake = FakeProvisioner()
        backend = Backend(self.tmp.name, vault=self.vault, launcher=self.launcher, provisioner=fake)
        backend.set_token("test-token")
        response = backend.handle("POST", "/api/records", "test-token", json.dumps({
            "host": "192.0.2.50", "username": "nvidia", "password": "pw", "autoPrepare": True,
        }))
        self.assertEqual(response.status, 201)
        created = json.loads(response.body)
        rid = created["record"]["id"]
        response = backend.handle("POST", f"/api/records/{rid}/connect", "test-token", None)
        job = json.loads(response.body)
        self.assertEqual((response.status, job["preparing"], job["jobId"]), (202, True, "p-test"))
        self.assertEqual(fake.started, [(rid, "pw")])
        launch = fake.completion(rid)
        self.assertTrue(launch["ok"])
        self.assertEqual(self.launcher.calls[-1][3], "pw")

    def test_auto_prepare_validation_and_no_plaintext(self):
        status, err = self.request("POST", "/api/records", {
            "host": "192.0.2.50", "username": "nvidia", "password": "pw", "autoPrepare": True, "port": 3390,
        })
        self.assertEqual(status, 400)
        self.assertIn("3389", err["error"]["message"])
        status, err = self.request("POST", "/api/records", {
            "host": "192.0.2.50", "username": "nvidia", "autoPrepare": True,
        })
        self.assertEqual(status, 400)
        self.assertIn("密码", err["error"]["message"])


class RdpTests(unittest.TestCase):
    def test_arguments_and_ipv6(self):
        args = FreeRdpLauncher.arguments("/usr/bin/xfreerdp", "fe80::1", 3389, "nvidia")
        self.assertIn("/v:[fe80::1]:3389", args)
        self.assertIn("/u:nvidia", args)
        self.assertIn("/from-stdin:force", args)
        self.assertNotIn("pw", args)
        no_password = FreeRdpLauncher.arguments("/usr/bin/xfreerdp", "192.0.2.8", 3389, "nvidia", has_password=False)
        self.assertNotIn("/from-stdin:force", no_password)
        self.assertIn("/u:nvidia", no_password)
        self.assertNotIn("/from-stdin:force", FreeRdpLauncher.public_command("192.0.2.8", 3389, "nvidia", has_password=False))
        self.assertEqual(display_host("192.0.2.4"), "192.0.2.4")

    def test_launch_rejects_password_newline_and_reports_immediate_exit(self):
        with tempfile.TemporaryDirectory() as tmp:
            launcher = FreeRdpLauncher(Path(tmp) / "rdp.log", binary=sys.executable)
            with mock.patch.dict(os.environ, {"DISPLAY": ":99"}), mock.patch("shutil.which", return_value=sys.executable):
                with self.assertRaises(LaunchError) as context:
                    launcher.launch("192.0.2.4", 3389, "u", "bad\npw")
                self.assertEqual(context.exception.code, "RDP_PASSWORD_UNSUPPORTED")
                proc = mock.Mock()
                proc.stdin = mock.Mock()
                proc.wait.return_value = 17
                with mock.patch("subprocess.Popen", return_value=proc):
                    with self.assertRaises(LaunchError) as context:
                        launcher.launch("192.0.2.4", 3389, "u", "pw")
                self.assertEqual(context.exception.code, "RDP_CLIENT_ERROR")
                proc.reset_mock()
                with mock.patch("subprocess.Popen", return_value=proc) as popen:
                    with self.assertRaises(LaunchError):
                        launcher.launch("192.0.2.4", 3389, "u", "")
                self.assertIs(popen.call_args.kwargs["stdin"], subprocess.DEVNULL)
                self.assertNotIn("/from-stdin:force", popen.call_args.args[0])
                proc.stdin.write.assert_not_called()


class ProvisionerTests(unittest.TestCase):
    def test_detection_parse_and_host_key_pin(self):
        parsed = SshProvisioner._parse_detection("noise\nDETECT installed=1 rdp_port=0\n")
        self.assertEqual((parsed["installed"], parsed["rdp_port"]), ("1", "0"))
        with tempfile.TemporaryDirectory() as tmp:
            prov = SshProvisioner(tmp)
            key = mock.Mock()
            key.asbytes.return_value = b"host-key"
            policy = _HostKeyPolicy(prov, "192.0.2.50")
            policy.missing_host_key(None, "", key)
            self.assertEqual(policy.pinned_before, "")
            fingerprint = "SHA256:" + base64.b64encode(hashlib.sha256(b"host-key").digest()).decode().rstrip("=")
            prov.host_keys["192.0.2.50"] = fingerprint
            prov._pin("192.0.2.50", policy.fingerprint)
            self.assertEqual((Path(tmp) / "ssh_host_keys.json").stat().st_mode & 0o777, 0o600)
            key.asbytes.return_value = b"other"
            with self.assertRaises(Exception):
                policy.missing_host_key(None, "", key)

    def test_ready_port_skips_ssh(self):
        from remote_helper.provisioner import PrepareJob
        with tempfile.TemporaryDirectory() as tmp, \
                mock.patch("remote_helper.provisioner.socket.create_connection") as connect, \
                mock.patch("builtins.__import__", wraps=__import__) as importing:
            prov = SshProvisioner(tmp)
            job = PrepareJob("p-ready", "r-ready")
            result = prov._prepare(job, "192.0.2.47", 3389, "nvidia", "pw")
            self.assertEqual(result, "远程桌面已就绪，无需修改设备")
            self.assertEqual((job.stage, job.message), ("verify", "远程桌面端口已就绪，无需修改设备"))
            connect.assert_called_once_with(("192.0.2.47", 3389), timeout=1.2)
            self.assertFalse([call for call in importing.call_args_list if call.args and call.args[0] == "paramiko"])

    def test_job_lifecycle_callback_and_duplicate_guard(self):
        class Slow(SshProvisioner):
            def _prepare(self, job, host, port, username, password):
                self.entered.set()
                self.release.wait(2)
                return "已就绪"

            def __init__(self, data_dir):
                super().__init__(data_dir)
                self.entered = threading.Event()
                self.release = threading.Event()
                self.recipe = []

        with tempfile.TemporaryDirectory() as tmp:
            prov = Slow(tmp)
            prov.set_completion(lambda rid: {"ok": True, "target": rid, "command": "xfreerdp"})
            record = {"id": "r-test", "host": "192.0.2.50", "port": 3389, "username": "nvidia"}
            job = prov.start(record, "pw", record)
            self.assertTrue(prov.entered.wait(1))
            self.assertTrue(prov.has_active("r-test"))
            with self.assertRaises(BackendError) as context:
                prov.start(record, "pw", record)
            self.assertEqual(context.exception.code, "PREPARE_IN_PROGRESS")
            prov.release.set()
            for _ in range(100):
                if job.status != "running":
                    break
                time.sleep(0.01)
            self.assertEqual(job.status, "succeeded")
            self.assertEqual(job.launch["target"], "r-test")
            self.assertFalse(prov.has_active("r-test"))
            failed = prov.get(job.id)
            failed.fail("TEST", "failed")
            self.assertIn("error", failed.public())

    def test_start_rejects_unknown_rdp_port_before_launch(self):
        class Bad(SshProvisioner):
            def __init__(self, data_dir):
                super().__init__(data_dir)
                self.recipe = []
            def _prepare(self, job, host, port, username, password):
                from remote_helper.provisioner import ProvisionFailure
                raise ProvisionFailure("UNSUPPORTED_RDP_PORT", "仅支持 3389")
        with tempfile.TemporaryDirectory() as tmp:
            prov = Bad(tmp)
            prov.set_completion(lambda rid: {"ok": True})
            job = prov.start({"id": "r1", "host": "h", "port": 3389, "username": "u"}, "pw", {})
            for _ in range(100):
                if job.status != "running":
                    break
                time.sleep(0.01)
            self.assertEqual((job.status, job.error["code"]), ("failed", "UNSUPPORTED_RDP_PORT"))

    def test_script_extraction_contract(self):
        import subprocess
        self.assertTrue((ROOT / "remote_helper" / "scripts" / "detect.sh").is_file())
        with tempfile.TemporaryDirectory() as tmp:
            result = subprocess.run([sys.executable, str(ROOT / "tools" / "extract_scripts.py"), "--check"],
                                    cwd=str(ROOT), capture_output=True, text=True)
            self.assertEqual(result.returncode, 0, result.stderr + result.stdout)


if __name__ == "__main__":
    unittest.main(verbosity=2)
