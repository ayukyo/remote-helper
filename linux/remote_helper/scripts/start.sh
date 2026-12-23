#!/bin/bash
set -u
export XDG_RUNTIME_DIR="/run/user/$(id -u)"
export DBUS_SESSION_BUS_ADDRESS="unix:path=$XDG_RUNTIME_DIR/bus"
systemctl --user daemon-reload >/dev/null 2>&1 || exit 50
systemctl --user enable gnome-remote-desktop.service >/dev/null 2>&1 || exit 51
systemctl --user reset-failed gnome-remote-desktop.service >/dev/null 2>&1 || true
systemctl --user restart gnome-remote-desktop.service >/dev/null 2>&1 || exit 52
exit 0
