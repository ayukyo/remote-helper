"""Read-only device information for Linux, sharing the Windows JSON contract.

The renderer never supplies shell input.  Both transports run the generated probe
from the managed install: SSH on port 22 when credentials are available, otherwise
ADB to the same address, falling back to the network-ADB endpoint on 5555.
"""

from __future__ import annotations

import base64
import datetime as _datetime
import hashlib
import hmac
import math
import socket
from typing import Any, Callable

from .device_info_probe import PROBE_SCRIPT

_SSH_PORT = 22
_ALLOWED = {
    "probe", "hostname", "os", "kernel", "arch", "l4t", "model", "board",
    "cpu_cores", "cpu_model", "mem_kb", "disk_total_kb", "disk_used_kb", "uptime_sec", "ip",
}


class DeviceInfoError(Exception):
    def __init__(self, status: int, code: str, message: str, cause: Exception | None = None):
        super().__init__(message)
        self.status = status
        self.code = code
        self.message = message
        self.cause = cause


def _scalar(raw: Any, limit: int) -> str:
    if not isinstance(raw, str) or not raw:
        return ""
    out: list[str] = []
    pending_space = False
    for char in raw:
        if ord(char) < 0x20 or ord(char) == 0x7f or char.isspace() or char in "\u2028\u2029":
            if out:
                pending_space = True
            continue
        if pending_space and len(out) < limit:
            out.append(" ")
            pending_space = False
        if len(out) >= limit:
            continue
        out.append(char)
    return "".join(out).strip()


def _placeholder(value: str) -> bool:
    if not value:
        return True
    lowered = value.strip().lower()
    if lowered in {"none", "n/a", "unknown", "not specified", "not available",
                   "default string", "to be filled by o.e.m.", "to be filled by oem"}:
        return True
    return all(char in "0- " for char in lowered) or lowered.startswith("00000000-0000-0000-0000")


def _board_text(raw: str) -> str:
    if not raw.strip():
        return ""
    parts: list[str] = []
    for candidate in raw.split(";"):
        part = _scalar(candidate, 160)
        if not part or _placeholder(part) or any(part.casefold() == existing.casefold() for existing in parts):
            continue
        parts.append(part)
    return _scalar(" · ".join(parts), 320)


def _number(raw: str) -> float:
    try:
        value = float(raw.strip())
        return value if math.isfinite(value) else 0.0
    except (ValueError, AttributeError):
        return 0.0


def _format_cpu(raw_cores: str, raw_model: str) -> str:
    try:
        cores = int(raw_cores.strip(), 10)
    except (ValueError, AttributeError):
        cores = 0
    model = _scalar(raw_model, 160)
    if 0 < cores <= 4096:
        return _scalar(f"{cores} × {model}" if model else f"{cores} × CPU", 200)
    return model


def _format_bytes_from_kb(raw_total: str, raw_used: str | None = None) -> str:
    total = _number(raw_total)
    if total <= 0:
        return ""
    gib = total / 1024.0 / 1024.0
    if raw_used is None:
        return f"{gib:.1f} GiB" if total >= 1024.0 ** 3 else f"{gib:.2f}".rstrip("0").rstrip(".") + " GiB"
    used = _number(raw_used)
    if used < 0 or used > total:
        return f"{gib:.1f} GiB"
    return f"{used / 1024.0 / 1024.0:.1f} / {gib:.1f} GiB ({int(used / total * 100):.0f}%)"


def _format_uptime(raw: str) -> str:
    try:
        seconds = int(raw.strip(), 10)
    except (ValueError, AttributeError):
        return ""
    if seconds < 0 or seconds > 36500 * 86400:
        return ""
    days, rest = divmod(seconds, 86400)
    hours, rest = divmod(rest, 3600)
    minutes, secs = divmod(rest, 60)
    clock = f"{hours:02}:{minutes:02}:{secs:02}"
    return f"{days}d {clock}" if days > 0 else clock


def _parse_probe(output: str) -> dict[str, str]:
    values: dict[str, str] = {}
    for raw_line in (output or "").splitlines():
        line = raw_line.strip()
        if "=" not in line:
            continue
        key, raw_value = line.split("=", 1)
        if not key or len(key) > 32:
            continue
        if not all(char.isascii() and (char.isalnum() or char == "_") for char in key):
            continue
        normalized = key.lower()
        if normalized not in _ALLOWED:
            continue
        values[normalized] = _scalar(raw_value, 1024)
    if values.get("probe") != "ok":
        raise DeviceInfoError(502, "DEVICE_INFO_INCOMPLETE", "设备没有返回完整的只读信息，请稍后重试。")
    if not values.get("kernel", "").strip() or not values.get("arch", "").strip():
        raise DeviceInfoError(502, "DEVICE_INFO_INCOMPLETE", "设备没有返回足够的系统信息，请稍后重试。")
    return values


