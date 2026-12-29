namespace RemoteHelper;

/// <summary>
/// Jetson Orin NX / Nano 的 Ubuntu 22.04 / GNOME 42 无屏基线需要三个条件才能使用 RDP：
/// 固定虚拟显示输出、可读取 RDP 登录凭据的登录密钥环，以及用户级远程桌面服务。
/// 这里的根脚本只匹配已知的原厂 Xorg 配置和本程序写入的配置；不匹配时拒绝覆盖。
/// 登录凭据只从 SSH 终端标准输入读入，不嵌入这些固定脚本。
/// </summary>
internal static class HeadlessGnome42Scripts
{
    internal const string StockXorgSha256 = "3280d90b4cdcc39f14566e8810e194a3ffabf4be6a867332655dab29442d0ae3";
    internal const string ManagedXorgSha256 = "b1720016c39d297e091c531b817bbfbc737a73b94ef5ac234d724707a17bbd32";
    internal const string ManagedMonitorsSha256 = "737913498a8642013b6d8fa6b5c7cc0464460cb12ddfb8ea8090e49ca5a4a989";
    internal const string LegacyKeyringHelperSha256 = "a2bde9c28e0f746d914818ec4ab810e19be3e983e6dd06391df5568f25fff4ab";
    internal const string LegacyKeyringUnitSha256 = "1d8d7688a53125f22e63c8d830f3aed7e76a426c9160911b61e406ff7ed0bb0e";

    internal const string XorgConfig = """
# Copyright (c) 2011-2013 NVIDIA CORPORATION.  All Rights Reserved.

#
# This is the minimal configuration necessary to use the Tegra driver.
# Please refer to the xorg.conf man page for more configuration
# options provided by the X server, including display-related options
# provided by RandR 1.2 and higher.

# Disable extensions not useful on Tegra.
Section "Module"
    Disable     "dri"
    SubSection  "extmod"
        Option  "omit xfree86-dga"
    EndSubSection
EndSection

Section "Device"
    Identifier  "Tegra0"
    Driver      "nvidia"
# Allow X server to be started even if no display devices are connected.
    Option      "AllowEmptyInitialConfiguration" "true"
    Option      "ConnectedMonitor" "DFP-0"
    Option      "UseDisplayDevice" "DFP-0"
EndSection


# 无实体屏幕时，为 GNOME 桌面共享提供显示输出。
Section "Monitor"
    Identifier "RDPVirtualMonitor"
    HorizSync 30-70
    VertRefresh 50-75
    ModeLine "1920x1080" 148.50 1920 2008 2052 2200 1080 1084 1089 1125 +HSync +VSync
EndSection

Section "Screen"
    Identifier "RDPVirtualScreen"
    Device "Tegra0"
    Monitor "RDPVirtualMonitor"
    DefaultDepth 24
    SubSection "Display"
        Depth 24
        Modes "1920x1080"
    EndSubSection
EndSection
""";

    internal const string MonitorsConfig = """
<monitors version="2">
  <configuration>
    <logicalmonitor>
      <x>0</x>
      <y>0</y>
      <scale>1</scale>
      <primary>yes</primary>
      <monitor>
        <monitorspec>
          <connector>DP-0</connector>
          <vendor>unknown</vendor>
          <product>unknown</product>
          <serial>unknown</serial>
        </monitorspec>
        <mode>
          <width>1920</width>
          <height>1080</height>
          <rate>60</rate>
        </mode>
      </monitor>
    </logicalmonitor>
  </configuration>
</monitors>
""";

