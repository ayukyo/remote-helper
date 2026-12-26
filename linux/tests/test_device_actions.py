from __future__ import annotations

import base64
import json
import os
import socket
import subprocess
import sys
import tempfile
import types
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from remote_helper.adb_vnc import AdbResult, AdbVncConnector, AdbVncError
from remote_helper.backend import Backend
from remote_helper.device_actions import DeviceActions, DeviceOperationError, _capture_rdp, _reboot_rdp
from remote_helper import rfb
from remote_helper.vault import SecretVault


PNG = base64.b64decode(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="
)


class FakeAdb:
    def __init__(self, png=PNG):
        self.png = png
        self.screen_calls = []
        self.reboot_calls = []
        self.error = None

    def capture_screen(self, serial):
        self.screen_calls.append(serial)
        if self.error is not None:
            raise self.error
        return self.png

    def reboot(self, serial):
        self.reboot_calls.append(serial)
        if self.error is not None:
            raise self.error


class FakeLauncher:
    @staticmethod
    def public_command(host, port, username, *, has_password=True):
        return "fake-rdp"

    def launch(self, host, port, username, password):
        raise AssertionError("截图和重启不得启动远程桌面客户端")


class DeviceActionsTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.adb = FakeAdb()
        self.rdp_screenshots = []
        self.rdp_reboots = []
        self.opened = []
        self.png = PNG
        self.actions = DeviceActions(self.root, self.adb, opener=self.opened.append,
                                     rdp_screenshot=self.screenshot_rdp, rdp_reboot=self.reboot_rdp)

    def screenshot_rdp(self, *args):
        self.rdp_screenshots.append(args)
        return self.png

    def reboot_rdp(self, *args):
        self.rdp_reboots.append(args)

    def record(self, kind="rdp"):
        if kind == "adb-vnc":
            return {"kind": kind, "host": "0123456789ABCDEF", "alias": "RK 测试盒", "port": 5900}
        return {"kind": kind, "host": "192.0.2.47", "alias": "测试终端", "port": 3389,
                "username": " orbbec ", "passwordProtected": "masked"}

    def saved(self, record=None):
        result = self.actions.screenshot(record or self.record(), "Pa55word!")
        return result, Path(result["path"])

    def test_rdp_screenshot_saves_raw_png_privately_with_previews_and_dimensions(self):
        result, path = self.saved()
        self.assertEqual(len(self.rdp_screenshots), 1)
        self.assertEqual(self.rdp_screenshots[0], ("192.0.2.47", "orbbec", "Pa55word!", 3389, "测试终端"))
        self.assertEqual(self.adb.screen_calls, [])
        self.assertEqual(self.adb.reboot_calls, [])
        self.assertEqual(path.parent, (self.root / "screenshots").resolve())
        self.assertRegex(path.name, r"^remote-\d{8}-\d{6}-[0-9a-f]{8}\.png$")
        self.assertEqual(path.read_bytes(), PNG)
        self.assertEqual((result["width"], result["height"], result["bytes"]), (1, 1, len(PNG)))
        self.assertEqual(result["preview"], "data:image/png;base64," + base64.b64encode(PNG).decode())
        self.assertEqual(path.stat().st_mode & 0o777, 0o600)
        self.assertEqual(path.parent.stat().st_mode & 0o077, 0)
        self.assertNotIn("Pa55word!", json.dumps(result))

    def test_invalid_png_dimensions_magic_and_size_never_write_files(self):
        bad_cases = [b"", b"\x89PNG\r\n\x1a\n" + b"\0" * 16]
        not_chunk = bytearray(PNG)
        not_chunk[12] = 0
        bad_cases.append(bytes(not_chunk))
        zero_width = bytearray(PNG)
        zero_width[18:20] = b"\0\0"
        bad_cases.append(bytes(zero_width))
        bad_cases.append(PNG + b"\0" * (64 * 1024 * 1024))
        for data in bad_cases:
            with self.subTest(size=len(data), head=bytes(data[:24])):
                self.png = data
                with self.assertRaises(DeviceOperationError) as raised:
                    self.actions.screenshot(self.record(), "Pa55word!")
                self.assertEqual((raised.exception.status, raised.exception.code), (502, "SCREENSHOT_INVALID"))
        self.assertFalse((self.root / "screenshots").exists())

    def test_large_valid_png_saved_without_inline_preview(self):
        self.png = PNG + b"\0" * (6 * 1024 * 1024)
        result, path = self.saved()
        self.assertIsNone(result["preview"])
        self.assertEqual(result["bytes"], len(self.png))
        self.assertEqual(path.read_bytes(), self.png)

    def test_kind_dispatch_keeps_rk_on_adb_and_rdp_on_ssh_without_mixing(self):
        result, _ = self.saved(self.record("adb-vnc"))
        self.assertTrue(result["ok"])
        self.assertEqual(self.adb.screen_calls, ["0123456789ABCDEF"])
        self.assertEqual(self.rdp_screenshots, [])
        self.assertEqual(self.adb.reboot_calls, [])
        rk_result = self.actions.reboot(self.record("adb-vnc"), "unused")
        self.assertTrue(rk_result["accepted"])
        self.assertEqual(self.adb.reboot_calls, ["0123456789ABCDEF"])
        self.assertEqual(self.rdp_reboots, [])
        rdp_result = self.actions.reboot(self.record(), "Pa55word!")
        self.assertTrue(rdp_result["accepted"])
        self.assertEqual(self.rdp_reboots, [("192.0.2.47", "orbbec", "Pa55word!")])
        self.assertEqual(self.adb.reboot_calls, ["0123456789ABCDEF"])

    def test_open_only_allows_regular_generated_pngs_inside_the_screenshot_directory(self):
        _, path = self.saved()
        self.assertEqual(self.actions.open(str(path), False), {"ok": True})
        self.assertEqual(self.actions.open(str(path), True), {"ok": True})
        self.assertEqual(self.opened, [str(path), str((self.root / "screenshots").resolve())])
        other = self.root / "outside.png"
        other.write_bytes(PNG)
        (self.root / "screenshots" / "not-generated.png").write_bytes(PNG)
        link = self.root / "screenshots" / "remote-20260101-000000-0123abcd.png"
        if hasattr(os, "symlink"):
            os.symlink(other, link)
            candidates = [Path(link)]
        else:
            candidates = []
        candidates += [self.root / "logs" / "host.log", path.parent / ".." / "outside.png",
                       path.parent / "not-generated.png", path.parent / "missing.png", ""]
        for candidate in candidates:
            with self.subTest(candidate=str(candidate)):
                with self.assertRaises(DeviceOperationError) as raised:
                    self.actions.open(str(candidate), False)
                self.assertEqual((raised.exception.status, raised.exception.code), (404, "SCREENSHOT_NOT_FOUND"))
        self.assertEqual(len(self.opened), 2)
        self.actions._opener = mock.Mock(side_effect=OSError("no viewer"))
        with self.assertRaises(DeviceOperationError) as raised:
            self.actions.open(str(path), False)
        self.assertEqual((raised.exception.status, raised.exception.code), (500, "OPEN_SCREENSHOT_FAILED"))


