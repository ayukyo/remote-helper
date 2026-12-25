"""Read-only USB discovery shared contract for the Linux client.

Discovery never authenticates to, opens a session on, or changes a device.  It
only asks the local ADB server to list attached transports and looks at USB
network adapters already configured by the operating system.  A TCP RDP check
is a liveness hint, not a prerequisite for saving an Orin USB connection.
"""

from __future__ import annotations

import ipaddress
import re
import socket
import struct
from pathlib import Path
from typing import Any, Callable

from .adb_vnc import AdbResult, AdbVncError

_SERIAL = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._:\-]{0,127}$")
_RK3576 = re.compile(r"(?<![a-z0-9])rk3576(?![0-9])")
_ROCKCHIP = re.compile(r"(?<![a-z0-9])(?:rk\d{4}|rockchip)(?![a-z0-9])")
_USB_NETWORK = re.compile(r"rndis|remote\s+ndis|cdc[\s_-]*(?:ncm|ecm|ether)|usb[^\n]{0,40}(?:ncm|ecm|ethernet|gadget|gbe)|(?:ncm|ecm|ethernet)[^\n]{0,40}usb|nvidia[^\n]{0,40}usb|远程[^\n]{0,12}ndis", re.IGNORECASE)


def is_usb_network_description(value: str) -> bool:
    """Match adapter names/driver descriptions without claiming arbitrary LAN NICs."""
    return bool(_USB_NETWORK.search(value or ""))


def parse_adb_devices(output: str) -> list[dict[str, Any]]:
    """Extract USB rows from ``adb devices -l``; network/emulator rows are ignored."""
    rows: list[dict[str, Any]] = []
    started = False
    for raw in (output or "").splitlines():
        line = raw.strip()
        if line.startswith("List of devices attached"):
            started = True
            continue
        if not line or line.startswith("*") or line.startswith("adb ") or line.startswith("adb."):
            continue
        if not started and not re.match(r"^[A-Za-z0-9][A-Za-z0-9._:\-]{0,127}\s+", line):
            continue
        parts = line.split(None, 1)
        if len(parts) != 2 or not _SERIAL.fullmatch(parts[0]):
            continue
        serial, rest = parts
        if rest.startswith("no permissions"):
            state, tail = "no-permissions", rest[len("no permissions"):]
        else:
            pair = rest.split(None, 1)
            state = pair[0].lower()
            tail = pair[1] if len(pair) > 1 else ""
        # Do not present malformed rows or arbitrary tokens as attached USB boards.
        # Keep only the states emitted by adb devices.
        if state not in ("device", "offline", "unauthorized", "no-permissions", "recovery", "sideload", "bootloader"):
            continue
        attrs = {m.group(1): m.group(2) for m in re.finditer(r"([a-z_]+):(\S+)", tail)}
        # Wi-Fi/TCP ADB serials are host:port; emulators are not USB boards.
        if not attrs.get("usb") and (":" in serial or serial.startswith("emulator-")):
            continue
        rows.append({"serial": serial, "state": state, "attrs": attrs})
    return rows


def _detail(row: dict[str, Any]) -> str:
    attrs = row.get("attrs") or {}
    return str(attrs.get("model") or attrs.get("product") or attrs.get("device") or "").strip()


def _known_rk(row: dict[str, Any], platform: str = "") -> str:
    text = " ".join((_detail(row), platform)).lower()
    if _RK3576.search(text):
        return "rk3576"
    if _ROCKCHIP.search(text):
        return "rk-other"
    return ""


def _adb_device(serial: str, state: str, *, device_type: str, available: bool,
                status: str, note: str = "", platform: str = "") -> dict[str, Any]:
    model = note or (platform.upper() if platform.lower().startswith("rk") else "")
    return {
        "id": "adb:" + serial, "transport": "adb", "kind": "adb-vnc",
        "device_type": device_type, "host": serial, "address": serial, "port": 5900,
        "available": available, "status": status, "reachable": state == "device",
        "suggested_alias": model or ("RK 设备" if device_type in ("rk3576", "rk-other") else ""),
        "note": " · ".join(part for part in (note, platform.upper() if platform else "") if part),
    }


