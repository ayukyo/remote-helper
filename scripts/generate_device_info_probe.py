"""Keep the read-only device probe identical in the Windows and Linux clients."""

from pathlib import Path


ROOT = Path(__file__).resolve().parent.parent
SOURCE = ROOT / "shared" / "device-info" / "probe.sh"


def render() -> tuple[str, str]:
    script = SOURCE.read_text(encoding="utf-8").replace("\r\n", "\n")
    if '"""' in script or not script.endswith("\n"):
        raise ValueError("probe.sh must end with a newline and contain no triple double quotes")
    csharp = (
        "// Generated from shared/device-info/probe.sh by scripts/generate_device_info_probe.py.\n"
        "// Do not edit manually.\n"
        "namespace RemoteHelper;\n\n"
        "internal static class DeviceInfoProbe\n"
        "{\n"
        '    internal const string Script = """\n'
        + script.removesuffix("\n")
        + '\n""";\n'
        "}\n"
    )
    python = (
        '"""Generated from shared/device-info/probe.sh. Do not edit manually."""\n\n'
        'PROBE_SCRIPT = r"""' + script + '"""\n'
    )
    return csharp, python


def main() -> None:
    csharp, python = render()
    (ROOT / "src" / "RemoteHelper" / "DeviceInfoProbe.g.cs").write_text(csharp, encoding="utf-8", newline="\n")
    (ROOT / "linux" / "remote_helper" / "device_info_probe.py").write_text(python, encoding="utf-8", newline="\n")


if __name__ == "__main__":
    main()
