using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace RemoteHelper;

/// <summary>
/// 内置 RK / Weston VNC 远程桌面窗口。页面资源由本进程通过虚拟 HTTPS 源直接应答，
/// VNC 字节经 WebMessage 桥接与 adb forward 的 TCP 连接收发；不监听任何本机端口。
/// 窗口关闭即释放对应桥接连接与 adb forward。
/// </summary>
internal sealed class VncViewerForm : Form
{
    /// <summary>预览页的虚拟源：域名不解析、不联网，只用于限定窗口可加载并应答的页面来源。</summary>
    internal const string VirtualHost = "vnc.remote-helper.local";

    private readonly AdbVncSession _session;
    private readonly CoreWebView2Environment _environment;
    private readonly Action<string> _log;
    private readonly WebView2 _webView;
    private VncBridge? _bridge;
    private string _activeBridgeId = "";
    private bool _closed;

    public VncViewerForm(AdbVncSession session, CoreWebView2Environment environment, Action<string> log)
    {
        _session = session;
        _environment = environment;
        _log = log;
        using (var iconBytes = new MemoryStream(EmbeddedAssets.ReadApplicationIcon(), writable: false))
        using (var source = new Icon(iconBytes))
            Icon = (Icon)source.Clone();
        Text = "Remote Helper · RK 远程桌面 · " + session.Alias;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Color.FromArgb(10, 14, 19);
        MinimumSize = new Size(720, 520);
        Size = new Size(1200, 790);
        WindowCorners.Apply(this, 24);
        _webView = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(10, 14, 19) };
        Controls.Add(_webView);
        Shown += async (_, _) => await InitializeAsync();
        FormClosing += (_, _) => _closed = true;
        FormClosed += (_, _) =>
        {
            _closed = true;
            VncBridge? bridge = _bridge;
            _bridge = null;
            try { _webView.Dispose(); } catch { /* already disposed */ }
            if (bridge is not null) _ = bridge.DisposeAsync();
            _session.Dispose();
            _log("VNC WINDOW closed serial=" + _session.Serial);
        };
    }

    /// <summary>可从任意线程请求关闭；供 AdbVncConnector.CloseAll 与主窗口退出时调用。</summary>
    public void RequestClose()
    {
        try
        {
            if (_closed || IsDisposed || Disposing) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(RequestClose));
                return;
            }
            Close();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // Window handle already gone.
        }
    }

    private static bool IsAllowed(string uri)
    {
        return Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed) &&
               string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(parsed.Host, VirtualHost, StringComparison.OrdinalIgnoreCase);
    }

    private async Task InitializeAsync()
    {
        try
        {
            if (!EmbeddedAssets.HasVnc) throw new InvalidOperationException("程序内嵌的 VNC 远程桌面资源不完整，请重新下载完整的 RemoteHelper.exe。");
            await _webView.EnsureCoreWebView2Async(_environment);
            if (_closed || IsDisposed) return;
            CoreWebView2 core = _webView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = string.Equals(Environment.GetEnvironmentVariable("REMOTE_HELPER_DEVTOOLS"), "1", StringComparison.Ordinal);
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsWebMessageEnabled = true;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.IsPinchZoomEnabled = false;
            core.Settings.IsSwipeNavigationEnabled = false;
            core.NewWindowRequested += (_, e) => { e.Handled = true; };
            core.PermissionRequested += (_, e) => { e.State = CoreWebView2PermissionState.Deny; };
            core.ContextMenuRequested += (_, e) => { e.Handled = true; };
            core.NavigationStarting += (_, e) =>
            {
                if (!IsAllowed(e.Uri)) e.Cancel = true;
            };
            core.FrameNavigationStarting += (_, e) =>
            {
                if (!IsAllowed(e.Uri)) e.Cancel = true;
            };
            core.AddWebResourceRequestedFilter(
                "https://" + VirtualHost + "/*",
                CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += OnWebResourceRequested;
            core.WebMessageReceived += OnWebMessageReceived;
            core.NavigationCompleted += (_, e) =>
            {
                if (e.IsSuccess)
                {
                    _log("VNC WINDOW ready serial=" + _session.Serial);
                    return;
                }
                _log("VNC NAVIGATION FAILED serial=" + _session.Serial + " status=" + e.WebErrorStatus);
                if (_closed || IsDisposed) return;
                MessageBox.Show(this, "内置 VNC 远程桌面页面加载失败（" + e.WebErrorStatus + "）。\r\n请关闭此窗口后重试连接。", "Remote Helper", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                RequestClose();
            };
            core.Navigate(_session.ViewerUrl);
        }
        catch (Exception ex) when (ex is WebView2RuntimeNotFoundException or COMException or InvalidOperationException or ObjectDisposedException)
        {
            _log("VNC WINDOW init failed: " + ex.GetType().Name + ": " + ex.Message);
            if (_closed || IsDisposed) return;
            MessageBox.Show(this, "无法启动内置 VNC 远程桌面窗口。\r\n\r\n" + ex.Message, "Remote Helper", MessageBoxButtons.OK, MessageBoxIcon.Error);
            RequestClose();
        }
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        CoreWebView2Environment? environment = _environment;
        if (environment is null || _closed) return;
        try
        {
            var uri = new Uri(e.Request.Uri);
            if (!IsAllowed(uri.AbsoluteUri)) return;
            string method = e.Request.Method.ToUpperInvariant();
            if (method != "GET")
            {
                Respond(e, environment, Array.Empty<byte>(), 405, "Method Not Allowed", "Allow: GET\r\nContent-Type: text/plain; charset=utf-8\r\n");
                return;
            }
            if (!EmbeddedAssets.TryGetVnc(uri.AbsolutePath, out byte[] payload, out string contentType))
            {
                _log("VNC RESOURCE missing path=" + uri.AbsolutePath);
                Respond(e, environment, Encoding.UTF8.GetBytes("Not Found"), 404, "Not Found", "Content-Type: text/plain; charset=utf-8\r\n");
                return;
            }
            Respond(e, environment, payload, 200, "OK", "Content-Type: " + contentType + "\r\n");
        }
        catch (Exception ex) when (ex is UriFormatException or COMException or ObjectDisposedException or InvalidOperationException or ArgumentException)
        {
            _log("VNC RESOURCE error: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static void Respond(CoreWebView2WebResourceRequestedEventArgs e, CoreWebView2Environment environment, byte[] payload, int status, string reason, string typeHeaders)
    {
        var stream = new MemoryStream(payload, writable: false);
        string headers = "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nX-Frame-Options: DENY\r\n" + typeHeaders;
        e.Response = environment.CreateWebResourceResponse(stream, status, reason, headers);
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(e.WebMessageAsJson);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            string type = ReadString(root, "t");
            string id = ReadString(root, "id");
            if (type == "open")
            {
                if (id.Length == 0 || id.Length > 64) return;
                StartBridge(id);
                return;
            }
            VncBridge? bridge = _bridge;
            if (bridge is null || id.Length == 0 || !string.Equals(id, _activeBridgeId, StringComparison.Ordinal)) return;
            if (type == "data")
            {
                string payload = ReadString(root, "d");
                if (payload.Length == 0 || payload.Length > 4 * 1024 * 1024)
                {
                    _log("VNC bridge rejected client data of invalid size");
                    return;
                }
                byte[] bytes;
                try { bytes = Convert.FromBase64String(payload); }
                catch (FormatException)
                {
                    _log("VNC bridge rejected malformed client data");
                    return;
                }
                if (!bridge.Send(bytes)) _log("VNC bridge dropped client data: connection is not open");
            }
            else if (type == "close")
            {
                _ = bridge.DisposeAsync();
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ObjectDisposedException or COMException)
        {
            _log("VNC bridge message error: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static string ReadString(JsonElement root, string name)
    {
        return root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private void StartBridge(string id)
    {
        if (_bridge is not null)
        {
            VncBridge previous = _bridge;
            _bridge = null;
            _ = previous.DisposeAsync();
        }
        _activeBridgeId = id;
        var bridge = new VncBridge(_session.LocalPort, _log);
        bridge.Opened = () => Dispatch(() =>
        {
            if (!ReferenceEquals(_bridge, bridge)) return;
            Post(new { t = "open", id });
        });
        bridge.DataReceived = chunk => Dispatch(() =>
        {
            if (!ReferenceEquals(_bridge, bridge)) return;
            Post(new { t = "data", id, d = Convert.ToBase64String(chunk) });
        });
        bridge.ErrorOccurred = message => Dispatch(() =>
        {
            if (!ReferenceEquals(_bridge, bridge)) return;
            Post(new { t = "error", id, message });
        });
        bridge.Closed = (clean, reason) => Dispatch(() =>
        {
            if (!ReferenceEquals(_bridge, bridge)) return;
            _bridge = null;
            _log($"VNC bridge closed serial={_session.Serial} clean={clean.ToString().ToLowerInvariant()}");
            Post(new { t = "close", id, clean, reason });
        });
        _bridge = bridge;
        _log($"VNC bridge connecting serial={_session.Serial} localPort={_session.LocalPort}");
        bridge.Start();
    }

    private void Dispatch(Action action)
    {
        if (_closed || IsDisposed || Disposing) return;
        try
        {
            if (InvokeRequired) BeginInvoke(action);
            else action();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // Window handle already gone.
        }
    }

    private void Post(object payload)
    {
        if (_closed || IsDisposed || Disposing) return;
        try
        {
            CoreWebView2? core = _webView.CoreWebView2;
            if (core is null) return;
            core.PostWebMessageAsJson(JsonSerializer.Serialize(payload));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or COMException)
        {
            _log("VNC bridge post failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }
}
