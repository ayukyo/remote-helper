#!/usr/bin/env python3
"""Rebuild Remote Helper's raster icon set from the SVG master.

Requires Pillow and a Chromium-based browser (Edge, Chromium or Chrome) able
to render the SVG in headless mode. The rendered sources and ICO are committed;
normal builds only consume the generated files and do not need Pillow.
"""
from __future__ import annotations

import argparse
import io
import os
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile
import time

from PIL import Image

ROOT = Path(__file__).resolve().parents[1]
ICO_SIZES = (16, 20, 24, 32, 40, 48, 64, 128, 256)


def find_browser(explicit: str | None) -> Path:
    candidates: list[str | os.PathLike[str]] = []
    if explicit:
        candidates.append(explicit)
    if os.environ.get("EDGE_PATH"):
        candidates.append(os.environ["EDGE_PATH"])
    for name in ("msedge", "microsoft-edge", "chromium", "chromium-browser", "google-chrome"):
        found = shutil.which(name)
        if found:
            candidates.append(found)
    candidates += [
        r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
        r"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
        "/usr/bin/microsoft-edge",
        "/usr/bin/microsoft-edge-stable",
        "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge",
    ]
    for candidate in candidates:
        path = Path(candidate).expanduser()
        if path.is_file():
            return path
    raise SystemExit("找不到 Chromium 内核浏览器；请用 --edge 指定 Edge/Chromium 的路径。")


def render_master(browser: Path, svg_path: Path, work: Path) -> Path:
    svg = svg_path.read_text(encoding="utf-8")
    html = work / "icon.html"
    png = work / "icon-1024.png"
    profile = work / "profile"
    html.write_text(
        "<!doctype html><meta charset='utf-8'><style>"
        "html,body{margin:0;width:1024px;height:1024px;overflow:hidden;background:transparent}"
        "svg{display:block;width:1024px;height:1024px}</style>" + svg,
        encoding="utf-8",
    )
    command = [
        str(browser), "--headless", "--disable-gpu", "--hide-scrollbars",
        "--no-first-run", "--no-default-browser-check", "--force-device-scale-factor=1",
        "--default-background-color=00000000", f"--user-data-dir={profile}",
        "--window-size=1024,1024", f"--screenshot={png}", html.as_uri(),
    ]
    completed = subprocess.run(command, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=45)
    deadline = time.monotonic() + 10
    while not png.is_file() and time.monotonic() < deadline:
        time.sleep(0.1)
    if not png.is_file():
        raise SystemExit(f"浏览器没有生成图标渲染图（退出码 {completed.returncode}）。")
    with Image.open(png) as image:
        if image.size != (1024, 1024):
            raise SystemExit(f"图标渲染尺寸意外：{image.size}")
        if image.mode != "RGBA":
            raise SystemExit(f"图标渲染缺少透明通道：{image.mode}")
        if image.getchannel("A").getextrema() != (0, 255):
            raise SystemExit("图标渲染透明背景无效，请检查浏览器/截图参数。")
        rgba = image.convert("RGBA")
    return rgba


def inspect_ico(path: Path) -> list[tuple[int, bytes]]:
    raw = path.read_bytes()
    reserved, kind, count = struct.unpack_from("<HHH", raw)
    if (reserved, kind, count) != (0, 1, len(ICO_SIZES)):
        raise SystemExit("ICO 容器头或帧数量不正确。")
    frames = []
    for index in range(count):
        width, height, colors, _, planes, depth, length, offset = struct.unpack_from("<BBBBHHII", raw, 6 + index * 16)
        width = width or 256
        height = height or 256
        if width != height or width != ICO_SIZES[index] or planes != 1 or depth != 32 or colors != 0:
            raise SystemExit(f"ICO 第 {index} 帧参数不正确：{width}x{height}/{planes}/{depth}")
        end = offset + length
        if end > len(raw):
            raise SystemExit(f"ICO 第 {index} 帧越界。")
        signature = raw[offset:offset + 8]
        if signature == b"\x89PNG\r\n\x1a\n":
            if width != 256:
                raise SystemExit("小于 256 的帧应使用兼容的位图格式。")
        elif not raw[offset:offset + 4] == struct.pack("<I", 40):
            raise SystemExit(f"ICO 第 {index} 帧既不是 PNG 也不是 DIB。")
        frames.append((width, signature))
    return frames


def encode_dib(frame: Image.Image) -> bytes:
    """Encode a 32-bit bottom-up icon bitmap with a legacy transparency mask."""
    rgba = frame.convert("RGBA")
    width, height = rgba.size
    pixels = rgba.load()
    bitmap = bytearray()
    for y in range(height - 1, -1, -1):
        for x in range(width):
            red, green, blue, alpha = pixels[x, y]
            bitmap.extend((blue, green, red, alpha))
    mask_stride = ((width + 31) // 32) * 4
    mask = bytearray()
    for y in range(height - 1, -1, -1):
        row = bytearray(mask_stride)
        for x in range(width):
            if pixels[x, y][3] == 0:
                row[x // 8] |= 0x80 >> (x % 8)
        mask.extend(row)
    header = struct.pack("<IiiHHIIiiII", 40, width, height * 2, 1, 32, 0, len(bitmap) + len(mask), 0, 0, 0, 0)
    return header + bitmap + mask


def write_ico(master: Image.Image, path: Path) -> None:
    """Write a classic Windows ICO container (DIB frames, PNG for 256 px)."""
    encoded: list[tuple[int, bytes]] = []
    for size in ICO_SIZES:
        frame = master.resize((size, size), Image.Resampling.LANCZOS)
        if size == 256:
            buffer = io.BytesIO()
            frame.save(buffer, "PNG", optimize=True)
            payload = buffer.getvalue()
        else:
            payload = encode_dib(frame)
        encoded.append((size, payload))
    offset = 6 + len(encoded) * 16
    directory = bytearray(struct.pack("<HHH", 0, 1, len(encoded)))
    for size, payload in encoded:
        directory.extend(struct.pack("<BBBBHHII", size & 0xFF, size & 0xFF, 0, 0, 1, 32, len(payload), offset))
        offset += len(payload)
    path.write_bytes(directory + b"".join(payload for _, payload in encoded))


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--svg", type=Path, default=ROOT / "assets" / "icon" / "remote-helper.svg")
    parser.add_argument("--out-dir", type=Path, default=ROOT / "assets" / "icon")
    parser.add_argument("--edge", help="Edge/Chromium 可执行文件路径")
    args = parser.parse_args()
    browser = find_browser(args.edge)
    args.out_dir.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="remote-helper-icon-") as tmp:
        master = render_master(browser, args.svg.resolve(), Path(tmp))
    png_path = args.out_dir / "remote-helper-256.png"
    ico_path = args.out_dir / "remote-helper.ico"
    master.resize((256, 256), Image.Resampling.LANCZOS).save(png_path, "PNG", optimize=True)
    write_ico(master, ico_path)
    inspect_ico(ico_path)
    print(f"{png_path.relative_to(ROOT)}  {png_path.stat().st_size:,} bytes")
    print(f"{ico_path.relative_to(ROOT)}  {ico_path.stat().st_size:,} bytes / {len(ICO_SIZES)} frames")
    return 0


if __name__ == "__main__":
    sys.exit(main())
