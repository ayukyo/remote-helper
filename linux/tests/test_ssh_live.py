"""Opt-in real-server checks for the Linux SFTP folder and archive jobs.

Run only against an explicitly authorized disposable host; credentials come
from the process environment and are never written to disk or test output.
"""
from __future__ import annotations

import io
import os
from pathlib import Path
import secrets
import sys
import tarfile
import tempfile
import threading
import time
import unittest
import zipfile


sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from remote_helper.ssh_workspace import PythonSshWorkspace  # noqa: E402


LIVE = os.environ.get("REMOTE_HELPER_SSH_E2E") == "1"


class _Events:
    def __init__(self) -> None:
        self._lock = threading.Lock()
        self.items: list[dict] = []

    def emit(self, event: dict) -> None:
        with self._lock:
            self.items.append(event)

    def since(self, start: int) -> list[dict]:
        with self._lock:
            return list(self.items[start:])


@unittest.skipUnless(LIVE, "set REMOTE_HELPER_SSH_E2E=1 and the SSH host/user/password variables")
class LiveFolderArchiveTests(unittest.TestCase):
    def setUp(self) -> None:
        self.host = os.environ.get("REMOTE_HELPER_SSH_HOST", "").strip()
        self.user = os.environ.get("REMOTE_HELPER_SSH_USER", "").strip()
        self.password = os.environ.get("REMOTE_HELPER_SSH_PASSWORD", "")
        if not self.host or not self.user or not self.password:
            self.skipTest("REMOTE_HELPER_SSH_HOST/USER/PASSWORD are required")
        self.local = tempfile.TemporaryDirectory(prefix="rh-sftp-live-")
        self.addCleanup(self.local.cleanup)
        # The controller persists pinned host keys in its application-data
        # directory. Keep that state separate from the user's download folder
        # so the only entry expected in the destination is the downloaded one.
        self.state = tempfile.TemporaryDirectory(prefix="rh-sftp-live-state-")
        self.addCleanup(self.state.cleanup)
        self.events = _Events()
        self.session = PythonSshWorkspace(
            self.host, self.user, self.password, self.state.name, self.events.emit,
            pick_folder=lambda _name: self.local.name,
            pick_download=lambda name: os.path.join(self.local.name, name),
        )
        self.addCleanup(self.session.close)
        self.session._connect()
        self.sftp = self.session._sftp
        self.assertIsNotNone(self.sftp, "the authorized test device must expose SFTP")

    def _wait(self, start: int, direction: str, state: str, timeout: float = 45) -> dict:
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            for event in self.events.since(start):
                if (event.get("t") == "transfer" and event.get("direction") == direction
                        and event.get("state") == state):
                    return event
            time.sleep(0.02)
        self.fail("timed out waiting for %s %s; recent events: %r"
                  % (direction, state, self.events.since(start)[-4:]))

    def _idle(self) -> None:
        deadline = time.monotonic() + 10
        while time.monotonic() < deadline:
            with self.session._gate:
                if not self.session._transfer_busy:
                    return
            time.sleep(0.01)
        self.fail("transfer lock was not released")

    def _put(self, remote: str, payload: bytes) -> None:
        with self.sftp.open(remote, "wb") as stream:
            stream.write(payload)

    def _read(self, remote: str) -> bytes:
        with self.sftp.open(remote, "rb") as stream:
            return stream.read()

    def _exists(self, remote: str) -> bool:
        try:
            self.sftp.lstat(remote)
            return True
        except OSError:
            return False

    def _assert_no_staging(self, remote_dir: str) -> None:
        self.assertEqual([name for name in self.sftp.listdir(remote_dir)
                          if name.startswith(".remote-helper-")], [])

    def test_download_compress_extract_over_real_paramiko(self) -> None:
        root = "/tmp/remote-helper-e2e-" + secrets.token_hex(6)
        self.addCleanup(self._cleanup_remote, root)
        source = root + "/source"
        alpha = b"Remote Helper live SFTP\n"
        binary = bytes(range(256)) * 700 + b"\x00live\xffending"
        self.sftp.mkdir(root)
        self.sftp.mkdir(source)
        self.sftp.mkdir(source + "/deep")
        self.sftp.mkdir(source + "/empty")
        self._put(source + "/alpha.txt", alpha)
        self._put(source + "/deep/\u6570\u636e.bin", binary)
        self.sftp.symlink(source + "/alpha.txt", source + "/link")

        # Real recursive download: publish the folder only after all files arrive.
        start = len(self.events.items)
        self.assertEqual(self.session._download({"path": source}),
                         {"canceled": False, "name": "source", "isDir": True})
        completed = self._wait(start, "download", "completed")
        self.assertEqual(completed["name"], "source")
        self.assertEqual(completed["skipped"], 1)
        self._idle()
        local_source = Path(self.local.name, "source")
        self.assertEqual((local_source / "alpha.txt").read_bytes(), alpha)
        self.assertEqual((local_source / "deep" / "\u6570\u636e.bin").read_bytes(), binary)
        self.assertTrue((local_source / "empty").is_dir())
        self.assertFalse(os.path.lexists(local_source / "link"))
        self.assertEqual([p.name for p in Path(self.local.name).iterdir()], ["source"])

        for fmt, stem in (("zip", "bundle-zip"), ("tar", "bundle-tar"), ("tar.gz", "bundle-tgz")):
            with self.subTest(format=fmt):
                start = len(self.events.items)
                archive_name = stem + (".tar.gz" if fmt == "tar.gz" else "." + fmt)
                self.assertEqual(self.session._compress({"path": source, "name": stem, "format": fmt}),
                                 {"started": True, "name": archive_name})
                completed = self._wait(start, "compress", "completed")
                self.assertEqual(completed["name"], archive_name)
                self.assertEqual(completed["skipped"], 1)
                self._idle()
                archive = root + "/" + archive_name
                self.assertTrue(self._exists(archive), "archive must be published in the source folder")
                raw = self._read(archive)
                self.assertTrue(raw)
                names = set()
                if fmt == "zip":
                    with zipfile.ZipFile(io.BytesIO(raw)) as zf:
                        names = {name.rstrip("/") for name in zf.namelist()}
                        self.assertEqual(zf.read("source/alpha.txt"), alpha)
                        self.assertEqual(zf.read("source/deep/\u6570\u636e.bin"), binary)
                        self.assertNotIn("source/link", names)
                else:
                    with tarfile.open(fileobj=io.BytesIO(raw), mode="r:*") as tf:
                        names = {member.name.rstrip("/") for member in tf.getmembers()}
                        self.assertEqual(tf.extractfile("source/alpha.txt").read(), alpha)
                        self.assertEqual(tf.extractfile("source/deep/\u6570\u636e.bin").read(), binary)
                        self.assertNotIn("source/link", names)
                # The selected folder is the archive root, including when it
                # contains empty directories. Keep that root explicit so
                # extraction produces one self-contained folder.
                self.assertEqual(names, {"source", "source/alpha.txt", "source/deep",
                                         "source/deep/\u6570\u636e.bin", "source/empty"})
                self._assert_no_staging(root)

                # Real extraction publishes a new folder, never overwriting the source tree.
                start = len(self.events.items)
                self.assertEqual(self.session._extract({"path": archive}),
                                 {"started": True, "name": archive_name})
                self._wait(start, "extract", "completed")
                self._idle()
                extracted = root + "/" + stem + "/source"
                self.assertEqual(self._read(extracted + "/alpha.txt"), alpha)
                self.assertEqual(self._read(extracted + "/deep/\u6570\u636e.bin"), binary)
                self.assertTrue(self.sftp.stat(extracted + "/empty"))
                self.assertFalse(self._exists(extracted + "/link"))
                self._assert_no_staging(root)
                self._assert_no_staging(extracted)

                # A second extraction fails without touching the first result.
                self._put(extracted + "/alpha.txt", b"keep")
                start = len(self.events.items)
                self.assertEqual(self.session._extract({"path": archive}),
                                 {"started": True, "name": archive_name})
                failure = self._wait(start, "extract", "failed")
                self.assertTrue(failure["message"])
                self._idle()
                self.assertEqual(self._read(extracted + "/alpha.txt"), b"keep")
                self.assertEqual(self._read(extracted + "/deep/\u6570\u636e.bin"), binary)
                self._assert_no_staging(root)

        # Compress a single regular file separately; its archive must not replace it.
        start = len(self.events.items)
        self.assertEqual(self.session._compress(
            {"path": source + "/alpha.txt", "name": "alpha-copy", "format": "zip"}),
            {"started": True, "name": "alpha-copy.zip"})
        self._wait(start, "compress", "completed")
        self._idle()
        self.assertEqual(self._read(source + "/alpha.txt"), alpha)
        with zipfile.ZipFile(io.BytesIO(self._read(source + "/alpha-copy.zip"))) as zf:
            self.assertEqual(zf.read("alpha.txt"), alpha)
        self._assert_no_staging(source)

    def _cleanup_remote(self, root: str) -> None:
        try:
            if self.session._sftp is not None and self._exists(root):
                self.session._remove_tree(self.session._sftp, root)
        except Exception:
            pass
        self.session.close()


if __name__ == "__main__":
    unittest.main()
