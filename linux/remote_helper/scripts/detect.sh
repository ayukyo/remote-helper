#!/bin/sh
set -u
if [ ! -r /etc/os-release ]; then echo 'ERR:NO_OS_RELEASE'; exit 1; fi
. /etc/os-release
case " ${ID:-} ${ID_LIKE:-} " in
  *" ubuntu "*) ;;
  *) echo 'ERR:OS_UNSUPPORTED'; exit 1 ;;
esac
case "${VERSION_ID:-}" in
  22.04|24.04) ;;
  *) echo 'ERR:OS_VERSION'; exit 1 ;;
esac
if ! command -v systemctl >/dev/null 2>&1; then echo 'ERR:NO_SYSTEMD'; exit 1; fi
uid="$(id -u)"
runtime="/run/user/$uid"
export XDG_RUNTIME_DIR="$runtime"
desktop_checked=0
if [ -d "$runtime" ] && [ -S "$runtime/bus" ] && pgrep -u "$uid" -x gnome-shell >/dev/null 2>&1; then desktop_checked=1; fi
installed=0
if dpkg-query -W -f='${Status}' gnome-remote-desktop 2>/dev/null | grep -q 'install ok installed'; then installed=1; fi
grdctl=0
if command -v grdctl >/dev/null 2>&1; then grdctl=1; fi
service_enabled=0
if [ "$desktop_checked" = 1 ]; then
  enabled_state="$(systemctl --user is-enabled gnome-remote-desktop.service 2>/dev/null || true)"
  case "$enabled_state" in enabled|enabled-runtime) service_enabled=1 ;; esac
fi
service_active=0
if [ "$desktop_checked" = 1 ]; then
  active_state="$(systemctl --user is-active gnome-remote-desktop.service 2>/dev/null || true)"
  case "$active_state" in active|active-runtime) service_active=1 ;; esac
fi
tls_configured=0
if [ "$installed" = 1 ] && [ "$grdctl" = 1 ] && command -v gsettings >/dev/null 2>&1; then
  cert="$(gsettings get org.gnome.desktop.remote-desktop.rdp tls-cert 2>/dev/null | tr -d "'\"")"
  key="$(gsettings get org.gnome.desktop.remote-desktop.rdp tls-key 2>/dev/null | tr -d "'\"")"
  case "$cert:$key" in /*:/*) [ -s "$cert" ] && [ -s "$key" ] && tls_configured=1 ;; esac
fi
rdp_port=0
if command -v ss >/dev/null 2>&1; then
  if ss -H -ltn 2>/dev/null | grep -Eq ':3389[[:space:]]'; then rdp_port=1; fi
elif awk 'NR > 1 && $4 == "0A" { split($2, a, ":"); if (a[length(a)] == "0D3D") found=1 } END { exit !found }' /proc/net/tcp /proc/net/tcp6 2>/dev/null; then
  rdp_port=1
fi
jetson=0
if [ -r /sys/firmware/devicetree/base/model ] && grep -qaE 'Jetson Orin (NX|Nano)' /sys/firmware/devicetree/base/model; then jetson=1; fi
thor=0
if [ -r /sys/firmware/devicetree/base/model ] && grep -qaE 'Jetson( AGX)? Thor' /sys/firmware/devicetree/base/model; then thor=1; fi
grd_major=0
if [ "$installed" = 1 ]; then
  version="$(dpkg-query -W -f='${Version}' gnome-remote-desktop 2>/dev/null)"
  version="${version#*:}"
  version_major="${version%%.*}"
  case "$version_major" in
    ''|*[!0-9]*) ;;
    *) grd_major="$version_major" ;;
  esac
fi
xorg_running=0
if pgrep -x Xorg >/dev/null 2>&1; then xorg_running=1; fi
gdm_ready=0
if [ -r /etc/gdm3/custom.conf ]; then
  gdm_ready="$(awk -v user="$(id -un)" '
    /^[[:space:]]*\[/ {
      section=$0
      gsub(/[][[:space:]]/, "", section)
      next
    }
    section == "daemon" {
      line=$0
      sub(/[[:space:]]*#.*/, "", line)
      if (index(line, "=") == 0) next
      key=substr(line, 1, index(line, "=") - 1)
      value=substr(line, index(line, "=") + 1)
      gsub(/[[:space:]]/, "", key)
      gsub(/^[[:space:]]+|[[:space:]]+$/, "", value)
      gsub(/^"|"$/, "", value)
      if (key == "AutomaticLoginEnable") enable=tolower(value)
      if (key == "AutomaticLogin") login=value
      if (key == "WaylandEnable") wayland=tolower(value)
    }
    END { print ((enable == "true" && login == user && wayland == "false") ? 1 : 0) }
  ' /etc/gdm3/custom.conf 2>/dev/null || echo 0)"
fi
xorg_state=missing
if [ -L /etc/X11/xorg.conf ]; then
  xorg_state=unsafe
