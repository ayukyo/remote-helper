"""Keep the RDP desktop wake helper identical in the Windows and Linux clients."""

from pathlib import Path


ROOT = Path(__file__).resolve().parent.parent
SOURCE = ROOT / "shared" / "rdp-wake" / "unlock.py"


def render() -> tuple[str, str]:
    script = SOURCE.read_text(encoding="utf-8").replace("\r\n", "\n")
    if '"""' in script or not script.endswith("\n"):
        raise ValueError("unlock.py must end with a newline and contain no triple double quotes")
    csharp = (
        "// Generated from shared/rdp-wake/unlock.py by scripts/generate_rdp_wake_script.py.\n"
        "// Do not edit manually.\n"
        "namespace RemoteHelper;\n\n"
        "internal static class RdpWakeScript\n"
        "{\n"
        '    internal const string Script = """\n'
        + script.removesuffix("\n")
        + '\n""";\n'
        "}\n"
    )
    python = (
        '"""Generated from shared/rdp-wake/unlock.py. Do not edit manually."""\n\n'
        'UNLOCK_SCRIPT = r"""' + script + '"""\n'
    )
    return csharp, python


def main() -> None:
    csharp, python = render()
    (ROOT / "src" / "RemoteHelper" / "RdpWakeScript.g.cs").write_text(csharp, encoding="utf-8", newline="\n")
    (ROOT / "linux" / "remote_helper" / "rdp_wake_script.py").write_text(python, encoding="utf-8", newline="\n")


if __name__ == "__main__":
    main()
