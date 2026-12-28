"""Keep the read-only device probe identical in the Windows and Linux clients.

The Windows copy is an ASCII base64 constant. Keeping script text out of C# raw
string literals makes the generated payload independent of checkout line endings.
"""

import base64
from pathlib import Path


ROOT = Path(__file__).resolve().parent.parent
SOURCE = ROOT / "shared" / "device-info" / "probe.sh"


def render() -> tuple[str, str]:
    script = SOURCE.read_text(encoding="utf-8").replace("\r\n", "\n")
    if '"""' in script or not script.endswith("\n") or "\r" in script or "\0" in script:
        raise ValueError("probe.sh must be LF-only, end with a newline, and contain no NUL or triple double quotes")
    payload = base64.b64encode(script.encode("utf-8")).decode("ascii")
    lines = "\n".join(f'        "{payload[i:i + 120]}"' + (" +" if i + 120 < len(payload) else "")
                      for i in range(0, len(payload), 120))
    csharp = (
        "// Generated from shared/device-info/probe.sh by scripts/generate_device_info_probe.py.\n"
        "// Do not edit manually. The ASCII payload is independent of checkout line endings.\n"
        "using System.Text;\n\n"
        "namespace RemoteHelper;\n\n"
        "internal static class DeviceInfoProbe\n"
        "{\n"
        "    internal static string Script { get; } = Encoding.UTF8.GetString(Convert.FromBase64String(\n"
        + lines + "));\n"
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