def classify_adb_devices(rows: list[dict[str, Any]], platform_reader: Callable[[str], str] | None = None,
                         warnings: list[dict[str, str]] | None = None) -> list[dict[str, Any]]:
    devices: list[dict[str, Any]] = []
    for row in rows:
        serial, state, note = row["serial"], row["state"], _detail(row)
        if state == "unauthorized":
            devices.append(_adb_device(serial, state, device_type="adb-pending", available=False,
                                       status="unauthorized", note=note))
            continue
        if state == "offline":
            devices.append(_adb_device(serial, state, device_type="adb-pending", available=False,
                                       status="offline", note=note))
            continue
        if state == "no-permissions":
            devices.append(_adb_device(serial, state, device_type="adb-pending", available=False,
                                       status="no-permissions", note=note))
            continue
        if state != "device":
            devices.append(_adb_device(serial, state, device_type="adb-pending", available=False,
                                       status="unsupported-state", note=note))
            continue
        platform = ""
        kind = _known_rk(row)
        if kind != "rk3576" and platform_reader is not None:
            try:
                raw_platform = (platform_reader(serial) or "").strip()
                platform = raw_platform.splitlines()[0].strip().lower() if raw_platform else ""
            except Exception as exc:  # one unreadable board must not hide the other candidates
                platform = ""
                if warnings is not None:
                    warnings.append({"code": "ADB_PLATFORM_UNREADABLE",
                                     "message": f"无法读取 ADB 设备 {serial} 的板卡平台信息：{exc}"})
            kind = _known_rk(row, platform) or kind
        if kind == "rk3576":
            devices.append(_adb_device(serial, state, device_type="rk3576", available=True,
                                       status="ready", note=note, platform=platform))
        elif kind == "rk-other":
            devices.append(_adb_device(serial, state, device_type="rk-other", available=False,
                                       status="unsupported", note=note, platform=platform))
        else:
            devices.append(_adb_device(serial, state, device_type="adb-other", available=False,
                                       status="unsupported", note=note, platform=platform))
    return devices


def _ipv4(value: Any) -> str:
    try:
        address = ipaddress.ip_address(str(value).split("%", 1)[0])
        return str(address) if address.version == 4 else ""
    except ValueError:
        return ""


def _default_gateway(interface: str, route_text: str) -> str:
    for line in (route_text or "").splitlines()[1:]:
        columns = line.split()
        if len(columns) < 4 or columns[0] != interface or columns[1] != "00000000":
            continue
        try:
            flags = int(columns[3], 16)
            if not flags & 1:
                continue
            return socket.inet_ntoa(struct.pack("<L", int(columns[2], 16)))
        except (ValueError, struct.error, OSError):
            continue
    return ""


def enumerate_usb_network_adapters(sys_root: Path = Path("/sys/class/net"),
                                   route_path: Path = Path("/proc/net/route")) -> list[dict[str, Any]]:
    """Enumerate configured IPv4 interfaces whose sysfs device is on a USB bus."""
    try:
        import fcntl
    except ImportError:  # pragma: no cover - Linux only
        return []
    try:
        routes = route_path.read_text(encoding="utf-8", errors="replace")
    except OSError:
        routes = ""
    result: list[dict[str, Any]] = []
    try:
        entries = list(sys_root.iterdir())
    except OSError:
        return []
    for interface in entries:
        name = interface.name
        try:
            device_path = (interface / "device").resolve(strict=True)
            if "usb" not in [part.lower() for part in device_path.parts]:
                continue
            parts: list[str] = [name]
            for source in (interface / "device" / "uevent", interface / "device" / "driver" / "module"):
                try:
                    parts.append(source.read_text(encoding="utf-8", errors="replace")[:4096])
                except OSError:
                    pass
                try:
                    if source.name == "module":
                        parts.append(source.resolve().name)
                except OSError:
                    pass
            description = " ".join(parts)
            if not _USB_NETWORK.search(description):
                continue
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
                request = struct.pack("256s", name.encode()[:15])
                address = socket.inet_ntoa(fcntl.ioctl(sock.fileno(), 0x8915, request)[20:24])  # SIOCGIFADDR
            gateway = _default_gateway(name, routes)
            result.append({"id": "linux:" + name, "name": name, "description": description[:500],
                           "addresses": [address], "gateway": gateway})
        except OSError:
            continue
    return result


def _probe_rdp(host: str, port: int) -> bool:
    try:
        with socket.create_connection((host, port), timeout=0.45):
            return True
    except OSError:
        return False


