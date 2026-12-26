from __future__ import annotations

import binascii
import socket
import struct
import sys
import unittest
import zlib
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from remote_helper import rfb


def pixel(r: int, g: int, b: int) -> bytes:
    return bytes((b, g, r, 0))


def raw_update(rectangles: list[tuple[int, int, int, int, bytes]]) -> bytes:
    header = struct.pack(">BBH", 0, 0, len(rectangles))
    return header + b"".join(struct.pack(">HHHHi", x, y, w, h, 0) + pixels
                             for x, y, w, h, pixels in rectangles)


class ScriptedSocket:
    def __init__(self, incoming: bytes, *, chunk: int = 7, fail_at: int | None = None):
        self.incoming = bytearray(incoming)
        self.sent = bytearray()
        self.chunk = chunk
        self.fail_at = fail_at
        self.timeouts = []

    def settimeout(self, seconds: float) -> None:
        self.timeouts.append(seconds)

    def sendall(self, data: bytes) -> None:
        self.sent.extend(data)

    def recv(self, count: int) -> bytes:
        if self.fail_at is not None and len(self.sent) >= self.fail_at:
            raise socket.timeout("scripted timeout")
        if not self.incoming:
            return b""
        take = min(count, self.chunk, len(self.incoming))
        out = bytes(self.incoming[:take])
        del self.incoming[:take]
        return out


def server_init(width: int, height: int, name: bytes = b"RK") -> bytes:
    return struct.pack(">HH", width, height) + bytes(16) + struct.pack(">I", len(name)) + name


def handshake(width: int, height: int, *, offered: bytes = b"\x01", name: bytes = b"RK") -> bytes:
    return b"RFB 003.008\n" + bytes((len(offered),)) + offered + b"\x00\x00\x00\x00" + server_init(width, height, name)


def decode_png(png: bytes) -> tuple[int, int, bytes]:
    assert png.startswith(b"\x89PNG\r\n\x1a\n")
    offset, chunks, compressed = 8, [], bytearray()
    while offset < len(png):
        length = struct.unpack(">I", png[offset:offset + 4])[0]
        kind = png[offset + 4:offset + 8]
        data = png[offset + 8:offset + 8 + length]
        crc = struct.unpack(">I", png[offset + 8 + length:offset + 12 + length])[0]
        assert crc == binascii.crc32(kind + data) & 0xffffffff
        chunks.append(kind)
        if kind == b"IHDR":
            width, height, depth, colour, _, _, interlace = struct.unpack(">IIBBBBB", data)
            assert (depth, colour, interlace) == (8, 2, 0)
        if kind == b"IDAT":
            compressed.extend(data)
        offset += length + 12
    assert chunks == [b"IHDR", b"IDAT", b"IEND"]
    raw = zlib.decompress(bytes(compressed))
    stride = width * 3
    rgb = bytearray()
    for row in range(height):
        start = row * (stride + 1)
        assert raw[start] == 0
        rgb.extend(raw[start + 1:start + 1 + stride])
    return width, height, bytes(rgb)


class RfbProtocolTests(unittest.TestCase):
    def test_raw_fragmented_overlapping_rects_decode_exact_rgb_and_protocol(self):
        red, green, blue, white = pixel(255, 0, 0), pixel(0, 255, 0), pixel(0, 0, 255), pixel(255, 255, 255)
        messages = (b"\x02"  # Bell
                    + b"\x01\x00\x00\x00\x00\x01" + bytes(6)  # SetColourMapEntries
                    + b"\x03\x00\x00\x00" + struct.pack(">I", 5) + b"hello"
                    + raw_update([(0, 0, 1, 1, red)])
                    + raw_update([(0, 0, 2, 1, red + green)])
                    + raw_update([(0, 1, 2, 1, blue + white)]))
        sock = ScriptedSocket(handshake(2, 2, name=b"Rockchip RK3576") + messages, chunk=3)
        png = rfb.capture_rfb(sock, timeout=2.0)
        self.assertEqual(decode_png(png), (2, 2, bytes((255, 0, 0, 0, 255, 0, 0, 0, 255, 255, 255, 255))))
        self.assertTrue(sock.timeouts and all(0 < t <= 2.0 for t in sock.timeouts))
        self.assertEqual(sock.sent[:12], b"RFB 003.008\n")
        self.assertEqual(sock.sent[12:14], b"\x01\x01")
        # Pixel format precedes SetEncodings; every request is non-incremental.
        fmt = sock.sent[14:34]
        self.assertEqual((fmt[0], fmt[4], fmt[5], fmt[6], fmt[7], fmt[8:14], fmt[14:17]),
                         (0, 32, 24, 0, 1, b"\x00\xff\x00\xff\x00\xff", bytes((16, 8, 0))))
        self.assertEqual(len(sock.sent), 34 + 3 * 18)
        for i in range(3):
            block = sock.sent[34 + i * 18:34 + (i + 1) * 18]
            self.assertEqual(block[:8], struct.pack(">BBHi", 2, 0, 1, 0))
            self.assertEqual(block[8:], struct.pack(">BBHHHH", 3, 0, 0, 0, 2, 2))

    def test_password_only_malformed_and_oversize_servers_fail_closed(self):
        cases = [
            b"RFB 003.007\n" + b"\x01\x01",
            handshake(2, 2, offered=b"\x02"),
            b"RFB 003.008\n\x00" + struct.pack(">I", 4) + b"busy",
            handshake(16385, 1),
            handshake(4096, 4097),
            handshake(1, 1) + struct.pack(">BBH", 0, 0, 1) + struct.pack(">HHHHi", 0, 0, 1, 1, 1) + pixel(1, 2, 3),
        ]
        for script in cases:
            with self.subTest(script=script[:24]):
                sock = ScriptedSocket(script)
                with self.assertRaises(rfb.RfbError):
                    rfb.capture_rfb(sock, timeout=2.0)

    def test_truncated_and_missing_pixels_fail_not_return_blank_or_partial_png(self):
        truncated = ScriptedSocket(handshake(2, 2) + raw_update([(0, 0, 2, 2, pixel(1, 2, 3) * 2)])[:-3])
        with self.assertRaises(rfb.RfbError):
            rfb.capture_rfb(truncated, timeout=2.0)
        # A well-formed update containing only zero-size rectangles never completes coverage.
        empty = ScriptedSocket(handshake(2, 2) + raw_update([]))
        with self.assertRaises(rfb.RfbError):
            rfb.capture_rfb(empty, timeout=2.0)

    def test_timeout_is_distinct_and_timeout_must_be_positive(self):
        sock = ScriptedSocket(handshake(1, 1), fail_at=12)
        with self.assertRaises(rfb.RfbTimeout):
            rfb.capture_rfb(sock, timeout=2.0)
        with self.assertRaises(ValueError):
            rfb.capture_rfb(sock, timeout=0)

    def test_png_rejects_invalid_rgb_size(self):
        with self.assertRaises(ValueError):
            rfb.encode_png(2, 2, b"\x00" * 11)


if __name__ == "__main__":
    unittest.main()