    internal const string KeyringHelper = """
#!/usr/bin/python3
# GDM 自动登录后解锁现有 Login Keyring，恢复 RDP 凭据读取。

import os
from pathlib import Path
import socket
import struct
import subprocess
import time

runtime = Path(os.environ["XDG_RUNTIME_DIR"])
password = (Path(os.environ["CREDENTIALS_DIRECTORY"]) / "keyring-password").read_bytes()
if not password or b"\n" in password or b"\0" in password:
    raise ValueError("密钥环凭据为空或包含无效字符")

secret_service = "org.freedesktop.secrets"
busctl = ["busctl", "--user", "--no-pager"]
lock_query = busctl + [
    "get-property", secret_service, "/org/freedesktop/secrets/aliases/default",
    "org.freedesktop.Secret.Collection", "Locked",
]
request = b"\0" + struct.pack(">III", 12 + len(password), 1, len(password)) + password

def service_owner():
    # 只向 D-Bus 守护进程查询名称所有者，不激活可能尚在启动中的密钥环服务。
    try:
        reply = subprocess.run(
            busctl + [
                "call", "org.freedesktop.DBus", "/org/freedesktop/DBus",
                "org.freedesktop.DBus", "GetConnectionUnixProcessID", "s", secret_service,
            ],
            capture_output=True, text=True, timeout=4,
        )
    except subprocess.TimeoutExpired:
        return None
    fields = reply.stdout.split()
    if reply.returncode != 0 or len(fields) != 2 or fields[0] != "u" or not fields[1].isdigit():
        return None
    pid = int(fields[1])
    return pid if pid > 0 else None

def unlocked():
    try:
        state = subprocess.run(lock_query, capture_output=True, text=True, timeout=4)
        return state.returncode == 0 and state.stdout.strip() == "b false"
    except subprocess.TimeoutExpired:
        return False

deadline = time.monotonic() + 90
while True:
    try:
        # 自动登录后由真正的 login daemon 先注册；提前访问 Secret Service
        # 可能让 D-Bus 激活另一个使用空密钥环的实例，导致解锁永远不会生效。
        service_pid = service_owner()
        if service_pid is not None and unlocked():
            break
        if service_pid is not None:
            with socket.socket(socket.AF_UNIX) as connection:
                connection.settimeout(4)
                connection.connect(str(runtime / "keyring" / "control"))
                peer = connection.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, struct.calcsize("3i"))
                pid, uid, _ = struct.unpack("3i", peer)
                if uid != os.getuid():
                    raise PermissionError("密钥环控制套接字用户不匹配")
                if pid == service_pid:
                    connection.sendall(request)
                    with connection.makefile("rb") as response:
                        accepted = response.read(8) == struct.pack(">II", 8, 0)
                    if accepted and unlocked():
                        break
    except (FileNotFoundError, ConnectionRefusedError, ConnectionResetError, BrokenPipeError, TimeoutError, subprocess.TimeoutExpired):
        pass
    if time.monotonic() >= deadline:
        raise RuntimeError("等待 GNOME 登录密钥环解锁超时")
    # 自动登录后的用户总线和密钥环可能尚未完成初始化。
    time.sleep(1)

try:
    active = subprocess.run(
        ["systemctl", "--user", "is-active", "--quiet", "gnome-remote-desktop.service"],
        timeout=5,
    ).returncode == 0
    if active:
        subprocess.run(
            ["systemctl", "--user", "try-restart", "gnome-remote-desktop.service"],
            check=True, timeout=18,
        )
except subprocess.TimeoutExpired as error:
    raise RuntimeError("等待 GNOME 远程桌面重新加载凭据超时") from error
print("Login Keyring 已解锁，GNOME RDP 凭据已可读取")
""";

    internal const string KeyringUnitTemplate = """
[Unit]
Description=Restore GNOME RDP credentials after GDM auto-login
Requires=gdm.service
After=gdm.service

[Service]
Type=oneshot
User=@UID@
LoadCredential=keyring-password:/etc/gnome-rdp/keyring-password
Environment=XDG_RUNTIME_DIR=/run/user/@UID@
Environment=DBUS_SESSION_BUS_ADDRESS=unix:path=/run/user/@UID@/bus
ExecStart=/usr/local/libexec/gnome-rdp-keyring-unlock
TimeoutStartSec=120s

[Install]
WantedBy=graphical.target
""";

