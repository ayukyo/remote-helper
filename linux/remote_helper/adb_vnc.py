"""Bundled USB ADB remote preview (RK / embedded Linux boards) for the Linux client.

The connection only listens on 127.0.0.1:
    page (WebKitGTK) --HTTP/WebSocket--> VncLoopbackServer --> 127.0.0.1:<adb forward> --> device VNC.
No system ADB, VNC client or browser is required; ADB is bundled with the package.
"""

from __future__ import annotations

import base64
import collections
import hashlib
import hmac
import os
import secrets
import shutil
import socket
import struct
import subprocess
import sys
import threading
import time
import urllib.parse
from pathlib import Path
from typing import Any, Callable

AdbResult = collections.namedtuple("AdbResult", "exitcode stdout stderr")


class AdbVncError(Exception):
    def __init__(self, status: int, code: str, message: str):
        super().__init__(message)
        self.status = status
        self.code = code


def _first_line(text: str) -> str:
    for line in (text or "").split("\n"):
        trimmed = line.strip()
        if trimmed:
            return trimmed
    return ""


def find_vnc_dir() -> Path:
    candidates: list[Path] = []
    explicit = os.environ.get("REMOTE_HELPER_VNC_DIR")
    if explicit:
        candidates.append(Path(explicit))
    ui_dir = os.environ.get("REMOTE_HELPER_UI_DIR")
    if ui_dir:
        candidates.append(Path(ui_dir).parent / "vnc")
    package_root = Path(__file__).resolve().parent.parent
    candidates.extend([package_root / "app" / "vnc", package_root.parent / "app" / "vnc"])
    if getattr(sys, "_MEIPASS", None):
        candidates.insert(0, Path(sys._MEIPASS) / "app" / "vnc")
    for candidate in candidates:
        if (candidate / "viewer.html").is_file() and (candidate / "core" / "rfb.js").is_file():
            return candidate.resolve()
    raise RuntimeError("找不到 Remote Helper 的内嵌 VNC 远程桌面资源（app/vnc）。")


def _run_process(adb: str, args: list[str], timeout: float) -> AdbResult:
    try:
        proc = subprocess.run([adb, *args], stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                              stderr=subprocess.PIPE, timeout=timeout, check=False)
    except subprocess.TimeoutExpired as exc:
        raise AdbVncError(504, "ADB_TIMEOUT", "ADB 命令执行超时，请检查 USB 连接后重试。") from exc
    except OSError as exc:
        raise AdbVncError(500, "ADB_UNAVAILABLE",
                          f"内置 ADB 工具无法运行（{exc}）。请确认 remote_helper/vendor/adb 存在且可执行。") from exc
    return AdbResult(proc.returncode, proc.stdout.decode("utf-8", "replace").strip(),
                     proc.stderr.decode("utf-8", "replace").strip())


def _run_binary_process(adb: str, args: list[str], timeout: float) -> AdbResult:
    """Capture raw stdout for binary device output such as a PNG screenshot."""
    try:
        proc = subprocess.run([adb, *args], stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                              stderr=subprocess.PIPE, timeout=timeout, check=False)
    except subprocess.TimeoutExpired as exc:
        raise AdbVncError(504, "SCREENSHOT_TIMEOUT", "等待设备返回截图超时，请检查 USB 连接与屏幕状态后重试。") from exc
    except OSError as exc:
        raise AdbVncError(500, "ADB_UNAVAILABLE", "内置 ADB 工具无法运行，请确认 ADB 存在且可执行。") from exc
    return AdbResult(proc.returncode, proc.stdout, proc.stderr.decode("utf-8", "replace").strip())


class AdbVncSession:
    def __init__(self, owner: "AdbVncConnector", adb_path: str, serial: str, device_port: int, local_port: int,
                 alias: str, language: str, viewer_url: str, command: str, server: "VncLoopbackServer"):
        self._owner = owner
        self.adb_path = adb_path
        self.serial = serial
        self.device_port = device_port
        self.local_port = local_port
        self.alias = alias
        self.language = language
        self.viewer_url = viewer_url
        self.command = command
        self.server = server
        self.close_viewer: Callable[[], Any] | None = None
        self._disposed = False
        self._lock = threading.Lock()

    def dispose(self) -> None:
        with self._lock:
            if self._disposed:
                return
            self._disposed = True
            close = self.close_viewer
            self.close_viewer = None
        if close is not None:
            try:
                close()
            except Exception as exc:
                self._owner.log("VNC viewer close pointer failed: %s: %s" % (type(exc).__name__, exc))
        try:
            self.server.dispose()
        except Exception as exc:
            self._owner.log("VNC loopback server dispose failed: %s" % exc)
        self._owner.remove_forward(self)
        self._owner.forget(self)


