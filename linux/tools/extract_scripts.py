"""Extract the provisioning shell and headless helpers from the Windows source.

Both clients intentionally execute the same remote logic. Generic scripts are
written as LF-only shell files; the headless scripts are pinned Python string
constants so UID substitution, hashes and error codes cannot drift between
clients.
"""
from pathlib import Path
import json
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
for name in ("StockXorgSha256", "ManagedXorgSha256", "ManagedMonitorsSha256",
             "LegacyKeyringHelperSha256", "LegacyKeyringUnitSha256"):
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

headless_names = (
    "XorgConfig", "MonitorsConfig", "KeyringHelper", "KeyringUnitTemplate",
    "InstallKeyringTemplate", "RestoreKeyringScript", "ConfigureDisplayTemplate",
    "ConfigureMonitorsTemplate", "WaitForDisplayScript", "RestoreDisplayTemplate",
)
headless_values = {}
for name in headless_names:
    match = re.search(rf'internal const string {name} = """\r?\n(.*?)\r?\n""";', headless, re.S)
    if not match:
        raise SystemExit("Missing headless constant " + name)
    headless_values[name] = match.group(1).replace("\r\n", "\n")

generated_lines = [
    '"""Generated from HeadlessGnome42Scripts.cs. Do not edit manually."""',
    "",
    "STOCK_XORG_SHA256 = " + repr(constants["StockXorgSha256"]),
    "MANAGED_XORG_SHA256 = " + repr(constants["ManagedXorgSha256"]),
    "MANAGED_MONITORS_SHA256 = " + repr(constants["ManagedMonitorsSha256"]),
    "LEGACY_KEYRING_HELPER_SHA256 = " + repr(constants["LegacyKeyringHelperSha256"]),
    "LEGACY_KEYRING_UNIT_SHA256 = " + repr(constants["LegacyKeyringUnitSha256"]),
]
for name in headless_names:
    generated_lines.append(name + " = " + repr(headless_values[name]))
generated_lines.extend([
    "",
    "",
    "def _normalize_lf(value):",
    '    return value.replace("\\r\\n", "\\n")',
    "",
    "",
    "def _uid_text(uid):",
    "    if isinstance(uid, bool) or not isinstance(uid, int) or uid <= 0 or uid > 2147483647:",
    '        raise ValueError("uid must be between 1 and 2147483647")',
    "    return str(uid)",
    "",
    "",
    "def build_unit(uid):",
    "    return _normalize_lf(KeyringUnitTemplate).replace(\"@UID@\", _uid_text(uid))",
    "",
    "",
    "def build_configure_display(uid):",
    "    return (_normalize_lf(ConfigureDisplayTemplate)",
    "            .replace(\"@UID@\", _uid_text(uid))",
    "            .replace(\"@STOCK_XORG_SHA@\", STOCK_XORG_SHA256)",
    "            .replace(\"@XORG_SHA@\", MANAGED_XORG_SHA256)",
    "            .replace(\"@MONITORS_SHA@\", MANAGED_MONITORS_SHA256)",
    "            .replace(\"@XORG_CONFIG@\", _normalize_lf(XorgConfig)))",
    "",
    "",
    "def build_configure_monitors(uid):",
    "    return (_normalize_lf(ConfigureMonitorsTemplate)",
    "            .replace(\"@UID@\", _uid_text(uid))",
    "            .replace(\"@MONITORS_SHA@\", MANAGED_MONITORS_SHA256)",
    "            .replace(\"@MONITORS_CONFIG@\", _normalize_lf(MonitorsConfig)))",
    "",
    "",
    "def build_install_keyring(uid):",
    "    text_uid = _uid_text(uid)",
    "    return (_normalize_lf(InstallKeyringTemplate)",
    "            .replace(\"@UID@\", text_uid)",
    "            .replace(\"@UNIT@\", _normalize_lf(KeyringUnitTemplate).replace(\"@UID@\", text_uid))",
    "            .replace(\"@HELPER@\", _normalize_lf(KeyringHelper))",
    "            .replace(\"@LEGACY_HELPER_SHA@\", LEGACY_KEYRING_HELPER_SHA256)",
    "            .replace(\"@LEGACY_UNIT_SHA@\", LEGACY_KEYRING_UNIT_SHA256))",
    "",
    "",
    "def build_restore_display(uid):",
    "    return (_normalize_lf(RestoreDisplayTemplate)",
    "            .replace(\"@UID@\", _uid_text(uid))",
    "            .replace(\"@STOCK_XORG_SHA@\", STOCK_XORG_SHA256)",
    "            .replace(\"@XORG_SHA@\", MANAGED_XORG_SHA256)",
    "            .replace(\"@MONITORS_SHA@\", MANAGED_MONITORS_SHA256))",
    "",
])
generated_module = "\n".join(generated_lines)
target = out.parent / "headless.py"
if check:
    if not target.is_file() or target.read_text(encoding="utf-8") != generated_module:
        raise SystemExit("Out of date: headless.py")
else:
    target.write_text(generated_module, encoding="utf-8", newline="\n")
    print("headless.py", len(generated_module))

# One policy is embedded by Windows and rendered to a Python literal for Linux.
policy = json.loads((root / "shared" / "provisioning" / "policy.json").read_text(encoding="utf-8"))
policy_module = ('"""Generated from shared/provisioning/policy.json. Do not edit manually."""\n\n'
                 "POLICY = " + repr(policy) + "\n")
policy_target = out.parent / "provisioning_policy.py"
if check:
    if not policy_target.is_file() or policy_target.read_text(encoding="utf-8") != policy_module:
        raise SystemExit("Out of date: provisioning_policy.py")
else:
    policy_target.write_text(policy_module, encoding="utf-8", newline="\n")
    print("provisioning_policy.py", len(policy_module))
