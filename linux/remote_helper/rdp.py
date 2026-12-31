"""Launch the system FreeRDP client without putting passwords in argv."""

from __future__ import annotations

import os
import shutil
import subprocess
import threading
import time
from pathlib import Path


class LaunchError(Exception):
    def __init__(self, message: str, code: str = "LAUNCH_FAILED"):
        super().__init__(message)
        self.code = code


def display_host(host: str) -> str:
    return "[" + host + "]" if ":" in host and not host.startswith("[") else host


class FreeRdpLauncher:
    def __init__(self, log_path: Path, binary: str | None = None):
        self.log_path = log_path
        self.binary = binary
        self._children: list[subprocess.Popen] = []
        self._children_lock = threading.Lock()

    def find_binary(self) -> str:
        candidates = [self.binary, os.environ.get("REMOTE_HELPER_FREERDP"), "xfreerdp", "xfreerdp3", "/usr/bin/xfreerdp"]
        for candidate in candidates:
            if not candidate:
                continue
            found = shutil.which(candidate) if not os.path.isabs(candidate) else candidate
            if found and os.path.isfile(found) and os.access(found, os.X_OK):
                return found
        raise LaunchError("找不到 FreeRDP。请安装 freerdp2-x11（Ubuntu 22.04）或 freerdp3-x11（Ubuntu 24.04）后重试。")

    def reap(self) -> None:
        with self._children_lock:
            self._children = [child for child in self._children if child.poll() is None]

    def _wait_for_child(self, child: subprocess.Popen) -> None:
        """Reap a launched desktop even while the workbench stays open."""
        try:
            child.wait()
        finally:
            with self._children_lock:
                if child in self._children:
                    self._children.remove(child)

    @staticmethod
    def display_arguments(screen: str, multimonitor: bool = False) -> list[str]:
        if screen == "fullscreen":
            return ["/f", "/multimon"] if multimonitor else ["/f"]
        sizes = {"default": "1280x800", "1280x800": "1280x800", "1600x900": "1600x900", "1920x1080": "1920x1080"}
        if screen not in sizes or multimonitor:
            raise ValueError("不支持的 RDP 显示选项。")
        return ["/size:" + sizes[screen]]

    @staticmethod
    def arguments(binary: str, host: str, port: int, username: str, *, has_password: bool = True,
                  screen: str = "default", multimonitor: bool = False) -> list[str]:
        args = [
            binary, "/v:" + display_host(host) + ":" + str(port), "/u:" + username,
            "/cert:tofu", *FreeRdpLauncher.display_arguments(screen, multimonitor),
            "/timeout:20000", "/log-level:INFO",
        ]
        if has_password:
            args.insert(3, "/from-stdin:force")
        return args

    @staticmethod
    def public_command(host: str, port: int, username: str, *, has_password: bool = True,
                       screen: str = "default", multimonitor: bool = False) -> str:
        stdin = " /from-stdin:force" if has_password else ""
        display = " ".join(FreeRdpLauncher.display_arguments(screen, multimonitor))
        return "xfreerdp /v:%s:%s /u:%s%s /cert:tofu %s" % (
            display_host(host), port, username or "（登录时填写）", stdin, display)
    def _prepare_log(self) -> None:
        self.log_path.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
        try:
            if self.log_path.stat().st_size > 4 * 1024 * 1024:
                backup = self.log_path.with_suffix(".log.1")
                self.log_path.replace(backup)
        except FileNotFoundError:
            pass

    def launch(self, host: str, port: int, username: str, password: str,
               *, screen: str = "default", multimonitor: bool = False) -> None:
        if not os.environ.get("DISPLAY") and not os.environ.get("WAYLAND_DISPLAY"):
            raise LaunchError("没有检测到图形桌面（DISPLAY）。请在 Linux 图形会话或 WSLg 中运行 RemoteHelper。")
        if any(ch in password for ch in "\r\n\0"):
            raise LaunchError("Linux 版暂不支持包含换行符或空字符的密码。请修改密码后重试。", "RDP_PASSWORD_UNSUPPORTED")
        binary = self.find_binary()
        self.reap()
        self._prepare_log()
        fd = os.open(self.log_path, os.O_WRONLY | os.O_CREAT | os.O_APPEND, 0o600)
        try:
            with os.fdopen(fd, "wb", buffering=0) as output:
                try:
                    child = subprocess.Popen(
                        self.arguments(binary, host, port, username, has_password=bool(password),
                                       screen=screen, multimonitor=multimonitor),
                        stdin=subprocess.PIPE if password else subprocess.DEVNULL,
                        stdout=output, stderr=subprocess.STDOUT, start_new_session=True, close_fds=True,
                    )
                except OSError as exc:
                    raise LaunchError("无法启动 FreeRDP：%s" % str(exc)[:160]) from exc
                try:
                    if password and child.stdin is not None:
                        try:
                            child.stdin.write((password + "\n").encode("utf-8"))
                        finally:
                            child.stdin.close()
                except (BrokenPipeError, OSError):
                    pass
                try:
                    result = child.wait(timeout=0.45)
                except subprocess.TimeoutExpired:
                    with self._children_lock:
                        self._children.append(child)
                    # Each session is intentionally independent of the workbench
                    # (closing Remote Helper does not end the remote desktop), but
                    # its exit still needs a wait. Reaping only on the next launch
                    # would leave every normally closed session as a zombie.
                    threading.Thread(
                        target=self._wait_for_child, args=(child,),
                        name="rh-freerdp-reaper", daemon=True,
                    ).start()
                    return
                if result != 0:
                    raise LaunchError("FreeRDP 启动后立即退出（退出码 %d）。请检查远程桌面是否开启、账号密码是否正确；详情见 %s" % (result, self.log_path), "RDP_CLIENT_ERROR")
                raise LaunchError("FreeRDP 启动后立即退出（退出码 0）。请查看 %s" % self.log_path, "RDP_CLIENT_ERROR")
        except LaunchError:
            raise
