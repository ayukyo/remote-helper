"""Explicit remote-device operations shared by RDP and RK USB connections.

No periodic probe, automatic login or device discovery happens here.  Every
method acts only on the saved record supplied by the authenticated UI request.
"""

from __future__ import annotations

import base64
import os
import re
import struct
import subprocess
import time
import uuid
from pathlib import Path
from typing import Any, Callable


class DeviceOperationError(Exception):
    def __init__(self, status: int, code: str, message: str):
        super().__init__(message)
        self.status = status
        self.code = code


_SCREENSHOT_SCRIPT = (
    'export XDG_RUNTIME_DIR=/run/user/$(id -u); '
    'export DBUS_SESSION_BUS_ADDRESS=unix:path=$XDG_RUNTIME_DIR/bus; '
    'f=$(mktemp /tmp/remote-helper-shot-XXXXXX.png); '
    'if gdbus call --session --dest org.gnome.Shell.Screenshot '
    '--object-path /org/gnome/Shell/Screenshot '
    '--method org.gnome.Shell.Screenshot.Screenshot false "$f" >/dev/null 2>&1 && [ -s "$f" ]; then '
    'base64 -w0 "$f"; rc=0; '
    'elif DISPLAY=:0 gnome-screenshot -f "$f" >/dev/null 2>&1 && [ -s "$f" ]; then '
    'base64 -w0 "$f"; rc=0; '
    'elif DISPLAY=:0 import -window root "$f" >/dev/null 2>&1 && [ -s "$f" ]; then '
    'base64 -w0 "$f"; rc=0; else rc=1; fi; rm -f "$f"; exit $rc'
)
_REBOOT_SCRIPT = (
    'if [ "$(id -u)" = 0 ]; then systemctl reboot; '
    "else sudo -S -p '' systemctl reboot; fi"
)
_SAFE_NAME = re.compile(r"^remote-[0-9]{8}-[0-9]{6}-[0-9a-f]{8}\.png$")
_SAFE_DIAGNOSTIC = re.compile(r"^diagnostic-[0-9]{8}-[0-9]{6}-[0-9a-f]{6}\.md$")


class DeviceActions:
    def __init__(self, data_dir: Any, adb_vnc: Any, *, opener: Any = None,
                 rdp_screenshot: Callable[..., bytes] | None = None,
                 rdp_reboot: Callable[..., None] | None = None):
        self._directory = Path(data_dir) / "screenshots"
        self._adb = adb_vnc
        self._opener = opener
        self._rdp_screenshot = rdp_screenshot or _capture_rdp
        self._rdp_reboot = rdp_reboot or _reboot_rdp

    @staticmethod
    def _validate_png(data: bytes) -> tuple[int, int]:
        if len(data) < 24 or len(data) > 64 * 1024 * 1024 or data[:8] != b"\x89PNG\r\n\x1a\n" or data[12:16] != b"IHDR":
            raise DeviceOperationError(502, "SCREENSHOT_INVALID", "远端未返回有效的 PNG 截图，请确认设备已点亮并解锁屏幕后重试。")
        width, height = struct.unpack(">II", data[16:24])
        if not 0 < width <= 32768 or not 0 < height <= 32768:
            raise DeviceOperationError(502, "SCREENSHOT_INVALID", "远端返回的截图尺寸无效。")
        return width, height

    def screenshot(self, record: dict[str, Any], password: str) -> dict[str, Any]:
        if record.get("kind") == "adb-vnc":
            data = self._adb.capture_screen(record["host"])
        else:
            data = self._rdp_screenshot(record["host"], record.get("username", "").strip(), password, int(record["port"]), record.get("alias", ""))
        width, height = self._validate_png(data)
        self._directory.mkdir(parents=True, exist_ok=True, mode=0o700)
        name = "remote-" + time.strftime("%Y%m%d-%H%M%S") + "-" + uuid.uuid4().hex[:8] + ".png"
        path = self._directory / name
        path.write_bytes(data)
        os.chmod(path, 0o600)
        # Small captures are previewed inline; larger files remain available through the image viewer button.
        preview = "data:image/png;base64," + base64.b64encode(data).decode("ascii") if len(data) <= 6 * 1024 * 1024 else None
        return {"ok": True, "path": str(path), "width": width, "height": height, "bytes": len(data), "preview": preview}

    def reboot(self, record: dict[str, Any], password: str) -> dict[str, Any]:
        if record.get("kind") == "adb-vnc":
            self._adb.reboot(record["host"])
        else:
            self._rdp_reboot(record["host"], record.get("username", "").strip(), password)
        return {"ok": True, "accepted": True, "message": "重启请求已发送，设备可能暂时断开。"}

    def open(self, raw_path: Any, folder: bool) -> dict[str, Any]:
        if not isinstance(raw_path, str) or not raw_path or len(raw_path) > 4096:
            raise DeviceOperationError(404, "SCREENSHOT_NOT_FOUND", "截图文件不存在或已被移动。")
        root = self._directory.resolve()
        candidate = Path(raw_path)
        try:
            # Check the path components before resolving: symlinks must not escape the screenshot folder.
            if not _SAFE_NAME.fullmatch(candidate.name) or candidate.resolve().parent != root:
                raise FileNotFoundError(raw_path)
            target = candidate.resolve()
            if not target.is_file():
                raise FileNotFoundError(raw_path)
            launch_target = str(root) if folder else str(target)
        except (OSError, RuntimeError, ValueError) as exc:
            raise DeviceOperationError(404, "SCREENSHOT_NOT_FOUND", "截图文件不存在或已被移动。") from exc
        try:
            if self._opener is not None:
                self._opener(launch_target)
            else:
                subprocess.Popen(["xdg-open", launch_target], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                                 stderr=subprocess.DEVNULL, start_new_session=True)
        except Exception as exc:
            raise DeviceOperationError(500, "OPEN_SCREENSHOT_FAILED", "无法打开截图，请检查系统默认图片查看器是否可用。") from exc
        return {"ok": True}

    def open_diagnostic(self, raw_path: Any, folder: bool) -> dict[str, Any]:
        if not isinstance(raw_path, str) or not raw_path or len(raw_path) > 4096:
            raise DeviceOperationError(404, "DIAGNOSTIC_NOT_FOUND", "诊断报告不存在或已被移动。")
        root = (self._directory.parent / "diagnostics").resolve()
        candidate = Path(raw_path)
        try:
            if not _SAFE_DIAGNOSTIC.fullmatch(candidate.name) or candidate.resolve().parent != root:
                raise FileNotFoundError(raw_path)
            target = candidate.resolve()
            if not target.is_file():
                raise FileNotFoundError(raw_path)
            launch_target = str(root) if folder else str(target)
        except (OSError, RuntimeError, ValueError) as exc:
            raise DeviceOperationError(404, "DIAGNOSTIC_NOT_FOUND", "诊断报告不存在或已被移动。") from exc
        try:
            if self._opener is not None:
                self._opener(launch_target)
            else:
                subprocess.Popen(["xdg-open", launch_target], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                                 stderr=subprocess.DEVNULL, start_new_session=True)
        except Exception as exc:
            raise DeviceOperationError(500, "OPEN_DIAGNOSTIC_FAILED", "无法打开诊断报告，请检查系统默认文本查看器是否可用。") from exc
        return {"ok": True}