elif [ -f /etc/X11/xorg.conf ]; then
  xorg_sum="$(sha256sum /etc/X11/xorg.conf 2>/dev/null | awk '{print $1}')"
  case "$xorg_sum" in
    3280d90b4cdcc39f14566e8810e194a3ffabf4be6a867332655dab29442d0ae3) xorg_state=stock ;;
    b1720016c39d297e091c531b817bbfbc737a73b94ef5ac234d724707a17bbd32) xorg_state=managed ;;
    *) xorg_state=other ;;
  esac
fi
monitors_xml=absent
if [ -L "$HOME/.config" ] || [ -L "$HOME/.config/monitors.xml" ]; then
  monitors_xml=unsafe
elif [ -f "$HOME/.config/monitors.xml" ]; then
  monitors_sum="$(sha256sum "$HOME/.config/monitors.xml" 2>/dev/null | awk '{print $1}')"
  if [ "$monitors_sum" = "737913498a8642013b6d8fa6b5c7cc0464460cb12ddfb8ea8090e49ca5a4a989" ]; then monitors_xml=managed; else monitors_xml=other; fi
fi
monitor_count=-1
if command -v xrandr >/dev/null 2>&1 && [ -r "$runtime/gdm/Xauthority" ]; then
  listed="$(DISPLAY=:0 XAUTHORITY="$runtime/gdm/Xauthority" timeout 5 xrandr --listmonitors 2>/dev/null)"
  count="$(printf '%s\n' "$listed" | awk '/^Monitors:/ { print $2; exit }')"
  case "$count" in
    ''|*[!0-9]*) ;;
    *) monitor_count="$count" ;;
  esac
fi
raw_display=0
for status in /sys/class/drm/card*-*/status; do
  [ -r "$status" ] || continue
  connector="${status%/status}"
  connector="${connector##*/}"
  case "$connector" in
    *-Writeback-*) continue ;;
  esac
  if [ "$(cat "$status" 2>/dev/null)" = "connected" ]; then raw_display=1; fi
done
# HDMI 热拔出后，内核连接器状态可能短暂保留 connected。原厂布局可直接以
# Xorg 的 RandR 输出为准；仅受管布局会用固定虚拟输出遮住实体屏，需保留
# 内核状态来识别应还原的实体显示器。两者都无法确认时才按原厂逻辑判为无屏。
physical_display=$raw_display
if [ "$raw_display" = 1 ] && [ "$xorg_state" != "managed" ] && [ "$monitors_xml" != "managed" ]; then
  case "$monitor_count" in
    ''|*[!0-9]*) ;;
    *)
      outputs="$(DISPLAY=:0 XAUTHORITY="$runtime/gdm/Xauthority" timeout 5 xrandr --query 2>/dev/null)"
      query_rc=$?
      if [ "$query_rc" = 0 ]; then
        physical_display=0
        if printf '%s' "$outputs" | grep -Eq '^[^[:space:]].* connected( primary)?[[:space:]]'; then physical_display=1; fi
      fi
      ;;
  esac
fi
keyring_locked=-1
if command -v busctl >/dev/null 2>&1; then
  # 先确认 Secret Service 已有所有者，避免体检本身提前激活一个空密钥环实例。
  owner="$(busctl --user --no-pager call org.freedesktop.DBus /org/freedesktop/DBus org.freedesktop.DBus GetConnectionUnixProcessID s org.freedesktop.secrets 2>/dev/null)"
  owner_pid="${owner#u }"
  case "$owner_pid" in
    ''|*[!0-9]*|0*) ;;
    *)
      locked="$(busctl --user --no-pager get-property org.freedesktop.secrets /org/freedesktop/secrets/aliases/default org.freedesktop.Secret.Collection Locked 2>/dev/null)"
      if [ "$locked" = "b true" ]; then keyring_locked=1; fi
      if [ "$locked" = "b false" ]; then keyring_locked=0; fi
      ;;
  esac
fi
unlock_present=0
if [ -e /etc/systemd/system/gnome-rdp-keyring-unlock.service ] || [ -L /etc/systemd/system/gnome-rdp-keyring-unlock.service ] || \
   [ -e /usr/local/libexec/gnome-rdp-keyring-unlock ] || [ -L /usr/local/libexec/gnome-rdp-keyring-unlock ] || \
   [ -e /etc/gnome-rdp ] || [ -L /etc/gnome-rdp ]; then unlock_present=1; fi
printf 'DETECT os_family=%s os_version=%s desktop=gnome desktop_checked=%s installed=%s grdctl=%s tls_configured=%s service_enabled=%s service_active=%s rdp_port=%s uid=%s jetson=%s thor=%s grd_major=%s xorg_running=%s gdm_ready=%s xorg_state=%s monitors_xml=%s monitor_count=%s keyring_locked=%s unlock_present=%s\n' \
  "${ID:-unknown}" "${VERSION_ID:-unknown}" "$desktop_checked" "$installed" "$grdctl" "$tls_configured" "$service_enabled" "$service_active" "$rdp_port" "$uid" "$jetson" "$thor" "$grd_major" "$xorg_running" "$gdm_ready" "$xorg_state" "$monitors_xml" "$monitor_count" "$keyring_locked" "$unlock_present"
echo "DETECT physical_display=$physical_display"
exit 0