    internal const string InstallKeyringTemplate = """
#!/bin/bash
set -u
export LC_ALL=C
IFS= read -r -s keyring_password || exit 60
tmp=""
cleanup()
{
  unset keyring_password
  if [ -n "$tmp" ]; then rm -rf -- "$tmp"; fi
}
trap cleanup EXIT
[ -n "$keyring_password" ] || exit 60
[ "$(id -u)" = 0 ] || exit 60
uid=@UID@
getent passwd "$uid" >/dev/null 2>&1 || exit 60
unit=/etc/systemd/system/gnome-rdp-keyring-unlock.service
helper=/usr/local/libexec/gnome-rdp-keyring-unlock
secret_dir=/etc/gnome-rdp
secret="$secret_dir/keyring-password"
[ ! -L /etc/systemd/system ] && [ -d /etc/systemd/system ] || exit 61
[ ! -L /usr/local ] || exit 61
if [ -e /usr/local/libexec ] || [ -L /usr/local/libexec ]; then
  [ -d /usr/local/libexec ] && [ ! -L /usr/local/libexec ] || exit 61
else
  install -d -o root -g root -m 0755 /usr/local/libexec || exit 61
fi
tmp="$(mktemp -d)" || exit 60
cat > "$tmp/unit" <<'RH_KEYRING_UNIT'
@UNIT@
RH_KEYRING_UNIT
cat > "$tmp/helper" <<'RH_KEYRING_HELPER'
@HELPER@
RH_KEYRING_HELPER
count=0
fresh=0
upgrade=0
for path in "$unit" "$helper" "$secret"; do
  if [ -e "$path" ] || [ -L "$path" ]; then count=$((count + 1)); fi
done
if [ "$count" -eq 0 ]; then
  [ ! -e "$secret_dir" ] && [ ! -L "$secret_dir" ] || exit 61
  fresh=1
elif [ "$count" -eq 3 ]; then
  [ -f "$unit" ] && [ ! -L "$unit" ] || exit 61
  [ -f "$helper" ] && [ ! -L "$helper" ] || exit 61
  [ "$(stat -c '%u:%g:%a' "$unit")" = "0:0:644" ] || exit 61
  [ "$(stat -c '%u:%g:%a' "$helper")" = "0:0:755" ] || exit 61
  [ -d "$secret_dir" ] && [ ! -L "$secret_dir" ] && [ "$(stat -c '%u:%a' "$secret_dir")" = "0:700" ] || exit 61
  [ -f "$secret" ] && [ ! -L "$secret" ] && [ "$(stat -c '%u:%a' "$secret")" = "0:600" ] || exit 61
  if cmp -s "$tmp/unit" "$unit" && cmp -s "$tmp/helper" "$helper"; then
    :
  else
    unit_sha="$(sha256sum "$unit" | awk '{print $1}')" || exit 61
    helper_sha="$(sha256sum "$helper" | awk '{print $1}')" || exit 61
    [ "$unit_sha" = "@LEGACY_UNIT_SHA@" ] && [ "$helper_sha" = "@LEGACY_HELPER_SHA@" ] || exit 61
    upgrade=1
  fi
else
  exit 61
fi
rollback_fresh()
{
  systemctl disable gnome-rdp-keyring-unlock.service >/dev/null 2>&1 || true
  rm -f -- "$unit" "$helper" "$secret" "$secret_dir"/.keyring-password.* 2>/dev/null || true
  rmdir -- "$secret_dir" >/dev/null 2>&1 || true
  systemctl daemon-reload >/dev/null 2>&1 || true
}
rollback_upgrade()
{
  install -o root -g root -m 0755 "$tmp/previous-helper" "$helper" >/dev/null 2>&1 || true
  install -o root -g root -m 0644 "$tmp/previous-unit" "$unit" >/dev/null 2>&1 || true
  systemctl daemon-reload >/dev/null 2>&1 || true
}
if [ "$fresh" = 1 ]; then
  install -o root -g root -m 0755 "$tmp/helper" "$helper" || { rollback_fresh; exit 62; }
  install -o root -g root -m 0644 "$tmp/unit" "$unit" || { rollback_fresh; exit 62; }
  install -d -o root -g root -m 0700 "$secret_dir" || { rollback_fresh; exit 63; }
  umask 077
  keyring_tmp="$(mktemp "$secret_dir/.keyring-password.XXXXXX")" || { rollback_fresh; exit 63; }
  printf '%s' "$keyring_password" > "$keyring_tmp" || { rollback_fresh; exit 63; }
  chown root:root "$keyring_tmp" || { rollback_fresh; exit 63; }
  chmod 0600 "$keyring_tmp" || { rollback_fresh; exit 63; }
  mv -f -- "$keyring_tmp" "$secret" || { rollback_fresh; exit 63; }
  unset keyring_tmp
elif [ "$upgrade" = 1 ]; then
  cp -p -- "$helper" "$tmp/previous-helper" || exit 61
  cp -p -- "$unit" "$tmp/previous-unit" || exit 61
  install -o root -g root -m 0755 "$tmp/helper" "$helper" || { rollback_upgrade; exit 62; }
  install -o root -g root -m 0644 "$tmp/unit" "$unit" || { rollback_upgrade; exit 62; }
fi
systemctl daemon-reload >/dev/null 2>&1 || { if [ "$fresh" = 1 ]; then rollback_fresh; elif [ "$upgrade" = 1 ]; then rollback_upgrade; fi; exit 64; }
systemctl enable gnome-rdp-keyring-unlock.service >/dev/null 2>&1 || { if [ "$fresh" = 1 ]; then rollback_fresh; elif [ "$upgrade" = 1 ]; then rollback_upgrade; fi; exit 64; }
systemctl reset-failed gnome-rdp-keyring-unlock.service >/dev/null 2>&1 || true
if ! systemctl start gnome-rdp-keyring-unlock.service >/dev/null 2>&1; then
  if [ "$fresh" = 1 ]; then rollback_fresh; fi
  if [ "$upgrade" = 1 ]; then rollback_upgrade; fi
  exit 65
fi
state="$(systemctl show -p UnitFileState --value gnome-rdp-keyring-unlock.service 2>/dev/null || true)"
result="$(systemctl show -p Result --value gnome-rdp-keyring-unlock.service 2>/dev/null || true)"
status="$(systemctl show -p ExecMainStatus --value gnome-rdp-keyring-unlock.service 2>/dev/null || true)"
if [ "$state" != "enabled" ] || [ "$result" != "success" ] || [ "$status" != "0" ]; then
  if [ "$fresh" = 1 ]; then rollback_fresh; fi
  if [ "$upgrade" = 1 ]; then rollback_upgrade; fi
  exit 65
fi
exit 0
""";

