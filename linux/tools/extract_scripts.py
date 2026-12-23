"""Extract the generic Ubuntu provisioning shell bodies from the Windows source.

The shell is deliberately byte-for-byte the same logic as RemoteProvisioning.cs.
Headless GNOME 42 automation remains in the Windows client for now; the Linux
client checks for that condition and fails closed before changing the device.
"""
from pathlib import Path
import re
import sys

root = Path(__file__).resolve().parents[2]
source = (root / "src" / "RemoteHelper" / "RemoteProvisioning.cs").read_text(encoding="utf-8")
headless = (root / "src" / "RemoteHelper" / "HeadlessGnome42Scripts.cs").read_text(encoding="utf-8")
out = Path(__file__).resolve().parents[1] / "remote_helper" / "scripts"
check = "--check" in sys.argv[1:]
if not check:
    out.mkdir(parents=True, exist_ok=True)

constants = {}
for name in ("StockXorgSha256", "ManagedXorgSha256", "ManagedMonitorsSha256"):
    match = re.search(rf"const string {name} = \"([0-9a-f]+)\";", headless)
    if not match:
        raise SystemExit("Missing constant " + name)
    constants[name] = match.group(1)

for name, filename in (
    ("DetectScript", "detect.sh"), ("InstallScript", "install.sh"),
    ("ConfigureScript", "configure.sh"), ("CredentialsScript", "credentials.sh"),
    ("StartScript", "start.sh"),
):
    match = re.search(rf"private const string {name} = \"\"\"\r?\n(.*?)\r?\n\"\"\";", source, re.S)
    if not match:
        raise SystemExit("Missing script " + name)
    text = match.group(1).replace("\r\n", "\n")
    if name == "DetectScript":
        text = (text.replace("__STOCK_XORG_SHA256__", constants["StockXorgSha256"])
                .replace("__XORG_MANAGED_SHA256__", constants["ManagedXorgSha256"])
                .replace("__MONITORS_MANAGED_SHA256__", constants["ManagedMonitorsSha256"]))
    generated = text + "\n"
    target = out / filename
    if check:
        if not target.is_file() or target.read_text(encoding="utf-8") != generated:
            raise SystemExit("Out of date: " + filename)
    else:
        target.write_text(generated, encoding="utf-8", newline="\n")
        print(filename, len(text))
