"""通过固定 NVIDIA USB SSH 网关管理 Orin 的 Wi‑Fi（NetworkManager）。

传输约束：
* 只连接 192.168.55.1:22，使用连接记录中保存的用户名与密码完成 SSH 密码认证；
  主机密钥仅本次临时接受，不写入记录、不写 known_hosts、不改动已有指纹。
* 所有远端命令都通过同一个 Paramiko 会话执行。只有最后探测无线 IPv4:22 可达性时
  使用一次有界 TCP socket，不建立第二个 SSH 连接。
* 写入只用 `nmcli --ask device wifi connect <SSID>`；Wi‑Fi 口令和 sudo 密码只送入
  远端伪终端（先 `stty -echo`），绝不出现在命令行参数、日志、错误消息或本地临时文件。
* 不删除、不清理任何 NetworkManager profile。连接失败时只尝试把切换前已确认的、
  原本处于 connected 状态的已保存 profile 重新 `connection up`。
  新创建或被更新密码的目标 profile 不会被回滚，因此本模块不声称可无损回滚本次写入。

限制：仅支持 NetworkManager 可见的 WPA/WPA2 个人密码网络（含 WPA2/WPA3 过渡模式）；
开放、WEP、企业（802.1X/EAP）以及仅 WPA3/SAE 网络只展示为 supported=false。
"""
from __future__ import annotations

import ipaddress
import re
import secrets
import shlex
import socket
import threading
import time
from typing import Any, Callable

GATEWAY_HOST = "192.168.55.1"
GATEWAY_PORT = 22
SSH_PORT = 22
_TCP_TIMEOUT = 1.5
_CMD_TIMEOUT = 10.0
_SHELL_CHANNEL_TIMEOUT = 0.25
_SUDO_PROMPT = "RH_SUDO_PROMPT:"
_USB_NETWORK = ipaddress.ip_network("192.168.55.0/24")
_WIFI_TYPES = {"wifi", "802-11-wireless"}
_UUID_RE = re.compile(r"^[0-9a-fA-F-]{1,64}$")
_PROMPT_RE = re.compile(r"(?i)(?:password|passphrase)[^\r\n]*:\s*$")


class OrinWifiError(Exception):
    def __init__(self, status: int, code: str, message: str):
        super().__init__(message)
        self.status = status
        self.code = code
        self.message = message


def split_terse(line: str) -> list[str]:
    """Split one `nmcli -t` line, decoding only its `\\:` and `\\\\` escapes."""
    fields: list[str] = []
    buf: list[str] = []
    i = 0
    while i < len(line):
        ch = line[i]
        if ch == "\\":
            if i + 1 < len(line) and line[i + 1] in (":", "\\"):
                buf.append(line[i + 1])
                i += 2
                continue
            buf.append("\\")
        elif ch == ":":
            fields.append("".join(buf))
            buf = []
        else:
            buf.append(ch)
        i += 1
    fields.append("".join(buf))
    return fields


def parse_device_status(output: str) -> list[dict[str, str]]:
    rows: list[dict[str, str]] = []
    for raw in output.splitlines():
        line = raw.rstrip("\r")
        if not line.strip():
            continue
        parts = split_terse(line)
        if len(parts) < 3:
            continue
        rows.append({
            "iface": parts[0], "type": parts[1], "raw_state": parts[2],
            "active_profile": parts[3] if len(parts) > 3 else "",
        })
    return rows


def select_wifi_device(rows: list[dict[str, str]]) -> dict[str, str] | None:
    devices = [row for row in rows if row["type"].strip().lower() in _WIFI_TYPES and row["iface"]]
    for row in devices:
        if _device_connected(row["raw_state"]):
            return row
    return devices[0] if devices else None


def _device_connected(raw_state: str) -> bool:
    return raw_state.strip().lower().startswith("connected")


def map_network_state(raw_state: str) -> str:
    state = raw_state.strip()
    if state.lower().startswith("connected"):
        return "COMPLETED"
    mapped = re.sub(r"[^A-Za-z0-9]+", "_", state).strip("_").upper()
    return mapped or "UNKNOWN"


def classify_security(security: str) -> tuple[str, bool]:
    """Return (display label, connectable). Only WPA/WPA2 PSK is connectable."""
    value = (security or "").strip().upper()
    if not value or value in ("--", "OPEN", "开放网络"):
        return "开放网络", False
    tokens = [token for token in re.split(r"[^A-Z0-9.]+", value) if token]
    token_set = set(tokens)
    if "WEP" in token_set or "WEP" in value:
        return "WEP", False
    if "802.1X" in token_set or "EAP" in tokens or "DOT1X" in token_set or "ENTERPRISE" in token_set:
        return "企业网络", False
    has_wpa3 = "WPA3" in token_set or "SAE" in token_set
    has_wpa2 = "WPA2" in token_set
    has_wpa1 = "WPA" in token_set or "WPA1" in token_set
    if has_wpa2 and has_wpa3:
        return "WPA2/WPA3", True
    if has_wpa2:
        return "WPA2", True
    if has_wpa1 and has_wpa3:
        return "WPA/WPA3", True
    if has_wpa1:
        return "WPA", True
    if has_wpa3:
        return "WPA3", False
    return "未知网络", False


