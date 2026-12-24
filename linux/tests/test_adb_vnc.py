from __future__ import annotations

import base64
import hashlib
import json
import os
import socket
import struct
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from remote_helper.adb_vnc import (AdbResult, AdbVncConnector, AdbVncError, AdbVncSession,
                                   VncLoopbackServer)
from remote_helper.backend import Backend
from remote_helper.vault import SecretVault

_WS_KEYS: dict[int, str] = {}


def _unused_port() -> int:
    probe = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    probe.bind(("127.0.0.1", 0))
    port = probe.getsockname()[1]
    probe.close()
    return port


def _recv_exact(sock: socket.socket, length: int) -> bytes:
    data = bytearray()
    while len(data) < length:
        chunk = sock.recv(length - len(data))
        if not chunk:
            raise EOFError("socket closed")
        data.extend(chunk)
    return bytes(data)


def _recv_http_head(sock: socket.socket) -> str:
    data = bytearray()
    while not data.endswith(b"\r\n\r\n"):
        chunk = sock.recv(1)
        if not chunk:
            break
        data.extend(chunk)
    return data.decode("utf-8", "replace")


def _http_get(port: int, target: str) -> tuple[int, dict[str, str], bytes]:
    sock = socket.create_connection(("127.0.0.1", port), timeout=5)
    sock.settimeout(5)
    try:
        sock.sendall(("GET %s HTTP/1.1\r\nHost: 127.0.0.1:%d\r\nConnection: close\r\n\r\n" % (target, port)).encode())
        raw = bytearray()
        while True:
            chunk = sock.recv(65536)
            if not chunk:
                break
            raw.extend(chunk)
    finally:
        sock.close()
    head, _, body = bytes(raw).partition(b"\r\n\r\n")
    lines = head.decode("utf-8", "replace").split("\r\n")
    status = int(lines[0].split(" ", 2)[1])
    headers = {}
    for line in lines[1:]:
        name, sep, value = line.partition(":")
        if sep:
            headers[name.strip().lower()] = value.strip()
    return status, headers, body


def _ws_connect(server: VncLoopbackServer, *, token: str | None = None, origin: str | None = None,
                protocols: str = "binary", extra: str = "") -> socket.socket:
    sock = socket.create_connection(("127.0.0.1", server.port), timeout=5)
    sock.settimeout(5)
    key = base64.b64encode(os.urandom(16)).decode()
    headers = ["GET /ws?token=%s HTTP/1.1" % (server.token if token is None else token),
               "Host: 127.0.0.1:%d" % server.port,
               "Upgrade: websocket", "Connection: Upgrade",
               "Sec-WebSocket-Key: " + key, "Sec-WebSocket-Version: 13"]
    if origin is not None:
        headers.append("Origin: " + origin)
    if protocols:
        headers.append("Sec-WebSocket-Protocol: " + protocols)
    if extra:
        headers.append(extra)
    sock.sendall(("\r\n".join(headers) + "\r\n\r\n").encode())
    _WS_KEYS[sock.fileno()] = key
    return sock


def _ws_send(sock: socket.socket, opcode: int, payload: bytes, *, fin: bool = True) -> None:
    mask = os.urandom(4)
    first = (0x80 if fin else 0) | opcode
    length = len(payload)
    if length < 126:
        header = bytes((first, 0x80 | length))
    elif length <= 65535:
        header = struct.pack("!BBH", first, 0x80 | 126, length)
    else:
        header = struct.pack("!BBQ", first, 0x80 | 127, length)
    masked = bytes(byte ^ mask[index & 3] for index, byte in enumerate(payload))
    sock.sendall(header + mask + masked)


def _ws_recv(sock: socket.socket) -> tuple[int, bool, bytes]:
    b0, b1 = _recv_exact(sock, 2)
    length = b1 & 0x7F
    if length == 126:
        length = struct.unpack("!H", _recv_exact(sock, 2))[0]
    elif length == 127:
        length = struct.unpack("!Q", _recv_exact(sock, 8))[0]
    if b1 & 0x80:
        mask = _recv_exact(sock, 4)
        payload = _recv_exact(sock, length)
        payload = bytes(byte ^ mask[index & 3] for index, byte in enumerate(payload))
    else:
        payload = _recv_exact(sock, length) if length else b""
    return b0 & 0x0F, bool(b0 & 0x80), payload


