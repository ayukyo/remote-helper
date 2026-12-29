"""In-process ZIP/TAR/TAR.GZ codec for the Linux SFTP workbench.

Only ordinary files and directories are accepted. Archive names are normalized to
POSIX relative paths and checked for portability before any local write occurs.
"""
from __future__ import annotations

import os
import posixpath
import shutil
import stat
import tarfile
import time
import zipfile
import errno
from pathlib import Path
from typing import Callable

MAX_ENTRIES = 100000
MAX_EXTRACTED_BYTES = 4 * 1024 ** 3
EXPANSION_GRACE_BYTES = 256 * 1024 ** 2
MAX_EXPANSION_RATIO = 100
_CHUNK = 65536
_RESERVED = {"CON", "PRN", "AUX", "NUL", *(f"COM{i}" for i in range(1, 10)), *(f"LPT{i}" for i in range(1, 10))}
_INVALID_CHARS = set('<>:"|?*\\')


class ArchiveError(Exception):
    def __init__(self, code: str, message: str):
        super().__init__(message)
        self.code = code


def _fail(code: str, message: str):
    raise ArchiveError(code, message)


def extension(fmt: str) -> str:
    if fmt == "zip":
        return ".zip"
    if fmt == "tar":
        return ".tar"
    if fmt == "tar.gz":
        return ".tar.gz"
    _fail("UNSUPPORTED_ARCHIVE", "不支持此压缩格式。支持 ZIP、TAR 与 TAR.GZ。")


def format_of(path: str) -> str | None:
    name = posixpath.basename(path).lower()
    if name.endswith(".tar.gz"):
        return "tar.gz"
    if name.endswith(".tgz"):
        return "tar.gz"
    if name.endswith(".zip"):
        return "zip"
    if name.endswith(".tar"):
        return "tar"
    return None


def is_portable_segment(name: str) -> bool:
    if not name or name in (".", "..") or name.endswith((".", " ")) or name != name.strip():
        return False
    try:
        if len(name.encode("utf-8")) > 255:
            return False
    except UnicodeEncodeError:
        return False
    if any(ch in _INVALID_CHARS or ord(ch) < 32 or ord(ch) == 127 for ch in name):
        return False
    return name.split(".")[0].upper() not in _RESERVED


def archive_name(name: str, fmt: str) -> str:
    suffix = extension(fmt)
    name = name.strip()
    if not name.lower().endswith(suffix):
        name += suffix
    if not is_portable_segment(name):
        _fail("INVALID_NAME", "压缩包名称包含当前系统不支持的字符。")
    return name


def archive_folder(name: str) -> str:
    lower = name.lower()
    for suffix in (".tar.gz", ".tgz", ".zip", ".tar"):
        if lower.endswith(suffix):
            return name[:-len(suffix)]
    _fail("UNSUPPORTED_ARCHIVE", "不支持此压缩格式。支持 ZIP、TAR 与 TAR.GZ。")


def _segments(raw: str, *, directory: bool = False) -> tuple[str, ...]:
    if not raw or "\x00" in raw or raw.startswith("/"):
        _fail("ARCHIVE_UNSAFE", "归档包含绝对路径或无效名称，已拒绝处理。")
    # Do not reinterpret backslashes as separators: POSIX permits them in names,
    # while the shared cross-platform workspace rejects them as unportable.
    text = raw
    if directory or text.endswith("/"):
        text = text.rstrip("/")
    # Only a leading "./" is an accepted relative prefix. Every other component
    # must be a portable ordinary name; ".." is always rejected.
    parts = text.split("/")
    if parts and parts[0] == ".":
        parts = parts[1:]
    if not parts:
        if directory:
            return ()
        _fail("ARCHIVE_UNSAFE", "归档条目没有有效名称。")
    for part in parts:
        if part in ("", ".", ".."):
            _fail("ARCHIVE_UNSAFE", "归档包含不安全的相对路径，已拒绝处理。")
        if not is_portable_segment(part):
            _fail("ARCHIVE_UNSAFE_NAME", "归档条目 “" + raw + "” 包含当前系统不支持的名称。")
    return tuple(parts)


def _check_cancel(cancelled: Callable[[], bool] | None) -> None:
    if cancelled is not None and cancelled():
        _fail("TRANSFER_CANCELED", "操作已取消。")


def _copy(source, target, expected: int, budget: list[int], cancelled=None) -> None:
    written = 0
    while True:
        _check_cancel(cancelled)
        chunk = source.read(_CHUNK)
        if not chunk:
            break
        written += len(chunk)
        budget[0] -= len(chunk)
        if written > expected or budget[0] < 0:
            _fail("ARCHIVE_TOO_LARGE", "归档内容超出可用磁盘空间或安全限制。")
        target.write(chunk)
    if written != expected:
        _fail("ARCHIVE_INVALID", "压缩包内容不完整或已损坏。")
    target.flush()


