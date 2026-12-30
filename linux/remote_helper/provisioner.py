"""SSH preparation for regular Ubuntu desktops and Jetson Orin NX / Nano headless baselines.

The shell scripts and headless helpers are extracted from the Windows
implementation so both clients execute the same pinned remote logic. Unknown
bare-metal display configurations are rejected before any change.
"""

from __future__ import annotations

import base64
import hashlib
import hmac
import io
import json
import os
import re
import secrets
import socket
import threading
import time
import traceback
from pathlib import Path
from typing import Any, Callable

from .backend import BackendError
from . import headless, provisioning


class ProvisionFailure(Exception):
    def __init__(self, code: str, message: str):
        super().__init__(message)
        self.code = code


class PrepareJob:
    def __init__(self, job_id: str, record_id: str):
        self.id = job_id
        self.record_id = record_id
        self.status = "running"
        self.stage = "detect"
        self.message = "正在连接设备并检查环境…"
        self.error: dict[str, str] | None = None
        self.launch: dict[str, Any] | None = None
        self._gate = threading.RLock()

    def progress(self, stage: str, message: str) -> None:
        with self._gate:
            self.stage = stage
            self.message = message

    def succeed(self, message: str, launch: dict[str, Any]) -> None:
        with self._gate:
            self.status = "succeeded"
            self.stage = "verify"
            self.message = message
            self.launch = launch

    def fail(self, code: str, message: str) -> None:
        with self._gate:
            self.status = "failed"
            self.error = {"code": code, "message": message}

    def public(self) -> dict[str, Any]:
        with self._gate:
            value: dict[str, Any] = {"id": self.id, "recordId": self.record_id, "status": self.status,
                                     "stage": self.stage, "message": self.message}
            if self.error is not None:
                value["error"] = dict(self.error)
            if self.launch is not None:
                value["launch"] = self.launch
            return value


class _HostKeyPolicy:
    """Trust-on-first-use with a per-machine pin stored in the private data directory."""

    def __init__(self, owner: "SshProvisioner", host: str):
        self.owner = owner
        self.host = host
        self.fingerprint = ""
        self.pinned_before = ""

    def missing_host_key(self, _client: Any, _hostname: str, key: Any) -> None:
        fingerprint = "SHA256:" + base64.b64encode(hashlib.sha256(key.asbytes()).digest()).decode("ascii").rstrip("=")
        self.fingerprint = fingerprint
        known = self.owner.host_keys.get(self.host)
        if known is not None:
            if not hmac.compare_digest(str(known), fingerprint):
                raise ProvisionFailure("SSH_HOST_KEY_CHANGED", "设备的 SSH 主机指纹与本机记录的不一致，已停止准备。若确认设备已重装系统，请删除本机的 SSH 指纹记录后再试。")
            self.pinned_before = str(known)
        else:
            # MissingHostKeyPolicy is only installed after the caller agreed to
            # TOFU semantics for this machine-private pin store.
            self.pinned_before = ""


