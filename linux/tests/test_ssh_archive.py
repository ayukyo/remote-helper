from __future__ import annotations

import io
import os
import stat
import sys
import tarfile
import tempfile
import unittest
import zipfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from remote_helper import ssh_archive


class ArchiveCodecTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.base = Path(self.tmp.name)
        self.source = self.base / "source"
        (self.source / "目录" / "空文件夹").mkdir(parents=True)
        (self.source / "目录" / "a.txt").write_bytes(b"alpha")
        (self.source / "root.bin").write_bytes(bytes(range(256)) * 64)

    def test_round_trip_for_supported_formats(self):
        for fmt in ("zip", "tar", "tar.gz"):
            with self.subTest(fmt=fmt):
                archive = str(self.base / ("archive-" + fmt.replace(".", "-") + ssh_archive.extension(fmt)))
                root = self.base / ("out-" + fmt.replace(".", "-"))
                ssh_archive.create_archive(str(self.source), archive, fmt)
                ssh_archive.extract_archive(archive, fmt, str(root), None)
                self.assertEqual((root / "root.bin").read_bytes(), (self.source / "root.bin").read_bytes())
                self.assertEqual((root / "目录/a.txt").read_text(), "alpha")
                self.assertTrue((root / "目录/空文件夹").is_dir())
                self.assertFalse((self.base / "escaped").exists())

    @staticmethod
    def zip_bytes(entries):
        buffer = io.BytesIO()
        with zipfile.ZipFile(buffer, "w") as archive:
            for name, data in entries:
                archive.writestr(name, data)
        return buffer.getvalue()

    def test_rejects_traversal_duplicate_and_platform_unsafe_names(self):
        cases = [
            ("../escaped.txt", b"x"),
            ("/abs.txt", b"x"),
            ("a/../../escaped.txt", b"x"),
            ("CON.txt", b"x"),
            ("bad:name.txt", b"x"),
            ("trailing. ", b"x"),
        ]
        for index, entry in enumerate(cases):
            with self.subTest(entry=entry):
                archive = self.base / f"bad-{index}.zip"
                archive.write_bytes(self.zip_bytes([entry]))
                out = self.base / f"bad-out-{index}"
                with self.assertRaises(ssh_archive.ArchiveError):
                    ssh_archive.extract_archive(str(archive), "zip", str(out))
                self.assertFalse((self.base / "escaped.txt").exists())
                side_effect = out / entry[0]
                self.assertFalse(side_effect.is_file())

    def test_duplicate_entries_and_file_directory_conflict(self):
        for entries in ([("a.txt", b"1"), ("a.txt", b"2")],
                        [("folder/file.txt", b"one"), ("FOLDER/FILE.txt", b"two")],
                        [("a", b"1"), ("a/b.txt", b"2")]):
            archive = self.base / "dupe.zip"
            archive.write_bytes(self.zip_bytes(entries))
            with self.assertRaises(ssh_archive.ArchiveError) as caught:
                ssh_archive.extract_archive(str(archive), "zip", str(self.base / "dupe-out"))
            self.assertEqual(caught.exception.code, "ARCHIVE_INVALID")

    def test_rejects_zip_symlink_and_tar_links(self):
        buffer = io.BytesIO()
        with zipfile.ZipFile(buffer, "w") as archive:
            info = zipfile.ZipInfo("link")
            info.external_attr = (stat.S_IFLNK | 0o777) << 16
            archive.writestr(info, "target")
        path = self.base / "link.zip"
        path.write_bytes(buffer.getvalue())
        with self.assertRaises(ssh_archive.ArchiveError) as caught:
            ssh_archive.extract_archive(str(path), "zip", str(self.base / "link-out"))
        self.assertEqual(caught.exception.code, "ARCHIVE_UNSAFE")

        tar_path = self.base / "link.tar"
        with tarfile.open(tar_path, "w") as archive:
            info = tarfile.TarInfo("link")
            info.type = tarfile.SYMTYPE
            info.linkname = "/etc/passwd"
            archive.addfile(info)
        with self.assertRaises(ssh_archive.ArchiveError) as caught:
            ssh_archive.extract_archive(str(tar_path), "tar", str(self.base / "tar-link-out"))
        self.assertEqual(caught.exception.code, "ARCHIVE_UNSAFE")

    def test_cancel_and_bad_archive_errors(self):
        def cancelled():
            return True
        out = self.base / "cancel-out"
        with self.assertRaises(ssh_archive.ArchiveError) as caught:
            ssh_archive.create_archive(str(self.source), str(self.base / "cancelled.zip"), "zip", cancelled)
        self.assertEqual(caught.exception.code, "TRANSFER_CANCELED")
        broken = self.base / "broken.zip"
        broken.write_bytes(b"not-a-zip")
        with self.assertRaises(ssh_archive.ArchiveError) as caught:
            ssh_archive.extract_archive(str(broken), "zip", str(out))
        self.assertEqual(caught.exception.code, "ARCHIVE_INVALID")


if __name__ == "__main__":
    unittest.main()