def parse_wifi_scan(output: str) -> list[dict[str, Any]]:
    """Parse `nmcli -t -f IN-USE,SSID,DBM,SIGNAL,SECURITY device wifi list`."""
    rows: list[dict[str, Any]] = []
    for raw in output.splitlines():
        line = raw.rstrip("\r")
        if not line or line.lower().startswith("in-use"):
            continue
        parts = split_terse(line)
        if len(parts) < 5:
            continue
        if len(parts) > 5:
            # Defensive only for unexpected separators in middle fields.
            ssid = ":".join(parts[1:-3])
            dbm_text, signal_text, security = parts[-3], parts[-2], parts[-1]
        else:
            ssid, dbm_text, signal_text, security = parts[1], parts[2], parts[3], parts[4]
        if not ssid or any(ch in ssid for ch in ("\0", "\r", "\n")):
            continue
        try:
            dbm = int(dbm_text.strip())
        except ValueError:
            continue
        try:
            signal = int(signal_text.strip())
        except ValueError:
            signal = 2 * (dbm + 100)
        signal = max(0, min(100, signal))
        label, supported = classify_security(security)
        rows.append({
            "ssid": ssid, "dbm": dbm, "signal": signal, "security": label,
            "supported": supported, "active": parts[0].strip() == "*",
        })
    return rows


def merge_networks(rows: list[dict[str, Any]], saved_ssids: set[str],
                   active_ssid: str) -> list[dict[str, Any]]:
    """Deduplicate by SSID using the strongest BSS, then attach flags."""
    strongest: dict[str, dict[str, Any]] = {}
    for row in rows:
        ssid = row.get("ssid") or ""
        if not ssid:
            continue
        current = strongest.get(ssid)
        if current is None or row["dbm"] > current["dbm"]:
            strongest[ssid] = row
    networks: list[dict[str, Any]] = []
    for ssid, row in strongest.items():
        networks.append({
            "ssid": ssid, "dbm": row["dbm"], "signal": row["signal"],
            "security": row["security"], "saved": ssid in saved_ssids,
            "connected": bool(active_ssid) and ssid == active_ssid,
            "supported": bool(row["supported"]),
        })
    networks.sort(key=lambda item: (0 if item["connected"] else 1, -item["signal"], item["ssid"]))
    return networks


def _is_lan_ipv4(address: ipaddress.IPv4Address) -> bool:
    if (address.is_loopback or address.is_link_local or address.is_multicast
            or address.is_unspecified or address.is_reserved or address in _USB_NETWORK):
        return False
    return True


def select_ipv4(addresses_output: str, routes_output: str, iface: str) -> str:
    """Pick a LAN IPv4 on the Wi-Fi interface, preferring the default-route source."""
    candidates: list[tuple[ipaddress.IPv4Address, ipaddress.IPv4Network]] = []
    for raw in addresses_output.splitlines():
        line = raw.strip()
        if not line:
            continue
        head = line.split("\\", 1)[0]
        parts = head.split()
        if len(parts) < 4 or not parts[0].endswith(":") or parts[1] != iface or parts[2] != "inet":
            continue
        try:
            interface = ipaddress.ip_interface(parts[3])
        except ValueError:
            continue
        if not isinstance(interface.ip, ipaddress.IPv4Address) or not _is_lan_ipv4(interface.ip):
            continue
        candidates.append((interface.ip, interface.network))
    if not candidates:
        return ""
    routes: list[dict[str, str]] = []
    for raw in routes_output.splitlines():
        parts = raw.strip().split()
        if len(parts) < 2 or parts[0] != "default":
            continue
        row: dict[str, str] = {}
        for index, token in enumerate(parts[:-1]):
            if token in ("dev", "src", "via"):
                row[token] = parts[index + 1]
        if row.get("dev") == iface:
            routes.append(row)
    for route in routes:
        source = route.get("src")
        if source:
            for address, _network in candidates:
                if str(address) == source:
                    return source
    for route in routes:
        gateway = route.get("via")
        if not gateway:
            continue
        try:
            gateway_address = ipaddress.IPv4Address(gateway)
        except ValueError:
            continue
        for address, network in candidates:
            if gateway_address in network:
                return str(address)
    return str(candidates[0][0])


def parse_saved_profiles(output: str) -> list[dict[str, str]]:
    """Parse `nmcli -t -f NAME,TYPE,UUID connection show`, keeping Wi-Fi profiles."""
    profiles: list[dict[str, str]] = []
    for raw in output.splitlines():
        line = raw.rstrip("\r")
        if not line.strip():
            continue
        parts = split_terse(line)
        if len(parts) < 3:
            continue
        name, kind, uuid = parts[0], parts[1], parts[2]
        if kind.strip().lower() not in _WIFI_TYPES or not name.strip():
            continue
        if not _UUID_RE.fullmatch(uuid):
            continue
        profiles.append({"name": name, "type": kind, "uuid": uuid, "ssid": ""})
    return profiles