def _build_report(values: dict[str, str], transport: str, endpoint: str, kind: str,
                  warnings: list[str], collected_at: str | None = None) -> dict[str, Any]:
    sections: list[dict[str, Any]] = []

    def add_section(section_id: str, items: list[tuple[str, str]]) -> None:
        cleaned = [{"id": key, "value": _scalar(value, 320)} for key, value in items if _scalar(value, 320)]
        if cleaned:
            sections.append({"id": section_id, "items": cleaned})

    add_section("identity", [
        ("model", _board_text(values.get("model", ""))),
        ("board", _board_text(values.get("board", ""))),
    ])
    add_section("system", [
        ("os", _scalar(values.get("os", ""), 160)),
        ("kernel", _scalar(values.get("kernel", ""), 96)),
        ("arch", _scalar(values.get("arch", ""), 32)),
        ("l4t", _scalar(values.get("l4t", ""), 96)),
        ("hostname", _scalar(values.get("hostname", ""), 128)),
        ("uptime", _format_uptime(values.get("uptime_sec", ""))),
    ])
    add_section("hardware", [
        ("cpu", _format_cpu(values.get("cpu_cores", ""), values.get("cpu_model", ""))),
        ("memory", _format_bytes_from_kb(values.get("mem_kb", ""))),
        ("storage", _format_bytes_from_kb(values.get("disk_total_kb", ""), values.get("disk_used_kb", ""))),
    ])
    add_section("network", [("ip", _scalar(values.get("ip", ""), 64))])
    add_section("connection", [("transport", transport), ("endpoint", endpoint)])
    if not sections:
        raise DeviceInfoError(502, "DEVICE_INFO_INCOMPLETE", "设备没有返回可展示的信息，请稍后重试。")
    stamp = collected_at or _datetime.datetime.now().astimezone().isoformat(timespec="milliseconds")
    return {"collectedAt": stamp, "transport": transport, "kind": kind,
            "sections": sections, "warnings": list(warnings)}


