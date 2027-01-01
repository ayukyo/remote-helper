"""Local IPC backend implementing the same JSON contract as the Windows app.

No socket is opened.  The WebKitGTK shell calls handle() in-process and the
request token is compared in constant time.
"""

from __future__ import annotations

import getpass
import hmac
import ipaddress
import json
import os
import re
import socket
import subprocess
import threading
import time
import traceback
import urllib.parse
import uuid
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Callable

from . import __version__
from . import backup as credential_backup
from . import updater
from .adb_vnc import AdbVncConnector, AdbVncError
from .adb_wifi import AdbWifi, AdbWifiError
from .discovery import UsbDiscovery
from .device_actions import DeviceActions, DeviceOperationError
from .device_info import DeviceInfoError, DeviceInfoService
from .diagnostics import ConnectionDiagnostics
from .orin_wifi import OrinWifi, OrinWifiError
from .rdp import FreeRdpLauncher, LaunchError, display_host
from .rdp_wake import RdpDesktopWake
from .vault import SecretVault, VaultUnavailable

PROJECT_URL = "https://github.com/ayukyo/remote-helper"
RDP_KIND = "rdp"
ADB_VNC_KIND = "adb-vnc"
RDP_SCREEN_DEFAULT = "default"
RDP_SCREEN_MODES = (RDP_SCREEN_DEFAULT, "1280x800", "1600x900", "1920x1080", "fullscreen")


def _open_external(url: str) -> None:
    subprocess.Popen(["xdg-open", url], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                     stderr=subprocess.DEVNULL, start_new_session=True)

_HOST = re.compile(r"^[A-Za-z0-9._:\-]+$")
_ADB_SERIAL = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._:\-]{0,127}$")
_RECORD_ROUTE = re.compile(r"^/api/records/([^/]+)(?:/(restore|connect|screenshot|reboot|ssh-workspace))?$")
_WIFI_ROUTE = re.compile(r"^/api/records/([^/]+)/(wifi-probe|wifi-connect)$")
_ORIN_WIFI_ROUTE = re.compile(r"^/api/records/([^/]+)/(orin-wifi-probe|orin-wifi-connect)$")
_PREPARE_ROUTE = re.compile(r"^/api/prepares/([^/]+)$")
_DIAGNOSTIC_ROUTE = re.compile(r"^/api/records/([^/]+)/(diagnose|diagnostic-export)$")


def _normalize_kind(value: Any) -> str:
    if value in (None, ""):
        return RDP_KIND
    if value == RDP_KIND or value == ADB_VNC_KIND:
        return value
    raise ValueError("不支持的连接类型：" + str(value))


class BackendError(Exception):
    def __init__(self, status: int, code: str, message: str):
        super().__init__(message)
        self.status = status
        self.code = code


@dataclass
class ApiResponse:
    status: int
    body: str
    shutdown: bool = False


def now_ms() -> int:
    return int(time.time() * 1000)


def _elapsed_ms(started: float) -> int:
    return max(0, int((time.monotonic() - started) * 1000))


def _json(status: int, payload: Any, shutdown: bool = False) -> ApiResponse:
    return ApiResponse(status, json.dumps(payload, ensure_ascii=False, separators=(",", ":")), shutdown)


def public_record(record: dict[str, Any]) -> dict[str, Any]:
    return {
        "id": record["id"], "alias": record["alias"], "host": record["host"], "port": record["port"],
        "kind": record.get("kind", RDP_KIND),
        "username": record.get("username", ""), "group": record.get("group", "未分组"),
        "pinned": bool(record.get("pinned", False)), "lastConnectedAt": record.get("lastConnectedAt"),
        "useCount": int(record.get("useCount", 0)), "createdAt": record["createdAt"],
        "hasPassword": bool(record.get("secret")), "autoPrepare": bool(record.get("autoPrepare", False)),
        "hasSshKey": bool(record.get("sshPrivateKeyEncrypted")),
        "hasSshKeyPassphrase": bool(record.get("sshKeyPassphraseEncrypted")),
        "sshJumpHostIds": list(record.get("sshJumpHostIds") or []),
        "sshForwards": [dict(item) for item in (record.get("sshForwards") or [])],
        "rdpScreen": record.get("rdpScreen", RDP_SCREEN_DEFAULT),
        "rdpMultiMonitor": bool(record.get("rdpMultiMonitor", False)),
    }


def _parse_port(value: Any) -> int:
    if isinstance(value, bool):
        raise ValueError("端口必须是 1–65535 的整数。")
    if isinstance(value, int):
        port = value
    elif isinstance(value, str) and value.strip().isdigit():
        port = int(value.strip())
    else:
        raise ValueError("端口必须是 1–65535 的整数。")
    if not 1 <= port <= 65535:
        raise ValueError("端口必须是 1–65535 的整数。")
    return port