class AdbVncConnector:
    """Per-connection ADB forward + loopback WebSocket bridge lifecycle."""

    def __init__(self, data_dir: Any = None, *, adb_path: str | None = None,
                 runner: Callable[[str, list[str], float], AdbResult] | None = None,
                 binary_runner: Callable[[str, list[str], float], AdbResult] | None = None,
                 log: Callable[[str], None] | None = None):
        self.data_dir = Path(data_dir) if data_dir is not None else None
        self.adb_path = adb_path
        self._runner = runner or _run_process
        self._binary_runner = binary_runner or _run_binary_process
        self.log = log or (lambda message: None)
        self.opener: Callable[[AdbVncSession], Any] = self._default_opener
        self._gate = threading.RLock()
        self._sessions: list[AdbVncSession] = []
        self._disposed = False

    @staticmethod
    def _default_opener(session: AdbVncSession) -> None:
        raise AdbVncError(503, "VNC_VIEWER_FAILED", "内置 VNC 远程桌面窗口当前不可用，请重启 Remote Helper 后重试。")

    def _resolve_adb(self) -> str:
        override = (self.adb_path or os.environ.get("REMOTE_HELPER_ADB") or "").strip()
        if override:
            if not Path(override).is_file():
                raise AdbVncError(500, "ADB_UNAVAILABLE", "找不到指定的 ADB 工具：只支持本机存在且可执行的 adb 文件。")
            return override
        bundled = Path(__file__).resolve().parent / "vendor" / "adb"
        if bundled.is_file():
            return str(bundled)
        system = shutil.which("adb")
        if system:
            return system
        raise AdbVncError(500, "ADB_UNAVAILABLE", "内置 ADB 工具缺失，请重新安装 Remote Helper 的 Linux 包。")

    def _execute(self, adb: str, args: list[str], timeout: float, action: str) -> AdbResult:
        try:
            result = self._runner(adb, args, timeout)
            if result is None:
                raise RuntimeError("ADB runner returned no result")
            return result
        except AdbVncError:
            raise
        except Exception as exc:
            self.log("ADB-VNC %s failed: %s: %s" % (action, type(exc).__name__, exc))
            raise AdbVncError(500, "ADB_UNAVAILABLE",
                              f"内置 ADB 工具无法运行（{exc}）。请确认 remote_helper/vendor/adb 存在且可执行。") from exc

    def _discovery_execute(self, args: list[str], timeout: float, action: str) -> AdbResult:
        """Run a read-only discovery command through the same ADB runner as connections."""
        with self._gate:
            if self._disposed:
                raise AdbVncError(503, "ADB_UNAVAILABLE", "Remote Helper 正在退出，无法扫描 USB 设备。")
            return self._execute(self._resolve_adb(), args, timeout, action)

    def probe_state(self, serial: str) -> str:
        """Read-only presence check for cards; never creates a forward or touches VNC."""
        try:
            with self._gate:
                if self._disposed:
                    return "unknown"
                result = self._execute(self._resolve_adb(), ["-s", serial, "get-state"], 1.5, "读取在线状态")
            if result.exitcode == 0 and _first_line(result.stdout) == "device":
                return "online"
            detail = ((result.stderr or "") + " " + (result.stdout or "")).lower()
            if "unauthorized" in detail:
                return "unauthorized"
            if "offline" in detail or "not found" in detail or "no devices" in detail:
                return "offline"
            return "unknown"
        except Exception:
            return "unknown"

    def _ready_device(self, serial: str, adb: str, action: str) -> None:
        state = self._execute(adb, ["-s", serial, "get-state"], 15.0, action)
        if state.exitcode != 0 or _first_line(state.stdout) != "device":
            detail = _first_line((state.stderr or "") + "\n" + (state.stdout or ""))
            raise self._state_error(serial, detail)

    def capture_screen(self, serial: str) -> bytes:
        """Return raw PNG from the device framebuffer; never captures the host desktop."""
        with self._gate:
            if self._disposed:
                raise AdbVncError(503, "ADB_UNAVAILABLE", "Remote Helper 正在退出，无法截取远端屏幕。")
            adb = self._resolve_adb()
            self._ready_device(serial, adb, "截取屏幕前读取设备状态")
            try:
                result = self._binary_runner(adb, ["-s", serial, "exec-out", "screencap", "-p"], 30.0)
            except subprocess.TimeoutExpired as exc:
                raise AdbVncError(504, "SCREENSHOT_TIMEOUT", "等待设备返回截图超时，请检查 USB 连接与屏幕状态后重试。") from exc
            except AdbVncError:
                raise
            except Exception as exc:
                raise AdbVncError(502, "ADB_UNAVAILABLE", f"无法运行 ADB 截图命令（{type(exc).__name__}）。") from exc
            if result.exitcode != 0:
                detail = _first_line(str(result.stderr or "") + " " + str(result.stdout or ""))
                raise AdbVncError(502, "SCREENSHOT_FAILED", f"设备未能返回屏幕截图（{detail or 'adb 返回失败'}）。请确认屏幕已点亮并解锁。")
            if not isinstance(result.stdout, (bytes, bytearray)):
                raise AdbVncError(502, "SCREENSHOT_INVALID", "截图工具未返回二进制 PNG 数据。")
            return bytes(result.stdout)

    def reboot(self, serial: str) -> None:
        with self._gate:
            if self._disposed:
                raise AdbVncError(503, "ADB_UNAVAILABLE", "Remote Helper 正在退出，无法重启设备。")
            adb = self._resolve_adb()
            self._ready_device(serial, adb, "重启前读取设备状态")
            result = self._execute(adb, ["-s", serial, "reboot"], 15.0, "发送重启命令")
            if result.exitcode != 0:
                detail = _first_line((result.stderr or "") + " " + (result.stdout or ""))
                raise AdbVncError(502, "REBOOT_FAILED", f"设备未接受重启命令（{detail or 'adb 返回失败'}）。")

    @staticmethod
    def _state_error(serial: str, detail: str) -> AdbVncError:
        lower = detail.lower()
        if "unauthorized" in lower:
            return AdbVncError(409, "ADB_UNAUTHORIZED",
                               f"ADB 设备 {serial} 尚未授权 USB 调试。请在 RK 设备上允许此电脑的 USB 调试，然后重试。")
        if "offline" in lower:
            return AdbVncError(409, "ADB_OFFLINE",
                               f"ADB 设备 {serial} 当前离线（offline）。请重新插拔 USB 线或重启设备后重试。")
        if "not found" in lower or "no devices" in lower or ("device" in lower and "not" in lower):
            return AdbVncError(404, "ADB_DEVICE_NOT_FOUND",
                               f"没有找到 ADB 设备 {serial}。请确认设备已通过 USB 连接、USB 调试已开启，并且设备标识与 adb devices 列出的序列号完全一致。")
        suffix = detail or "adb 未返回状态"
        return AdbVncError(502, "ADB_DEVICE_UNAVAILABLE",
                           f"无法通过 USB ADB 连接设备 {serial}（{suffix}）。请检查 USB 连接、USB 调试授权和设备运行状态。")

    def _create_forward(self, adb: str, serial: str, device_port: int) -> int:
        try:
            result = self._execute(adb, ["-s", serial, "forward", "tcp:0", "tcp:%d" % device_port], 10.0, "创建 USB 端口转发")
        except AdbVncError as exc:
            if exc.code == "ADB_TIMEOUT":
                raise AdbVncError(504, "ADB_FORWARD_FAILED",
                                  f"为设备 {serial} 创建 USB 端口转发超时。请确认设备仍在线，然后重试。") from exc
            raise
        text = _first_line(result.stdout)
        if result.exitcode != 0:
            detail = _first_line((result.stderr or "") + " " + (result.stdout or ""))
            self.log("ADB-VNC forward failed serial=%s rc=%s detail=%s" % (serial, result.exitcode, detail))
            raise AdbVncError(502, "ADB_FORWARD_FAILED",
                              f"无法为设备 {serial} 创建 USB 端口转发（目标 tcp:{device_port}）：{detail or 'adb 未返回本机端口'}。请确认设备上的 Weston VNC 正在监听该端口。")
        if not text.isdigit() or not 1 <= int(text) <= 65535:
            raise AdbVncError(502, "ADB_FORWARD_FAILED",
                              f"无法为设备 {serial} 创建 USB 端口转发（目标 tcp:{device_port}）：adb 未返回有效的本机端口。")
        return int(text)

    def connect(self, serial: str, device_port: int, alias: str, language: str) -> str:
        with self._gate:
            if self._disposed:
                raise AdbVncError(503, "VNC_VIEWER_FAILED", "Remote Helper 正在退出，请重新打开后再连接。")
            self.log("ADB-VNC connect serial=%s devicePort=%s" % (serial, device_port))
            adb = self._resolve_adb()
            state = self._execute(adb, ["-s", serial, "get-state"], 15.0, "读取 ADB 设备状态")
            if state.exitcode != 0 or _first_line(state.stdout) != "device":
                detail = _first_line((state.stderr or "") + "\n" + (state.stdout or ""))
                self.log("ADB-VNC get-state failed serial=%s rc=%s detail=%s" % (serial, state.exitcode, detail))
                raise self._state_error(serial, detail)
            local_port = self._create_forward(adb, serial, int(device_port))
            server: VncLoopbackServer | None = None
            handed = False
            forward_cleaned = False
            try:
                server = VncLoopbackServer(local_port, self.log)
                query = urllib.parse.urlencode({"token": server.token, "alias": alias,
                                                "serial": serial, "lang": language})
                viewer_url = f"http://127.0.0.1:{server.port}/viewer.html?{query}"
                command = f"ADB {serial} → VNC tcp:{int(device_port)}"
                session = AdbVncSession(self, adb, serial, int(device_port), local_port, alias, language,
                                        viewer_url, command, server)
                self._sessions.append(session)
                try:
                    self.opener(session)
                    handed = True
                    self.log("ADB-VNC session ready serial=%s localPort=%s devicePort=%s webPort=%s" %
                             (serial, local_port, device_port, server.port))
                    return command
                except Exception as exc:
                    self._sessions.remove(session)
                    session.dispose()
                    forward_cleaned = True
                    if isinstance(exc, AdbVncError):
                        raise
                    self.log("ADB-VNC viewer open failed: %s: %s" % (type(exc).__name__, exc))
                    raise AdbVncError(500, "VNC_VIEWER_FAILED", "内置 VNC 远程桌面窗口启动失败：" + str(exc)) from exc
            except AdbVncError:
                raise
            except Exception as exc:
                self.log("ADB-VNC start failed: %s: %s" % (type(exc).__name__, exc))
                raise AdbVncError(500, "VNC_START_FAILED", "本机 VNC 远程桌面服务启动失败：" + str(exc)) from exc
            finally:
                if not handed and not forward_cleaned:
                    if server is not None:
                        try:
                            server.dispose()
                        except Exception:
                            pass
                    self._remove_forward(adb, serial, local_port)

    def forget(self, session: AdbVncSession) -> None:
        with self._gate:
            try:
                self._sessions.remove(session)
            except ValueError:
                pass

    def remove_forward(self, session: AdbVncSession) -> None:
        self._remove_forward(session.adb_path, session.serial, session.local_port)

    def _remove_forward(self, adb: str, serial: str, local_port: int) -> None:
        try:
            result = self._runner(adb, ["-s", serial, "forward", "--remove", "tcp:%d" % local_port], 8.0)
            detail = "" if result.exitcode == 0 else " detail=" + _first_line((result.stderr or "") + " " + (result.stdout or ""))
            self.log("ADB-VNC forward removed serial=%s localPort=%s rc=%s%s" % (serial, local_port, result.exitcode, detail))
        except Exception as exc:
            self.log("ADB-VNC forward removal failed serial=%s localPort=%s: %s: %s" %
                     (serial, local_port, type(exc).__name__, exc))

    def close_all(self) -> None:
        with self._gate:
            sessions = list(self._sessions)
            self._sessions.clear()
        for session in sessions:
            try:
                session.dispose()
            except Exception as exc:
                self.log("ADB-VNC session dispose failed: %s: %s" % (type(exc).__name__, exc))

    def dispose(self) -> None:
        with self._gate:
            if self._disposed:
                return
            self._disposed = True
        self.close_all()


