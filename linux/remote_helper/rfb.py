"""Minimal synchronous RFB 3.8 client for RK/Weston screenshots.

Only the unauthenticated None security type and Raw encoding are accepted.  The
shared ClientInit flag keeps an existing Remote Helper preview connected.  The
returned frame is encoded as a standard 8-bit RGB PNG using only the Python
standard library.
"""

from __future__ import annotations

import binascii
import socket
import struct
import time
import zlib
from typing import Any

MAX_DIMENSION = 16384
MAX_PIXELS = 16 * 1024 * 1024
MAX_UPDATE_ROUNDS = 32


class RfbError(Exception):
    """Malformed or unsupported server response (not an I/O timeout)."""


class RfbTimeout(RfbError):
    """The bounded capture deadline expired."""


class _Wire:
    def __init__(self, sock: Any, timeout: float):
        self.sock = sock
        self.deadline = time.monotonic() + timeout
        self.sent = bytearray()

    def _remaining(self) -> float:
        remaining = self.deadline - time.monotonic()
        if remaining <= 0:
            raise RfbTimeout()
        return remaining

    def send(self, data: bytes) -> None:
        self.sock.settimeout(self._remaining())
        try:
            self.sock.sendall(data)
        except socket.timeout as exc:
            raise RfbTimeout() from exc
        self.sent.extend(data)

    def read(self, count: int) -> bytes:
        output = bytearray()
        while len(output) < count:
            self.sock.settimeout(self._remaining())
            try:
                part = self.sock.recv(count - len(output))
            except socket.timeout as exc:
                raise RfbTimeout() from exc
            if not part:
                raise RfbError("VNC 服务提前断开连接")
            output.extend(part)
        return bytes(output)

    def u8(self) -> int:
        return self.read(1)[0]

    def u16(self) -> int:
        return struct.unpack(">H", self.read(2))[0]

    def u32(self) -> int:
        return struct.unpack(">I", self.read(4))[0]

    def text(self, length: int) -> str:
        if length > 1024 * 1024:
            raise RfbError("VNC 服务名称或原因过长")
        raw = self.read(length) if length else b""
        return "".join(ch for ch in raw.decode("utf-8", "replace") if ch.isprintable())[:160]

    def reason(self) -> str:
        return self.text(self.u32()) or "未提供原因"


def _valid_frame(width: int, height: int) -> bool:
    return (0 < width <= MAX_DIMENSION and 0 < height <= MAX_DIMENSION
            and width * height <= MAX_PIXELS)


def _pixel_format() -> bytes:
    # 32bpp, depth 24, little-endian, true colour; red/green/blue maxima 255.
    return struct.pack(">BBBBHHHBBB3x", 32, 24, 0, 1, 255, 255, 255, 16, 8, 0)


def _png_chunk(kind: bytes, data: bytes) -> bytes:
    return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", binascii.crc32(kind + data) & 0xffffffff)


def encode_png(width: int, height: int, rgb: bytes | bytearray) -> bytes:
    """Encode tightly packed RGB rows as PNG (filter None, zlib level 6)."""
    stride = width * 3
    if len(rgb) != stride * height:
        raise ValueError("RGB buffer size does not match dimensions")
    scanlines = bytearray()
    for y in range(height):
        scanlines.append(0)
        scanlines.extend(rgb[y * stride:(y + 1) * stride])
    header = struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0)
    return (b"\x89PNG\r\n\x1a\n" + _png_chunk(b"IHDR", header)
            + _png_chunk(b"IDAT", zlib.compress(bytes(scanlines), 6)) + _png_chunk(b"IEND", b""))


def capture_rfb(sock: Any, timeout: float = 30.0) -> bytes:
    """Read one complete RGB framebuffer from a connected VNC stream.

    The deadline covers handshake, all Raw update rectangles and negotiation.
    The caller owns the socket and must close it.
    """
    if timeout <= 0:
        raise ValueError("timeout must be positive")
    wire = _Wire(sock, timeout)
    wire.send(b"RFB 003.008\n")
    version = wire.read(12)
    if not (version.startswith(b"RFB 003.") and version.endswith(b"\n")
            and version[8:11].isdigit() and int(version[8:11]) >= 8):
        raise RfbError("VNC 协议版本不受支持")

    security_count = wire.u8()
    if security_count == 0:
        raise RfbError("VNC 服务拒绝连接（%s）" % wire.reason())
    offered = wire.read(security_count)
    if 1 not in offered:
        raise RfbError("VNC 服务要求密码认证或不支持 None 安全类型")
    wire.send(b"\x01")
    if wire.u32() != 0:
        raise RfbError("VNC 安全验证失败（%s）" % wire.reason())

    # Shared=1：与已有预览并存，不断开已有客户端。
    wire.send(b"\x01")
    server_init = wire.read(24)
    width, height, _server_format, name_length = struct.unpack(">HH16sI", server_init)
    if not _valid_frame(width, height):
        raise RfbError("VNC 返回的屏幕尺寸无效或超过安全上限")
    wire.text(name_length)

    settings = (b"\x00\x00\x00\x00" + _pixel_format()
                + struct.pack(">BBHi", 2, 0, 1, 0))  # SetPixelFormat + SetEncodings(Raw only)
    request = struct.pack(">BBHHHH", 3, 0, 0, 0, width, height)  # non-incremental full frame
    pixel_count = width * height
    rgb = bytearray(pixel_count * 3)
    covered = bytearray(pixel_count)
    covered_count = 0
    wire.send(settings[:20])  # SetPixelFormat is negotiated once before requesting pixels.

    for _round in range(MAX_UPDATE_ROUNDS):
        if covered_count == pixel_count:
            break
        wire.send(settings[20:] + request)
        while True:
            message_type = wire.u8()
            if message_type == 0:
                break
            if message_type == 2:  # Bell
                continue
            if message_type == 1:  # SetColourMapEntries
                wire.read(1)
                first = wire.u16()
                count = wire.u16()
                if count == 0 or first + count > 256:
                    raise RfbError("VNC 颜色表消息无效")
                wire.read(count * 6)
                continue
            if message_type == 3:  # ServerCutText
                wire.read(3)
                length = wire.u32()
                if length > 1024 * 1024:
                    raise RfbError("VNC 剪贴板消息过长")
                wire.read(length)
                continue
            raise RfbError("VNC 返回不支持的消息类型 %d" % message_type)

        wire.read(1)  # padding
        for _ in range(wire.u16()):
            x, y, rect_width, rect_height, encoding = struct.unpack(">HHHHi", wire.read(12))
            if encoding != 0:
                raise RfbError("VNC 返回未请求的编码 %d，仅支持 Raw 像素" % encoding)
            if x + rect_width > width or y + rect_height > height:
                raise RfbError("VNC 画面矩形超出屏幕边界")
            if rect_width == 0 or rect_height == 0:
                continue
            stride = rect_width * 4
            for dy in range(rect_height):
                row = wire.read(stride)
                destination = (y + dy) * width + x
                for dx in range(rect_width):
                    if not covered[destination]:
                        covered[destination] = 1
                        covered_count += 1
                        source = dx * 4
                        target = destination * 3
                        # Little-endian 0x00RRGGBB on the wire: B, G, R, unused.
                        rgb[target] = row[source + 2]
                        rgb[target + 1] = row[source + 1]
                        rgb[target + 2] = row[source]
                    destination += 1
    if covered_count != pixel_count:
        raise RfbError("VNC 多次更新后仍未返回完整画面")
    return encode_png(width, height, rgb)