def parse_profile_ssid(output: str) -> str:
    """Parse `nmcli -t -f 802-11-wireless.ssid connection show uuid <uuid>`."""
    for raw in output.splitlines():
        line = raw.rstrip("\r")
        if not line:
            continue
        parts = split_terse(line)
        if parts and parts[0] == "802-11-wireless.ssid":
            return ":".join(parts[1:])
        if len(parts) == 1:
            return parts[0]
    return ""


def parse_ssh_listening(output: str, wifi_ipv4: str = "") -> bool:
    """Return True when sshd listens on :22 for the Wi-Fi address or all addresses.

    Loopback-only and the USB gateway address alone do not count as listening for
    the wireless LAN address.
    """
    for raw in output.splitlines():
        parts = raw.split()
        if len(parts) < 4 or parts[0].upper() != "LISTEN":
            continue
        local = parts[3]
        if ":" not in local:
            continue
        host, port = local.rsplit(":", 1)
        if port != "22":
            continue
        if host.startswith("[") and host.endswith("]"):
            host = host[1:-1]
        if host in ("*", "0.0.0.0", "::"):
            return True
        if wifi_ipv4 and host == wifi_ipv4:
            return True
        if not wifi_ipv4 and not host.startswith("127.") and host not in ("::1", "localhost"):
            return True
    return False


def validate_ssid(ssid: Any) -> None:
    if not isinstance(ssid, str) or not ssid:
        raise OrinWifiError(400, "ORIN_WIFI_INVALID_NETWORK", "请重新扫描后选择无线网络。")
    if len(ssid.encode("utf-8")) > 32 or any(ord(ch) < 32 or ord(ch) == 127 for ch in ssid):
        raise OrinWifiError(400, "ORIN_WIFI_INVALID_NETWORK", "无线网络名称无效，请重新扫描后选择。")


def validate_psk(password: Any) -> None:
    if not isinstance(password, str) or password == "":
        raise OrinWifiError(400, "ORIN_WIFI_PASSWORD_REQUIRED", "请输入 Wi‑Fi 密码。")
    if not 8 <= len(password) <= 63 or any(not 32 <= ord(ch) <= 126 for ch in password):
        raise OrinWifiError(400, "ORIN_WIFI_PASSWORD_REQUIRED",
                            "Wi‑Fi 密码需为 8–63 位英文字符、数字或常用符号。")


def _is_sudo_denied(code: int, text: str) -> bool:
    if code == 0:
        return False
    low = text.lower()
    markers = (
        "sorry, try again", "incorrect password", "a password is required",
        "not in the sudoers", "is not allowed to execute", "no password was provided",
        "a terminal is required", "must have a tty", "no tty present",
        "sudo: command not found", "sudo: not found", "sudo: no such file",
    )
    if any(marker in low for marker in markers):
        return True
    return "sudo:" in low and "password" in low


def _close_quietly(target: Any) -> None:
    if target is None:
        return
    try:
        target.close()
    except Exception:
        pass


class ParamikoSshSession:
    """One SSH connection to the USB gateway; no command logging or host key storage."""

    def __init__(self, client: Any):
        self._client = client

    def exec(self, command: str, timeout: float = _CMD_TIMEOUT,
             input_text: str | None = None) -> tuple[int, str, str]:
        try:
            stdin, stdout, stderr = self._client.exec_command(command, timeout=timeout)
            channel = stdout.channel
            channel.settimeout(timeout)
            if input_text is not None:
                stdin.write(input_text)
                stdin.flush()
            try:
                stdin.channel.shutdown_write()
            except Exception:
                pass
            output = stdout.read()
            error = stderr.read()
            code = channel.recv_exit_status()
            return code, output.decode("utf-8", "replace"), error.decode("utf-8", "replace")
        except OrinWifiError:
            raise
        except (socket.timeout, TimeoutError) as exc:
            raise OrinWifiError(504, "ORIN_WIFI_TIMEOUT", "设备响应超时，请稍后重试。") from exc
        except Exception as exc:
            raise OrinWifiError(502, "ORIN_WIFI_USB_UNAVAILABLE",
                                "与设备的 USB SSH 会话中断，请重试。") from exc

    def invoke_shell(self) -> Any:
        try:
            return self._client.invoke_shell(width=200, height=50)
        except OrinWifiError:
            raise
        except (socket.timeout, TimeoutError) as exc:
            raise OrinWifiError(504, "ORIN_WIFI_TIMEOUT", "设备响应超时，请稍后重试。") from exc
        except Exception as exc:
            raise OrinWifiError(502, "ORIN_WIFI_USB_UNAVAILABLE",
                                "无法打开设备的交互终端，请稍后重试。") from exc

    def close(self) -> None:
        _close_quietly(self._client)


