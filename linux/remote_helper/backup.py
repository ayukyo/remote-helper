"""Password-protected backup envelope shared with the Windows client.

The backup passphrase is independent of the local vault key. Only the envelope
is stored or copied by the user; decrypted credentials stay in memory.
"""

from __future__ import annotations

import base64
import binascii
import hashlib
import json
import os
from typing import Any

from cryptography.exceptions import InvalidTag
from cryptography.hazmat.primitives.ciphers.aead import AESGCM

FORMAT = "remote-helper-backup"
VERSION = 1
KDF_ITERATIONS = 600000
MAX_PLAINTEXT_BYTES = 20 * 1024 * 1024
MAX_ENVELOPE_CHARS = 32 * 1024 * 1024
_TAG_BYTES = 16
_AAD = b"RemoteHelper.Backup.v1"


def _invalid() -> ValueError:
    return ValueError("无法解密备份：口令不正确，或备份内容不完整、已被修改。")


def _validate_passphrase(passphrase: Any) -> None:
    if not isinstance(passphrase, str) or len(passphrase) < 12:
        raise ValueError("备份口令至少需要 12 个字符。")
    if len(passphrase) > 1024:
        raise ValueError("备份口令过长。")


def create_backup(passphrase: str, plaintext: bytes, *, salt: bytes | None = None, nonce: bytes | None = None) -> str:
    _validate_passphrase(passphrase)
    if not isinstance(plaintext, (bytes, bytearray)) or not 1 <= len(plaintext) <= MAX_PLAINTEXT_BYTES:
        raise ValueError("加密备份内容为空或超过 20 MiB 上限。")
    salt = os.urandom(16) if salt is None else salt
    nonce = os.urandom(12) if nonce is None else nonce
    if not isinstance(salt, bytes) or len(salt) != 16 or not isinstance(nonce, bytes) or len(nonce) != 12:
        raise ValueError("备份加密参数长度不正确。")
    key = hashlib.pbkdf2_hmac("sha256", passphrase.encode("utf-8"), salt, KDF_ITERATIONS, dklen=32)
    try:
        ciphertext = AESGCM(key).encrypt(nonce, bytes(plaintext), _AAD)
    finally:
        key = b""
    envelope = json.dumps({
        "format": FORMAT, "version": VERSION, "kdf": "pbkdf2-sha256",
        "iterations": KDF_ITERATIONS, "cipher": "aes-256-gcm",
        "salt": base64.b64encode(salt).decode("ascii"),
        "nonce": base64.b64encode(nonce).decode("ascii"),
        "ciphertext": base64.b64encode(ciphertext).decode("ascii"),
    }, separators=(",", ":"), ensure_ascii=True)
    if len(envelope) > MAX_ENVELOPE_CHARS:
        raise ValueError("备份超过 32 MiB 上限，请减少需要备份的连接或私钥后再试。")
    return envelope


def open_backup(raw: Any, passphrase: Any) -> bytes:
    _validate_passphrase(passphrase)
    if not isinstance(raw, str) or not raw.strip() or len(raw) > MAX_ENVELOPE_CHARS:
        raise _invalid()
    try:
        root = json.loads(raw)
    except (json.JSONDecodeError, TypeError):
        raise _invalid() from None
    if (not isinstance(root, dict) or root.get("format") != FORMAT
            or type(root.get("version")) is not int or root.get("version") != VERSION
            or root.get("kdf") != "pbkdf2-sha256"
            or type(root.get("iterations")) is not int or root.get("iterations") != KDF_ITERATIONS
            or root.get("cipher") != "aes-256-gcm"
            or any(not isinstance(root.get(name), str) for name in ("salt", "nonce", "ciphertext"))):
        raise _invalid()
    try:
        salt = base64.b64decode(root["salt"], validate=True)
        nonce = base64.b64decode(root["nonce"], validate=True)
        ciphertext = base64.b64decode(root["ciphertext"], validate=True)
    except (binascii.Error, ValueError):
        raise _invalid() from None
    if (len(salt) != 16 or len(nonce) != 12 or not _TAG_BYTES + 1 <= len(ciphertext) <= _TAG_BYTES + MAX_PLAINTEXT_BYTES):
        raise _invalid()
    key = hashlib.pbkdf2_hmac("sha256", passphrase.encode("utf-8"), salt, KDF_ITERATIONS, dklen=32)
    try:
        return AESGCM(key).decrypt(nonce, ciphertext, _AAD)
    except (InvalidTag, ValueError):
        raise _invalid() from None
    finally:
        key = b""