    internal const string RestoreKeyringScript = """
#!/bin/bash
set -u
[ "$(id -u)" = 0 ] || exit 68
unit=gnome-rdp-keyring-unlock.service
systemctl reset-failed "$unit" >/dev/null 2>&1 || true
systemctl start "$unit" >/dev/null 2>&1 || exit 69
state="$(systemctl show -p UnitFileState --value "$unit" 2>/dev/null || true)"
result="$(systemctl show -p Result --value "$unit" 2>/dev/null || true)"
status="$(systemctl show -p ExecMainStatus --value "$unit" 2>/dev/null || true)"
[ "$state" = "enabled" ] && [ "$result" = "success" ] && [ "$status" = "0" ] || exit 69
exit 0
""";

    internal const string ConfigureDisplayTemplate = """
#!/bin/bash
set -u
export LC_ALL=C
[ "$(id -u)" = 0 ] || exit 70
uid=@UID@
entry="$(getent passwd "$uid" 2>/dev/null)" || exit 70
IFS=: read -r login _ actual_uid user_gid _ home _ <<< "$entry"
[ "$actual_uid" = "$uid" ] && [ -d "$home" ] && [ ! -L "$home" ] || exit 70
xorg=/etc/X11/xorg.conf
config_dir="$home/.config"
monitors="$config_dir/monitors.xml"
backup=/var/backups/remote-helper/headless-gnome42
hash_of()
{
  sha256sum "$1" 2>/dev/null | awk '{print $1}'
}
[ ! -L "$xorg" ] && [ -f "$xorg" ] || exit 71
[ ! -L "$config_dir" ] || exit 73
if [ -e "$monitors" ] || [ -L "$monitors" ]; then
  [ ! -L "$monitors" ] && [ -f "$monitors" ] || exit 73
fi
case "$(hash_of "$xorg")" in
  @STOCK_XORG_SHA@) xstate=stock ;;
  @XORG_SHA@) xstate=managed ;;
  *) exit 72 ;;
esac
if [ -f "$monitors" ]; then
  [ "$(hash_of "$monitors")" = "@MONITORS_SHA@" ] || exit 73
  mstate=managed
else
  mstate=absent
fi
[ -d /var/backups ] && [ ! -L /var/backups ] || exit 75
if [ -e "$backup" ] || [ -L "$backup" ]; then
  [ -d "$backup" ] && [ ! -L "$backup" ] || exit 75
elif [ "$xstate" = managed ]; then
  exit 75
else
  [ ! -L /var/backups/remote-helper ] || exit 75
  mkdir -p /var/backups/remote-helper || exit 75
  [ -d /var/backups/remote-helper ] && [ ! -L /var/backups/remote-helper ] || exit 75
  install -d -o root -g root -m 0700 "$backup" || exit 75
fi
if [ ! -e "$backup/xorg.conf.orig" ] && [ ! -L "$backup/xorg.conf.orig" ]; then
  [ "$xstate" = stock ] || exit 75
  install -o root -g root -m 0600 "$xorg" "$backup/xorg.conf.orig" || exit 75
fi
[ -f "$backup/xorg.conf.orig" ] && [ ! -L "$backup/xorg.conf.orig" ] || exit 75
[ "$(hash_of "$backup/xorg.conf.orig")" = "@STOCK_XORG_SHA@" ] || exit 75
if [ "$mstate" = managed ]; then
  [ -f "$backup/monitors.xml.absent" ] && [ ! -L "$backup/monitors.xml.absent" ] || exit 75
elif [ ! -e "$backup/monitors.xml.absent" ]; then
  printf 'absent\n' > "$backup/monitors.xml.absent" || exit 75
  chown root:root "$backup/monitors.xml.absent" && chmod 0600 "$backup/monitors.xml.absent" || exit 75
fi
tmp=""
cleanup()
{
  if [ -n "$tmp" ]; then rm -f -- "$tmp"; fi
}
trap cleanup EXIT
if [ "$xstate" = stock ]; then
  tmp="$(mktemp /etc/X11/.xorg.conf.rh.XXXXXX)" || exit 74
  cat > "$tmp" <<'RH_HEADLESS_XORG'
@XORG_CONFIG@
RH_HEADLESS_XORG
  chown root:root "$tmp" && chmod 0644 "$tmp" || exit 74
  [ "$(hash_of "$tmp")" = "@XORG_SHA@" ] || exit 74
  [ ! -L "$xorg" ] || exit 74
  mv -f -- "$tmp" "$xorg" || exit 74
  tmp=""
fi
[ "$(hash_of "$xorg")" = "@XORG_SHA@" ] || exit 76
exit 0
""";

