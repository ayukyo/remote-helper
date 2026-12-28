from __future__ import annotations

import base64
import importlib.util
import json
import sys
import tempfile
import types
import unittest
from pathlib import Path
from unittest import mock

LINUX = Path(__file__).resolve().parents[1]
ROOT = LINUX.parent
sys.path.insert(0, str(LINUX))

from remote_helper.backend import Backend
from remote_helper.rdp_wake import RdpDesktopWake, build_remote_command, parse_result
from remote_helper.rdp_wake_script import UNLOCK_SCRIPT
from remote_helper.vault import SecretVault


def _load_script(path: Path):
    spec = importlib.util.spec_from_file_location("rh_unlock_module_under_test", path)
    module = importlib.util.module_from_spec(spec)
    assert spec.loader is not None
    spec.loader.exec_module(module)
    return module


class RdpWakeScriptTests(unittest.TestCase):
    def test_generated_script_and_generator_match_shared_source(self):
        shared = ROOT / "shared" / "rdp-wake" / "unlock.py"
        text = shared.read_text(encoding="utf-8").replace("\r\n", "\n")
        self.assertEqual(UNLOCK_SCRIPT, text)
        spec = importlib.util.spec_from_file_location("generate_rdp_wake_script", ROOT / "scripts" / "generate_rdp_wake_script.py")
        generator = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(generator)
        csharp, python = generator.render()
        self.assertEqual((LINUX / "remote_helper" / "rdp_wake_script.py").read_text(encoding="utf-8"), python)
        self.assertEqual((ROOT / "src" / "RemoteHelper" / "RdpWakeScript.g.cs").read_text(encoding="utf-8"), csharp)
        self.assertIn("Convert.FromBase64String", csharp)
        self.assertNotIn("\r", csharp)

    def test_script_parses_cleanly_and_has_fail_closed_gates(self):
        module = _load_script(ROOT / "shared" / "rdp-wake" / "unlock.py")
        self.assertEqual(module._key_spec("a"), ("a", False))
        self.assertEqual(module._key_spec("A"), ("a", True))
        self.assertEqual(module._key_spec("!"), ("1", True))
        self.assertEqual(module._key_spec("\n"), None)
        self.assertEqual(module._key_spec("中"), None)
        self.assertNotEqual(module._key_spec("~"), None)
        self.assertIn("sys.stdin.buffer.readline()", UNLOCK_SCRIPT)
        self.assertIn('props.get("Type") != "x11"', UNLOCK_SCRIPT)
        self.assertIn("gnome-shell", UNLOCK_SCRIPT)
        self.assertNotIn("subprocess.Popen", UNLOCK_SCRIPT)

    def test_remote_command_has_only_base64_script(self):
        command = build_remote_command()
        self.assertEqual(command, "python3 -c 'import base64;exec(base64.b64decode(\"" +
                         base64.b64encode(UNLOCK_SCRIPT.encode("utf-8")).decode("ascii") + "\").decode(\"utf-8\"))'")
        self.assertTrue(command.startswith("python3 -c "))
        self.assertNotIn("\n", command)

    def test_parse_result_is_fail_closed(self):
        self.assertEqual(parse_result("banner\nUNLOCKED\n", 0), "UNLOCKED")
        self.assertEqual(parse_result("ALREADY_UNLOCKED\r\n", 0), "ALREADY_UNLOCKED")
        self.assertEqual(parse_result("UNKNOWN\n", 0), "WAKE_UNAVAILABLE")
        self.assertEqual(parse_result("", 127), "PYTHON_UNAVAILABLE")
        self.assertEqual(parse_result(None, 0), "WAKE_UNAVAILABLE")
        self.assertEqual(parse_result("UNLOCKED trailing words\n", 0), "WAKE_UNAVAILABLE")


