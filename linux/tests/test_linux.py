from __future__ import annotations

import base64
import hashlib
import json
import os
import re
import socket
import struct
import subprocess
import sys
import tarfile
import tempfile
import threading
import time
import types
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from remote_helper.backend import Backend, BackendError
from remote_helper import backup as credential_backup
from remote_helper import headless
from remote_helper.provisioner import PrepareJob, ProvisionFailure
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


class BackupEnvelopeTests(unittest.TestCase):
    VECTOR = ("{\"format\":\"remote-helper-backup\",\"version\":1,\"kdf\":\"pbkdf2-sha256\",\"iterations\":600000,"
              "\"cipher\":\"aes-256-gcm\",\"salt\":\"AAECAwQFBgcICQoLDA0ODw==\",\"nonce\":\"EBESExQVFhcYGRob\","
              "\"ciphertext\":\"FfOwSgIa7XJuFN48vGqKFlJ4q77m6GiKMBjhecyyPzxdUclawZzoVvPYjmrB/35thYTs3IOrKylvAA==\"}")

    def test_cross_language_vector_and_authenticated_errors(self):
        passphrase = "remote-helper-cross-language-pass"
        plaintext = "RemoteHelper cross-language 备份向量 7".encode("utf-8")
        self.assertEqual(credential_backup.create_backup(passphrase, plaintext, salt=bytes(range(16)), nonce=bytes(range(16, 28))),
                         self.VECTOR)
        self.assertEqual(credential_backup.open_backup(self.VECTOR, passphrase), plaintext)
        for wrong in ("wrong passphrase long enough", "short", "x" * 1025):
            with self.assertRaises(ValueError):
                credential_backup.open_backup(self.VECTOR, wrong)
        envelope = json.loads(self.VECTOR)
        envelope["ciphertext"] = envelope["ciphertext"][:-6] + ("A" if envelope["ciphertext"][-6] != "A" else "B") + envelope["ciphertext"][-5:]
        with self.assertRaisesRegex(ValueError, "口令不正确，或备份内容不完整"):
            credential_backup.open_backup(json.dumps(envelope), passphrase)
        for field, value in (("format", "other"), ("version", 2), ("kdf", "scrypt"), ("iterations", 1000),
                             ("cipher", "aes-128-gcm"), ("salt", "not base64"), ("nonce", "AAAA"), ("ciphertext", "AAAA")):
            envelope = json.loads(self.VECTOR)
            envelope[field] = value
            with self.assertRaisesRegex(ValueError, "口令不正确，或备份内容不完整"):
                credential_backup.open_backup(json.dumps(envelope), passphrase)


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
        self.opened = []
        self.backend = Backend(self.tmp.name, vault=self.vault, launcher=self.launcher, provisioner=False,
                               opener=self.opened.append)
        self.backend.set_token("test-token")

    def request(self, method, target, body=None):
        response = self.backend.handle(method, target, "test-token", None if body is None else json.dumps(body))
        return response.status, json.loads(response.body)

    def test_open_project_is_authenticated_and_uses_fixed_url(self):
        unauthorized = self.backend.handle("POST", "/api/open-project", "wrong", None)
        self.assertEqual(unauthorized.status, 401)
        self.assertEqual(self.opened, [])
        status, data = self.request("POST", "/api/open-project")
        self.assertEqual((status, data["url"]), (200, "https://github.com/ayukyo/remote-helper"))
        self.assertEqual(self.opened, ["https://github.com/ayukyo/remote-helper"])
        self.assertEqual(self.request("GET", "/api/open-project")[0], 405)

        def boom(_url):
            raise OSError("xdg-open missing")

        failing = Backend(self.tmp.name, vault=self.vault, launcher=self.launcher, provisioner=False, opener=boom)
        failing.set_token("test-token")
        response = failing.handle("POST", "/api/open-project", "test-token", None)
        self.assertEqual(response.status, 500)
        error = json.loads(response.body)["error"]
        self.assertEqual(error["code"], "OPEN_FAILED")
        self.assertIn("https://github.com/ayukyo/remote-helper", error["message"])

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

    def test_ssh_workspace_route_validation_credentials_and_errors(self):
        secret = "ssh-route-test-pw"
        status, created = self.request("POST", "/api/records", {
            "alias": "ssh-live", "host": "192.0.2.47", "username": "orbbec", "password": secret,
        })
        self.assertEqual(status, 201)
        rid = created["record"]["id"]
        opened = []
        self.backend.ssh_opener = lambda record, password, private_key, key_passphrase, jumps, forwards: opened.append((record, password, private_key, key_passphrase))
        status, result = self.request("POST", f"/api/records/{rid}/ssh-workspace")
        self.assertEqual((status, result), (200, {"ok": True}))
        self.assertEqual(len(opened), 1)
        session_record, session_password, session_key, session_passphrase = opened.pop()
        self.assertEqual((session_record["id"], session_password), (rid, secret))
        self.assertEqual((session_key, session_passphrase), ("", ""))
        self.assertNotIn(secret, self.backend.log_path.read_text(encoding="utf-8"))

        self.backend.ssh_opener = None
        status, result = self.request("POST", f"/api/records/{rid}/ssh-workspace")
        self.assertEqual((status, result["error"]["code"]), (409, "SSH_UI_UNAVAILABLE"))
        self.assertEqual(opened, [])

        self.backend.ssh_opener = lambda record, password, private_key, key_passphrase, jumps, forwards: (_ for _ in ()).throw(RuntimeError("private opener failure " + password))
        status, result = self.request("POST", f"/api/records/{rid}/ssh-workspace")
        self.assertEqual((status, result["error"]["code"]), (500, "SSH_WORKSPACE_FAILED"))
        self.assertNotIn(secret, json.dumps(result))
        self.assertNotIn("private opener failure", json.dumps(result))
        logs = self.backend.log_path.read_text(encoding="utf-8")
        self.assertNotIn(secret, logs)
        self.assertNotIn("private opener failure", logs)
        self.assertIn("SSH_WINDOW_FAILED type=RuntimeError", logs)

        status, created = self.request("POST", "/api/records", {
            "alias": "ssh-no-password", "host": "192.0.2.48", "username": "orbbec",
        })
        self.assertEqual(status, 201)
        rid = created["record"]["id"]
        self.backend.ssh_opener = lambda record, password, private_key, key_passphrase, jumps, forwards: opened.append((record, password, private_key, key_passphrase))
        status, result = self.request("POST", f"/api/records/{rid}/ssh-workspace")
        self.assertEqual((status, result["error"]["code"]), (409, "SSH_CREDENTIALS_MISSING"))
        status, created = self.request("POST", "/api/records", {
            "alias": "rk-only", "kind": "adb-vnc", "host": "0123456789ABCDEF",
        })
        self.assertEqual(status, 201)
        rid = created["record"]["id"]
        status, result = self.request("POST", f"/api/records/{rid}/ssh-workspace")
        self.assertEqual((status, result), (200, {"ok": True}))
        self.assertEqual(len(opened), 1)
        rk_record, rk_password, rk_key, rk_passphrase = opened.pop()
        self.assertEqual((rk_record["kind"], rk_record["id"], rk_password, rk_key, rk_passphrase),
                         ("adb-vnc", rid, "", "", ""))
        self.backend.ssh_opener = None
        status, result = self.request("POST", f"/api/records/{rid}/ssh-workspace")
        self.assertEqual((status, result["error"]["code"]), (409, "SSH_UI_UNAVAILABLE"))
        status, result = self.request("POST", "/api/records/missing/ssh-workspace")
        self.assertEqual((status, result["error"]["code"]), (404, "NOT_FOUND"))
        self.assertEqual(opened, [])

    def test_ssh_private_key_is_encrypted_hidden_and_used_for_key_only_login(self):
        try:
            from cryptography.hazmat.primitives import serialization
            from cryptography.hazmat.primitives.asymmetric import rsa
        except ImportError:
            self.skipTest("cryptography unavailable")
        source = rsa.generate_private_key(public_exponent=65537, key_size=2048)
        private_pem = source.private_bytes(
            serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()
        ).decode("ascii")
        protected_pem = source.private_bytes(
            serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8,
            serialization.BestAvailableEncryption(b"key phrase"),
        ).decode("ascii")
        status, error = self.request("POST", "/api/records", {
            "host": "192.0.2.60", "sshPrivateKey": private_pem, "sshKeyPassphrase": "",
        })
        self.assertEqual(status, 400)
        self.assertIn("用户名", error["error"]["message"])
        status, error = self.request("POST", "/api/records", {
            "host": "192.0.2.60", "username": "orbbec", "sshPrivateKey": private_pem, "sshKeyPassphrase": "wrong",
        })
        self.assertEqual(status, 400)
        status, error = self.request("POST", "/api/records", {
            "host": "192.0.2.60", "username": "orbbec", "sshPrivateKey": "not a private key",
        })
        self.assertEqual(status, 400)
        status, created = self.request("POST", "/api/records", {
            "host": "192.0.2.60", "username": "orbbec", "sshPrivateKey": protected_pem, "sshKeyPassphrase": "key phrase",
        })
        self.assertEqual(status, 201)
        record = created["record"]
        rid = record["id"]
        self.assertEqual((record["hasSshKey"], record["hasSshKeyPassphrase"], record["hasPassword"]), (True, True, False))
        self.assertNotIn(private_pem, json.dumps(created))
        self.assertNotIn("key phrase", json.dumps(created))
        raw = json.loads(self.backend.records_path.read_text(encoding="utf-8"))
        stored = raw["records"][0]
        self.assertNotIn("BEGIN PRIVATE KEY", json.dumps(stored))
        self.assertNotIn("key phrase", json.dumps(stored))
        opened = []
        self.backend.ssh_opener = lambda rec, password, private_key, key_passphrase, jumps, forwards: opened.append((rec, password, private_key, key_passphrase))
        status, opened_result = self.request("POST", f"/api/records/{rid}/ssh-workspace")
        self.assertEqual((status, opened_result), (200, {"ok": True}))
        self.assertEqual(len(opened), 1)
        _, password, key, phrase = opened.pop()
        self.assertEqual((password, key, phrase), ("", protected_pem, "key phrase"))
        status, updated = self.request("PUT", f"/api/records/{rid}", {"sshPrivateKey": private_pem})
        self.assertEqual(status, 200)
        self.assertEqual(updated["record"]["hasSshKeyPassphrase"], False)
        status, listed = self.request("GET", "/api/bootstrap")
        self.assertEqual(status, 200)
        self.assertNotIn("key phrase", json.dumps(listed))
        status, cleared = self.request("PUT", f"/api/records/{rid}", {"sshPrivateKey": ""})
        self.assertEqual(status, 200)
        self.assertEqual((cleared["record"]["hasSshKey"], cleared["record"]["hasSshKeyPassphrase"]), (False, False))
        status, error = self.request("POST", f"/api/records/{rid}/ssh-workspace")
        self.assertEqual((status, error["error"]["code"]), (409, "SSH_CREDENTIALS_MISSING"))
        self.assertNotIn(private_pem, self.backend.log_path.read_text(encoding="utf-8"))


    def test_ssh_jump_hosts_validation_order_and_credentials(self):
        def create(alias, host, username="orbbec", password="pw"):
            body = {"alias": alias, "host": host, "username": username}
            if password is not None:
                body["password"] = password
            status, data = self.request("POST", "/api/records", body)
            self.assertEqual(status, 201, data)
            return data["record"]["id"]

        first = create("entry", "192.0.2.41", "edge", "edge-secret")
        second = create("lab", "192.0.2.42", "labuser", "lab-secret")
        target = create("target", "192.0.2.47", "orbbec", "target-secret")
        status, data = self.request("PUT", f"/api/records/{target}", {"sshJumpHostIds": [first, second]})
        self.assertEqual(status, 200, data)
        self.assertEqual(data["record"]["sshJumpHostIds"], [first, second])
        records_path = Path(self.backend.data_dir) / "records.json"
        disk = records_path.read_text(encoding="utf-8")
        self.assertNotIn("edge-secret", disk)
        self.assertNotIn("lab-secret", disk)

        opened = []
        self.backend.ssh_opener = lambda record, password, key, phrase, jumps, forwards: opened.append((record, password, key, phrase, jumps))
        status, data = self.request("POST", f"/api/records/{target}/ssh-workspace")
        self.assertEqual((status, data), (200, {"ok": True}))
        session_record, password, _key, _phrase, jumps = opened.pop()
        self.assertEqual(password, "target-secret")
        self.assertEqual([hop["label"] for hop in jumps], ["entry", "lab"])
        self.assertEqual([hop["host"] for hop in jumps], ["192.0.2.41", "192.0.2.42"])
        self.assertEqual([hop["password"] for hop in jumps], ["edge-secret", "lab-secret"])
        self.assertTrue(all(hop["hostKey"] == "" for hop in jumps))
        jumps[0]["acceptHostKey"]("SHA256:entry-pin")
        with self.assertRaises(ValueError):
            jumps[0]["acceptHostKey"]("SHA256:changed")
        status, data = self.request("POST", f"/api/records/{target}/ssh-workspace")
        self.assertEqual(status, 200)
        self.assertEqual(opened.pop()[4][0]["hostKey"], "SHA256:entry-pin")
        logs = self.backend.log_path.read_text(encoding="utf-8")
        self.assertNotIn("edge-secret", logs)
        self.assertNotIn("lab-secret", logs)

        orphan = create("no-login", "192.0.2.48", "orbbec", None)
        for bad in ([target], [first, first], [orphan], ["missing" + "x" * 80], "bad"):
            status, data = self.request("PUT", f"/api/records/{target}", {"sshJumpHostIds": bad})
            self.assertEqual(status, 400, (bad, data))
        status, data = self.request("DELETE", f"/api/records/{first}")
        self.assertEqual((status, data["error"]["code"]), (400, "INVALID_ARGUMENT"))
        self.assertIn("跳板机", data["error"]["message"])
        for protected_patch in ({"password": ""}, {"username": ""}):
            status, data = self.request("PUT", f"/api/records/{first}", protected_patch)
            self.assertEqual(status, 400, (protected_patch, data))
            self.assertIn("跳板机", data["error"]["message"])
        status, data = self.request("PUT", f"/api/records/{target}", {"sshJumpHostIds": []})
        self.assertEqual((status, data["record"]["sshJumpHostIds"]), (200, []))
        for record_id in (first, second, orphan):
            status, _ = self.request("DELETE", f"/api/records/{record_id}")
            self.assertEqual(status, 200)

    def test_ssh_local_forwards_are_validated_normalized_persisted_and_passed(self):
        status, created = self.request("POST", "/api/records", {
            "alias": "forward-target", "host": "192.0.2.47", "username": "orbbec", "password": "pw",
        })
        self.assertEqual(status, 201, created)
        rid = created["record"]["id"]
        self.assertEqual(created["record"]["sshForwards"], [])
        valid = [
            {"name": "摄像头面板", "localPort": "18081", "remoteHost": " 127.0.0.1 ", "remotePort": 8080},
            {"name": "Python", "localPort": 18082, "remoteHost": "[::1]", "remotePort": "9000", "ignored": "drop"},
        ]
        status, updated = self.request("PUT", f"/api/records/{rid}", {"sshForwards": valid})
        self.assertEqual(status, 200, updated)
        expected = [
            {"name": "摄像头面板", "localPort": 18081, "remoteHost": "127.0.0.1", "remotePort": 8080},
            {"name": "Python", "localPort": 18082, "remoteHost": "::1", "remotePort": 9000},
        ]
        self.assertEqual(updated["record"]["sshForwards"], expected)
        status, bootstrap = self.request("GET", "/api/bootstrap")
        self.assertEqual(status, 200)
        self.assertEqual(next(r for r in bootstrap["records"] if r["id"] == rid)["sshForwards"], expected)
        persisted = (Path(self.backend.data_dir) / "records.json").read_text(encoding="utf-8")
        self.assertIn("摄像头面板", persisted)
        self.assertNotIn("ignored", persisted)

        opened = []
        self.backend.ssh_opener = lambda record, password, key, phrase, jumps, forwards: opened.append((record, forwards))
        status, result = self.request("POST", f"/api/records/{rid}/ssh-workspace")
        self.assertEqual((status, result), (200, {"ok": True}))
        session_record, forwards = opened.pop()
        self.assertEqual(forwards, expected)
        self.assertEqual(session_record["sshForwards"], expected)

        before = (Path(self.backend.data_dir) / "records.json").read_bytes()
        invalid = [
            "bad", {"name": "a"}, [{"name": "", "localPort": 18083, "remoteHost": "127.0.0.1", "remotePort": 80}],
            [{"name": "x" * 41, "localPort": 18083, "remoteHost": "127.0.0.1", "remotePort": 80}],
            [{"name": "bad\tname", "localPort": 18083, "remoteHost": "127.0.0.1", "remotePort": 80}],
            [{"name": "Same", "localPort": 18083, "remoteHost": "127.0.0.1", "remotePort": 80},
             {"name": "same", "localPort": 18084, "remoteHost": "127.0.0.1", "remotePort": 81}],
            [{"name": "loop", "localPort": 18083, "remoteHost": "127.0.0.1", "remotePort": 80},
             {"name": "again", "localPort": 18083, "remoteHost": "127.0.0.1", "remotePort": 81}],
            [{"name": "bad host", "localPort": 18083, "remoteHost": "host name", "remotePort": 80}],
            [{"name": "bad path", "localPort": 18083, "remoteHost": "host/path", "remotePort": 80}],
            [{"name": "bad at", "localPort": 18083, "remoteHost": "user@host", "remotePort": 80}],
            [{"name": "bad port", "localPort": 0, "remoteHost": "127.0.0.1", "remotePort": 80}],
            [{"name": "bad remote", "localPort": 18083, "remoteHost": "127.0.0.1", "remotePort": 70000}],
            [{"name": "bool port", "localPort": True, "remoteHost": "127.0.0.1", "remotePort": 80}],
            [{"name": "many-" + str(i), "localPort": 19000 + i, "remoteHost": "127.0.0.1", "remotePort": 80} for i in range(17)],
        ]
        for bad in invalid:
            status, error = self.request("PUT", f"/api/records/{rid}", {"sshForwards": bad})
            self.assertEqual(status, 400, (bad, error))
        self.assertEqual((Path(self.backend.data_dir) / "records.json").read_bytes(), before)
        status, rk = self.request("POST", "/api/records", {
            "kind": "adb-vnc", "host": "0123456789ABCDEF", "sshForwards": expected,
        })
        self.assertEqual(status, 400, rk)
        status, rk = self.request("POST", "/api/records", {"kind": "adb-vnc", "host": "0123456789ABCDEF"})
        self.assertEqual(status, 201, rk)
        status, error = self.request("PUT", f"/api/records/{rk['record']['id']}", {"sshForwards": expected})
        self.assertEqual(status, 400, error)
        status, unchanged = self.request("PUT", f"/api/records/{rid}", {"alias": "renamed"})
        self.assertEqual((status, unchanged["record"]["sshForwards"]), (200, expected))
        status, cleared = self.request("PUT", f"/api/records/{rid}", {"sshForwards": []})
        self.assertEqual((status, cleared["record"]["sshForwards"]), (200, []))
        self.assertEqual(opened, [])

    def test_portable_config_export_whitelists_fields_and_never_leaks_credentials(self):
        status, jump = self.request("POST", "/api/records", {"alias": "Entry", "host": "192.0.2.61", "username": "edge", "password": "jump-only-secret"})
        self.assertEqual(status, 201, jump)
        status, created = self.request("POST", "/api/records", {
            "alias": "Office Orin", "host": "192.0.2.71", "port": 3389, "username": "orbbec",
            "password": "never-export-this-password", "group": "Lab", "pinned": True, "autoPrepare": True,
            "sshJumpHostIds": [jump["record"]["id"]],
            "sshForwards": [{"name": "Web", "localPort": 18080, "remoteHost": "127.0.0.1", "remotePort": 80}],
        })
        self.assertEqual(status, 201, created)
        rid = created["record"]["id"]
        self.request("PUT", f"/api/records/{rid}", {"sshHostKey": "fixture-fingerprint"})
        status, rk = self.request("POST", "/api/records", {"kind": "adb-vnc", "alias": "RK Board", "host": "0123456789ABCDEF"})
        self.assertEqual(status, 201, rk)
        status, exported = self.request("GET", "/api/config/export")
        self.assertEqual(status, 200, exported)
        raw = json.dumps(exported, ensure_ascii=False)
        for forbidden in ("never-export-this-password", "jump-only-secret", "password", "secret", "Protected",
                          "sshPrivateKey", "fixture-fingerprint", "sshJumpHostIds", "sshForwards", "Web", "autoPrepare"):
            self.assertNotIn(forbidden, raw)
        config = exported["config"]
        self.assertEqual((config["format"], config["version"], config["containsSecrets"]),
                         ("remote-helper-config", 1, False))
        self.assertTrue(config["exportedAt"].endswith("Z"))
        self.assertEqual(len(config["records"]), 3)
        office = next(item for item in config["records"] if item["alias"] == "Office Orin")
        self.assertEqual(set(office), {"kind", "alias", "host", "port", "username", "group", "pinned"})
        self.assertEqual((office["kind"], office["host"], office["port"], office["username"], office["group"], office["pinned"]),
                         ("rdp", "192.0.2.71", 3389, "orbbec", "Lab", True))
        board = next(item for item in config["records"] if item["alias"] == "RK Board")
        self.assertEqual((board["kind"], board["host"], board["username"], board["port"]),
                         ("adb-vnc", "0123456789ABCDEF", "", 5900))

    def test_portable_config_cross_instance_idempotent_import_without_restoring_credentials(self):
        status, source = self.request("POST", "/api/records", {
            "alias": "Orin", "host": "192.0.2.72", "username": "orbbec", "password": "source-only-password",
            "group": "Lab", "pinned": True, "autoPrepare": True,
        })
        self.assertEqual(status, 201, source)
        status, rk = self.request("POST", "/api/records", {"kind": "adb-vnc", "alias": "RK", "host": "RK-SERIAL-001"})
        self.assertEqual(status, 201, rk)
        status, exported = self.request("GET", "/api/config/export")
        self.assertEqual(status, 200)
        config = json.dumps(exported["config"], ensure_ascii=False)
        with tempfile.TemporaryDirectory() as target_dir:
            target = Backend(target_dir, vault=SecretVault(Path(target_dir), "file"), launcher=self.launcher, provisioner=False)
            target.set_token("test-token")
            def route(method, path, body=None):
                response = target.handle(method, path, "test-token", None if body is None else json.dumps(body))
                return response.status, json.loads(response.body)
            status, first = route("POST", "/api/config/import", {"config": config})
            self.assertEqual(status, 200, first)
            self.assertEqual((first["added"], first["skipped"], len(first["records"])), (2, 0, 2))
            rdp = next(item for item in first["records"] if item["kind"] == "rdp")
            self.assertEqual((rdp["alias"], rdp["pinned"], rdp["hasPassword"], rdp["hasSshKey"], rdp["autoPrepare"], rdp["sshForwards"]),
                             ("Orin", True, False, False, False, []))
            status, second = route("POST", "/api/config/import", {"config": config})
            self.assertEqual((status, second["added"], second["skipped"]), (200, 0, 2))
            status, listed = route("GET", "/api/bootstrap")
            self.assertEqual(len(listed["records"]), 2)
            disk = (Path(target_dir) / "records.json").read_text(encoding="utf-8")
            self.assertNotIn("source-only-password", disk)
            for stored in json.loads(disk)["records"]:
                self.assertIsNone(stored.get("secret"))
                self.assertIsNone(stored.get("sshPrivateKeyEncrypted"))
                self.assertIsNone(stored.get("sshKeyPassphraseEncrypted"))

    def test_portable_config_rejects_invalid_or_secret_payloads_atomically(self):
        def route(config):
            return self.request("POST", "/api/config/import", {"config": json.dumps(config, ensure_ascii=False)})
        status, _ = self.request("POST", "/api/config/import", {"config": "not json"})
        self.assertEqual(status, 400)
        for bad in (
            {"format": "other", "version": 1, "containsSecrets": False, "records": []},
            {"format": "remote-helper-config", "version": 2, "containsSecrets": False, "records": []},
            {"format": "remote-helper-config", "version": True, "containsSecrets": False, "records": []},
            {"format": "remote-helper-config", "version": 1, "containsSecrets": True, "records": []},
            {"format": "remote-helper-config", "version": 1, "containsSecrets": False, "records": {}},
            {"format": "remote-helper-config", "version": 1, "containsSecrets": False,
             "records": [{"alias": "N", "host": f"192.0.2.{i}"} for i in range(501)]},
        ):
            status, error = route(bad)
            self.assertEqual(status, 400, error)
        status, _ = self.request("POST", "/api/config/import", {"config": "x" * (512 * 1024 + 1)})
        self.assertEqual(status, 400)
        status, error = route({"format": "remote-helper-config", "version": 1, "containsSecrets": False,
                               "records": [{"alias": "Leak", "host": "192.0.2.74", "password": "do-not-import"}]})
        self.assertEqual(status, 400, error)
        self.assertNotIn("do-not-import", json.dumps(error))
        for field in ("passwordProtected", "sshPrivateKeyProtected", "sshKeyPassphraseProtected",
                      "sshPrivateKeyEncrypted", "sshKeyPassphraseEncrypted"):
            status, error = route({"format": "remote-helper-config", "version": 1, "containsSecrets": False,
                                   "records": [{"alias": "Encrypted", "host": "192.0.2.78", field: "ciphertext-from-other-client"}]})
            self.assertEqual(status, 400, error)
            self.assertNotIn("ciphertext-from-other-client", json.dumps(error))
        before = self.backend.records_path.read_bytes() if self.backend.records_path.exists() else None
        status, _ = route({"format": "remote-helper-config", "version": 1, "containsSecrets": False,
                           "records": [{"alias": "Should Not Commit", "host": "192.0.2.75"}, {"alias": "Broken", "host": "bad host"}]})
        self.assertEqual(status, 400)
        after = self.backend.records_path.read_bytes() if self.backend.records_path.exists() else None
        self.assertEqual(after, before)
        self.assertEqual(self.backend._state["records"], [])
        status, dedup = route({"format": "remote-helper-config", "version": 1, "containsSecrets": False,
                               "records": [{"alias": "A", "host": "192.0.2.76"}, {"alias": "B", "host": "192.0.2.76"}]})
        self.assertEqual((status, dedup["added"], dedup["skipped"]), (200, 1, 1))
        status, extras = route({"format": "remote-helper-config", "version": 1, "containsSecrets": False,
                                "records": [{"alias": "Extras", "host": "192.0.2.77", "username": "orbbec", "autoPrepare": True,
                                             "sshJumpHostIds": ["missing"], "sshForwards": [{"name": "Ignored", "localPort": 18080, "remoteHost": "127.0.0.1", "remotePort": 80}],
                                             "sshHostKey": "untrusted-pin"}]})
        self.assertEqual((status, extras["added"]), (200, 1))
        extra = next(item for item in extras["records"] if item["alias"] == "Extras")
        self.assertEqual((extra["autoPrepare"], extra["sshJumpHostIds"], extra["sshForwards"]), (False, [], []))
        self.assertNotIn("do-not-import", self.backend.log_path.read_text(encoding="utf-8"))
        before_count = len(self.backend._state["records"])
        with mock.patch.object(self.backend, "_save", side_effect=OSError("disk unavailable")):
            status, error = route({"format": "remote-helper-config", "version": 1, "containsSecrets": False,
                                   "records": [{"alias": "Not Persisted", "host": "192.0.2.79"}]})
        self.assertEqual(status, 500, error)
        self.assertEqual(len(self.backend._state["records"]), before_count)
        self.assertNotIn("Not Persisted", [record["alias"] for record in self.backend._state["records"]])

    def test_credential_backup_preview_confirm_encryption_and_rollback(self):
        passphrase = "backup-export-pass-123"
        secret = "backup-only-password-91"
        status, _ = self.request("POST", "/api/records", {"alias": "备份 Orin", "host": "192.0.2.91", "port": 3391,
                                                         "username": "orbbec", "password": secret, "group": "Lab", "pinned": True})
        self.assertEqual(status, 201)
        status, _ = self.request("POST", "/api/records", {"alias": "无密 Win", "host": "192.0.2.92", "username": "administrator"})
        self.assertEqual(status, 201)
        status, exported = self.request("POST", "/api/backup/export", {"passphrase": passphrase})
        self.assertEqual(status, 200, exported)
        self.assertNotIn(secret, json.dumps(exported, ensure_ascii=False))
        self.assertNotIn(passphrase, json.dumps(exported, ensure_ascii=False))
        envelope = exported["backup"]
        self.assertEqual((envelope["format"], envelope["version"], envelope["kdf"], envelope["iterations"], envelope["cipher"]),
                         ("remote-helper-backup", 1, "pbkdf2-sha256", 600000, "aes-256-gcm"))
        envelope_text = json.dumps(envelope, ensure_ascii=False)
        payload = json.loads(credential_backup.open_backup(envelope_text, passphrase))
        self.assertEqual([(r["alias"], r["port"], r["password"], r["autoPrepare"]) for r in payload["records"]],
                         [("备份 Orin", 3391, secret, False), ("无密 Win", 3389, "", False)])
        with tempfile.TemporaryDirectory() as other_dir, tempfile.TemporaryDirectory() as checkout:
            target = Backend(other_dir, vault=SecretVault(Path(other_dir), "file"), launcher=self.launcher,
                             provisioner=False, opener=checkout)
            target.set_token("test-token")
            def call(method, path, body=None):
                response = target.handle(method, path, "test-token", None if body is None else json.dumps(body))
                return response.status, json.loads(response.body)
            status, _ = call("POST", "/api/records", {"alias": "已有同目标", "host": "192.0.2.92", "username": "other",
                                                     "password": "keep-existing-password"})
            self.assertEqual(status, 201)
            payload_body = {"backup": envelope_text, "passphrase": passphrase}
            status, preview = call("POST", "/api/backup/restore", {**payload_body, "confirmed": False})
            self.assertEqual((status, preview["confirmed"], preview["added"], preview["willAdd"], preview["skipped"], preview["total"],
                              preview["records"]), (200, False, 0, 1, 1, 2, None))
            self.assertEqual(len(target._state["records"]), 1)
            status, restored = call("POST", "/api/backup/restore", {**payload_body, "confirmed": True})
            self.assertEqual((status, restored["confirmed"], restored["added"], restored["skipped"], len(restored["records"])),
                             (200, True, 1, 1, 2), restored)
            self.assertEqual(restored["records"][1]["alias"], "备份 Orin")
            disk = Path(other_dir, "records.json").read_text(encoding="utf-8")
            self.assertNotIn(secret, disk)
            self.assertNotIn("keep-existing-password", disk)
            self.assertNotIn(envelope_text, disk)
            status, reexported = call("POST", "/api/backup/export", {"passphrase": "verify-target-pass-456"})
            self.assertEqual(status, 200)
            verify = json.loads(credential_backup.open_backup(json.dumps(reexported["backup"], ensure_ascii=False), "verify-target-pass-456"))
            rows = {r["alias"]: r for r in verify["records"]}
            self.assertEqual(rows["已有同目标"]["password"], "keep-existing-password")
            self.assertEqual((rows["备份 Orin"]["password"], rows["备份 Orin"]["pinned"], rows["备份 Orin"]["port"], rows["备份 Orin"]["group"]),
                             (secret, True, 3391, "Lab"))
            status, again = call("POST", "/api/backup/restore", {**payload_body, "confirmed": True})
            self.assertEqual((status, again["added"], again["skipped"]), (200, 0, 2))
            log = target.log_path.read_text(encoding="utf-8")
            for value in (secret, passphrase, "keep-existing-password", "verify-target-pass-456"):
                self.assertNotIn(value, log)
            wrong = "incorrect-backup-pass-789"
            status, rejected = call("POST", "/api/backup/restore", {"backup": envelope_text, "passphrase": wrong, "confirmed": True})
            self.assertEqual(status, 400)
            self.assertIn("口令不正确", rejected["error"]["message"])
            self.assertNotIn(wrong, json.dumps(rejected))
            tampered = dict(envelope)
            raw = bytearray(base64.b64decode(tampered["ciphertext"]))
            raw[len(raw) // 2] ^= 1
            tampered["ciphertext"] = base64.b64encode(raw).decode("ascii")
            status, rejected = call("POST", "/api/backup/restore", {"backup": json.dumps(tampered), "passphrase": passphrase, "confirmed": True})
            self.assertEqual(status, 400)
            self.assertIn("口令不正确", rejected["error"]["message"])
            status, _ = call("POST", "/api/backup/export", {"passphrase": "too-short"})
            self.assertEqual(status, 400)
            self.assertEqual(len(target._state["records"]), 2)
            # New payload not already present in target, then fail the durable save: preview-only additions must not remain in memory.
            status, _ = self.request("POST", "/api/records", {"alias": "待回滚", "host": "192.0.2.93", "password": "rollback-only-secret"})
            self.assertEqual(status, 201)
            status, export_rollback = self.request("POST", "/api/backup/export", {"passphrase": "rollback-export-pass-321"})
            self.assertEqual(status, 200)
            before = [dict(record) for record in target._state["records"]]
            with mock.patch.object(target, "_save", side_effect=OSError("disk unavailable")):
                status, failed = call("POST", "/api/backup/restore", {"backup": json.dumps(export_rollback["backup"]),
                                                                     "passphrase": "rollback-export-pass-321", "confirmed": True})
            self.assertEqual(status, 500, failed)
            self.assertEqual(target._state["records"], before)
            # A damaged local credential must abort export, not silently omit that record's secrets.
            self.backend._state["records"][0]["secret"] = "f1." + base64.urlsafe_b64encode(b"broken" * 8).decode("ascii")
            status, failed_export = self.request("POST", "/api/backup/export", {"passphrase": "unused-backup-pass-000"})
            self.assertIn(status, (409, 503), failed_export)
            self.assertNotIn("backup", failed_export)
            self.assertNotIn("unused-backup-pass-000", json.dumps(failed_export, ensure_ascii=False))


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

    def test_display_arguments_and_public_command(self):
        self.assertEqual(FreeRdpLauncher.display_arguments("default"), ["/size:1280x800"])
        self.assertEqual(FreeRdpLauncher.display_arguments("1920x1080"), ["/size:1920x1080"])
        self.assertEqual(FreeRdpLauncher.display_arguments("fullscreen", True), ["/f", "/multimon"])
        for screen, multi in (("unknown", False), ("default", True), ("1280x800", True)):
            with self.assertRaises(ValueError):
                FreeRdpLauncher.display_arguments(screen, multi)
        args = FreeRdpLauncher.arguments("/usr/bin/xfreerdp", "192.0.2.8", 3389, "u", screen="1600x900")
        self.assertIn("/size:1600x900", args)
        self.assertNotIn("/size:1280x800", args)
        self.assertNotIn("/f", args)
        full = FreeRdpLauncher.arguments("/usr/bin/xfreerdp", "192.0.2.8", 3389, "u", screen="fullscreen", multimonitor=True)
        self.assertIn("/f", full)
        self.assertIn("/multimon", full)
        self.assertNotIn("/size:1280x800", full)
        self.assertEqual(FreeRdpLauncher.public_command("192.0.2.8", 3389, "u", has_password=False),
                         "xfreerdp /v:192.0.2.8:3389 /u:u /cert:tofu /size:1280x800")
        self.assertIn("/size:1920x1080", FreeRdpLauncher.public_command("192.0.2.8", 3389, "u", screen="1920x1080"))
        self.assertIn("/multimon", FreeRdpLauncher.public_command("192.0.2.8", 3389, "u", screen="fullscreen", multimonitor=True))

    def test_display_options_backend_round_trip_and_validation(self):
        class Launcher:
            def __init__(self):
                self.calls = []
                self.options = []

            def public_command(self, host, port, username, *, has_password=True, screen="default", multimonitor=False):
                self.options.append((screen, multimonitor))
                size = " /f" if screen == "fullscreen" else " /size:" + ("1280x800" if screen == "default" else screen)
                return "xfreerdp /v:%s:%d /u:%s%s%s" % (host, port, username, size, " /multimon" if multimonitor else "")

            def launch(self, host, port, username, password, *, screen="default", multimonitor=False):
                self.calls.append((host, port, screen, multimonitor))

        with tempfile.TemporaryDirectory() as tmp:
            vault = SecretVault(Path(tmp), "file")
            launcher = Launcher()
            backend = Backend(tmp, vault=vault, launcher=launcher, provisioner=False)
            backend.set_token("token")

            def request(method, target, body=None):
                response = backend.handle(method, target, "token", None if body is None else json.dumps(body))
                return response.status, json.loads(response.body)

            status, created = request("POST", "/api/records", {"host": "hd.example", "username": "u", "rdpScreen": "1920x1080"})
            self.assertEqual(status, 201)
            self.assertEqual((created["record"]["rdpScreen"], created["record"]["rdpMultiMonitor"]), ("1920x1080", False))
            rid = created["record"]["id"]
            status, connected = request("POST", f"/api/records/{rid}/connect")
            self.assertEqual(status, 200)
            self.assertEqual(launcher.calls[-1], ("hd.example", 3389, "1920x1080", False))
            self.assertEqual(connected["command"], "xfreerdp /v:hd.example:3389 /u:u /size:1920x1080")
            status, updated = request("PUT", f"/api/records/{rid}", {"rdpScreen": "fullscreen", "rdpMultiMonitor": True})
            self.assertEqual(status, 200)
            self.assertEqual((updated["record"]["rdpScreen"], updated["record"]["rdpMultiMonitor"]), ("fullscreen", True))
            status, connected = request("POST", f"/api/records/{rid}/connect")
            self.assertEqual(status, 200)
            self.assertEqual(launcher.calls[-1], ("hd.example", 3389, "fullscreen", True))
            self.assertEqual(connected["command"], "xfreerdp /v:hd.example:3389 /u:u /f /multimon")

            before = (Path(tmp) / "records.json").read_text(encoding="utf-8")
            for method, target, body in (
                ("POST", "/api/records", {"host": "bad.example", "rdpScreen": "800x600"}),
                ("POST", "/api/records", {"host": "bad.example", "rdpScreen": "fullscreen", "rdpMultiMonitor": "false"}),
                ("PUT", f"/api/records/{rid}", {"rdpScreen": "1280x800"}),
                ("PUT", f"/api/records/{rid}", {"rdpScreen": "default", "rdpMultiMonitor": True}),
            ):
                self.assertEqual(request(method, target, body)[0], 400, body)
            self.assertEqual((Path(tmp) / "records.json").read_text(encoding="utf-8"), before)
            status, vnc = request("POST", "/api/records", {"host": "0123456789ABCDEF", "kind": "adb-vnc"})
            self.assertEqual(status, 201)
            self.assertEqual(vnc["record"]["rdpScreen"], "default")
            vnc_id = vnc["record"]["id"]
            self.assertEqual(request("PUT", f"/api/records/{vnc_id}", {"rdpMultiMonitor": True})[0], 400)
            # 旧记录缺少字段时保持兼容，载入新实例后仍使用保存的选项。
            reloaded = Backend(tmp, vault=vault, launcher=launcher, provisioner=False)
            reloaded.set_token("token")
            response = reloaded.handle("POST", f"/api/records/{rid}/connect", "token", None)
            self.assertEqual(response.status, 200)
            self.assertEqual(launcher.calls[-1], ("hd.example", 3389, "fullscreen", True))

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

    def test_running_child_is_reaped_without_waiting_for_another_launch(self):
        with tempfile.TemporaryDirectory() as tmp:
            fake_rdp = Path(tmp) / "fake-rdp"
            fake_rdp.write_text("#!/bin/sh\nsleep 1\n", encoding="utf-8")
            fake_rdp.chmod(0o755)
            launcher = FreeRdpLauncher(Path(tmp) / "rdp.log", binary=str(fake_rdp))
            with mock.patch.dict(os.environ, {"DISPLAY": ":99"}):
                launcher.launch("192.0.2.4", 3389, "u", "")
            self.assertEqual(len(launcher._children), 1)
            pid = launcher._children[0].pid
            deadline = time.monotonic() + 4
            while time.monotonic() < deadline:
                try:
                    os.kill(pid, 0)
                except ProcessLookupError:
                    break
                time.sleep(0.05)
            else:
                self.fail("closed FreeRDP child remained a zombie until another launch")
            # 内核回收与观察线程从列表移除是两个相邻事件，给移除一次有界的调度机会。
            while time.monotonic() < deadline and any(child.pid == pid for child in launcher._children):
                time.sleep(0.02)
            self.assertEqual(launcher._children, [])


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

    def test_open_port_alone_is_not_treated_as_ready(self):
        from remote_helper.provisioner import PrepareJob
        def blocked_paramiko(name, *args, **kwargs):
            if name == "paramiko":
                raise ImportError("test SSH module unavailable")
            return __import__(name, *args, **kwargs)
        with tempfile.TemporaryDirectory() as tmp, \
                mock.patch("remote_helper.provisioner.socket.create_connection") as connect, \
                mock.patch("builtins.__import__", side_effect=blocked_paramiko) as importing:
            prov = SshProvisioner(tmp)
            job = PrepareJob("p-ready", "r-ready")
            with self.assertRaises(ProvisionFailure) as caught:
                prov._prepare(job, "192.0.2.47", 3389, "nvidia", "pw")
            self.assertTrue(caught.exception.code.startswith("SSH_"))
            connect.assert_not_called()
            self.assertTrue([call for call in importing.call_args_list if call.args and call.args[0] == "paramiko"])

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


class HeadlessProvisionerTests(unittest.TestCase):
    def test_generated_helpers_match_pinned_baselines(self):
        def sha(text):
            return hashlib.sha256((text + "\n").encode("utf-8")).hexdigest()

        self.assertEqual(sha(headless.XorgConfig), headless.MANAGED_XORG_SHA256)
        self.assertEqual(sha(headless.XorgConfig), "b1720016c39d297e091c531b817bbfbc737a73b94ef5ac234d724707a17bbd32")
        self.assertNotEqual(sha(headless.XorgConfig), "3280d90b4cdcc39f14566e8810e194a3ffabf4be6a867332655dab29442d0ae3")
        self.assertEqual(sha(headless.MonitorsConfig), headless.MANAGED_MONITORS_SHA256)
        self.assertEqual(sha(headless.KeyringHelper), "cd8f01b376e668f4a1b373c91a5e3d1b37023cb4c59cd1d67944c2479facbc44")
        self.assertEqual(sha(headless.build_unit(1000)), "f11c90bbe7dd1b35aa9116247450253996ec6b41d133c9188c49e1a8679aee3c")
        self.assertEqual(headless.LEGACY_KEYRING_HELPER_SHA256, "a2bde9c28e0f746d914818ec4ab810e19be3e983e6dd06391df5568f25fff4ab")
        self.assertNotEqual(sha(headless.KeyringHelper), headless.LEGACY_KEYRING_HELPER_SHA256)
        display = headless.build_configure_display(1000)
        self.assertIn(headless.STOCK_XORG_SHA256, display)
        self.assertIn("*) exit 72 ;;", display)
        self.assertIn("RH_HEADLESS_XORG", display)
        self.assertNotIn("@UID@", display)
        self.assertNotIn("@XORG_CONFIG@", display)
        layout = headless.build_configure_monitors(1000)
        self.assertIn('uid="$(id -u)"', layout)
        self.assertIn('[ "$uid" = 1000 ]', layout)
        self.assertIn('mv -f -- "$tmp" "$monitors"', layout)
        self.assertNotIn("sudo", layout)
        self.assertNotIn("systemctl", layout)
        restore = headless.build_restore_display(1000)
        self.assertIn(headless.STOCK_XORG_SHA256, restore)
        self.assertIn(headless.MANAGED_XORG_SHA256, restore)
        self.assertIn(headless.MANAGED_MONITORS_SHA256, restore)
        self.assertIn('hash_of "$backup/xorg.conf.orig"', restore)
        self.assertIn('mktemp /etc/X11/.xorg.conf.rh-restore.XXXXXX', restore)
        self.assertIn('rm -f -- "$monitors"', restore)
        self.assertIn('*) exit 72 ;;', restore)
        self.assertNotIn("@", restore)
        self.assertNotIn("\r", restore)
        self.assertNotIn("systemctl", restore)
        for invalid in (0, -1, True, 2147483648):
            with self.assertRaises(ValueError):
                headless.build_restore_display(invalid)
        install = headless.build_install_keyring(1000)
        self.assertIn("User=1000", install)
        self.assertIn('os.environ["CREDENTIALS_DIRECTORY"]', install)
        self.assertIn("SO_PEERCRED", install)
        self.assertNotIn("sys.argv", install)
        self.assertNotIn("@UID@", install)
        self.assertNotIn("@UNIT@", install)
        self.assertNotIn("\r", install)
        for invalid in (0, -1, True, 2147483648):
            with self.assertRaises(ValueError):
                headless.build_install_keyring(invalid)

    def test_keyring_helper_waits_for_owner_without_activating_service_then_unlocks_peer(self):
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            runtime = root / "runtime"
            keyring = runtime / "keyring"
            credentials = root / "credentials"
            state = root / "state"
            binary = root / "bin"
            for directory in (keyring, credentials, state, binary):
                directory.mkdir(parents=True)
            password = b"Keyring-Test#94"
            (credentials / "keyring-password").write_bytes(password)
            stub = binary / "busctl"
            stub.write_text("\n".join([
                f"#!{sys.executable}",
                "import os, sys",
                "from pathlib import Path",
                "state = Path(os.environ['RH_TEST_STATE'])",
                "args = sys.argv[1:]",
                "kind = ('owner' if 'GetConnectionUnixProcessID' in args else",
                "        'property' if 'get-property' in args else 'other')",
                "with (state / 'calls').open('a', encoding='utf-8') as log:",
                "    log.write(kind + '\\n')",
                "if kind == 'owner' and (state / 'ready').exists():",
                "    print('u', os.environ['RH_TEST_OWNER'])",
                "    raise SystemExit(0)",
                "if kind == 'property':",
                "    print('b false' if (state / 'unlocked').exists() else 'b true')",
                "    raise SystemExit(0)",
                "raise SystemExit(1)",
                "",
            ]), encoding="utf-8")
            stub.chmod(0o755)
            systemctl = binary / "systemctl"
            systemctl.write_text("#!/bin/sh\nexit 1\n", encoding="utf-8")
            systemctl.chmod(0o755)
            helper = root / "gnome-rdp-keyring-unlock"
            helper.write_text(headless.KeyringHelper + "\n", encoding="utf-8")
            listener = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
            listener.bind(str(keyring / "control"))
            listener.listen(1)
            listener.settimeout(12)
            request = b"\0" + struct.pack(">III", 12 + len(password), 1, len(password)) + password
            received = {}

            def serve():
                connection, _ = listener.accept()
                with connection:
                    data = b""
                    while len(data) < len(request):
                        chunk = connection.recv(len(request) - len(data))
                        if not chunk:
                            break
                        data += chunk
                    received["request"] = data
                    (state / "unlocked").write_text("yes", encoding="utf-8")
                    connection.sendall(struct.pack(">II", 8, 0))

            thread = threading.Thread(target=serve, daemon=True)
            thread.start()
            env = os.environ.copy()
            env.update(RH_TEST_STATE=str(state), RH_TEST_OWNER=str(os.getpid()),
                       XDG_RUNTIME_DIR=str(runtime), CREDENTIALS_DIRECTORY=str(credentials),
                       PATH=str(binary) + os.pathsep + env.get("PATH", ""))
            process = subprocess.Popen([sys.executable, str(helper)], env=env,
                                       stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
            try:
                calls = state / "calls"
                end = time.monotonic() + 5
                while not calls.exists() and time.monotonic() < end:
                    time.sleep(0.02)
                self.assertTrue(calls.exists() and calls.read_text(encoding="utf-8").strip(), "helper 应等待登录会话注册服务")
                early = calls.read_text(encoding="utf-8").splitlines()
                self.assertTrue(set(early) <= {"owner"}, early)
                (state / "ready").write_text("yes", encoding="utf-8")
                stdout, stderr = process.communicate(timeout=12)
            finally:
                if process.poll() is None:
                    process.kill()
                    process.wait(timeout=5)
                listener.close()
                thread.join(timeout=2)
            self.assertEqual(process.returncode, 0, stdout + stderr)
            self.assertEqual(received.get("request"), request)
            self.assertIn("Login Keyring 已解锁", stdout)
            self.assertNotIn("other", calls.read_text(encoding="utf-8").splitlines(), "不得使用会激活服务的 status 命令")

    @staticmethod
    def _detect(**overrides):
        fields = {
            "installed": "0", "rdp_port": "0", "grdctl": "0",
            "os_family": "ubuntu", "os_version": "24.04", "desktop": "gnome", "desktop_checked": "1",
            "tls_configured": "0", "service_enabled": "0", "service_active": "0",
            "jetson": "1", "grd_major": "42", "xorg_running": "1",
            "uid": "1000", "gdm_ready": "1", "keyring_locked": "1",
            "unlock_present": "0", "monitor_count": "0",
            "xorg_state": "stock", "monitors_xml": "absent",
        }
        fields.update(overrides)
        return "noise\nDETECT " + " ".join(
            f"{key}={value}" for key, value in fields.items() if value is not None
        ) + "\n"

    def _run(self, detection, rcs, ready_on_second=True, password="test-only-s3cret"):
        class FakeChannel:
            def __init__(self):
                self.closed = False
                self.timeout = None
            def settimeout(self, value):
                self.timeout = value
            def close(self):
                self.closed = True

        class FakeClient:
            def __init__(self):
                self.closed = False
                self.channel = FakeChannel()
            def set_missing_host_key_policy(self, policy):
                self.policy = policy
            def connect(self, **kwargs):
                self.connect_args = kwargs
            def invoke_shell(self, **kwargs):
                return self.channel
            def close(self):
                self.closed = True

        client = FakeClient()
        class AuthenticationException(Exception):
            pass
        class SSHException(Exception):
            pass
        fake = types.SimpleNamespace(
            SSHClient=lambda: client, AuthenticationException=AuthenticationException, SSHException=SSHException,
        )
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        prov = SshProvisioner(tmp.name)
        calls = {"uploads": [], "shell": [], "exec": []}
        rc_values = iter(rcs)

        def upload(target_client, temporary, content):
            self.assertIs(target_client, client)
            path = f"/tmp/rh-headless-test-{len(calls['uploads'])}.sh"
            calls["uploads"].append((path, content))
            temporary.append(path)
            return path

        def exec_command(target_client, command, timeout):
            self.assertIs(target_client, client)
            calls["exec"].append(command)
            if command.startswith("bash "):
                return 0, detection
            return 0, ""

        def shell(channel, command, timeout, secret_line=None):
            self.assertIs(channel, client.channel)
            calls["shell"].append((command, timeout, secret_line))
            return next(rc_values)

        prov._upload_content = mock.Mock(side_effect=upload)
        prov._exec = mock.Mock(side_effect=exec_command)
        prov._shell = mock.Mock(side_effect=shell)
        probe = iter(([True] if " rdp_port=1 " in detection + " " else ([False, True] if ready_on_second else [False] * 31)))
        prov._port_open = mock.Mock(side_effect=lambda *args: next(probe))
        job = PrepareJob("p-headless", "r-headless")
        with mock.patch.dict(sys.modules, {"paramiko": fake}):
            try:
                result = prov._prepare(job, "192.0.2.50", 3389, "nvidia", password)
                error = None
            except ProvisionFailure as exc:
                result = None
                error = exc
        return prov, job, result, error, calls, client

    def test_headless_first_prepare_orders_scripts_and_protects_password(self):
        password = "only-in-secret-input-9f41"
        prov, job, result, error, calls, client = self._run(self._detect(), [0] * 12, password=password)
        self.assertIsNone(error)
        self.assertEqual(result, "远程桌面及所需的显示与登录环境已准备，3389 端口已接受连接；登录仍需 RDP 客户端验证")
        self.assertEqual((job.stage, job.message), ("verify", "正在确认远程桌面端口已就绪…"))
        uploads = calls["uploads"]
        self.assertEqual(len(uploads), 10)
        contents = [item[1] for item in uploads]
        self.assertTrue(contents[2].endswith(headless.build_install_keyring(1000)))
        self.assertTrue(contents[3].endswith(headless.build_configure_display(1000)))
        self.assertTrue(contents[4].endswith(headless.build_configure_monitors(1000)))
        self.assertTrue(contents[5].endswith(headless.WaitForDisplayScript))
        self.assertTrue(contents[6].endswith(headless.RestoreKeyringScript))
        shells = calls["shell"]
        self.assertEqual(shells[0], ("stty -echo", 10, None))
        self.assertEqual(shells[1], ("sudo -S -p '' -v", 10, password))
        self.assertTrue(shells[2][0].startswith("sudo -n env DEBIAN_FRONTEND=noninteractive bash "))
        self.assertEqual(shells[3][0], "sudo -n bash " + prov._quote(uploads[2][0]))
        self.assertEqual((shells[3][1], shells[3][2]), (130, password))
        self.assertEqual(shells[4][0], "sudo -n bash " + prov._quote(uploads[3][0]))
        self.assertEqual(shells[4][1:], (60, None))
        self.assertEqual(shells[5][0], "bash " + prov._quote(uploads[4][0]))
        self.assertEqual(shells[5][1:], (20, None))
        self.assertEqual(shells[6], ("sudo -n systemctl restart gdm3", 60, None))
        self.assertEqual(shells[7][0], "bash " + prov._quote(uploads[5][0]))
        self.assertEqual((shells[7][1], shells[7][2]), (65, None))
        self.assertEqual(shells[8][0], "sudo -n bash " + prov._quote(uploads[6][0]))
        self.assertEqual((shells[8][1], shells[8][2]), (110, None))
        self.assertEqual(shells[10][0], "bash " + prov._quote(uploads[8][0]) + " 'nvidia'")
        self.assertEqual((shells[10][1], shells[10][2]), (30, password))
        self.assertEqual([call[1:] for call in shells if call[2] is not None],
                         [(10, password), (130, password), (30, password)])
        for command, _timeout, _secret in shells:
            self.assertNotIn(password, command)
        for _path, content in uploads:
            data = content.encode("utf-8") if isinstance(content, str) else content
            self.assertNotIn(password.encode("utf-8"), data)
        self.assertEqual(calls["exec"][-1], "rm -f " + " ".join(prov._quote(path) for path, _ in uploads))
        self.assertTrue(client.closed and client.channel.closed)

    def test_headless_reuses_known_display_and_skips_display_scripts(self):
        detection = self._detect(
            installed="1", grdctl="1", keyring_locked="0", unlock_present="1", monitor_count="1",
        )
        _prov, _job, result, error, calls, _client = self._run(detection, [0, 0, 0, 0])
        self.assertIsNone(error)
        self.assertIn("显示与登录环境", result)
        # Port is closed, but the known display and keyring need no privileged work.
        shells = calls["shell"]
        self.assertEqual(shells[0][0], "stty -echo")
        self.assertEqual(shells[1][0], "bash '/tmp/rh-headless-test-1.sh'")
        self.assertEqual(len(calls["uploads"]), 4)
        contents = [content for _path, content in calls["uploads"]]
        self.assertTrue(all(b"RH_HEADLESS" not in content and b"LoadCredential=" not in content for content in contents))

    def test_physical_display_restores_stock_instead_of_reapplying_virtual_output(self):
        detection = self._detect(
            installed="1", grdctl="1", keyring_locked="0", unlock_present="1",
            rdp_port="0", tls_configured="1", service_enabled="1", service_active="1",
            physical_display="1", xorg_state="managed", monitors_xml="managed", monitor_count="1",
        )
        prov, job, result, error, calls, client = self._run(detection, [0] * 9)
        self.assertIsNone(error)
        self.assertIn("显示与登录环境", result)
        uploads = calls["uploads"]
        contents = [item[1] for item in uploads]
        self.assertEqual(len(uploads), 7)
        self.assertTrue(contents[1].endswith(headless.build_restore_display(1000)))
        self.assertNotIn(headless.build_configure_display(1000), contents)
        self.assertNotIn(headless.build_configure_monitors(1000), contents)
        self.assertTrue(contents[2].endswith(headless.WaitForDisplayScript))
        self.assertTrue(contents[3].endswith(headless.RestoreKeyringScript))
        shells = calls["shell"]
        self.assertEqual(shells[0], ("stty -echo", 10, None))
        self.assertEqual(shells[1], ("sudo -S -p '' -v", 10, "test-only-s3cret"))
        self.assertEqual(shells[2], ("sudo -n bash " + prov._quote(uploads[1][0]), 60, None))
        self.assertEqual(shells[3], ("sudo -n systemctl restart gdm3", 60, None))
        self.assertEqual(shells[4], ("bash " + prov._quote(uploads[2][0]), 65, None))
        self.assertEqual(shells[5], ("sudo -n bash " + prov._quote(uploads[3][0]), 110, None))
        self.assertEqual(shells[6][0], "bash " + prov._quote(uploads[4][0]))
        self.assertEqual(shells[8][0], "bash " + prov._quote(uploads[6][0]))
        self.assertNotIn("configure_display", str(contents))
        self.assertTrue(client.closed and client.channel.closed)

    def test_restore_failure_does_not_restart_or_reconfigure(self):
        detection = self._detect(
            installed="1", grdctl="1", keyring_locked="0", unlock_present="1",
            physical_display="1", xorg_state="managed", monitors_xml="managed", monitor_count="1",
        )
        _prov, _job, result, error, calls, client = self._run(detection, [0, 0, 72])
        self.assertIsNone(result)
        self.assertEqual(error.code, "DISPLAY_RESTORE_FAILED")
        self.assertIn("校验码 72", str(error))
        self.assertEqual(len(calls["uploads"]), 2)
        self.assertEqual(len(calls["shell"]), 3)
        self.assertTrue(client.closed and client.channel.closed)

    def test_physical_display_with_stock_output_avoids_all_display_changes(self):
        detection = self._detect(
            installed="1", grdctl="1", keyring_locked="0", unlock_present="1",
            physical_display="1", xorg_state="stock", monitors_xml="absent", monitor_count="1",
            rdp_port="0", tls_configured="1", service_enabled="1", service_active="1",
        )
        _prov, _job, result, error, calls, _client = self._run(detection, [0, 0, 0, 0])
        self.assertIsNone(error)
        contents = [content for _path, content in calls["uploads"]]
        self.assertEqual(len(contents), 4)
        self.assertTrue(all(b"RH_HEADLESS" not in content and b"LoadCredential=" not in content for content in contents))
        self.assertFalse(any("restart gdm3" in command for command, _timeout, _secret in calls["shell"]))

    def test_headless_revalidation_errors_happen_before_shell_or_changes(self):
        cases = [
            ({"installed": "1", "grdctl": "0"}, "RDP_CONFIGURE_FAILED"),
            ({"uid": "0"}, "PREPARE_FAILED"),
            ({"uid": None}, "PREPARE_FAILED"),
            ({"uid": "1000x"}, "PREPARE_FAILED"),
            ({"gdm_ready": "0"}, "HEADLESS_GDM_UNSUPPORTED"),
            ({"keyring_locked": None}, "KEYRING_UNAVAILABLE"),
            ({"keyring_locked": "2"}, "KEYRING_UNAVAILABLE"),
            ({"monitor_count": None}, "HEADLESS_DISPLAY_PROBE_FAILED"),
            ({"monitor_count": "none"}, "HEADLESS_DISPLAY_PROBE_FAILED"),
            ({"monitor_count": "0", "xorg_state": "custom"}, "HEADLESS_DISPLAY_UNSUPPORTED"),
            ({"monitor_count": "0", "monitors_xml": "custom"}, "HEADLESS_DISPLAY_UNSUPPORTED"),
        ]
        for overrides, expected in cases:
            with self.subTest(expected=expected, overrides=overrides):
                _prov, _job, result, error, calls, client = self._run(self._detect(**overrides), [])
                self.assertIsNone(result)
                self.assertEqual(error.code, expected)
                self.assertEqual([path for path, _content in calls["uploads"]], ["/tmp/rh-headless-test-0.sh"])
                self.assertIsInstance(calls["uploads"][0][1], bytes)
                self.assertEqual(calls["shell"], [])
                self.assertTrue(calls["exec"][-1].startswith("rm -f "))
                self.assertTrue(client.closed)

    def test_keyring_failure_codes_do_not_continue_to_display(self):
        for rc, expected in ((61, "KEYRING_EXISTING_UNKNOWN"), (65, "KEYRING_UNLOCK_FAILED"), (60, "KEYRING_INSTALL_FAILED")):
            with self.subTest(rc=rc):
                _prov, _job, result, error, calls, client = self._run(self._detect(), [0, 0, 0, rc])
                self.assertIsNone(result)
                self.assertEqual(error.code, expected)
                self.assertEqual(len(calls["uploads"]), 3)
                self.assertEqual(len(calls["shell"]), 4)
                self.assertTrue(client.closed)

    def test_display_validation_failure_code_is_preserved_and_stops(self):
        _prov, _job, result, error, calls, client = self._run(self._detect(), [0, 0, 0, 0, 72])
        self.assertIsNone(result)
        self.assertEqual(error.code, "HEADLESS_DISPLAY_CONFIG_FAILED")
        self.assertIn("校验码 72", str(error))
        self.assertEqual(len(calls["uploads"]), 4)
        self.assertEqual(len(calls["shell"]), 5)
        self.assertTrue(client.closed)

    def test_regular_gnome_path_does_not_require_sudo(self):
        detection = self._detect(
            installed="1", grdctl="1", jetson="0", xorg_running="0", rdp_port="0",
        )
        _prov, _job, result, error, calls, _client = self._run(detection, [0, 0, 0, 0])
        self.assertIsNone(error)
        self.assertEqual(result, "远程桌面已配置，3389 端口已接受连接；请使用 RDP 客户端登录")
        self.assertEqual(len(calls["uploads"]), 4)
        self.assertEqual([call[0].split()[0] for call in calls["shell"]], ["stty", "bash", "bash", "bash"])

    def test_thor_uses_regular_gnome_path_without_orin_headless_changes(self):
        detection = self._detect(
            installed="1", grdctl="1", jetson="1", xorg_running="1", rdp_port="0",
            thor="1", gdm_ready="0", keyring_locked="1", unlock_present="0",
            uid="0", monitor_count="-1", xorg_state="other", monitors_xml="other",
        )
        _prov, job, result, error, calls, client = self._run(detection, [0, 0, 0, 0])
        self.assertIsNone(error)
        self.assertEqual(result, "Jetson AGX Thor 的远程桌面已配置，3389 端口已接受连接；请使用 RDP 客户端登录")
        self.assertEqual((job.stage, job.message), ("verify", "正在确认远程桌面端口已就绪…"))
        self.assertEqual(len(calls["uploads"]), 4)
        self.assertEqual([call[0].split()[0] for call in calls["shell"]], ["stty", "bash", "bash", "bash"])
        for command, _timeout, _secret in calls["shell"]:
            self.assertNotIn("sudo", command)
            self.assertNotIn("gdm3", command)
        self.assertTrue(client.closed)

    def test_thor_ready_report_is_read_only(self):
        detection = self._detect(
            installed="1", grdctl="1", jetson="1", xorg_running="1", rdp_port="1", thor="1",
            tls_configured="1", service_enabled="1", service_active="1",
        )
        _prov, job, result, error, calls, client = self._run(detection, [])
        self.assertIsNone(error)
        self.assertEqual(result, "远程桌面已就绪，无需修改设备；登录仍需 RDP 客户端验证")
        self.assertEqual((job.stage, job.message), ("verify", "远端服务能力已满足，3389 端口可达"))
        self.assertEqual(calls["shell"], [])
        self.assertEqual(len(calls["uploads"]), 1)
        self.assertTrue(client.closed)

    def test_thor_detection_is_independent_of_orin_nx_and_nano(self):
        script = (ROOT / "remote_helper" / "scripts" / "detect.sh").read_text(encoding="utf-8")
        self.assertIn("grep -qaE 'Jetson( AGX)? Thor' /sys/firmware/devicetree/base/model; then thor=1", script)
        self.assertIn("printf 'DETECT os_family=%s os_version=%s desktop=gnome desktop_checked=%s installed=%s grdctl=%s tls_configured=%s service_enabled=%s service_active=%s rdp_port=%s", script)
        self.assertIn("for status in /sys/class/drm/card*-*/status", script)
        self.assertIn("*-Writeback-*) continue ;;", script)
        self.assertIn('echo "DETECT physical_display=$physical_display"', script)
        self.assertNotIn("Jetson Thor", script.split("thor=0", 1)[0])
        self.assertIn("grep -qaE 'Jetson Orin (NX|Nano)' /sys/firmware/devicetree/base/model; then jetson=1", script)
        model = re.compile(r"Jetson Orin (NX|Nano)")
        self.assertTrue(model.search("NVIDIA Jetson Orin NX 16GB"))
        self.assertTrue(model.search("NVIDIA Jetson Orin Nano Engineering Reference Developer Kit Super"))
        self.assertIsNone(model.search("NVIDIA Jetson AGX Orin 64GB"))
        self.assertIsNone(model.search("NVIDIA Jetson AGX Thor T5000"))


class BrandingTests(unittest.TestCase):
    def test_linux_scalable_icon_matches_canonical_master(self):
        canonical = ROOT.parent / "assets" / "icon" / "remote-helper.svg"
        packaged = ROOT / "packaging" / "remote-helper.svg"
        self.assertEqual(packaged.read_bytes(), canonical.read_bytes())
        artwork = packaged.read_text(encoding="utf-8")
        for token in ('viewBox="0 0 1024 1024"', 'id="rh-bg"', 'id="rh-plate"', 'id="rh-ink"', "#ffdf9e", "#1437b8"):
            self.assertIn(token, artwork)
        self.assertNotIn("#2456f0", artwork)

    def test_windows_icon_has_classic_frames_with_transparency(self):
        raw = (ROOT.parent / "assets" / "icon" / "remote-helper.ico").read_bytes()
        reserved, kind, count = struct.unpack_from("<HHH", raw)
        self.assertEqual((reserved, kind, count), (0, 1, 9))
        sizes = (16, 20, 24, 32, 40, 48, 64, 128, 256)
        data_end = 6 + count * 16
        for index, expected in enumerate(sizes):
            width, height, colors, _, planes, depth, length, offset = struct.unpack_from("<BBBBHHII", raw, 6 + index * 16)
            self.assertEqual((width, height, colors, planes, depth), (expected & 0xFF, expected & 0xFF, 0, 1, 32))
            self.assertLessEqual(offset + length, len(raw))
            self.assertGreaterEqual(offset, data_end)
            self.assertLessEqual(data_end, offset)
            data_end = offset + length
            if expected == 256:
                self.assertEqual(raw[offset:offset + 8], b"\x89PNG\r\n\x1a\n")
                self.assertEqual(struct.unpack_from(">II", raw, offset + 16), (256, 256))
            else:
                self.assertEqual(struct.unpack_from("<IiiHHII", raw, offset), (40, expected, expected * 2, 1, 32, 0, expected * expected * 4 + ((expected + 31) // 32) * 4 * expected))
        self.assertEqual(data_end, len(raw))

    def test_desktop_archive_ships_new_brand_mark(self):
        sys.path.insert(0, str(ROOT / "tools"))
        try:
            import build_release
        finally:
            sys.path.pop(0)
        with tempfile.TemporaryDirectory() as tmp:
            archive_path = build_release.build(Path(tmp) / "RemoteHelper-linux-x64.tar.gz")
            with tarfile.open(archive_path, "r:gz") as archive:
                icon = archive.getmember("RemoteHelper-linux/packaging/remote-helper.svg")
                self.assertEqual(icon.mode & 0o777, 0o644)
                self.assertEqual(
                    archive.extractfile(icon).read(),
                    (ROOT.parent / "assets" / "icon" / "remote-helper.svg").read_bytes(),
                )
                page = archive.extractfile("RemoteHelper-linux/app/ui/index.html").read().decode("utf-8")
                self.assertIn('id="brand-disc"', page)
                self.assertNotIn('<div class="brand-mark" aria-hidden="true"><svg width="19"', page)


if __name__ == "__main__":
    unittest.main(verbosity=2)