    // 该脚本由桌面用户自己执行，避免 root 在用户可写的目录内创建临时文件。
    internal const string ConfigureMonitorsTemplate = """
#!/bin/bash
set -u
uid="$(id -u)"
[ "$uid" = @UID@ ] || exit 80
[ -d "$HOME" ] && [ ! -L "$HOME" ] || exit 81
[ ! -L "$HOME/.config" ] || exit 81
config_dir="$HOME/.config"
monitors="$config_dir/monitors.xml"
hash_of()
{
  sha256sum "$1" 2>/dev/null | awk '{print $1}'
}
if [ -e "$monitors" ] || [ -L "$monitors" ]; then
  [ ! -L "$monitors" ] && [ -f "$monitors" ] && [ "$(hash_of "$monitors")" = "@MONITORS_SHA@" ] || exit 83
  exit 0
fi
if [ ! -e "$config_dir" ]; then
  mkdir -m 0755 "$config_dir" || exit 82
fi
[ -d "$config_dir" ] && [ ! -L "$config_dir" ] || exit 81
tmp=""
cleanup()
{
  if [ -n "$tmp" ]; then rm -f -- "$tmp"; fi
}
trap cleanup EXIT
umask 077
tmp="$(mktemp "$config_dir/.rh-monitors.XXXXXX")" || exit 82
cat > "$tmp" <<'RH_HEADLESS_MONITORS'
@MONITORS_CONFIG@
RH_HEADLESS_MONITORS
chmod 0644 "$tmp" || exit 82
[ "$(hash_of "$tmp")" = "@MONITORS_SHA@" ] || exit 82
[ ! -L "$monitors" ] || exit 83
mv -f -- "$tmp" "$monitors" || exit 82
tmp=""
[ "$(hash_of "$monitors")" = "@MONITORS_SHA@" ] || exit 84
exit 0
""";

