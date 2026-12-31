"""GTK3 + WebKit2GTK desktop shell (no HTTP listener, no browser tab)."""

from __future__ import annotations

import concurrent.futures
import json
import os
import sys
import threading
import traceback
import urllib.parse
from pathlib import Path

import gi

gi.require_version("Gtk", "3.0")
gi.require_version("Gdk", "3.0")
_webview_namespace = "4.0"
if os.environ.get("REMOTE_HELPER_WEBKIT") == "4.1":
    _webview_namespace = "4.1"
try:
    gi.require_version("WebKit2", _webview_namespace)
    from gi.repository import WebKit2
except (ValueError, ImportError):
    gi.require_version("WebKit2", "4.1")
    from gi.repository import WebKit2

from gi.repository import Gdk, GLib, Gtk

from . import __version__
from .backend import ApiResponse, Backend
from .provisioner import SshProvisioner

API_BASE = "https://api.remote-helper.local"


def find_ui_dir() -> Path:
    candidates = []
    if os.environ.get("REMOTE_HELPER_UI_DIR"):
        candidates.append(Path(os.environ["REMOTE_HELPER_UI_DIR"]))
    package_root = Path(__file__).resolve().parent.parent
    candidates.extend([package_root / "app" / "ui", package_root.parent / "app" / "ui"])
    if getattr(sys, "_MEIPASS", None):
        candidates.insert(0, Path(sys._MEIPASS) / "app" / "ui")
    for candidate in candidates:
        if (candidate / "index.html").is_file() and (candidate / "app.js").is_file():
            return candidate.resolve()
    raise RuntimeError("找不到 Remote Helper 的界面资源（app/ui）。")


def find_ssh_dir(ui_dir: Path | None = None) -> Path:
    """Locate the shared xterm/SFTP assets bundled beside the main UI."""
    ui_dir = ui_dir or find_ui_dir()
    candidate = ui_dir.parent / "ssh"
    if (candidate / "index.html").is_file() and (candidate / "workspace.js").is_file():
        return candidate.resolve()
    if os.environ.get("REMOTE_HELPER_SSH_DIR"):
        candidate = Path(os.environ["REMOTE_HELPER_SSH_DIR"])
        if (candidate / "index.html").is_file():
            return candidate.resolve()
    raise RuntimeError("找不到 SSH 工作台资源（app/ssh）。")


def bridge_source() -> str:
    """JavaScript fetch shim.  Replies only arrive through __rhNativeResolve."""
    return r"""
(function () {
  'use strict';
  const base = 'https://api.remote-helper.local';
  const handler = window.webkit.messageHandlers.remoteHelper;
  const pending = new Map();
  let sequence = 0;
  window.__rhNativeResolve = function (id, status, body) {
    const item = pending.get(id);
    if (!item) return;
    pending.delete(id);
    if (!status) { item.reject(new TypeError('Native bridge request failed')); return; }
    item.resolve(new Response(body, { status: status, headers: { 'Content-Type': 'application/json' } }));
  };
  const nativeFetch = function (input, init) {
    const options = init || {};
    let url;
    try { url = new URL(typeof input === 'string' ? input : input.url, location.href); } catch (e) { return Promise.reject(new TypeError('Invalid URL')); }
    if (url.origin !== base || !url.pathname.startsWith('/api/')) return Promise.reject(new TypeError('Blocked non-application URL'));
    return new Promise(function (resolve, reject) {
      const id = ++sequence;
      pending.set(id, { resolve: resolve, reject: reject });
      const headers = {};
      try {
        if (options.headers instanceof Headers) options.headers.forEach(function (value, key) { headers[key] = value; });
        else if (Array.isArray(options.headers)) options.headers.forEach(function (pair) { headers[String(pair[0]).toLowerCase()] = String(pair[1]); });
        else if (options.headers) Object.keys(options.headers).forEach(function (key) { headers[key.toLowerCase()] = String(options.headers[key]); });
        if (options.signal && options.signal.aborted) { pending.delete(id); reject(new DOMException('Aborted', 'AbortError')); return; }
        if (options.signal) options.signal.addEventListener('abort', function () {
          if (!pending.has(id)) return;
          pending.delete(id);
          reject(new DOMException('Aborted', 'AbortError'));
        }, { once: true });
        handler.postMessage(JSON.stringify({ id: id, method: String(options.method || 'GET').toUpperCase(), path: url.pathname + url.search, headers: headers, body: options.body === undefined ? null : String(options.body) }));
      } catch (e) {
        pending.delete(id);
        reject(new TypeError('Native bridge unavailable'));
      }
    });
  };
  const originalFetch = window.fetch ? window.fetch.bind(window) : null;
  window.fetch = function (input, init) {
    try {
      const raw = typeof input === 'string' ? input : input.url;
      if (new URL(raw, location.href).origin === base) return nativeFetch(input, init);
    } catch (e) { /* fall through to the regular fetch */ }
    if (originalFetch) return originalFetch(input, init);
    return Promise.reject(new TypeError('Fetch unavailable'));
  };
})();
"""