def create_archive(content_root: str, archive_path: str, fmt: str, cancelled=None) -> None:
    extension(fmt)
    items: list[tuple[str, str, bool]] = []
    for directory, dirs, files in os.walk(content_root, topdown=True, followlinks=False):
        dirs.sort()
        files.sort()
        for name in list(dirs):
            path = os.path.join(directory, name)
            if os.path.islink(path):
                _fail("ARCHIVE_UNSUPPORTED", "不支持直接压缩符号链接。")
            if not is_portable_segment(name):
                _fail("ARCHIVE_UNSAFE_NAME", "名称 “" + name + "” 包含当前系统不支持的字符。")
            rel = os.path.relpath(path, content_root).replace(os.sep, "/")
            items.append((path, rel, True))
        for name in files:
            _check_cancel(cancelled)
            path = os.path.join(directory, name)
            mode = os.lstat(path).st_mode
            if stat.S_ISLNK(mode):
                _fail("ARCHIVE_UNSUPPORTED", "不支持直接压缩符号链接。")
            if not stat.S_ISREG(mode):
                _fail("ARCHIVE_UNSUPPORTED", "只支持普通文件或文件夹。")
            if not is_portable_segment(name):
                _fail("ARCHIVE_UNSAFE_NAME", "文件 “" + name + "” 的名称包含当前系统不支持的字符。")
            rel = os.path.relpath(path, content_root).replace(os.sep, "/")
            items.append((path, rel, False))
        if len(items) > MAX_ENTRIES:
            _fail("ARCHIVE_TOO_LARGE", "源目录中的项目数量过多，无法安全处理。")
    if fmt == "zip":
        with zipfile.ZipFile(archive_path, "w", compression=zipfile.ZIP_DEFLATED, allowZip64=True) as archive:
            for path, rel, is_dir in items:
                _check_cancel(cancelled)
                info = zipfile.ZipInfo(rel + ("/" if is_dir else ""), date_time=(1980, 1, 1, 0, 0, 0))
                st = os.stat(path)
                info.external_attr = ((stat.S_IFDIR | 0o755) if is_dir else (stat.S_IFREG | (0o755 if st.st_mode & 0o111 else 0o644))) << 16
                if is_dir:
                    archive.writestr(info, b"")
                else:
                    info.compress_type = zipfile.ZIP_DEFLATED
                    with open(path, "rb") as source, archive.open(info, "w", force_zip64=True) as target:
                        while True:
                            _check_cancel(cancelled)
                            chunk = source.read(_CHUNK)
                            if not chunk:
                                break
                            target.write(chunk)
        return
    mode = "w:gz" if fmt == "tar.gz" else "w"
    with tarfile.open(archive_path, mode, format=tarfile.PAX_FORMAT) as archive:
        for path, rel, _is_dir in items:
            _check_cancel(cancelled)
            info = archive.gettarinfo(path, arcname=rel)
            info.uid = info.gid = 0
            info.uname = info.gname = ""
            if info.isdir():
                archive.addfile(info)
            elif info.isfile():
                with open(path, "rb") as source:
                    archive.addfile(info, source)
            else:
                _fail("ARCHIVE_UNSUPPORTED", "只支持普通文件或文件夹。")