class FakeVnc:
    def __init__(self):
        self.listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.listener.bind(("127.0.0.1", 0))
        self.listener.listen(4)
        self.listener.settimeout(5)
        self.port = self.listener.getsockname()[1]
        self.received = bytearray()
        self.connected = threading.Event()

    def accept(self) -> socket.socket:
        conn, _ = self.listener.accept()
        conn.settimeout(5)
        self.connected.set()
        return conn

    def close(self) -> None:
        self.listener.close()


class AdbVncServerTests(unittest.TestCase):
    def setUp(self):
        self.fake = FakeVnc()
        self.logs: list[str] = []
        self.server = VncLoopbackServer(self.fake.port, self.logs.append)
        self.addCleanup(self.server.dispose)
        self.addCleanup(self.fake.close)

    def test_static_assets_are_loopback_whitelisted(self):
        status, headers, body = _http_get(self.server.port, "/viewer.html")
        self.assertEqual(status, 200)
        self.assertTrue(headers["content-type"].startswith("text/html"))
        self.assertIn(b"<", body)
        self.assertIn("cache-control", headers)
        self.assertIn("no-referrer", headers.get("referrer-policy", ""))

        status, headers, body = _http_get(self.server.port, "/viewer.js")
        self.assertEqual(status, 200)
        self.assertEqual(headers["content-type"], "text/javascript; charset=utf-8")
        self.assertIn(b"import", body)

        for path in ("/viewer.exe", "/../secret", "/%2e%2e/secret", "/core/../../README.md", "/missing.js"):
            self.assertEqual(_http_get(self.server.port, path)[0], 404, path)

    def test_http_method_rejected(self):
        sock = socket.create_connection(("127.0.0.1", self.server.port), timeout=5)
        try:
            sock.sendall(b"POST /viewer.html HTTP/1.1\r\nHost: x\r\nContent-Length: 0\r\n\r\n")
            head = _recv_http_head(sock)
        finally:
            sock.close()
        self.assertTrue(head.startswith("HTTP/1.1 405") or not head)

    def test_websocket_rejects_bad_token_origin_and_version(self):
        for token in ("wrong", ""):
            sock = _ws_connect(self.server, token=token)
            try:
                head = _recv_http_head(sock)
            finally:
                sock.close()
            self.assertIn("403", head.splitlines()[0], token)

        sock = _ws_connect(self.server, origin="https://evil.example")
        try:
            head = _recv_http_head(sock)
        finally:
            sock.close()
        self.assertIn("403", head.splitlines()[0])

        sock = _ws_connect(self.server, extra="Sec-WebSocket-Version: 8")
        # duplicate header merges to "13, 8", which is not version 13 -> 400
        try:
            head = _recv_http_head(sock)
        finally:
            sock.close()
        self.assertIn("400", head.splitlines()[0])

    def test_websocket_returns_bad_gateway_when_vnc_port_closed(self):
        logs: list[str] = []
        closed_port = _unused_port()
        dead = VncLoopbackServer(closed_port, logs.append)
        try:
            sock = _ws_connect(dead)
            try:
                head = _recv_http_head(sock)
            finally:
                sock.close()
            self.assertIn("502", head.splitlines()[0])
            self.assertTrue(any("unreachable" in line for line in logs))
        finally:
            dead.dispose()

    def test_websocket_framing_bridge_binary_fragments_ping_close(self):
        sock = _ws_connect(self.server)
        vnc = None
        try:
            head = _recv_http_head(sock)
            lines = head.split("\r\n")
            self.assertTrue(lines[0].startswith("HTTP/1.1 101"), head)
            headers = {line.split(":", 1)[0].strip().lower(): line.split(":", 1)[1].strip()
                       for line in lines[1:] if ":" in line}
            expected = base64.b64encode(hashlib.sha1((_WS_KEYS[sock.fileno()] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode()).digest()).decode()
            self.assertEqual(headers["sec-websocket-accept"], expected)
            self.assertEqual(headers["sec-websocket-protocol"], "binary")

            vnc = self.fake.accept()
            vnc.sendall(b"RFB 003.008\n")
            opcode, fin, payload = _ws_recv(sock)
            self.assertEqual((opcode, fin, payload), (0x2, True, b"RFB 003.008\n"))

            _ws_send(sock, 0x2, b"\x01\x02", fin=False)
            _ws_send(sock, 0x0, b"\x03\x04", fin=True)
            self.assertEqual(_recv_exact(vnc, 4), b"\x01\x02\x03\x04")

            _ws_send(sock, 0x9, b"ping")
            self.assertEqual(_ws_recv(sock), (0xA, True, b"ping"))

            # a large payload crosses the 126/65535 length boundaries
            big = os.urandom(70_000)
            _ws_send(sock, 0x2, big)
            received = bytearray()
            while len(received) < len(big):
                received.extend(_recv_exact(vnc, len(big) - len(received)))
            self.assertEqual(bytes(received), big)

            _ws_send(sock, 0x8, struct.pack("!H", 1000))
            opcode, fin, payload = _ws_recv(sock)
            self.assertEqual(opcode, 0x8)
            self.assertEqual(payload, struct.pack("!H", 1000))
        finally:
            if vnc is not None:
                vnc.close()
            sock.close()

    def test_unmasked_client_frame_closes_bridge(self):
        sock = _ws_connect(self.server)
        vnc = None
        try:
            self.assertIn("101", _recv_http_head(sock))
            vnc = self.fake.accept()
            sock.sendall(bytes((0x82, 2)) + b"hi")
            try:
                opcode, fin, payload = _ws_recv(sock)
                self.assertEqual(opcode, 0x8)
            except (EOFError, ConnectionError):
                pass  # 直接断开浏览器连接也是明确的拒绝
            vnc.settimeout(5)
            try:
                self.assertEqual(vnc.recv(16), b"", "未掩码帧不得转发给 VNC 端口")
            except ConnectionError:
                pass
        finally:
            if vnc is not None:
                vnc.close()
            sock.close()


class FakeRunnerTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.vnc_port = _unused_port()
        self.calls: list[list[str]] = []
        self.adb_script: list[AdbResult] = []
        self.logs: list[str] = []
        self.adb_path = Path(self.tmp.name) / "adb"
        self.adb_path.write_bytes(b"fake adb for runner tests\n")

        def runner(adb, args, timeout):
            self.calls.append([adb, *args])
            self.assertEqual(adb, str(self.adb_path))
            if args[-1] == "get-state":
                return self.adb_script.pop(0)
            if args[2] == "forward" and args[3] == "tcp:0":
                return self.adb_script.pop(0)
            if args[3] == "--remove":
                return AdbResult(0, "", "")
            raise AssertionError(args)

        self.runner = runner
        self.connector = AdbVncConnector(self.tmp.name, adb_path=str(self.adb_path), runner=runner,
                                         log=self.logs.append)

    def _args(self):
        return [call[1:] for call in self.calls]

    def test_connect_opens_viewer_and_dispose_removes_forward_once(self):
        self.adb_script[:] = [AdbResult(0, "device\n", ""), AdbResult(0, "%d\n" % self.vnc_port, "")]
        opened: list[AdbVncSession] = []
        self.connector.opener = opened.append

        command = self.connector.connect("0123456789ABCDEF", 5900, "RK 调试板", "zh")

        self.assertEqual(len(opened), 1)
        session = opened[0]
        self.assertEqual(command, "ADB 0123456789ABCDEF → VNC tcp:5900")
        self.assertEqual(session.command, command)
        self.assertEqual(session.local_port, self.vnc_port)
        self.assertEqual(self._args(), [["-s", "0123456789ABCDEF", "get-state"],
                                       ["-s", "0123456789ABCDEF", "forward", "tcp:0", "tcp:5900"]])
        self.assertTrue(session.viewer_url.startswith("http://127.0.0.1:%d/viewer.html?" % session.server.port))
        self.assertIn("token=" + session.server.token, session.viewer_url)
        self.assertIn("serial=0123456789ABCDEF", session.viewer_url)
        self.assertIn("lang=zh", session.viewer_url)
        self.assertEqual(len(self.connector._sessions), 1)

        closed = []
        session.close_viewer = lambda: closed.append(True)
        session.dispose()
        session.dispose()
        self.assertEqual(closed, [True])
        self.assertEqual(self._args()[-1], ["-s", "0123456789ABCDEF", "forward", "--remove", "tcp:%d" % self.vnc_port])
        self.assertEqual(self.calls.count(self.calls[-1]), 1)
        self.assertEqual(self.connector._sessions, [])

    def test_close_all_and_dispose_close_live_sessions(self):
        self.adb_script[:] = [AdbResult(0, "device", ""), AdbResult(0, str(self.vnc_port), "")]
        sessions: list[AdbVncSession] = []
        self.connector.opener = sessions.append
        self.connector.connect("serial-1", 5900, "a", "en")
        self.connector.dispose()
        self.assertEqual(self.connector._sessions, [])
        self.assertEqual(sum(1 for args in self._args() if "--remove" in args), 1)
        self.connector.dispose()
        self.assertEqual(sum(1 for args in self._args() if "--remove" in args), 1)
        with self.assertRaises(AdbVncError) as ctx:
            self.connector.connect("serial-1", 5900, "a", "en")
        self.assertEqual(ctx.exception.code, "VNC_VIEWER_FAILED")

    def test_state_errors_do_not_try_forward(self):
        cases = [
            (AdbResult(1, "", "error: device unauthorized."), 409, "ADB_UNAUTHORIZED"),
            (AdbResult(1, "", "error: device offline"), 409, "ADB_OFFLINE"),
            (AdbResult(1, "", "error: device 'x' not found"), 404, "ADB_DEVICE_NOT_FOUND"),
            (AdbResult(1, "", "error: closed"), 502, "ADB_DEVICE_UNAVAILABLE"),
            (AdbResult(0, "", ""), 502, "ADB_DEVICE_UNAVAILABLE"),
        ]
        for result, status, code in cases:
            self.calls.clear()
            self.adb_script[:] = [result]
            with self.assertRaises(AdbVncError) as ctx:
                self.connector.connect("0123456789ABCDEF", 5900, "RK", "zh")
            self.assertEqual((ctx.exception.status, ctx.exception.code), (status, code), result)
            self.assertEqual(len(self.calls), 1, result)

    def test_forward_failure_and_invalid_port_cleanup_nothing_created(self):
        for forward_result in (AdbResult(1, "", "cannot bind listener"), AdbResult(0, "not-a-port", "")):
            self.calls.clear()
            self.adb_script[:] = [AdbResult(0, "device", ""), forward_result]
            with self.assertRaises(AdbVncError) as ctx:
                self.connector.connect("serial", 5900, "RK", "zh")
            self.assertEqual((ctx.exception.status, ctx.exception.code), (502, "ADB_FORWARD_FAILED"))
            self.assertFalse(any("--remove" in args for args in self._args()))
            self.assertEqual(self.connector._sessions, [])

    def test_viewer_failure_cleans_server_and_forward_once(self):
        self.adb_script[:] = [AdbResult(0, "device", ""), AdbResult(0, str(self.vnc_port), "")]

        def boom(_session):
            raise RuntimeError("webview missing")

        self.connector.opener = boom
        with self.assertRaises(AdbVncError) as ctx:
            self.connector.connect("serial", 5900, "RK", "zh")
        self.assertEqual((ctx.exception.status, ctx.exception.code), (500, "VNC_VIEWER_FAILED"))
        self.assertIn("webview missing", str(ctx.exception))
        self.assertEqual(sum(1 for args in self._args() if "--remove" in args), 1)
        self.assertEqual(self.connector._sessions, [])
        self.assertTrue(any("viewer open failed" in line for line in self.logs))

    def test_viewer_adb_error_propagates_and_cleans_once(self):
        self.adb_script[:] = [AdbResult(0, "device", ""), AdbResult(0, str(self.vnc_port), "")]

        def fail(_session):
            raise AdbVncError(503, "VNC_VIEWER_FAILED", "窗口不可用")

        self.connector.opener = fail
        with self.assertRaises(AdbVncError) as ctx:
            self.connector.connect("serial", 5900, "RK", "zh")
        self.assertEqual((ctx.exception.status, ctx.exception.code, str(ctx.exception)), (503, "VNC_VIEWER_FAILED", "窗口不可用"))
        self.assertEqual(sum(1 for args in self._args() if "--remove" in args), 1)

    def test_missing_adb_override_is_rejected(self):
        connector = AdbVncConnector(self.tmp.name, adb_path=str(Path(self.tmp.name) / "missing-adb"),
                                    runner=self.runner)
        with self.assertRaises(AdbVncError) as ctx:
            connector.connect("serial", 5900, "RK", "zh")
        self.assertEqual((ctx.exception.status, ctx.exception.code), (500, "ADB_UNAVAILABLE"))
        self.assertEqual(self.calls, [])

    def test_bundled_adb_is_default_when_present(self):
        connector = AdbVncConnector(self.tmp.name, runner=self.runner)
        with mock.patch.dict(os.environ, {}, clear=False):
            os.environ.pop("REMOTE_HELPER_ADB", None)
            resolved = connector._resolve_adb()
        self.assertTrue(Path(resolved).is_file())
        self.assertEqual(Path(resolved).name, "adb")


class FakeAdbConnector:
    def __init__(self):
        self.calls: list[tuple] = []
        self.closed = 0
        self.error: AdbVncError | None = None

    def connect(self, serial, port, alias, language):
        self.calls.append((serial, port, alias, language))
        if self.error is not None:
            raise self.error
        return "ADB %s → VNC tcp:%d" % (serial, port)

    def close_all(self):
        self.closed += 1


class BackendAdbVncTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        vault = SecretVault(Path(self.tmp.name), "file")
        self.fake = FakeAdbConnector()
        launched: list[tuple] = []

        class Launcher:
            @staticmethod
            def public_command(host, port, username, *, has_password=True):
                return "xfreerdp"

            def launch(self, host, port, username, password):
                launched.append((host, port, username, password))

        self.launched = launched
        self.backend = Backend(self.tmp.name, vault=vault, launcher=Launcher(), provisioner=False,
                               opener=lambda _url: None, adb_vnc=self.fake)
        self.backend.set_token("test-token")

    def request(self, method, target, body=None):
        response = self.backend.handle(method, target, "test-token", None if body is None else json.dumps(body))
        return response.status, json.loads(response.body)

    def create(self, **overrides):
        body = {"alias": "RK 调试板", "host": "0123456789ABCDEF", "port": 5900, "kind": "adb-vnc",
                "username": "", "password": "", "group": "未分组", "autoPrepare": False}
        body.update(overrides)
        return self.request("POST", "/api/records", body)

    def test_create_defaults_connect_language_and_no_password(self):
        status, data = self.create(port="", alias="")
        self.assertEqual(status, 201, data)
        record = data["record"]
        self.assertEqual((record["kind"], record["port"], record["host"], record["alias"]),
                         ("adb-vnc", 5900, "0123456789ABCDEF", "0123456789ABCDEF"))
        self.assertFalse(record["hasPassword"])
        self.assertFalse(record["autoPrepare"])
        self.assertNotIn("secret", record)

        status, data = self.request("POST", "/api/records/%s/connect" % record["id"], {"lang": "en-US"})
        self.assertEqual(status, 200, data)
        self.assertEqual(data["command"], "ADB 0123456789ABCDEF → VNC tcp:5900")
        self.assertEqual(data["target"], "0123456789ABCDEF")
        self.assertEqual(data["record"]["useCount"], 1)
        self.assertEqual(self.fake.calls, [("0123456789ABCDEF", 5900, "0123456789ABCDEF", "en")])
        self.assertEqual(self.launched, [], "ADB 记录不启动 FreeRDP / xfreerdp")
        self.assertGreater(data["record"]["lastConnectedAt"], 0)

        status, data = self.request("POST", "/api/records/%s/connect" % record["id"], {"lang": "zh"})
        self.assertEqual(status, 200)
        self.assertEqual(self.fake.calls[-1][3], "zh")

    def test_create_rejects_rdp_only_fields_and_bad_serial(self):
        cases = [
            (dict(host="rk board"), "ADB 设备标识"),
            (dict(host="-s"), "ADB 设备标识"),
            (dict(host=""), "ADB 设备标识"),
            (dict(username="root"), "不使用用户名"),
            (dict(password="secret"), "不使用密码"),
            (dict(autoPrepare=True), "不支持自动准备"),
            (dict(port="70000"), "端口"),
        ]
        for overrides, needle in cases:
            status, data = self.create(**overrides)
            self.assertEqual(status, 400, (overrides, data))
            self.assertIn(needle, data["error"]["message"], overrides)
        self.assertEqual(self.fake.calls, [])

    def test_kind_is_immutable_and_adb_edit_has_no_credentials(self):
        status, data = self.create()
        record_id = data["record"]["id"]
        status, data = self.request("PUT", "/api/records/" + record_id,
                                    {"alias": "RK 板卡", "host": "0123456789ABCDEF", "port": 5901})
        self.assertEqual(status, 200, data)
        self.assertEqual((data["record"]["kind"], data["record"]["alias"], data["record"]["port"]),
                         ("adb-vnc", "RK 板卡", 5901))

        for change in ({"kind": "rdp"}, {"kind": "teleport"}, {"username": "root"}, {"password": "x", "clearPassword": True},
                       {"autoPrepare": True}, {"host": "bad serial"}):
            status, data = self.request("PUT", "/api/records/" + record_id, change)
            self.assertEqual(status, 400, (change, data))
        self.assertNotIn("bad serial", self.backend.handle("GET", "/api/bootstrap", "test-token", None).body)
        status, data = self.request("POST", "/api/records/%s/connect" % record_id, {"lang": "zh"})
        self.assertEqual(status, 200)
        self.assertEqual(self.fake.calls[-1], ("0123456789ABCDEF", 5901, "RK 板卡", "zh"))

    def test_connection_errors_are_mapped_and_do_not_count(self):
        status, data = self.create()
        record_id = data["record"]["id"]
        self.fake.error = AdbVncError(409, "ADB_UNAUTHORIZED", "请先在设备上允许 USB 调试")
        status, data = self.request("POST", "/api/records/%s/connect" % record_id, {"lang": "zh"})
        self.assertEqual(status, 409, data)
        self.assertEqual(data["error"]["code"], "ADB_UNAUTHORIZED")
        self.assertIn("USB 调试", data["error"]["message"])

        self.fake.error = AdbVncError(502, "ADB_FORWARD_FAILED", "端口转发失败")
        status, data = self.request("POST", "/api/records/%s/connect" % record_id, None)
        self.assertEqual((status, data["error"]["code"]), (502, "ADB_FORWARD_FAILED"))

        self.fake.error = None
        status, data = self.request("GET", "/api/bootstrap")
        saved = [r for r in data["records"] if r["id"] == record_id][0]
        self.assertEqual(saved["useCount"], 0)
        self.assertIsNone(saved["lastConnectedAt"])
        self.assertEqual(self.launched, [])

    def test_shutdown_closes_vnc_sessions_and_rdp_remains_supported(self):
        self.assertEqual(self.create()[0], 201)
        status, data = self.request("POST", "/api/records",
                                    {"alias": "RDP", "host": "192.0.2.47", "port": 3389, "kind": "rdp",
                                     "username": "operator", "password": "demo-secret", "group": "未分组", "autoPrepare": False})
        self.assertEqual(status, 201, data)
        self.assertEqual(data["record"]["kind"], "rdp")
        self.assertTrue(data["record"]["hasPassword"])
        status, _ = self.request("POST", "/api/records/%s/connect" % data["record"]["id"], {})
        self.assertEqual(status, 200)
        self.assertEqual(self.launched[-1], ("192.0.2.47", 3389, "operator", "demo-secret"))

        response = self.backend.handle("POST", "/api/shutdown", "test-token", None)
        self.assertEqual(response.status, 200)
        self.assertEqual(self.fake.closed, 1)


if __name__ == "__main__":
    unittest.main()