class AdbFramebufferTests(unittest.TestCase):
    def make(self, text):
        self.text_calls = []

        def run_text(adb, args, timeout):
            self.text_calls.append((adb, args, timeout))
            if "forward" in args and "tcp:0" in args:
                return AdbResult(0, "45123\n", "")
            if "forward" in args:
                return AdbResult(0, "", "")
            return text(args)

        return AdbVncConnector(tempfile.mkdtemp(), adb_path=sys.executable, runner=run_text)

    def capture(self, connector, serial, capture, connect=None):
        client = mock.MagicMock()
        context = mock.MagicMock()
        context.__enter__.return_value = client
        kwargs = {"return_value": context}
        if connect is not None:
            kwargs = {"side_effect": connect}
        with mock.patch("remote_helper.adb_vnc.socket.create_connection", **kwargs) as create, \
                mock.patch("remote_helper.adb_vnc.rfb.capture_rfb", side_effect=capture) as receive:
            try:
                return connector.capture_screen(serial), create, receive, client, context
            except Exception as exc:
                exc._capture_mocks = (create, receive, client, context)
                raise

    def test_rfb_capture_uses_temporary_forward_cleans_up_and_reboot_only_sends_reboot(self):
        serial = "0123456789ABCDEF"
        connector = self.make(lambda _args: AdbResult(0, "device\n", ""))
        received = []

        def capture(stream, timeout):
            received.append((stream, timeout))
            return PNG

        png, create, receive, client, context = self.capture(connector, serial, capture)
        self.assertEqual(png, PNG)
        create.assert_called_once_with(("127.0.0.1", 45123), timeout=3.0)
        client.settimeout.assert_called_once_with(30.0)
        receive.assert_called_once_with(client, timeout=30.0)
        context.__exit__.assert_called_once()
        self.assertEqual([call[1] for call in self.text_calls], [
            ["-s", serial, "get-state"],
            ["-s", serial, "forward", "tcp:0", "tcp:5900"],
            ["-s", serial, "forward", "--remove", "tcp:45123"],
        ])
        self.assertFalse(any("exec-out" in call[1] or "screencap" in call[1] for call in self.text_calls))
        before = len(self.text_calls)
        connector.reboot(serial)
        self.assertEqual([call[1] for call in self.text_calls[before:]], [["-s", serial, "get-state"], ["-s", serial, "reboot"]])

    def test_capture_failures_are_stable_and_always_remove_forward(self):
        serial = "0123456789ABCDEF"
        offline = self.make(lambda _args: AdbResult(0, "offline\n", ""))
        with self.assertRaises(AdbVncError) as raised:
            offline.capture_screen(serial)
        self.assertEqual((raised.exception.status, raised.exception.code), (409, "ADB_OFFLINE"))
        self.assertEqual([call[1][-1] for call in self.text_calls], ["get-state"])
        cases = [
            (mock.Mock(side_effect=rfb.RfbTimeout()), None, (504, "SCREENSHOT_TIMEOUT")),
            (mock.Mock(side_effect=socket.timeout("timed out")), None, (504, "SCREENSHOT_TIMEOUT")),
            (mock.Mock(side_effect=rfb.RfbError("unsupported encoding")), None, (502, "SCREENSHOT_FAILED")),
            (mock.Mock(return_value=PNG), OSError("connection refused"), (502, "SCREENSHOT_FAILED")),
        ]
        for capture, connect, expected in cases:
            with self.subTest(expected=expected):
                connector = self.make(lambda _args: AdbResult(0, "device\n", ""))
                with self.assertRaises(AdbVncError) as raised:
                    self.capture(connector, serial, capture, connect)
                self.assertEqual((raised.exception.status, raised.exception.code), expected)
                self.assertEqual([call[1] for call in self.text_calls], [
                    ["-s", serial, "get-state"],
                    ["-s", serial, "forward", "tcp:0", "tcp:5900"],
                    ["-s", serial, "forward", "--remove", "tcp:45123"],
                ])