def classify_network_adapters(adapters: list[dict[str, Any]],
                              probe: Callable[[str, int], bool] = _probe_rdp,
                              warnings: list[dict[str, str]] | None = None) -> list[dict[str, Any]]:
    grouped: dict[str, list[dict[str, Any]]] = {}
    for adapter in adapters:
        addresses = [_ipv4(value) for value in adapter.get("addresses", [])]
        addresses = [value for value in addresses if value]
        gateway = _ipv4(adapter.get("gateway") or "")
        nvidia_subnet = any(ipaddress.ip_address(value) in ipaddress.ip_network("192.168.55.0/24") for value in addresses)
        target = gateway or ("192.168.55.1" if nvidia_subnet else "")
        if not target or target in addresses:
            if warnings is not None:
                warnings.append({"code": "USB_NETWORK_NO_ADDRESS",
                                 "message": f"USB 网络接口 {adapter.get('name', '')} 尚无可用设备地址。"})
            continue
        grouped.setdefault(target, []).append(adapter)

    devices: list[dict[str, Any]] = []
    for target, group in grouped.items():
        if len(group) > 1 and warnings is not None:
            warnings.append({"code": "USB_NETWORK_SHARED_TARGET",
                             "message": f"检测到 {len(group)} 个 USB 网络接口指向 {target}，无法据此区分物理设备；请一次只连接一台。"})
        descriptions = list(dict.fromkeys(str(item.get("description") or item.get("name") or "") for item in group))
        note = " / ".join(descriptions)
        is_nvidia = any("nvidia" in text.lower() for text in descriptions + [str(item.get("name", "")) for item in group] ) or \
            target == "192.168.55.1" or any(_ipv4(addr) and ipaddress.ip_address(_ipv4(addr)) in ipaddress.ip_network("192.168.55.0/24")
                                           for item in group for addr in item.get("addresses", []))
        try:
            reachable = bool(probe(target, 3389))
        except Exception:
            reachable = False
        if reachable:
            role, available, status = ("orin-usb" if is_nvidia else "usb-rdp"), True, "ready"
        elif is_nvidia:
            role, available, status = "orin-usb", True, "rdp-unreachable"
        else:
            role, available, status = "usb-network", False, "unrecognized"
        devices.append({
            "id": "usb-net:" + target, "transport": "usb-network", "kind": "rdp",
            "device_type": role, "host": target, "address": target, "port": 3389,
            "available": available, "status": status, "reachable": reachable,
            "suggested_alias": "Orin USB" if role == "orin-usb" else "",
            "note": note,
        })
    return devices


class UsbDiscovery:
    """Combine ADB and USB-network hints without using global sockets or changing devices."""

    def __init__(self, connector: Any, *, adapter_enumerator: Callable[[], list[dict[str, Any]]] | None = None,
                 port_probe: Callable[[str, int], bool] | None = None, log: Callable[[str], None] | None = None):
        self.connector = connector
        self.adapter_enumerator = adapter_enumerator or enumerate_usb_network_adapters
        self.port_probe = port_probe or _probe_rdp
        self.log = log or (lambda message: None)

    def _adb(self, args: list[str], timeout: float, action: str) -> AdbResult:
        return self.connector._discovery_execute(args, timeout, action)

    def discover(self) -> dict[str, Any]:
        devices: list[dict[str, Any]] = []
        warnings: list[dict[str, str]] = []
        try:
            listing = self._adb(["devices", "-l"], 8.0, "枚举 USB ADB 设备")
            if listing.exitcode != 0:
                detail = (listing.stderr or listing.stdout or "").strip().splitlines()
                raise AdbVncError(502, "ADB_DISCOVERY_FAILED", detail[0] if detail else "adb devices 返回失败")
            rows = parse_adb_devices(listing.stdout)
            def platform_reader(serial: str) -> str:
                platform = self._adb(["-s", serial, "shell", "getprop", "ro.board.platform"], 2.5, "读取板卡平台")
                return platform.stdout.strip().splitlines()[0].strip() if platform.exitcode == 0 and platform.stdout.strip() else ""
            devices.extend(classify_adb_devices(rows, platform_reader, warnings))
        except AdbVncError as exc:
            warnings.append({"code": "ADB_UNAVAILABLE" if exc.code in ("ADB_UNAVAILABLE", "ADB_TIMEOUT") else "ADB_DISCOVERY_FAILED",
                             "message": str(exc)})
        except Exception as exc:
            self.log("USB-DISCOVERY adb failed: %s: %s" % (type(exc).__name__, exc))
            warnings.append({"code": "ADB_DISCOVERY_FAILED", "message": "ADB 设备扫描失败，仍可查看 USB 网络设备。"})
        try:
            adapters = self.adapter_enumerator()
            devices.extend(classify_network_adapters(adapters, self.port_probe, warnings))
        except Exception as exc:
            self.log("USB-DISCOVERY network failed: %s: %s" % (type(exc).__name__, exc))
            warnings.append({"code": "USB_NETWORK_ENUM_FAILED", "message": "无法读取本机 USB 网络接口，仍可查看 ADB 设备。"})
        # Stable ordering: usable first, then RK/Orin over unknown adapters, by address.
        devices.sort(key=lambda item: (not item.get("available", False), item.get("transport") != "adb", str(item.get("address", ""))))
        return {"devices": devices, "warnings": warnings}