def initial_window_size(workarea: Gdk.Rectangle) -> tuple[int, int]:
    # Same contract as the Windows WindowSizing helper: exactly 2/3 of the
    # primary display in each axis; only the minimum shrinks on tiny screens.
    if workarea.width <= 0 or workarea.height <= 0:
        raise ValueError("display work area must be positive")
    return max(1, workarea.width * 2 // 3), max(1, workarea.height * 2 // 3)


def minimum_window_size(width: int, height: int) -> tuple[int, int]:
    return min(720, width), min(520, height)


class DesktopApp:
    def __init__(self, backend: Backend | None = None):
        self.ui_dir = find_ui_dir()
        self.backend: Backend | None = backend
        self.token = ""
        self.pool = concurrent.futures.ThreadPoolExecutor(max_workers=4, thread_name_prefix="rh-api")
        self.window: Gtk.Window | None = None
        self.webview: WebKit2.WebView | None = None
        self._vnc_windows: dict[Gtk.Window, dict[str, object]] = {}
        self._ssh_windows: dict[Gtk.Window, dict[str, object]] = {}
        self._closed = False
        self._startup_error: str | None = None
        try:
            self.backend = backend or Backend(provisioner=SshProvisioner)
            self.backend.log("WINDOW_OPEN")
            self.backend.ssh_opener = self._open_ssh_workspace
            connector = getattr(self.backend, "adb_vnc", None)
            if connector is not None:
                connector.opener = self._open_vnc_viewer
        except Exception as exc:
            self._startup_error = "无法初始化本机连接存储：" + str(exc)
            traceback.print_exc()

    def run(self, argv: list[str] | None = None) -> int:
        Gtk.init(argv or sys.argv)
        self._build_window()
        Gtk.main()
        if self._closed:
            return 0
        return 1 if self._startup_error else 0

    def _build_window(self) -> None:
        window = Gtk.Window(title="Remote Helper")
        window.set_role("remote-helper")
        window.set_icon_name("remote-helper")
        window.set_default_size(1080, 720)
        window.set_size_request(720, 520)
        window.connect("delete-event", self._on_delete)
        window.connect("destroy", self._on_destroy)
        self.window = window
        display = Gdk.Display.get_default()
        if display is not None:
            monitor = display.get_primary_monitor() or display.get_monitor(0)
            if monitor is not None:
                work = monitor.get_workarea()
                width, height = initial_window_size(work)
                minimum_w, minimum_h = minimum_window_size(width, height)
                window.set_default_size(width, height)
                window.set_size_request(minimum_w, minimum_h)
                window.move(work.x + (work.width - width) // 2, work.y + (work.height - height) // 2)
        manager = WebKit2.UserContentManager()
        manager.register_script_message_handler("remoteHelper")
        manager.connect("script-message-received::remoteHelper", self._on_message)
        manager.add_script(WebKit2.UserScript.new(
            bridge_source(), WebKit2.UserContentInjectedFrames.TOP_FRAME,
            WebKit2.UserScriptInjectionTime.START, None, None,
        ))
        view = WebKit2.WebView.new_with_user_content_manager(manager)
        self.webview = view
        settings = view.get_settings()
        settings.set_enable_javascript(True)
        settings.set_enable_developer_extras(False)
        for name, value in (("set_enable_back_forward_navigation_gestures", False), ("set_enable_media", False), ("set_enable_webgl", False), ("set_allow_file_access_from_file_urls", True)):
            setter = getattr(settings, name, None)
            if setter:
                try:
                    setter(value)
                except Exception:
                    pass
        view.connect("decide-policy", self._on_policy)
        window.add(view)
        window.show_all()
        if self._startup_error:
            view.load_html(self._error_page(self._startup_error), "file:///")
            return
        self.token = __import__("secrets").token_urlsafe(32)
        self.backend.set_token(self.token)
        self.backend.log("WINDOW_SIZE %dx%d" % window.get_size())
        index_url = self.ui_dir.joinpath("index.html").as_uri() + "#token=" + urllib.parse.quote(self.token, safe="")
        view.load_uri(index_url)

    @staticmethod
    def _error_page(message: str) -> str:
        from html import escape
        return ("<!doctype html><meta charset='utf-8'><style>html{font-family:system-ui,sans-serif;background:#eef2ef;color:#1b2823}"
                "body{display:grid;place-items:center;height:100vh;margin:0}.box{max-width:560px;background:white;padding:36px;border-radius:20px;box-shadow:0 18px 60px #1b282322}"
                "h1{font-size:22px}p{line-height:1.7;color:#52615a}code{color:#2456f0}</style><div class='box'><h1>Remote Helper 无法启动</h1><p>"
                + escape(message) + "</p><p>请检查数据目录权限，或查看 <code>~/.local/share/remote-helper/logs/host.log</code>。</p></div>")

    def _on_policy(self, view, decision, decision_type) -> bool:
        try:
            if decision_type == WebKit2.PolicyDecisionType.NAVIGATION_ACTION:
                uri = decision.get_navigation_action().get_request().get_uri()
                parsed = urllib.parse.urlsplit(uri)
                if parsed.scheme != "file" or not Path(urllib.parse.unquote(parsed.path)).resolve().is_relative_to(self.ui_dir):
                    decision.ignore()
                    return True
            if decision_type == WebKit2.PolicyDecisionType.NEW_WINDOW_ACTION:
                decision.ignore()
                return True
        except Exception:
            try:
                decision.ignore()
            except Exception:
                pass
            return True
        return False

    def _on_message(self, manager, js_result) -> None:
        try:
            value = js_result.get_js_value() if hasattr(js_result, "get_js_value") else js_result
            raw = value.to_string()
            if len(raw) > 1200000:
                raise ValueError("message too large")
            # to_string() may return an already-decoded Python string.
            message = json.loads(raw) if isinstance(raw, str) else json.loads(raw.to_string())
            request_id = message["id"]
            if isinstance(request_id, bool) or not isinstance(request_id, int) or request_id <= 0:
                return
            method = message.get("method", "")
            path = message.get("path", "")
            headers = message.get("headers") or {}
            body = message.get("body")
            if not isinstance(method, str) or not isinstance(path, str) or not path.startswith("/api/") or "://" in path or "\r" in path or "\n" in path:
                self._reply_soon(request_id, 0, "")
                return
            if not isinstance(headers, dict) or not isinstance(body, (str, type(None))):
                self._reply_soon(request_id, 0, "")
                return
            token = next((v for k, v in headers.items() if k.lower() == "x-remote-helper-token"), None)
            if not isinstance(token, str):
                token = None
            if self.backend is None:
                self._reply_soon(request_id, 503, '{"ok":false,"error":{"code":"CREDENTIAL_UNAVAILABLE","message":"后台未初始化"}}')
                return
            future = self.pool.submit(self.backend.handle, method, path, token, body)
            future.add_done_callback(lambda done, rid=request_id: self._deliver(rid, done))
        except Exception:
            traceback.print_exc()

    def _deliver(self, request_id: int, future: concurrent.futures.Future) -> None:
        try:
            response: ApiResponse = future.result()
            GLib.idle_add(self._reply, request_id, response.status, response.body, response.shutdown)
        except Exception:
            GLib.idle_add(self._reply, request_id, 500, '{"ok":false,"error":{"code":"INTERNAL_ERROR","message":"后台内部错误"}}', False)

    def _reply_soon(self, request_id: int, status: int, body: str) -> None:
        GLib.idle_add(self._reply, request_id, status, body, False)

    def _reply(self, request_id: int, status: int, body: str, shutdown: bool = False) -> bool:
        if self._closed or self.webview is None:
            return False
        script = "window.__rhNativeResolve(%d,%d,%s);" % (request_id, int(status), json.dumps(body, ensure_ascii=True))
        try:
            # Stable in WebKit2GTK 4.0 (Ubuntu 22.04) and still present in 4.1.
            # run_javascript avoids API-dependent callback signatures here.
            self.webview.run_javascript(script, None, None, None)
        except Exception:
            traceback.print_exc()
        if shutdown:
            GLib.timeout_add(180, self._close_after_shutdown)
        return False

    def _close_after_shutdown(self) -> bool:
        if not self._closed and self.window is not None:
            self.window.close()
        return False

    def _open_vnc_viewer(self, session) -> None:
        """Create the embedded VNC window on the GTK thread and wait for the result.

        Called by the backend worker while handling a connect request.  GTK work is
        marshalled with GLib.idle_add; failures propagate to the backend response.
        """
        done = threading.Event()
        result: dict[str, BaseException] = {}

        def create() -> bool:
            window = None
            try:
                if self._closed or self.window is None:
                    raise RuntimeError("主窗口已关闭，无法打开内置 VNC 远程桌面。")
                window = Gtk.Window(title="Remote Helper · RK 远程桌面 · " + session.alias)
                window.set_role("remote-helper-vnc")
                window.set_icon_name("remote-helper")
                window.set_default_size(1200, 790)
                window.set_size_request(640, 420)
                window.set_transient_for(self.window)
                window.set_destroy_with_parent(True)
                window.set_position(Gtk.WindowPosition.CENTER_ON_PARENT)
                view = WebKit2.WebView()
                settings = view.get_settings()
                settings.set_enable_javascript(True)
                settings.set_enable_developer_extras(os.environ.get("REMOTE_HELPER_DEVTOOLS") == "1")
                for name, value in (("set_enable_media", False), ("set_enable_webgl", False),
                                    ("set_allow_file_access_from_file_urls", False)):
                    setter = getattr(settings, name, None)
                    if setter:
                        try:
                            setter(value)
                        except Exception:
                            pass
                parsed = urllib.parse.urlsplit(session.viewer_url)
                origin = f"{parsed.scheme}://{parsed.netloc}"

                def on_vnc_policy(_view, decision, decision_type, expected_origin=origin) -> bool:
                    try:
                        if decision_type == WebKit2.PolicyDecisionType.NAVIGATION_ACTION:
                            uri = decision.get_navigation_action().get_request().get_uri()
                            if uri != "about:blank" and not uri.startswith(expected_origin + "/"):
                                decision.ignore()
                                return True
                        elif decision_type == WebKit2.PolicyDecisionType.NEW_WINDOW_ACTION:
                            decision.ignore()
                            return True
                    except Exception:
                        try:
                            decision.ignore()
                        except Exception:
                            pass
                        return True
                    return False

                view.connect("decide-policy", on_vnc_policy)
                window.add(view)
                self._vnc_windows[window] = {"session": session, "view": view}
                state = {"closed": False}

                def request_close(win=window, closed=state):
                    if closed["closed"]:
                        return False
                    closed["closed"] = True
                    try:
                        if not self._closed and win is not None:
                            win.close()
                    except Exception:
                        pass
                    return False

                session.close_viewer = request_close

                def on_destroy(win) -> None:
                    state["closed"] = True
                    entry = self._vnc_windows.pop(win, None)
                    if entry is None:
                        return
                    if self.backend is not None:
                        self.backend.log("VNC WINDOW_CLOSE serial=" + session.serial)
                    try:
                        session.dispose()
                    except Exception:
                        traceback.print_exc()

                window.connect("destroy", on_destroy)
                window.show_all()
                view.load_uri(session.viewer_url)
                if self.backend is not None:
                    width, height = window.get_size()
                    self.backend.log("VNC WINDOW_OPEN serial=%s size=%dx%d" % (session.serial, width, height))
            except BaseException as exc:
                result["error"] = exc
                if window is not None:
                    self._vnc_windows.pop(window, None)
                    try:
                        window.destroy()
                    except Exception:
                        pass
            finally:
                done.set()
            return False

        GLib.idle_add(create)
        if not done.wait(12.0):
            raise RuntimeError("打开内置 VNC 远程桌面窗口超时。")
        if "error" in result:
            raise RuntimeError("打开内置 VNC 远程桌面窗口失败：" + str(result["error"])) from result["error"]

    def _open_ssh_workspace(self, record: dict, password: str, private_key: str = "", key_passphrase: str = "",
                            jumps: list[dict] | None = None, forwards: list[dict] | None = None) -> None:
        """Create an independent terminal/SFTP window on the GTK thread."""
        from .ssh_workspace import PythonSshWorkspace, SshEventRelay, SshKeyStore

        done = threading.Event()
        result: dict[str, BaseException] = {}

        def create() -> bool:
            window = None
            try:
                if self._closed or self.window is None:
                    raise RuntimeError("主窗口已关闭，无法打开 SSH 工作台。")
                ssh_dir = find_ssh_dir(self.ui_dir)
                manager = WebKit2.UserContentManager()
                holder: dict[str, object] = {}
                manager.register_script_message_handler("remoteHelperSsh")

                def on_message(_manager, js_result) -> None:
                    entry = holder.get("entry")
                    if isinstance(entry, dict):
                        self._on_ssh_message(js_result, entry)

                manager.connect("script-message-received::remoteHelperSsh", on_message)
                post_source = (
                    "(function(){'use strict';window.__rhSshPost=function(raw){"
                    "window.webkit.messageHandlers.remoteHelperSsh.postMessage(String(raw));};})();"
                )
                manager.add_script(WebKit2.UserScript.new(
                    post_source, WebKit2.UserContentInjectedFrames.TOP_FRAME,
                    WebKit2.UserScriptInjectionTime.START, None, None,
                ))
                view = WebKit2.WebView.new_with_user_content_manager(manager)
                settings = view.get_settings()
                settings.set_enable_javascript(True)
                settings.set_enable_developer_extras(os.environ.get("REMOTE_HELPER_DEVTOOLS") == "1")
                for name, value in (("set_enable_media", False), ("set_enable_webgl", False),
                                    ("set_allow_file_access_from_file_urls", False),
                                    ("set_enable_back_forward_navigation_gestures", False)):
                    setter = getattr(settings, name, None)
                    if setter:
                        try:
                            setter(value)
                        except Exception:
                            pass
                window = Gtk.Window(title="Remote Helper · SSH 工作台 · " + str(record.get("alias") or record.get("host")))
                window.set_role("remote-helper-ssh")
                window.set_icon_name("remote-helper")
                window.set_default_size(1240, 810)
                window.set_size_request(720, 480)
                window.set_transient_for(self.window)
                window.set_destroy_with_parent(True)
                window.set_position(Gtk.WindowPosition.CENTER_ON_PARENT)
                window.add(view)
                relay = SshEventRelay()
                entry: dict[str, object] = {"window": window, "view": view, "session": None, "closed": False, "relay": relay}
                holder["entry"] = entry
                self._ssh_windows[window] = entry
                backend = self.backend

                def on_load_changed(webview, load_event) -> None:
                    if webview is not view or load_event != WebKit2.LoadEvent.FINISHED:
                        return
                    if entry.get("closed"):
                        return
                    # A fast localhost/LAN SSH handshake can emit "ready" and
                    # terminal output before the WebKit document has installed
                    # __rhSshReceive. Release only after the scripts have loaded.
                    for queued in relay.loaded():
                        self._ssh_deliver(entry, queued)

                view.connect("load-changed", on_load_changed)

                def log_line(message: str) -> None:
                    if backend is not None:
                        try:
                            backend.log(message)
                        except Exception:
                            pass

                if record.get("kind") == "adb-vnc":
                    from .adb_workspace import PythonAdbWorkspace
                    if backend is None:
                        raise RuntimeError("ADB 后端尚未就绪。")
                    session = PythonAdbWorkspace(
                        str(record["host"]), backend.adb_vnc._resolve_adb(),
                        lambda event: self._ssh_dispatch(entry, event), log_line,
                        pick_upload=self._choose_ssh_upload, pick_download=self._choose_ssh_download,
                    )
                else:
                    session = PythonSshWorkspace(
                        str(record["host"]), str(record.get("username") or ""), password,
                        Path(self.backend.data_dir) if self.backend is not None else Path.home() / ".local" / "share" / "remote-helper",
                        lambda event: self._ssh_dispatch(entry, event), log_line,
                        pick_upload=self._choose_ssh_upload, pick_download=self._choose_ssh_download,
                        pick_folder=self._choose_ssh_folder,
                        key_store=SshKeyStore(self.backend.data_dir) if self.backend is not None else None,
                        private_key=private_key, key_passphrase=key_passphrase,
                        jumps=jumps, forwards=forwards,
                    )
                entry["session"] = session

                def on_destroy(win) -> None:
                    entry["closed"] = True
                    relay.close()
                    self._ssh_windows.pop(win, None)
                    try:
                        session.close()
                    except Exception:
                        traceback.print_exc()

                window.connect("destroy", on_destroy)
                window.show_all()
                view.load_uri((ssh_dir / "index.html").as_uri())
                log_line("SSH WINDOW opened host=%s" % record.get("host"))
                session.start()
            except BaseException as exc:
                result["error"] = exc
                if window is not None:
                    self._ssh_windows.pop(window, None)
                    try:
                        window.destroy()
                    except Exception:
                        pass
            finally:
                done.set()
            return False

        GLib.idle_add(create)
        if not done.wait(15.0):
            raise RuntimeError("打开 SSH 工作台窗口超时。")
        if "error" in result:
            raise RuntimeError("打开 SSH 工作台失败：" + str(result["error"])) from result["error"]

    def _ssh_dispatch(self, entry: dict, event: dict) -> None:
        relay = entry.get("relay")
        if relay is not None:
            relay.deliver(event, lambda item: GLib.idle_add(self._ssh_deliver, entry, item))
        else:
            GLib.idle_add(self._ssh_deliver, entry, event)

    def _ssh_deliver(self, entry: dict, event: dict) -> bool:
        if entry.get("closed") or self._closed:
            return False
        view = entry.get("view")
        if view is None:
            return False
        try:
            payload = json.dumps(event, ensure_ascii=False, separators=(",", ":"))
            script = "window.__rhSshReceive(" + json.dumps(payload, ensure_ascii=True) + ");"
            view.run_javascript(script, None, None, None)
        except Exception:
            pass
        return False

    def _on_ssh_message(self, js_result, entry: dict) -> None:
        try:
            value = js_result.get_js_value() if hasattr(js_result, "get_js_value") else js_result
            raw = value.to_string()
            if len(raw) > 1200000:
                return
            message = json.loads(raw) if isinstance(raw, str) else json.loads(raw.to_string())
            session = entry.get("session")
            if isinstance(message, dict) and session is not None and not entry.get("closed"):
                session.handle(message)
        except Exception:
            traceback.print_exc()

    def _choose_ssh_upload(self) -> list[str]:
        done = threading.Event()
        chosen: list[str] = []

        def pick() -> bool:
            dialog = None
            try:
                dialog = Gtk.FileChooserDialog(title="选择要上传到远端的文件", parent=self.window,
                                               action=Gtk.FileChooserAction.OPEN)
                dialog.add_buttons(Gtk.STOCK_CANCEL, Gtk.ResponseType.CANCEL,
                                   Gtk.STOCK_OPEN, Gtk.ResponseType.ACCEPT)
                dialog.set_select_multiple(True)
                if dialog.run() == Gtk.ResponseType.ACCEPT:
                    chosen.extend(dialog.get_filenames())
            except Exception:
                traceback.print_exc()
            finally:
                if dialog is not None:
                    dialog.destroy()
                done.set()
            return False

        GLib.idle_add(pick)
        done.wait(300.0)
        return chosen

    def _choose_ssh_download(self, default_name: str) -> str | None:
        done = threading.Event()
        chosen: list[str] = []

        def pick() -> bool:
            dialog = None
            try:
                dialog = Gtk.FileChooserDialog(title="选择下载文件的保存位置", parent=self.window,
                                               action=Gtk.FileChooserAction.SAVE)
                dialog.add_buttons(Gtk.STOCK_CANCEL, Gtk.ResponseType.CANCEL,
                                   Gtk.STOCK_SAVE, Gtk.ResponseType.ACCEPT)
                dialog.set_do_overwrite_confirmation(True)
                dialog.set_current_name(default_name)
                if dialog.run() == Gtk.ResponseType.ACCEPT:
                    filename = dialog.get_filename()
                    if filename:
                        chosen.append(filename)
            except Exception:
                traceback.print_exc()
            finally:
                if dialog is not None:
                    dialog.destroy()
                done.set()
            return False

        GLib.idle_add(pick)
        done.wait(300.0)
        return chosen[0] if chosen else None

    def _choose_ssh_folder(self, default_name: str) -> str | None:
        done = threading.Event()
        chosen: list[str] = []

        def pick() -> bool:
            dialog = None
            try:
                dialog = Gtk.FileChooserDialog(
                    title="选择保存文件夹 “%s” 的位置（将在此处创建同名文件夹）" % default_name,
                    parent=self.window, action=Gtk.FileChooserAction.SELECT_FOLDER)
                dialog.add_buttons(Gtk.STOCK_CANCEL, Gtk.ResponseType.CANCEL,
                                   Gtk.STOCK_SAVE, Gtk.ResponseType.ACCEPT)
                dialog.set_create_folders(True)
                dialog.set_current_folder(str(Path.home()))
                if dialog.run() == Gtk.ResponseType.ACCEPT:
                    filename = dialog.get_filename()
                    if filename:
                        chosen.append(filename)
            except Exception:
                traceback.print_exc()
            finally:
                if dialog is not None:
                    dialog.destroy()
                done.set()
            return False

        GLib.idle_add(pick)
        done.wait(300.0)
        return chosen[0] if chosen else None

    def _on_delete(self, *_args) -> bool:
        return False

    def _on_destroy(self, *_args) -> None:
        self._closed = True
        if self.backend is not None:
            self.backend.log("WINDOW_CLOSE")
        for window in list(self._vnc_windows):
            try:
                window.destroy()
            except Exception:
                pass
        self._vnc_windows.clear()
        for window in list(self._ssh_windows):
            try:
                window.destroy()
            except Exception:
                pass
        self._ssh_windows.clear()
        if self.backend is not None:
            connector = getattr(self.backend, "adb_vnc", None)
            close_all = getattr(connector, "close_all", None)
            if close_all:
                try:
                    close_all()
                except Exception:
                    traceback.print_exc()
        self.pool.shutdown(wait=False, cancel_futures=True)
        Gtk.main_quit()


def main(argv: list[str] | None = None) -> int:
    try:
        app = DesktopApp()
    except Exception as exc:
        print("RemoteHelper: " + str(exc), file=sys.stderr)
        return 2
    return app.run(argv)


if __name__ == "__main__":
    raise SystemExit(main())