def _ssh(host: str, username: str, password: str) -> Any:
    if not username or not password:
        raise DeviceOperationError(409, "SSH_CREDENTIALS_REQUIRED", "此 RDP 连接未保存用于 SSH 的用户名或密码。请先保存凭据；重启和远端截图需要通过 SSH 22 执行。")
    try:
        import paramiko
    except ImportError as exc:
        raise DeviceOperationError(409, "SSH_OPERATION_UNAVAILABLE", "本机缺少 Python SSH 组件（python3-paramiko），无法执行远端设备操作。") from exc
    client = paramiko.SSHClient()
    client.set_missing_host_key_policy(paramiko.AutoAddPolicy())
    try:
        client.connect(hostname=host, port=22, username=username, password=password,
                       timeout=12, banner_timeout=12, auth_timeout=12, look_for_keys=False, allow_agent=False)
        return client
    except paramiko.AuthenticationException as exc:
        client.close()
        raise DeviceOperationError(502, "SSH_OPERATION_UNAVAILABLE", "SSH 登录失败，请确认当前记录的用户名和密码也可用于 SSH。") from exc
    except (paramiko.SSHException, OSError, EOFError) as exc:
        client.close()
        raise DeviceOperationError(502, "SSH_OPERATION_UNAVAILABLE", "无法通过 SSH 22 连接远端设备，请确认设备在线且已启用 SSH。") from exc


def _capture_rdp(host: str, username: str, password: str, _port: int, _alias: str) -> bytes:
    client = _ssh(host, username, password)
    try:
        stdin, stdout, stderr = client.exec_command(_SCREENSHOT_SCRIPT, timeout=30)
        encoded = stdout.read()
        exit_code = stdout.channel.recv_exit_status()
        if exit_code != 0 or not encoded.strip():
            raise DeviceOperationError(502, "SCREENSHOT_UNSUPPORTED", "无法截取远端屏幕。需要设备 SSH 可登录、图形会话已激活并点亮解锁屏幕，且系统提供 GNOME 截图、gnome-screenshot 或 ImageMagick。")
        try:
            return base64.b64decode(b"".join(encoded.split()), validate=True)
        except ValueError as exc:
            raise DeviceOperationError(502, "SCREENSHOT_INVALID", "远端返回的截图编码无效，请稍后重试。") from exc
    except DeviceOperationError:
        raise
    except Exception as exc:
        # 网络与 SSH 库的传输异常类型较多；和 Windows 实现一致，截图阶段统一报告超时/中断。
        raise DeviceOperationError(504, "SCREENSHOT_FAILED", "等待远端截图超时或 SSH 连接中断，请稍后重试。") from exc
    finally:
        client.close()


def _reboot_rdp(host: str, username: str, password: str) -> None:
    client = _ssh(host, username, password)
    try:
        stdin, stdout, stderr = client.exec_command(_REBOOT_SCRIPT, timeout=20)
        stdin.write(password + "\n")
        stdin.flush()
        exit_code = stdout.channel.recv_exit_status()
        if exit_code != 0:
            raise DeviceOperationError(502, "REBOOT_FAILED", "远端设备未接受重启请求。请确认该账号拥有可用的 sudo 系统管理权限，或先手动重启设备。")
    except DeviceOperationError:
        raise
    except Exception as exc:
        raise DeviceOperationError(502, "REBOOT_UNCONFIRMED", "远端连接在重启完成前关闭，无法确认重启是否生效。请稍后重新检查设备状态。") from exc
    finally:
        client.close()
