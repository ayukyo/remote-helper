using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace RemoteHelper;

/// <summary>
/// 内置 RK / Weston VNC 预览窗口。页面只允许来自本次会话的 127.0.0.1 回环服务；
/// 窗口关闭即释放对应 WebSocket 与 adb forward。
/// </summary>
internal sealed class VncViewerForm : Form
{
    private readonly AdbVncSession _session;
    private readonly CoreWebView2Environment _environment;
    private readonly Action<string> _log;
    private readonly WebView2 _webView;
    private readonly int _loopbackPort;
    private bool _closed;

    public VncViewerForm(AdbVncSession session, CoreWebView2Environment environment, Action<string> log)
    {
        _session = session;
        _environment = environment;
        _log = log;
        _loopbackPort = new Uri(session.ViewerUrl).Port;
        using (var iconBytes = new MemoryStream(EmbeddedAssets.ReadApplicationIcon(), writable: false))
        using (var source = new Icon(iconBytes))
            Icon = (Icon)source.Clone();
        Text = "Remote Helper · RK 预览 · " + session.Alias;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Color.FromArgb(10, 14, 19);
        MinimumSize = new Size(720, 520);
        Size = new Size(1200, 790);
        _webView = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(10, 14, 19) };
        Controls.Add(_webView);
        Shown += async (_, _) => await InitializeAsync();
        FormClosing += (_, _) => _closed = true;
        FormClosed += (_, _) =>
        {
            _closed = true;
            try { _webView.Dispose(); } catch { /* already disposed */ }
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

    private bool IsAllowed(string uri)
    {
        return Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed) &&
               string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
               parsed.Host == "127.0.0.1" && parsed.Port == _loopbackPort;
    }

    private async Task InitializeAsync()
    {
        try
        {
            await _webView.EnsureCoreWebView2Async(_environment);
            if (_closed || IsDisposed) return;
            CoreWebView2 core = _webView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = string.Equals(Environment.GetEnvironmentVariable("REMOTE_HELPER_DEVTOOLS"), "1", StringComparison.Ordinal);
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsWebMessageEnabled = false;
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
            core.NavigationCompleted += (_, e) =>
            {
                if (e.IsSuccess)
                {
                    _log("VNC WINDOW ready serial=" + _session.Serial);
                    return;
                }
                _log("VNC NAVIGATION FAILED serial=" + _session.Serial + " status=" + e.WebErrorStatus);
                if (_closed || IsDisposed) return;
                MessageBox.Show(this, "内置 VNC 预览页面加载失败（" + e.WebErrorStatus + "）。\r\n请关闭此窗口后重试连接。", "Remote Helper", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                RequestClose();
            };
            core.Navigate(_session.ViewerUrl);
        }
        catch (Exception ex) when (ex is WebView2RuntimeNotFoundException or COMException or InvalidOperationException or ObjectDisposedException)
        {
            _log("VNC WINDOW init failed: " + ex.GetType().Name + ": " + ex.Message);
            if (_closed || IsDisposed) return;
            MessageBox.Show(this, "无法启动内置 VNC 预览窗口。\r\n\r\n" + ex.Message, "Remote Helper", MessageBoxButtons.OK, MessageBoxIcon.Error);
            RequestClose();
        }
    }
}