class ParamikoSshGateway:
    """Connects only to the fixed NVIDIA USB gateway with a temporary host key."""

    def __init__(self, host: str = GATEWAY_HOST, port: int = GATEWAY_PORT,
                 connect_timeout: float = 8.0):
        self.host = host
        self.port = port
        self.connect_timeout = connect_timeout

    def connect(self, username: str, password: str) -> ParamikoSshSession:
        try:
            import paramiko
        except ImportError as exc:
            raise OrinWifiError(502, "ORIN_WIFI_FAILED",
                                "本机缺少 Python SSH 组件（python3-paramiko），无法配置 Wi‑Fi。") from exc
        client = paramiko.SSHClient()
        # Temporary acceptance for this USB link only; nothing is persisted.
        client.set_missing_host_key_policy(paramiko.AutoAddPolicy())
        try:
            client.connect(
                hostname=self.host, port=self.port, username=username, password=password,
                timeout=self.connect_timeout, banner_timeout=self.connect_timeout,
                auth_timeout=self.connect_timeout, look_for_keys=False, allow_agent=False,
            )
        except paramiko.AuthenticationException as exc:
            _close_quietly(client)
            raise OrinWifiError(422, "ORIN_WIFI_LOGIN_FAILED",
                                "SSH 登录失败，请检查该连接保存的用户名和密码（需与设备 SSH 登录一致）。") from exc
        except (paramiko.SSHException, OSError, EOFError) as exc:
            _close_quietly(client)
            raise OrinWifiError(502, "ORIN_WIFI_USB_UNAVAILABLE",
                                "无法通过 NVIDIA USB 网关（192.168.55.1:22）连接设备，请确认 USB 连接正常且设备 SSH 已开启。") from exc
        except Exception as exc:
            _close_quietly(client)
            raise OrinWifiError(502, "ORIN_WIFI_USB_UNAVAILABLE",
                                "无法通过 NVIDIA USB 网关连接设备，请稍后重试。") from exc
        return ParamikoSshSession(client)


