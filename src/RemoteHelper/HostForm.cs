using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace RemoteHelper;

/// <summary>
/// 原生桌面窗口。页面来自 WebView2 的本地文件夹虚拟映射，独立 API 虚拟源的跨源请求由
/// WebResourceRequested 在进程内应答；全程不打开 TCP 端口，也不依赖系统默认浏览器或本机回环网络。
/// </summary>
public sealed class HostForm : Form
{
    private readonly Backend _backend;
    private readonly string _token;
    private readonly WebView2 _webView;
    private CoreWebView2Environment? _environment;

    public HostForm(Backend backend, string token)
    {
        _backend = backend;
        _token = token;
        Text = "Remote Helper · 远程桌面工作台";
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        // PerMonitorV2 下 WinForms 的 Size 和 Screen.Bounds 都以物理像素计。
        // 用外框 Size（而非 ClientSize）保证窗口整体恰好是主显示屏的 2/3。
        Size initialWindowSize = WindowSizing.ComputeInitialSize(Screen.PrimaryScreen?.Bounds.Size ?? new Size(1920, 1080));
        MinimumSize = WindowSizing.ComputeMinimumSize(initialWindowSize);
        Size = initialWindowSize;
        BackColor = Color.FromArgb(16, 18, 22);
        _webView = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(16, 18, 22) };
        Controls.Add(_webView);
        Shown += async (_, _) =>
        {
            Screen screen = Screen.FromControl(this);
            _backend.Log($"WINDOW screen={screen.Bounds.Width}x{screen.Bounds.Height} window={Width}x{Height} client={ClientSize.Width}x{ClientSize.Height}");
            await InitializeWebViewAsync();
        };
        FormClosed += (_, _) => { try { _webView.Dispose(); } catch { } };
    }

    public static string CreateToken()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string? Header(CoreWebView2HttpRequestHeaders headers, string name)
    {
        foreach (KeyValuePair<string, string> item in headers)
        {
            if (string.Equals(item.Key, name, StringComparison.OrdinalIgnoreCase)) return item.Value;
        }
        return null;
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            string uiDir = Path.Combine(AppContext.BaseDirectory, "ui");
            if (!File.Exists(Path.Combine(uiDir, "index.html")))
                throw new FileNotFoundException("找不到界面资源，请重新解压完整的 RemoteHelper 压缩包。", Path.Combine(uiDir, "index.html"));

            string userData = Path.Combine(_backend.DataDir, "WebView2");
            Directory.CreateDirectory(userData);
            _environment = await CoreWebView2Environment.CreateAsync(null, userData, null);
            await _webView.EnsureCoreWebView2Async(_environment);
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
            core.NavigationStarting += (_, e) =>
            {
                if (!e.Uri.StartsWith("https://" + Backend.VirtualHost + "/", StringComparison.OrdinalIgnoreCase)) e.Cancel = true;
            };
            core.NavigationCompleted += (_, e) =>
            {
                if (!e.IsSuccess) _backend.Log("NAVIGATION FAILED status=" + e.WebErrorStatus);
            };

            core.SetVirtualHostNameToFolderMapping(Backend.VirtualHost, uiDir, CoreWebView2HostResourceAccessKind.Allow);
            // 已被虚拟目录映射的源不会再进入资源拦截事件，因此 API 必须使用独立、未映射的源。
            core.AddWebResourceRequestedFilter(
                "https://" + Backend.ApiHost + "/*",
                CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += OnWebResourceRequested;
            core.Navigate("https://" + Backend.VirtualHost + "/index.html#token=" + _token);
            _backend.Log("HOST READY pid=" + Environment.ProcessId + " mode=webview2-inproc");
        }
        catch (Exception ex) when (ex is WebView2RuntimeNotFoundException or COMException)
        {
            _backend.Log("INIT ERROR " + ex.GetType().Name + ": " + ex.Message);
            MessageBox.Show("Remote Helper 需要 Microsoft Edge WebView2 运行时。\r\n请安装系统的 WebView2 Evergreen Runtime 后重试。\r\n\r\n日志：" + _backend.LogPath, "Remote Helper", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
        }
        catch (Exception ex)
        {
            _backend.Log("INIT ERROR " + ex.GetType().Name + ": " + ex.Message);
            MessageBox.Show("Remote Helper 无法启动界面。\r\n\r\n" + ex.Message + "\r\n\r\n日志：" + _backend.LogPath, "Remote Helper", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
        }
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        CoreWebView2Environment? environment = _environment;
        if (environment is null) return;
        ApiResponse result = MakeError(404, "NOT_FOUND", "资源不存在。");
        string? requestOrigin = Header(e.Request.Headers, "Origin");
        string method = e.Request.Method.ToUpperInvariant();
        string pathAndQuery = "";
        try
        {
            var uri = new Uri(e.Request.Uri);
            pathAndQuery = uri.PathAndQuery;
            if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(uri.Host, Backend.ApiHost, StringComparison.OrdinalIgnoreCase) ||
                !uri.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal))
            {
                result = MakeError(404, "NOT_FOUND", "资源不存在。");
            }
            else if (method == "OPTIONS")
            {
                // fetch 携带自定义令牌头时会先发跨源预检；预检不读取令牌或请求体。
                if (!string.Equals(requestOrigin, Backend.AppOrigin, StringComparison.OrdinalIgnoreCase))
                    result = MakeError(403, "BAD_ORIGIN", "请求来源无效。");
                else
                    result = new ApiResponse { Status = 204, Body = "" };
            }
            else
            {
                string body = "";
                if (e.Request.Content is not null)
                {
                    using var reader = new StreamReader(e.Request.Content, Encoding.UTF8, true, 4096, true);
                    body = reader.ReadToEnd();
                }
                if (Encoding.UTF8.GetByteCount(body) > 65536) throw new ArgumentException("请求内容过大。");
                result = _backend.Handle(
                    method,
                    pathAndQuery,
                    // WebView2 不向 WebResourceRequested 暴露浏览器的 Host 头；使用已校验的请求 URI 权威主机。
                    uri.Host,
                    requestOrigin,
                    Header(e.Request.Headers, "X-Remote-Helper-Token"),
                    body);
            }
        }
        catch (Exception ex)
        {
            _backend.Log("BRIDGE ERROR " + ex.GetType().Name + ": " + ex.Message);
            result = MakeError(500, "INTERNAL_ERROR", "服务内部错误，请查看日志。");
        }

        byte[] payload = Encoding.UTF8.GetBytes(result.Body);
        var stream = new MemoryStream(payload, writable: false);
        var headers = new StringBuilder();
        headers.Append("Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nX-Frame-Options: DENY\r\n");
        if (string.Equals(requestOrigin, Backend.AppOrigin, StringComparison.OrdinalIgnoreCase))
        {
            headers.Append("Access-Control-Allow-Origin: " + Backend.AppOrigin + "\r\nVary: Origin\r\n");
            if (method == "OPTIONS")
                headers.Append("Access-Control-Allow-Methods: GET, POST, PUT, DELETE, OPTIONS\r\nAccess-Control-Allow-Headers: Content-Type, X-Remote-Helper-Token\r\nAccess-Control-Max-Age: 600\r\n");
        }
        if (result.Status != 204) headers.Append("Content-Type: application/json; charset=utf-8\r\n");
        if (method == "OPTIONS" && result.Status == 204)
            _backend.Log("BRIDGE preflight " + pathAndQuery + " -> 204");
        else if (result.Status == 403)
            _backend.Log("BRIDGE rejected " + method + " " + pathAndQuery + " origin=" + (requestOrigin ?? "<null>"));
        e.Response = environment.CreateWebResourceResponse(stream, result.Status, Reason(result.Status), headers.ToString());

        if (result.Shutdown)
        {
            _backend.Log("SHUTDOWN requested");
            BeginInvoke(new Action(async () =>
            {
                await Task.Delay(150);
                if (!IsDisposed) Close();
            }));
        }
    }

    private static ApiResponse MakeError(int status, string code, string message)
    {
        string body = System.Text.Json.JsonSerializer.Serialize(new { ok = false, error = new { code, message } });
        return new ApiResponse { Status = status, Body = body };
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK",
        201 => "Created",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        409 => "Conflict",
        413 => "Payload Too Large",
        _ => "Internal Server Error",
    };
}
