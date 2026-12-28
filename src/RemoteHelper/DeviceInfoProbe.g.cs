// Generated from shared/device-info/probe.sh by scripts/generate_device_info_probe.py.
// Do not edit manually.
namespace RemoteHelper;

internal static class DeviceInfoProbe
{
    internal const string Script = """
# Read-only hardware snapshot for Remote Helper. Runs as the signed-in user.
# Output is normalized by the managed client; this script never changes device state.
LC_ALL=C

emit() {
    printf '%s=%s\n' "$1" "$2"
}

text_file() {
    [ -r "$1" ] || return 0
    tr '\000\r\n' '   ' < "$1" 2>/dev/null | tr -s ' '
}

dt_text() {
    [ -r "$1" ] || return 0
    tr '\000\r\n' ';;; ' < "$1" 2>/dev/null
}

first_value() {
    text_file "$1" | tr -d '"' | tr -s ' '
}

host="$(uname -n 2>/dev/null || hostname 2>/dev/null)"
emit hostname "$host"

os_name=""
if [ -r /etc/os-release ]; then
    os_name="$(
        PRETTY_NAME=""
        NAME=""
        VERSION=""
        . /etc/os-release 2>/dev/null
        if [ -n "$PRETTY_NAME" ]; then
            printf '%s' "$PRETTY_NAME"
        elif [ -n "$NAME" ]; then
            printf '%s %s' "$NAME" "$VERSION"
        fi
    )"
fi
if [ -z "$os_name" ] && [ -r /etc/issue ]; then
    os_name="$(head -n 1 /etc/issue 2>/dev/null | tr -d '\r\n')"
fi
emit os "$os_name"

emit kernel "$(uname -r 2>/dev/null)"
emit arch "$(uname -m 2>/dev/null)"

l4t=""
if [ -r /etc/nv_tegra_release ]; then
    l4t="$(head -n 1 /etc/nv_tegra_release 2>/dev/null | cut -d',' -f1-2 | sed 's/^#[[:space:]]*//')"
fi
emit l4t "$l4t"

model="$(dt_text /proc/device-tree/model)"
[ -n "$(printf '%s' "$model" | tr -d '; ')" ] || model="$(dt_text /sys/firmware/devicetree/base/model)"
[ -n "$(printf '%s' "$model" | tr -d '; ')" ] || model="$(first_value /sys/class/dmi/id/product_name)"
[ -n "$(printf '%s' "$model" | tr -d '; ')" ] || model="$(first_value /sys/devices/virtual/dmi/id/product_name)"
emit model "$model"

board="$(dt_text /proc/device-tree/compatible)"
[ -n "$(printf '%s' "$board" | tr -d '; ')" ] || board="$(dt_text /sys/firmware/devicetree/base/compatible)"
if [ -z "$(printf '%s' "$board" | tr -d '; ')" ]; then
    vendor="$(first_value /sys/class/dmi/id/board_vendor)"
    [ -n "$vendor" ] || vendor="$(first_value /sys/class/dmi/id/sys_vendor)"
    board_name="$(first_value /sys/class/dmi/id/board_name)"
    [ -n "$board_name" ] || board_name="$(first_value /sys/class/dmi/id/product_name)"
    board="$vendor;$board_name"
fi
emit board "$board"

cores="$(nproc 2>/dev/null || getconf _NPROCESSORS_ONLN 2>/dev/null || awk '/^processor[[:space:]]*:/{n++} END{if(n) print n}' /proc/cpuinfo)"
emit cpu_cores "$cores"
cpu_model="$(sed -n 's/^[[:space:]]*model name[[:space:]]*:[[:space:]]*//p; s/^[[:space:]]*Hardware[[:space:]]*:[[:space:]]*//p' /proc/cpuinfo 2>/dev/null | head -n 1)"
emit cpu_model "$cpu_model"

mem_kb="$(awk '/^MemTotal:/{print $2; exit}' /proc/meminfo 2>/dev/null)"
emit mem_kb "$mem_kb"

df_line="$(df -Pk / 2>/dev/null | awk 'NR==2 {print $2 " " $3; exit}')"
set -- $df_line
emit disk_total_kb "${1:-}"
emit disk_used_kb "${2:-}"

uptime_sec="$(awk '{printf "%d", $1; exit}' /proc/uptime 2>/dev/null)"
emit uptime_sec "$uptime_sec"

ip_addr="$(ip -4 addr show 2>/dev/null | awk '/[[:space:]]inet[[:space:]]/ && $2 !~ /^127\./ {sub(/\/.*/, "", $2); print $2; exit}')"
[ -n "$ip_addr" ] || ip_addr="$(hostname -I 2>/dev/null | awk '{print $1}')"
[ -n "$ip_addr" ] || ip_addr="$(ifconfig 2>/dev/null | awk '{for (i=1; i<=NF; i++) if ($i == "inet" || $i ~ /^addr:[0-9]/) {v = ($i == "inet") ? $(i+1) : $i; sub(/^addr:/, "", v); sub(/\/.*/, "", v); if (v !~ /^127\./) {print v; exit}}}')"
emit ip "$ip_addr"

emit probe ok
""";
}
