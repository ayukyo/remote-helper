#!/bin/bash
set -u
export XDG_RUNTIME_DIR="/run/user/$(id -u)"
export DBUS_SESSION_BUS_ADDRESS="unix:path=$XDG_RUNTIME_DIR/bus"
IFS= read -r -s rdp_password || exit 40
rdp_user="$1"
if [ -z "$rdp_user" ] || [ -z "$rdp_password" ]; then unset rdp_password; exit 41; fi
grdctl rdp set-credentials "$rdp_user" "$rdp_password" >/dev/null 2>&1
rc=$?
unset rdp_password
exit "$rc"