def _content_type(relative: str) -> str:
    lower = relative.lower()
    if lower.endswith(".html"):
        return "text/html; charset=utf-8"
    if lower.endswith(".js"):
        return "text/javascript; charset=utf-8"
    if lower.endswith(".css"):
        return "text/css; charset=utf-8"
    if lower.endswith(".txt"):
        return "text/plain; charset=utf-8"
    return ""


class _Bridge:
    def __init__(self, browser: socket.socket, vnc: socket.socket, stop: threading.Event):
        self.browser = browser
        self.vnc = vnc
        self._stop = stop
        self._send_lock = threading.Lock()
        self._close_lock = threading.Lock()
        self._closed = False
        self.done = threading.Event()
        self.client_finished = False
        self.vnc_finished = False

    @property
    def closed(self) -> bool:
        return self._closed

    def send_frame(self, opcode: int, payload: bytes) -> None:
        length = len(payload)
        if length < 126:
            header = bytes((0x80 | opcode, length))
        elif length <= 65535:
            header = struct.pack("!BBH", 0x80 | opcode, 126, length)
        else:
            header = struct.pack("!BBQ", 0x80 | opcode, 127, length)
        with self._send_lock:
            if self._closed:
                raise OSError("bridge closed")
            self.browser.sendall(header)
            if payload:
                self.browser.sendall(payload)

    def close(self) -> None:
        with self._close_lock:
            if self._closed:
                return
            self._closed = True
        for sock in (self.browser, self.vnc):
            try:
                sock.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            try:
                sock.close()
            except OSError:
                pass