class RdpWakeExecutorTests(unittest.TestCase):
    def test_skip_reasons_do_not_probe(self):
        reached = []
        wake = RdpDesktopWake(reachable=lambda host: reached.append(host) or True,
                              execute=lambda *args: self.fail("must not execute"))
        for host, user, password in [("", "u", "pw"), ("h", "", "pw"), ("h", "u", ""), ("h", "u", None)]:
            self.assertEqual(wake.try_wake(host, user, password), "SKIPPED_NO_SAVED_PASSWORD")
        self.assertEqual(reached, [])

    def test_unreachable_and_thrown_executor_are_safe_tokens(self):
        closed = RdpDesktopWake(reachable=lambda host: False, execute=lambda *args: self.fail("must not execute"))
        self.assertEqual(closed.try_wake("board", "u", "pw"), "SSH_UNAVAILABLE")

        def boom(*_args):
            raise RuntimeError("secret text should never leak")

        broken = RdpDesktopWake(reachable=lambda host: True, execute=boom)
        self.assertEqual(broken.try_wake("board", "u", "pw"), "SSH_ERROR")

    def test_ssh_executor_sends_password_only_on_stdin(self):
        secret = "Only-Stdin!42"

        class FakeChannel:
            def __init__(self):
                self.shutdown = False
                self.status = 0

            def shutdown_write(self):
                self.shutdown = True

            def recv_exit_status(self):
                return self.status

        class FakeFile:
            def __init__(self, parent):
                self.parent = parent

            def write(self, text):
                self.parent.writes.append(text)

            def flush(self):
                pass

        class FakeOutput:
            def __init__(self):
                self.channel = FakeChannel()

            def read(self):
                return b"UNLOCKED\n"

        class FakeStdin(FakeFile):
            def __init__(self, parent, output):
                super().__init__(parent)
                self.channel = output.channel

        class FakeStdout:
            def __init__(self, output):
                self.channel = output.channel
                self.output = output

            def read(self):
                return self.output.read()

        class FakeClient:
            last = None

            def __init__(self):
                self.writes = []
                self.command = None
                self.connect_args = None
                self.closed = False
                FakeClient.last = self

            def set_missing_host_key_policy(self, policy):
                pass

            def connect(self, host, **kwargs):
                self.connect_args = (host, kwargs)

            def exec_command(self, command, timeout=None):
                self.command = command
                self.timeout = timeout
                output = FakeOutput()
                return FakeStdin(self, output), FakeStdout(output), object()

            def close(self):
                self.closed = True

        class AuthError(Exception):
            pass

        class SshError(Exception):
            pass

        fake_module = types.SimpleNamespace(
            AutoAddPolicy=lambda: object(), SSHClient=FakeClient,
            AuthenticationException=AuthError, SSHException=SshError,
        )
        with mock.patch.dict(sys.modules, {"paramiko": fake_module}):
            result = RdpDesktopWake._execute_over_ssh("10.9.150.108", "nvidia", secret)
        client = FakeClient.last
        self.assertEqual(result, "UNLOCKED")
        self.assertEqual(client.writes, [secret + "\n"])
        self.assertNotIn(secret, client.command)
        self.assertTrue(client.command.startswith("python3 -c "))
        self.assertEqual(client.connect_args[0], "10.9.150.108")
        self.assertEqual(client.connect_args[1]["username"], "nvidia")
        self.assertEqual(client.connect_args[1]["password"], secret)
        self.assertFalse(client.connect_args[1]["look_for_keys"])
        self.assertFalse(client.connect_args[1]["allow_agent"])
        self.assertTrue(client.closed)


class RdpWakeBackendTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.vault = SecretVault(Path(self.tmp.name), "file")

    def _backend(self, wake, launcher):
        backend = Backend(self.tmp.name, vault=self.vault, launcher=launcher, provisioner=False, rdp_wake=wake)
        backend.set_token("test-token")
        return backend

    def _post(self, backend, target, body=None):
        response = backend.handle("POST", target, "test-token", None if body is None else json.dumps(body))
        return response.status, json.loads(response.body)

    def test_unlock_happens_before_launch_and_password_is_not_logged(self):
        steps = []
        secret = "Rdp-Wake-Linux!42"

        def execute(host, user, password):
            steps.append(("wake", host, user, password == secret))
            return "UNLOCKED"

        class Launcher:
            @staticmethod
            def public_command(host, port, username, *, has_password=True):
                return f"xfreerdp /v:{host}:{port} /u:{username}"

            def launch(self, host, port, username, password):
                steps.append(("launch", host, port, username, password == secret))

        wake = RdpDesktopWake(reachable=lambda host: steps.append(("probe", host)) or True, execute=execute)
        backend = self._backend(wake, Launcher())
        status, created = self._post(backend, "/api/records", {"host": "10.9.150.108", "username": "nvidia", "password": secret})
        self.assertEqual(status, 201)
        status, result = self._post(backend, f"/api/records/{created['record']['id']}/connect")
        self.assertEqual(status, 200)
        self.assertEqual(steps, [("probe", "10.9.150.108"), ("wake", "10.9.150.108", "nvidia", True),
                                 ("launch", "10.9.150.108", 3389, "nvidia", True)])
        log = backend.log_path.read_text(encoding="utf-8")
        self.assertIn("RDP_WAKE host=10.9.150.108 outcome=UNLOCKED", log)
        self.assertNotIn(secret, log)
        self.assertNotIn(secret, json.dumps(result))
        self.assertEqual(result["record"]["useCount"], 1)

    def test_wake_refusal_or_error_keeps_launch_and_survives_launch_failure(self):
        launches = []

        class Launcher:
            fail = False

            @staticmethod
            def public_command(host, port, username, *, has_password=True):
                return "xfreerdp"

            def launch(self, host, port, username, password):
                launches.append(host)
                if self.fail:
                    raise RuntimeError("launch failed")

        launcher = Launcher()
        backend = self._backend(RdpDesktopWake(reachable=lambda host: True, execute=lambda *_: "LOCKED_UNSUPPORTED"), launcher)
        status, created = self._post(backend, "/api/records", {"host": "wayland.example", "username": "u", "password": "pw"})
        rid = created["record"]["id"]
        self.assertEqual(self._post(backend, f"/api/records/{rid}/connect")[0], 200)
        self.assertEqual(launches, ["wayland.example"])
        self.assertIn("outcome=LOCKED_UNSUPPORTED", backend.log_path.read_text(encoding="utf-8"))

        launcher.fail = True
        backend2 = self._backend(RdpDesktopWake(reachable=lambda host: True, execute=lambda *_: "SSH_ERROR"), launcher)
        _, created = self._post(backend2, "/api/records", {"host": "fail.example", "username": "u", "password": "pw"})
        status, _ = self._post(backend2, f"/api/records/{created['record']['id']}/connect")
        self.assertEqual(status, 500)
        self.assertEqual(launches[-1], "fail.example")

    def test_no_saved_password_or_fake_launcher_default_skips_wake(self):
        calls = []

        class Launcher:
            @staticmethod
            def public_command(host, port, username, *, has_password=True):
                return "xfreerdp"

            def launch(self, host, port, username, password):
                calls.append(("launch", host, password))

        wake = RdpDesktopWake(reachable=lambda host: calls.append(("probe", host)) or True,
                              execute=lambda *_: calls.append(("wake",)) or "UNLOCKED")
        backend = self._backend(wake, Launcher())
        _, created = self._post(backend, "/api/records", {"host": "nopass.example", "username": "u"})
        self.assertEqual(self._post(backend, f"/api/records/{created['record']['id']}/connect")[0], 200)
        self.assertEqual(calls, [("launch", "nopass.example", "")])

        # A test-injected launcher without explicit rdp_wake never touches SSH.
        offline = Backend(self.tmp.name, vault=self.vault, launcher=Launcher(), provisioner=False)
        self.assertIsNone(offline.rdp_wake)


if __name__ == "__main__":
    unittest.main()
