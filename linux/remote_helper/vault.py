"""Small authenticated-encryption vault for Linux.

Secrets are encrypted before they enter records.json.  The per-install key is
kept in Secret Service when available, otherwise in a private 0600 key file.
An attacker running as the same desktop user is inside the trust boundary on
both Windows DPAPI and a Linux user session; records never contain plaintext.
"""

from __future__ import annotations

import base64
import os
import secrets
from pathlib import Path

from cryptography.hazmat.primitives.ciphers.aead import AESGCM

_AAD = b"RemoteHelper.Linux.Record.v1"


class VaultUnavailable(Exception):
    pass


class SecretVault:
    def __init__(self, data_dir: Path, mode: str | None = None):
        self.data_dir = data_dir
        self.data_dir.mkdir(parents=True, exist_ok=True, mode=0o700)
        self.mode = (mode or os.environ.get("REMOTE_HELPER_VAULT") or "auto").strip().lower()
        if self.mode not in {"auto", "file", "secret"}:
            raise VaultUnavailable("REMOTE_HELPER_VAULT 只能是 auto、file 或 secret。")
        self.key_path = self.data_dir / "vault.key"
        self.label = "待初始化"
        # Select a backend eagerly so bootstrap can show the protection used.
        try:
            if self.mode in {"auto", "secret"}:
                key = self._keyring_get(create=True)
                if key is not None:
                    self._secret_key = key
                    self.label = "系统密钥库 + AES-256-GCM"
                    return
            if self.mode == "secret":
                raise VaultUnavailable("系统密钥库不可用，无法按要求保存密码。")
            self._file_key()
            self.label = "本机 0600 密钥文件 + AES-256-GCM"
        except VaultUnavailable:
            raise
        except Exception as exc:
            raise VaultUnavailable("无法初始化本机密码保护：%s" % type(exc).__name__) from exc

    def _keyring_get(self, create: bool) -> bytes | None:
        try:
            import keyring

            value = keyring.get_password("RemoteHelper", "vault-key-linux-v1")
            if value:
                raw = base64.b64decode(value, validate=True)
                if len(raw) != 32:
                    raise VaultUnavailable("系统密钥库中的 RemoteHelper 密钥长度不正确。")
                return raw
            if not create:
                return None
            raw = secrets.token_bytes(32)
            keyring.set_password("RemoteHelper", "vault-key-linux-v1", base64.b64encode(raw).decode("ascii"))
            if keyring.get_password("RemoteHelper", "vault-key-linux-v1") != base64.b64encode(raw).decode("ascii"):
                raise VaultUnavailable("系统密钥库未能保存 RemoteHelper 密钥。")
            return raw
        except VaultUnavailable:
            raise
        except Exception:
            # keyring raises several backend-specific errors when no secret
            # service is available (WSL, minimal window managers, containers).
            return None

    def _file_key(self) -> bytes:
        flags = os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0)
        try:
            fd = os.open(self.key_path, flags)
        except FileNotFoundError:
            flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, "O_NOFOLLOW", 0)
            try:
                fd = os.open(self.key_path, flags, 0o600)
            except FileExistsError:
                fd = os.open(self.key_path, os.O_RDONLY | getattr(os, "O_NOFOLLOW", 0))
                return self._read_file_key(fd)
            raw = secrets.token_bytes(32)
            try:
                os.fchmod(fd, 0o600)
                os.write(fd, raw)
                os.fsync(fd)
            finally:
                os.close(fd)
            return raw
        return self._read_file_key(fd)

    def _read_file_key(self, fd: int) -> bytes:
        try:
            st = os.fstat(fd)
            if hasattr(os, "geteuid") and st.st_uid != os.geteuid():
                raise VaultUnavailable("本机密钥文件不属于当前用户。")
            if hasattr(os, "geteuid") and os.geteuid() != 0 and (st.st_mode & 0o077):
                os.fchmod(fd, 0o600)
            raw = os.read(fd, 64)
        finally:
            os.close(fd)
        if len(raw) != 32:
            raise VaultUnavailable("本机密钥文件已损坏，原连接记录中的密码无法解密。")
        return raw

    def _key_for(self, kind: str) -> bytes | None:
        if kind == "kr1":
            try:
                return self._keyring_get(create=False)
            except Exception:
                return None
        if kind == "f1":
            try:
                return self._file_key()
            except VaultUnavailable:
                return None
        return None

    def protect(self, plaintext: str) -> str:
        try:
            if self.mode != "file" and self.label.startswith("系统密钥库"):
                kind, key = "kr1", self._secret_key
            else:
                kind, key = "f1", self._file_key()
            nonce = secrets.token_bytes(12)
            cipher = AESGCM(key).encrypt(nonce, plaintext.encode("utf-8"), _AAD)
            return kind + "." + base64.urlsafe_b64encode(nonce + cipher).decode("ascii")
        except VaultUnavailable:
            raise
        except Exception as exc:
            raise VaultUnavailable("无法加密并保存设备密码。") from exc

    def unprotect(self, token: str | None) -> str:
        if not token:
            raise VaultUnavailable("这条连接没有保存密码。")
        try:
            kind, encoded = token.split(".", 1)
            key = self._key_for(kind)
            if key is None:
                raise VaultUnavailable("加密这条记录所用的系统密钥库当前不可用。")
            raw = base64.urlsafe_b64decode(encoded.encode("ascii"))
            if len(raw) < 29:
                raise ValueError("short token")
            return AESGCM(key).decrypt(raw[:12], raw[12:], _AAD).decode("utf-8")
        except VaultUnavailable:
            raise
        except Exception as exc:
            raise VaultUnavailable("保存的密码无法解密；可能密钥库被重置或文件已更换。请编辑连接后重新保存密码。") from exc
