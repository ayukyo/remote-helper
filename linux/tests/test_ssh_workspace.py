from __future__ import annotations

import base64
import io
import os
import socket
import stat
import sys
import tempfile
import threading
import time
import types
import unittest
from pathlib import Path
from types import SimpleNamespace

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from remote_helper.ssh_workspace import PythonSshWorkspace, SshEventRelay, SshKeyStore, SshWorkspaceError, _PinPolicy, load_private_key


class LocalSftp:
    """Minimal SFTP surface backed by a private local directory."""

    def __init__(self, root: Path, *, no_sftp: bool = False, slow_read: bool = False):
        self.root = root
        self.no_sftp = no_sftp
        self.slow_read = slow_read
        self.slow_write = False
        self.fail_read_after = None
        self.fail_write_after = None
        self.chmods = []
        self.read_calls = {}
        self.corrupt_read_on = {}
        self.corrupt_staged_reads = False

    def local(self, remote: str) -> str:
        return str(self.root.joinpath(*remote.lstrip("/").split("/")))

    def normalize(self, path: str) -> str:
        return "/home/demo" if path == "." else path

    def _attrs(self, remote: str, *, link: bool = False):
        name = remote.rstrip("/").rsplit("/", 1)[-1] or "/"
        st = os.lstat(self.local(remote)) if link else os.stat(self.local(remote))
        return SimpleNamespace(filename=name, st_mode=st.st_mode, st_size=st.st_size, st_mtime=st.st_mtime)

    def listdir_attr(self, remote: str):
        if not os.path.isdir(self.local(remote)):
            raise FileNotFoundError(remote)
        return [self._attrs(remote.rstrip("/") + "/" + name, link=True) for name in os.listdir(self.local(remote))]

    def stat(self, remote: str):
        if not os.path.exists(self.local(remote)):
            raise FileNotFoundError(remote)
        return self._attrs(remote)

    def lstat(self, remote: str):
        if not os.path.lexists(self.local(remote)):
            raise FileNotFoundError(remote)
        return self._attrs(remote, link=True)

    def mkdir(self, remote: str):
        os.mkdir(self.local(remote))

    def rename(self, old: str, new: str):
        os.rename(self.local(old), self.local(new))

    def posix_rename(self, old: str, new: str):
        os.replace(self.local(old), self.local(new))

    def remove(self, remote: str):
        os.remove(self.local(remote))

    def rmdir(self, remote: str):
        os.rmdir(self.local(remote))

    def chmod(self, remote: str, mode: int):
        self.chmods.append((remote, mode))

    def open(self, remote: str, mode: str):
        local = self.local(remote)
        if mode == "rb":
            self.read_calls[remote] = self.read_calls.get(remote, 0) + 1
            corrupt = self.read_calls[remote] == self.corrupt_read_on.get(remote)
            corrupt = corrupt or (self.corrupt_staged_reads and remote.rsplit("/", 1)[-1].startswith(".remote-helper-") and remote.endswith(".part"))
            if corrupt:
                return CorruptReader(open(local, mode))
        if mode == "rb" and (self.slow_read or self.fail_read_after is not None):
            return SlowReader(local, delay=0.06 if self.slow_read else 0.0, fail_after=self.fail_read_after)
        if mode == "wb" and (self.slow_write or self.fail_write_after is not None):
            return SlowWriter(open(local, mode), delay=0.06 if self.slow_write else 0.0, fail_after=self.fail_write_after)
        return open(local, mode)


class SlowReader:
    def __init__(self, path: str, *, delay: float = 0.06, fail_after: int | None = None):
        self.stream = open(path, "rb")
        self.delay = delay
        self.fail_after = fail_after
        self.sent = 0

    def read(self, _size: int = -1):
        if self.delay:
            time.sleep(self.delay)
        chunk = self.stream.read(4096)
        self.sent += len(chunk)
        if self.fail_after is not None and self.sent > self.fail_after:
            raise OSError("simulated read failure")
        return chunk

    def close(self):
        self.stream.close()


class CorruptReader:
    """Change one byte on the verification read to simulate a torn transfer."""

    def __init__(self, stream):
        self.stream = stream
        self.changed = False

    def read(self, size: int = -1):
        chunk = self.stream.read(size)
        if chunk and not self.changed:
            chunk = bytes([chunk[0] ^ 1]) + chunk[1:]
            self.changed = True
        return chunk

    def close(self):
        self.stream.close()


class SlowWriter:
    def __init__(self, stream, *, delay: float = 0.06, fail_after: int | None = None):
        self.stream = stream
        self.delay = delay
        self.fail_after = fail_after
        self.received = 0

    def write(self, chunk: bytes) -> int:
        if self.delay:
            time.sleep(self.delay)
        if self.fail_after is not None and self.received + len(chunk) > self.fail_after:
            allowed = max(0, self.fail_after - self.received)
            if allowed:
                self.stream.write(chunk[:allowed])
                self.stream.flush()
                self.received += allowed
            raise OSError("simulated write failure")
        self.received += len(chunk)
        return self.stream.write(chunk)

    def close(self):
        self.stream.close()