class VncLoopbackServer:
    """Loopback-only static server + token-authenticated WebSocket-to-VNC bridge."""

    def __init__(self, vnc_port: int, log: Callable[[str], None]):
        self.vnc_port = int(vnc_port)
        self._log = log
        self._root = find_vnc_dir()
        self.token = secrets.token_hex(24)
        self._stop = threading.Event()
        self._gate = threading.Lock()
        self._active: _Bridge | None = None
        self._listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        try:
            self._listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            self._listener.bind(("127.0.0.1", 0))
            self._listener.listen(32)
            self._listener.settimeout(0.5)
            self.port = self._listener.getsockname()[1]
        except OSError:
            self._listener.close()
            raise
        self._thread = threading.Thread(target=self._accept_loop, name="rh-vnc-http", daemon=True)
        self._thread.start()

    def _accept_loop(self) -> None:
        while not self._stop.is_set():
            try:
                conn, _address = self._listener.accept()
            except socket.timeout:
                continue
            except OSError:
                if self._stop.is_set():
                    break
                continue
            threading.Thread(target=self._handle_client, args=(conn,), name="rh-vnc-client", daemon=True).start()

    def _read_head(self, conn: socket.socket) -> tuple[str, str, dict[str, str]] | None:
        data = bytearray()
        while len(data) < 16 * 1024:
            chunk = conn.recv(1)
            if not chunk:
                return None
            data.extend(chunk)
            if data.endswith(b"\r\n\r\n"):
                text = bytes(data[:-4]).decode("utf-8", "replace")
                lines = text.split("\r\n")
                parts = lines[0].split(" ", 2)
                if len(parts) != 3 or not parts[2].startswith("HTTP/1."):
                    return None
                headers: dict[str, str] = {}
                for line in lines[1:]:
                    name, sep, value = line.partition(":")
                    if not sep:
                        continue
                    key = name.strip().lower()
                    val = value.strip()
                    headers[key] = headers[key] + ", " + val if key in headers else val
                return parts[0], parts[1], headers
        return None

    def _read_static(self, relative: str) -> bytes | None:
        if not relative or ".." in relative or "\\" in relative or ":" in relative or "//" in relative or relative.startswith("/"):
            return None
        if not _content_type(relative):
            return None
        try:
            candidate = (self._root / relative).resolve()
            candidate.relative_to(self._root)
        except (OSError, ValueError):
            return None
        if not candidate.is_file():
            return None
        try:
            return candidate.read_bytes()
        except OSError:
            return None

    @staticmethod
    def _send_http(conn: socket.socket, status: int, reason: str, content_type: str, payload: bytes) -> None:
        head = (f"HTTP/1.1 {status} {reason}\r\nContent-Type: {content_type}\r\nContent-Length: {len(payload)}\r\n"
                "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\n"
                "Connection: close\r\n\r\n").encode("ascii")
        try:
            conn.sendall(head)
            if payload:
                conn.sendall(payload)
        except OSError:
            pass

    def _handle_client(self, conn: socket.socket) -> None:
        try:
            conn.settimeout(12.0)
            head = self._read_head(conn)
            if head is None:
                return
            method, target, headers = head
            if method != "GET":
                self._send_http(conn, 405, "Method Not Allowed", "text/plain; charset=utf-8", b"Method Not Allowed")
                return
            path, _, query = target.partition("?")
            if path == "/ws":
                conn.settimeout(None)
                self._handle_websocket(conn, headers, query)
                return
            relative = urllib.parse.unquote(path.lstrip("/"))
            payload = self._read_static(relative)
            if payload is None:
                self._send_http(conn, 404, "Not Found", "text/plain; charset=utf-8", b"Not Found")
                return
            self._send_http(conn, 200, "OK", _content_type(relative), payload)
        except (OSError, TimeoutError, ValueError):
            pass
        except Exception as exc:
            self._log("VNC loopback client error: %s: %s" % (type(exc).__name__, exc))
        finally:
            try:
                conn.close()
            except OSError:
                pass

    def _handle_websocket(self, conn: socket.socket, headers: dict[str, str], query: str) -> None:
        query_values = urllib.parse.parse_qs(query, keep_blank_values=True)
        presented = (query_values.get("token") or [""])[0]
        token_ok = hmac.compare_digest(presented.encode("utf-8", "replace"), self.token.encode("ascii"))
        origin = headers.get("origin", "")
        origin_ok = not origin or origin.lower() == f"http://127.0.0.1:{self.port}".lower()
        if not token_ok or not origin_ok:
            self._log("VNC websocket rejected reason=%s" % ("origin" if token_ok else "token"))
            self._send_http(conn, 403, "Forbidden", "text/plain; charset=utf-8", b"Forbidden")
            return
        upgrade = headers.get("upgrade", "")
        connection = headers.get("connection", "")
        key = headers.get("sec-websocket-key", "").strip()
        version = headers.get("sec-websocket-version", "").strip()
        upgrade_ok = (upgrade.lower() == "websocket" and
                      any(part.strip().lower() == "upgrade" for part in connection.split(",")) and
                      bool(key) and version == "13")
        if not upgrade_ok:
            self._send_http(conn, 400, "Bad Request", "text/plain; charset=utf-8", b"WebSocket upgrade required")
            return
        vnc: socket.socket | None = None
        try:
            vnc = socket.create_connection(("127.0.0.1", self.vnc_port), timeout=8.0)
            vnc.settimeout(None)
            vnc.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        except OSError as exc:
            if vnc is not None:
                vnc.close()
            self._log("VNC websocket bridge failed: local VNC port %s unreachable (%s)" % (self.vnc_port, type(exc).__name__))
            self._send_http(conn, 502, "Bad Gateway", "text/plain; charset=utf-8", b"VNC port is not reachable")
            return
        try:
            accept = base64.b64encode(hashlib.sha1((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode("ascii")).digest()).decode("ascii")
            protocols = headers.get("sec-websocket-protocol", "")
            response = ("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                        f"Sec-WebSocket-Accept: {accept}\r\n")
            if any(part.strip().lower() == "binary" for part in protocols.split(",")):
                response += "Sec-WebSocket-Protocol: binary\r\n"
            response += "\r\n"
            conn.sendall(response.encode("ascii"))
        except OSError:
            vnc.close()
            return

        bridge = _Bridge(conn, vnc, self._stop)
        with self._gate:
            previous = self._active
            self._active = bridge
        if previous is not None:
            previous.close()
        self._log("VNC websocket opened loopbackPort=%s" % self.port)
        client_thread = threading.Thread(target=self._pump_client_to_vnc, args=(bridge,), name="rh-vnc-c2v", daemon=True)
        vnc_thread = threading.Thread(target=self._pump_vnc_to_client, args=(bridge,), name="rh-vnc-v2c", daemon=True)
        try:
            client_thread.start()
            vnc_thread.start()
            while not bridge.done.wait(0.2):
                if self._stop.is_set():
                    break
            if bridge.vnc_finished and not bridge.client_finished:
                time.sleep(0.15)
            bridge.close()
            client_thread.join(timeout=1.5)
            vnc_thread.join(timeout=1.5)
        finally:
            bridge.close()
            with self._gate:
                if self._active is bridge:
                    self._active = None
            self._log("VNC websocket closed loopbackPort=%s" % self.port)

    @staticmethod
    def _recv_exact(sock: socket.socket, length: int) -> bytes | None:
        data = bytearray()
        while len(data) < length:
            chunk = sock.recv(length - len(data))
            if not chunk:
                return None
            data.extend(chunk)
        return bytes(data)

    def _pump_client_to_vnc(self, bridge: _Bridge) -> None:
        message = bytearray()
        try:
            while not self._stop.is_set() and not bridge.closed:
                header = self._recv_exact(bridge.browser, 2)
                if header is None:
                    break
                b0, b1 = header[0], header[1]
                fin = bool(b0 & 0x80)
                opcode = b0 & 0x0F
                masked = bool(b1 & 0x80)
                length = b1 & 0x7F
                if length == 126:
                    ext = self._recv_exact(bridge.browser, 2)
                    if ext is None:
                        break
                    length = struct.unpack("!H", ext)[0]
                elif length == 127:
                    ext = self._recv_exact(bridge.browser, 8)
                    if ext is None:
                        break
                    length = struct.unpack("!Q", ext)[0]
                if not masked or length > 8 * 1024 * 1024:
                    break
                mask = self._recv_exact(bridge.browser, 4)
                if mask is None:
                    break
                payload = self._recv_exact(bridge.browser, length) if length else b""
                if payload is None:
                    break
                if payload:
                    payload = bytes(byte ^ mask[index & 3] for index, byte in enumerate(payload))
                if opcode == 0x8:
                    try:
                        bridge.send_frame(0x8, payload[:2] if len(payload) >= 2 else b"")
                    except OSError:
                        pass
                    break
                if opcode == 0x9:
                    bridge.send_frame(0xA, payload)
                elif opcode == 0xA:
                    pass
                elif opcode in (0x2, 0x0):
                    if opcode == 0x2:
                        message.clear()
                    if len(message) + len(payload) > 8 * 1024 * 1024:
                        break
                    message.extend(payload)
                    if fin and message:
                        bridge.vnc.sendall(message)
                        message.clear()
                else:
                    break
        except (OSError, TimeoutError, ConnectionError):
            pass
        except Exception as exc:
            self._log("VNC websocket client pump error: %s: %s" % (type(exc).__name__, exc))
        finally:
            bridge.client_finished = True
            bridge.done.set()

    def _pump_vnc_to_client(self, bridge: _Bridge) -> None:
        try:
            while not self._stop.is_set() and not bridge.closed:
                data = bridge.vnc.recv(65536)
                if not data:
                    try:
                        bridge.send_frame(0x8, struct.pack("!H", 1000) + b"device closed")
                    except OSError:
                        pass
                    break
                bridge.send_frame(0x2, data)
        except (OSError, TimeoutError, ConnectionError):
            pass
        except Exception as exc:
            self._log("VNC websocket vnc pump error: %s: %s" % (type(exc).__name__, exc))
        finally:
            bridge.vnc_finished = True
            bridge.done.set()

    def dispose(self) -> None:
        self._stop.set()
        try:
            self._listener.close()
        except OSError:
            pass
        with self._gate:
            active = self._active
            self._active = None
        if active is not None:
            active.close()