    internal const string WaitForDisplayScript = """
#!/bin/bash
set -u
uid="$(id -u)"
runtime="/run/user/$uid"
authority="$runtime/gdm/Xauthority"
deadline=$((SECONDS + 55))
while [ "$SECONDS" -lt "$deadline" ]; do
  if pgrep -u "$uid" -x gnome-shell >/dev/null 2>&1 && [ -S "$runtime/bus" ] && [ -r "$authority" ]; then
    listed="$(DISPLAY=:0 XAUTHORITY="$authority" timeout 5 xrandr --listmonitors 2>/dev/null)"
    if printf '%s\n' "$listed" | awk '/^Monitors:/ { if ($2 ~ /^[0-9]+$/ && $2 + 0 >= 1) found=1 } END { exit !found }'; then
      exit 0
    fi
  fi
  sleep 1
done
exit 73
""";

    // 实体显示器接入后，仅从本程序确认真实写入过的受管文件退回首选项。
    // 保留原厂备份、密钥环组件及任何用户自行生成的显示布局。
    internal const string RestoreDisplayTemplate = """
#!/bin/bash
set -u
export LC_ALL=C
[ "$(id -u)" = 0 ] || exit 70
uid=@UID@
entry="$(getent passwd "$uid" 2>/dev/null)" || exit 70
IFS=: read -r login _ actual_uid user_gid _ home _ <<< "$entry"
[ "$actual_uid" = "$uid" ] && [ -d "$home" ] && [ ! -L "$home" ] || exit 70
xorg=/etc/X11/xorg.conf
config_dir="$home/.config"
monitors="$config_dir/monitors.xml"
backup=/var/backups/remote-helper/headless-gnome42
hash_of()
{
  sha256sum "$1" 2>/dev/null | awk '{print $1}'
}
[ ! -L /var/backups ] && [ -d /var/backups ] || exit 75
[ -d "$backup" ] && [ ! -L "$backup" ] || exit 75
[ ! -L "$xorg" ] && [ -f "$xorg" ] || exit 71
case "$(hash_of "$xorg")" in
  @STOCK_XORG_SHA@) xstate=stock ;;
  @XORG_SHA@) xstate=managed ;;
  *) exit 72 ;;
esac
if [ -e "$monitors" ] || [ -L "$monitors" ]; then
  [ ! -L "$config_dir" ] && [ -d "$config_dir" ] || exit 73
  [ ! -L "$monitors" ] && [ -f "$monitors" ] || exit 73
  case "$(hash_of "$monitors")" in
    @MONITORS_SHA@) mstate=managed ;;
    *) mstate=other ;;
  esac
else
  mstate=absent
fi
[ "$xstate" = managed ] || [ "$mstate" = managed ] || exit 76
tmp=""
cleanup()
{
  if [ -n "$tmp" ]; then rm -f -- "$tmp"; fi
}
trap cleanup EXIT
if [ "$xstate" = managed ]; then
  [ -f "$backup/xorg.conf.orig" ] && [ ! -L "$backup/xorg.conf.orig" ] || exit 75
  [ "$(hash_of "$backup/xorg.conf.orig")" = "@STOCK_XORG_SHA@" ] || exit 75
  tmp="$(mktemp /etc/X11/.xorg.conf.rh-restore.XXXXXX)" || exit 74
  cat "$backup/xorg.conf.orig" > "$tmp" || exit 74
  chown root:root "$tmp" && chmod 0644 "$tmp" || exit 74
  [ "$(hash_of "$tmp")" = "@STOCK_XORG_SHA@" ] || exit 74
  [ ! -L "$xorg" ] || exit 74
  mv -f -- "$tmp" "$xorg" || exit 74
  tmp=""
  [ "$(hash_of "$xorg")" = "@STOCK_XORG_SHA@" ] || exit 76
fi
if [ "$mstate" = managed ]; then
  rm -f -- "$monitors" || exit 74
  [ ! -e "$monitors" ] && [ ! -L "$monitors" ] || exit 76
fi
exit 0
""";

