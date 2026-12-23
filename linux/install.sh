#!/usr/bin/env bash
set -euo pipefail

show_help() {
  cat <<'EOF'
用法：./install.sh [--prefix <目录>]

解压后的目录可以直接运行 ./remote-helper，无需安装。
本脚本安装到当前用户的 <prefix>/lib/remote-helper，并在 <prefix>/bin/remote-helper
建立入口，同时添加应用菜单项。默认 <prefix> 为 ~/.local。
安装不会修改已有的本机连接记录（默认位于 ~/.local/share/remote-helper）。
EOF
}

prefix="${HOME}/.local"
while [[ $# -gt 0 ]]; do
  case "$1" in
    --help|-h) show_help; exit 0 ;;
    --prefix)
      [[ $# -ge 2 ]] || { echo "缺少 --prefix 的目录。" >&2; exit 2; }
      prefix="$2"; shift 2 ;;
    --prefix=*) prefix="${1#*=}"; shift ;;
    *) echo "未知参数：$1" >&2; show_help >&2; exit 2 ;;
  esac
done
[[ -n "$prefix" && "$prefix" == /* ]] || { echo "--prefix 必须是绝对路径。" >&2; exit 2; }
prefix="${prefix%/}"
[[ -n "$prefix" ]] || { echo "不能安装到根目录。" >&2; exit 2; }

source_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
for required in remote-helper app/ui/index.html app/ui/app.js app/ui/remote-core.js \
    remote_helper/__init__.py remote_helper/scripts/detect.sh packaging/remote-helper.desktop.in; do
  if [[ ! -f "$source_dir/$required" ]]; then
    echo "安装包不完整，缺少：$required" >&2
    exit 2
  fi
done
command -v python3 >/dev/null 2>&1 || { echo "需要 python3。" >&2; exit 2; }

lib_dir="$prefix/lib"
app_dir="$lib_dir/remote-helper"
bin_dir="$prefix/bin"
applications_dir="$prefix/share/applications"
icons_dir="$prefix/share/icons/hicolor/scalable/apps"
if [[ -d "$bin_dir/remote-helper" && ! -L "$bin_dir/remote-helper" ]]; then
  echo "$bin_dir/remote-helper 是目录，无法创建程序入口。" >&2
  exit 2
fi
mkdir -p -- "$lib_dir" "$bin_dir" "$applications_dir" "$icons_dir"

stage="$(mktemp -d "$lib_dir/.remote-helper-stage.XXXXXX")"
backup=""
cleanup() {
  [[ -n "$stage" ]] && rm -rf -- "$stage"
  if [[ -n "$backup" && -e "$app_dir" ]]; then
    rm -rf -- "$backup"
  fi
}
trap cleanup EXIT HUP INT TERM
cp -R -- "$source_dir/remote_helper" "$source_dir/app" "$source_dir/packaging" "$stage/"
cp -- "$source_dir/remote-helper" "$source_dir/install.sh" "$stage/"
[[ -f "$source_dir/LICENSE" ]] && cp -- "$source_dir/LICENSE" "$stage/"
find "$stage" -type d -name '__pycache__' -prune -exec rm -rf -- {} +
chmod 755 "$stage/remote-helper" "$stage/install.sh"

if [[ -e "$app_dir" || -L "$app_dir" ]]; then
  if [[ -L "$app_dir" ]]; then
    echo "$app_dir 是符号链接，请先自行移除后再安装。" >&2
    exit 2
  fi
  backup="$lib_dir/.remote-helper-backup.$$.$RANDOM"
  mv -- "$app_dir" "$backup"
fi
if ! mv -- "$stage" "$app_dir"; then
  [[ -n "$backup" ]] && mv -- "$backup" "$app_dir"
  exit 1
fi
stage=""
ln -sfn -- "$app_dir/remote-helper" "$bin_dir/remote-helper"

icon_path="$icons_dir/remote-helper.svg"
cp -- "$app_dir/packaging/remote-helper.svg" "$icon_path"
python3 - "$app_dir/packaging/remote-helper.desktop.in" "$applications_dir/remote-helper.desktop" "$bin_dir/remote-helper" "$icon_path" <<'PY'
from pathlib import Path
import sys

template, destination, launcher, icon = map(Path, sys.argv[1:])
quoted = '"' + str(launcher).replace("\\", "\\\\").replace('"', '\\"').replace("`", "\\`").replace("$", "\\$") + '"'
text = template.read_text(encoding="utf-8").replace("@@EXEC@@", quoted).replace("@@ICON@@", str(icon))
destination.write_text(text, encoding="utf-8")
PY
if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database "$applications_dir" >/dev/null 2>&1 || true
fi
cleanup
trap - EXIT HUP INT TERM

echo "已安装 Remote Helper 到 $app_dir"
echo "程序入口：$bin_dir/remote-helper"
echo "同时已添加应用菜单项 Remote Helper（若菜单未刷新，重新登录桌面即可）。"
case ":${PATH}:" in
  *":$bin_dir:"*) echo "现在可以在终端运行：remote-helper" ;;
  *) echo "当前终端的 PATH 不包含 $bin_dir，可运行：$bin_dir/remote-helper，或把该目录加入 PATH。" ;;
esac
if ! python3 -c 'import gi' >/dev/null 2>&1; then
  echo "提示：尚未检测到 GTK 3 Python 绑定。请安装 python3-gi gir1.2-gtk-3.0 gir1.2-webkit2-4.0 freerdp2-x11（Ubuntu 24.04 使用 gir1.2-webkit2-4.1 freerdp3-x11）。"
fi