class OrinWifi:
    """Orin NetworkManager Wi-Fi probe/connect over the USB SSH gateway."""

    def __init__(self, transport: Any = None, log: Callable[[str], None] | None = None,
                 probe: Callable[[str, int], bool] | None = None, *,
                 connect_timeout: float = 8.0, tcp_timeout: float = _TCP_TIMEOUT,
                 command_timeout: float = 45.0, connect_wait: float = 20.0,
                 restore_timeout: float = 30.0, restore_wait: float = 12.0,
                 poll_interval: float = 0.5):
        self.transport = transport if transport is not None else ParamikoSshGateway(connect_timeout=connect_timeout)
        self.log = log or (lambda _message: None)
        self.tcp_timeout = tcp_timeout
        self.probe_port = probe or self._tcp_probe
        self.command_timeout = command_timeout
        self.connect_wait = connect_wait
        self.restore_timeout = restore_timeout
        self.restore_wait = restore_wait
        self.poll_interval = poll_interval
        # Serializes probe/connect for every Orin record without sharing the RK gate.
        self._lock = threading.RLock()

    def _tcp_probe(self, host: str, port: int) -> bool:
        try:
            with socket.create_connection((host, port), timeout=self.tcp_timeout):
                return True
        except OSError:
            return False

    # ---- session/exec primitives -------------------------------------------------

    def _open(self, username: str, password: str) -> Any:
        try:
            return self.transport.connect(username, password)
        except OrinWifiError:
            raise
        except Exception as exc:
            raise OrinWifiError(502, "ORIN_WIFI_USB_UNAVAILABLE",
                                "无法通过 NVIDIA USB 网关连接设备，请稍后重试。") from exc

    def _exec(self, session: Any, command: str, timeout: float = _CMD_TIMEOUT,
              input_text: str | None = None) -> tuple[int, str, str]:
        try:
            return session.exec(command, timeout=timeout, input_text=input_text)
        except OrinWifiError:
            raise
        except (socket.timeout, TimeoutError) as exc:
            raise OrinWifiError(504, "ORIN_WIFI_TIMEOUT", "设备响应超时，请稍后重试。") from exc
        except Exception as exc:
            raise OrinWifiError(502, "ORIN_WIFI_USB_UNAVAILABLE",
                                "与设备的 USB SSH 会话中断，请重试。") from exc

    @staticmethod
    def _raise_nmcli_unavailable(code: int, output: str, error: str) -> None:
        text = (output + "\n" + error).lower()
        if (code == 127 or "nmcli: not found" in text or "nmcli: command not found" in text
                or "nmcli: no such file" in text):
            raise OrinWifiError(409, "ORIN_WIFI_UNSUPPORTED",
                                "设备缺少 NetworkManager 工具（nmcli），暂时无法管理 Wi‑Fi。")
        if "networkmanager is not running" in text:
            raise OrinWifiError(409, "ORIN_WIFI_UNSUPPORTED",
                                "设备上的 NetworkManager 未运行，暂时无法管理 Wi‑Fi。")

    # ---- read-only state ---------------------------------------------------------

    def _read_device(self, session: Any) -> dict[str, str]:
        code, output, error = self._exec(
            session, "LC_ALL=C nmcli -t -f DEVICE,TYPE,STATE,CONNECTION device status")
        self._raise_nmcli_unavailable(code, output, error)
        if code != 0:
            raise OrinWifiError(502, "ORIN_WIFI_FAILED", "无法读取设备网络状态，请稍后重试。")
        device = select_wifi_device(parse_device_status(output))
        if device is None:
            raise OrinWifiError(409, "ORIN_WIFI_UNSUPPORTED", "未找到可用的 Wi‑Fi 设备。")
        return device

    def _read_profiles(self, session: Any) -> list[dict[str, str]]:
        code, output, error = self._exec(
            session, "LC_ALL=C nmcli -t -f NAME,TYPE,UUID connection show")
        self._raise_nmcli_unavailable(code, output, error)
        if code != 0:
            raise OrinWifiError(502, "ORIN_WIFI_FAILED", "无法读取设备已保存的 Wi‑Fi 配置，请稍后重试。")
        profiles = parse_saved_profiles(output)
        for profile in profiles:
            code2, output2, _error2 = self._exec(
                session,
                "LC_ALL=C nmcli -t -f 802-11-wireless.ssid connection show uuid " + profile["uuid"],
                timeout=8.0)
            if code2 == 0:
                profile["ssid"] = parse_profile_ssid(output2)
        return profiles

    def _scan(self, session: Any, password: str, rescan: bool = True) -> list[dict[str, Any]]:
        flag = "yes" if rescan else "no"
        command = "LC_ALL=C nmcli -t -f IN-USE,SSID,DBM,SIGNAL,SECURITY device wifi list --rescan " + flag
        code, output, error = self._exec(session, command)
        self._raise_nmcli_unavailable(code, output, error)
        if code == 0:
            return parse_wifi_scan(output)
        # Scanning/rescanning needs privilege on some images; retry once as root with
        # the saved password on stdin only.
        sudo_command = ("sudo -S -p '' env LC_ALL=C nmcli -t -f IN-USE,SSID,DBM,SIGNAL,SECURITY "
                        "device wifi list --rescan " + flag)
        code2, output2, error2 = self._exec(session, sudo_command, timeout=15.0,
                                            input_text=password + "\n")
        self._raise_nmcli_unavailable(code2, output2, error2)
        if code2 == 0:
            return parse_wifi_scan(output2)
        if _is_sudo_denied(code2, output2 + "\n" + error2):
            raise OrinWifiError(409, "ORIN_WIFI_SUDO_DENIED",
                                "无法取得设备的管理员权限（sudo），无法扫描 Wi‑Fi。请检查该用户的 sudo 权限和已保存密码。")
        raise OrinWifiError(502, "ORIN_WIFI_FAILED", "读取设备可用 Wi‑Fi 列表失败，请稍后重试。")

    def _read_ipv4(self, session: Any, iface: str) -> str:
        code, addresses, _error = self._exec(
            session, "LC_ALL=C ip -4 -o addr show dev " + shlex.quote(iface), timeout=8.0)
        code2, routes, _error2 = self._exec(
            session, "LC_ALL=C ip -4 route show default", timeout=8.0)
        return select_ipv4(addresses if code == 0 else "", routes if code2 == 0 else "", iface)

    def _read_ssh_listening(self, session: Any, wifi_ipv4: str) -> bool:
        try:
            code, output, _error = self._exec(session, "LC_ALL=C ss -ltn", timeout=8.0)
        except OrinWifiError:
            return False
        if code != 0:
            return False
        return parse_ssh_listening(output, wifi_ipv4)

    @staticmethod
    def _active_ssid(rows: list[dict[str, Any]], profiles: list[dict[str, str]],
                     active_profile: str) -> str:
        for row in rows:
            if row.get("active") and row.get("ssid"):
                return str(row["ssid"])
        for profile in profiles:
            if profile.get("name") == active_profile and profile.get("ssid"):
                return profile["ssid"]
        return ""

    def _build_snapshot(self, session: Any, device: dict[str, str], profiles: list[dict[str, str]],
                        rows: list[dict[str, Any]], ipv4: str, active_ssid: str,
                        connected: bool, changed: bool) -> dict[str, Any]:
        saved_ssids = {profile["ssid"] for profile in profiles if profile.get("ssid")}
        current_ssid = active_ssid if connected else ""
        networks = merge_networks(rows, saved_ssids, current_ssid)
        ssh_listening = self._read_ssh_listening(session, ipv4)
        ssh_reachable = False
        if ipv4:
            try:
                ssh_reachable = bool(self.probe_port(ipv4, SSH_PORT))
            except Exception:
                ssh_reachable = False
        return {
            "ok": True, "changed": bool(changed), "iface": device["iface"],
            "state": map_network_state(device["raw_state"]), "ssid": current_ssid,
            "ipv4": ipv4, "sshListening": bool(ssh_listening),
            "sshReachable": bool(ssh_reachable), "networks": networks,
        }

    # ---- interactive shell -------------------------------------------------------

    @staticmethod
    def _send_secret(channel: Any, secret: str, code: str, message: str) -> None:
        if any(ch in secret for ch in "\r\n\0"):
            raise OrinWifiError(409 if code == "ORIN_WIFI_SUDO_DENIED" else 400, code, message)
        try:
            channel.sendall(secret + "\r")
        except Exception as exc:
            raise OrinWifiError(502, "ORIN_WIFI_FAILED", "无法向设备终端输入凭据。") from exc

    def _interact(self, channel: Any, command: str, timeout: float, *,
                  sudo_secret: str | None = None, wifi_secret: str | None = None) -> tuple[int, str]:
        ident = secrets.token_hex(12)
        marker = "__RH_ORIN_" + ident + "__"
        line = command + "; rc=$?; printf '\\n" + marker + ":%s\\n' \"$rc\"\r"
        try:
            channel.sendall(line)
        except Exception as exc:
            raise OrinWifiError(502, "ORIN_WIFI_FAILED", "无法向设备终端发送 Wi‑Fi 配置命令。") from exc
        pattern = re.compile(re.escape(marker) + r":(\d+)\s*\r?\n")
        output = ""
        sudo_sent = False
        wifi_sent = False
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            try:
                if channel.recv_ready():
                    chunk = channel.recv(8192)
                    if not chunk:
                        break
                    output = (output + chunk.decode("utf-8", "replace"))[-131072:]
                    match = pattern.search(output)
                    if match:
                        return int(match.group(1)), output
                    if sudo_secret is not None and _SUDO_PROMPT in output:
                        if sudo_sent:
                            raise OrinWifiError(409, "ORIN_WIFI_SUDO_DENIED",
                                                "无法取得设备的管理员权限（sudo）。请检查该用户的 sudo 权限和已保存密码。")
                        output = output.replace(_SUDO_PROMPT, "")
                        self._send_secret(channel, sudo_secret, "ORIN_WIFI_SUDO_DENIED",
                                          "保存的设备密码包含不能用于终端输入的字符，无法配置 Wi‑Fi。")
                        sudo_sent = True
                    if wifi_secret is not None:
                        tail = output[-4096:]
                        prompt = _PROMPT_RE.search(tail)
                        if prompt:
                            if wifi_sent:
                                raise OrinWifiError(502, "ORIN_WIFI_FAILED",
                                                    "Wi‑Fi 连接失败，请检查密码后重试。")
                            self._send_secret(channel, wifi_secret, "ORIN_WIFI_PASSWORD_REQUIRED",
                                              "Wi‑Fi 密码格式无效。")
                            wifi_sent = True
                            start = len(output) - len(tail) + prompt.start()
                            end = len(output) - len(tail) + prompt.end()
                            output = output[:start] + output[end:]
                elif getattr(channel, "closed", False) or (
                        hasattr(channel, "exit_status_ready") and channel.exit_status_ready()):
                    if not channel.recv_ready():
                        break
                else:
                    time.sleep(0.02)
            except OrinWifiError:
                raise
            except (socket.timeout, TimeoutError):
                continue
            except Exception as exc:
                raise OrinWifiError(502, "ORIN_WIFI_FAILED", "与设备的终端会话中断，Wi‑Fi 配置未完成。") from exc
        if time.monotonic() >= deadline:
            raise OrinWifiError(504, "ORIN_WIFI_TIMEOUT", "设备执行 Wi‑Fi 操作超时，请稍后重试。")
        raise OrinWifiError(502, "ORIN_WIFI_FAILED", "与设备的终端会话中断，Wi‑Fi 配置未完成。")

    # ---- failure classification / rollback --------------------------------------

    @staticmethod
    def _classify_connect_failure(rc: int, output: str) -> OrinWifiError:
        low = output.lower()
        if _is_sudo_denied(rc, output):
            return OrinWifiError(409, "ORIN_WIFI_SUDO_DENIED",
                                 "无法取得设备的管理员权限（sudo）。请检查该用户的 sudo 权限和已保存密码。")
        if rc == 127 or "nmcli: not found" in low or "nmcli: command not found" in low:
            return OrinWifiError(409, "ORIN_WIFI_UNSUPPORTED",
                                 "设备缺少 NetworkManager 工具（nmcli），暂时无法配置 Wi‑Fi。")
        if "networkmanager is not running" in low:
            return OrinWifiError(409, "ORIN_WIFI_UNSUPPORTED",
                                 "设备上的 NetworkManager 未运行，暂时无法管理 Wi‑Fi。")
        if "no network with ssid" in low:
            return OrinWifiError(400, "ORIN_WIFI_INVALID_NETWORK", "未找到该无线网络，请重新扫描后重试。")
        if ("secrets were required" in low or "no secrets" in low
                or "802-11-wireless-security" in low or "invalid passphrase" in low
                or "password" in low):
            return OrinWifiError(502, "ORIN_WIFI_FAILED", "无法加入该 Wi‑Fi，请检查密码或稍后重试。")
        return OrinWifiError(502, "ORIN_WIFI_FAILED", "Wi‑Fi 连接失败，请稍后重试。")

    def _wait_connected(self, session: Any, password: str, target_ssid: str,
                        deadline: float) -> tuple[dict[str, str], list[dict[str, str]],
                                                  list[dict[str, Any]], str, str]:
        while True:
            device = self._read_device(session)
            connected = _device_connected(device["raw_state"])
            ipv4 = self._read_ipv4(session, device["iface"]) if connected else ""
            if connected and ipv4:
                try:
                    rows = self._scan(session, password, rescan=False)
                except OrinWifiError:
                    rows = []
                profiles = self._read_profiles(session)
                active_ssid = self._active_ssid(rows, profiles, device["active_profile"])
                if active_ssid == target_ssid:
                    return device, profiles, rows, ipv4, active_ssid
            if time.monotonic() >= deadline:
                if connected and not ipv4:
                    raise OrinWifiError(504, "ORIN_WIFI_TIMEOUT",
                                        "Wi‑Fi 已连接，但等待可用的局域网 IPv4 地址超时。")
                raise OrinWifiError(504, "ORIN_WIFI_TIMEOUT",
                                    "等待 Wi‑Fi 连接超时，请检查信号和密码后重试。")
            time.sleep(self.poll_interval)

    def _wait_restored(self, session: Any, original_profile: str, deadline: float) -> bool:
        while True:
            try:
                device = self._read_device(session)
                connected = _device_connected(device["raw_state"])
                ipv4 = self._read_ipv4(session, device["iface"]) if connected else ""
            except OrinWifiError:
                device, connected, ipv4 = None, False, ""
            if (device is not None and connected and ipv4
                    and device.get("active_profile") == original_profile):
                return True
            if time.monotonic() >= deadline:
                return False
            time.sleep(self.poll_interval)

    def _rollback_message(self, session: Any, password: str, failure: OrinWifiError,
                          was_connected: bool, original_profile: str) -> str:
        if not was_connected:
            return failure.message
        if not original_profile:
            return failure.message + " 无法确认切换前的已保存 Wi‑Fi 配置，未能自动恢复，请在设备上检查网络。"
        try:
            code, _output, _error = self._exec(
                session,
                "sudo -S -p '' env LC_ALL=C nmcli connection up id " + shlex.quote(original_profile),
                timeout=self.restore_timeout, input_text=password + "\n")
        except OrinWifiError:
            code = 1
        if code != 0:
            return failure.message + " 恢复原 Wi‑Fi 配置失败，请在设备上手动检查网络。"
        try:
            restored = self._wait_restored(session, original_profile,
                                           time.monotonic() + self.restore_wait)
        except OrinWifiError:
            restored = False
        if restored:
            return failure.message + " 已恢复原 Wi‑Fi 配置。"
        return failure.message + " 恢复原 Wi‑Fi 配置后未能确认网络恢复，请在设备上手动检查。"

    # ---- public operations -------------------------------------------------------

    def probe(self, username: str, password: str) -> dict[str, Any]:
        with self._lock:
            session = self._open(username, password)
            try:
                device = self._read_device(session)
                profiles = self._read_profiles(session)
                rows = self._scan(session, password, rescan=True)
                connected = _device_connected(device["raw_state"])
                ipv4 = self._read_ipv4(session, device["iface"]) if connected else ""
                active_ssid = self._active_ssid(rows, profiles, device["active_profile"]) if connected else ""
                return self._build_snapshot(session, device, profiles, rows, ipv4,
                                            active_ssid, connected, changed=False)
            finally:
                _close_quietly(session)

    def connect(self, username: str, password: str, wifi_ssid: str, wifi_password: str) -> dict[str, Any]:
        validate_ssid(wifi_ssid)
        # 已保存/已连接的网络可直接激活；只有新网络或改密码才要求口令。
        if wifi_password not in ("", None):
            validate_psk(wifi_password)
        with self._lock:
            session = self._open(username, password)
            try:
                return self._connect_session(session, password, wifi_ssid, wifi_password)
            finally:
                _close_quietly(session)

    def _connect_session(self, session: Any, password: str, ssid: str,
                         wifi_password: str) -> dict[str, Any]:
        device = self._read_device(session)
        iface = device["iface"]
        profiles = self._read_profiles(session)
        rows = self._scan(session, password, rescan=True)
        connected = _device_connected(device["raw_state"])
        ipv4 = self._read_ipv4(session, iface) if connected else ""
        active_ssid = self._active_ssid(rows, profiles, device["active_profile"]) if connected else ""
        targets = [row for row in rows if row["ssid"] == ssid]
        saved_ssids = {profile["ssid"] for profile in profiles if profile.get("ssid")}
        saved_target = ssid in saved_ssids
        idempotent = connected and active_ssid == ssid and bool(ipv4)
        if not targets and not idempotent and not saved_target:
            raise OrinWifiError(400, "ORIN_WIFI_INVALID_NETWORK", "未找到该无线网络，请重新扫描后重试。")
        if targets:
            strongest = max(targets, key=lambda row: row["dbm"])
            if not strongest["supported"]:
                raise OrinWifiError(409, "ORIN_WIFI_UNSUPPORTED_SECURITY",
                                    "此网络使用了暂不支持的安全方式，当前仅支持 WPA/WPA2 个人密码网络。")
        if idempotent:
            return self._build_snapshot(session, device, profiles, rows, ipv4,
                                        active_ssid, connected, changed=False)
        saved_activation = wifi_password in ("", None)
        if saved_activation and not saved_target:
            raise OrinWifiError(400, "ORIN_WIFI_PASSWORD_REQUIRED", "请输入 Wi‑Fi 密码。")

        original_profile = device["active_profile"] if connected else ""
        profile_names = {profile["name"] for profile in profiles}
        rollback_profile = original_profile if (connected and original_profile in profile_names) else ""
        failure: OrinWifiError | None = None
        result: dict[str, Any] | None = None
        channel: Any = None
        attempted = False
        try:
            if saved_activation:
                target_profile = next((profile for profile in profiles if profile["ssid"] == ssid), None)
                if target_profile is None:
                    raise OrinWifiError(400, "ORIN_WIFI_PASSWORD_REQUIRED", "请输入 Wi‑Fi 密码。")
                attempted = True
                rc, output, error = self._exec(
                    session,
                    "sudo -S -p '' env LC_ALL=C nmcli connection up id " + shlex.quote(target_profile["name"]),
                    timeout=self.command_timeout, input_text=password + "\n")
                if rc != 0:
                    if _is_sudo_denied(rc, output + "\n" + error):
                        attempted = False
                        failure = OrinWifiError(409, "ORIN_WIFI_SUDO_DENIED",
                                                "无法取得设备的管理员权限（sudo）。请检查该用户的 sudo 权限和已保存密码。")
                    elif rc == 127 or "nmcli: not found" in error.lower() or "nmcli: command not found" in error.lower():
                        attempted = False
                        failure = OrinWifiError(409, "ORIN_WIFI_UNSUPPORTED",
                                                "设备缺少 NetworkManager 工具（nmcli），暂时无法配置 Wi‑Fi。")
                    else:
                        failure = OrinWifiError(502, "ORIN_WIFI_FAILED",
                                                "无法连接已保存的 Wi‑Fi，请检查信号，或重新选择并输入密码。")
                else:
                    device1, profiles1, rows1, ipv41, active1 = self._wait_connected(
                        session, password, ssid, time.monotonic() + self.connect_wait)
                    result = self._build_snapshot(session, device1, profiles1, rows1, ipv41,
                                                  active1, True, changed=True)
            else:
                channel = session.invoke_shell()
                channel.settimeout(_SHELL_CHANNEL_TIMEOUT)
                rc, _output = self._interact(channel, "stty -echo", 8.0)
                if rc != 0:
                    raise OrinWifiError(502, "ORIN_WIFI_FAILED",
                                        "无法为远端凭据输入关闭终端回显，已停止 Wi‑Fi 配置。")
                attempted = True
                command = ("sudo -S -p '" + _SUDO_PROMPT + " ' env LC_ALL=C nmcli --ask "
                           "device wifi connect " + shlex.quote(ssid))
                rc, output = self._interact(channel, command, self.command_timeout,
                                            sudo_secret=password, wifi_secret=wifi_password)
                if rc != 0:
                    failure = self._classify_connect_failure(rc, output)
                else:
                    device1, profiles1, rows1, ipv41, active1 = self._wait_connected(
                        session, password, ssid, time.monotonic() + self.connect_wait)
                    result = self._build_snapshot(session, device1, profiles1, rows1, ipv41,
                                                  active1, True, changed=True)
        except OrinWifiError as exc:
            failure = exc
        finally:
            _close_quietly(channel)
        if failure is None:
            if result is None:
                failure = OrinWifiError(502, "ORIN_WIFI_FAILED", "Wi‑Fi 配置未完成，请稍后重试。")
            else:
                return result
        # sudo 拒绝或缺少 nmcli 时写入命令根本没有执行，此时重连原配置反而会打断
        # 当前仍正常的 Wi‑Fi；其余已尝试切换的失败才需要恢复确认过的原 profile。
        rollback_needed = attempted and failure.code not in (
            "ORIN_WIFI_SUDO_DENIED", "ORIN_WIFI_UNSUPPORTED")
        message = (self._rollback_message(session, password, failure, connected, rollback_profile)
                   if rollback_needed else failure.message)
        raise OrinWifiError(failure.status, failure.code, message)
