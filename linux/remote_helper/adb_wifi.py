"""通过 USB ADB 管理 RK 已有的 Wi-Fi STA；不创建热点或修改 SSH 服务。"""
from __future__ import annotations

import hashlib
import ipaddress
import re
import socket
import subprocess
import time
from typing import Any, Callable


class AdbWifiError(Exception):
    def __init__(self, status: int, code: str, message: str):
        super().__init__(message)
        self.status, self.code = status, code


class AdbWifiTransport:
    """仅向内置 adb 传参，可选 stdin 供 PSK 写入；不记录 stdout/stderr。"""
    def __init__(self, adb_path: str):
        self.adb_path = adb_path

    def run(self, serial: str, args: list[str], input_text: str | None = None, timeout: float = 10.0) -> tuple[int, str, str]:
        try:
            proc = subprocess.run(
                [self.adb_path, "-s", serial, *args],
                input=input_text.encode("utf-8") if input_text is not None else None,
                stdin=subprocess.DEVNULL if input_text is None else None,
                stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=timeout, check=False)
        except subprocess.TimeoutExpired as exc:
            raise AdbWifiError(504, "WIFI_TIMEOUT", "设备响应超时，请稍后重试。") from exc
        except OSError as exc:
            raise AdbWifiError(502, "WIFI_ADB_UNAVAILABLE", "无法启动 ADB 工具，请检查 USB 连接后重试。") from exc
        return proc.returncode, proc.stdout.decode("utf-8", "replace"), proc.stderr.decode("utf-8", "replace")


def parse_managed_interface(output: str) -> str | None:
    names: list[str] = []
    current: str | None = None
    for raw in output.split("\n"):
        line = raw.strip()
        if line.startswith("Interface "):
            current = line[len("Interface "):].strip()
        elif line == "type managed" and current is not None:
            if re.fullmatch(r"[A-Za-z0-9_.:-]{1,32}", current) and current not in names:
                names.append(current)
            current = None
        elif line.startswith("type "):
            current = None
    if len(names) == 1:
        return names[0]
    return "wlan0" if "wlan0" in names else None


def parse_status(output: str) -> tuple[str, str]:
    state, ssid = "", ""
    for raw in output.split("\n"):
        line = raw.rstrip("\r")
        if line.startswith("wpa_state="):
            state = line[len("wpa_state="):].strip()
        elif line.startswith("ssid="):
            ssid = line[len("ssid="):]
    return state, ssid


def parse_saved_networks(output: str) -> list[dict[str, Any]]:
    result = []
    for raw in output.split("\n"):
        line = raw.rstrip("\r")
        if line.lower().startswith("network id"):
            continue
        parts = line.split("\t")
        if len(parts) < 4 or not parts[0].strip().isdigit():
            continue
        ssid = parts[1]
        if not ssid:
            continue
        result.append({"id": int(parts[0].strip()), "ssid": ssid, "disabled": "[DISABLED]" in parts[-1]})
    return result


_BSSID = re.compile(r"^[0-9A-Fa-f]{2}(:[0-9A-Fa-f]{2}){5}$")


def classify_security(flags: str) -> tuple[str, bool]:
    upper = flags.upper()
    psk = "WPA2-PSK" in upper or "WPA-PSK" in upper
    if "802.1X" in upper or "WPA-EAP" in upper or "WPA2-EAP" in upper:
        return "企业网络", False
    if "WEP" in upper:
        return "WEP", False
    if "SAE" in upper:
        return ("WPA2/WPA3", True) if psk else ("WPA3", False)
    if "WPA2-PSK" in upper:
        return "WPA2", True
    if "WPA-PSK" in upper:
        return "WPA", True
    return "开放网络", False


def parse_scan_results(output: str) -> list[dict[str, Any]]:
    result = []
    for raw in output.split("\n"):
        line = raw.rstrip("\r")
        if not line or line.lower().startswith("bssid /") or line.lower().startswith("selected interface"):
            continue
        parts = line.split("\t", 4) if "\t" in line else re.split(r"\s+", line, maxsplit=4)
        if len(parts) < 5 or not _BSSID.fullmatch(parts[0].strip()):
            continue
        try:
            dbm = int(parts[2].strip())
        except ValueError:
            continue
        if not parts[1].strip().isdigit():
            continue
        ssid = parts[4]
        if not ssid or any(ch in ssid for ch in ("\0", "\r", "\n")):
            continue
        security, supported = classify_security(parts[3])
        result.append({"ssid": ssid, "dbm": dbm, "flags": parts[3], "security": security, "supported": supported})
    return result


