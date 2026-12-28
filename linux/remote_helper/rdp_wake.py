"""Unlock a locked X11 GNOME desktop over SSH before starting standard RDP.

Password is sent to the remote helper only on stdin. Every failure is a short
status token and never prevents the normal FreeRDP launch from being attempted.
"""
from __future__ import annotations

import base64
import socket
from typing import Callable

from .rdp_wake_script import UNLOCK_SCRIPT

_KNOWN_TOKENS = {
    "UNLOCKED", "ALREADY_UNLOCKED", "NO_GRAPHICAL_SESSION", "LOCKED_UNSUPPORTED",
    "LOCKED_NO_PASSWORD", "LOCKED_UNSUPPORTED_KEY", "LOCKED_DISPLAY_UNAVAILABLE",
    "LOCKED_UNLOCK_FAILED", "ERROR",
}


def build_remote_command() -> str:
    encoded = base64.b64encode(UNLOCK_SCRIPT.encode("utf-8")).decode("ascii")
    return "python3 -c 'import base64;exec(base64.b64decode(\"" + encoded + "\").decode(\"utf-8\"))'"


def parse_result(output: str | None, exit_status: int) -> str:
    if output:
        for line in reversed(output.splitlines()):
            token = line.strip()
            if token in _KNOWN_TOKENS:
                return token
    return "PYTHON_UNAVAILABLE" if exit_status == 127 else "WAKE_UNAVAILABLE"


class RdpDesktopWake:
    def __init__(self, *, reachable: Callable[[str], bool] | None = None,
                 execute: Callable[[str, str, str], str] | None = None):
        self._reachable = reachable or self._ssh_reachable
        self._execute = execute or self._execute_over_ssh

    @staticmethod
    def _ssh_reachable(host: str) -> bool:
        try:
            with socket.create_connection((host.strip("[]"), 22), timeout=0.65):
                return True
        except OSError:
            return False

    @staticmethod
    def _execute_over_ssh(host: str, username: str, password: str) -> str:
        try:
            import paramiko
        except ImportError:
            return "PARAMIKO_UNAVAILABLE"
        client = paramiko.SSHClient()
        client.set_missing_host_key_policy(paramiko.AutoAddPolicy())
        try:
            try:
                client.connect(host, port=22, username=username, password=password, timeout=3,
                               banner_timeout=3, auth_timeout=3, look_for_keys=False, allow_agent=False)
            except paramiko.AuthenticationException:
                return "SSH_AUTH_FAILED"
            except (paramiko.SSHException, OSError, EOFError):
                return "SSH_ERROR"
            try:
                stdin, stdout, _stderr = client.exec_command(build_remote_command(), timeout=12)
                stdin.write(password + "\n")
                stdin.flush()
                stdin.channel.shutdown_write()
                output = stdout.read().decode("utf-8", "replace")
                status = stdout.channel.recv_exit_status()
                return parse_result(output, status)
            except (paramiko.SSHException, OSError, EOFError):
                return "WAKE_UNAVAILABLE"
        finally:
            try:
                client.close()
            except Exception:
                pass

    def try_wake(self, host: str, username: str, password: str) -> str:
        if not (host or "").strip() or not (username or "").strip() or not password:
            return "SKIPPED_NO_SAVED_PASSWORD"
        try:
            if not self._reachable(host):
                return "SSH_UNAVAILABLE"
            result = self._execute(host, username, password)
            return result if isinstance(result, str) else "WAKE_UNAVAILABLE"
        except Exception:
            return "SSH_ERROR"
