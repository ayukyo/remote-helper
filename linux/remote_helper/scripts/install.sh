#!/bin/bash
set -u
export DEBIAN_FRONTEND=noninteractive
export LC_ALL=C
command -v apt-get >/dev/null 2>&1 || exit 30
candidate="$(apt-cache policy gnome-remote-desktop 2>/dev/null | awk '/Candidate:/ { print $2; exit }')"
if [ -z "$candidate" ] || [ "$candidate" = "(none)" ]; then
  apt-get update -qq >/dev/null 2>&1 || exit 31
fi
apt-get install -y -qq --no-install-recommends gnome-remote-desktop >/dev/null 2>&1 || exit 32
command -v grdctl >/dev/null 2>&1 || exit 33
exit 0
