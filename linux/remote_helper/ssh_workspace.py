"""Interactive SSH terminal and SFTP file transfer for the Linux GTK client.

The WebKit child window talks to :class:`PythonSshWorkspace` over its private
script-message handler.  No port is opened and credentials never reach the
page.  Paramiko is imported only when a session connects.
"""
from __future__ import annotations

import base64
import hashlib
import hmac
import io
import json
import os
import posixpath
import secrets
import shutil
import socket
import stat
import tempfile
import threading
import time
from pathlib import Path
from typing import Any, Callable

from . import ssh_archive
from .ssh_jobs import ArchiveJobsMixin


class SshWorkspaceError(Exception):
    def __init__(self, code: str, message: str):
        super().__init__(message)
        self.code = code


def load_private_key(private_key: str, passphrase: str = "") -> Any:
    """Parse an in-memory PEM/OpenSSH private key without writing it to disk."""
    try:
        import paramiko
        candidates = [getattr(paramiko, name) for name in ("RSAKey", "ECDSAKey", "Ed25519Key", "DSSKey")
                      if hasattr(paramiko, name)]
        for key_type in candidates:
            try:
                return key_type.from_private_key(io.StringIO(private_key), password=passphrase or None)
            except Exception:
                continue
        # Older Paramiko releases only parse PKCS#1 keys directly. Convert a
        # valid PKCS#8 PEM in memory so its RSA/EC/Ed25519 key remains usable.
        try:
            from cryptography.hazmat.primitives import serialization
            from cryptography.hazmat.primitives.asymmetric import ec, ed25519, rsa
            loaded = serialization.load_pem_private_key(
                private_key.encode("utf-8"), password=passphrase.encode("utf-8") if passphrase else None)
            if isinstance(loaded, ec.EllipticCurvePrivateKey):
                converted, key_type = loaded.private_bytes(
                    serialization.Encoding.PEM, serialization.PrivateFormat.TraditionalOpenSSL,
                    serialization.NoEncryption()), paramiko.ECDSAKey
            elif isinstance(loaded, rsa.RSAPrivateKey):
                converted, key_type = loaded.private_bytes(
                    serialization.Encoding.PEM, serialization.PrivateFormat.TraditionalOpenSSL,
                    serialization.NoEncryption()), paramiko.RSAKey
            elif isinstance(loaded, ed25519.Ed25519PrivateKey) and hasattr(paramiko, "Ed25519Key"):
                converted, key_type = loaded.private_bytes(
                    serialization.Encoding.PEM, serialization.PrivateFormat.OpenSSH,
                    serialization.NoEncryption()), paramiko.Ed25519Key
            else:
                raise ValueError("unsupported key")
            return key_type.from_private_key(io.StringIO(converted.decode("ascii")), password=None)
        except Exception:
            pass
    except ImportError:
        pass
    raise SshWorkspaceError("SSH_KEY_INVALID", "无法读取 SSH 私钥，请检查私钥文件格式与口令。")


_SYSTEM_ROOTS = frozenset({
    "/bin", "/boot", "/dev", "/etc", "/lib", "/lib32", "/lib64", "/libx32",
    "/proc", "/root", "/run", "/sbin", "/srv", "/sys", "/usr", "/var",
    "/opt", "/media", "/mnt",
})


class SshEventRelay:
    """Buffer worker events until WebKit has loaded the viewer's scripts."""
    def __init__(self) -> None:
        self._gate = threading.Lock()
        self._loaded = False
        self._closed = False
        self._pending: list[dict[str, Any]] = []

    def deliver(self, event: dict[str, Any], deliver: Callable[[dict[str, Any]], None]) -> None:
        with self._gate:
            if self._closed:
                return
            if not self._loaded:
                self._pending.append(event)
                return
        deliver(event)

    def loaded(self) -> list[dict[str, Any]]:
        with self._gate:
            if self._closed:
                return []
            self._loaded = True
            pending, self._pending = self._pending, []
            return pending

    def close(self) -> None:
        with self._gate:
            self._closed = True
            self._pending.clear()


_HOST_KEY_FROM_OWNER = object()


class _PinPolicy:
    def __init__(self, owner: "PythonSshWorkspace", client: Any, *, host: str | None = None,
                 known: Any = _HOST_KEY_FROM_OWNER):
        self.owner = owner
        self.client = client
        self.host = host or owner.host
        self.known = known

    def missing_host_key(self, _client: Any, _hostname: str, key: Any) -> None:
        fingerprint = "SHA256:" + base64.b64encode(hashlib.sha256(key.asbytes()).digest()).decode("ascii").rstrip("=")
        known = self.owner.host_keys.get(self.host) if self.known is _HOST_KEY_FROM_OWNER else self.known
        if known is not None and not hmac.compare_digest(str(known), fingerprint):
            raise SshWorkspaceError("SSH_HOST_KEY_CHANGED", "设备 SSH 主机指纹已变化，连接被拒绝。")
        if known is None:
            self.client._rh_new_fingerprint = fingerprint


