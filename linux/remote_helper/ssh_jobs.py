"""Folder transfer and archive jobs for the Linux GTK SFTP backend.

Remote trees are streamed over Paramiko's existing SFTP transport. Local staging
is private, and the final local folder or remote directory is published only
after all content has completed successfully.
"""
from __future__ import annotations

import os
import posixpath
import secrets
import shutil
import stat
import tempfile
import threading
import time
import errno
from typing import Any

from . import ssh_archive


CHUNK = 65536


class ArchiveJobsMixin:
    @staticmethod
    def _workspace_error(code: str, message: str) -> Exception:
        from .ssh_workspace import SshWorkspaceError
        return SshWorkspaceError(code, message)

    def _archive_error(self, exc: ssh_archive.ArchiveError) -> Exception:
        return self._workspace_error(exc.code, str(exc))

    def _job_send(self, event_id: str, direction: str, state: str, name: str, remote: str,
                  total: int = 0, done: int = 0, skipped: int = 0, message: str = "") -> None:
        self._send({"t": "transfer", "id": event_id, "direction": direction, "state": state,
                    "name": name, "remotePath": remote, "total": max(0, int(total)),
                    "done": max(0, int(done)), "skipped": max(0, int(skipped)), "message": message})

    def _job_cancelled(self, cancel: threading.Event) -> bool:
        return cancel.is_set() or self._closed

    def _job_check(self, cancel: threading.Event) -> None:
        if self._job_cancelled(cancel):
            raise self._workspace_error("TRANSFER_CANCELED", "操作已取消。")

    def _job_start(self) -> threading.Event:
        with self._gate:
            self._begin_transfer()
            cancel = threading.Event()
            self._cancel = cancel
            return cancel

    def _job_finish(self, cancel: threading.Event) -> None:
        with self._gate:
            if self._cancel is cancel:
                self._cancel = None
            self._end_transfer()

    def _job_failure(self, exc: Exception, event_id: str, direction: str, name: str,
                     remote: str, total: int, done: int, skipped: int) -> None:
        from .ssh_workspace import SshWorkspaceError
        if isinstance(exc, SshWorkspaceError):
            code, message = exc.code, str(exc)
        else:
            code = "LOCAL_IO_FAILED" if isinstance(exc, OSError) else "TRANSFER_FAILED"
            message = "本地暂存或保存失败，请检查磁盘空间和权限。" if code == "LOCAL_IO_FAILED" else "文件操作失败，请检查远端连接与本地文件权限。"
        self.log("SSH_JOB_FAILED direction=%s code=%s type=%s" % (direction, code, type(exc).__name__))
        state = "canceled" if code == "TRANSFER_CANCELED" else "failed"
        self._job_send(event_id, direction, state, name, remote, total, done, skipped,
                       "" if state == "canceled" else message)

    def _remote_plan(self, sftp: Any, source: str) -> dict[str, Any]:
        from .ssh_workspace import SshWorkspaceError
        source = self._path(source)
        try:
            attrs = sftp.lstat(source)
        except Exception as exc:
            raise self._translate(exc) from exc
        mode = attrs.st_mode or 0
        name = posixpath.basename(source.rstrip("/")) or "/"
        if stat.S_ISLNK(mode):
            raise SshWorkspaceError("ARCHIVE_UNSUPPORTED", "不支持直接下载、压缩或解压符号链接，请选择实际的文件或文件夹。")
        if not ssh_archive.is_portable_segment(name):
            raise SshWorkspaceError("ARCHIVE_UNSAFE_NAME", "名称 “" + name + "” 包含当前系统不支持的字符。")
        items: list[tuple[str, bool, int]] = []
        total = 0
        skipped = 0
        names: set[str] = set()
        if stat.S_ISDIR(mode):
            def visit(directory: str, prefix: str) -> None:
                nonlocal total, skipped
                try:
                    children = list(sftp.listdir_attr(directory))
                except Exception as exc:
                    raise self._translate(exc) from exc
                for child in children:
                    name = child.filename
                    if name in (".", "..") or not name:
                        continue
                    child_mode = child.st_mode or 0
                    if stat.S_ISLNK(child_mode):
                        skipped += 1
                        continue
                    relative = prefix + name
                    if not ssh_archive.is_portable_segment(name):
                        raise SshWorkspaceError("ARCHIVE_UNSAFE_NAME", "名称 “" + name + "” 包含当前系统不支持的字符。")
                    if len(items) >= ssh_archive.MAX_ENTRIES:
                        raise SshWorkspaceError("ARCHIVE_TOO_LARGE", "源目录中的项目数量过多，无法安全处理。")
                    key = relative.casefold()
                    if key in names:
                        raise SshWorkspaceError("ARCHIVE_UNSAFE_NAME", "源目录中存在仅大小写不同的同名项目，无法安全处理。")
                    path = posixpath.join(directory, name)
                    if stat.S_ISDIR(child_mode):
                        names.add(key)
                        items.append((relative, True, 0))
                        visit(path, relative + "/")
                    elif stat.S_ISREG(child_mode):
                        size = int(child.st_size or 0)
                        if size < 0 or total > (2 ** 63 - 1) - size:
                            raise SshWorkspaceError("ARCHIVE_TOO_LARGE", "源目录总大小超出可处理范围。")
                        names.add(key)
                        total += size
                        items.append((relative, False, size))
                    else:
                        skipped += 1
            visit(source, "")
            return {"source": source, "rootName": name, "isDir": True, "items": items,
                    "total": total, "skipped": skipped}
        if stat.S_ISREG(mode):
            size = int(attrs.st_size or 0)
            if size < 0:
                raise SshWorkspaceError("ARCHIVE_TOO_LARGE", "文件大小超出可处理范围。")
            items.append(("", False, size))
            return {"source": source, "rootName": name, "isDir": False, "items": items,
                    "total": size, "skipped": 0}
        raise SshWorkspaceError("ARCHIVE_UNSUPPORTED", "只支持普通文件或文件夹，不能处理特殊文件。")

    def _job_remote(self, relative: str, root: str = "") -> str:
        if not relative:
            return root
        for part in relative.split("/"):
            if part in ("", ".", "..") or not ssh_archive.is_portable_segment(part):
                raise self._workspace_error("INVALID_PATH", "远端相对路径无效。")
        return posixpath.join(root, relative)

    def _remote_exists(self, sftp: Any, path: str) -> bool:
        try:
            sftp.lstat(path)
            return True
        except OSError as exc:
            if isinstance(exc, FileNotFoundError) or exc.errno == errno.ENOENT:
                return False
            raise
        except Exception as exc:
            if type(exc).__name__ == "NoSuchFile":
                return False
            raise

    def _reserve_remote_file(self, sftp: Any, target: str, name: str) -> None:
        from .ssh_workspace import SshWorkspaceError
        try:
            try:
                handle = sftp.open(target, "x")
            except Exception as exc:
                try:
                    occupied = self._remote_exists(sftp, target)
                except Exception:
                    occupied = False
                if occupied:
                    raise SshWorkspaceError("REMOTE_EXISTS", "远端已存在同名文件：" + name + "。请先重命名或删除它。") from exc
                raise self._translate(exc) from exc
            handle.close()
        except SshWorkspaceError:
            raise
        except Exception as exc:
            raise self._translate(exc) from exc

    def _reserve_remote_directory(self, sftp: Any, target: str, name: str) -> None:
        from .ssh_workspace import SshWorkspaceError
        try:
            sftp.mkdir(target)
        except Exception as exc:
            try:
                occupied = self._remote_exists(sftp, target)
            except Exception:
                occupied = False
            if occupied:
                raise SshWorkspaceError("PATH_EXISTS", "解压目标文件夹已存在：" + name + "。请先重命名或删除它。") from exc
            raise self._translate(exc) from exc

    def _cleanup_remote_reservation(self, sftp: Any, target: str, is_dir: bool) -> None:
        # Only remove an empty placeholder of the exact kind this job reserved.
        try:
            attrs = sftp.lstat(target)
            mode = attrs.st_mode or 0
            if is_dir:
                if stat.S_ISDIR(mode) and not sftp.listdir_attr(target):
                    sftp.rmdir(target)
            elif stat.S_ISREG(mode) and int(attrs.st_size or 0) == 0:
                sftp.remove(target)
        except Exception:
            pass

    def _download_items(self, sftp: Any, plan: dict[str, Any], destination: str,
                        cancel: threading.Event, progress: Any) -> None:
        from .ssh_workspace import SshWorkspaceError
        if plan["isDir"]:
            try:
                os.makedirs(destination, exist_ok=True)
            except OSError as exc:
                raise self._workspace_error("LOCAL_IO_FAILED", "无法创建本地暂存文件夹。") from exc
        for relative, is_dir, _length in plan["items"]:
            self._job_check(cancel)
            local = destination if not relative else os.path.join(destination, *relative.split("/"))
            remote = self._job_remote(relative, plan["source"])
            if is_dir:
                try:
                    os.makedirs(local, mode=0o755, exist_ok=True)
                except OSError as exc:
                    raise self._workspace_error("LOCAL_IO_FAILED", "无法创建本地暂存文件夹。") from exc
                continue
            try:
                os.makedirs(os.path.dirname(local), mode=0o755, exist_ok=True)
                target = open(local, "xb")
            except OSError as exc:
                raise self._workspace_error("LOCAL_IO_FAILED", "无法写入本地暂存文件。") from exc
            source = None
            try:
                try:
                    source = sftp.open(remote, "rb")
                except Exception as exc:
                    raise self._translate(exc) from exc
                with target:
                    while True:
                        self._job_check(cancel)
                        try:
                            chunk = source.read(CHUNK)
                        except Exception as exc:
                            raise self._translate(exc) from exc
                        if not chunk:
                            break
                        try:
                            target.write(chunk)
                        except OSError as exc:
                            raise SshWorkspaceError("LOCAL_IO_FAILED", "写入本地暂存文件失败，可能是磁盘空间不足。") from exc
                        progress(len(chunk))
            finally:
                if source is not None:
                    try:
                        source.close()
                    except Exception:
                        pass

    def _upload_tree(self, sftp: Any, root: str, staging: str, cancel: threading.Event,
                     entries: list[tuple[str, bool, str, int]], progress: Any) -> None:
        from .ssh_workspace import SshWorkspaceError
        try:
            sftp.mkdir(staging)
        except Exception as exc:
            raise self._translate(exc) from exc
        for relative, is_dir, local, _length in entries:
            self._job_check(cancel)
            remote = self._job_remote(relative, staging) if relative else staging
            try:
                if is_dir:
                    sftp.mkdir(remote)
                    continue
            except Exception as exc:
                raise self._translate(exc) from exc
            try:
                source = open(local, "rb")
            except OSError as exc:
                raise SshWorkspaceError("LOCAL_IO_FAILED", "无法读取本地暂存文件。") from exc
            target = None
            try:
                try:
                    target = sftp.open(remote, "wb")
                except Exception as exc:
                    raise self._translate(exc) from exc
                with source:
                    while True:
                        self._job_check(cancel)
                        try:
                            chunk = source.read(CHUNK)
                        except OSError as exc:
                            raise SshWorkspaceError("LOCAL_IO_FAILED", "读取本地暂存文件失败。") from exc
                        if not chunk:
                            break
                        try:
                            target.write(chunk)
                        except Exception as exc:
                            raise self._translate(exc) from exc
                        progress(len(chunk))
                target.close()
                target = None
            finally:
                if target is not None:
                    try:
                        target.close()
                    except Exception:
                        pass

    def _publish_remote_folder(self, sftp: Any, staging: str, target: str, name: str) -> None:
        # The destination is our empty reservation. OpenSSH posix-rename atomically
        # replaces only that empty directory and refuses if another process wrote into it.
        try:
            sftp.posix_rename(staging, target)
        except Exception as exc:
            raise self._translate(exc) from exc

    def _job_sftp(self) -> Any:
        with self._gate:
            return self._require_sftp()

    # ── folder download ───────────────────────────────────
    def _download_directory_worker(self, source: str, local_parent: str, event_id: str) -> None:
        from .ssh_workspace import SshWorkspaceError
        cancel = threading.Event()
        direction = "download"
        name = posixpath.basename(source.rstrip("/")) or "/"
        total = done = skipped = 0
        staging: str | None = None
        last = [0.0]
        with self._gate:
            self._cancel = cancel
        try:
            sftp = self._job_sftp()
            plan = self._remote_plan(sftp, source)
            name, total, skipped = plan["rootName"], plan["total"], plan["skipped"]
            if not plan["isDir"]:
                raise SshWorkspaceError("NOT_DIRECTORY", "所选项目不是文件夹。")
            parent = os.path.abspath(os.path.expanduser(local_parent))
            if not os.path.isdir(parent):
                raise SshWorkspaceError("LOCAL_IO_FAILED", "本地保存位置不存在。")
            target = os.path.join(parent, name)
            if os.path.lexists(target):
                raise SshWorkspaceError("PATH_EXISTS", "本地已存在同名项目：" + name + "。请先重命名或删除它。")
            self._job_send(event_id, direction, "started", name, source, total, 0, skipped)
            try:
                staging = tempfile.mkdtemp(prefix=".remote-helper-", suffix=".part", dir=parent)
            except OSError as exc:
                raise SshWorkspaceError("LOCAL_IO_FAILED", "无法在所选位置创建本地暂存文件夹。") from exc

            def progress(count: int) -> None:
                nonlocal done
                done += count
                now = time.monotonic()
                if now - last[0] >= 0.08:
                    last[0] = now
                    self._job_send(event_id, direction, "progress", name, source, total, min(done, total), skipped)

            self._download_items(sftp, plan, staging, cancel, progress)
            self._job_check(cancel)
            if os.path.lexists(target):
                raise SshWorkspaceError("PATH_EXISTS", "本地已存在同名项目：" + name + "。请先重命名或删除它。")
            try:
                os.rename(staging, target)
            except OSError as exc:
                raise SshWorkspaceError("LOCAL_IO_FAILED", "发布已下载的文件夹失败，请检查目标位置。") from exc
            staging = None
            self._job_send(event_id, direction, "completed", name, source, total, total, skipped)
        except Exception as exc:
            self._job_failure(exc, event_id, direction, name, source, total, done, skipped)
        finally:
            if staging is not None:
                try:
                    shutil.rmtree(staging)
                except OSError:
                    pass
            with self._gate:
                if self._cancel is cancel:
                    self._cancel = None
                self._end_transfer()

    # ── compress ──────────────────────────────────────────
    def _compress(self, message: dict[str, Any]) -> dict[str, Any]:
        source = self._path(message.get("path"))
        fmt = message.get("format")
        requested = message.get("name", "")
        if not isinstance(fmt, str):
            raise self._workspace_error("UNSUPPORTED_ARCHIVE", "不支持此压缩格式。支持 ZIP、TAR 与 TAR.GZ。")
        if not isinstance(requested, str):
            raise self._workspace_error("INVALID_NAME", "压缩包名称无效。")
        try:
            final_name = ssh_archive.archive_name(requested, fmt)
        except ssh_archive.ArchiveError as exc:
            raise self._archive_error(exc) from exc
        parent = posixpath.dirname(source)
        target = posixpath.join(parent, final_name)
        if target == source:
            raise self._workspace_error("INVALID_NAME", "压缩包名称不能与源项目相同。")
        if self._protected(target):
            raise self._workspace_error("PROTECTED_PATH", "系统目录及主目录本身受到保护。")
        cancel = self._job_start()
        threading.Thread(target=self._compress_worker, args=(source, target, final_name, fmt, cancel),
                         name="rh-sftp-compress", daemon=True).start()
        return {"started": True, "name": final_name}

    def _compress_worker(self, source: str, target: str, final_name: str, fmt: str, cancel: threading.Event) -> None:
        from .ssh_workspace import SshWorkspaceError
        event_id = "arc-" + secrets.token_hex(6)
        direction = "compress"
        total = done = skipped = 0
        temp_root: str | None = None
        temp_remote: str | None = None
        reserved_target = False
        sftp: Any = None
        last = [0.0]
        name = final_name
        try:
            sftp = self._job_sftp()
            plan = self._remote_plan(sftp, source)
            name, skipped = final_name, plan["skipped"]
            target = posixpath.join(posixpath.dirname(plan["source"]), final_name)
            if target == plan["source"]:
                raise SshWorkspaceError("INVALID_NAME", "压缩包名称不能与源项目相同。")
            if self._protected(target):
                raise SshWorkspaceError("PROTECTED_PATH", "系统目录及主目录本身受到保护。")
            if self._remote_exists(sftp, target):
                raise SshWorkspaceError("REMOTE_EXISTS", "远端已存在同名文件：" + final_name + "。请先重命名或删除它。")
            total = plan["total"]
            self._job_send(event_id, direction, "started", name, plan["source"], total, 0, skipped)
            try:
                temp_root = tempfile.mkdtemp(prefix="remote-helper-")
                payload = os.path.join(temp_root, "payload")
                os.makedirs(payload, mode=0o700)
            except OSError as exc:
                raise SshWorkspaceError("LOCAL_IO_FAILED", "无法创建本地暂存目录。") from exc

            def progress(count: int) -> None:
                nonlocal done
                done += count
                now = time.monotonic()
                if now - last[0] >= 0.08:
                    last[0] = now
                    self._job_send(event_id, direction, "progress", name, plan["source"], total, min(done, total), skipped)

            content = os.path.join(payload, plan["rootName"])
            self._download_items(sftp, plan, content, cancel, progress)
            self._job_check(cancel)
            local_archive = os.path.join(temp_root, final_name)
            try:
                ssh_archive.create_archive(payload, local_archive, fmt, cancelled=lambda: self._job_cancelled(cancel))
            except ssh_archive.ArchiveError as exc:
                raise self._archive_error(exc) from exc
            try:
                archive_length = os.path.getsize(local_archive)
            except OSError as exc:
                raise SshWorkspaceError("LOCAL_IO_FAILED", "无法读取本地暂存压缩包。") from exc
            base_done = plan["total"]
            done = base_done
            total = base_done + archive_length
            self._job_send(event_id, direction, "progress", name, plan["source"], total, done, skipped)
            if self._remote_exists(sftp, target):
                raise SshWorkspaceError("REMOTE_EXISTS", "远端已存在同名文件：" + final_name + "。请先重命名或删除它。")
            temp_remote = posixpath.join(posixpath.dirname(target), ".remote-helper-" + secrets.token_hex(12) + ".part")
            source_stream = target_stream = None
            try:
                self._reserve_remote_file(sftp, target, final_name)
                reserved_target = True
                try:
                    source_stream = open(local_archive, "rb")
                except OSError as exc:
                    raise SshWorkspaceError("LOCAL_IO_FAILED", "无法读取本地暂存压缩包。") from exc
                try:
                    target_stream = sftp.open(temp_remote, "wb")
                except Exception as exc:
                    raise self._translate(exc) from exc
                while True:
                    self._job_check(cancel)
                    try:
                        chunk = source_stream.read(CHUNK)
                    except OSError as exc:
                        raise SshWorkspaceError("LOCAL_IO_FAILED", "读取本地暂存压缩包失败。") from exc
                    if not chunk:
                        break
                    try:
                        target_stream.write(chunk)
                    except Exception as exc:
                        raise self._translate(exc) from exc
                    done += len(chunk)
                    now = time.monotonic()
                    if now - last[0] >= 0.08:
                        last[0] = now
                        self._job_send(event_id, direction, "progress", name, plan["source"], total, min(done, total), skipped)
            finally:
                for stream in (source_stream, target_stream):
                    if stream is not None:
                        try:
                            stream.close()
                        except Exception:
                            pass
            self._job_check(cancel)
            try:
                sftp.posix_rename(temp_remote, target)
            except Exception as exc:
                raise self._translate(exc) from exc
            temp_remote = None
            reserved_target = False
            done = total
            self._job_send(event_id, direction, "completed", name, target, total, total, skipped)
        except Exception as exc:
            self._job_failure(exc, event_id, direction, name, target, total, done, skipped)
        finally:
            if temp_remote is not None:
                try:
                    sftp.remove(temp_remote)
                except Exception:
                    pass
            if reserved_target:
                self._cleanup_remote_reservation(sftp, target, False)
            if temp_root is not None:
                try:
                    shutil.rmtree(temp_root)
                except OSError:
                    pass
            self._job_finish(cancel)

    # ── extract ───────────────────────────────────────────
    def _extract(self, message: dict[str, Any]) -> dict[str, Any]:
        source = self._path(message.get("path"))
        archive_name = posixpath.basename(source)
        fmt = ssh_archive.format_of(archive_name)
        if fmt is None:
            raise self._workspace_error("UNSUPPORTED_ARCHIVE", "不支持此压缩格式。支持 ZIP、TAR 与 TAR.GZ。")
        try:
            stem = ssh_archive.archive_folder(archive_name).strip()
        except ssh_archive.ArchiveError as exc:
            raise self._archive_error(exc) from exc
        if not ssh_archive.is_portable_segment(stem):
            raise self._workspace_error("INVALID_NAME", "无法根据压缩包名称生成安全的输出文件夹名称。")
        target = posixpath.join(posixpath.dirname(source), stem)
        if target == source or self._protected(target):
            raise self._workspace_error("PROTECTED_PATH", "系统目录及主目录本身受到保护。")
        cancel = self._job_start()
        threading.Thread(target=self._extract_worker, args=(source, target, archive_name, fmt, cancel),
                         name="rh-sftp-extract", daemon=True).start()
        return {"started": True, "name": archive_name}

    def _extract_worker(self, source: str, target: str, archive_name: str, fmt: str, cancel: threading.Event) -> None:
        from .ssh_workspace import SshWorkspaceError
        event_id = "arc-" + secrets.token_hex(6)
        direction = "extract"
        total = done = 0
        temp_root: str | None = None
        staging: str | None = None
        reserved_target = False
        sftp: Any = None
        last = [0.0]
        name = archive_name
        try:
            sftp = self._job_sftp()
            try:
                attrs = sftp.lstat(source)
            except Exception as exc:
                raise self._translate(exc) from exc
            if not stat.S_ISREG(attrs.st_mode or 0):
                raise SshWorkspaceError("UNSUPPORTED_ARCHIVE", "请选择普通的 ZIP、TAR 或 TAR.GZ 文件。")
            archive_length = int(attrs.st_size or 0)
            if archive_length < 0:
                raise SshWorkspaceError("ARCHIVE_TOO_LARGE", "压缩包大小超出可处理范围。")
            if self._remote_exists(sftp, target):
                raise SshWorkspaceError("PATH_EXISTS", "解压目标文件夹已存在：" + posixpath.basename(target) + "。请先重命名或删除它。")
            total = archive_length
            self._job_send(event_id, direction, "started", name, source, total, 0, 0)
            try:
                temp_root = tempfile.mkdtemp(prefix="remote-helper-")
                local_archive = os.path.join(temp_root, archive_name)
                extracted_root = os.path.join(temp_root, "extracted")
                target_file = open(local_archive, "xb")
            except OSError as exc:
                raise SshWorkspaceError("LOCAL_IO_FAILED", "无法创建本地解压暂存目录。") from exc
            remote_stream = None
            try:
                try:
                    remote_stream = sftp.open(source, "rb")
                except Exception as exc:
                    raise self._translate(exc) from exc
                with target_file:
                    while True:
                        self._job_check(cancel)
                        try:
                            chunk = remote_stream.read(CHUNK)
                        except Exception as exc:
                            raise self._translate(exc) from exc
                        if not chunk:
                            break
                        try:
                            target_file.write(chunk)
                        except OSError as exc:
                            raise SshWorkspaceError("LOCAL_IO_FAILED", "写入压缩包暂存文件失败，可能是磁盘空间不足。") from exc
                        done += len(chunk)
                        now = time.monotonic()
                        if now - last[0] >= 0.08:
                            last[0] = now
                            self._job_send(event_id, direction, "progress", name, source, total, min(done, total), 0)
            finally:
                if remote_stream is not None:
                    try:
                        remote_stream.close()
                    except Exception:
                        pass
            self._job_check(cancel)
            try:
                ssh_archive.extract_archive(local_archive, fmt, extracted_root,
                                            cancelled=lambda: self._job_cancelled(cancel))
            except ssh_archive.ArchiveError as exc:
                raise self._archive_error(exc) from exc
            entries: list[tuple[str, bool, str, int]] = []
            extracted_total = 0
            try:
                for directory, dirs, files in os.walk(extracted_root, topdown=True, followlinks=False):
                    dirs.sort()
                    files.sort()
                    for child in dirs:
                        full = os.path.join(directory, child)
                        rel = os.path.relpath(full, extracted_root).replace(os.sep, "/")
                        entries.append((rel, True, full, 0))
                    for child in files:
                        self._job_check(cancel)
                        full = os.path.join(directory, child)
                        length = os.path.getsize(full)
                        extracted_total += length
                        rel = os.path.relpath(full, extracted_root).replace(os.sep, "/")
                        entries.append((rel, False, full, length))
                if len(entries) > ssh_archive.MAX_ENTRIES or total > (2 ** 63 - 1) - extracted_total:
                    raise SshWorkspaceError("ARCHIVE_TOO_LARGE", "解压后的项目数量或大小超出可处理范围。")
            except OSError as exc:
                raise SshWorkspaceError("LOCAL_IO_FAILED", "无法读取已解压的暂存文件。") from exc
            base_done = archive_length
            done = base_done
            total = archive_length + extracted_total
            self._job_send(event_id, direction, "progress", name, source, total, done, 0)

            def progress(count: int) -> None:
                nonlocal done
                done += count
                now = time.monotonic()
                if now - last[0] >= 0.08:
                    last[0] = now
                    self._job_send(event_id, direction, "progress", name, source, total, min(done, total), 0)

            if self._remote_exists(sftp, target):
                raise SshWorkspaceError("PATH_EXISTS", "解压目标文件夹已存在：" + posixpath.basename(target) + "。请先重命名或删除它。")
            staging = posixpath.join(posixpath.dirname(target), ".remote-helper-" + secrets.token_hex(12) + ".part")
            self._reserve_remote_directory(sftp, target, posixpath.basename(target))
            reserved_target = True
            self._upload_tree(sftp, source, staging, cancel, entries, progress)
            self._job_check(cancel)
            self._publish_remote_folder(sftp, staging, target, posixpath.basename(target))
            staging = None
            reserved_target = False
            done = total
            self._job_send(event_id, direction, "completed", name, target, total, total, 0)
        except Exception as exc:
            self._job_failure(exc, event_id, direction, name, target, total, done, 0)
        finally:
            if staging is not None:
                try:
                    sftp = self._job_sftp()
                    self._remove_tree(sftp, staging)
                except Exception:
                    pass
            if reserved_target and sftp is not None:
                self._cleanup_remote_reservation(sftp, target, True)
            if temp_root is not None:
                try:
                    shutil.rmtree(temp_root)
                except OSError:
                    pass
            self._job_finish(cancel)