class DeviceInfoService:
    """Bounded, read-only collector; it never changes device state or installs anything."""

    def __init__(self, adb_vnc: Any, provisioner: Any = None, log: Callable[[str], None] | None = None):
        self.adb_vnc = adb_vnc
        self.provisioner = provisioner
        self.log = log or (lambda _message: None)
        self._fallback_keys: dict[str, str] = {}

    def _known_fingerprint(self, host: str) -> str | None:
        keys = getattr(self.provisioner, "host_keys", None)
        if isinstance(keys, dict):
            value = keys.get(host)
            return str(value) if value else None
        return self._fallback_keys.get(host)

    def _accept_fingerprint(self, host: str, fingerprint: str) -> None:
        if not fingerprint:
            return
        known = self._known_fingerprint(host)
        if known:
            if not hmac.compare_digest(known, fingerprint):
                raise self._host_key_changed()
            return
        pin = getattr(self.provisioner, "_pin", None)
        if callable(pin):
            pin(host, fingerprint)
        else:
            self._fallback_keys[host] = fingerprint

    @staticmethod
    def _host_key_changed() -> DeviceInfoError:
        return DeviceInfoError(409, "DEVICE_INFO_HOST_KEY_CHANGED",
                               "设备 SSH 主机密钥发生变化，已拒绝读取设备信息。请先核实设备身份。")

    def collect(self, record: dict[str, Any], password: str | None) -> dict[str, Any]:
        kind = str(record.get("kind") or "rdp")
        if kind == "adb-vnc":
            return self._read_adb(str(record["host"]), kind, [])
        ssh_failure: str | None = None
        username = str(record.get("username") or "").strip()
        if not username or not password:
            ssh_failure = "SSH_CREDENTIALS_MISSING"
        else:
            try:
                raw = self._run_ssh_probe(str(record["host"]), username, password)
                endpoint = f"{username}@{record['host']}:{_SSH_PORT}"
                return _build_report(_parse_probe(raw), "SSH", endpoint, kind, [])
            except DeviceInfoError as exc:
                if exc.code == "DEVICE_INFO_HOST_KEY_CHANGED":
                    raise
                ssh_failure = exc.code
                self.log(f"DEVICE_INFO ssh failed kind={kind} code={exc.code}")
            except Exception as exc:
                ssh_failure = "SSH_READ_FAILED"
                self.log(f"DEVICE_INFO ssh failed kind={kind} type={type(exc).__name__}")
        host = str(record["host"])
        adb_serial = host if ":" in host else host + ":5555"
        try:
            return self._read_adb(adb_serial, kind, [ssh_failure or "SSH_READ_FAILED"])
        except DeviceInfoError as exc:
            self.log(f"DEVICE_INFO adb fallback failed kind={kind} code={exc.code}")
        raise DeviceInfoError(502, "DEVICE_INFO_UNAVAILABLE",
                              "无法读取设备信息。此连接没有可用的已保存密码，且未能通过同一地址的 ADB 读取；请检查连接信息后重试。"
                              if ssh_failure == "SSH_CREDENTIALS_MISSING" else
                              "无法读取设备信息，请确认设备在线、用户名和密码正确后重试。")

    def _read_adb(self, serial: str, kind: str, warnings: list[str]) -> dict[str, Any]:
        encoded = base64.b64encode(PROBE_SCRIPT.encode("utf-8")).decode("ascii")
        command = f"printf '%s' '{encoded}' | base64 -d | sh"
        runner = getattr(self.adb_vnc, "_discovery_execute", None)
        if not callable(runner):
            raise DeviceInfoError(502, "DEVICE_INFO_ADB_FAILED", "无法通过 ADB 读取设备信息，请确认设备在线且 ADB 已授权后重试。")
        try:
            result = runner(["-s", serial, "shell", command], 25.0, "读取设备信息")
        except Exception as exc:
            raise DeviceInfoError(502, "DEVICE_INFO_ADB_FAILED", "无法通过 ADB 读取设备信息，请确认设备在线且 ADB 已授权后重试。", exc) from exc
        if getattr(result, "exitcode", 1) != 0:
            raise DeviceInfoError(502, "DEVICE_INFO_ADB_FAILED", "设备未接受只读信息查询，请确认设备在线且 ADB 已授权后重试。")
        return _build_report(_parse_probe(str(getattr(result, "stdout", "") or "")), "ADB", serial, kind, warnings)

    def _run_ssh_probe(self, host: str, username: str, password: str) -> str:
        if any(char in password for char in "\r\n\0"):
            raise DeviceInfoError(502, "DEVICE_INFO_SSH_FAILED", "无法通过 SSH 读取设备信息，请确认设备在线、用户名和密码正确后重试。")
        try:
            import paramiko
        except ImportError as exc:
            raise DeviceInfoError(503, "DEVICE_INFO_SSH_UNAVAILABLE", "当前客户端缺少 SSH 组件，无法读取设备信息。", exc) from exc
        service = self

        class _Policy(paramiko.MissingHostKeyPolicy):
            def missing_host_key(self, _client: Any, _hostname: str, key: Any) -> None:
                fingerprint = "SHA256:" + base64.b64encode(hashlib.sha256(key.asbytes()).digest()).decode("ascii").rstrip("=")
                known = service._known_fingerprint(host)
                if known is not None and not hmac.compare_digest(str(known), fingerprint):
                    raise service._host_key_changed()
                policy.fingerprint = fingerprint

        policy = _Policy()
        client = paramiko.SSHClient()
        client.set_missing_host_key_policy(policy)
        try:
            try:
                client.connect(hostname=host, port=_SSH_PORT, username=username, password=password,
                               timeout=10, banner_timeout=10, auth_timeout=10, look_for_keys=False, allow_agent=False)
            except DeviceInfoError:
                raise
            except (socket.timeout, TimeoutError) as exc:
                raise DeviceInfoError(502, "SSH_TIMEOUT", "SSH 只读查询超时，以下信息通过同一地址的 ADB 只读获取。", exc) from exc
            except Exception as exc:
                if "HostKey" in type(exc).__name__ or "BadHostKey" in type(exc).__name__:
                    raise self._host_key_changed() from exc
                raise DeviceInfoError(502, "DEVICE_INFO_SSH_FAILED", "无法通过 SSH 读取设备信息，请确认设备在线、用户名和密码正确后重试。", exc) from exc
            transport = client.get_transport()
            if transport is None:
                raise DeviceInfoError(502, "DEVICE_INFO_SSH_FAILED", "无法通过 SSH 读取设备信息，请确认设备在线、用户名和密码正确后重试。")
            key = transport.get_remote_server_key()
            fingerprint = "SHA256:" + base64.b64encode(hashlib.sha256(key.asbytes()).digest()).decode("ascii").rstrip("=")
            known = self._known_fingerprint(host)
            if known is not None and not hmac.compare_digest(str(known), fingerprint):
                raise self._host_key_changed()
            if not known:
                self._accept_fingerprint(host, fingerprint or policy.fingerprint)
            encoded = base64.b64encode(PROBE_SCRIPT.encode("utf-8")).decode("ascii")
            _stdin, stdout, _stderr = client.exec_command(f"printf '%s' '{encoded}' | base64 -d | sh", timeout=25)
            stdout.channel.settimeout(25)
            output = stdout.read().decode("utf-8", "replace")
            code = stdout.channel.recv_exit_status()
            if code != 0:
                raise DeviceInfoError(502, "DEVICE_INFO_SSH_FAILED", "SSH 已连接，但设备没有完成只读信息查询，请稍后重试。")
            return output
        except DeviceInfoError:
            raise
        except (socket.timeout, TimeoutError) as exc:
            raise DeviceInfoError(502, "SSH_TIMEOUT", "SSH 只读查询超时，以下信息通过同一地址的 ADB 只读获取。", exc) from exc
        except Exception as exc:
            raise DeviceInfoError(502, "DEVICE_INFO_SSH_FAILED", "无法通过 SSH 读取设备信息，请确认设备在线、用户名和密码正确后重试。", exc) from exc
        finally:
            try:
                client.close()
            except Exception:
                pass