def extract_archive(archive_path: str, fmt: str, destination_root: str, cancelled=None, *,
                    max_extracted_bytes: int = MAX_EXTRACTED_BYTES,
                    expansion_grace_bytes: int = EXPANSION_GRACE_BYTES,
                    max_expansion_ratio: int = MAX_EXPANSION_RATIO) -> None:
    extension(fmt)
    if max_extracted_bytes <= 0 or expansion_grace_bytes <= 0 or max_expansion_ratio <= 0:
        raise ValueError("archive limits must be positive")
    os.makedirs(destination_root, exist_ok=True)
    free = shutil.disk_usage(destination_root).free
    archive_size = os.path.getsize(archive_path)
    allowed = min(max_extracted_bytes, max(expansion_grace_bytes, archive_size * max_expansion_ratio))
    budget = [min(max(0, free - 64 * 1024 * 1024), allowed)]
    seen: dict[str, bool] = {}
    created_dirs: set[str] = {""}
    count = 0

    def accept(raw_name: str, is_dir: bool) -> str:
        nonlocal count
        count += 1
        if count > MAX_ENTRIES:
            _fail("ARCHIVE_TOO_LARGE", "压缩包内项目过多，无法解压。")
        parts = _segments(raw_name, directory=is_dir)
        if not parts:
            return ""
        relative = "/".join(parts)
        key = relative.casefold()
        if key in seen:
            _fail("ARCHIVE_INVALID", "压缩包包含重复条目，无法解压。")
        # A file cannot also be the parent directory of another entry.
        for i in range(1, len(parts)):
            parent_key = "/".join(parts[:i]).casefold()
            if parent_key in seen and not seen[parent_key]:
                _fail("ARCHIVE_INVALID", "压缩包中的文件与目录冲突。")
        seen[key] = is_dir
        return relative

    def prepare_directory(relative: str) -> None:
        parts = relative.split("/") if relative else []
        current = destination_root
        prefix: list[str] = []
        for part in parts:
            prefix.append(part)
            current = os.path.join(current, part)
            join = "/".join(prefix)
            key = join.casefold()
            if key in seen and not seen[key]:
                _fail("ARCHIVE_INVALID", "压缩包中的文件与目录冲突。")
            if key not in created_dirs:
                os.mkdir(current, 0o755)
                created_dirs.add(key)

    def target_for(relative: str) -> str:
        path = destination_root
        for part in relative.split("/"):
            path = os.path.join(path, part)
        return path

    try:
        if fmt == "zip":
            with zipfile.ZipFile(archive_path, "r", allowZip64=True) as archive:
                for info in archive.infolist():
                    _check_cancel(cancelled)
                    kind = stat.S_IFMT(info.external_attr >> 16)
                    is_dir = info.is_dir() or kind == stat.S_IFDIR
                    if kind == stat.S_IFLNK:
                        _fail("ARCHIVE_UNSAFE", "归档包含符号链接，已拒绝解压。")
                    if kind not in (0, stat.S_IFREG, stat.S_IFDIR):
                        _fail("ARCHIVE_UNSUPPORTED", "归档包含特殊文件，无法解压。")
                    if info.flag_bits & 1:
                        _fail("ARCHIVE_UNSUPPORTED", "不支持加密的压缩包。")
                    relative = accept(info.filename, is_dir)
                    if is_dir:
                        if info.file_size != 0:
                            _fail("ARCHIVE_INVALID", "目录条目包含异常数据，无法解压。")
                        if relative:
                            prepare_directory(relative)
                        continue
                    if not relative:
                        _fail("ARCHIVE_UNSAFE", "归档条目没有有效名称。")
                    prepare_directory(posixpath.dirname(relative))
                    with archive.open(info, "r") as source, open(target_for(relative), "xb") as target:
                        _copy(source, target, info.file_size, budget, cancelled)
        else:
            with tarfile.open(archive_path, "r:*") as archive:
                for member in archive:
                    _check_cancel(cancelled)
                    if member.issym() or member.islnk():
                        _fail("ARCHIVE_UNSAFE", "归档包含链接条目，已拒绝解压。")
                    if not (member.isdir() or member.isfile()) or getattr(member, "issparse", lambda: False)():
                        _fail("ARCHIVE_UNSUPPORTED", "归档包含特殊文件，无法解压。")
                    relative = accept(member.name, member.isdir())
                    if member.isdir():
                        if member.size != 0:
                            _fail("ARCHIVE_INVALID", "目录条目包含异常数据，无法解压。")
                        if relative:
                            prepare_directory(relative)
                        continue
                    if not relative:
                        _fail("ARCHIVE_UNSAFE", "归档条目没有有效名称。")
                    prepare_directory(posixpath.dirname(relative))
                    source = archive.extractfile(member)
                    if source is None:
                        if member.size != 0:
                            _fail("ARCHIVE_INVALID", "无法读取归档条目。")
                        with open(target_for(relative), "xb"):
                            pass
                    else:
                        with source, open(target_for(relative), "xb") as target:
                            _copy(source, target, member.size, budget, cancelled)
    except ArchiveError:
        raise
    except OSError as exc:
        if exc.errno in (errno.ENOSPC, errno.EDQUOT, errno.EFBIG):
            _fail("ARCHIVE_TOO_LARGE", "目标磁盘空间不足，无法完成解压。")
        _fail("ARCHIVE_INVALID", "无法解压此压缩包，请检查文件是否损坏或包含不支持的条目。")
    except (zipfile.BadZipFile, tarfile.TarError, EOFError, OSError, ValueError) as exc:
        _fail("ARCHIVE_INVALID", "无法解压此压缩包，请检查文件是否损坏或包含不支持的条目。")
