"""Capability-driven preparation policy shared in content with the Windows client."""
from __future__ import annotations

from typing import Any, Mapping

from .provisioning_policy import POLICY


def is_gnome42_candidate(found: Mapping[str, str]) -> bool:
    return (found.get("thor") != "1" and found.get("jetson") == "1"
            and found.get("grd_major") == "42" and found.get("xorg_running") == "1")


def _integer(value: str | None) -> int | None:
    try:
        return int(value) if value is not None else None
    except ValueError:
        return None


def _binary(value: str | None) -> str:
    return "ok" if value == "1" else "missing" if value == "0" else "unknown"


def unsupported_report(detail: str) -> dict[str, Any]:
    # Keep the same fixed capability/action shape as supported reports so the
    # desktop UI can render an explicitly blocked result without a special case.
    report = build_report({"os_family": "unsupported", "desktop_checked": "0"}, None, False)
    report.update(summary=detail, warnings=[detail])
    return report


def build_report(found: Mapping[str, str], port_reachable: bool | None = None,
                 desktop_checked: bool = True) -> dict[str, Any]:
    family, version = found.get("os_family", ""), found.get("os_version", "")
    desktop = found.get("desktop", "")
    profile = next((p for p in POLICY["profiles"] if family in p["osFamilies"]
                    and version in p["osVersions"] and desktop == p["desktop"]), None)
    supported = profile is not None and desktop_checked
    caps: list[dict[str, Any]] = []
    warnings: list[str] = []

    def cap(item_id: str, title: str, status: str, value: str, detail: str) -> None:
        caps.append({"id": item_id, "title": title, "status": status, "value": value, "detail": detail})

    cap("system", "操作系统与桌面", "ok" if supported else "blocked", f"{family} {version}".strip(),
        profile["title"] if supported else "当前自动准备策略尚未支持这个系统或桌面。")
    if "desktop_checked" in found and found.get("desktop_checked") != "1":
        cap("desktop", "GNOME 桌面会话", "blocked", "", found.get("desktop_detail", "桌面会话未确认。"))
    else:
        cap("desktop", "GNOME 桌面会话", "ok" if supported else "unknown", desktop,
            "已登录的 GNOME 会话可供远程桌面使用。" if supported else "桌面会话状态未知。")
    for key, item_id, title, detail in (
        ("installed", "package", "远程桌面软件包", "缺少时只安装 gnome-remote-desktop 软件包。"),
        ("grdctl", "control-tool", "grdctl 配置工具", "用于配置 TLS、凭据和启用远程桌面。"),
        ("tls_configured", "tls", "TLS 证书与密钥", "只检查已配置路径的证书和私钥是否存在为非空文件。"),
        ("service_enabled", "service-enabled", "远程桌面服务启用状态", "来自当前桌面用户的 systemd 用户实例。"),
        ("service_active", "service-active", "远程桌面服务运行状态", "active 才视为正在运行；端口监听本身不能证明服务健康。"),
        ("rdp_port", "listener", "远端 3389 监听", "这是设备上的监听状态，不等同于本机网络可达或 RDP 登录成功。"),
    ):
        cap(item_id, title, _binary(found.get(key)), found.get(key, ""), detail)

    gnome42 = is_gnome42_candidate(found)
    monitor_count = _integer(found.get("monitor_count"))
    physical = found.get("physical_display") == "1"
    xorg_state, monitors_state = found.get("xorg_state"), found.get("monitors_xml")
    managed_display = xorg_state == "managed" or monitors_state == "managed"
    known_display = xorg_state in ("stock", "managed") and monitors_state in ("absent", "managed")
    # HDMI 等实体输出不受强制虚拟 Xorg 的 RandR 结果保护，单独读取内核连接状态。
    restore_display = bool(supported and gnome42 and physical and managed_display and known_display)
    if not supported:
        display_status, display_detail = "unknown", "系统或桌面不受策略支持，未确认桌面显示输出。"
    elif not gnome42:
        display_status, display_detail = "ok", "使用系统现有桌面显示；不应用 Jetson GNOME 42 专用显示变更。"
    elif physical and managed_display:
        if restore_display:
            display_status, display_detail = "missing", "检测到物理显示器接入，当前仍使用本程序写入的虚拟显示配置；需要恢复原厂 Xorg 与显示布局。"
        else:
            display_status, display_detail = "blocked", "检测到物理显示器接入，但 Xorg 或 monitors.xml 不是已知基线；不会覆盖。"
    elif monitor_count is None:
        display_status, display_detail = "unknown", "未能读取 xrandr 输出数；显示动作不会在状态未知时执行。"
    elif monitor_count > 0:
        display_status, display_detail = "ok", "检测到有效显示输出，无需配置虚拟显示。"
    elif physical:
        display_status, display_detail = "blocked", "检测到物理显示器已接入，但 Xorg 未报告可用显示输出；不会启用虚拟显示或覆盖现有配置。"
    else:
        display_status = "missing" if known_display else "blocked"
        display_detail = ("无物理显示输出，需要配置已管理的虚拟显示。" if known_display else
                          "无显示输出且 Xorg 或 monitors.xml 不是已知基线；不会覆盖。")
    cap("display", "桌面显示输出", display_status, str(monitor_count) if monitor_count is not None and gnome42 else "", display_detail)

    if not supported:
        keyring_status, keyring_detail = "unknown", "系统或桌面不受策略支持，未确认登录密钥环状态。"
    elif not gnome42:
        keyring_status, keyring_detail = "ok", "使用当前登录会话的密钥环；不安装 Jetson GNOME 42 专用解锁组件。"
    else:
        locked = found.get("keyring_locked")
        unlocked = locked == "0"
        present = found.get("unlock_present") == "1"
        if locked not in ("0", "1"):
            keyring_status, keyring_detail = "unknown", "无法读取登录密钥环锁定状态；不会在状态未知时执行。"
        elif unlocked and present:
            keyring_status, keyring_detail = "ok", "密钥环已解锁且开机解锁组件已安装。"
        elif not unlocked:
            keyring_status, keyring_detail = "missing", "密钥环已锁定，远程桌面无法保存登录凭据。"
        else:
            keyring_status, keyring_detail = "missing", "密钥环已解锁，但缺少已管理的开机解锁组件。"
    cap("keyring", "登录密钥环", keyring_status, found.get("keyring_locked", "") if gnome42 else "", keyring_detail)

    installed = found.get("installed") == "1"
    remote_caps = [item for item in caps if item["id"] not in ("system", "desktop", "display", "keyring")]
    remote_ready = bool(supported and all(item["status"] == "ok" for item in remote_caps)
                        and display_status == "ok" and keyring_status == "ok")
    broken_component = installed and found.get("grdctl") == "0"
    remote_known = all(item["status"] in ("ok", "missing") for item in remote_caps)
    local_known = display_status in ("ok", "missing") and keyring_status in ("ok", "missing")
    can_prepare = bool(supported and not remote_ready and not broken_component and remote_known and local_known)
    display_blocked = gnome42 and display_status == "blocked"
    keyring_blocked = gnome42 and keyring_status == "unknown"
    if supported and display_blocked and physical:
        warnings.append("检测到物理显示器接入，但显示输出未正常显示或配置不在受管基线；自动准备会停止，不会覆盖显示配置。")
    elif supported and display_blocked:
        warnings.append("显示配置不在已知基线，自动准备会停止且不会重启图形会话。")
    if supported and gnome42 and monitor_count is None:
        warnings.append("无法读取显示输出数，自动准备会停止且不会修改显示配置。")
    if supported and keyring_blocked:
        warnings.append("无法确认登录密钥环状态，自动准备会停止。")
    if supported and broken_component:
        warnings.append("远程桌面软件包已安装，但缺少 grdctl 配置工具；自动准备不会重装或修改该软件包，请先修复软件源中的组件。")
    if supported and not remote_known and not broken_component:
        warnings.append("存在无法读取的远程桌面能力；重新体检并确认状态前不会执行准备动作。")
    selected = can_prepare
    reasons = {
        "install": "软件包已安装，无需操作。" if installed else "缺少远程桌面软件包。" if supported else "系统不受当前策略支持。",
        "keyring": ("不适用：不是 Jetson GNOME 42 Xorg 适配基线。" if not gnome42 else "解锁组件存在且密钥环已解锁。" if keyring_status == "ok" else "状态未知，需要重新体检。" if keyring_status == "unknown" else "需要启用密钥环开机恢复。"),
        "display": ("不适用：不是 Jetson GNOME 42 Xorg 适配基线。" if not gnome42 else "已有显示输出，无需配置。" if display_status == "ok" else "显示基线未知或未就绪，不会执行。" if display_status == "blocked" else "状态未知，需要重新体检。" if display_status == "unknown" else "检测到物理显示器接入，恢复本程序写入前的原厂显示配置。" if restore_display else "无显示输出且属于已知可恢复基线。"),
        "configure": "系统不受当前策略支持。" if not supported else "远端远程桌面能力已满足。" if remote_ready else "有未满足的能力，确保 TLS、非仅查看和远程桌面启用。" if selected else "存在阻断项，不会修改配置。",
        "credentials": "系统不受当前策略支持。" if not supported else "无需更改凭据；连接时仍由 RDP 客户端验证密码。" if remote_ready else "为本次会话更新远程桌面凭据。" if selected else "存在阻断项，不会更新凭据。",
        "start": "系统不受当前策略支持。" if not supported else "服务已运行且监听正常。" if remote_ready else "使配置生效并重启用户级服务。" if selected else "存在阻断项，不会重启服务。",
    }
    chosen = {"install": selected and not installed, "keyring": selected and gnome42 and keyring_status == "missing",
              "display": selected and gnome42 and display_status == "missing", "configure": selected,
              "credentials": selected, "start": selected}
    actions = [dict(item, selected=bool(chosen[item["id"]]), reason=reasons[item["id"]]) for item in POLICY["actions"]]
    port_blocked = remote_ready and port_reachable is False
    ready = remote_ready and port_reachable is True
    if port_blocked:
        warnings.append("远端服务已就绪，但本机无法连接 3389；TCP 探测不等同于 RDP 握手，请检查网络、防火墙或端口转发。")
    if not supported:
        summary = "当前系统或桌面尚未被策略支持，未修改设备。"
    elif port_blocked:
        summary = "设备本地能力已就绪，但本机无法连接 3389。请检查网络、防火墙或端口映射；重复准备不会修改设备。"
    elif remote_ready and port_reachable is True:
        summary = "远端服务、TLS、监听及所需显示/密钥环检查通过；本机 3389 端口可达。尚需 RDP 客户端完成登录握手。"
    elif remote_ready:
        summary = "远端服务、TLS、监听及所需显示/密钥环检查通过；尚需确认本机到 3389 的网络可达性，并由 RDP 客户端完成登录握手。"
    elif not can_prepare:
        summary = "存在自动准备不会越过的阻断项，请先处理警告后重新体检。"
    else:
        summary = "发现未满足的能力；仅准备计划中标记的动作，不重新执行已确认可跳过的动作。"
    return {"profile": profile["id"] if profile else "unsupported", "supported": bool(supported),
            "remoteReady": remote_ready, "ready": bool(ready), "portReachable": port_reachable,
            "summary": summary, "capabilities": caps, "actions": actions, "warnings": warnings,
            "canPrepare": can_prepare}