class SshKeyStore:
    """TOFU pins shared with the existing Linux provisioner store."""
    def __init__(self, data_dir: str | os.PathLike[str]):
        self.data_dir = Path(data_dir)
        self.path = self.data_dir / "ssh_host_keys.json"
        self.gate = threading.Lock()
        self.host_keys: dict[str, str] = {}
        try:
            if self.path.exists():
                value = json.loads(self.path.read_text(encoding="utf-8"))
                if isinstance(value, dict):
                    self.host_keys = {str(k): str(v) for k, v in value.items()}
        except Exception as exc:
            raise RuntimeError("无法读取 SSH 主机指纹记录：" + str(exc)) from exc

    def accept(self, host: str, fingerprint: str) -> None:
        if not fingerprint:
            return
        with self.gate:
            already = self.host_keys.get(host)
            if already is not None:
                if not hmac.compare_digest(str(already), fingerprint):
                    raise SshWorkspaceError("SSH_HOST_KEY_CHANGED", "设备 SSH 主机指纹已变化，连接被拒绝。")
                return
            self.host_keys[host] = fingerprint
            tmp = self.data_dir / (".ssh_host_keys." + secrets.token_hex(4))
            try:
                fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_NOFOLLOW", 0), 0o600)
                with os.fdopen(fd, "w", encoding="utf-8") as stream:
                    json.dump(self.host_keys, stream, indent=2)
                    stream.flush()
                    os.fsync(stream.fileno())
                os.replace(tmp, self.path)
            finally:
                try:
                    tmp.unlink()
                except OSError:
                    pass


class _LocalForwardManager:
    """Mirror saved TCP services on 127.0.0.1 through the authenticated SSH transport."""

    def __init__(self, transport: Any, templates: list[dict[str, Any]], log: Callable[[str], None]):
        self._transport = transport
        self._templates = [dict(item) for item in templates]
        self._log = log
        self._lock = threading.Lock()
        self._stop = threading.Event()
        self._listeners: list[socket.socket] = []
        self._active: set[Any] = set()
        self._threads: list[threading.Thread] = []

    @property
    def active(self) -> list[dict[str, Any]]:
        return [{"name": str(item["name"]), "localHost": "127.0.0.1",
                 "localPort": int(item["localPort"]), "remoteHost": str(item["remoteHost"]),
                 "remotePort": int(item["remotePort"])} for item in self._templates]

    def start(self) -> None:
        for item in self._templates:
            if self._stop.is_set():
                break
            name = str(item["name"])
            port = int(item["localPort"])
            listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            try:
                listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
                listener.bind(("127.0.0.1", port))
                listener.listen(16)
                listener.settimeout(0.2)
            except OSError as exc:
                listener.close()
                self.stop()
                self._log("SSH_FORWARD_START_FAILED name=%s port=%d type=%s" % (name, port, type(exc).__name__))
                raise SshWorkspaceError(
                    "SSH_FORWARD_FAILED",
                    "无法启动本地转发“" + name + "”：127.0.0.1:" + str(port) + " 可能已被占用或不允许监听回环端口。",
                ) from exc
            self._listeners.append(listener)
            thread = threading.Thread(target=self._accept_loop, args=(listener, item),
                                      name="rh-ssh-forward-" + str(port), daemon=True)
            self._threads.append(thread)
            thread.start()
        self._log("SSH_FORWARDS_STARTED count=%d" % len(self._templates))

    def _accept_loop(self, listener: socket.socket, item: dict[str, Any]) -> None:
        name = str(item["name"])
        port = int(item["localPort"])
        while not self._stop.is_set():
            try:
                connection, _address = listener.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            if self._stop.is_set():
                connection.close()
                break
            thread = threading.Thread(target=self._relay_connection, args=(connection, item),
                                      name="rh-ssh-forward-stream-" + str(port), daemon=True)
            with self._lock:
                self._threads.append(thread)
            thread.start()
        self._log("SSH_FORWARD_LISTENER_CLOSED name=%s port=%d" % (name, port))

    def _relay_connection(self, connection: socket.socket, item: dict[str, Any]) -> None:
        name = str(item["name"])
        channel: Any = None
        try:
            with self._lock:
                if self._stop.is_set():
                    return
                self._active.add(connection)
            destination = (str(item["remoteHost"]), int(item["remotePort"]))
            channel = self._transport.open_channel("direct-tcpip", destination,
                                                   connection.getsockname(), timeout=10)
            if channel is None:
                raise OSError("channel unavailable")
            try:
                channel.settimeout(0.2)
            except Exception:
                pass
            with self._lock:
                if self._stop.is_set():
                    return
                self._active.add(channel)
            outgoing = threading.Thread(target=self._copy, args=(connection, channel), daemon=True)
            incoming = threading.Thread(target=self._copy, args=(channel, connection), daemon=True)
            incoming.start()
            outgoing.start()
            outgoing.join()
            incoming.join()
        except Exception as exc:
            self._log("SSH_FORWARD_OPEN_FAILED name=%s type=%s" % (name, type(exc).__name__))
        finally:
            with self._lock:
                self._active.discard(connection)
                self._active.discard(channel)
            for resource in (channel, connection):
                if resource is not None:
                    try:
                        resource.close()
                    except Exception:
                        pass

    def _copy(self, source: Any, destination: Any) -> None:
        while not self._stop.is_set():
            try:
                data = source.recv(32768)
            except socket.timeout:
                continue
            except OSError:
                break
            if not data:
                break
            try:
                destination.sendall(data)
            except Exception:
                break
        # Half-close only the write direction so the opposite direction can finish.
        closure = getattr(destination, "shutdown_write", None)
        if callable(closure):
            try:
                closure()
            except Exception:
                pass
        elif isinstance(destination, socket.socket):
            try:
                destination.shutdown(socket.SHUT_WR)
            except OSError:
                pass

    def stop(self) -> None:
        self._stop.set()
        for listener in self._listeners:
            try:
                listener.close()
            except OSError:
                pass
        with self._lock:
            active = list(self._active)
            self._active.clear()
            threads = list(self._threads)
        for resource in active:
            try:
                resource.close()
            except Exception:
                pass
        deadline = time.monotonic() + 1.5
        for thread in threads:
            if thread is threading.current_thread():
                continue
            thread.join(timeout=max(0.0, deadline - time.monotonic()))
        self._listeners = []
        self._log("SSH_FORWARDS_CLOSED count=%d" % len(self._templates))