def parse_ipv4(output: str) -> str:
    for match in re.finditer(r"\binet\s+(\d{1,3}(?:\.\d{1,3}){3})/", output):
        try:
            address = ipaddress.ip_address(match.group(1))
        except ValueError:
            continue
        if address.version == 4:
            return str(address)
    return ""


def is_ssh_listening(exit_code: int, output: str) -> bool:
    if exit_code != 0:
        return False
    for raw in output.split("\n"):
        line = raw.strip()
        if not line or line.lower().startswith("sl"):
            continue
        fields = line.split()
        if len(fields) < 4 or fields[3].upper() != "0A":
            continue
        if fields[1].rsplit(":", 1)[-1].upper() == "0016":
            return True
    return False


def validate_ssid(ssid: str) -> None:
    raw = ssid.encode("utf-8")
    if not ssid or len(raw) > 32 or any(ord(ch) < 32 or ord(ch) == 127 for ch in ssid):
        raise AdbWifiError(400, "WIFI_INVALID_SSID", "Wi‑Fi 名称无效，请重新扫描后选择网络。")


def validate_passphrase(password: str) -> None:
    if not 8 <= len(password) <= 63 or any(not 32 <= ord(ch) <= 126 for ch in password):
        raise AdbWifiError(400, "WIFI_PASSWORD_INVALID", "Wi‑Fi 密码需为 8–63 位英文字符、数字或常用符号。")


def derive_psk_hex(password: str, ssid: str) -> str:
    validate_passphrase(password)
    return hashlib.pbkdf2_hmac("sha1", password.encode("ascii"), ssid.encode("utf-8"), 4096, 32).hex()


def _wpa_ok(output: str) -> bool:
    return any(line.strip() == "OK" for line in output.split("\n"))


