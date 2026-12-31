"""RK terminal and file workspace over ADB, without SSH or software on the board."""
from __future__ import annotations

import base64
import hashlib
import hmac
import os
import posixpath
import secrets
import shlex
import stat
import subprocess
import threading
import time
from pathlib import Path
from typing import Any, Callable

from .ssh_workspace import SshWorkspaceError


class PythonAdbWorkspace:
    def __init__(self, serial: str, adb: str, emit: Callable[[dict[str, Any]], None],
                 log: Callable[[str], None] | None = None, *,
                 pick_upload: Callable[[], list[str]] | None = None,
                 pick_download: Callable[[str], str | None] | None = None):
        self.serial, self.adb, self.emit = serial, adb, emit
        self.log = log or (lambda _message: None)
        self.pick_upload = pick_upload or (lambda: [])
        self.pick_download = pick_download or (lambda _name: None)
        self.host, self.alias, self.username, self.home = serial, serial, "root (ADB)", "/userdata"
        self._gate = threading.RLock()
        self._closed = False
        self._terminal: subprocess.Popen[bytes] | None = None
        self._proc: subprocess.Popen[bytes] | None = None
        self._cancel: threading.Event | None = None
        self._busy = False

    def start(self) -> None:
        self.emit({"t": "ready", "host": self.host, "alias": self.alias,
                   "username": self.username, "home": self.home, "transport": "adb"})

    def _send(self, event: dict[str, Any]) -> None:
        self.emit(event)

    @staticmethod
    def _q(value: str) -> str:
        return shlex.quote(value)

    def _path(self, value: Any, allow_empty: bool = False) -> str:
        if not isinstance(value, str) or "\0" in value or "\r" in value or "\n" in value:
            raise SshWorkspaceError("INVALID_PATH", "远端路径无效。")
        value = value.strip()
        if not value:
            if allow_empty:
                return self.home
            raise SshWorkspaceError("INVALID_PATH", "远端路径无效。")
        if value == "~":
            value = self.home
        elif value.startswith("~/"):
            value = posixpath.join(self.home, value[2:])
        if not value.startswith("/"):
            raise SshWorkspaceError("INVALID_PATH", "请输入以 / 或 ~ 开头的绝对路径。")
        return posixpath.normpath(value)

    @staticmethod
    def _name(value: Any) -> str:
        if not isinstance(value, str) or not value.strip() or value.strip() in (".", "..", "/") or "/" in value or "\0" in value or "\r" in value or "\n" in value:
            raise SshWorkspaceError("INVALID_NAME", "名称无效，不能包含 /。")
        value = value.strip()
        if len(value.encode("utf-8")) > 255:
            raise SshWorkspaceError("INVALID_NAME", "名称不能超过 255 个 UTF-8 字节。")
        return value

    def _mutable(self, path: str) -> None:
        if path in ("/", "/boot", "/dev", "/proc", "/sys", "/usr", "/bin", "/sbin", "/lib", "/etc", "/var", self.home):
            raise SshWorkspaceError("PROTECTED_PATH", "受保护的设备路径不能从文件工作台修改。")

    def _run(self, args: list[str], timeout: float = 25.0) -> tuple[int, str, str]:
        if self._closed:
            raise SshWorkspaceError("DEVICE_CONNECTION_LOST", "工作台已经关闭。")
        try:
            done = subprocess.run([self.adb, "-s", self.serial, *args], capture_output=True, timeout=timeout)
        except (OSError, subprocess.SubprocessError) as exc:
            raise SshWorkspaceError("ADB_UNAVAILABLE", "无法调用 ADB，请检查内置工具是否可执行。") from exc
        return done.returncode, done.stdout.decode("utf-8", "replace"), done.stderr.decode("utf-8", "replace")

    def _shell(self, command: str, timeout: float = 25.0) -> str:
        code, output, _error = self._run(["shell", command], timeout)
        if code != 0:
            raise SshWorkspaceError("SSH_OPERATION_FAILED", "RK 设备拒绝了文件操作，请确认路径仍然存在且有足够权限。")
        return output.replace("\r", "")

    def _digest_remote(self, path: str) -> str:
        token = (self._shell("sha256sum -- " + self._q(path)).split() or [""])[0].lower()
        if len(token) != 64 or any(ch not in "0123456789abcdef" for ch in token):
            raise SshWorkspaceError("SSH_OPERATION_FAILED", "RK 设备无法返回 SHA-256，请确认设备带 sha256sum 工具。")
        return token

    @staticmethod
    def _digest_local(path: str | Path) -> str:
        digest = hashlib.sha256()
        with open(path, "rb") as stream:
            while True:
                chunk = stream.read(1024 * 1024)
                if not chunk:
                    break
                digest.update(chunk)
        return digest.hexdigest()

    @staticmethod
    def _check_match(local: str, remote: str) -> None:
        if not hmac.compare_digest(local, remote):
            raise SshWorkspaceError("TRANSFER_CHECKSUM_MISMATCH", "传输后的 SHA-256 校验不一致，未替换目标文件。")

    # ── terminal ──────────────────────────────────────────
    def _start_terminal(self, cols: Any, rows: Any) -> None:
        with self._gate:
            if self._terminal is not None and self._terminal.poll() is None:
                return
            width = max(20, min(300, int(cols or 100)))
            height = max(5, min(120, int(rows or 30)))
            command = f"export TERM=xterm-256color; stty rows {height} cols {width} 2>/dev/null; exec /bin/sh"
            try:
                process = subprocess.Popen([self.adb, "-s", self.serial, "shell", "-tt", command],
                                           stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
            except OSError as exc:
                raise SshWorkspaceError("ADB_UNAVAILABLE", "无法启动内置 ADB 工具。") from exc
            self._terminal = process
            self._send({"t": "shell", "state": "open"})

        def read() -> None:
            try:
                while not self._closed:
                    chunk = process.stdout.read(16384)
                    if not chunk:
                        break
                    self._send({"t": "output", "d": base64.b64encode(chunk).decode("ascii")})
                state = "closed" if process.poll() in (0, None) or self._closed else "error"
                self._send({"t": "shell", "state": state, "message": "" if state == "closed" else "ADB 终端会话已断开。"})
            except (OSError, ValueError):
                self._send({"t": "shell", "state": "closed"})
            finally:
                with self._gate:
                    if self._terminal is process:
                        self._terminal = None
        threading.Thread(target=read, name="rh-adb-terminal", daemon=True).start()

    def _terminal_message(self, message: dict[str, Any]) -> None:
        kind = message.get("t")
        if kind == "init":
            self._start_terminal(message.get("cols"), message.get("rows"))
        elif kind == "input":
            raw = message.get("data")
            if not isinstance(raw, str):
                return
            with self._gate:
                process = self._terminal
            if process is not None and process.stdin is not None:
                try:
                    process.stdin.write(base64.b64decode(raw))
                    process.stdin.flush()
                except (OSError, ValueError):
                    self._send({"t": "shell", "state": "error", "message": "ADB 终端已经断开。"})
        # Forced ADB PTY dimensions are set once; resize is intentionally a no-op.

    # ── file queries ──────────────────────────────────────
    def _list(self, message: dict[str, Any]) -> dict[str, Any]:
        directory = self._path(message.get("path", ""))
        if directory != "/":
            self._shell("test -d " + self._q(directory))
        prefix = "/" if directory == "/" else directory + "/"
        command = ("for f in " + self._q(prefix) + "* " + self._q(prefix) + ".[!.]* " + self._q(prefix) + "..?*; do [ -e \"$f\" ] || [ -L \"$f\" ] || continue; stat -c '%f %s %Y %n' \"$f\" 2>/dev/null || true; done")
        output = self._shell(command)
        entries = []
        for line in output.split("\n"):
            fields = line.split(" ", 3)
            if len(fields) != 4 or not fields[3]:
                continue
            try:
                mode, size, modified = int(fields[0], 16), int(fields[1]), int(fields[2])
            except ValueError:
                continue
            kind = stat.S_IFMT(mode)
            if kind not in (stat.S_IFREG, stat.S_IFDIR, stat.S_IFLNK):
                continue
            name = fields[3].rsplit("/", 1)[-1]
            if name in ("", ".", ".."):
                continue
            entries.append({"name": name, "path": posixpath.join(directory, name),
                            "isDir": kind == stat.S_IFDIR, "isFile": kind == stat.S_IFREG,
                            "isSymlink": kind == stat.S_IFLNK, "size": size, "modified": modified})
        entries.sort(key=lambda item: (not item["isDir"], item["name"].lower()))
        parent = "/" if directory == "/" else posixpath.dirname(directory)
        return {"path": directory, "home": self.home, "parent": parent, "entries": entries}

    def _mkdir(self, message: dict[str, Any]) -> dict[str, Any]:
        parent, name = self._path(message.get("path")), self._name(message.get("name"))
        target = posixpath.join(parent, name)
        self._shell("mkdir -- " + self._q(target))
        return {"path": target}

    def _rename(self, message: dict[str, Any]) -> dict[str, Any]:
        source, name = self._path(message.get("path")), self._name(message.get("name"))
        self._mutable(source)
        target = posixpath.join(posixpath.dirname(source), name)
        self._shell("test ! -e " + self._q(target) + " && mv -- " + self._q(source) + " " + self._q(target))
        return {"path": target}

    def _delete(self, message: dict[str, Any]) -> dict[str, Any]:
        target = self._path(message.get("path"))
        self._mutable(target)
        self._shell(("rm -rf -- " if message.get("recursive") is True else "rm -f -- ") + self._q(target))
        return {}

    # ── transfers ─────────────────────────────────────────
    def _begin(self) -> None:
        with self._gate:
            if self._busy:
                raise SshWorkspaceError("TRANSFER_BUSY", "已有文件正在处理，请等待完成或先取消。")
            self._busy, self._cancel = True, threading.Event()

    def _finish(self) -> None:
        with self._gate:
            self._busy, self._cancel = False, None

    def _run_cancellable(self, args: list[str], cancel: threading.Event) -> int:
        try:
            process = subprocess.Popen([self.adb, "-s", self.serial, *args], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        except OSError as exc:
            raise SshWorkspaceError("ADB_UNAVAILABLE", "无法启动内置 ADB 工具。") from exc
        with self._gate:
            self._proc = process
        try:
            while process.poll() is None:
                if cancel.is_set() or self._closed:
                    process.kill()
                    process.wait(timeout=5)
                    raise SshWorkspaceError("TRANSFER_CANCELED", "传输已取消。")
                time.sleep(0.08)
            return int(process.returncode)
        finally:
            with self._gate:
                if self._proc is process:
                    self._proc = None

    def _upload_worker(self, directory: str, files: list[str], verify: bool) -> None:
        try:
            for local in files:
                if not self._cancel.is_set() and not self._closed:
                    name = Path(local).name
                    event_id = "up-" + secrets.token_hex(6)
                    self._transfer(Path(local), directory, name, "upload", event_id, verify)
        finally:
            self._finish()

    def _download_worker(self, remote: str, local: Path, name: str, verify: bool) -> None:
        try:
            self._transfer(local, remote, name, "download", "down-" + secrets.token_hex(6), verify)
        finally:
            self._finish()

    def _transfer(self, local_path: Path, remote: str, name: str, direction: str, event_id: str, verify: bool) -> None:
        cancel = self._cancel
        assert cancel is not None
        total = 0
        temp_remote: str | None = None
        temp_local: Path | None = None
        published = False
        try:
            if direction == "upload":
                total = local_path.stat().st_size
                target = posixpath.join(remote, name)
                self._shell("test ! -e " + self._q(target) + " && test ! -L " + self._q(target))
                temp_remote = posixpath.join(remote, ".remote-helper-" + secrets.token_hex(12) + ".part")
                args = ["push", str(local_path), temp_remote]
            else:
                target = remote
                raw = self._shell("stat -c '%f %s' " + self._q(remote)).split()
                if len(raw) != 2 or stat.S_IFMT(int(raw[0], 16)) != stat.S_IFREG:
                    raise SshWorkspaceError("INVALID_PATH", "请选择普通文件下载；RK 文件夹下载暂未开放。")
                total = int(raw[1])
                temp_local = local_path.parent / (".remote-helper-" + secrets.token_hex(12) + ".part")
                args = ["pull", remote, str(temp_local)]
            self._send({"t": "transfer", "id": event_id, "direction": direction, "state": "started", "name": name, "total": total, "done": 0})
            code = self._run_cancellable(args, cancel)
            if code != 0 or cancel.is_set() or self._closed:
                if cancel.is_set() or self._closed:
                    raise SshWorkspaceError("TRANSFER_CANCELED", "传输已取消。")
                raise SshWorkspaceError("SSH_OPERATION_FAILED", "ADB 传输失败，请检查 RK 设备连接、目录权限和剩余空间。")
            if verify:
                self._send({"t": "transfer", "id": event_id, "direction": direction, "state": "verifying", "name": name, "total": total, "done": total})
                left, right = (local_path, temp_remote) if direction == "upload" else (temp_local, remote)
                assert right is not None
                self._check_match(self._digest_local(left), self._digest_remote(right))
            if cancel.is_set() or self._closed:
                raise SshWorkspaceError("TRANSFER_CANCELED", "传输已取消。")
            if direction == "upload":
                self._shell("mv -- " + self._q(temp_remote) + " " + self._q(target))
            else:
                os.replace(temp_local, local_path)
            published = True
            self._send({"t": "transfer", "id": event_id, "direction": direction, "state": "completed", "name": name, "total": total, "done": total, "verified": bool(verify)})
        except Exception as exc:
            canceled = isinstance(exc, SshWorkspaceError) and exc.code == "TRANSFER_CANCELED"
            message = str(exc) if isinstance(exc, SshWorkspaceError) else "传输失败，请检查设备连接与本地文件权限。"
            self._send({"t": "transfer", "id": event_id, "direction": direction, "state": "canceled" if canceled else "failed", "name": name, "total": total, "done": 0, "message": message})
        finally:
            if not published:
                if temp_remote is not None:
                    try:
                        self._run(["shell", "rm -f -- " + self._q(temp_remote)])
                    except Exception:
                        pass
                if temp_local is not None:
                    try:
                        temp_local.unlink()
                    except OSError:
                        pass

    def _upload(self, message: dict[str, Any]) -> dict[str, Any]:
        directory, verify = self._path(message.get("path"), allow_empty=True), message.get("verify") is True
        files = self.pick_upload()
        if not files:
            return {"canceled": True}
        self._begin()
        threading.Thread(target=self._upload_worker, args=(directory, files, verify), name="rh-adb-upload", daemon=True).start()
        return {"canceled": False}

    def _download(self, message: dict[str, Any]) -> dict[str, Any]:
        remote, verify = self._path(message.get("path")), message.get("verify") is True
        raw = self._shell("stat -c '%f %s' " + self._q(remote)).split()
        if len(raw) != 2 or stat.S_IFMT(int(raw[0], 16)) != stat.S_IFREG:
            raise SshWorkspaceError("VALIDATION_FAILED", "请选择普通文件下载；RK 文件夹下载暂未开放。")
        self._begin()
        try:
            destination = self.pick_download(posixpath.basename(remote) or "download.bin")
        except Exception:
            self._finish()
            raise
        if not destination:
            self._finish()
            return {"canceled": True}
        threading.Thread(target=self._download_worker, args=(remote, Path(destination), posixpath.basename(remote) or "download.bin", verify), name="rh-adb-download", daemon=True).start()
        return {"canceled": False}

    # ── dispatch ──────────────────────────────────────────
    def handle(self, message: dict[str, Any]) -> None:
        if not isinstance(message, dict):
            return
        kind = message.get("t")
        if kind in ("init", "resize", "input"):
            self._terminal_message(message)
            return
        if kind == "cancel-transfer":
            with self._gate:
                if self._cancel is not None:
                    self._cancel.set()
                if self._proc is not None:
                    try:
                        self._proc.kill()
                    except OSError:
                        pass
            return
        request_id = message.get("id")
        if not isinstance(request_id, str) or not request_id.startswith("req-"):
            return

        def work() -> None:
            try:
                if kind == "list":
                    result = self._list(message)
                elif kind == "mkdir":
                    result = self._mkdir(message)
                elif kind == "rename":
                    result = self._rename(message)
                elif kind == "delete":
                    result = self._delete(message)
                elif kind == "upload":
                    result = self._upload(message)
                elif kind == "download":
                    result = self._download(message)
                else:
                    raise SshWorkspaceError("ARCHIVE_UNSUPPORTED", "ADB 文件工作台暂不支持此操作。")
                self._send({"t": "reply", "id": request_id, "ok": True, "result": result})
            except Exception as exc:
                error = exc if isinstance(exc, SshWorkspaceError) else SshWorkspaceError("SSH_OPERATION_FAILED", "远端操作失败，请重试。")
                if not isinstance(exc, SshWorkspaceError):
                    self.log("ADB_REQUEST_FAILED kind=%s type=%s" % (kind, type(exc).__name__))
                self._send({"t": "reply", "id": request_id, "ok": False, "error": {"code": error.code, "message": str(error)}})
        threading.Thread(target=work, name="rh-adb-request", daemon=True).start()

    def close(self) -> None:
        with self._gate:
            self._closed = True
            if self._cancel is not None:
                self._cancel.set()
            processes = [p for p in (self._terminal, self._proc) if p is not None]
        for process in processes:
            try:
                if process.poll() is None:
                    process.kill()
            except OSError:
                pass
