#!/bin/bash
set -u
export XDG_RUNTIME_DIR="/run/user/$(id -u)"
[ -S "$XDG_RUNTIME_DIR/bus" ] || exit 20
export DBUS_SESSION_BUS_ADDRESS="unix:path=$XDG_RUNTIME_DIR/bus"
command -v grdctl >/dev/null 2>&1 || exit 21
command -v gsettings >/dev/null 2>&1 || exit 22
dir="$HOME/.local/share/gnome-remote-desktop"
umask 077
mkdir -p "$dir" || exit 23
cert="$(gsettings get org.gnome.desktop.remote-desktop.rdp tls-cert 2>/dev/null | tr -d "'\"")"
key="$(gsettings get org.gnome.desktop.remote-desktop.rdp tls-key 2>/dev/null | tr -d "'\"")"
if [ -z "$cert" ] || [ ! -s "$cert" ] || [ -z "$key" ] || [ ! -s "$key" ]; then
  cert="$dir/rh-rdp-tls.crt"
  key="$dir/rh-rdp-tls.key"
  if [ ! -s "$cert" ] || [ ! -s "$key" ]; then
    command -v openssl >/dev/null 2>&1 || exit 24
    openssl req -x509 -newkey rsa:3072 -nodes -days 825 -sha256 -subj "/CN=RemoteHelper RDP" -keyout "$key" -out "$cert" >/dev/null 2>&1 || exit 25
  fi
fi
grdctl rdp set-tls-cert "$cert" >/dev/null 2>&1 || exit 26
grdctl rdp set-tls-key "$key" >/dev/null 2>&1 || exit 27
grdctl rdp disable-view-only >/dev/null 2>&1 || exit 28
grdctl rdp enable >/dev/null 2>&1 || exit 29
exit 0
