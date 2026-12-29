"""Generated from shared/rdp-wake/unlock.py. Do not edit manually."""

UNLOCK_SCRIPT = r"""#!/usr/bin/env python3
# Unlock the local X11 GNOME desktop before starting a standard RDP client.
#
# Remote Helper runs this script on the target over SSH using the saved account
# credentials. The password is read from stdin (never argv); stdout is one status
# token. This is an accessibility/authentication bridge for GNOME's lock screen:
# it only sends keys through the local X11 test extension, the same input path a
# person at the console would use. Wayland sessions are deliberately unsupported.
import ctypes
import datetime
import os
import stat
import subprocess
import sys
import tempfile
import time


def _command(args, env=None, timeout=2.0):
    try:
        return subprocess.run(args, env=env, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                              timeout=timeout, check=False)
    except (OSError, subprocess.SubprocessError):
        return None


_XSESSION_ARRAY = b'remove_apps=("thunderbird" "rhythmbox" "libreoffice-writer")'
_XSESSION_LOOP = b'for app in "${remove_apps[@]}"; do'
_XSESSION_WORDS = b'remove_apps="thunderbird rhythmbox libreoffice-writer"'
_XSESSION_FOR = b'for app in ${remove_apps}; do'
_XSESSION_LIMIT = 1024 * 1024


def _ensure_xsession_compat():
    # Repair only NVIDIA's known Bash-array block when xrdp sources it with sh.
    # The original and rewritten blocks are equivalent under Bash; the rewrite also
    # parses under POSIX sh. Keep unknown files untouched, require a backup, and
    # verify the candidate through the same sh syntax check that xrdp's session
    # wrapper ultimately needs.
    path = os.path.expanduser("~/.xsessionrc")
    try:
        info = os.lstat(path)
        if not stat.S_ISREG(info.st_mode) or info.st_size > _XSESSION_LIMIT:
            return "XSESSION_SKIPPED"
        with open(path, "rb") as stream:
            original = stream.read(_XSESSION_LIMIT + 1)
    except OSError:
        return "XSESSION_SKIPPED"
    if len(original) > _XSESSION_LIMIT:
        return "XSESSION_SKIPPED"
    old_tokens = original.count(_XSESSION_ARRAY) == 1 and original.count(_XSESSION_LOOP) == 1
    new_tokens = original.count(_XSESSION_WORDS) == 1 and original.count(_XSESSION_FOR) == 1
    if not old_tokens:
        return "XSESSION_ALREADY_COMPATIBLE" if new_tokens else "XSESSION_SKIPPED"
    updated = original.replace(_XSESSION_ARRAY, _XSESSION_WORDS).replace(_XSESSION_LOOP, _XSESSION_FOR)
    directory = os.path.dirname(path) or "."
    candidate = None
    backup = None
    backup_fd = None
    replaced = False
    try:
        mode = stat.S_IMODE(info.st_mode)
        backup = path + ".remote-helper-backup-" + datetime.datetime.now().strftime("%Y%m%d-%H%M%S")
        try:
            backup_fd = os.open(backup, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
        except FileExistsError:
            backup = None
            return "XSESSION_SKIPPED"
        with os.fdopen(backup_fd, "wb") as stream:
            backup_fd = None
            stream.write(original)
            stream.flush()
            os.fsync(stream.fileno())
        fd, candidate = tempfile.mkstemp(prefix=".xsessionrc.remote-helper-", dir=directory)
        with os.fdopen(fd, "wb") as stream:
            stream.write(updated)
            stream.flush()
            os.fsync(stream.fileno())
        os.chmod(candidate, mode)
        checked = _command(["/bin/sh", "-n", candidate], timeout=2.0)
        if checked is None or checked.returncode != 0:
            return "XSESSION_SKIPPED"
        # Refuse to overwrite a file that changed while the candidate was prepared.
        with open(path, "rb") as stream:
            if stream.read(_XSESSION_LIMIT + 1) != original:
                return "XSESSION_SKIPPED"
        os.replace(candidate, path)
        candidate = None
        replaced = True
        return "XSESSION_FIXED"
    except OSError:
        return "XSESSION_SKIPPED"
    finally:
        if candidate is not None:
            try:
                os.unlink(candidate)
            except OSError:
                pass
        if backup_fd is not None:
            os.close(backup_fd)
        if backup is not None and not replaced:
            try:
                os.unlink(backup)
            except OSError:
                pass


def _session_props(sid, env):
    result = _command(["loginctl", "show-session", str(sid), "--property=User",
                       "--property=Type", "--property=Class", "--property=Active",
                       "--property=State", "--property=LockedHint", "--property=Name"], env=env)
    if result is None or result.returncode != 0:
        return {}
    props = {}
    for raw in result.stdout.decode("utf-8", "replace").splitlines():
        if "=" in raw:
            key, value = raw.split("=", 1)
            props[key] = value
    return props


def _show_prop(sid, name, env):
    result = _command(["loginctl", "show-session", str(sid), "--property=" + name], env=env)
    if result is None or result.returncode != 0:
        return ""
    text = result.stdout.decode("utf-8", "replace").strip()
    return text.split("=", 1)[1] if "=" in text else ""


def _graphical_session(uid, env):
    result = _command(["loginctl", "list-sessions", "--no-legend"], env=env)
    if result is None or result.returncode != 0:
        return None, {}
    for raw in result.stdout.decode("utf-8", "replace").splitlines():
        parts = raw.split()
        if not parts or not parts[0].isdigit():
            continue
        props = _session_props(parts[0], env)
        if (props.get("User") == str(uid) and props.get("Class") == "user"
                and props.get("Type") in ("x11", "wayland")
                and props.get("Active") == "yes" and props.get("State") == "active"):
            return parts[0], props
    return None, {}


def _screen_saver_active(env):
    result = _command(["gdbus", "call", "--session", "--dest", "org.gnome.ScreenSaver",
                       "--object-path", "/org/gnome/ScreenSaver", "--method",
                       "org.gnome.ScreenSaver.GetActive"], env=env, timeout=2.5)
    if result is None or result.returncode != 0:
        return None
    text = result.stdout.decode("utf-8", "replace").strip()
    if "(true" in text:
        return True
    if "(false" in text:
        return False
    return None


def _locked(sid, env):
    return (_show_prop(sid, "LockedHint", env) == "yes"
            or _screen_saver_active(env) is True)


def _x11_environment(uid):
    # Read the live Xorg/GNOME environment from our own gnome-shell process.
    try:
        entries = os.listdir("/proc")
    except OSError:
        return None
    for entry in entries:
        if not entry.isdigit():
            continue
        try:
            if os.stat("/proc/" + entry).st_uid != uid:
                continue
            with open("/proc/" + entry + "/comm", "rb") as stream:
                if stream.read().strip() != b"gnome-shell":
                    continue
            with open("/proc/" + entry + "/environ", "rb") as stream:
                values = {}
                for item in stream.read().split(b"\0"):
                    if b"=" in item:
                        key, value = item.split(b"=", 1)
                        values[key.decode("utf-8", "replace")] = value.decode("utf-8", "replace")
            if values.get("DISPLAY") and not values.get("WAYLAND_DISPLAY"):
                return values
        except OSError:
            continue
    return None


# US layout keysyms used by the Jetson/Ubuntu console. Shift is explicit for the
# upper character so typing works regardless of the active Caps Lock state.
_PUNCTUATION = {
    "!": ("1", True), "@": ("2", True), "#": ("3", True), "$": ("4", True),
    "%": ("5", True), "^": ("6", True), "&": ("7", True), "*": ("8", True),
    "(": ("9", True), ")": ("0", True), "-": ("minus", False), "_": ("minus", True),
    "=": ("equal", False), "+": ("equal", True), "[": ("bracketleft", False),
    "{": ("bracketleft", True), "]": ("bracketright", False), "}": ("bracketright", True),
    "\\": ("backslash", False), "|": ("backslash", True), ";": ("semicolon", False),
    ":": ("semicolon", True), "'": ("apostrophe", False), '"': ("apostrophe", True),
    ",": ("comma", False), "<": ("comma", True), ".": ("period", False),
    ">": ("period", True), "/": ("slash", False), "?": ("slash", True),
    "`": ("grave", False), "~": ("grave", True), " ": ("space", False),
}


def _key_spec(char):
    if "a" <= char <= "z" or "0" <= char <= "9":
        return char, False
    if "A" <= char <= "Z":
        return char.lower(), True
    return _PUNCTUATION.get(char)


def _type_password(password, xenv):
    display = xenv["DISPLAY"]
    xauthority = xenv.get("XAUTHORITY") or ""
    os.environ["DISPLAY"] = display
    if xauthority:
        os.environ["XAUTHORITY"] = xauthority
    try:
        x11 = ctypes.CDLL("libX11.so.6")
        xtst = ctypes.CDLL("libXtst.so.6")
    except OSError:
        return "LOCKED_DISPLAY_UNAVAILABLE"
    x11.XOpenDisplay.argtypes = [ctypes.c_char_p]
    x11.XOpenDisplay.restype = ctypes.c_void_p
    x11.XCloseDisplay.argtypes = [ctypes.c_void_p]
    x11.XStringToKeysym.argtypes = [ctypes.c_char_p]
    x11.XStringToKeysym.restype = ctypes.c_ulong
    x11.XKeysymToKeycode.argtypes = [ctypes.c_void_p, ctypes.c_ulong]
    x11.XKeysymToKeycode.restype = ctypes.c_uint
    x11.XFlush.argtypes = [ctypes.c_void_p]
    xtst.XTestFakeKeyEvent.argtypes = [ctypes.c_void_p, ctypes.c_uint, ctypes.c_int, ctypes.c_ulong]
    xtst.XTestFakeKeyEvent.restype = ctypes.c_int
    display_handle = x11.XOpenDisplay(None)
    if not display_handle:
        return "LOCKED_DISPLAY_UNAVAILABLE"

    def keycode(name):
        return x11.XKeysymToKeycode(display_handle, x11.XStringToKeysym(name.encode("ascii")))

    def event(code, pressed):
        xtst.XTestFakeKeyEvent(display_handle, code, 1 if pressed else 0, 0)

    def tap(name, shift=False):
        shift_code = keycode("Shift_L")
        code = keycode(name)
        if not code:
            raise ValueError("unknown keysym")
        if shift:
            event(shift_code, True)
        event(code, True)
        event(code, False)
        if shift:
            event(shift_code, False)
        x11.XFlush(display_handle)

    try:
        # First wake a blanked/shielded screen with a harmless modifier tap.
        event(keycode("Shift_L"), True)
        event(keycode("Shift_L"), False)
        x11.XFlush(display_handle)
        time.sleep(0.8)
        for char in password:
            spec = _key_spec(char)
            if spec is None or not keycode(spec[0]):
                return "LOCKED_UNSUPPORTED_KEY"
            tap(spec[0], spec[1])
            time.sleep(0.045)
        tap("Return")
        return "TYPED"
    finally:
        x11.XCloseDisplay(display_handle)


def main():
    raw = sys.stdin.buffer.readline()
    password = raw.rstrip(b"\r\n").decode("utf-8", "surrogateescape")
    uid = os.getuid()
    runtime = "/run/user/" + str(uid)
    env = dict(os.environ)
    env["XDG_RUNTIME_DIR"] = runtime
    env["DBUS_SESSION_BUS_ADDRESS"] = "unix:path=" + runtime + "/bus"
    sid, props = _graphical_session(uid, env)
    if not sid:
        return "NO_GRAPHICAL_SESSION"
    if not _locked(sid, env):
        return "ALREADY_UNLOCKED"
    if props.get("Type") != "x11":
        return "LOCKED_UNSUPPORTED"
    if not password:
        return "LOCKED_NO_PASSWORD"
    xenv = _x11_environment(uid)
    if xenv is None:
        return "LOCKED_DISPLAY_UNAVAILABLE"
    typed = _type_password(password, xenv)
    if typed != "TYPED":
        return typed
    for _ in range(12):
        time.sleep(0.3)
        if not _locked(sid, env):
            return "UNLOCKED"
    return "LOCKED_UNLOCK_FAILED"


if __name__ == "__main__":
    try:
        print(_ensure_xsession_compat())
    except Exception:
        print("XSESSION_SKIPPED")
    try:
        print(main())
    except Exception:
        print("ERROR")
"""