class SshProvisioner:
    SSH_PORT = 22

    def __init__(self, data_dir: str | os.PathLike[str]):
        self.data_dir = Path(data_dir)
        self.pin_path = self.data_dir / "ssh_host_keys.json"
        self.script_dir = Path(__file__).resolve().parent / "scripts"
        for name in ("detect.sh", "install.sh", "configure.sh", "credentials.sh", "start.sh"):
            if not (self.script_dir / name).is_file():
                raise RuntimeError("缺少远程准备脚本：" + name)
        self.host_keys: dict[str, str] = {}
        try:
            if self.pin_path.exists():
                loaded = json.loads(self.pin_path.read_text(encoding="utf-8"))
                if isinstance(loaded, dict):
                    self.host_keys = {str(k): str(v) for k, v in loaded.items()}
        except Exception as exc:
            raise RuntimeError("无法读取 SSH 主机指纹记录：" + str(exc)) from exc
        self._pin_gate = threading.Lock()
        self._jobs_gate = threading.RLock()
        self._jobs: dict[str, PrepareJob] = {}
        self._on_success: Callable[[str], dict[str, Any]] | None = None
        self._on_attempt: Callable[..., None] | None = None

    def set_completion(self, callback: Callable[[str], dict[str, Any]]) -> None:
        self._on_success = callback

    def set_attempt_observer(self, callback: Callable[..., None]) -> None:
        self._on_attempt = callback

    def has_active(self, record_id: str) -> bool:
        with self._jobs_gate:
            return any(job.record_id == record_id and job.status == "running" for job in self._jobs.values())

    def get(self, job_id: str) -> PrepareJob | None:
        with self._jobs_gate:
            return self._jobs.get(job_id)

    def _pin(self, host: str, fingerprint: str) -> None:
        with self._pin_gate:
            self.host_keys[host] = fingerprint
            temporary = self.data_dir / (".ssh_host_keys." + secrets.token_hex(4))
            try:
                fd = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_NOFOLLOW", 0), 0o600)
                with os.fdopen(fd, "w", encoding="utf-8") as stream:
                    json.dump(self.host_keys, stream, indent=2)
                    stream.flush()
                    os.fsync(stream.fileno())
                os.replace(temporary, self.pin_path)
            finally:
                try:
                    temporary.unlink()
                except OSError:
                    pass

    def start(self, public_record: dict[str, Any], password: str, raw_record: dict[str, Any]) -> PrepareJob:
        record_id = str(public_record["id"])
        with self._jobs_gate:
            if any(job.record_id == record_id and job.status == "running" for job in self._jobs.values()):
                raise BackendError(409, "PREPARE_IN_PROGRESS", "该连接正在准备远程桌面，请等待当前任务完成。")
            job = PrepareJob("p-" + secrets.token_hex(8), record_id)
            self._jobs[job.id] = job
        values = {"host": public_record["host"], "port": int(public_record["port"]),
                  "username": public_record["username"].strip(), "password": password}
        threading.Thread(target=self._run, args=(job, values), name="rh-prepare", daemon=True).start()
        return job

    def diagnose(self, host: str, port: int, username: str, password: str) -> dict[str, Any]:
        """Read-only capability check. It never invokes installation or configuration."""
        if port != 3389:
            raise ProvisionFailure("UNSUPPORTED_RDP_PORT", "能力体检仅使用默认 RDP 端口 3389。")
        if not password or any(ch in password for ch in "\r\n\0"):
            raise ProvisionFailure("INVALID_PASSWORD", "体检需要保存不含换行符或空字符的设备密码。")
        try:
            import paramiko
        except ImportError as exc:
            raise ProvisionFailure("SSH_UNAVAILABLE", "本机缺少 Python SSH 组件（python3-paramiko），无法体检。") from exc
        client = paramiko.SSHClient()
        policy = _HostKeyPolicy(self, host)
        client.set_missing_host_key_policy(policy)
        temporary: list[str] = []
        connected = False
        try:
            try:
                client.connect(hostname=host, port=self.SSH_PORT, username=username, password=password,
                               timeout=15, banner_timeout=15, auth_timeout=15, look_for_keys=False,
                               allow_agent=False)
                connected = True
            except paramiko.AuthenticationException as exc:
                raise ProvisionFailure("SSH_AUTH_FAILED", "SSH 登录失败。请检查设备的用户名和已保存密码，并确认设备允许密码方式登录 22 端口。") from exc
            except (paramiko.SSHException, OSError, EOFError) as exc:
                raise ProvisionFailure("SSH_UNREACHABLE", "无法通过 SSH 连接到设备（22 端口）。请确认设备在线、网络可达且 SSH 服务已开启。") from exc
            if policy.fingerprint and not policy.pinned_before:
                self._pin(host, policy.fingerprint)
            detect_path = self._upload(client, temporary, "detect.sh")
            code, output = self._exec(client, "bash " + self._quote(detect_path), 20)
            found = self._parse_detection(output)
            error = found.get("ERR", "")
            if error:
                if error in ("OS_UNSUPPORTED", "OS_VERSION", "NO_OS_RELEASE"):
                    return provisioning.unsupported_report("自动准备目前仅支持 Ubuntu 22.04 / 24.04 的 GNOME 桌面。")
                raise ProvisionFailure("PREPARE_FAILED", "无法识别设备当前的桌面环境，未修改设备。")
            if code != 0 or "installed" not in found or "rdp_port" not in found or "desktop_checked" not in found:
                raise ProvisionFailure("PREPARE_FAILED", "无法检查设备当前的桌面环境，未修改设备。")
            reachable = self._port_open(host, port, 1.2)
            return provisioning.build_report(found, reachable, found.get("desktop_checked") == "1")
        finally:
            try:
                if connected and temporary:
                    self._exec(client, "rm -f " + " ".join(self._quote(p) for p in temporary), 5)
            except Exception:
                pass
            try:
                client.close()
            except Exception:
                pass

    def _run(self, job: PrepareJob, values: dict[str, Any]) -> None:
        started = time.monotonic()
        prepared = False
        try:
            message = self._prepare(job, values["host"], values["port"], values["username"], values["password"])
            prepared = True
            if self._on_success is None:
                raise ProvisionFailure("PREPARE_FAILED", "本机后台缺少连接回调，未能打开远程桌面。")
            launch = self._on_success(job.record_id)
            job.succeed(message, launch)
            self._report_attempt(job.record_id, True, None, None, started, "prepare")
        except ProvisionFailure as exc:
            job.fail(exc.code, str(exc))
            self._report_attempt(job.record_id, False, exc.code, job.stage, started, "prepare")
        except BackendError as exc:
            job.fail(exc.code, str(exc))
            stage = "launch" if prepared else job.stage
            self._report_attempt(job.record_id, False, exc.code, stage, started, "prepare")
        except Exception:
            traceback.print_exc()
            job.fail("PREPARE_FAILED", "准备远程桌面时发生错误，设备可能只完成了部分配置。请查看本机日志后重试。")
            stage = "launch" if prepared else job.stage
            self._report_attempt(job.record_id, False, "CONNECT_FAILED" if prepared else "PREPARE_FAILED",
                                 stage, started, "prepare")

    def _report_attempt(self, record_id: str, success: bool, code: str | None, stage: str | None,
                        started: float, mode: str) -> None:
        if self._on_attempt is None:
            return
        try:
            self._on_attempt(record_id, success, code, stage, max(0, int((time.monotonic() - started) * 1000)), mode)
        except Exception:
            # Diagnostics are optional history and must never alter the job result.
            pass

    @staticmethod
    def _quote(value: str) -> str:
        return "'" + value.replace("'", "'\"'\"'") + "'"

    def _prepare(self, job: PrepareJob, host: str, port: int, username: str, password: str) -> str:
        if port != 3389:
            raise ProvisionFailure("UNSUPPORTED_RDP_PORT", "自动准备仅使用默认 RDP 端口 3389。")
        if not password or any(ch in password for ch in "\r\n\0"):
            raise ProvisionFailure("INVALID_PASSWORD", "自动准备需要保存不含换行符或空字符的设备密码。")
        try:
            import paramiko
        except ImportError as exc:
            raise ProvisionFailure("SSH_UNAVAILABLE", "本机缺少 Python SSH 组件（python3-paramiko），无法自动准备远程桌面。") from exc
        client = paramiko.SSHClient()
        policy = _HostKeyPolicy(self, host)
        client.set_missing_host_key_policy(policy)
        channel: Any = None
        temporary: list[str] = []
        connected = False
        try:
            job.progress("detect", "正在通过 SSH 检查系统与远程桌面状态…")
            try:
                client.connect(hostname=host, port=self.SSH_PORT, username=username, password=password,
                               timeout=15, banner_timeout=15, auth_timeout=15, look_for_keys=False,
                               allow_agent=False)
                connected = True
            except ProvisionFailure:
                raise
            except paramiko.AuthenticationException as exc:
                raise ProvisionFailure("SSH_AUTH_FAILED", "SSH 登录失败。请检查设备的用户名和已保存密码，并确认设备允许密码方式登录 22 端口。") from exc
            except (paramiko.SSHException, OSError, EOFError) as exc:
                if policy.fingerprint and not policy.pinned_before and isinstance(exc, paramiko.SSHException):
                    pass
                raise ProvisionFailure("SSH_UNREACHABLE", "无法通过 SSH 连接到设备（22 端口）。请确认设备在线、网络可达且 SSH 服务已开启。") from exc
            if policy.fingerprint and not policy.pinned_before:
                self._pin(host, policy.fingerprint)

            detect_path = self._upload(client, temporary, "detect.sh")
            code, output = self._exec(client, "bash " + self._quote(detect_path), 20)
            found = self._parse_detection(output)
            error = found.get("ERR", "")
            if error:
                if error in ("OS_UNSUPPORTED", "OS_VERSION", "NO_OS_RELEASE"):
                    raise ProvisionFailure("UNSUPPORTED_SYSTEM", "自动准备目前仅支持 Ubuntu 22.04 / 24.04 的 GNOME 桌面。")
                if error in ("NO_DESKTOP_SESSION", "NO_DBUS", "NO_GNOME_SESSION"):
                    raise ProvisionFailure("NO_GNOME_SESSION", "没有检测到设备上已登录的 GNOME 桌面会话。请先登录 Ubuntu 桌面，再重试连接。")
                raise ProvisionFailure("PREPARE_FAILED", "无法识别设备当前的桌面环境，未做任何修改。")
            if code != 0 or "installed" not in found or "rdp_port" not in found:
                raise ProvisionFailure("PREPARE_FAILED", "无法检查设备当前的桌面环境，未做任何修改。")
            if found.get("desktop_checked") != "1":
                raise ProvisionFailure("NO_GNOME_SESSION", "没有检测到设备上已登录的 GNOME 桌面会话。请先登录 Ubuntu 桌面，再重试连接。")
            report = provisioning.build_report(found)
            if not report["supported"]:
                raise ProvisionFailure("UNSUPPORTED_SYSTEM", "自动准备目前仅支持 Ubuntu 22.04 / 24.04 的 GNOME 桌面。")
            selected = {item["id"]: bool(item["selected"]) for item in report["actions"]}
            if report["remoteReady"]:
                if not self._port_open(host, port, 1.2):
                    raise ProvisionFailure("RDP_PORT_BLOCKED", "设备上的远程桌面服务和监听已就绪，但本机无法连接 3389。请检查网络、防火墙或端口映射；未重复修改设备。")
                job.progress("verify", "远端服务能力已满足，3389 端口可达")
                return "远程桌面已就绪，无需修改设备；登录仍需 RDP 客户端验证"
            installed = found["installed"] == "1"
            thor_baseline = found.get("thor") == "1"
            # Thor (T5000) uses Ubuntu 24.04 / GNOME Remote Desktop 46 on Xorg.  Only
            # the fixed Orin NX / Nano baseline may receive GDM, Xorg and keyring changes.
            gnome42_on_jetson = provisioning.is_gnome42_candidate(found)
            if installed and found.get("grdctl") != "1":
                raise ProvisionFailure("RDP_CONFIGURE_FAILED", "设备已安装远程桌面组件，但缺少 grdctl 配置工具，无法自动准备。")
            uid = 0
            monitor_count = -1
            needs_headless_display = False
            needs_keyring = False
            restore_display = False
            if gnome42_on_jetson:
                uid_text = found.get("uid", "")
                if not re.fullmatch(r"[0-9]+", uid_text) or not 0 < int(uid_text) <= 2147483647:
                    raise ProvisionFailure("PREPARE_FAILED", "无法确认 Jetson 上的桌面用户，未做任何修改。")
                uid = int(uid_text)
                if found.get("gdm_ready") != "1":
                    raise ProvisionFailure("HEADLESS_GDM_UNSUPPORTED", "这台 Jetson 未处于自动登录的 Xorg 基线，未做任何修改。请先按设备基线配置该用户的 GDM 自动登录和 Xorg 会话，再重试。")
                locked = found.get("keyring_locked")
                if locked not in ("0", "1"):
                    raise ProvisionFailure("KEYRING_UNAVAILABLE", "无法读取 Jetson 的登录密钥环状态，未做任何修改。请确认桌面已登录且用户会话总线可用后重试。")
                physical_display = found.get("physical_display") == "1"
                xorg_state = found.get("xorg_state", "")
                monitors_state = found.get("monitors_xml", "")
                known_display = xorg_state in ("stock", "managed") and monitors_state in ("absent", "managed")
                restore_display = (physical_display and (xorg_state == "managed" or monitors_state == "managed")
                                   and known_display)
                if not restore_display:
                    count_text = found.get("monitor_count", "")
                    if not re.fullmatch(r"[0-9]+", count_text) or int(count_text) > 2147483647:
                        raise ProvisionFailure("HEADLESS_DISPLAY_PROBE_FAILED", "无法读取 Jetson 的 xrandr 显示输出状态，未做任何修改。请确认当前是已登录的 Xorg 桌面会话。")
                    monitor_count = int(count_text)
                if not physical_display and monitor_count == 0 and not known_display:
                    raise ProvisionFailure("HEADLESS_DISPLAY_UNSUPPORTED", "检测到 Jetson 无可用显示输出，但 Xorg 或 monitors.xml 不是已知基线，未做任何修改。仅自动处理原厂 Xorg 且原先没有 monitors.xml 的无屏设备。")
                needs_headless_display = selected.get("display", False)
                needs_keyring = selected.get("keyring", False)
            if not selected.get("configure"):
                raise ProvisionFailure("PREPARE_BLOCKED", "存在当前策略不会越过的阻断项，未修改设备。请先处理体检警告后重试。")
            needs_install = selected.get("install", False)

            channel = client.invoke_shell(width=200, height=50)
            channel.settimeout(0.25)
            if self._shell(channel, "stty -echo", 10) != 0:
                raise ProvisionFailure("PREPARE_FAILED", "无法为远端凭据输入关闭终端回显，已停止自动准备。")
            needs_sudo = needs_install or needs_keyring or needs_headless_display
            if needs_sudo and self._shell(channel, "sudo -S -p '' -v", 10, password) != 0:
                raise ProvisionFailure("SUDO_DENIED", "无法取得设备的 sudo 权限。请检查该用户的 sudo 权限和已保存密码。")
            if needs_install:
                job.progress("install", "正在安装 GNOME 远程桌面，可能需要几分钟…")
                install_path = self._upload(client, temporary, "install.sh")
                rc = self._shell(channel, "sudo -n env DEBIAN_FRONTEND=noninteractive bash " + self._quote(install_path), 600)
                if rc != 0:
                    raise ProvisionFailure("PACKAGE_INSTALL_FAILED", "GNOME 远程桌面组件安装失败。请确认设备有可用的 Ubuntu 软件源，或稍后重试。")
            if gnome42_on_jetson:
                if needs_keyring:
                    job.progress("keyring", "正在准备并解锁设备登录密钥环…")
                    keyring_path = self._upload_content(client, temporary, headless.build_install_keyring(uid))
                    rc = self._shell(channel, "sudo -n bash " + self._quote(keyring_path), 130, password)
                    if rc != 0:
                        if rc == 61:
                            raise ProvisionFailure("KEYRING_EXISTING_UNKNOWN", "设备已有不同的密钥环恢复文件或权限异常，未覆盖它们。请先按设备文档检查已有解锁组件，再重试。")
                        if rc == 65:
                            raise ProvisionFailure("KEYRING_UNLOCK_FAILED", "未能解锁设备的登录密钥环，未修改显示配置。请确认保存的设备密码与登录密钥环密码一致；本机已解锁过密钥环时，可先在设备上更改密钥环密码后重试。")
                        raise ProvisionFailure("KEYRING_INSTALL_FAILED", "未能安装登录密钥环恢复组件，未修改显示配置。请检查设备上 systemd、python3 与 D-Bus 是否正常。")
                if needs_headless_display:
                    if restore_display:
                        job.progress("display", "检测到实体显示器，正在恢复原厂 Xorg 与桌面显示布局…")
                        restore_display_path = self._upload_content(client, temporary, headless.build_restore_display(uid))
                        rc = self._shell(channel, "sudo -n bash " + self._quote(restore_display_path), 60)
                        if rc != 0:
                            raise ProvisionFailure("DISPLAY_RESTORE_FAILED", "未能恢复 Jetson 的原厂显示配置，未重启图形会话（校验码 " + str(rc) + "）。请检查设备是否仍为本程序写入的已知基线，且原厂备份完好。")
                    else:
                        job.progress("display", "正在配置 Jetson 虚拟显示，准备重启图形会话…")
                        display_path = self._upload_content(client, temporary, headless.build_configure_display(uid))
                        rc = self._shell(channel, "sudo -n bash " + self._quote(display_path), 60)
                        if rc != 0:
                            raise ProvisionFailure("HEADLESS_DISPLAY_CONFIG_FAILED", "未能安全写入 Jetson 无屏显示基线，未重启图形会话（校验码 " + str(rc) + "）。请检查设备基线或已有自定义显示配置；本程序不会覆盖未知配置。")
                        monitors_path = self._upload_content(client, temporary, headless.build_configure_monitors(uid))
                        rc = self._shell(channel, "bash " + self._quote(monitors_path), 20)
                        if rc != 0:
                            raise ProvisionFailure("HEADLESS_MONITORS_CONFIG_FAILED", "未能写入 Jetson 虚拟显示的桌面布局，未重启图形会话（校验码 " + str(rc) + "）。请检查用户配置目录权限或已有的自定义显示布局；本程序不会覆盖未知配置。")
                    job.progress("display", "原厂显示配置已恢复，正在重启图形会话并等待实体显示器输出就绪…" if restore_display else "无屏显示配置已写入，正在重启图形会话并等待虚拟显示就绪…")
                    rc = self._shell(channel, "sudo -n systemctl restart gdm3", 60)
                    if rc != 0:
                        raise ProvisionFailure("DISPLAY_RESTART_FAILED", "原厂显示配置已恢复，但重启 GDM 失败。备份位于 /var/backups/remote-helper/headless-gnome42，请检查设备图形会话后重试。" if restore_display else "无屏显示配置已写入，但重启 GDM 失败。备份位于 /var/backups/remote-helper/headless-gnome42，请检查设备图形会话后重试。")
                    wait_path = self._upload_content(client, temporary, headless.WaitForDisplayScript)
                    rc = self._shell(channel, "bash " + self._quote(wait_path), 65)
                    if rc != 0:
                        raise ProvisionFailure("DISPLAY_NOT_READY", "原厂显示配置已恢复，但自动登录后的图形会话或实体显示器输出未就绪。请检查 HDMI 线缆与显示器，并等待设备完成登录后重试；原配置备份位于 /var/backups/remote-helper/headless-gnome42。" if restore_display else "无屏显示配置已写入，但自动登录后的图形会话或虚拟显示未就绪。请等待设备完成登录后重试；原配置备份位于 /var/backups/remote-helper/headless-gnome42。")
                    job.progress("keyring", "正在为新图形会话恢复登录密钥环…")
                    restore_path = self._upload_content(client, temporary, headless.RestoreKeyringScript)
                    rc = self._shell(channel, "sudo -n bash " + self._quote(restore_path), 110)
                    if rc != 0:
                        raise ProvisionFailure("KEYRING_RESTORE_FAILED", "原厂显示配置已恢复，但图形会话重启后未能恢复登录密钥环。请确认保存的设备密码与登录密钥环密码一致，然后重试连接。" if restore_display else "无屏显示已配置，但图形会话重启后未能恢复登录密钥环。请确认保存的设备密码与登录密钥环密码一致，然后重试连接。")
            if selected.get("configure"):
                job.progress("configure", "正在配置远程桌面登录与 TLS…" if installed else "正在启用远程桌面、保护连接并设置登录账户…")
                configure_path = self._upload(client, temporary, "configure.sh")
                if self._shell(channel, "bash " + self._quote(configure_path), 90) != 0:
                    raise ProvisionFailure("RDP_CONFIGURE_FAILED", "未能完成远程桌面配置。请确认当前登录的 GNOME 桌面会话仍然有效。")
            if selected.get("credentials"):
                credentials_path = self._upload(client, temporary, "credentials.sh")
                if self._shell(channel, "bash " + self._quote(credentials_path) + " " + self._quote(username), 30, password) != 0:
                    raise ProvisionFailure("RDP_CONFIGURE_FAILED", "未能设置远程桌面登录账户。请确认当前 GNOME 会话有效且设备的密钥环已解锁。")
            if selected.get("start"):
                job.progress("start", "正在启动远程桌面服务…")
                start_path = self._upload(client, temporary, "start.sh")
                if self._shell(channel, "bash " + self._quote(start_path), 90) != 0:
                    raise ProvisionFailure("RDP_START_FAILED", "远程桌面服务启动失败。设备的桌面会话可能已退出，请重新登录桌面后再试。")
            job.progress("verify", "正在确认远程桌面端口已就绪…")
            for _ in range(30):
                if self._port_open(host, port, 1.2):
                    if gnome42_on_jetson:
                        return "远程桌面及所需的显示与登录环境已准备，3389 端口已接受连接；登录仍需 RDP 客户端验证"
                    if thor_baseline:
                        return "Jetson AGX Thor 的远程桌面已配置，3389 端口已接受连接；请使用 RDP 客户端登录"
                    return "远程桌面已安装并启用，3389 端口已接受连接；请使用 RDP 客户端登录" if not installed else "远程桌面已配置，3389 端口已接受连接；请使用 RDP 客户端登录"
                time.sleep(0.3)
            raise ProvisionFailure("RDP_NOT_READY", "远程桌面服务已启动，但 3389 端口尚未接受连接。请确认设备的 GNOME 桌面仍处于登录状态后重试。")
        finally:
            try:
                if connected and temporary:
                    self._exec(client, "rm -f " + " ".join(self._quote(p) for p in temporary), 5)
            except Exception:
                pass
            try:
                if channel is not None:
                    channel.close()
            except Exception:
                pass
            try:
                client.close()
            except Exception:
                pass

    @staticmethod
    def _parse_detection(output: str) -> dict[str, str]:
        found: dict[str, str] = {}
        for raw in output.splitlines():
            line = raw.strip()
            if line.startswith("ERR:"):
                found["ERR"] = line[4:].strip()
            elif line.startswith("DETECT "):
                for part in line[7:].split():
                    if "=" in part:
                        key, value = part.split("=", 1)
                        found[key] = value
        return found

    @staticmethod
    def _exec(client: Any, command: str, timeout: int) -> tuple[int, str]:
        _, stdout, stderr = client.exec_command(command, timeout=timeout)
        stdout.channel.settimeout(timeout)
        output = stdout.read().decode("utf-8", "replace")
        code = stdout.channel.recv_exit_status()
        return code, output

    def _upload(self, client: Any, temporary: list[str], filename: str) -> str:
        data = (self.script_dir / filename).read_bytes().replace(b"\r\n", b"\n")
        return self._upload_content(client, temporary, data)

    def _upload_content(self, client: Any, temporary: list[str], content: str | bytes) -> str:
        path = "/tmp/rh-prepare-" + secrets.token_hex(12) + ".sh"
        data = content.encode("utf-8") if isinstance(content, str) else content
        # Write through the exec channel (base64 decoded remotely): no SFTP
        # subsystem is required and the same temporary-script strategy is used
        # as the .NET client.  The scripts contain no account credentials.
        encoded = base64.b64encode(data).decode("ascii")
        command = "umask 077; base64 -d > " + self._quote(path)
        stdin, stdout, stderr = client.exec_command(command, timeout=10)
        stdin.write(encoded + "\n")
        stdin.flush()
        stdin.channel.shutdown_write()
        code = stdout.channel.recv_exit_status()
        if code != 0:
            raise ProvisionFailure("PREPARE_FAILED", "无法上传远程准备脚本，未修改设备。")
        temporary.append(path)
        return path

    @staticmethod
    def _shell(channel: Any, command: str, timeout: int, secret_line: str | None = None) -> int:
        ident = secrets.token_hex(16)
        marker = "__RH_" + ident + "__"
        line = command + "; rc=$?; printf '\\n__%s%s__:%s\\n' 'RH_' '" + ident + "' \"$rc\"\r"
        channel.sendall(line)
        if secret_line is not None:
            time.sleep(0.45)
            channel.sendall(secret_line + "\r")
        output = ""
        deadline = time.monotonic() + timeout
        pattern = re.compile(re.escape(marker) + r":(\d+)\s*\r?\n")
        while time.monotonic() < deadline:
            try:
                if channel.recv_ready():
                    chunk = channel.recv(8192)
                    if not chunk:
                        break
                    output = (output + chunk.decode("utf-8", "replace"))[-131072:]
                    match = pattern.search(output)
                    if match:
                        return int(match.group(1))
                elif channel.closed or channel.exit_status_ready():
                    if not channel.recv_ready():
                        break
                else:
                    time.sleep(0.03)
            except (socket.timeout, TimeoutError):
                continue
        raise ProvisionFailure("PREPARE_TIMEOUT", "设备执行准备步骤超时或 SSH 会话中断，请确认设备网络和桌面会话正常后重试。")

    @staticmethod
    def _port_open(host: str, port: int, timeout: float) -> bool:
        try:
            with socket.create_connection((host, port), timeout=timeout):
                return True
        except OSError:
            return False