class Backend:
    def __init__(self, data_dir: str | os.PathLike[str] | None = None, *, launcher: Any = None,
                 vault: SecretVault | None = None, provisioner: Any = None, vault_mode: str | None = None,
                 opener: Any = None, adb_vnc: Any = None, discovery: Any = None,
                 device_actions: Any = None,
                 device_info: Any = None,
                 diagnostics: Any = None,
                 update_feed: Callable[[], str] | None = None,
                 status_probe: Callable[[str, int], bool] | None = None,
                 ssh_opener: Any = None,
                 wifi: Any = None,
                 rdp_wake: Any = None,
                 orin_wifi: Any = None):
        base = Path(data_dir or os.environ.get("REMOTE_HELPER_DATA_DIR") or
                    (Path(os.environ.get("XDG_DATA_HOME", str(Path.home() / ".local" / "share"))) / "remote-helper"))
        self.data_dir = base.expanduser().resolve()
        self.data_dir.mkdir(parents=True, exist_ok=True, mode=0o700)
        try:
            os.chmod(self.data_dir, 0o700)
        except OSError:
            pass
        self.log_dir = self.data_dir / "logs"
        self.log_dir.mkdir(parents=True, exist_ok=True, mode=0o700)
        self.log_path = self.log_dir / "host.log"
        self.records_path = self.data_dir / "records.json"
        self._gate = threading.RLock()
        self._log_gate = threading.Lock()
        self._undo: dict[str, dict[str, Any]] = {}
        self._state: dict[str, Any] = {"version": 1, "records": []}
        self.vault = vault or SecretVault(self.data_dir, vault_mode)
        self.launcher = launcher or FreeRdpLauncher(self.log_dir / "freerdp.log")
        # Injected fake launchers in tests stay offline by default; pass
        # rdp_wake=... to exercise unlocking, or False to disable it explicitly.
        if rdp_wake is None:
            self.rdp_wake = RdpDesktopWake() if launcher is None else None
        else:
            self.rdp_wake = rdp_wake or None
        self.opener = opener or _open_external
        self.ssh_opener = ssh_opener
        self.update_feed = update_feed or updater.fetch_latest_release
        self._update_gate = threading.Lock()
        self._verified_release_url: str | None = None
        self._status_probe = status_probe or self._probe_tcp
        self.adb_vnc = adb_vnc if adb_vnc is not None else AdbVncConnector(self.data_dir, log=self.log)
        self.wifi = wifi if wifi is not None else AdbWifi(log=self.log, connector=self.adb_vnc)
        self._wifi_gate = threading.RLock()
        self.orin_wifi = orin_wifi if orin_wifi is not None else OrinWifi(log=self.log)
        self.discovery = discovery if discovery is not None else UsbDiscovery(self.adb_vnc, log=self.log)
        self.device_actions = device_actions if device_actions is not None else DeviceActions(self.data_dir, self.adb_vnc)
        self.diagnostics = diagnostics if diagnostics is not None else ConnectionDiagnostics(
            self.data_dir, self._status_probe,
            adb_probe=lambda record: getattr(self.adb_vnc, "probe_state", lambda _host: "unknown")(str(record.get("host", ""))),
            log=self.log)
        if provisioner is None:
            from .provisioner import SshProvisioner
            provisioner = SshProvisioner(self.data_dir)
        elif provisioner is False:
            provisioner = None
        elif isinstance(provisioner, type):
            provisioner = provisioner(self.data_dir)
        self.provisioner = provisioner
        self.device_info = device_info if device_info is not None else DeviceInfoService(self.adb_vnc, self.provisioner, log=self.log)
        completion = getattr(self.provisioner, "set_completion", None)
        if completion:
            completion(self._complete_prepare_launch)
        observer = getattr(self.provisioner, "set_attempt_observer", None)
        if observer:
            observer(self._remember_attempt)
        self._load()
        self.log("START version=%s platform=linux vault=%s" % (__version__, self.vault.label))

    @staticmethod
    def _probe_tcp(host: str, port: int) -> bool:
        """One short TCP handshake; sends no application data and never logs in."""
        try:
            with socket.create_connection((host.strip("[]"), int(port)), timeout=1.2):
                return True
        except OSError:
            return False

    def log(self, message: str) -> None:
        stamp = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())
        with self._log_gate:
            try:
                fd = os.open(self.log_path, os.O_WRONLY | os.O_CREAT | os.O_APPEND, 0o600)
                with os.fdopen(fd, "a", encoding="utf-8") as stream:
                    stream.write(stamp + " " + message.replace("\r", " ").replace("\n", " ")[:2000] + "\n")
            except OSError:
                pass

    def _remember_attempt(self, record_id: str, success: bool, code: str | None = None,
                          stage: str | None = None, duration_ms: int = 0, mode: str = "direct") -> None:
        try:
            self.diagnostics.record_attempt(record_id, success, code, stage, duration_ms, mode)
        except Exception as exc:
            self.log("DIAGNOSTIC history failed type=" + type(exc).__name__)

    def _load(self) -> None:
        if not self.records_path.exists():
            return
        try:
            with self.records_path.open("r", encoding="utf-8") as stream:
                loaded = json.load(stream)
            if not isinstance(loaded, dict) or not isinstance(loaded.get("records"), list):
                raise ValueError("unexpected layout")
            for item in loaded["records"]:
                if not isinstance(item, dict) or not all(k in item for k in ("id", "host", "port", "createdAt")):
                    raise ValueError("incomplete record")
                kind = item.get("kind")
                if kind not in (RDP_KIND, ADB_VNC_KIND):
                    item["kind"] = RDP_KIND
                if item["kind"] == ADB_VNC_KIND:
                    if not int(item.get("port") or 0):
                        item["port"] = 5900
                    item["username"] = ""
                    item["secret"] = None
                    item["autoPrepare"] = False
                else:
                    item["port"] = int(item.get("port") or 3389)
                screen = str(item.get("rdpScreen") or RDP_SCREEN_DEFAULT).strip().lower()
                if screen not in RDP_SCREEN_MODES or item["kind"] == ADB_VNC_KIND:
                    screen = RDP_SCREEN_DEFAULT
                item["rdpScreen"] = screen
                multi = item.get("rdpMultiMonitor", False)
                item["rdpMultiMonitor"] = isinstance(multi, bool) and multi and screen == "fullscreen"
            self._state = loaded
        except Exception as exc:
            raise RuntimeError("无法读取本机连接记录；请检查 records.json 是否损坏或权限不足。") from exc

    def _save(self) -> None:
        temp = self.data_dir / ("records.json.%s.tmp" % uuid.uuid4().hex[:8])
        data = json.dumps(self._state, ensure_ascii=False, indent=2) + "\n"
        flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_NOFOLLOW", 0)
        fd = os.open(temp, flags, 0o600)
        try:
            os.fchmod(fd, 0o600)
            with os.fdopen(fd, "w", encoding="utf-8") as stream:
                stream.write(data)
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(temp, self.records_path)
        except Exception:
            try:
                temp.unlink()
            except OSError:
                pass
            raise

    def _find(self, record_id: str) -> dict[str, Any]:
        for record in self._state["records"]:
            if record.get("id") == record_id:
                return record
        raise BackendError(404, "NOT_FOUND", "找不到这条连接。")

    @staticmethod
    def _text(data: dict[str, Any], name: str, default: str = "") -> str:
        value = data.get(name, default)
        if value is None:
            return ""
        if not isinstance(value, str):
            raise ValueError("字段格式不正确：" + name)
        return value

    def _assert_fields(self, record: dict[str, Any]) -> None:
        record["host"] = record["host"].strip().strip("[]")
        kind = _normalize_kind(record.get("kind"))
        record["kind"] = kind
        if kind == ADB_VNC_KIND:
            if not _ADB_SERIAL.fullmatch(record["host"]):
                raise ValueError("ADB 设备标识（序列号）格式不正确：仅支持字母、数字以及 . _ : -，且必须以字母或数字开头。")
        else:
            if not record["host"] or len(record["host"]) > 253:
                raise ValueError("主机地址不能为空，且不能超过 253 个字符。")
            if not _HOST.fullmatch(record["host"]):
                raise ValueError("主机地址包含不支持的字符。")
        record["port"] = _parse_port(record["port"])
        for key, maximum, label in (("alias", 80, "连接名称"), ("username", 256, "用户名"), ("group", 30, "分组")):
            value = record.get(key, "")
            if len(value) > maximum:
                raise ValueError(label + "过长。")
            if any(ord(ch) <= 0x1F or ord(ch) == 0x7F for ch in value):
                raise ValueError(label + "包含控制字符。")
        if kind == ADB_VNC_KIND:
            if record.get("username", "").strip():
                raise ValueError("USB ADB 远程连接不使用用户名，请留空。")
            if record.get("secret"):
                raise ValueError("USB ADB 远程连接不使用密码，请留空。")
            if record.get("sshPrivateKeyEncrypted") or record.get("sshKeyPassphraseEncrypted"):
                raise ValueError("USB ADB 远程连接不使用 SSH 私钥。")
            if record.get("sshJumpHostIds"):
                raise ValueError("USB ADB 远程连接不使用 SSH 跳板机。")
            if record.get("sshForwards"):
                raise ValueError("USB ADB 远程连接不使用 SSH 本地转发。")
            if record.get("autoPrepare"):
                raise ValueError("USB ADB 远程连接不支持自动准备远程桌面。")
            if record.get("rdpScreen", RDP_SCREEN_DEFAULT) != RDP_SCREEN_DEFAULT or record.get("rdpMultiMonitor"):
                raise ValueError("USB ADB 远程连接不使用 RDP 显示选项。")
        if record.get("rdpScreen", RDP_SCREEN_DEFAULT) not in RDP_SCREEN_MODES:
            raise ValueError("不支持的远程桌面显示模式。")
        if record.get("rdpMultiMonitor") and record.get("rdpScreen") != "fullscreen":
            raise ValueError("使用全部显示器需要先将远程桌面显示模式设为全屏。")
        if record.get("sshPrivateKeyEncrypted") and not record.get("username", "").strip():
            raise ValueError("使用 SSH 私钥前，请填写设备登录用户名。")
        if record.get("sshKeyPassphraseEncrypted") and not record.get("sshPrivateKeyEncrypted"):
            raise ValueError("SSH 私钥口令需要同时提供私钥。")

    @staticmethod
    def _validate_ssh_key(private_key: str, passphrase: str) -> None:
        if len(private_key) > 65536:
            raise ValueError("SSH 私钥文件不能超过 64 KiB。")
        if len(passphrase) > 1024:
            raise ValueError("SSH 私钥口令过长。")
        if passphrase and not private_key:
            raise ValueError("SSH 私钥口令需要同时提供私钥。")
        if not private_key:
            return
        try:
            from .ssh_workspace import SshWorkspaceError, load_private_key
            load_private_key(private_key, passphrase)
        except SshWorkspaceError as exc:
            raise ValueError(str(exc)) from exc

    @staticmethod
    def _parse_ssh_jumps(value: Any) -> list[str]:
        if value is None:
            return []
        if not isinstance(value, list):
            raise ValueError("SSH 跳板机列表格式不正确。")
        result: list[str] = []
        for item in value:
            if not isinstance(item, str):
                raise ValueError("SSH 跳板机列表格式不正确。")
            record_id = item.strip()
            if not record_id or len(record_id) > 80:
                raise ValueError("SSH 跳板机标识格式不正确。")
            result.append(record_id)
        if len(result) > 8:
            raise ValueError("SSH 跳板机最多支持 8 台。")
        return result

    @staticmethod
    def _parse_ssh_forwards(value: Any) -> list[dict[str, Any]]:
        if value is None:
            return []
        if not isinstance(value, list):
            raise ValueError("本地转发模板格式不正确。")
        if len(value) > 16:
            raise ValueError("本地转发最多支持 16 个模板。")
        result: list[dict[str, Any]] = []
        names: set[str] = set()
        local_ports: set[int] = set()
        for item in value:
            if not isinstance(item, dict):
                raise ValueError("本地转发模板格式不正确。")
            name = item.get("name")
            remote_host = item.get("remoteHost")
            if not isinstance(name, str) or not isinstance(remote_host, str):
                raise ValueError("本地转发模板格式不正确。")
            name = name.strip()
            remote_host = remote_host.strip().strip("[]")
            if not name or len(name) > 40 or any(ord(ch) <= 0x1F or ord(ch) == 0x7F for ch in name):
                raise ValueError("本地转发名称需为 1–40 个可见字符。")
            if name.casefold() in names:
                raise ValueError("本地转发名称不能重复：" + name)
            if (not remote_host or len(remote_host) > 253
                    or any(ch.isspace() or ord(ch) <= 0x1F or ord(ch) == 0x7F or ch in "/\\@"
                           for ch in remote_host)):
                raise ValueError("本地转发的远端主机格式不正确。")
            local_port = _parse_port(item.get("localPort"))
            remote_port = _parse_port(item.get("remotePort"))
            if local_port in local_ports:
                raise ValueError("本地转发端口不能重复：127.0.0.1:" + str(local_port))
            names.add(name.casefold())
            local_ports.add(local_port)
            result.append({"name": name, "localPort": local_port,
                           "remoteHost": remote_host, "remotePort": remote_port})
        return result

    def _assert_ssh_jumps(self, record: dict[str, Any]) -> None:
        jump_ids = record.get("sshJumpHostIds") or []
        if record.get("kind", RDP_KIND) != RDP_KIND:
            if jump_ids:
                raise ValueError("USB ADB 远程连接不使用 SSH 跳板机。")
            return
        if record["id"] in jump_ids:
            raise ValueError("不能把当前连接本身设为 SSH 跳板机。")
        if len(set(jump_ids)) != len(jump_ids):
            raise ValueError("SSH 跳板机不能重复。")
        for jump_id in jump_ids:
            try:
                jump = self._find(jump_id)
            except BackendError as exc:
                raise ValueError("找不到选定的 SSH 跳板机，请重新选择。") from exc
            if (jump.get("kind", RDP_KIND) != RDP_KIND
                    or not str(jump.get("username") or "").strip()
                    or (not jump.get("secret") and not jump.get("sshPrivateKeyEncrypted"))):
                raise ValueError("SSH 跳板机“" + str(jump.get("alias") or jump.get("host")) + "”不可用，请为它保存用户名及密码或私钥。")

    def _assert_auto_prepare(self, record: dict[str, Any]) -> None:
        if not record.get("autoPrepare"):
            return
        if record.get("kind", RDP_KIND) != RDP_KIND:
            raise ValueError("只有 Windows 远程桌面（RDP）连接支持自动准备。")
        if not record.get("username", "").strip():
            raise ValueError("开启自动准备前，请填写设备登录用户名。")
        if not record.get("secret"):
            raise ValueError("开启自动准备需要保存设备登录密码，用于 SSH 安装和配置远程桌面。")
        try:
            password = self.vault.unprotect(record["secret"])
        except VaultUnavailable as exc:
            raise BackendError(503, "CREDENTIAL_UNAVAILABLE", str(exc)) from exc
        if any(ch in password for ch in "\r\n\0"):
            raise ValueError("自动准备暂不支持包含换行符或空字符的密码。")
        if record["port"] != 3389:
            raise ValueError("自动准备目前仅支持默认的 RDP 端口 3389。")

    def _new_record(self, data: dict[str, Any]) -> dict[str, Any]:
        kind = _normalize_kind(data.get("kind"))
        host = self._text(data, "host").strip()
        alias = self._text(data, "alias").strip() or host
        group = self._text(data, "group").strip() or "未分组"
        password = self._text(data, "password")
        username = self._text(data, "username").strip()
        ssh_key = self._text(data, "sshPrivateKey")
        ssh_passphrase = self._text(data, "sshKeyPassphrase")
        ssh_jump_ids = self._parse_ssh_jumps(data.get("sshJumpHostIds"))
        ssh_forwards = self._parse_ssh_forwards(data.get("sshForwards"))
        auto_prepare = bool(data.get("autoPrepare", False))
        rdp_screen = self._text(data, "rdpScreen", RDP_SCREEN_DEFAULT).strip().lower() or RDP_SCREEN_DEFAULT
        rdp_multi = data.get("rdpMultiMonitor", False)
        if not isinstance(rdp_multi, bool):
            raise ValueError("“使用全部显示器”必须是布尔值。")
        if len(password) > 1024:
            raise ValueError("密码过长。")
        if kind == ADB_VNC_KIND:
            if username:
                raise ValueError("USB ADB 远程连接不使用用户名，请留空。")
            if password:
                raise ValueError("USB ADB 远程连接不使用密码，请留空。")
            if auto_prepare:
                raise ValueError("USB ADB 远程连接不支持自动准备远程桌面。")
            if ssh_key or ssh_passphrase:
                raise ValueError("USB ADB 远程连接不需要 SSH 私钥。")
            if ssh_jump_ids:
                raise ValueError("USB ADB 远程连接不使用 SSH 跳板机。")
            if ssh_forwards:
                raise ValueError("USB ADB 远程连接不使用 SSH 本地转发。")
            if rdp_screen != RDP_SCREEN_DEFAULT or rdp_multi:
                raise ValueError("USB ADB 远程连接不使用 RDP 显示选项。")
        if ssh_key and not username:
            raise ValueError("使用 SSH 私钥前，请填写设备登录用户名。")
        self._validate_ssh_key(ssh_key, ssh_passphrase)
        default_port = 5900 if kind == ADB_VNC_KIND else 3389
        record: dict[str, Any] = {
            "id": "r-" + uuid.uuid4().hex[:12], "alias": alias, "host": host,
            "kind": kind,
            "port": _parse_port(data["port"]) if data.get("port") not in (None, "") else default_port,
            "username": username if kind == RDP_KIND else "", "group": group,
            "pinned": bool(data.get("pinned", False)), "lastConnectedAt": None, "useCount": 0,
            "createdAt": now_ms(), "secret": None, "autoPrepare": auto_prepare if kind == RDP_KIND else False,
            "sshPrivateKeyEncrypted": self.vault.protect(ssh_key) if ssh_key else None,
            "sshKeyPassphraseEncrypted": self.vault.protect(ssh_passphrase) if ssh_passphrase else None,
            "sshJumpHostIds": ssh_jump_ids,
            "sshForwards": ssh_forwards,
            "rdpScreen": rdp_screen, "rdpMultiMonitor": rdp_multi,
        }
        self._assert_fields(record)
        if password:
            record["secret"] = self.vault.protect(password)
        self._assert_auto_prepare(record)
        return record

    def _add(self, data: dict[str, Any]) -> dict[str, Any]:
        record = self._new_record(data)
        self._assert_unique(record)
        self._assert_ssh_jumps(record)
        self._state["records"].append(record)
        self._save()
        return record

    def _portable_config(self) -> dict[str, Any]:
        """Return reusable, credential-free settings only."""
        with self._gate:
            records = [{
                "kind": record.get("kind", RDP_KIND),
                "alias": record.get("alias", ""), "host": record.get("host", ""), "port": int(record.get("port", 3389)),
                "username": "" if record.get("kind", RDP_KIND) == ADB_VNC_KIND else record.get("username", ""),
                "group": record.get("group", "未分组"), "pinned": bool(record.get("pinned", False)),
            } for record in self._state["records"]]
        return {
            "format": "remote-helper-config", "version": 1,
            "exportedAt": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
            "containsSecrets": False, "records": records,
        }

    def _import_portable_config(self, raw: Any) -> dict[str, Any]:
        if not isinstance(raw, str) or not raw.strip():
            raise ValueError("请粘贴要导入的 Remote Helper 配置。")
        if len(raw) > 512 * 1024:
            raise ValueError("配置文本不能超过 512 KiB。")
        try:
            root = json.loads(raw)
        except (json.JSONDecodeError, TypeError) as exc:
            raise ValueError("配置文本不是有效的 JSON。") from exc
        if (not isinstance(root, dict) or root.get("format") != "remote-helper-config"
                or type(root.get("version")) is not int or root.get("version") != 1):
            raise ValueError("这不是受支持的 Remote Helper 无凭据配置（format=remote-helper-config, version=1）。")
        if "containsSecrets" in root and root["containsSecrets"] is not False:
            raise ValueError("便携配置导入只接受不含密码、私钥或口令的文本。")
        items = root.get("records")
        if not isinstance(items, list):
            raise ValueError("配置缺少 records 列表。")
        if len(items) > 500:
            raise ValueError("一次最多导入 500 条连接配置。")
        # 两端的密文字段名不同；另一端导出的误填写内容也必须整批拒绝，不能静默忽略。
        secret_fields = ("password", "secret", "sshPrivateKey", "sshKeyPassphrase", "passwordProtected",
                         "sshPrivateKeyProtected", "sshKeyPassphraseProtected",
                         "sshPrivateKeyEncrypted", "sshKeyPassphraseEncrypted")
        with self._gate:
            original_count = len(self._state["records"])
            added = 0
            skipped = 0
            try:
                for index, item in enumerate(items, 1):
                    try:
                        if not isinstance(item, dict):
                            raise ValueError("必须是对象。")
                        if any(key in item and item[key] is not None and item[key] != "" for key in secret_fields):
                            raise ValueError("只接受无凭据配置，请先移除敏感字段。")
                        kind = _normalize_kind(item.get("kind"))
                        sanitized = {
                            "kind": kind,
                            "host": self._text(item, "host").strip(),
                            "alias": self._text(item, "alias").strip(),
                            "username": "" if kind == ADB_VNC_KIND else self._text(item, "username").strip(),
                            "group": self._text(item, "group").strip(),
                            "pinned": bool(item.get("pinned", False)),
                            "autoPrepare": False,
                        }
                        if "port" in item:
                            sanitized["port"] = item["port"]
                        record = self._new_record(sanitized)
                        self._assert_fields(record)
                        if self._find_duplicate(record, exclude_id=record["id"]) is not None:
                            skipped += 1
                            continue
                        self._state["records"].append(record)
                        added += 1
                    except (ValueError, TypeError, KeyError) as exc:
                        raise ValueError("第 %d 条配置无效：%s" % (index, exc)) from exc
                if added:
                    self._save()
            except Exception:
                del self._state["records"][original_count:]
                raise
            self.log("CONFIG_IMPORT added=%d skipped=%d" % (added, skipped))
            return {"ok": True, "added": added, "skipped": skipped,
                    "records": [public_record(record) for record in self._state["records"]]}

    @staticmethod
    def _backup_identity(record: dict[str, Any]) -> tuple[str, str, int]:
        kind = record.get("kind", RDP_KIND)
        host = str(record.get("host") or "").strip()
        if kind == ADB_VNC_KIND:
            key = host
        else:
            key = host.rstrip(".").casefold()
            try:
                key = ipaddress.ip_address(host.strip("[]")).compressed
            except ValueError:
                pass
        return kind, key, int(record.get("port", 3389))

    def _export_credential_backup(self, passphrase: Any) -> dict[str, Any]:
        with self._gate:
            if len(self._state["records"]) > 500:
                raise ValueError("一次最多备份 500 条连接凭据，请减少连接后再试。")
            try:
                records = [{
                    "kind": record.get("kind", RDP_KIND), "alias": record.get("alias", ""),
                    "host": record.get("host", ""), "port": int(record.get("port", 3389)),
                    "username": "" if record.get("kind", RDP_KIND) == ADB_VNC_KIND else record.get("username", ""),
                    "group": record.get("group", "未分组"), "pinned": bool(record.get("pinned", False)),
                    "autoPrepare": bool(record.get("autoPrepare", False)),
                    "password": self._optional_secret(record, "secret"),
                    "sshPrivateKey": self._optional_secret(record, "sshPrivateKeyEncrypted"),
                    "sshKeyPassphrase": self._optional_secret(record, "sshKeyPassphraseEncrypted"),
                } for record in self._state["records"]]
            except BackendError as exc:
                raise BackendError(exc.status, exc.code, "有连接的本机凭据无法由当前密钥解密，请重新保存对应凭据后再导出。") from exc
        plaintext = bytearray(json.dumps({
            "version": 1, "exportedAt": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()), "records": records,
        }, ensure_ascii=False, separators=(",", ":")).encode("utf-8"))
        try:
            envelope = credential_backup.create_backup(passphrase, plaintext)
            self.log("BACKUP_EXPORT ok")
            return {"ok": True, "backup": json.loads(envelope)}
        finally:
            plaintext[:] = b""
            records.clear()

    def _restore_credential_backup(self, raw: Any, passphrase: Any, confirmed: Any) -> dict[str, Any]:
        plaintext = bytearray(credential_backup.open_backup(raw, passphrase))
        try:
            try:
                root = json.loads(plaintext)
            except (json.JSONDecodeError, UnicodeDecodeError):
                raise ValueError("解密后的备份内容无效，未恢复任何连接。") from None
            if (not isinstance(root, dict) or type(root.get("version")) is not int or root.get("version") != 1
                    or not isinstance(root.get("records"), list)):
                raise ValueError("解密后的备份格式不受支持，未恢复任何连接。")
            items = root["records"]
            if len(items) > 500:
                raise ValueError("备份中超过 500 条连接，未恢复任何连接。")
            confirm = confirmed is True
            with self._gate:
                pending = {self._backup_identity(record) for record in self._state["records"]}
                seen: set[tuple[str, str, int]] = set()
                additions: list[dict[str, Any]] = []
                skipped = 0
                for index, item in enumerate(items, 1):
                    try:
                        if not isinstance(item, dict):
                            raise ValueError("必须是对象。")
                        kind = _normalize_kind(item.get("kind"))
                        sanitized = {
                            "kind": kind, "host": self._text(item, "host").strip(),
                            "alias": self._text(item, "alias").strip(),
                            "username": "" if kind == ADB_VNC_KIND else self._text(item, "username").strip(),
                            "group": self._text(item, "group").strip(),
                            "pinned": bool(item.get("pinned", False)),
                            "autoPrepare": bool(item.get("autoPrepare", False)),
                            "password": self._text(item, "password"),
                            "sshPrivateKey": self._text(item, "sshPrivateKey"),
                            "sshKeyPassphrase": self._text(item, "sshKeyPassphrase"),
                        }
                        if "port" in item:
                            sanitized["port"] = item["port"]
                        candidate = self._new_record(sanitized)
                        self._assert_fields(candidate)
                        identity = self._backup_identity(candidate)
                        if identity in seen:
                            raise ValueError("备份内有重复的连接目标。")
                        seen.add(identity)
                        if identity in pending:
                            skipped += 1
                            continue
                        pending.add(identity)
                        additions.append(candidate)
                    except (ValueError, TypeError, KeyError) as exc:
                        raise ValueError("备份内第 %d 条连接无效，未恢复任何连接：%s" % (index, exc)) from exc
                if confirm and additions:
                    original_count = len(self._state["records"])
                    self._state["records"].extend(additions)
                    try:
                        self._save()
                    except Exception:
                        del self._state["records"][original_count:]
                        raise
                added = len(additions) if confirm else 0
                self.log("BACKUP_RESTORE confirmed=%s added=%d skipped=%d" % (
                    "true" if confirm else "false", added, skipped))
                return {
                    "ok": True, "confirmed": confirm, "added": added, "willAdd": len(additions),
                    "skipped": skipped, "total": len(items),
                    "records": [public_record(record) for record in self._state["records"]] if confirm else None,
                }
        finally:
            plaintext[:] = b""

    def _update(self, record_id: str, patch: dict[str, Any]) -> dict[str, Any]:
        if self._active_prepare(record_id):
            raise ValueError("该连接正在准备远程桌面，请等待完成后再修改。")
        record = self._find(record_id)
        candidate = dict(record)
        kind = record.get("kind", RDP_KIND)
        if "kind" in patch and _normalize_kind(patch["kind"]) != kind:
            raise ValueError("连接类型创建后不可修改。")
        candidate["kind"] = kind
        for field in ("alias", "host", "group"):
            if field in patch:
                candidate[field] = self._text(patch, field).strip()
        if "port" in patch:
            candidate["port"] = patch["port"]
        if "pinned" in patch:
            candidate["pinned"] = bool(patch["pinned"])
        if kind == ADB_VNC_KIND:
            if "username" in patch and self._text(patch, "username").strip():
                raise ValueError("USB ADB 远程连接不使用用户名，请留空。")
            if "password" in patch and self._text(patch, "password"):
                raise ValueError("USB ADB 远程连接不使用密码，请留空。")
            if "autoPrepare" in patch and bool(patch["autoPrepare"]):
                raise ValueError("USB ADB 远程连接不支持自动准备远程桌面。")
            candidate["username"] = ""
            candidate["autoPrepare"] = False
            candidate["secret"] = None
            if any(self._text(patch, field) for field in ("sshPrivateKey", "sshKeyPassphrase")):
                raise ValueError("USB ADB 远程连接不使用 SSH 私钥。")
            if "sshJumpHostIds" in patch and self._parse_ssh_jumps(patch["sshJumpHostIds"]):
                raise ValueError("USB ADB 远程连接不使用 SSH 跳板机。")
            if "sshForwards" in patch and self._parse_ssh_forwards(patch["sshForwards"]):
                raise ValueError("USB ADB 远程连接不使用 SSH 本地转发。")
            candidate["sshPrivateKeyEncrypted"] = None
            candidate["sshKeyPassphraseEncrypted"] = None
            candidate["sshJumpHostIds"] = []
            candidate["sshForwards"] = []
            if "rdpScreen" in patch and self._text(patch, "rdpScreen", RDP_SCREEN_DEFAULT).strip().lower() not in ("", RDP_SCREEN_DEFAULT):
                raise ValueError("USB ADB 远程连接不使用 RDP 显示选项。")
            if "rdpMultiMonitor" in patch and patch["rdpMultiMonitor"] is not False:
                raise ValueError("USB ADB 远程连接不使用 RDP 显示选项。")
            candidate["rdpScreen"] = RDP_SCREEN_DEFAULT
            candidate["rdpMultiMonitor"] = False
        else:
            for field in ("alias", "host", "username", "group"):
                if field in patch:
                    candidate[field] = self._text(patch, field).strip()
            if "autoPrepare" in patch:
                candidate["autoPrepare"] = bool(patch["autoPrepare"])
            if "password" in patch:
                password = self._text(patch, "password")
                if len(password) > 1024:
                    raise ValueError("密码过长。")
                candidate["secret"] = self.vault.protect(password) if password else None
            if "sshPrivateKey" in patch:
                ssh_key = self._text(patch, "sshPrivateKey")
                ssh_passphrase = self._text(patch, "sshKeyPassphrase")
                if ssh_key and not candidate.get("username", "").strip():
                    raise ValueError("使用 SSH 私钥前，请填写设备登录用户名。")
                self._validate_ssh_key(ssh_key, ssh_passphrase)
                if ssh_key:
                    candidate["sshPrivateKeyEncrypted"] = self.vault.protect(ssh_key)
                    candidate["sshKeyPassphraseEncrypted"] = self.vault.protect(ssh_passphrase) if ssh_passphrase else None
                else:
                    if ssh_passphrase:
                        raise ValueError("SSH 私钥口令需要同时提供私钥。")
                    candidate["sshPrivateKeyEncrypted"] = None
                    candidate["sshKeyPassphraseEncrypted"] = None
            elif "sshKeyPassphrase" in patch:
                ssh_passphrase = self._text(patch, "sshKeyPassphrase")
                if len(ssh_passphrase) > 1024:
                    raise ValueError("SSH 私钥口令过长。")
                if ssh_passphrase and not record.get("sshPrivateKeyEncrypted"):
                    raise ValueError("SSH 私钥口令需要同时提供私钥。")
                if ssh_passphrase and not record.get("sshKeyPassphraseEncrypted"):
                    raise ValueError("当前保存的 SSH 私钥未设置口令，请重新选择私钥文件并填写口令。")
                if record.get("sshPrivateKeyEncrypted"):
                    ssh_key = self.vault.unprotect(record["sshPrivateKeyEncrypted"])
                    self._validate_ssh_key(ssh_key, ssh_passphrase)
                    candidate["sshKeyPassphraseEncrypted"] = self.vault.protect(ssh_passphrase) if ssh_passphrase else None
            if "sshJumpHostIds" in patch:
                candidate["sshJumpHostIds"] = self._parse_ssh_jumps(patch["sshJumpHostIds"])
            if "sshForwards" in patch:
                candidate["sshForwards"] = self._parse_ssh_forwards(patch["sshForwards"])
            if "rdpScreen" in patch:
                candidate["rdpScreen"] = self._text(patch, "rdpScreen", RDP_SCREEN_DEFAULT).strip().lower() or RDP_SCREEN_DEFAULT
            if "rdpMultiMonitor" in patch:
                if not isinstance(patch["rdpMultiMonitor"], bool):
                    raise ValueError("“使用全部显示器”必须是布尔值。")
                candidate["rdpMultiMonitor"] = patch["rdpMultiMonitor"]
        if not candidate["alias"]:
            candidate["alias"] = candidate["host"]
        if not candidate["group"]:
            candidate["group"] = "未分组"
        self._assert_fields(candidate)
        if candidate["host"] != record["host"]:
            candidate.pop("sshHostKey", None)
        self._assert_auto_prepare(candidate)
        self._assert_unique(candidate, exclude_id=record["id"])
        self._assert_ssh_jumps(candidate)
        used_as_jump = next((other for other in self._state["records"]
                             if other["id"] != record_id and record_id in (other.get("sshJumpHostIds") or [])), None)
        if used_as_jump is not None and (
                candidate.get("kind", RDP_KIND) != RDP_KIND
                or not str(candidate.get("username") or "").strip()
                or (not candidate.get("secret") and not candidate.get("sshPrivateKeyEncrypted"))):
            raise ValueError("该连接正用作“" + str(used_as_jump.get("alias") or used_as_jump.get("host"))
                             + "”的 SSH 跳板机，不能移除其用户名或全部登录凭据。")
        index = self._state["records"].index(record)
        self._state["records"][index] = candidate
        self._save()
        return candidate

    def _remove(self, record_id: str) -> dict[str, Any]:
        if self._active_prepare(record_id):
            raise ValueError("该连接正在准备远程桌面，请等待完成后再删除。")
        record = self._find(record_id)
        used_by = next((other for other in self._state["records"] if other["id"] != record_id and record_id in (other.get("sshJumpHostIds") or [])), None)
        if used_by is not None:
            raise ValueError("该连接正用作其他连接的 SSH 跳板机，请先调整“" + str(used_by.get("alias") or used_by.get("host")) + "”的跳板机设置。")
        self._state["records"].remove(record)
        self._save()
        return record

    def _active_prepare(self, record_id: str) -> bool:
        if self.provisioner is None:
            return False
        active = getattr(self.provisioner, "has_active", None)
        return bool(active(record_id)) if active else False

    def _connect(self, record_id: str, body: dict[str, Any] | None = None) -> ApiResponse:
        record = self._find(record_id)
        if record.get("kind") == ADB_VNC_KIND:
            requested = (body or {}).get("lang", "")
            language = "en" if isinstance(requested, str) and requested.lower().startswith("en") else "zh"
            started = time.monotonic()
            try:
                command = self.adb_vnc.connect(record["host"], int(record["port"]), record["alias"], language)
            except AdbVncError as exc:
                self._remember_attempt(record["id"], False, exc.code, "connect", _elapsed_ms(started), "adb")
                self.log("ADB-VNC_CONNECT_FAILED record=%s code=%s status=%s" % (record["id"], exc.code, exc.status))
                raise BackendError(exc.status, exc.code, str(exc)) from exc
            except Exception:
                self._remember_attempt(record["id"], False, "CONNECT_FAILED", "connect", _elapsed_ms(started), "adb")
                raise
            self._remember_attempt(record["id"], True, None, None, _elapsed_ms(started), "adb")
            record["lastConnectedAt"] = now_ms()
            record["useCount"] = int(record.get("useCount", 0)) + 1
            self._save()
            self.log("ADB-VNC_CONNECT record=%s serial=%s" % (record["id"], record["host"]))
            return _json(200, {"ok": True, "record": public_record(record), "command": command, "target": record["host"]})
        if record.get("autoPrepare"):
            if self.provisioner is None:
                raise BackendError(409, "AUTO_PREPARE_UNSUPPORTED", "当前 Linux 版暂不支持自动准备远程桌面。请关闭自动准备并直接连接一台已启用 RDP 的设备。")
            self._assert_auto_prepare(record)
            password = self._password(record)
            job = self.provisioner.start(public_record(record), password, record)
            return _json(202, {"ok": True, "preparing": True, "jobId": job.id, "record": public_record(record)})
        return self._launch_record(record)

    def _complete_prepare_launch(self, record_id: str) -> dict[str, Any]:
        """Called on the preparation worker after SSH has made RDP ready."""
        with self._gate:
            record = self._find(record_id)
            response = self._launch_record(record, mode="prepare")
            result = json.loads(response.body)
            if response.status != 200 or not result.get("ok"):
                error = result.get("error") or {}
                raise BackendError(response.status, error.get("code", "LAUNCH_FAILED"), error.get("message", "远程桌面客户端启动失败。"))
            return result

    def _launch_record(self, record: dict[str, Any], *, mode: str = "direct") -> ApiResponse:
        if record.get("kind") == ADB_VNC_KIND:
            raise BackendError(400, "INVALID_ARGUMENT", "USB ADB 连接需要通过内置 VNC 远程桌面打开。")
        started = time.monotonic()
        try:
            password = self._password(record, required=False)
            username = record.get("username", "").strip() or getpass.getuser()
            if self.rdp_wake is not None and password and username:
                try:
                    outcome = self.rdp_wake.try_wake(record["host"], username, password)
                except Exception:
                    outcome = "SSH_ERROR"
                self.log("RDP_WAKE host=%s outcome=%s" % (record["host"], outcome))
            screen = record.get("rdpScreen", RDP_SCREEN_DEFAULT)
            multi = bool(record.get("rdpMultiMonitor", False))
            display = {"screen": screen, "multimonitor": True} if multi else ({"screen": screen} if screen != RDP_SCREEN_DEFAULT else {})
            self.launcher.launch(record["host"], int(record["port"]), username, password, **display)
        except BackendError as exc:
            if mode == "direct":
                self._remember_attempt(record["id"], False, exc.code, "launch", _elapsed_ms(started), mode)
            raise
        except LaunchError as exc:
            if mode == "direct":
                self._remember_attempt(record["id"], False, exc.code, "launch", _elapsed_ms(started), mode)
            raise BackendError(502, exc.code, str(exc)) from exc
        except Exception:
            if mode == "direct":
                self._remember_attempt(record["id"], False, "CONNECT_FAILED", "launch", _elapsed_ms(started), mode)
            raise
        if mode == "direct":
            self._remember_attempt(record["id"], True, None, None, _elapsed_ms(started), mode)
        record["lastConnectedAt"] = now_ms()
        record["useCount"] = int(record.get("useCount", 0)) + 1
        self._save()
        target = display_host(record["host"]) + ":" + str(record["port"])
        display = {"screen": record.get("rdpScreen", RDP_SCREEN_DEFAULT), "multimonitor": True} if record.get("rdpMultiMonitor") else (
            {"screen": record.get("rdpScreen", RDP_SCREEN_DEFAULT)} if record.get("rdpScreen", RDP_SCREEN_DEFAULT) != RDP_SCREEN_DEFAULT else {})
        command = self.launcher.public_command(record["host"], record["port"], username, has_password=bool(password), **display) if hasattr(self.launcher, "public_command") else "xfreerdp /v:" + target
        return _json(200, {"ok": True, "record": public_record(record), "command": command, "target": target})

    def _password(self, record: dict[str, Any], *, required: bool = True) -> str:
        if not record.get("secret"):
            if not required:
                return ""
            raise BackendError(409, "MISSING_PASSWORD", "自动准备需要先在连接记录中保存设备密码。也可以关闭自动准备，连接时再输入凭据。")
        try:
            return self.vault.unprotect(record["secret"])
        except VaultUnavailable as exc:
            raise BackendError(503, "CREDENTIAL_UNAVAILABLE", str(exc)) from exc

    def _optional_secret(self, record: dict[str, Any], field: str) -> str:
        token = record.get(field)
        if not token:
            return ""
        try:
            return self.vault.unprotect(token)
        except VaultUnavailable as exc:
            raise BackendError(503, "CREDENTIAL_UNAVAILABLE", str(exc)) from exc

    def _accept_ssh_jump_hostkey(self, record_id: str, host: str, fingerprint: str) -> None:
        if not fingerprint:
            raise ValueError("SSH 跳板机未提供主机指纹。")
        with self._gate:
            record = self._find(record_id)
            if record.get("host") != host:
                raise ValueError("SSH 跳板机地址已变化，请重新连接。")
            existing = record.get("sshHostKey")
            if not existing:
                record["sshHostKey"] = fingerprint
                self._save()
                return
            if not hmac.compare_digest(str(existing), fingerprint):
                raise ValueError("SSH 跳板机主机指纹已变化，连接被拒绝。")

    @staticmethod
    def _parse_body(body: Any) -> dict[str, Any]:
        if body is None or body == "":
            return {}
        if isinstance(body, dict):
            return body
        if not isinstance(body, (str, bytes)):
            raise BackendError(400, "INVALID_JSON", "请求内容不是有效的 JSON 对象。")
        if len(body) > 1024 * 1024:
            raise BackendError(413, "PAYLOAD_TOO_LARGE", "请求内容过大。")
        try:
            value = json.loads(body)
        except Exception as exc:
            raise BackendError(400, "INVALID_JSON", "请求内容不是有效的 JSON。") from exc
        if not isinstance(value, dict):
            raise BackendError(400, "INVALID_JSON", "请求内容必须是 JSON 对象。")
        return value

    def handle(self, method: str, target: str, token: str | None = None, body: Any = None) -> ApiResponse:
        method = (method or "").upper()
        target = target or ""
        try:
            if method == "GET" and target == "/api/health":
                return _json(200, {"ok": True, "app": "remote-helper", "version": __version__, "platform": "linux"})
            if not token or not hmac.compare_digest(str(token).encode("utf-8"), self._token_bytes):
                return _json(401, {"ok": False, "error": {"code": "UNAUTHORIZED", "message": "会话令牌无效，请重新打开 RemoteHelper。"}})
            inspect_match = re.fullmatch(r"/api/records/([^/]+)/inspect", urllib.parse.urlsplit(target or "").path)
            if method == "POST" and inspect_match:
                # Bounded SSH/TCP observations run outside the vault lock so an
                # offline board cannot freeze editing, saving, or shutdown.
                return self._inspect_record(urllib.parse.unquote(inspect_match.group(1)))
            device_info_match = re.fullmatch(r"/api/records/([^/]+)/device-info", urllib.parse.urlsplit(target or "").path)
            if method == "POST" and device_info_match:
                return self._device_info_record(urllib.parse.unquote(device_info_match.group(1)))
            if method == "GET" and urllib.parse.urlsplit(target or "").path == "/api/update-check":
                return self._check_for_updates()
            if method == "GET" and urllib.parse.urlsplit(target or "").path == "/api/statuses":
                return self._statuses()
            return self._route(method, target, self._parse_body(body))
        except BackendError as exc:
            return _json(exc.status, {"ok": False, "error": {"code": exc.code, "message": str(exc)}})
        except (ValueError, TypeError) as exc:
            return _json(400, {"ok": False, "error": {"code": "INVALID_ARGUMENT", "message": str(exc) or "请求参数不正确。"}})
        except Exception as exc:
            self.log("ERROR " + type(exc).__name__ + ": " + str(exc)[:300])
            self.log("TRACE " + traceback.format_exc().replace("\n", " | ")[-1800:])
            return _json(500, {"ok": False, "error": {"code": "INTERNAL_ERROR", "message": "后台处理请求时发生内部错误，请查看本机日志。"}})

    _token_bytes = b""

    def _statuses(self) -> ApiResponse:
        """Low-frequency card presence: TCP only for RDP, adb get-state only for RK."""
        with self._gate:
            targets = [(r["id"], r.get("kind", RDP_KIND), r["host"], int(r["port"])) for r in self._state["records"]]
        def probe(item: tuple[str, str, str, int]) -> dict[str, Any]:
            rid, kind, host, port = item
            try:
                if kind == ADB_VNC_KIND:
                    state_probe = getattr(self.adb_vnc, "probe_state", None)
                    status = state_probe(host) if callable(state_probe) else "unknown"
                else:
                    status = "online" if self._status_probe(host, port) else "offline"
            except Exception:
                status = "unknown"
            return {"id": rid, "status": status}
        if not targets:
            return _json(200, {"ok": True, "statuses": [], "intervalSeconds": 60})
        with ThreadPoolExecutor(max_workers=min(6, len(targets)), thread_name_prefix="rh-status") as pool:
            statuses = list(pool.map(probe, targets))
        return _json(200, {"ok": True, "statuses": statuses, "intervalSeconds": 60})

    def _inspect_record(self, record_id: str) -> ApiResponse:
        diagnose = getattr(self.provisioner, "diagnose", None)
        if not callable(diagnose):
            raise BackendError(409, "INSPECT_UNSUPPORTED", "当前准备器不支持只读能力体检。")
        with self._gate:
            record = self._find(record_id)
            if record.get("kind", RDP_KIND) != RDP_KIND:
                raise BackendError(409, "INSPECT_UNSUPPORTED", "能力体检目前仅适用于 Ubuntu RDP 连接；RK 远程桌面继续使用 USB ADB 内置预览。")
            if int(record["port"]) != 3389:
                raise BackendError(409, "UNSUPPORTED_RDP_PORT", "体检仅支持默认 RDP 端口 3389。")
            if not record.get("username", "").strip():
                raise BackendError(409, "MISSING_USERNAME", "请先在此连接中填写用于 SSH 登录的用户名。")
            if not record.get("secret"):
                raise BackendError(409, "MISSING_PASSWORD", "此连接没有已保存的密码。请编辑连接、保存密码后再体检。")
            values = (record["host"], int(record["port"]), record["username"].strip(), self._password(record))
        from .provisioner import ProvisionFailure
        try:
            report = diagnose(*values)
        except ProvisionFailure as exc:
            self.log("INSPECT failed code=%s" % exc.code)
            status = 502 if exc.code.startswith("SSH_") else 409
            raise BackendError(status, exc.code, str(exc)) from exc
        self.log("INSPECT ok record=%s supported=%s ready=%s" % (record_id, bool(report.get("supported")), bool(report.get("ready"))))
        return _json(200, {"ok": True, "report": report})

    def _operate_record(self, record_id: str, action: str, body: dict[str, Any]) -> ApiResponse:
        if action == "reboot" and body.get("confirmed") is not True:
            raise BackendError(409, "REBOOT_CONFIRMATION_REQUIRED", "重启设备前必须先在确认弹窗中确认。")
        with self._gate:
            record = dict(self._find(record_id))
            password = self._password(record, required=False)
        try:
            if action == "screenshot":
                result = self.device_actions.screenshot(record, password)
            else:
                result = self.device_actions.reboot(record, password)
        except (DeviceOperationError, AdbVncError) as exc:
            self.log("DEVICE_%s_FAILED record=%s code=%s" % (action.upper(), record_id, exc.code))
            raise BackendError(exc.status, exc.code, str(exc)) from exc
        self.log("DEVICE_%s record=%s ok" % (action.upper(), record_id))
        return _json(200, result)

    def _device_info_record(self, record_id: str) -> ApiResponse:
        """Bounded read-only lookup after the vault lock has been released."""
        with self._gate:
            record = dict(self._find(record_id))
            password = ""
            if record.get("kind", RDP_KIND) == RDP_KIND and record.get("secret"):
                try:
                    password = self._password(record, required=False)
                except BackendError as exc:
                    # The same-address ADB fallback can still return read-only data.
                    self.log("DEVICE_INFO credential unavailable record=%s code=%s" % (record_id, exc.code))
        try:
            try:
                info = self.device_info.collect(record, password)
            except DeviceInfoError as exc:
                self.log("DEVICE_INFO failed code=%s" % exc.code)
                raise BackendError(exc.status, exc.code, exc.message) from exc
            except Exception as exc:
                self.log("DEVICE_INFO failed type=%s" % type(exc).__name__)
                raise BackendError(500, "DEVICE_INFO_FAILED", "读取设备信息时发生内部错误，请稍后重试。") from exc
            self.log("DEVICE_INFO ok record=%s transport=%s warnings=%d" % (
                record_id, info.get("transport", ""), len(info.get("warnings") or [])))
            return _json(200, {"ok": True, "info": info})
        finally:
            password = ""

    def set_token(self, token: str) -> None:
        self._token_bytes = token.encode("utf-8")

    def _check_for_updates(self) -> ApiResponse:
        try:
            info = updater.evaluate_release(self.update_feed(), __version__)
        except Exception as exc:
            info = updater._unavailable(__version__)
            self.log("UPDATE_CHECK unavailable error=%s" % type(exc).__name__)
        with self._update_gate:
            if info["status"] == updater.AVAILABLE:
                self._verified_release_url = info["releaseUrl"]
            elif info["status"] == updater.UP_TO_DATE:
                self._verified_release_url = None
        self.log("UPDATE_CHECK status=%s current=%s latest=%s" %
                 (info["status"], info["currentVersion"], info["latestVersion"] or "-"))
        return _json(200, {"ok": True, **info})

    def _route(self, method: str, target: str, body: dict[str, Any]) -> ApiResponse:
        parsed = urllib.parse.urlsplit(target)
        path = parsed.path
        if method == "GET" and path == "/api/bootstrap":
            with self._gate:
                return _json(200, {
                    "ok": True, "app": "remote-helper", "version": __version__, "platform": "linux",
                    "engine": "FreeRDP", "credentialVault": self.vault.label,
                    "defaultUsername": getpass.getuser(), "records": [public_record(r) for r in self._state["records"]],
                })
        if method == "GET" and path == "/api/config/export":
            return _json(200, {"ok": True, "config": self._portable_config()})
        if method == "POST" and path == "/api/config/import":
            raw = body.get("config") if isinstance(body, dict) else None
            result = self._import_portable_config(raw)
            self.log("POST /api/config/import -> 200")
            return _json(200, result)
        if method == "POST" and path == "/api/backup/export":
            if not isinstance(body, dict):
                raise ValueError("请求内容不正确。")
            return _json(200, self._export_credential_backup(body.get("passphrase")))
        if method == "POST" and path == "/api/backup/restore":
            if not isinstance(body, dict):
                raise ValueError("请求内容不正确。")
            return _json(200, self._restore_credential_backup(
                body.get("backup"), body.get("passphrase"), body.get("confirmed", False)))
        if method == "POST" and path == "/api/shutdown":
            close_all = getattr(self.adb_vnc, "close_all", None)
            if close_all:
                close_all()
            return _json(200, {"ok": True}, shutdown=True)
        if method == "POST" and path == "/api/open-project":
            try:
                self.opener(PROJECT_URL)
            except Exception as exc:
                self.log("OPEN_PROJECT_FAILED " + type(exc).__name__)
                raise BackendError(500, "OPEN_FAILED",
                                   "无法打开项目主页，请在浏览器中访问 " + PROJECT_URL + "。") from exc
            self.log("OPEN_PROJECT")
            return _json(200, {"ok": True, "url": PROJECT_URL})
        if method == "POST" and path == "/api/open-release":
            with self._update_gate:
                url = self._verified_release_url
            if url is None:
                raise BackendError(409, "NO_UPDATE_AVAILABLE", "当前没有可用的新版本发布页，请先检查更新。")
            try:
                self.opener(url)
            except Exception as exc:
                self.log("OPEN_RELEASE_FAILED " + type(exc).__name__)
                raise BackendError(500, "OPEN_RELEASE_FAILED", "无法打开浏览器，请手动访问 " + url + "。") from exc
            self.log("OPEN_RELEASE")
            return _json(200, {"ok": True, "url": url})
        if method == "POST" and path == "/api/screenshots/open":
            try:
                return _json(200, self.device_actions.open(body.get("path"), body.get("folder") is True))
            except DeviceOperationError as exc:
                self.log("OPEN_SCREENSHOT_FAILED code=%s" % exc.code)
                raise BackendError(exc.status, exc.code, str(exc)) from exc
        if method == "POST" and path == "/api/diagnostics/open":
            try:
                return _json(200, self.device_actions.open_diagnostic(body.get("path"), body.get("folder") is True))
            except DeviceOperationError as exc:
                self.log("OPEN_DIAGNOSTIC_FAILED code=%s" % exc.code)
                raise BackendError(exc.status, exc.code, str(exc)) from exc
        orin_wifi_match = _ORIN_WIFI_ROUTE.fullmatch(path)
        if orin_wifi_match and method == "POST":
            record_id = urllib.parse.unquote(orin_wifi_match.group(1))
            action = orin_wifi_match.group(2)
            with self._gate:
                record = self._find(record_id)
                if record.get("kind", RDP_KIND) != RDP_KIND:
                    raise BackendError(409, "ORIN_WIFI_RDP_ONLY",
                                       "通过 NVIDIA USB 配置 Wi‑Fi 仅适用于 Ubuntu RDP 连接。")
                username = str(record.get("username") or "").strip()
                if not username or not record.get("secret"):
                    raise BackendError(409, "ORIN_WIFI_LOGIN_UNAVAILABLE",
                                       "请先在此连接中填写用于 SSH 登录的用户名并保存密码，再配置 Orin 的 Wi‑Fi。")
                try:
                    password = self._password(record)
                except BackendError as exc:
                    if exc.code == "CREDENTIAL_UNAVAILABLE":
                        raise BackendError(409, "ORIN_WIFI_LOGIN_UNAVAILABLE",
                                           "保存的 SSH 密码无法读取，请重新保存密码后再试。") from exc
                    raise
            wifi_password = ""
            try:
                # Network work runs after releasing the record/vault lock and outside
                # the RK Wi-Fi gate; OrinWifi serializes its own probe/connect calls.
                if action == "orin-wifi-probe":
                    snapshot = self.orin_wifi.probe(username, password)
                else:
                    ssid = body.get("ssid") if isinstance(body, dict) else None
                    wifi_password = body.get("password") if isinstance(body, dict) else None
                    snapshot = self.orin_wifi.connect(username, password, ssid, wifi_password)
                self.log("ORIN_WIFI " + ("connect" if action == "orin-wifi-connect" else "probe") +
                         " succeeded record=" + record_id)
                return _json(200, snapshot)
            except OrinWifiError as exc:
                self.log("ORIN_WIFI " + ("connect" if action == "orin-wifi-connect" else "probe") +
                         " failed record=" + record_id + " code=" + exc.code)
                raise BackendError(exc.status, exc.code, exc.message) from exc
            except BackendError:
                raise
            except Exception as exc:
                self.log("ORIN_WIFI " + ("connect" if action == "orin-wifi-connect" else "probe") +
                         " failed record=" + record_id + " type=" + type(exc).__name__)
                raise BackendError(502, "ORIN_WIFI_FAILED", "Orin Wi‑Fi 操作未完成，请稍后重试。") from exc
            finally:
                password = ""
                wifi_password = ""
        wifi_match = _WIFI_ROUTE.fullmatch(path)
        if wifi_match and method == "POST":
            record_id = urllib.parse.unquote(wifi_match.group(1))
            action = wifi_match.group(2)
            with self._gate:
                record = self._find(record_id)
                if record.get("kind", RDP_KIND) != ADB_VNC_KIND:
                    raise BackendError(409, "WIFI_ADB_ONLY", "通过 USB 配置 Wi‑Fi 仅适用于已保存的 RK ADB 连接。")
                serial = str(record["host"])
            try:
                # 扫描、关联和 DHCP 可能较慢；不持有记录锁，串行执行避免并发改写无线配置。
                with self._wifi_gate:
                    if action == "wifi-probe":
                        snapshot = self.wifi.probe(serial)
                        self.log("WIFI probe succeeded record=" + record_id)
                        return _json(200, snapshot)
                    ssid = body.get("ssid") if isinstance(body, dict) else None
                    password = body.get("password") if isinstance(body, dict) else None
                    if not isinstance(ssid, str) or not isinstance(password, str):
                        raise AdbWifiError(400, "WIFI_INVALID_SSID", "请重新扫描后选择网络。")
                    connected = self.wifi.connect(serial, ssid, password)
                    password = ""
                    self.log("WIFI connect succeeded record=" + record_id)
                    return _json(200, connected)
            except AdbWifiError as exc:
                self.log("WIFI " + ("connect" if action == "wifi-connect" else "probe") +
                         " failed record=" + record_id + " code=" + exc.code)
                raise BackendError(exc.status, exc.code, str(exc)) from exc
            except BackendError:
                raise
            except Exception as exc:
                self.log("WIFI " + ("connect" if action == "wifi-connect" else "probe") +
                         " failed record=" + record_id + " type=" + type(exc).__name__)
                raise BackendError(500, "WIFI_FAILED", "Wi‑Fi 操作未完成，请稍后重试。") from exc
        diagnostic_match = _DIAGNOSTIC_ROUTE.fullmatch(path)
        if diagnostic_match:
            if method != "POST":
                return _json(405, {"ok": False, "error": {"code": "METHOD_NOT_ALLOWED", "message": "不支持这个请求方法。"}})
            record_id = urllib.parse.unquote(diagnostic_match.group(1))
            action = diagnostic_match.group(2)
            with self._gate:
                snapshot = dict(self._find(record_id))
            try:
                report = self.diagnostics.diagnose(snapshot)
            except Exception as exc:
                self.log("DIAGNOSE failed record=%s type=%s" % (record_id, type(exc).__name__))
                raise BackendError(502, "DIAGNOSE_FAILED", "暂时无法完成连接诊断，请稍后重试。") from exc
            if action == "diagnose":
                self.log("DIAGNOSE ok record=%s summary=%s checks=%d" %
                         (record_id, report.get("summary", ""), len(report.get("checks", []))))
                return _json(200, {"ok": True, "report": report})
            try:
                exported = self.diagnostics.export(snapshot, report, __version__)
            except OSError as exc:
                self.log("DIAGNOSTIC export failed record=%s type=%s" % (record_id, type(exc).__name__))
                raise BackendError(500, "DIAGNOSTIC_EXPORT_FAILED", "无法保存脱敏报告，请检查应用数据目录的写入权限。") from exc
            self.log("DIAGNOSTIC export record=%s chars=%d" % (record_id, len(exported.get("text", ""))))
            return _json(200, {"ok": True, "path": exported["path"], "text": exported["text"]})
        if method == "POST" and path == "/api/usb-discovery":
            # Probing ADB and USB network adapters can wait on a disconnected board.
            # Keep it outside the vault lock so saving, editing and searching records
            # remain responsive; attach duplicate hints to the latest store afterwards.
            result = self.discovery.discover()
            with self._gate:
                devices = result.get("devices", [])
                for candidate in devices:
                    duplicate = self._find_duplicate(candidate)
                    candidate["duplicateOf"] = duplicate
                self.log("USB_DISCOVERY devices=%d duplicates=%d" %
                         (len(devices), sum(1 for item in devices if item.get("duplicateOf"))))
                return _json(200, {"ok": True, "devices": devices, "warnings": result.get("warnings", [])})
        prepare_match = _PREPARE_ROUTE.fullmatch(path)
        if prepare_match:
            if method != "GET":
                return _json(405, {"ok": False, "error": {"code": "METHOD_NOT_ALLOWED", "message": "不支持这个请求方法。"}})
            job_id = urllib.parse.unquote(prepare_match.group(1))
            if self.provisioner is None:
                return _json(404, {"ok": False, "error": {"code": "NOT_FOUND", "message": "找不到这次环境准备任务。"}})
            job = self.provisioner.get(job_id)
            if job is None:
                return _json(404, {"ok": False, "error": {"code": "NOT_FOUND", "message": "找不到这次环境准备任务。"}})
            return _json(200, {"ok": True, "job": job.public()})
        match = _RECORD_ROUTE.fullmatch(path)
        if match:
            record_id = urllib.parse.unquote(match.group(1))
            action = match.group(2) or ""
            if method == "POST" and action == "ssh-workspace":
                with self._gate:
                    record = self._find(record_id)
                    if record.get("kind") == ADB_VNC_KIND:
                        if self.ssh_opener is None:
                            raise BackendError(409, "SSH_UI_UNAVAILABLE", "当前客户端未启用终端与文件工作台。")
                        try:
                            self.ssh_opener(dict(record), "", "", "", [], [])
                        except BackendError:
                            raise
                        except Exception as exc:
                            self.log("ADB_WINDOW_FAILED type=%s" % type(exc).__name__)
                            raise BackendError(500, "SSH_WORKSPACE_FAILED", "无法打开 RK 终端与文件工作台，请稍后重试。") from exc
                        self.log("ADB_WINDOW record=%s" % record_id)
                        return _json(200, {"ok": True})
                    if record.get("kind", RDP_KIND) != RDP_KIND:
                        raise BackendError(409, "SSH_RDP_ONLY", "SSH 终端与文件互传用于远程桌面连接；RK 远程桌面请使用 USB 预览。")
                    if (not str(record.get("username") or "").strip()
                            or (not record.get("secret") and not record.get("sshPrivateKeyEncrypted"))):
                        raise BackendError(409, "SSH_CREDENTIALS_MISSING", "SSH 终端和文件互传需要远程桌面连接中的用户名，以及密码或 SSH 私钥。")
                    password = self._optional_secret(record, "secret")
                    private_key = self._optional_secret(record, "sshPrivateKeyEncrypted")
                    key_passphrase = self._optional_secret(record, "sshKeyPassphraseEncrypted") if private_key else ""
                    try:
                        self._assert_ssh_jumps(record)
                    except ValueError as exc:
                        raise BackendError(409, "SSH_JUMP_UNAVAILABLE", str(exc)) from exc
                    session_jumps = []
                    for jump_id in record.get("sshJumpHostIds") or []:
                        jump = self._find(jump_id)
                        jump_key = self._optional_secret(jump, "sshPrivateKeyEncrypted")
                        session_jumps.append({
                            "label": str(jump.get("alias") or jump.get("host")),
                            "host": jump["host"], "port": 22, "username": jump.get("username", ""),
                            "password": self._optional_secret(jump, "secret"),
                            "privateKey": jump_key,
                            "keyPassphrase": self._optional_secret(jump, "sshKeyPassphraseEncrypted") if jump_key else "",
                            "hostKey": jump.get("sshHostKey") or "",
                            "acceptHostKey": lambda fp, rid=jump["id"], expected=jump["host"]: self._accept_ssh_jump_hostkey(rid, expected, fp),
                        })
                    session_record = dict(record)
                    session_forwards = self._parse_ssh_forwards(record.get("sshForwards"))
                if self.ssh_opener is None:
                    raise BackendError(409, "SSH_UI_UNAVAILABLE", "当前客户端未启用 SSH 工作台。")
                try:
                    self.ssh_opener(session_record, password, private_key, key_passphrase, session_jumps, session_forwards)
                except BackendError:
                    raise
                except Exception as exc:
                    self.log("SSH_WINDOW_FAILED type=%s" % type(exc).__name__)
                    raise BackendError(500, "SSH_WORKSPACE_FAILED", "无法打开 SSH 工作台，请稍后重试。") from exc
                self.log("SSH_WINDOW record=%s" % record_id)
                return _json(200, {"ok": True})
            with self._gate:
                if method == "PUT" and not action:
                    record = self._update(record_id, body)
                    self.log("PUT record=%s" % record["id"])
                    return _json(200, {"ok": True, "record": public_record(record)})
                if method == "DELETE" and not action:
                    removed = self._remove(record_id)
                    self._undo[record_id] = removed
                    self.log("DELETE record=%s" % record_id)
                    return _json(200, {"ok": True, "id": record_id})
                if method == "POST" and action == "restore":
                    restored = self._undo.get(record_id)
                    if restored is None:
                        raise BackendError(404, "NOTHING_TO_RESTORE", "这条连接已经恢复，或撤销机会已失效。")
                    if any(r.get("id") == restored["id"] for r in self._state["records"]):
                        raise BackendError(409, "ALREADY_EXISTS", "这条连接已经存在。")
                    self._assert_unique(restored)
                    self._state["records"].append(restored)
                    self._undo.pop(record_id, None)
                    self._save()
                    self.log("RESTORE record=%s" % record_id)
                    return _json(200, {"ok": True, "record": public_record(restored)})
                if method == "POST" and action == "connect":
                    response = self._connect(record_id, body)
                    self.log("CONNECT record=%s -> %s" % (record_id, response.status))
                    return response
                if method == "POST" and action in ("screenshot", "reboot"):
                    # Remote SSH/framebuffer work is bounded by transport timeouts
                    # and must not hold the record store lock for other UI actions.
                    pass
            if method == "POST" and action in ("screenshot", "reboot"):
                return self._operate_record(record_id, action, body)
        if method == "POST" and path == "/api/records":
            with self._gate:
                record = self._add(body)
                self.log("ADD record=%s" % record["id"])
                return _json(201, {"ok": True, "record": public_record(record)})
        if path == "/api/records" or path.startswith("/api/records/"):
            return _json(404, {"ok": False, "error": {"code": "NOT_FOUND", "message": "没有这个接口或连接记录。"}})
        return _json(405, {"ok": False, "error": {"code": "METHOD_NOT_ALLOWED", "message": "不支持这个请求方法。"}})

    def _find_duplicate(self, candidate: dict[str, Any], exclude_id: str | None = None) -> dict[str, Any] | None:
        """Match an ADB serial or normalized RDP host + port against every other saved card."""
        kind = candidate.get("kind")
        host = str(candidate.get("host") or "").strip()
        try:
            port = int(candidate.get("port"))
        except (TypeError, ValueError):
            return None
        if kind not in (RDP_KIND, ADB_VNC_KIND) or not host:
            return None
        # ADB serials are opaque identifiers and stay case-sensitive. Only RDP
        # hostnames are case-insensitive and tolerate a trailing DNS dot.
        key = host if kind == ADB_VNC_KIND else host.rstrip(".").casefold()
        if kind == RDP_KIND:
            try:
                key = ipaddress.ip_address(host.strip("[]")).compressed
            except ValueError:
                pass
        for record in self._state["records"]:
            if exclude_id is not None and record.get("id") == exclude_id:
                continue
            if record.get("kind", RDP_KIND) != kind:
                continue
            other_host = str(record.get("host") or "").strip()
            try:
                if int(record.get("port", 3389)) != port:
                    continue
            except (TypeError, ValueError):
                continue
            other_key = other_host if kind == ADB_VNC_KIND else other_host.rstrip(".").casefold()
            if kind == RDP_KIND:
                try:
                    other_key = ipaddress.ip_address(other_host.strip("[]")).compressed
                except ValueError:
                    pass
            if key == other_key:
                return {"id": record["id"], "alias": record.get("alias") or other_host,
                        "host": other_host, "port": int(record.get("port", port))}
        return None

    def _assert_unique(self, candidate: dict[str, Any], exclude_id: str | None = None) -> None:
        duplicate = self._find_duplicate(candidate, exclude_id)
        if duplicate is not None:
            raise BackendError(409, "DUPLICATE_CONNECTION",
                               "这台设备已经保存在卡片「%s」中，请直接使用已有卡片。" % duplicate["alias"])
