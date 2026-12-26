#!/usr/bin/env python3
"""Build a portable Linux tarball with explicit modes (works on NTFS mounts)."""

from __future__ import annotations

import argparse
import gzip
import sys
import tarfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
REPO = ROOT.parent
PREFIX = "RemoteHelper-linux"


def build(output: Path) -> Path:
    files: list[tuple[Path, str, int]] = [
        (ROOT / "remote-helper", "remote-helper", 0o755),
        (ROOT / "install.sh", "install.sh", 0o755),
        (ROOT / "README.md", "README.md", 0o644),
        (REPO / "LICENSE", "LICENSE", 0o644),
    ]
    for name in ("index.html", "app.js", "i18n.js", "remote-core.js"):
        files.append((REPO / "app" / "ui" / name, "app/ui/" + name, 0o644))
    for source in sorted((REPO / "app" / "vnc").rglob("*")):
        if source.is_file():
            files.append((source, source.relative_to(REPO).as_posix(), 0o644))
    for source in sorted((REPO / "app" / "ssh").rglob("*")):
        if source.is_file():
            files.append((source, source.relative_to(REPO).as_posix(), 0o644))
    for name in ("adb", "NOTICE-platform-tools.txt"):
        mode = 0o755 if name == "adb" else 0o644
        files.append((ROOT / "remote_helper" / "vendor" / name, "remote_helper/vendor/" + name, mode))
    for source in sorted((ROOT / "remote_helper").glob("*.py")):
        files.append((source, "remote_helper/" + source.name, 0o644))
    for source in sorted((ROOT / "remote_helper" / "scripts").glob("*.sh")):
        files.append((source, "remote_helper/scripts/" + source.name, 0o755))
    for name in ("remote-helper.desktop.in", "remote-helper.svg"):
        files.append((ROOT / "packaging" / name, "packaging/" + name, 0o644))

    missing = [str(source) for source, _, _ in files if not source.is_file()]
    if missing:
        raise SystemExit("Missing bundle files:\n" + "\n".join(missing))
    directories = {str(Path(PREFIX)), PREFIX + "/app", PREFIX + "/app/ui", PREFIX + "/remote_helper",
                   PREFIX + "/remote_helper/scripts", PREFIX + "/packaging"}
    for _, relative, _ in files:
        parent = Path(PREFIX + "/" + relative).parent
        while str(parent) not in (PREFIX, "."):
            directories.add(str(parent))
            parent = parent.parent

    output.parent.mkdir(parents=True, exist_ok=True)
    temporary = output.with_name(output.name + ".partial")
    with temporary.open("wb") as raw:
        with gzip.GzipFile(filename="", mode="wb", fileobj=raw, compresslevel=9, mtime=0) as zipped:
            with tarfile.open(fileobj=zipped, mode="w", format=tarfile.PAX_FORMAT) as archive:
                for folder in sorted(directories):
                    info = tarfile.TarInfo(folder)
                    info.type = tarfile.DIRTYPE
                    info.mode = 0o755
                    info.mtime = 0
                    archive.addfile(info)
                for source, relative, mode in sorted(files, key=lambda item: item[1]):
                    info = tarfile.TarInfo(PREFIX + "/" + relative)
                    info.size = source.stat().st_size
                    info.mode = mode
                    info.mtime = 0
                    with source.open("rb") as stream:
                        archive.addfile(info, stream)
    temporary.replace(output)
    return output


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=ROOT / "dist" / "RemoteHelper-linux-x64.tar.gz")
    arguments = parser.parse_args()
    try:
        output = build(arguments.output.resolve())
    except OSError as exc:
        print(f"Build failed: {exc}", file=sys.stderr)
        return 1
    print(output)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
