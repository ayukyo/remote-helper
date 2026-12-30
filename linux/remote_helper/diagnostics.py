"""Bounded, read-only connection diagnostics with sanitized local history.

Reports use the same public contract as the Windows client. Attempts contain only
an outcome, fixed tokens, timestamps, and duration; no endpoint or credential is
ever persisted or exported.
"""

from __future__ import annotations

import copy
import ipaddress
import json
import os
import re
import threading
import time
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable

RDP_KIND = "rdp"
ADB_VNC_KIND = "adb-vnc"
_SAFE_TOKEN = re.compile(r"^[A-Z0-9_]{1,48}$")
_SAFE_STAGE = re.compile(r"^[a-z][a-z0-9_-]{0,31}$")
_SAFE_VERSION = re.compile(r"^[0-9A-Za-z.+_-]{1,40}$")


class ConnectionDiagnostics:
    def __init__(self, data_dir: Any, tcp_probe: Callable[[str, int], bool],
                 adb_probe: Callable[[dict[str, Any]], str] | None = None, *,
                 now: Callable[[], int] | None = None, log: Callable[[str], None] | None = None,
                 probe_timeout: float = 2.8):
        self._directory = Path(data_dir) / "diagnostics"
        self._file = Path(data_dir) / "diagnostics.json"
        self._tcp_probe = tcp_probe
        self._adb_probe = adb_probe
        self._now = now or (lambda: int(time.time() * 1000))
        self._log = log
        self._probe_timeout = probe_timeout
        self._gate = threading.RLock()
        self._history: dict[str, list[dict[str, Any]]] = {}
        self._load()

    def _load(self) -> None:
        if not self._file.exists():
            return
        try:
            saved = json.loads(self._file.read_text(encoding="utf-8"))
            records = saved.get("records") if isinstance(saved, dict) else None
            if not isinstance(records, dict):
                return
            for key, entries in records.items():
                if isinstance(key, str) and key.strip() and isinstance(entries, list):
                    self._history[key] = [_safe_attempt(entry) for entry in entries[:10]
                                           if isinstance(entry, dict)]
        except (OSError, ValueError, TypeError):
            # A damaged convenience file must not prevent the application starting.
            self._history.clear()

    def record_attempt(self, record_id: str, success: bool, code: str | None = None,
                       stage: str | None = None, duration_ms: int = 0, mode: str = "direct") -> None:
        if not isinstance(record_id, str) or not record_id.strip():
            return
        try:
            elapsed = int(duration_ms)
        except (TypeError, ValueError, OverflowError):
            elapsed = 0
        entry = _safe_attempt({
            "at": max(0, int(self._now())), "outcome": "success" if success else "failure",
            "mode": mode, "code": "" if success else _safe(code, "CONNECT_FAILED"),
            "stage": stage or "", "durationMs": max(0, elapsed),
        })
        with self._gate:
            entries = self._history.setdefault(record_id, [])
            entries.insert(0, entry)
            del entries[10:]
            self._save_locked()

    def history(self, record_id: str) -> list[dict[str, Any]]:
        with self._gate:
            return copy.deepcopy(self._history.get(record_id, []))

    def diagnose(self, record: dict[str, Any]) -> dict[str, Any]:
        checks: list[dict[str, str]] = []
        if self._adb_probe is not None and record.get("kind", RDP_KIND) == ADB_VNC_KIND:
            status = "warn"
            try:
                state = str(self._adb_probe(record) or "").strip().lower()
                status = "ok" if state in ("device", "online") else (
                    "error" if state in ("offline", "unauthorized", "no devices") else "warn")
            except Exception:
                status = "warn"
            checks.append({"id": "adb-device", "status": status})
        else:
            checks.append({"id": "credentials", "status": "ok" if record.get("secret") else "warn"})
            checks.append({"id": "auto-prepare", "status": "ok" if record.get("autoPrepare") else "info"})
            rdp_open, ssh_open = self._probe_ports(str(record.get("host", "")), int(record.get("port", 3389)))
            checks.append({"id": "rdp-tcp", "status": "ok" if rdp_open is True else "error" if rdp_open is False else "warn"})
            ssh_required = bool(record.get("autoPrepare"))
            checks.append({"id": "ssh-tcp", "status": "ok" if ssh_open is True else "error" if ssh_open is False and ssh_required else "warn"})
        summary = "error" if any(c["status"] == "error" for c in checks) else (
            "warning" if any(c["status"] == "warn" for c in checks) else "ok")
        return {"recordId": str(record.get("id", "")), "generatedAt": max(0, int(self._now())),
                "kind": str(record.get("kind", RDP_KIND)), "summary": summary, "checks": checks,
                "history": self.history(str(record.get("id", "")))}

    def _probe_ports(self, host: str, rdp_port: int) -> tuple[bool | None, bool | None]:
        endpoints = list(dict.fromkeys([(host, rdp_port), (host, 22)]))
        results: dict[tuple[str, int], bool | None] = {}
        def run(endpoint: tuple[str, int]) -> None:
            try:
                port = endpoint[1]
                if not 0 < port <= 65535:
                    results[endpoint] = False
                    return
                results[endpoint] = bool(self._tcp_probe(*endpoint))
            except Exception:
                results[endpoint] = None
        threads: list[threading.Thread] = []
        for endpoint in endpoints:
            thread = threading.Thread(target=run, args=(endpoint,), name="rh-diagnose", daemon=True)
            thread.start()
            threads.append(thread)
        deadline = time.monotonic() + self._probe_timeout
        for thread in threads:
            thread.join(timeout=max(0.0, deadline - time.monotonic()))
        # A probe still waiting on an unresponsive socket has no result yet; report
        # that check as indeterminate without extending the page request delay.
        return results.get((host, rdp_port)), results.get((host, 22))

    def export(self, record: dict[str, Any], report: dict[str, Any], version: str) -> dict[str, Any]:
        kind = RDP_KIND if record.get("kind", RDP_KIND) != ADB_VNC_KIND else ADB_VNC_KIND
        generated = datetime.fromtimestamp(max(0, int(report.get("generatedAt", 0))) / 1000, timezone.utc)
        lines = ["# Remote Helper 连接诊断报告（脱敏）", "",
                 "- 生成时间（UTC）：" + generated.strftime("%Y-%m-%d %H:%M:%S"),
                 "- 客户端版本：" + (version if isinstance(version, str) and _SAFE_VERSION.fullmatch(version) else "unknown"),
                 "- 连接类型：" + ("RK USB ADB · VNC" if kind == ADB_VNC_KIND else "Linux 远程桌面（FreeRDP）"),
                 "- 设备别名：" + _mask_label(record.get("alias")),
                 "- 目标：" + _mask_host(record.get("host")) + ":" + str(int(record.get("port", 3389))),
                 "- 用户名：" + _mask_label(record.get("username")),
                 "- 综合结论：" + _summary_label(report.get("summary")), "", "## 检查项"]
        for check in report.get("checks", []):
            lines.append("- [" + _summary_label(check.get("status")) + "] " + _check_label(check.get("id")))
        lines += ["", "## 最近连接（最多 10 条，最新在前）"]
        history = report.get("history", [])
        if not history:
            lines.append("- 暂无记录")
        for raw in history[:10]:
            item = _safe_attempt(raw)
            when = datetime.fromtimestamp(item["at"] / 1000, timezone.utc)
            outcome = "成功" if item["outcome"] == "success" else "失败"
            mode = {"prepare": "自动准备", "adb": "ADB"}.get(item["mode"], "直接连接")
            code = " · " + item["code"] if item["code"] else ""
            stage = " · " + item["stage"] if item["stage"] else ""
            lines.append("- " + when.strftime("%Y-%m-%d %H:%M:%S") + " UTC · " + outcome + " · " + mode +
                         code + stage + " · " + str(item["durationMs"]) + " ms")
        lines += ["", "> 仅包含状态、固定错误码与耗时。不包含密码、凭据密文、私钥、令牌、完整地址或用户名。", ""]
        content = "\n".join(lines)
        self._directory.mkdir(parents=True, exist_ok=True, mode=0o700)
        name = "diagnostic-" + time.strftime("%Y%m%d-%H%M%S") + "-" + os.urandom(3).hex() + ".md"
        path = self._directory / name
        fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_NOFOLLOW", 0), 0o600)
        with os.fdopen(fd, "w", encoding="utf-8", newline="\n") as stream:
            stream.write(content)
        return {"path": str(path), "text": content}

    def _save_locked(self) -> None:
        temporary = self._file.with_name(self._file.name + "." + os.urandom(4).hex() + ".tmp")
        try:
            self._file.parent.mkdir(parents=True, exist_ok=True)
            fd = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_NOFOLLOW", 0), 0o600)
            with os.fdopen(fd, "w", encoding="utf-8") as stream:
                json.dump({"version": 1, "records": self._history}, stream, ensure_ascii=False, separators=(",", ":"))
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(temporary, self._file)
        except OSError as exc:
            if self._log is not None:
                self._log("DIAGNOSTIC history save failed type=" + type(exc).__name__)
        finally:
            try:
                temporary.unlink()
            except OSError:
                pass