class FakeShell:
    def __init__(self):
        self.queue = []
        self.sent = bytearray()
        self.sizes = []
        self.closed = False
        self.lock = threading.Lock()

    def settimeout(self, _seconds):
        pass

    def recv(self, _size: int):
        while True:
            with self.lock:
                if self.queue:
                    return self.queue.pop(0)
                if self.closed:
                    return b""
            time.sleep(0.01)

    def sendall(self, raw: bytes):
        with self.lock:
            self.sent.extend(raw)

    def resize_pty(self, *, width: int, height: int):
        self.sizes.append((width, height))

    def close(self):
        self.closed = True


class FakeClient:
    def __init__(self, sftp):
        self.sftp = sftp
        self.shell = FakeShell()
        self.connected = None
        self.closed = False
        self.transport = FakeForwardTransport()

    def set_missing_host_key_policy(self, _policy):
        pass

    def connect(self, **kwargs):
        self.connected = kwargs

    def open_sftp(self):
        if self.sftp.no_sftp:
            raise OSError("subsystem disabled")
        return self.sftp

    def invoke_shell(self, **kwargs):
        self.shell.term = kwargs
        return self.shell

    def get_transport(self):
        return self.transport

    def close(self):
        self.closed = True
        self.shell.closed = True


class FakeChannel:
    def __init__(self, sock):
        self.sock = sock

    def recv(self, size):
        return self.sock.recv(size)

    def sendall(self, data):
        return self.sock.sendall(data)

    def settimeout(self, seconds):
        return self.sock.settimeout(seconds)

    def shutdown_write(self):
        self.sock.shutdown(socket.SHUT_WR)

    def close(self):
        self.sock.close()


class FakeForwardTransport:
    def __init__(self):
        self.calls = []
        self.peers = []
        self.fail = False

    def open_channel(self, kind, destination, source, timeout=None):
        self.calls.append((kind, destination, source, timeout))
        if self.fail:
            raise OSError("fixture refused direct-tcpip")
        local, remote = socket.socketpair()
        self.peers.append(remote)
        return FakeChannel(local)


class SshWorkspaceTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name) / "remote"
        self.data = Path(self.tmp.name) / "data"
        self.local = Path(self.tmp.name) / "local"
        for directory in (self.root, self.data, self.local):
            directory.mkdir()
        for name in ("home", "home/demo", "home/demo/Docs", "home/demo/z-empty"):
            (self.root / name).mkdir(exist_ok=True)
        (self.root / "home/demo/welcome.txt").write_bytes(b"hello world")
        (self.root / "home/demo/Docs/notes.txt").write_bytes(b"notes")
        self.sftp = LocalSftp(self.root)
        self.client = FakeClient(self.sftp)
        self.events = []
        self.changed = threading.Condition()

    def emit(self, event):
        with self.changed:
            self.events.append(event)
            self.changed.notify_all()

    def wait(self, predicate, timeout=2.5):
        deadline = time.monotonic() + timeout
        with self.changed:
            while not predicate(self.events):
                left = deadline - time.monotonic()
                if left <= 0:
                    self.fail("condition not met; events=" + repr(self.events[-8:]))
                self.changed.wait(left)

    def make(self, **kwargs):
        return PythonSshWorkspace("10.9.150.47", "orbbec", "secret", self.data, self.emit,
                                  client_factory=lambda: self.client, **kwargs)

    def test_key_store_persists_pin_and_rejects_change(self):
        keys = SshKeyStore(self.data)
        keys.accept("10.9.150.47", "SHA256:first")
        self.assertEqual(keys.host_keys["10.9.150.47"], "SHA256:first")
        self.assertEqual(SshKeyStore(self.data).host_keys["10.9.150.47"], "SHA256:first")
        with self.assertRaises(SshWorkspaceError) as caught:
            keys.accept("10.9.150.47", "SHA256:other")
        self.assertEqual(caught.exception.code, "SSH_HOST_KEY_CHANGED")
        keys.accept("10.9.150.47", "SHA256:first")

    def test_pin_policy_records_new_key_and_refuses_mismatch(self):
        owner = types.SimpleNamespace(host_keys={}, host="10.9.150.47")
        target = SimpleNamespace()
        key = SimpleNamespace(asbytes=lambda: b"public-key")
        policy = _PinPolicy(owner, target)
        policy.missing_host_key(None, owner.host, key)
        self.assertTrue(target._rh_new_fingerprint.startswith("SHA256:"))
        owner.host_keys[owner.host] = "SHA256:unrelated"
        with self.assertRaises(SshWorkspaceError) as caught:
            policy.missing_host_key(None, owner.host, key)
        self.assertEqual(caught.exception.code, "SSH_HOST_KEY_CHANGED")

    def test_connect_lists_directories_first_and_supports_terminal(self):
        session = self.make()
        session._connect()
        self.assertEqual(session.home, "/home/demo")
        self.assertEqual(self.client.connected["password"], "secret")
        self.assertFalse(self.client.connected["allow_agent"])
        self.assertEqual(session._password, "")
        self.assertEqual(session._list("~")["path"], "/home/demo")
        names = [entry["name"] for entry in session._list("~")["entries"]]
        self.assertEqual(names, ["Docs", "z-empty", "welcome.txt"])
        self.assertTrue(session._list("~")["entries"][0]["isDir"])
        session.handle({"t": "init", "cols": 100, "rows": 30})
        self.wait(lambda es: any(e.get("state") == "open" for e in es))
        self.assertEqual(self.client.shell.term["width"], 100)
        session.handle({"t": "input", "d": base64.b64encode(b"echo ok\n").decode()})
        self.wait(lambda _es: b"echo ok\n" in self.client.shell.sent)
        session.handle({"t": "resize", "cols": 130, "rows": 42})
        self.assertEqual(self.client.shell.sizes[-1], (130, 42))
        self.client.shell.queue.append(b"ok\r\n")
        self.wait(lambda es: any(e.get("t") == "output" for e in es))
        output = next(e["d"] for e in self.events if e.get("t") == "output")
        self.assertEqual(base64.b64decode(output), b"ok\r\n")
        session.close()
        self.assertTrue(self.client.closed)

    def test_private_key_auth_uses_pkey_only_and_clears_key_material_after_connect(self):
        try:
            import paramiko
            key = paramiko.RSAKey.generate(2048)
            source = io.StringIO()
            key.write_private_key(source)
            private_pem = source.getvalue()
        except ImportError:
            self.skipTest("paramiko unavailable")
        with self.assertRaises(SshWorkspaceError) as caught:
            load_private_key("not a private key")
        self.assertEqual(caught.exception.code, "SSH_KEY_INVALID")
        session = self.make(private_key=private_pem, key_passphrase="")
        session._connect()
        self.assertIsNotNone(self.client.connected["pkey"])
        self.assertIsNone(self.client.connected["password"])
        self.assertFalse(self.client.connected["look_for_keys"])
        self.assertFalse(self.client.connected["allow_agent"])
        self.assertEqual((session._password, session._private_key, session._key_passphrase), ("", "", ""))
        session.close()

    def test_jump_chain_uses_ordered_direct_tcpip_and_closes_tunnels(self):
        class Channel:
            def __init__(self, destination):
                self.destination = destination
                self.closed = False

            def close(self):
                self.closed = True
                self.destination = None

        class Transport:
            def __init__(self):
                self.opened = []
                self.channels = []

            def open_channel(self, kind, destination, source, timeout=None):
                self.opened.append((kind, destination, source, timeout))
                channel = Channel(destination)
                self.channels.append(channel)
                return channel

        class JumpClient(FakeClient):
            def __init__(self, middleware, fingerprint):
                super().__init__(middleware)
                self.transport = Transport()
                self.fingerprint = fingerprint
                self.failed = False

            def connect(self, **kwargs):
                if self.failed:
                    raise RuntimeError("simulated authentication failure")
                super().connect(**kwargs)
                self._rh_policy.missing_host_key(self, kwargs["hostname"], SimpleNamespace(asbytes=lambda: self.fingerprint))

            def get_transport(self):
                return None if self.closed else self.transport

        first = JumpClient(self.sftp, b"first-jump-key")
        second = JumpClient(self.sftp, b"second-jump-key")
        target = FakeClient(self.sftp)
        clients = [first, second, target]
        accepted = []
        jumps = [
            {"label": "entry", "host": "10.9.150.41", "port": 22, "username": "edge", "password": "edge-password",
             "acceptHostKey": lambda fp, index=0: accepted.append((index, fp))},
            {"label": "lab", "host": "10.9.150.42", "port": 2222, "username": "labuser", "password": "lab-password",
             "acceptHostKey": lambda fp, index=1: accepted.append((index, fp))},
        ]
        session = PythonSshWorkspace("10.9.150.47", "orbbec", "target-password", self.data, self.emit,
                                     client_factory=lambda: clients.pop(0), jumps=jumps)
        session._connect()
        self.assertEqual(first.connected["hostname"], "10.9.150.41")
        self.assertEqual(first.connected["password"], "edge-password")
        self.assertNotIn("sock", first.connected)
        self.assertEqual(first.transport.opened[0][:3], ("direct-tcpip", ("10.9.150.42", 2222), ("127.0.0.1", 0)))
        self.assertEqual(second.connected["sock"], first.transport.channels[0])
        self.assertEqual(second.connected["password"], "lab-password")
        self.assertEqual(second.transport.opened[0][:3], ("direct-tcpip", ("10.9.150.47", 22), ("127.0.0.1", 0)))
        self.assertEqual(target.connected["sock"], second.transport.channels[0])
        self.assertEqual(target.connected["password"], "target-password")
        self.assertEqual([item[0] for item in accepted], [0, 1])
        self.assertTrue(all(item[1].startswith("SHA256:") for item in accepted))
        self.assertEqual(session._jumps, [])
        self.assertEqual(session._password, "")
        session.close()
        self.assertTrue(target.closed and first.closed and second.closed)
        self.assertTrue(all(channel.closed for channel in (first.transport.channels[0], second.transport.channels[0])))

        first = JumpClient(self.sftp, b"first-jump-key")
        second = JumpClient(self.sftp, b"second-jump-key")
        second.failed = True
        clients[:] = [first, second]
        failing = PythonSshWorkspace("10.9.150.47", "orbbec", "target-password", self.data, self.emit,
                                     client_factory=lambda: clients.pop(0), jumps=[
                                         {"label": "entry", "host": "10.9.150.41", "username": "edge", "password": "edge-password"},
                                         {"label": "lab", "host": "10.9.150.42", "port": 2222, "username": "labuser", "password": "lab-password"},
                                     ])
        with self.assertRaises(SshWorkspaceError) as caught:
            failing._connect()
        self.assertEqual(caught.exception.code, "SSH_JUMP_FAILED")
        self.assertIn("lab", str(caught.exception))
        self.assertNotIn("lab-password", str(caught.exception))
        self.assertTrue(first.closed and second.closed and first.transport.channels[0].closed)
        self.assertEqual(failing._jumps, [])

    def test_handle_replies_and_validates_request_ids(self):
        session = self.make()
        session._connect()
        session.handle({"t": "list", "id": "bad", "path": "~"})
        session.handle({"t": "list", "id": "req-1", "path": "~"})
        self.wait(lambda es: any(e.get("t") == "reply" for e in es))
        replies = [e for e in self.events if e.get("t") == "reply"]
        self.assertEqual(len(replies), 1)
        self.assertEqual(replies[0]["id"], "req-1")
        self.assertTrue(replies[0]["ok"])
        self.assertEqual(replies[0]["result"]["home"], "/home/demo")
        session.handle({"t": "list", "id": "req-2", "path": "relative"})
        self.wait(lambda es: len([e for e in es if e.get("t") == "reply"]) == 2)
        failed = [e for e in self.events if e.get("id") == "req-2"][0]
        self.assertFalse(failed["ok"])
        self.assertEqual(failed["error"]["code"], "INVALID_PATH")
        session.close()

    def test_mkdir_rename_input_validation_and_protected_delete(self):
        session = self.make()
        session._connect()
        for bad in ("", "~else", "../x", "a\nb", 123):
            with self.assertRaises(SshWorkspaceError) as caught:
                session._path(bad)
            self.assertEqual(caught.exception.code, "INVALID_PATH")
        for bad in ("", ".", "..", "a/b", "a\nb"):
            with self.assertRaises(SshWorkspaceError) as caught:
                session._name(bad)
            self.assertEqual(caught.exception.code, "INVALID_NAME")
        self.assertEqual(session._name("a" * 255), "a" * 255)
        self.assertEqual(session._name("汉" * 85), "汉" * 85)
        for bad in ("a" * 256, "汉" * 86, "bad\ud800name"):
            with self.assertRaises(SshWorkspaceError) as caught:
                session._name(bad)
            self.assertEqual(caught.exception.code, "INVALID_NAME")
        session._mkdir({"path": "~/Docs", "name": "相册"})
        self.assertTrue((self.root / "home/demo/Docs/相册").is_dir())
        session._rename({"path": "~/Docs/相册", "newName": "album"})
        self.assertTrue((self.root / "home/demo/Docs/album").is_dir())
        with self.assertRaises(SshWorkspaceError) as caught:
            session._rename({"path": "~", "newName": "renamed-home"})
        self.assertEqual(caught.exception.code, "PROTECTED_PATH")
        for protected in ("/", "/home", "/home/demo", "/etc", "/usr", "/opt", "/root"):
            with self.assertRaises(SshWorkspaceError) as caught:
                session._delete({"path": protected, "recursive": True})
            self.assertEqual(caught.exception.code, "PROTECTED_PATH")
            with self.assertRaises(SshWorkspaceError) as caught:
                session._rename({"path": protected, "newName": "moved"})
            self.assertEqual(caught.exception.code, "PROTECTED_PATH")
        self.assertFalse(session._protected("/home/demo/Docs"))
        self.assertFalse(session._protected("/tmp"))
        with self.assertRaises(SshWorkspaceError) as caught:
            session._delete({"path": "~/Docs"})
        self.assertEqual(caught.exception.code, "DIRECTORY_DELETE_CONFIRMATION")
        session._delete({"path": "~/Docs", "recursive": True})
        self.assertFalse((self.root / "home/demo/Docs").exists())
        with self.assertRaises(SshWorkspaceError) as caught:
            session._mkdir({"path": "~/Docs", "name": "again"})
        self.assertEqual(caught.exception.code, "PATH_NOT_FOUND")
        session.close()

    def test_upload_download_progress_and_overwrite_guard(self):
        source = self.local / "payload.bin"
        payload = os.urandom(160_000)
        source.write_bytes(payload)
        destination = self.local / "saved.bin"
        session = self.make(pick_upload=lambda: [str(source)], pick_download=lambda _name: str(destination))
        session._connect()
        session.handle({"t": "upload", "id": "req-up", "path": "~/Docs"})
        self.wait(lambda es: any(e.get("t") == "transfer" and e.get("state") == "completed" for e in es))
        reply = next(e for e in self.events if e.get("t") == "reply" and e.get("id") == "req-up")
        self.assertTrue(reply["ok"])
        self.assertEqual((self.root / "home/demo/Docs/payload.bin").read_bytes(), payload)
        self.assertEqual(list((self.root / "home/demo/Docs").glob("*.part")), [])
        self.wait(lambda _es: not session._transfer_busy)
        # A second upload must not overwrite; cancellation from a picker stays a no-op.
        self.sftp.slow_read = True
        session.handle({"t": "upload", "id": "req-dup", "path": "~/Docs"})
        self.wait(lambda es: any(e.get("t") == "transfer" and e.get("name") == "payload.bin" and e.get("state") == "failed" for e in es))
        failed = next(e for e in self.events if e.get("t") == "transfer" and e.get("state") == "failed")
        self.assertEqual(failed["message"], "远端已存在同名文件，请先重命名或删除它。")
        self.wait(lambda _es: not session._transfer_busy)
        session.handle({"t": "download", "id": "req-down", "path": "~/Docs/payload.bin"})
        self.wait(lambda es: any(e.get("t") == "transfer" and e.get("direction") == "download" and e.get("state") == "completed" for e in es), 4)
        self.assertEqual(destination.read_bytes(), payload)
        self.assertEqual(list(self.local.glob("*.part")), [])
        self.assertEqual(next(e for e in self.events if e.get("t") == "reply" and e.get("id") == "req-down")["ok"], True)
        session.close()

    def test_opt_in_sha256_verifies_single_file_upload_download_and_keeps_legacy_default(self):
        payload = os.urandom(160_000)
        source = self.local / "verified.bin"
        source.write_bytes(payload)
        destination = self.local / "verified-copy.bin"
        session = self.make(pick_upload=lambda: [str(source)], pick_download=lambda _name: str(destination))
        session._connect()
        session.handle({"t": "upload", "id": "req-verify-up", "path": "~/Docs", "verify": True})
        self.wait(lambda es: any(e.get("direction") == "upload" and e.get("name") == "verified.bin" and e.get("state") == "completed" for e in es))
        upload_events = [e for e in self.events if e.get("direction") == "upload" and e.get("name") == "verified.bin"]
        self.assertIn("verifying", [e["state"] for e in upload_events])
        self.assertIs(upload_events[-1].get("verified"), True)
        remote = self.root / "home/demo/Docs/verified.bin"
        self.assertEqual(remote.read_bytes(), payload)
        self.assertEqual(list(remote.parent.glob(".*.part")), [])
        self.wait(lambda _es: not session._transfer_busy)

        session.handle({"t": "download", "id": "req-verify-down", "path": "~/Docs/verified.bin", "verify": True})
        self.wait(lambda es: any(e.get("direction") == "download" and e.get("name") == "verified.bin" and e.get("state") == "completed" for e in es))
        download_events = [e for e in self.events if e.get("direction") == "download" and e.get("name") == "verified.bin"]
        self.assertIn("verifying", [e["state"] for e in download_events])
        self.assertIs(download_events[-1].get("verified"), True)
        self.assertEqual(destination.read_bytes(), payload)
        self.assertEqual(list(self.local.glob("*.part")), [])
        self.wait(lambda _es: not session._transfer_busy)

        # A request that predates checksum support still takes the original streaming path.
        legacy = self.local / "legacy.bin"
        legacy.write_bytes(payload)
        session.pick_upload = lambda: [str(legacy)]
        session.handle({"t": "upload", "id": "req-legacy-up", "path": "~/Docs"})
        self.wait(lambda es: any(e.get("direction") == "upload" and e.get("name") == "legacy.bin" and e.get("state") == "completed" for e in es))
        legacy_events = [e for e in self.events if e.get("direction") == "upload" and e.get("name") == "legacy.bin"]
        self.assertNotIn("verifying", [e["state"] for e in legacy_events])
        self.assertIs(legacy_events[-1].get("verified"), False)
        session.close()

    def test_checksum_mismatch_never_replaces_upload_or_download_target(self):
        payload = os.urandom(80_000)
        source = self.local / "torn.bin"
        source.write_bytes(payload)
        session = self.make(pick_upload=lambda: [str(source)], pick_download=lambda _name: str(self.local / "kept.bin"))
        session._connect()
        self.sftp.corrupt_staged_reads = True
        session.handle({"t": "upload", "id": "req-torn-up", "path": "~/Docs", "verify": True})
        self.wait(lambda es: any(e.get("direction") == "upload" and e.get("name") == "torn.bin" and e.get("state") == "failed" for e in es))
        self.wait(lambda _es: not session._transfer_busy)
        remote_dir = self.root / "home/demo/Docs"
        self.assertFalse((remote_dir / "torn.bin").exists())
        self.assertEqual(list(remote_dir.glob(".*.part")), [])
        failed_upload = next(e for e in self.events if e.get("direction") == "upload" and e.get("name") == "torn.bin" and e.get("state") == "failed")
        self.assertEqual(failed_upload["message"], "传输后的 SHA-256 校验不一致，未替换目标文件。")
        self.assertFalse(any(e.get("direction") == "upload" and e.get("name") == "torn.bin" and e.get("state") == "completed" for e in self.events))

        self.sftp.corrupt_staged_reads = False
        remote = self.root / "home/demo/big.bin"
        remote.write_bytes(payload)
        destination = self.local / "kept.bin"
        destination.write_bytes(b"precious")
        self.sftp.corrupt_read_on["/home/demo/big.bin"] = 2
        session.handle({"t": "download", "id": "req-torn-down", "path": "~/big.bin", "verify": True})
        self.wait(lambda es: any(e.get("direction") == "download" and e.get("name") == "big.bin" and e.get("state") == "failed" for e in es))
        self.wait(lambda _es: not session._transfer_busy)
        failed_download = next(e for e in self.events if e.get("direction") == "download" and e.get("name") == "big.bin" and e.get("state") == "failed")
        self.assertEqual(failed_download["message"], "传输后的 SHA-256 校验不一致，未替换目标文件。")
        self.assertTrue(any(e.get("direction") == "download" and e.get("name") == "big.bin" and e.get("state") == "verifying" for e in self.events))
        self.assertFalse(any(e.get("direction") == "download" and e.get("name") == "big.bin" and e.get("state") == "completed" for e in self.events))
        self.assertEqual(destination.read_bytes(), b"precious")
        self.assertEqual(list(self.local.glob("*.part")), [])
        session.close()

    def test_transfer_can_be_canceled_while_stream_is_blocked(self):
        source = self.root / "home/demo/big.bin"
        source.write_bytes(os.urandom(50_000))
        self.sftp.slow_read = True
        destination = self.local / "kept.bin"
        destination.write_bytes(b"original")
        session = self.make(pick_download=lambda _name: str(destination))
        session._connect()
        result = []
        worker = threading.Thread(target=lambda: result.append(session._transfer(destination, "/home/demo/big.bin", "big.bin", 50_000, "download", "slow-1")))
        session._begin_transfer()
        worker.start()
        self.wait(lambda es: any(e.get("id") == "slow-1" and e.get("state") == "started" for e in es))
        self.wait(lambda es: any(e.get("id") == "slow-1" and e.get("state") == "running" and e.get("done", 0) > 0 for e in es))
        started = time.monotonic()
        session.handle({"t": "cancel-transfer"})
        worker.join(2)
        self.assertFalse(worker.is_alive(), "cancel must not block behind the transfer lock")
        self.assertLess(time.monotonic() - started, 2)
        self.assertEqual(result, [True])
        self.assertTrue(any(e.get("id") == "slow-1" and e.get("state") == "canceled" for e in self.events))
        self.assertTrue(any(e.get("id") == "slow-1" and e.get("state") == "running" for e in self.events))
        self.assertEqual(destination.read_bytes(), b"original")
        self.assertEqual(list(self.local.glob("*.part")), [])
        self.assertIsNone(session._cancel)
        session.close()

    def test_upload_cancel_and_failure_clean_temporary_files(self):
        source = self.local / "upload.bin"
        source.write_bytes(os.urandom(240_000))
        remote_dir = self.root / "home/demo/Docs"
        session = self.make(pick_upload=lambda: [str(source)])
        session._connect()
        self.sftp.slow_write = True
        session.handle({"t": "upload", "id": "req-up-cancel", "path": "~/Docs"})
        self.wait(lambda es: any(e.get("direction") == "upload" and e.get("state") == "running" and e.get("done", 0) > 0 for e in es))
        session.handle({"t": "cancel-transfer"})
        worker_target = lambda es: any(e.get("id") and e.get("direction") == "upload" and e.get("state") == "canceled" for e in es)
        self.wait(worker_target)
        self.wait(lambda _es: not session._transfer_busy)
        self.assertFalse((remote_dir / "upload.bin").exists())
        self.assertEqual(list(remote_dir.glob(".*.part")), [])
        self.assertIsNone(session._cancel)
        self.assertTrue(any(e.get("id") == "req-up-cancel" and e.get("ok") is True for e in self.events if e.get("t") == "reply"))

        broken = self.local / "broken.bin"
        broken.write_bytes(os.urandom(140_000))
        self.sftp.slow_write = False
        self.sftp.fail_write_after = 70_000
        session.pick_upload = lambda: [str(broken)]
        session.handle({"t": "upload", "id": "req-up-broken", "path": "~/Docs"})
        self.wait(lambda es: any(e.get("direction") == "upload" and e.get("name") == "broken.bin" and e.get("state") == "failed" for e in es))
        self.wait(lambda _es: not session._transfer_busy)
        failed = next(e for e in self.events if e.get("name") == "broken.bin" and e.get("state") == "failed")
        self.assertGreater(failed["done"], 0)
        self.assertFalse((remote_dir / "broken.bin").exists())
        self.assertEqual(list(remote_dir.glob(".*.part")), [])
        session.close()

    def test_download_failure_preserves_destination_and_success_replaces_atomically(self):
        payload = os.urandom(50_000)
        remote = self.root / "home/demo/big.bin"
        remote.write_bytes(payload)
        destination = self.local / "saved.bin"
        destination.write_bytes(b"precious")
        session = self.make(pick_download=lambda _name: str(destination))
        session._connect()
        self.sftp.fail_read_after = 4096
        session.handle({"t": "download", "id": "req-down-fail", "path": "~/big.bin"})
        self.wait(lambda es: any(e.get("direction") == "download" and e.get("state") == "failed" for e in es))
        self.wait(lambda _es: not session._transfer_busy)
        self.assertEqual(destination.read_bytes(), b"precious")
        self.assertEqual(list(self.local.glob("*.part")), [])
        self.assertFalse(any(e.get("state") == "completed" for e in self.events if e.get("direction") == "download"))

        self.sftp.fail_read_after = None
        session.handle({"t": "download", "id": "req-down-ok", "path": "~/big.bin"})
        self.wait(lambda es: any(e.get("direction") == "download" and e.get("state") == "completed" for e in es))
        self.wait(lambda _es: not session._transfer_busy)
        self.assertEqual(destination.read_bytes(), payload)
        self.assertEqual(list(self.local.glob("*.part")), [])
        completed = next(e for e in self.events if e.get("direction") == "download" and e.get("state") == "completed")
        self.assertEqual(completed["done"], len(payload))
        self.assertEqual(completed["total"], len(payload))
        session.close()

    def test_event_relay_buffers_until_loaded_and_drops_after_close(self):
        relay = SshEventRelay()
        delivered = []
        relay.deliver({"t": "ready"}, delivered.append)
        relay.deliver({"t": "output", "d": "eA=="}, delivered.append)
        self.assertEqual(delivered, [])
        pending = relay.loaded()
        self.assertEqual(pending, [{"t": "ready"}, {"t": "output", "d": "eA=="}])
        relay.deliver({"t": "reply"}, delivered.append)
        self.assertEqual(delivered, [{"t": "reply"}])
        relay.close()
        relay.deliver({"t": "late"}, delivered.append)
        self.assertEqual(delivered, [{"t": "reply"}])

    def test_missing_sftp_keeps_terminal_available(self):
        self.sftp.no_sftp = True
        session = self.make()
        session._connect()
        self.assertIsNone(session._sftp)
        session._start_shell(80, 24)
        self.assertIsNotNone(session._shell)
        with self.assertRaises(SshWorkspaceError) as caught:
            session._list("~")
        self.assertEqual(caught.exception.code, "SFTP_CONNECT_FAILED")
        session.handle({"t": "list", "id": "req-x", "path": "~"})
        self.wait(lambda es: any(e.get("id") == "req-x" for e in es))
        failed = next(e for e in self.events if e.get("id") == "req-x")
        self.assertFalse(failed["ok"])
        self.assertEqual(failed["error"]["code"], "SFTP_CONNECT_FAILED")
        session.close()

    def test_download_directory_uses_folder_picker_and_publishes_tree(self):
        picked = []
        session = self.make(pick_folder=lambda name: picked.append(name) or str(self.local),
                            pick_download=lambda _name: self.fail("file picker must not be used for a folder"))
        session._connect()
        self.assertEqual(session._download({"path": "~/Docs"}), {"canceled": False, "name": "Docs", "isDir": True})
        self.wait(lambda es: any(e.get("t") == "transfer" and e.get("direction") == "download"
                                 and e.get("state") == "completed" for e in es))
        completed = next(e for e in self.events if e.get("state") == "completed")
        self.assertEqual(completed["name"], "Docs")
        self.assertEqual(picked, ["Docs"])
        self.assertEqual((self.local / "Docs/notes.txt").read_bytes(), b"notes")
        self.assertFalse(session._transfer_busy)
        self.assertEqual([p.name for p in self.local.iterdir()], ["Docs"])
        session.close()

    def test_compress_and_extract_zip_round_trip(self):
        session = self.make()
        session._connect()
        session._compress({"path": "~/Docs", "name": "备份", "format": "zip"})
        self.wait(lambda es: any(e.get("direction") == "compress" and e.get("state") == "completed" for e in es), 6)
        deadline = time.monotonic() + 2
        while session._transfer_busy and time.monotonic() < deadline:
            time.sleep(0.005)
        archive = self.root / "home/demo/备份.zip"
        self.assertTrue(archive.is_file())
        session._extract({"path": "~/备份.zip"})
        self.wait(lambda es: any(e.get("direction") == "extract" and e.get("state") == "completed" for e in es), 6)
        deadline = time.monotonic() + 2
        while session._transfer_busy and time.monotonic() < deadline:
            time.sleep(0.005)
        self.assertEqual((self.root / "home/demo/备份/Docs/notes.txt").read_bytes(), b"notes")
        self.assertFalse(session._transfer_busy)
        self.assertEqual([p.name for p in (self.root / "home/demo").iterdir()
                          if p.name.startswith(".remote-helper-")], [])
        session.close()

    def test_compress_tar_gz_skips_symlinks(self):
        try:
            os.symlink(self.root / "home/demo/welcome.txt", self.root / "home/demo/Docs/link.txt")
        except (OSError, NotImplementedError):
            self.skipTest("symlinks require permission from this Windows test host")
        session = self.make()
        session._connect()
        session._compress({"path": "~/Docs", "name": "归档", "format": "tar.gz"})
        self.wait(lambda es: any(e.get("direction") == "compress" and e.get("state") == "completed"
                                 and e.get("skipped") == 1 for e in es), 6)
        self.assertTrue((self.root / "home/demo/归档.tar.gz").is_file())
        session.close()

    def test_extract_rejects_traversal_without_publishing(self):
        import io
        import zipfile
        bad = io.BytesIO()
        with zipfile.ZipFile(bad, "w") as archive:
            archive.writestr("../escaped.txt", b"no")
        (self.root / "home/demo/bad.zip").write_bytes(bad.getvalue())
        session = self.make()
        session._connect()
        session._extract({"path": "~/bad.zip"})
        self.wait(lambda es: any(e.get("direction") == "extract" and e.get("state") == "failed" for e in es), 6)
        failure = next(e for e in self.events if e.get("direction") == "extract" and e.get("state") == "failed")
        self.assertIn("不安全的相对路径", failure["message"])
        deadline = time.monotonic() + 2
        while session._transfer_busy and time.monotonic() < deadline:
            time.sleep(0.005)
        self.assertFalse((self.root / "home/demo/bad").exists())
        self.assertFalse((self.root / "home/escaped.txt").exists())
        self.assertFalse(session._transfer_busy)
        session.close()

    @staticmethod
    def _free_loopback_port():
        probe = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        probe.bind(("127.0.0.1", 0))
        port = probe.getsockname()[1]
        probe.close()
        return port

    def test_named_local_forward_binds_only_loopback_relays_both_ways_and_cleans_up(self):
        port = self._free_loopback_port()
        template = {"name": "摄像头面板", "localPort": port,
                    "remoteHost": "192.0.2.17", "remotePort": 9100}
        session = self.make(forwards=[template])
        peer = None
        remote = None
        try:
            session._connect()
            forwarder = session._forwarders
            self.assertIsNotNone(forwarder)
            self.assertEqual(forwarder.active, [{"name": "摄像头面板", "localHost": "127.0.0.1",
                                                  "localPort": port, "remoteHost": "192.0.2.17", "remotePort": 9100}])
            self.assertEqual(forwarder._listeners[0].getsockname(), ("127.0.0.1", port))
            peer = socket.create_connection(("127.0.0.1", port), timeout=2)
            deadline = time.monotonic() + 2
            while not self.client.transport.peers and time.monotonic() < deadline:
                time.sleep(0.01)
            self.assertEqual(len(self.client.transport.calls), 1)
            kind, destination, source, timeout = self.client.transport.calls[0]
            self.assertEqual((kind, destination, timeout), ("direct-tcpip", ("192.0.2.17", 9100), 10))
            self.assertEqual((source[0], source[1]), ("127.0.0.1", port))
            remote = self.client.transport.peers[0]
            remote.settimeout(2)
            peer.sendall(b"client-request")
            self.assertEqual(remote.recv(1024), b"client-request")
            remote.sendall(b"service-response")
            self.assertEqual(peer.recv(1024), b"service-response")
            # The client closes its write side first; the remote service may still respond.
            peer.shutdown(socket.SHUT_WR)
            self.assertEqual(remote.recv(1024), b"")
            remote.sendall(b"after-half-close")
            self.assertEqual(peer.recv(1024), b"after-half-close")
            remote.close()
            remote = None
            self.assertEqual(peer.recv(1024), b"")
        finally:
            if peer is not None:
                peer.close()
            if remote is not None:
                remote.close()
            session.close()
        self.assertTrue(self.client.closed)
        self.assertIsNone(session._forwarders)
        probe = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        try:
            probe.bind(("127.0.0.1", port))
            self.assertEqual(probe.getsockname(), ("127.0.0.1", port))
        finally:
            probe.close()
    def test_forward_bind_failure_stops_earlier_listeners_and_releases_session_resources(self):
        first = self._free_loopback_port()
        busy = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        busy.bind(("127.0.0.1", 0))
        busy.listen(1)
        self.addCleanup(busy.close)
        second = busy.getsockname()[1]
        logs = []
        session = PythonSshWorkspace("10.9.150.47", "orbbec", "secret", self.data, self.emit,
                                     lambda message: logs.append(message),
                                     client_factory=lambda: self.client,
                                     forwards=[
                                         {"name": "first", "localPort": first, "remoteHost": "127.0.0.1", "remotePort": 80},
                                         {"name": "occupied", "localPort": second, "remoteHost": "127.0.0.1", "remotePort": 81},
                                     ])
        with self.assertRaises(SshWorkspaceError) as caught:
            session._connect()
        self.assertEqual(caught.exception.code, "SSH_FORWARD_FAILED")
        self.assertIn("occupied", str(caught.exception))
        self.assertNotIn("secret", str(caught.exception))
        self.assertTrue(self.client.closed)
        self.assertIsNone(session._client)
        self.assertIsNone(session._forwarders)
        self.assertEqual(session._forwards, [])
        self.assertTrue(any("SSH_FORWARD_START_FAILED name=occupied" in line for line in logs))
        probe = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        try:
            probe.bind(("127.0.0.1", first))
        finally:
            probe.close()
        session.close()

    def test_forward_remote_channel_failure_closes_local_client_without_ending_session(self):
        port = self._free_loopback_port()
        logs = []
        self.client.transport.fail = True
        session = PythonSshWorkspace("10.9.150.47", "orbbec", "secret", self.data, self.emit,
                                     lambda message: logs.append(message),
                                     client_factory=lambda: self.client,
                                     forwards=[{"name": "refused", "localPort": port,
                                                "remoteHost": "127.0.0.1", "remotePort": 9}])
        try:
            session._connect()
            peer = socket.create_connection(("127.0.0.1", port), timeout=2)
            peer.settimeout(2)
            deadline = time.monotonic() + 2
            while not any("SSH_FORWARD_OPEN_FAILED name=refused" in line for line in logs) and time.monotonic() < deadline:
                time.sleep(0.01)
            self.assertTrue(any("SSH_FORWARD_OPEN_FAILED name=refused" in line for line in logs))
            self.assertEqual(peer.recv(1024), b"")
            peer.close()
            self.assertIsNotNone(session._client)
            self.assertTrue(self.client.transport.calls[0][1] == ("127.0.0.1", 9))
        finally:
            session.close()


if __name__ == "__main__":
    unittest.main()