class PythonSshWorkspace(ArchiveJobsMixin):
    """Own one authenticated transport, shell channel and SFTP client."""
    def __init__(self, host: str, username: str, password: str, data_dir: str | os.PathLike[str],
                  emit: Callable[[dict[str, Any]], None], log: Callable[[str], None] | None = None,
                  *, pick_upload: Callable[[], list[str]] | None = None,
                  pick_download: Callable[[str], str | None] | None = None,
                  pick_folder: Callable[[str], str | None] | None = None,
                  key_store: SshKeyStore | None = None, client_factory: Any = None,
                  private_key: str = "", key_passphrase: str = "",
                  jumps: list[dict[str, Any]] | None = None,
                  forwards: list[dict[str, Any]] | None = None):
        self.host = host.strip("[]")
        self.username = username.strip()
        self._password = password
        self._private_key = private_key
        self._key_passphrase = key_passphrase
        self._jumps = [dict(hop) for hop in (jumps or [])]
        self._forwards = [dict(item) for item in (forwards or [])]
        self._forwarders: _LocalForwardManager | None = None
        self.emit = emit
        self.log = log or (lambda _message: None)
        self.pick_upload = pick_upload or (lambda: [])
        self.pick_download = pick_download or (lambda _name: None)
        self.pick_folder = pick_folder or (lambda _name: None)
        self.key_store = key_store or SshKeyStore(data_dir)
        self.host_keys = self.key_store.host_keys
        self.client_factory = client_factory
        self._gate = threading.RLock()
        self._closed = False
        self._client: Any = None
        self._jump_clients: list[Any] = []
        self._jump_channels: list[Any] = []
        self._shell: Any = None
        self._sftp: Any = None
        self.home = "/"
        self._size = (0, 0)
        self._shell_started = False
        self._cancel: threading.Event | None = None
        self._transfer_busy = False

    # ── lifecycle ─────────────────────────────────────────
    def start(self) -> None:
        threading.Thread(target=self._run_connect, name="rh-ssh-connect", daemon=True).start()

    def _run_connect(self) -> None:
        try:
            self._connect()
            self.emit({"t": "ready", "host": self.host, "alias": self.host,
                       "username": self.username, "home": self.home,
                       "forwards": self._forwarders.active if self._forwarders is not None else []})
            with self._gate:
                cols, rows = self._size
            if cols > 0 and rows > 0:
                self._start_shell(cols, rows)
        except Exception as exc:
            self._emit_failure(exc, "connect")

    def _connect(self) -> None:
        jump_clients: list[Any] = []
        jump_channels: list[Any] = []
        client: Any = None
        sftp: Any = None
        owned = False
        forwarders: _LocalForwardManager | None = None
        try:
            for index, hop in enumerate(self._jumps):
                jump_host = str(hop.get("host") or "").strip()
                jump_user = str(hop.get("username") or "").strip()
                jump_label = str(hop.get("label") or jump_host)
                jump_client = self.client_factory() if self.client_factory is not None else None
                if jump_client is None:
                    import paramiko
                    jump_client = paramiko.SSHClient()
                jump_clients.append(jump_client)
                jump_pin = str(hop.get("hostKey") or "")
                policy = _PinPolicy(self, jump_client, host=jump_host, known=jump_pin or None)
                if self.client_factory is None:
                    jump_client.set_missing_host_key_policy(policy)
                else:
                    jump_client._rh_policy = policy
                try:
                    if not jump_host or not jump_user:
                        raise SshWorkspaceError("SSH_JUMP_UNAVAILABLE", "SSH 跳板机缺少地址或用户名。")
                    jump_key_material = str(hop.get("privateKey") or "")
                    jump_key = (load_private_key(jump_key_material, str(hop.get("keyPassphrase") or ""))
                                if jump_key_material else None)
                    authentication = ({"pkey": jump_key, "password": None} if jump_key is not None
                                      else {"password": str(hop.get("password") or "")})
                    jump_args: dict[str, Any] = {
                        "hostname": jump_host, "port": int(hop.get("port") or 22), "username": jump_user,
                        **authentication, "timeout": 15, "banner_timeout": 15,
                        "auth_timeout": 15, "look_for_keys": False, "allow_agent": False,
                    }
                    if jump_channels:
                        jump_args["sock"] = jump_channels[-1]
                    jump_client.connect(**jump_args)
                except SshWorkspaceError:
                    raise
                except Exception as exc:
                    name = type(exc).__name__
                    if "BadHostKey" in name or "HostKeyChanged" in name:
                        raise SshWorkspaceError("SSH_HOST_KEY_CHANGED", "SSH 跳板机主机指纹已变化，连接被拒绝。") from exc
                    if "Authentication" in name:
                        raise SshWorkspaceError("SSH_AUTH_FAILED", "SSH 跳板机登录失败，请检查其用户名以及密码或私钥。") from exc
                    raise SshWorkspaceError("SSH_JUMP_FAILED", "无法连接 SSH 跳板机“" + jump_label + "”，请检查其地址、端口和网络。") from exc
                new_fingerprint = getattr(jump_client, "_rh_new_fingerprint", "")
                if new_fingerprint:
                    try:
                        hop.get("acceptHostKey", lambda _fp: None)(new_fingerprint)
                    except Exception as exc:
                        raise SshWorkspaceError("SSH_HOST_KEY_CHANGED", "无法保存 SSH 跳板机主机指纹，连接已取消。") from exc
                transport = jump_client.get_transport()
                if transport is None:
                    raise SshWorkspaceError("SSH_JUMP_FAILED", "SSH 跳板机“" + jump_label + "”未建立可用隧道。")
                next_hop = self._jumps[index + 1] if index + 1 < len(self._jumps) else {"host": self.host, "port": 22}
                try:
                    tunnel = transport.open_channel("direct-tcpip", (str(next_hop.get("host") or ""), int(next_hop.get("port") or 22)),
                                                    ("127.0.0.1", 0), timeout=15)
                except Exception as exc:
                    raise SshWorkspaceError("SSH_JUMP_FAILED", "SSH 跳板机“" + jump_label + "”无法转发到下一跳，请检查路径与端口。") from exc
                if tunnel is None:
                    raise SshWorkspaceError("SSH_JUMP_FAILED", "SSH 跳板机“" + jump_label + "”未建立可用隧道。")
                jump_channels.append(tunnel)

            client = self.client_factory() if self.client_factory is not None else None
            if client is None:
                import paramiko
                client = paramiko.SSHClient()
            policy = _PinPolicy(self, client)
            if self.client_factory is None:
                client.set_missing_host_key_policy(policy)
            else:
                client._rh_policy = policy
            try:
                key = load_private_key(self._private_key, self._key_passphrase) if self._private_key else None
                authentication = ({"pkey": key, "password": None} if key is not None
                                  else {"password": self._password})
                connect_args: dict[str, Any] = {
                    "hostname": self.host, "port": 22, "username": self.username,
                    **authentication, "timeout": 15, "banner_timeout": 15,
                    "auth_timeout": 15, "look_for_keys": False, "allow_agent": False,
                }
                if jump_channels:
                    connect_args["sock"] = jump_channels[-1]
                client.connect(**connect_args)
            except SshWorkspaceError:
                raise
            except Exception as exc:
                name = type(exc).__name__
                if "Authentication" in name:
                    raise SshWorkspaceError("SSH_AUTH_FAILED", "SSH 登录失败，请检查用户名以及密码或私钥。") from exc
                if "BadHostKey" in name or "HostKeyChanged" in name:
                    raise SshWorkspaceError("SSH_HOST_KEY_CHANGED", "设备 SSH 主机指纹已变化，连接被拒绝。") from exc
                raise SshWorkspaceError("SSH_CONNECT_FAILED", "无法连接设备的 SSH 服务，请检查网络或稍后重试。") from exc
            fingerprint = getattr(client, "_rh_new_fingerprint", "")
            self.key_store.accept(self.host, fingerprint)
            try:
                sftp = client.open_sftp()
            except Exception as exc:
                # Terminal still has value if the server disabled the SFTP subsystem.
                self.log("SSH_SFTP_UNAVAILABLE host=%s type=%s" % (self.host, type(exc).__name__))
            if self._forwards:
                transport = client.get_transport()
                if transport is None:
                    raise SshWorkspaceError("SSH_FORWARD_FAILED", "SSH 会话未建立可用传输，无法启动本地转发。")
                forwarders = _LocalForwardManager(transport, self._forwards, self.log)
                forwarders.start()
            with self._gate:
                if self._closed:
                    if forwarders is not None:
                        forwarders.stop()
                    return
                self._client = client
                self._sftp = sftp
                self._jump_clients = list(jump_clients)
                self._jump_channels = list(jump_channels)
                self._forwarders = forwarders
                forwarders = None
                owned = True
                if sftp is not None:
                    try:
                        self.home = posixpath.normpath(sftp.normalize("."))
                    except Exception:
                        self.home = "/"
            self._password = ""
            self._private_key = ""
            self._key_passphrase = ""
            self.log("SSH_CONNECTED host=%s" % self.host)
        finally:
            self._jumps = []
            self._forwards = []
            self._password = ""
            self._private_key = ""
            self._key_passphrase = ""
            if not owned:
                if forwarders is not None:
                    forwarders.stop()
                for resource in [sftp, client, *reversed(jump_channels), *reversed(jump_clients)]:
                    if resource is not None:
                        try:
                            resource.close()
                        except Exception:
                            pass

    def close(self) -> None:
        with self._gate:
            if self._closed:
                return
            self._closed = True
            if self._cancel is not None:
                self._cancel.set()
            shell, sftp, client = self._shell, self._sftp, self._client
            jump_channels, jump_clients = self._jump_channels, self._jump_clients
            forwarders = self._forwarders
            self._shell = self._sftp = self._client = None
            self._forwarders = None
            self._jump_channels, self._jump_clients = [], []
        if forwarders is not None:
            forwarders.stop()
        for resource in (shell, sftp, client, *reversed(jump_channels), *reversed(jump_clients)):
            if resource is not None:
                try:
                    resource.close()
                except Exception:
                    pass
        self.log("SSH_CLOSED host=%s" % self.host)
        try:
            self.emit({"t": "shell", "state": "closed"})
        except Exception:
            pass

    # ── event helpers ─────────────────────────────────────
    def _send(self, event: dict[str, Any]) -> None:
        if not self._closed:
            try:
                self.emit(event)
            except Exception:
                pass

    def _shell_state(self, state: str, message: str = "") -> None:
        self._send({"t": "shell", "state": state, "message": message})

    def _emit_failure(self, exc: BaseException, context: str) -> None:
        if isinstance(exc, SshWorkspaceError):
            code, message = exc.code, str(exc)
        else:
            code, message = "SSH_CONNECT_FAILED" if context == "connect" else "SSH_OPERATION_FAILED", "SSH 操作失败，请检查连接后重试。"
        if context == "connect":
            self._shell_state("failed", message)
        elif context == "shell":
            self._shell_state("failed", message)

    # ── terminal ──────────────────────────────────────────
    def _start_shell(self, cols: int, rows: int) -> None:
        with self._gate:
            client = self._client
            if self._shell_started or client is None or self._closed:
                if client is not None and self._size == (cols, rows) and not self._shell_started:
                    self._size = (cols, rows)
                return
            self._shell_started = True
            try:
                channel = client.invoke_shell(term="xterm-256color", width=cols, height=rows)
                channel.settimeout(0.2)
                self._shell = channel
            except Exception as exc:
                self._shell_started = False
                self._emit_failure(exc, "shell")
                return
        threading.Thread(target=self._read_shell, args=(channel,), name="rh-ssh-shell", daemon=True).start()
        self._shell_state("open")

    def _read_shell(self, channel: Any) -> None:
        closed = False
        while not self._closed:
            try:
                data = channel.recv(32768)
                if not data:
                    break
                self._send({"t": "output", "d": base64.b64encode(data).decode("ascii")})
            except socket.timeout:
                if getattr(channel, "closed", False):
                    break
                continue
            except Exception:
                if not self._closed:
                    closed = True
                break
        if not self._closed:
            self._shell_state("closed" if not closed else "failed", "远端 Shell 已退出。" if not closed else "SSH 会话遇到错误。")

    def _terminal(self, message: dict[str, Any]) -> None:
        kind = message.get("t")
        with self._gate:
            if kind == "init" or kind == "resize":
                try:
                    cols, rows = int(message.get("cols", 0)), int(message.get("rows", 0))
                except (TypeError, ValueError):
                    return
                if not (1 <= cols <= 1000 and 1 <= rows <= 500):
                    return
                self._size = (cols, rows)
                if kind == "resize" and self._shell is not None:
                    try:
                        self._shell.resize_pty(width=cols, height=rows)
                    except Exception:
                        pass
            elif kind == "input":
                channel = self._shell
                if channel is None:
                    return
                try:
                    raw = base64.b64decode(str(message.get("d") or ""), validate=True)
                    if not raw or len(raw) > 131072:
                        return
                    channel.sendall(raw)
                except Exception:
                    return
        if kind == "init":
            self._start_shell(*self._size)

    # ── remote file operations ────────────────────────────
    def _path(self, value: Any, *, allow_empty: bool = False) -> str:
        if not isinstance(value, str):
            raise SshWorkspaceError("INVALID_PATH", "远端路径无效。")
        value = value.strip()
        if not value:
            if allow_empty:
                return self.home
            raise SshWorkspaceError("INVALID_PATH", "远端路径无效。")
        if "\0" in value or "\r" in value or "\n" in value:
            raise SshWorkspaceError("INVALID_PATH", "远端路径无效。")
        if value == "~":
            value = self.home
        elif value.startswith("~/"):
            value = posixpath.join(self.home, value[2:])
        if not value.startswith("/"):
            raise SshWorkspaceError("INVALID_PATH", "请输入以 / 或 ~ 开头的绝对路径。")
        return posixpath.normpath(value)

    @staticmethod
    def _name(value: Any) -> str:
        if not isinstance(value, str) or not value.strip() or value.strip() in (".", ".."):
            raise SshWorkspaceError("INVALID_NAME", "名称不能为空、不能是 . 或 ..，也不能包含 /。")
        value = value.strip()
        if "/" in value or "\0" in value or "\r" in value or "\n" in value:
            raise SshWorkspaceError("INVALID_NAME", "名称不能包含 /。")
        try:
            length = len(value.encode("utf-8"))
        except UnicodeEncodeError as exc:
            raise SshWorkspaceError("INVALID_NAME", "名称包含无效字符。") from exc
        if length > 255:
            raise SshWorkspaceError("INVALID_NAME", "名称不能超过 255 个 UTF-8 字节。")
        return value

    def _protected(self, path: str) -> bool:
        home = posixpath.normpath(self.home)
        return (path == "/" or path in _SYSTEM_ROOTS or path == home
                or (home != "/" and home.startswith(path.rstrip("/") + "/")))

    @staticmethod
    def _translate(exc: BaseException) -> SshWorkspaceError:
        if isinstance(exc, SshWorkspaceError):
            return exc
        name = type(exc).__name__
        if "Permission" in name:
            return SshWorkspaceError("PERMISSION_DENIED", "远端没有权限执行该操作。")
        if getattr(exc, "errno", None) in (1, 13):
            return SshWorkspaceError("PERMISSION_DENIED", "远端没有权限执行该操作。")
        if name in ("FileNotFoundError", "NoSuchFile"):
            return SshWorkspaceError("PATH_NOT_FOUND", "远端路径不存在或已被移除。")
        if name in ("FileExistsError", "OSError") and getattr(exc, "errno", None) == 4:
            return SshWorkspaceError("PATH_EXISTS", "目标位置已存在同名文件或文件夹。")
        return SshWorkspaceError("SFTP_FAILED", "远端文件操作失败。")

    def _list(self, requested: Any) -> dict[str, Any]:
        with self._gate:
            path = self._path(requested, allow_empty=True)
            sftp = self._sftp
            if sftp is None:
                raise SshWorkspaceError("SFTP_CONNECT_FAILED", "设备未开放 SFTP 文件服务，终端仍可使用。")
            try:
                attrs = list(sftp.listdir_attr(path))
                try:
                    st = sftp.stat(path)
                    if not stat.S_ISDIR(st.st_mode):
                        raise SshWorkspaceError("PATH_NOT_FOUND", "目标不是文件夹。")
                except SshWorkspaceError:
                    raise
                entries = []
                for a in attrs:
                    name = a.filename
                    if name in (".", "..") or not name:
                        continue
                    is_link = stat.S_ISLNK(a.st_mode or 0)
                    is_dir = stat.S_ISDIR(a.st_mode or 0)
                    full = posixpath.join(path, name)
                    if is_link:
                        try:
                            target = sftp.stat(full)
                            is_dir = stat.S_ISDIR(target.st_mode or 0)
                        except Exception:
                            pass
                    entries.append({"name": name, "path": full, "isDir": bool(is_dir),
                                    "isSymlink": bool(is_link), "size": int(a.st_size or 0),
                                    "modified": int(a.st_mtime or 0)})
            except SshWorkspaceError:
                raise
            except Exception as exc:
                raise self._translate(exc) from exc
        entries.sort(key=lambda e: (not e["isDir"], e["name"].casefold()))
        return {"path": path, "parent": posixpath.dirname(path) or "/", "home": self.home, "entries": entries}

    def _mkdir(self, message: dict[str, Any]) -> dict[str, Any]:
        path = self._path(message.get("path"), allow_empty=True)
        name = self._name(message.get("name"))
        dest = posixpath.join(path, name)
        with self._gate:
            sftp = self._require_sftp()
            try:
                sftp.mkdir(dest)
            except Exception as exc:
                raise self._translate(exc) from exc
        return {}

    def _rename(self, message: dict[str, Any]) -> dict[str, Any]:
        old = self._path(message.get("path"))
        if self._protected(old):
            raise SshWorkspaceError("PROTECTED_PATH", "系统目录及主目录本身受到保护。")
        name = self._name(message.get("newName"))
        new = posixpath.join(posixpath.dirname(old), name)
        with self._gate:
            sftp = self._require_sftp()
            try:
                try:
                    sftp.stat(new)
                    raise SshWorkspaceError("PATH_EXISTS", "目标位置已存在同名文件或文件夹。")
                except SshWorkspaceError:
                    raise
                except Exception:
                    pass
                sftp.rename(old, new)
            except SshWorkspaceError:
                raise
            except Exception as exc:
                raise self._translate(exc) from exc
        return {}

    def _remove_tree(self, sftp: Any, path: str) -> None:
        for item in list(sftp.listdir_attr(path)):
            child = posixpath.join(path, item.filename)
            if stat.S_ISDIR(item.st_mode or 0) and not stat.S_ISLNK(item.st_mode or 0):
                self._remove_tree(sftp, child)
            else:
                sftp.remove(child)
        sftp.rmdir(path)

    def _delete(self, message: dict[str, Any]) -> dict[str, Any]:
        path = self._path(message.get("path"))
        if self._protected(path):
            raise SshWorkspaceError("PROTECTED_PATH", "系统目录及主目录本身受到保护。")
        with self._gate:
            sftp = self._require_sftp()
            try:
                st = sftp.lstat(path)
                is_dir = stat.S_ISDIR(st.st_mode or 0)
                if stat.S_ISLNK(st.st_mode or 0):
                    is_dir = False
                if is_dir:
                    if message.get("recursive") is not True:
                        raise SshWorkspaceError("DIRECTORY_DELETE_CONFIRMATION", "删除文件夹需要确认同时删除其中的内容。")
                    self._remove_tree(sftp, path)
                else:
                    sftp.remove(path)
            except SshWorkspaceError:
                raise
            except Exception as exc:
                raise self._translate(exc) from exc
        return {}

    def _require_sftp(self) -> Any:
        if self._sftp is None:
            raise SshWorkspaceError("SFTP_CONNECT_FAILED", "设备未开放 SFTP 文件服务，终端仍可使用。")
        return self._sftp

    # ── transfers ─────────────────────────────────────────
    def _begin_transfer(self) -> None:
        if self._transfer_busy:
            raise SshWorkspaceError("TRANSFER_BUSY", "已有文件正在传输，请等待完成或先取消。")
        self._transfer_busy = True

    def _end_transfer(self) -> None:
        self._transfer_busy = False

    def _upload(self, message: dict[str, Any]) -> dict[str, Any]:
        remote_dir = self._path(message.get("path"), allow_empty=True)
        verify = message.get("verify") is True
        files = self.pick_upload()
        if not files:
            return {"canceled": True}
        with self._gate:
            self._begin_transfer()
        threading.Thread(target=self._upload_worker, args=(remote_dir, files, verify), name="rh-sftp-upload", daemon=True).start()
        return {"canceled": False}

    def _upload_worker(self, remote_dir: str, files: list[str], verify: bool = False) -> None:
        try:
            for local in files:
                local_path = Path(local)
                name = local_path.name
                total = local_path.stat().st_size if local_path.is_file() else 0
                event_id = "up-" + secrets.token_hex(6)
                cancelled = self._transfer(Path(local_path), remote_dir, name, total, "upload", event_id, verify)
                if cancelled:
                    break
        finally:
            with self._gate:
                self._end_transfer()

    def _digest_stream(self, stream: Any, cancel: threading.Event) -> bytes:
        digest = hashlib.sha256()
        while True:
            if cancel.is_set() or self._closed:
                raise SshWorkspaceError("TRANSFER_CANCELED", "传输已取消。")
            chunk = stream.read(65536)
            if not chunk:
                break
            digest.update(chunk)
        return digest.digest()

    def _transfer(self, local_path: Path, remote_dir: str, name: str, total: int, direction: str, event_id: str, verify: bool = False) -> bool:
        cancel = threading.Event()
        with self._gate:
            self._cancel = cancel
        self._send({"t": "transfer", "id": event_id, "direction": direction, "state": "started",
                    "name": name, "total": total, "done": 0})
        remote = posixpath.join(remote_dir, name) if direction == "upload" else remote_dir
        done = 0
        last_emit = 0
        source = None
        target = None
        sftp = None
        temp_remote: str | None = None
        temp_local: Path | None = None
        try:
            with self._gate:
                sftp = self._require_sftp()
            # Do not hold the session lock during network or local disk I/O:
            # resize, close and cancel-transfer must stay responsive.
            if direction == "upload":
                self._name(name)
                if not local_path.is_file():
                    raise SshWorkspaceError("TRANSFER_FAILED", "无法读取所选的本地文件。")
                try:
                    sftp.stat(remote)
                    raise SshWorkspaceError("REMOTE_EXISTS", "远端已存在同名文件，请先重命名或删除它。")
                except SshWorkspaceError:
                    raise
                except Exception:
                    pass
                temp_remote = posixpath.join(
                    remote_dir, ".remote-helper-" + secrets.token_hex(12) + ".part")
                source = open(local_path, "rb")
                target = sftp.open(temp_remote, "wb")
                # Preserve regular executable files, keep default for others.
                if os.access(local_path, os.X_OK):
                    try:
                        sftp.chmod(temp_remote, 0o755)
                    except Exception:
                        pass
            else:
                source = sftp.open(remote, "rb")
                temp_local = local_path.with_name(
                    local_path.name + ".remote-helper-" + secrets.token_hex(12) + ".part")
                # O_EXCL prevents following an existing symlink or reusing stale
                # partial data. The chosen destination is only replaced after a
                # complete transfer has closed successfully.
                flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_BINARY", 0)
                target = os.fdopen(os.open(temp_local, flags, 0o600), "wb")
            try:
                while True:
                    if cancel.is_set() or self._closed:
                        raise SshWorkspaceError("TRANSFER_CANCELED", "传输已取消。")
                    chunk = source.read(65536)
                    if not chunk:
                        break
                    target.write(chunk)
                    done += len(chunk)
                    now = __import__("time").monotonic()
                    if now - last_emit >= 0.12:
                        last_emit = now
                        self._send({"t": "transfer", "id": event_id, "direction": direction,
                                    "state": "running", "name": name, "total": total, "done": done})
            finally:
                if source is not None:
                    try:
                        source.close()
                    except Exception:
                        pass
                    source = None
            # Propagate a flush/close failure (for example a full local disk)
            # instead of publishing an incomplete staged file.
            if target is not None:
                target.close()
                target = None
            if cancel.is_set() or self._closed:
                raise SshWorkspaceError("TRANSFER_CANCELED", "传输已取消。")
            if verify:
                self._send({"t": "transfer", "id": event_id, "direction": direction,
                            "state": "verifying", "name": name, "total": total, "done": done})
                if direction == "upload":
                    local_source, remote_source = local_path, temp_remote
                else:
                    local_source, remote_source = temp_local, remote
                local_digest = remote_digest = b""
                local_check = open(local_source, "rb")
                try:
                    remote_check = sftp.open(remote_source, "rb")
                    try:
                        local_digest = self._digest_stream(local_check, cancel)
                        remote_digest = self._digest_stream(remote_check, cancel)
                    finally:
                        remote_check.close()
                finally:
                    local_check.close()
                if not hmac.compare_digest(local_digest, remote_digest):
                    raise SshWorkspaceError("TRANSFER_CHECKSUM_MISMATCH", "传输后的 SHA-256 校验不一致，未替换目标文件。")
                if cancel.is_set() or self._closed:
                    raise SshWorkspaceError("TRANSFER_CANCELED", "传输已取消。")
            if direction == "upload":
                # Recheck immediately before publishing. The final name is
                # never opened for writing, so a failed/canceled upload leaves
                # no partial file under a user-visible name.
                try:
                    sftp.stat(remote)
                    raise SshWorkspaceError("REMOTE_EXISTS", "远端已存在同名文件，请先重命名或删除它。")
                except SshWorkspaceError:
                    raise
                except Exception:
                    pass
                sftp.rename(temp_remote, remote)
                temp_remote = None
            else:
                os.replace(temp_local, local_path)
                temp_local = None
            self._send({"t": "transfer", "id": event_id, "direction": direction,
                        "state": "completed", "name": name, "total": done, "done": done, "verified": bool(verify)})
            return False
        except Exception as exc:
            state = "canceled" if isinstance(exc, SshWorkspaceError) and exc.code == "TRANSFER_CANCELED" else "failed"
            message = str(exc) if isinstance(exc, SshWorkspaceError) else "传输失败，请检查远端连接与本地文件权限。"
            self._send({"t": "transfer", "id": event_id, "direction": direction,
                        "state": state, "name": name, "total": total, "done": done, "message": message})
            return state == "canceled"
        finally:
            for stream in (source, target):
                if stream is not None:
                    try:
                        stream.close()
                    except Exception:
                        pass
            with self._gate:
                sftp = self._sftp
            if temp_remote is not None and sftp is not None:
                try:
                    sftp.remove(temp_remote)
                except Exception:
                    pass
            if temp_local is not None:
                try:
                    temp_local.unlink()
                except OSError:
                    pass
            with self._gate:
                if self._cancel is cancel:
                    self._cancel = None

    def _download(self, message: dict[str, Any]) -> dict[str, Any]:
        remote = self._path(message.get("path"))
        verify = message.get("verify") is True
        with self._gate:
            sftp = self._require_sftp()
            try:
                st = sftp.stat(remote)
            except Exception as exc:
                raise self._translate(exc) from exc
            if stat.S_ISDIR(st.st_mode or 0):
                self._begin_transfer()
                is_dir = True
            else:
                self._begin_transfer()
                is_dir = False
        name = posixpath.basename(remote) or "download.bin"
        try:
            destination = self.pick_folder(name) if is_dir else self.pick_download(name)
        except Exception:
            with self._gate:
                self._end_transfer()
            raise
        if not destination:
            with self._gate:
                self._end_transfer()
            return {"canceled": True}
        if is_dir:
            threading.Thread(target=self._download_directory_worker,
                             args=(remote, destination, "down-" + secrets.token_hex(6)),
                             name="rh-sftp-download-folder", daemon=True).start()
            return {"canceled": False, "name": name, "isDir": True}
        threading.Thread(target=self._download_worker, args=(remote, Path(destination), name, int(st.st_size or 0), verify),
                         name="rh-sftp-download", daemon=True).start()
        return {"canceled": False}

    def _download_worker(self, remote: str, local_path: Path, name: str, total: int, verify: bool = False) -> None:
        try:
            self._transfer(local_path, remote, name, total, "download", "down-" + secrets.token_hex(6), verify)
        finally:
            with self._gate:
                self._end_transfer()

    def _cancel_transfer(self) -> dict[str, Any]:
        with self._gate:
            if self._cancel is not None:
                self._cancel.set()
        return {}

    # ── message dispatch ──────────────────────────────────
    def handle(self, message: dict[str, Any]) -> None:
        if not isinstance(message, dict):
            return
        kind = message.get("t")
        if kind in ("init", "resize", "input"):
            self._terminal(message)
            return
        if kind == "cancel-transfer":
            self._cancel_transfer()
            return
        request_id = message.get("id")
        if not isinstance(request_id, str) or not request_id.startswith("req-"):
            return

        def work() -> None:
            try:
                if self._closed:
                    raise SshWorkspaceError("SSH_OPERATION_FAILED", "会话已关闭。")
                if kind == "list":
                    result = self._list(message.get("path", ""))
                elif kind == "mkdir":
                    result = self._mkdir(message)
                elif kind == "rename":
                    result = self._rename(message)
                elif kind == "delete":
                    result = self._delete(message)
                elif kind == "upload":
                    result = self._upload(message)
                elif kind == "download":
                    result = self._download(message)
                elif kind == "compress":
                    result = self._compress(message)
                elif kind == "extract":
                    result = self._extract(message)
                else:
                    raise SshWorkspaceError("SSH_OPERATION_FAILED", "不支持的远端操作。")
                self._send({"t": "reply", "id": request_id, "ok": True, "result": result})
            except Exception as exc:
                error = exc if isinstance(exc, SshWorkspaceError) else SshWorkspaceError("SSH_OPERATION_FAILED", "远端操作失败，请重试。")
                if not isinstance(exc, SshWorkspaceError):
                    self.log("SSH_REQUEST_FAILED kind=%s type=%s" % (kind, type(exc).__name__))
                if isinstance(error, SshWorkspaceError) and error.code == "SFTP_CONNECT_FAILED":
                    self._shell_state("failed", str(error))
                self._send({"t": "reply", "id": request_id, "ok": False,
                            "error": {"code": error.code, "message": str(error)}})

        threading.Thread(target=work, name="rh-ssh-request", daemon=True).start()