def _safe(value: Any, fallback: str) -> str:
    return str(value) if value is not None and isinstance(value, str) and _SAFE_TOKEN.fullmatch(value) else fallback


def _safe_stage(value: Any) -> str:
    normalized = str(value or "").lower()
    return normalized if _SAFE_STAGE.fullmatch(normalized) else ""


def _safe_attempt(raw: dict[str, Any]) -> dict[str, Any]:
    try:
        at = max(0, int(raw.get("at", 0)))
    except (TypeError, ValueError, OverflowError):
        at = 0
    try:
        duration = max(0, int(raw.get("durationMs", 0)))
    except (TypeError, ValueError, OverflowError):
        duration = 0
    return {"at": at, "outcome": "success" if raw.get("outcome") == "success" else "failure",
            "mode": raw.get("mode") if raw.get("mode") in ("prepare", "adb", "direct") else "direct",
            "code": _safe(raw.get("code"), ""), "stage": _safe_stage(raw.get("stage")), "durationMs": duration}


def _check_label(identifier: Any) -> str:
    return {"credentials": "已保存登录凭据", "auto-prepare": "自动准备远程桌面已启用",
            "rdp-tcp": "远程桌面 TCP 端口可达", "ssh-tcp": "SSH 22/TCP 可达",
            "adb-device": "USB ADB 设备就绪"}.get(identifier, "未知检查项")


def _summary_label(status: Any) -> str:
    return {"ok": "正常", "warning": "需关注", "warn": "需关注", "error": "异常"}.get(status, "信息")


def _mask_label(value: Any) -> str:
    clean = "".join(ch for ch in str(value or "") if ch.isprintable())
    return clean[:1] + "***" if clean else "（未设置）"


def _mask_host(value: Any) -> str:
    clean = str(value or "").strip().strip("[]")
    try:
        address = ipaddress.ip_address(clean)
        if isinstance(address, ipaddress.IPv4Address):
            octets = str(address).split(".")
            return ".".join(octets[:3] + ["*"])
        groups = address.exploded.split(":")
        return groups[0] + ":" + groups[1] + "::***"
    except ValueError:
        return clean[:1] + "***" if clean else "（未设置）"