class AdbWifi:
    """执行与 Windows 客户端相同的只读探测、关联、保存、DHCP 和失败回滚。"""
    def __init__(self, adb_path: str | None = None, log: Callable[[str], None] | None = None,
                 transport: Any = None, connector: Any = None,
                 probe: Callable[[str, int], bool] | None = None,
                 connect_timeout: float = 18.0, dhcp_timeout: float = 20.0, poll_interval: float = 0.45):
        self.transport = transport
        self.adb_path = adb_path
        self.connector = connector
        self.log = log or (lambda _message: None)
        self.probe_port = probe or self._tcp_open
        self.connect_timeout, self.dhcp_timeout, self.poll_interval = connect_timeout, dhcp_timeout, poll_interval

    @staticmethod
    def _tcp_open(host: str, port: int) -> bool:
        try:
            with socket.create_connection((host, port), timeout=0.8):
                return True
        except OSError:
            return False

    def _run(self, serial: str, args: list[str], input_text: str | None = None, timeout: float = 10.0) -> tuple[int, str, str]:
        try:
            if self.transport is None:
                path = self.adb_path or self.connector._resolve_adb()
                if not path:
                    raise AdbWifiError(500, "ADB_UNAVAILABLE", "内置 ADB 工具缺失或不可执行，请重新安装 Remote Helper 的 Linux 包。")
                self.transport = AdbWifiTransport(path)
            code, stdout, stderr = self.transport.run(serial, args, input_text, timeout)
        except AdbWifiError:
            raise
        except Exception as exc:
            raise AdbWifiError(502, "WIFI_ADB_UNAVAILABLE", "无法启动 ADB 工具，请检查 USB 连接后重试。") from exc
        return code, stdout, stderr

    def _required(self, serial: str, args: list[str]) -> tuple[int, str, str]:
        result = self._run(serial, args)
        if result[0] != 0:
            raise AdbWifiError(502, "WIFI_ADB_UNAVAILABLE", "无法通过 ADB 读取设备状态，请检查 USB 连接后重试。")
        return result

    def _wpa(self, serial: str, iface: str, *args: str, timeout: float = 10.0) -> str:
        code, stdout, _stderr = self._run(serial, ["shell", "wpa_cli", "-i", iface, *args], timeout=timeout)
        if code != 0:
            raise AdbWifiError(502, "WIFI_FAILED", "设备未能完成 Wi‑Fi 操作，请稍后重试。")
        return stdout

    def _wpa_ok(self, serial: str, iface: str, *args: str) -> bool:
        try:
            return _wpa_ok(self._wpa(serial, iface, *args))
        except AdbWifiError:
            return False

    def _require_wpa_ok(self, serial: str, iface: str, *args: str) -> None:
        if not self._wpa_ok(serial, iface, *args):
            raise AdbWifiError(502, "WIFI_FAILED", "设备拒绝了 Wi‑Fi 配置，请确认无线管理服务正常后重试。")

    def _read_managed_interface(self, serial: str) -> str:
        code, stdout, _stderr = self._run(serial, ["shell", "iw", "dev"], timeout=8.0)
        if code != 0:
            raise AdbWifiError(502, "WIFI_ADB_UNAVAILABLE", "无法通过 ADB 读取无线网络，请检查 USB 连接后重试。")
        iface = parse_managed_interface(stdout)
        if iface is None:
            raise AdbWifiError(409, "WIFI_UNSUPPORTED", "当前设备没有可管理的 Wi‑Fi STA 接口，或暂时不支持通过本工具配置。")
        code, ping, _stderr = self._run(serial, ["shell", "wpa_cli", "-i", iface, "ping"], timeout=8.0)
        if code != 0 or "PONG" not in ping:
            raise AdbWifiError(409, "WIFI_UNSUPPORTED", "当前设备的 Wi‑Fi 管理服务不可用，暂时无法通过本工具配置。")
        return iface

    def _read_status(self, serial: str, iface: str) -> tuple[str, str]:
        state, ssid = parse_status(self._wpa(serial, iface, "status"))
        if not state:
            raise AdbWifiError(409, "WIFI_UNSUPPORTED", "无法读取当前 Wi‑Fi 状态，请稍后重试。")
        return state, ssid

    def _saved(self, serial: str, iface: str) -> list[dict[str, Any]]:
        return parse_saved_networks(self._wpa(serial, iface, "list_networks"))

    def _scan(self, serial: str, iface: str) -> list[dict[str, Any]]:
        code, initial, _stderr = self._run(serial, ["shell", "wpa_cli", "-i", iface, "scan"], timeout=10.0)
        if code != 0 or "FAIL" in initial:
            if "FAIL-BUSY" not in initial:
                raise AdbWifiError(502, "WIFI_SCAN_FAILED", "无法扫描附近的 Wi‑Fi，请稍后重试。")
        started = time.monotonic()
        while True:
            code, stdout, _stderr = self._run(serial, ["shell", "wpa_cli", "-i", iface, "scan_results"], timeout=10.0)
            rows = parse_scan_results(stdout) if code == 0 else []
            if rows:
                return rows
            if time.monotonic() - started >= 6.5:
                raise AdbWifiError(502, "WIFI_SCAN_FAILED", "没有扫描到 Wi‑Fi，请移近路由器后重试。")
            if self.poll_interval > 0:
                time.sleep(self.poll_interval)

    def _ipv4(self, serial: str, iface: str) -> str:
        code, stdout, _stderr = self._run(serial, ["shell", "ip", "-4", "-o", "addr", "show", "dev", iface], timeout=8.0)
        return parse_ipv4(stdout) if code == 0 else ""

    def _snapshot(self, serial: str, iface: str, state: str, ssid: str, saved: list[dict[str, Any]],
                  scan: list[dict[str, Any]], changed: bool) -> dict[str, Any]:
        ipv4 = self._ipv4(serial, iface)
        code, tcp, _stderr = self._required(serial, ["shell", "cat", "/proc/net/tcp", "/proc/net/tcp6"])
        listening = is_ssh_listening(code, tcp)
        reachable = bool(listening and ipv4 and self.probe_port(ipv4, 22))
        lookup: dict[str, dict[str, Any]] = {}
        for item in saved:
            old = lookup.get(item["ssid"])
            if old is None or (old["disabled"] and not item["disabled"]):
                lookup[item["ssid"]] = item
        best: dict[str, dict[str, Any]] = {}
        for row in scan:
            if row["ssid"] not in best or row["dbm"] > best[row["ssid"]]["dbm"]:
                best[row["ssid"]] = row
        networks = []
        for row in best.values():
            networks.append({
                "ssid": row["ssid"], "dbm": row["dbm"], "signal": max(0, min(100, 2 * (row["dbm"] + 100))),
                "security": row["security"], "supported": row["supported"],
                "saved": row["ssid"] in lookup, "connected": state == "COMPLETED" and ssid == row["ssid"],
            })
        networks.sort(key=lambda item: (not item["supported"], not item["connected"], -item["dbm"]))
        return {"ok": True, "changed": changed, "iface": iface, "state": state,
                "ssid": ssid if state == "COMPLETED" else "", "ipv4": ipv4,
                "sshListening": listening, "sshReachable": reachable, "networks": networks}

    def probe(self, serial: str) -> dict[str, Any]:
        iface = self._read_managed_interface(serial)
        state, ssid = self._read_status(serial, iface)
        saved = self._saved(serial, iface)
        scan = self._scan(serial, iface)
        return self._snapshot(serial, iface, state, ssid, saved, scan, False)

    def connect(self, serial: str, ssid: str, password: str) -> dict[str, Any]:
        validate_ssid(ssid)
        iface = self._read_managed_interface(serial)
        before_state, before_ssid = self._read_status(serial, iface)
        saved = self._saved(serial, iface)
        matches = sorted((item for item in saved if item["ssid"] == ssid), key=lambda item: item["disabled"])
        existing = matches[0] if matches else None
        previous_ssid = before_ssid if before_state == "COMPLETED" else ""
        if existing is not None and password:
            raise AdbWifiError(400, "WIFI_PROFILE_EXISTS", "该 Wi‑Fi 已保存。如需更换密码，请先在设备上忘记该网络，再重新扫描连接。")
        if existing is None:
            if not password:
                raise AdbWifiError(400, "WIFI_PASSWORD_REQUIRED", "请输入 8–63 位 Wi‑Fi 密码。")
            validate_passphrase(password)
            row = next((item for item in self._scan(serial, iface) if item["ssid"] == ssid), None)
            if row is None:
                raise AdbWifiError(400, "WIFI_INVALID_NETWORK", "没有找到该 Wi‑Fi，请重新扫描后再试。")
            if not row["supported"]:
                raise AdbWifiError(409, "WIFI_UNSUPPORTED_SECURITY", "当前仅支持 WPA/WPA2 个人网络，请选择其他网络或调整路由器加密方式。")
        if before_state == "COMPLETED" and before_ssid == ssid:
            if self._ipv4(serial, iface):
                return self._snapshot(serial, iface, before_state, before_ssid, saved, [], False)
            raise AdbWifiError(502, "WIFI_DHCP_FAILED", "已关联该 Wi‑Fi，但尚未获取到 IP 地址。请检查路由器 DHCP 后重试。")
        added_id: int | None = None
        target_id: int | None = None
        mutated = False
        dhcp_started = False
        was_disabled = False
        try:
            if existing is None:
                target_id = self._add_network(serial, iface, ssid, password)
                added_id = target_id
            else:
                target_id = existing["id"]
                was_disabled = existing["disabled"]
            mutated = True
            self._require_wpa_ok(serial, iface, "enable_network", str(target_id))
            self._require_wpa_ok(serial, iface, "select_network", str(target_id))
            self._wait_connected(serial, iface, ssid)
            self._restore_enabled(serial, iface, [item for item in saved if item["id"] != target_id])
            if self.poll_interval > 0:
                time.sleep(self.poll_interval)
            state, current = self._read_status(serial, iface)
            if state != "COMPLETED" or current != ssid:
                raise AdbWifiError(502, "WIFI_FAILED", "无法保持到该 Wi‑Fi 的连接，请确认信号后重试。")
            if added_id is not None or was_disabled:
                if not self._wpa_ok(serial, iface, "save_config"):
                    raise AdbWifiError(500, "WIFI_SAVE_FAILED", "已关联 Wi‑Fi，但无法保存配置。已恢复原网络，请检查设备 Wi‑Fi 配置后重试。")
            # DHCP 从此处开始：即使未拿到地址，失败回滚也必须释放本次尝试。
            dhcp_started = True
            if not self._ensure_dhcp(serial, iface, dhcp_started):
                raise AdbWifiError(502, "WIFI_DHCP_FAILED", "已关联 Wi‑Fi，但未获取到 IP 地址。已恢复原网络，请确认路由器 DHCP 后重试。")
            state, current = self._read_status(serial, iface)
            if state != "COMPLETED" or current != ssid:
                raise AdbWifiError(502, "WIFI_FAILED", "连接未能保持，已恢复原网络。请确认信号后重试。")
            self.log("WIFI connect succeeded interface=%s addedNetwork=%s" % (iface, str(added_id is not None).lower()))
            result = self._snapshot(serial, iface, state, current, saved, [], True)
            result["ssid"] = ssid
            return result
        except AdbWifiError as exc:
            if mutated:
                self._rollback(serial, iface, added_id, target_id, was_disabled, previous_ssid, dhcp_started, saved)
                self.log("WIFI connect rolled back code=%s" % exc.code)
            raise

    def _add_network(self, serial: str, iface: str, ssid: str, password: str) -> int:
        psk = derive_psk_hex(password, ssid)
        output = self._wpa(serial, iface, "add_network")
        lines = [line.strip() for line in output.split("\n") if line.strip()]
        if not lines or not lines[-1].isdigit():
            raise AdbWifiError(502, "WIFI_FAILED", "设备未能创建 Wi‑Fi 配置，请稍后重试。")
        network_id = int(lines[-1])
        try:
            self._require_wpa_ok(serial, iface, "set_network", str(network_id), "ssid", ssid.encode("utf-8").hex().upper())
            self._require_wpa_ok(serial, iface, "set_network", str(network_id), "key_mgmt", "WPA-PSK")
            code, stdout, _stderr = self._run(serial, ["shell", "wpa_cli", "-i", iface],
                                               "set_network %d psk %s\n" % (network_id, psk), 12.0)
            psk = ""
            if code != 0 or not _wpa_ok(stdout):
                raise AdbWifiError(502, "WIFI_FAILED", "设备未能应用 Wi‑Fi 密码，请稍后重试。")
            return network_id
        except AdbWifiError:
            self._wpa_ok(serial, iface, "remove_network", str(network_id))
            raise

    def _wait_connected(self, serial: str, iface: str, ssid: str) -> None:
        started = time.monotonic()
        handshake = False
        while True:
            state, current = self._read_status(serial, iface)
            if state == "COMPLETED":
                if current == ssid:
                    return
                raise AdbWifiError(502, "WIFI_FAILED", "设备连接到了其他 Wi‑Fi，已恢复原网络。请重试。")
            if state in ("4WAY_HANDSHAKE", "GROUP_HANDSHAKE"):
                handshake = True
            if time.monotonic() - started >= self.connect_timeout:
                if handshake and state != "ASSOCIATED":
                    raise AdbWifiError(502, "WIFI_AUTH_FAILED", "无法加入该 Wi‑Fi，请检查密码是否正确后重试。")
                raise AdbWifiError(502, "WIFI_FAILED", "无法连接到该 Wi‑Fi，请确认信号和路由器状态后重试。")
            if self.poll_interval > 0:
                time.sleep(self.poll_interval)

    def _ensure_dhcp(self, serial: str, iface: str, started: bool) -> bool:
        if self._ipv4(serial, iface):
            started = True
            self._run(serial, ["shell", "/sbin/dhcpcd", "-k", iface], timeout=8.0)
            if self._ipv4(serial, iface):
                self._run(serial, ["shell", "ip", "-4", "addr", "flush", "dev", iface], timeout=8.0)
        started = True
        self._run(serial, ["shell", "/sbin/dhcpcd", "-b", "-t", "20", iface], timeout=8.0)
        deadline = time.monotonic() + self.dhcp_timeout
        while True:
            if self._ipv4(serial, iface):
                return True
            if time.monotonic() >= deadline:
                return False
            if self.poll_interval > 0:
                time.sleep(self.poll_interval)

    def _restore_enabled(self, serial: str, iface: str, saved: list[dict[str, Any]]) -> None:
        for item in saved:
            if not item["disabled"]:
                self._require_wpa_ok(serial, iface, "enable_network", str(item["id"]))

    def _rollback(self, serial: str, iface: str, added_id: int | None, target_id: int | None,
                  was_disabled: bool, previous_ssid: str, release_dhcp: bool, saved: list[dict[str, Any]]) -> None:
        try:
            if release_dhcp:
                self._run(serial, ["shell", "/sbin/dhcpcd", "-k", iface], timeout=8.0)
            if added_id is not None:
                self._wpa_ok(serial, iface, "remove_network", str(added_id))
            elif target_id is not None and was_disabled:
                self._wpa_ok(serial, iface, "disable_network", str(target_id))
            self._restore_enabled(serial, iface, [item for item in saved if item["id"] != target_id])
            if added_id is not None or was_disabled:
                self._wpa_ok(serial, iface, "save_config")
            if previous_ssid:
                try:
                    reassociated = self._wpa(serial, iface, "reassociate", timeout=8.0) is not None
                except AdbWifiError:
                    reassociated = False
                if reassociated and release_dhcp:
                    self._run(serial, ["shell", "/sbin/dhcpcd", "-b", "-t", "20", iface], timeout=8.0)
        except AdbWifiError as exc:
            self.log("WIFI rollback incomplete code=" + exc.code)