class SshTransportTests(unittest.TestCase):
    class Client:
        def __init__(self, stdout_text=b"", exit_code=0, write_error=None, read_error=None, exit_error=None):
            self.closed = 0
            self.written = []
            self.exit_code = exit_code
            self.write_error = write_error
            self.read_error = read_error
            self.exit_error = exit_error
            client = self

            class Channel:
                def recv_exit_status(self):
                    if client.exit_error:
                        raise client.exit_error
                    return client.exit_code

            class Stdout:
                channel = Channel()

                def read(self):
                    if client.read_error:
                        raise client.read_error
                    return stdout_text

            class Stdin:
                def write(self, text):
                    if client.write_error:
                        raise client.write_error
                    client.written.append(text)

                def flush(self):
                    pass

            self.commands = []
            self.stdout = Stdout()
            self.stdin = Stdin()

        def exec_command(self, script, timeout):
            self.commands.append((script, timeout))
            return self.stdin, self.stdout, None

        def close(self):
            self.closed += 1

    def test_screenshot_reads_base64_decodes_and_always_closes(self):
        client = self.Client(base64.b64encode(PNG) + b"\n")
        with mock.patch("remote_helper.device_actions._ssh", return_value=client) as connect:
            self.assertEqual(_capture_rdp("192.0.2.47", "orbbec", "secret", 3389, "alias"), PNG)
        connect.assert_called_once_with("192.0.2.47", "orbbec", "secret")
        self.assertEqual(len(client.commands), 1)
        self.assertEqual(client.commands[0][1], 30)
        self.assertIn("org.gnome.Shell.Screenshot", client.commands[0][0])
        self.assertIn("gnome-screenshot", client.commands[0][0])
        self.assertIn("import -window root", client.commands[0][0])
        self.assertEqual(client.closed, 1)

    def test_screenshot_transport_failures_map_to_stable_errors_and_close(self):
        for client, expected in [
            (self.Client(b"", 1), (502, "SCREENSHOT_UNSUPPORTED")),
            (self.Client(b"not base64!"), (502, "SCREENSHOT_INVALID")),
            (self.Client(read_error=RuntimeError("unexpected SSH channel failure")), (504, "SCREENSHOT_FAILED")),
            (self.Client(b"AA==", exit_error=EOFError("closed")), (504, "SCREENSHOT_FAILED")),
        ]:
            with self.subTest(expected=expected):
                with mock.patch("remote_helper.device_actions._ssh", return_value=client):
                    with self.assertRaises(DeviceOperationError) as raised:
                        _capture_rdp("host", "user", "secret", 3389, "alias")
                self.assertEqual((raised.exception.status, raised.exception.code), expected)
                self.assertNotIn("secret", str(raised.exception))
                self.assertNotIn("RuntimeError", str(raised.exception))
                self.assertEqual(client.closed, 1)

    def test_reboot_writes_sudo_password_only_to_ssh_input_and_confirms_exit(self):
        client = self.Client()
        with mock.patch("remote_helper.device_actions._ssh", return_value=client):
            _reboot_rdp("192.0.2.47", "orbbec", "Pa55word!")
        self.assertEqual(client.written, ["Pa55word!\n"])
        self.assertIn("systemctl reboot", client.commands[0][0])
        self.assertIn("sudo -S", client.commands[0][0])
        self.assertEqual(client.closed, 1)
        failed = self.Client(exit_code=1)
        with mock.patch("remote_helper.device_actions._ssh", return_value=failed):
            with self.assertRaises(DeviceOperationError) as raised:
                _reboot_rdp("host", "user", "Pa55word!")
        self.assertEqual((raised.exception.status, raised.exception.code), (502, "REBOOT_FAILED"))
        self.assertEqual(failed.closed, 1)
        unconfirmed = self.Client(write_error=BrokenPipeError("closed before sudo"))
        with mock.patch("remote_helper.device_actions._ssh", return_value=unconfirmed):
            with self.assertRaises(DeviceOperationError) as raised:
                _reboot_rdp("host", "user", "Pa55word!")
        self.assertEqual((raised.exception.status, raised.exception.code), (502, "REBOOT_UNCONFIRMED"))
        self.assertNotIn("Pa55word!", str(raised.exception))
        self.assertEqual(unconfirmed.closed, 1)

    def test_missing_ssh_credentials_never_connect(self):
        with mock.patch("remote_helper.device_actions._ssh") as ssh:
            ssh.side_effect = DeviceOperationError(409, "SSH_CREDENTIALS_REQUIRED", "credentials required")
            with self.assertRaises(DeviceOperationError) as raised:
                _capture_rdp("host", "", "", 3389, "alias")
        self.assertEqual(raised.exception.code, "SSH_CREDENTIALS_REQUIRED")


class BackendDeviceActionTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.vault = SecretVault(self.root, "file")
        self.adb = FakeAdb()
        self.external_opened = []
        self.rdp_screenshots, self.rdp_reboots, self.opened = [], [], []
        self.png = PNG

        def screenshot_rdp(*args):
            self.rdp_screenshots.append(args)
            return self.png

        def reboot_rdp(*args):
            self.rdp_reboots.append(args)

        self.actions = DeviceActions(self.root, self.adb, opener=self.opened.append,
                                     rdp_screenshot=screenshot_rdp, rdp_reboot=reboot_rdp)
        self.backend = Backend(self.root, vault=self.vault, launcher=FakeLauncher(), provisioner=False,
                               opener=self.external_opened.append, device_actions=self.actions)
        self.backend.set_token("test-token")

    def request(self, method, target, body=None, token="test-token"):
        response = self.backend.handle(method, target, token, None if body is None else json.dumps(body))
        return response.status, json.loads(response.body)

    def add(self, payload):
        status, data = self.request("POST", "/api/records", payload)
        self.assertEqual(status, 201, data)
        return data["record"]["id"]

    def rdp(self):
        return self.add({"kind": "rdp", "host": "192.0.2.47", "port": 3389, "username": "orbbec",
                         "password": "Pa55word!", "alias": "操作测试终端", "autoPrepare": False})

    def test_rdp_screenshot_reboot_and_open_through_authenticated_api(self):
        record = self.rdp()
        status, shot = self.request("POST", f"/api/records/{record}/screenshot", {})
        self.assertEqual(status, 200, shot)
        self.assertEqual(shot["preview"], "data:image/png;base64," + base64.b64encode(PNG).decode())
        self.assertEqual((shot["width"], shot["height"], shot["bytes"]), (1, 1, len(PNG)))
        path = Path(shot["path"])
        self.assertEqual(path.read_bytes(), PNG)
        self.assertEqual(self.rdp_screenshots, [("192.0.2.47", "orbbec", "Pa55word!", 3389, "操作测试终端")])
        self.assertEqual(self.adb.screen_calls, [])
        self.assertNotIn("Pa55word!", json.dumps(shot))
        self.assertNotIn("Pa55word!", self.backend.log_path.read_text(encoding="utf-8"))

        self.assertEqual(self.request("POST", "/api/screenshots/open", {"path": str(path), "folder": False}), (200, {"ok": True}))
        self.assertEqual(self.opened, [str(path)])
        status, error = self.request("POST", "/api/screenshots/open", {"path": str(self.root / "logs" / "host.log"), "folder": True})
        self.assertEqual((status, error["error"]["code"]), (404, "SCREENSHOT_NOT_FOUND"))
        self.assertEqual(len(self.opened), 1)

        route = f"/api/records/{record}/reboot"
        for body in [{}, {"confirmed": False}, {"confirmed": "true"}, {"confirmed": 1}, {"confirmed": None}]:
            status, error = self.request("POST", route, body)
            self.assertEqual((status, error["error"]["code"]), (409, "REBOOT_CONFIRMATION_REQUIRED"))
        self.assertEqual(self.request("POST", route, {"confirmed": True}, token="wrong")[0], 401)
        self.assertEqual(self.rdp_reboots, [])
        status, accepted = self.request("POST", route, {"confirmed": True})
        self.assertEqual((status, accepted["ok"], accepted["accepted"]), (200, True, True))
        self.assertEqual(self.rdp_reboots, [("192.0.2.47", "orbbec", "Pa55word!")])
        self.assertNotIn("Pa55word!", json.dumps(accepted))
        self.assertNotIn("Pa55word!", self.backend.log_path.read_text(encoding="utf-8"))

    def test_rk_screenshot_and_reboot_use_only_adb_and_never_open_forward(self):
        record = self.add({"kind": "adb-vnc", "host": "0123456789ABCDEF", "alias": "RK 操作测试", "port": 5900, "autoPrepare": False})
        status, shot = self.request("POST", f"/api/records/{record}/screenshot", {})
        self.assertEqual(status, 200, shot)
        self.assertEqual(Path(shot["path"]).read_bytes(), PNG)
        self.assertEqual(self.adb.screen_calls, ["0123456789ABCDEF"])
        self.assertEqual(self.adb.reboot_calls, [])
        self.assertEqual(self.rdp_screenshots, [])
        self.assertEqual((self.rdp_reboots, self.opened), ([], []))
        status, error = self.request("POST", f"/api/records/{record}/reboot", {})
        self.assertEqual((status, error["error"]["code"]), (409, "REBOOT_CONFIRMATION_REQUIRED"))
        self.assertEqual(self.adb.reboot_calls, [])
        self.assertEqual(self.request("POST", f"/api/records/{record}/reboot", {"confirmed": True})[0], 200)
        self.assertEqual(self.adb.reboot_calls, ["0123456789ABCDEF"])
        self.assertEqual(self.rdp_reboots, [])

    def test_transport_errors_are_sanitized_and_keep_record_available(self):
        record = self.add({"kind": "adb-vnc", "host": "0123456789ABCDEF", "alias": "传输错误测试", "port": 5900, "autoPrepare": False})
        self.adb.error = AdbVncError(504, "SCREENSHOT_TIMEOUT", "设备截图超时")
        status, error = self.request("POST", f"/api/records/{record}/screenshot", {})
        self.assertEqual((status, error["error"]["code"]), (504, "SCREENSHOT_TIMEOUT"))
        self.assertNotIn("Pa55word!", error["error"]["message"])
        self.assertEqual((self.request("GET", "/api/bootstrap")[0]), 200)
        self.adb.error = None
        self.adb.png = b"tiny"
        status, error = self.request("POST", f"/api/records/{record}/screenshot", {})
        self.assertEqual((status, error["error"]["code"]), (502, "SCREENSHOT_INVALID"))
        self.assertFalse((self.root / "screenshots").exists())


if __name__ == "__main__":
    unittest.main()