    internal static string NormalizeLf(string value) => RemoteScript.NormalizeLf(value);

    private static string UidText(int uid) => uid.ToString(System.Globalization.CultureInfo.InvariantCulture);

    internal static string BuildUnit(int uid)
    {
        if (uid <= 0 || uid > 2147483647) throw new ArgumentOutOfRangeException(nameof(uid));
        return NormalizeLf(KeyringUnitTemplate).Replace("@UID@", UidText(uid), StringComparison.Ordinal);
    }

    internal static string BuildConfigureDisplay(int uid)
    {
        if (uid <= 0 || uid > 2147483647) throw new ArgumentOutOfRangeException(nameof(uid));
        return NormalizeLf(ConfigureDisplayTemplate)
            .Replace("@UID@", UidText(uid), StringComparison.Ordinal)
            .Replace("@STOCK_XORG_SHA@", StockXorgSha256, StringComparison.Ordinal)
            .Replace("@XORG_SHA@", ManagedXorgSha256, StringComparison.Ordinal)
            .Replace("@MONITORS_SHA@", ManagedMonitorsSha256, StringComparison.Ordinal)
            .Replace("@XORG_CONFIG@", NormalizeLf(XorgConfig), StringComparison.Ordinal);
    }

    internal static string BuildConfigureMonitors(int uid)
    {
        if (uid <= 0 || uid > 2147483647) throw new ArgumentOutOfRangeException(nameof(uid));
        return NormalizeLf(ConfigureMonitorsTemplate)
            .Replace("@UID@", UidText(uid), StringComparison.Ordinal)
            .Replace("@MONITORS_SHA@", ManagedMonitorsSha256, StringComparison.Ordinal)
            .Replace("@MONITORS_CONFIG@", NormalizeLf(MonitorsConfig), StringComparison.Ordinal);
    }

    internal static string BuildInstallKeyring(int uid)
    {
        if (uid <= 0 || uid > 2147483647) throw new ArgumentOutOfRangeException(nameof(uid));
        return NormalizeLf(InstallKeyringTemplate)
            .Replace("@UID@", UidText(uid), StringComparison.Ordinal)
            .Replace("@UNIT@", NormalizeLf(KeyringUnitTemplate)
                .Replace("@UID@", UidText(uid), StringComparison.Ordinal), StringComparison.Ordinal)
            .Replace("@HELPER@", NormalizeLf(KeyringHelper), StringComparison.Ordinal)
            .Replace("@LEGACY_HELPER_SHA@", LegacyKeyringHelperSha256, StringComparison.Ordinal)
            .Replace("@LEGACY_UNIT_SHA@", LegacyKeyringUnitSha256, StringComparison.Ordinal);
    }

    internal static string BuildRestoreDisplay(int uid)
    {
        if (uid <= 0 || uid > 2147483647) throw new ArgumentOutOfRangeException(nameof(uid));
        return NormalizeLf(RestoreDisplayTemplate)
            .Replace("@UID@", UidText(uid), StringComparison.Ordinal)
            .Replace("@STOCK_XORG_SHA@", StockXorgSha256, StringComparison.Ordinal)
            .Replace("@XORG_SHA@", ManagedXorgSha256, StringComparison.Ordinal)
            .Replace("@MONITORS_SHA@", ManagedMonitorsSha256, StringComparison.Ordinal);
    }
}
