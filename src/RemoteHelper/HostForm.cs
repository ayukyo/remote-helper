using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace RemoteHelper;

/// <summary>
/// 原生桌面窗口。页面与种子已嵌入程序集，界面和独立 API 虚拟源的请求都由
/// WebResourceRequested 在进程内应答；不依赖旁文件、TCP 端口、系统默认浏览器或本机回环网络。
/// </summary>
public sealed class HostForm : Form
{
    private static readonly Lazy<Bitmap> BrandArtwork = new(() =>
    {
        using var bytes = new MemoryStream(EmbeddedAssets.ReadSplashBrand(), writable: false);
        using var decoded = new Bitmap(bytes);
        return new Bitmap(decoded);
    });

    private readonly Backend _backend;
    private readonly string _token;
    private readonly WebView2 _webView;
    private readonly System.Windows.Forms.Timer _bootTimer;
    private readonly Stopwatch _bootClock = Stopwatch.StartNew();
    private readonly List<SshWorkspaceForm> _sshWindows = new();
    private CoreWebView2Environment? _environment;
    private bool _pageReady;
    private bool _closed;
    private bool _firstPaintLogged;
    private float _spinnerAngle;
    private bool? _lastMaximizedSent;
    private readonly HashSet<int> _rdpProcessIds = new();
    private bool _rdpMinimizeOwned;

    public HostForm(Backend backend, string token)
    {
        _backend = backend;
        _token = token;
        using (var iconBytes = new MemoryStream(EmbeddedAssets.ReadApplicationIcon(), writable: false))
        using (var source = new Icon(iconBytes))
            Icon = (Icon)source.Clone();
        _backend.AdbVnc.ViewerOpener = OpenVncViewer;
        _backend.SshWorkspaceOpener = OpenSshWorkspace;
        _backend.UseRdpLauncher(LaunchRdpOnUiThread);
        Text = "Remote Helper · 远程桌面工作台";
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        // The page draws the integrated controls and fills the rounded native region.
        // Windows' caption is removed completely, so no second title bar or outer frame remains.
        FormBorderStyle = FormBorderStyle.None;
        // PerMonitorV2 下 WinForms 的 Size 和 Screen.Bounds 都以物理像素计。
        // 用外框 Size（而非 ClientSize）保证窗口整体恰好是主显示屏的 2/3。
        WindowSizing.ApplyDefaultWindowSize(this);
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        UpdateStyles();
        WindowCorners.Apply(this, 34);
        BackColor = Color.FromArgb(245, 241, 232);
        _webView = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(245, 241, 232), Visible = false };
        Controls.Add(_webView);
        _bootTimer = new System.Windows.Forms.Timer { Interval = 45 };
        _bootTimer.Tick += (_, _) =>
        {
            _spinnerAngle = (_spinnerAngle + 12f) % 360f;
            if (!_pageReady) Invalidate();
        };
        Shown += async (_, _) =>
        {
            Screen screen = Screen.FromControl(this);
            _bootTimer.Start();
            _backend.Log($"WINDOW screen={screen.Bounds.Width}x{screen.Bounds.Height} window={Width}x{Height} client={ClientSize.Width}x{ClientSize.Height} splash-ms={_bootClock.ElapsedMilliseconds}");
            await InitializeWebViewAsync();
        };
        FormClosed += (_, _) =>
        {
            _closed = true;
            _bootTimer.Stop();
            _bootTimer.Dispose();
            try { _webView.Dispose(); } catch { }
            try { _backend.AdbVnc.CloseAll(); } catch (Exception ex) { _backend.Log("ADB-VNC close on exit failed: " + ex.Message); }
            SshWorkspaceForm[] windows;
            lock (_sshWindows) { windows = _sshWindows.ToArray(); _sshWindows.Clear(); }
            foreach (SshWorkspaceForm window in windows) window.RequestClose();
        };
    }

    private void OpenVncViewer(AdbVncSession session)
    {
        CoreWebView2Environment? environment = _environment;
        if (environment is null || _closed || IsDisposed || Disposing)
            throw new AdbVncException(503, "VNC_VIEWER_UNAVAILABLE", "界面尚未就绪，请稍后重试。");
        var form = new VncViewerForm(session, environment, _backend.Log);
        session.CloseViewer = form.RequestClose;
        form.Show(this);
        _backend.Log("VNC WINDOW opened serial=" + session.Serial + " size=" + form.Width + "x" + form.Height);
    }

    /// <summary>
    /// RDP 请求来自后台工作线程，而 mstsc 需要由拥有前台窗口的 UI 线程启动。
    /// 启动前先让开工作台，避免已连接的远程桌面被仍在前台的工作台遮住；
    /// mstsc 退出后仅还原由本次连接最小化的工作台。
    /// </summary>
    private int LaunchRdpOnUiThread(string arguments)
    {
        if (_closed || IsDisposed || Disposing) throw new InvalidOperationException("工作台已经关闭。");
        if (InvokeRequired) return (int)Invoke(new Func<int>(() => LaunchRdpOnUiThread(arguments)));
        if (!IsHandleCreated) throw new InvalidOperationException("工作台尚未就绪。");
        if (WindowState != FormWindowState.Minimized)
        {
            WindowState = FormWindowState.Minimized;
            _rdpMinimizeOwned = true;
        }
        Process process;
        try
        {
            process = Backend.StartMstscProcess(arguments);
        }
        catch
        {
            RestoreAfterRdp();
            throw;
        }
        _rdpProcessIds.Add(process.Id);
        _backend.Log("RDP LAUNCH pid=" + process.Id + " target=" + arguments);
        _ = WatchRdpProcessAsync(process);
        return process.Id;
    }

    private async Task WatchRdpProcessAsync(Process process)
    {
        try
        {
            await Task.Run(() => process.WaitForExit()).ConfigureAwait(false);
            if (_closed || IsDisposed || Disposing) return;
            BeginInvoke(new Action(() =>
            {
                _rdpProcessIds.Remove(process.Id);
                process.Dispose();
                if (!_closed && !IsDisposed && !Disposing) RestoreAfterRdp();
            }));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception)
        {
            if (!_closed) _backend.Log("RDP WATCH ended: " + ex.GetType().Name);
            try { process.Dispose(); } catch { }
        }
    }

    private void RestoreAfterRdp()
    {
        if (!_rdpMinimizeOwned || _rdpProcessIds.Count != 0 || _closed || IsDisposed) return;
        _rdpMinimizeOwned = false;
        if (WindowState == FormWindowState.Minimized)
        {
            WindowState = FormWindowState.Normal;
            Activate();
            _backend.Log("RDP EXIT restored workspace");
        }
    }

    private void OpenSshWorkspace(ISshWorkspaceSession session)
    {
        void ShowWindow()
        {
            if (_closed || IsDisposed || Disposing) { session.Dispose(); return; }
            CoreWebView2Environment? environment = _environment;
            if (environment is null) { session.Dispose(); throw new InvalidOperationException("界面运行时尚未就绪。"); }
            var form = new SshWorkspaceForm(session, environment, _backend.Log);
            lock (_sshWindows) _sshWindows.Add(form);
            form.FormClosed += (_, _) => { lock (_sshWindows) _sshWindows.Remove(form); };
            form.Show(this);
            _backend.Log("SSH WINDOW opened host=" + session.Host + " size=" + form.Width + "x" + form.Height);
        }
        if (InvokeRequired) BeginInvoke(new Action(ShowWindow));
        else ShowWindow();
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_closed || IsDisposed) return;
        // Only the embedded workbench may operate its own window. API origins,
        // adb/VNC documents and any other sender are rejected without a reply.
        if (!Uri.TryCreate(e.Source, UriKind.Absolute, out Uri? source) ||
            !string.Equals(source.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(source.Host, Backend.VirtualHost, StringComparison.OrdinalIgnoreCase)) return;
        string type, action, edge = "";
        try
        {
            using JsonDocument message = JsonDocument.Parse(e.WebMessageAsJson);
            JsonElement root = message.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("type", out JsonElement kind) || kind.GetString() != "remote-helper-window" ||
                !root.TryGetProperty("action", out JsonElement verb)) return;
            type = kind.GetString() ?? "";
            action = verb.GetString() ?? "";
            if (root.TryGetProperty("edge", out JsonElement side) && side.ValueKind == JsonValueKind.String)
                edge = side.GetString() ?? "";
        }
        catch (JsonException) { return; }
        if (type != "remote-helper-window") return;
        switch (action)
        {
            case "minimize":
                WindowState = FormWindowState.Minimized;
                break;
            case "toggle-maximize":
                ToggleMaximize();
                break;
            case "close":
                Close();
                return;
            case "begin-drag":
                BeginNativeMoveOrResize(WindowChrome.HitCaption);
                return;
            case "begin-resize":
                int hit = WindowChrome.HitForEdge(edge);
                if (hit == 0 || WindowState != FormWindowState.Normal) return;
                _backend.Log("WINDOW resize edge=" + edge + " hit=" + hit);
                BeginNativeMoveOrResize(hit);
                return;
            default:
                return;
        }
        _backend.Log("WINDOW chrome action=" + action + " state=" + WindowState);
    }

    private void ToggleMaximize()
    {
        if (WindowState == FormWindowState.Maximized)
        {
            WindowState = FormWindowState.Normal;
            return;
        }
        MaximizedBounds = WindowMaximizer.BoundsFor(Screen.FromHandle(Handle).WorkingArea);
        WindowState = FormWindowState.Maximized;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    private void BeginNativeMoveOrResize(int hit)
    {
        if (_closed || IsDisposed || !IsHandleCreated || WindowState != FormWindowState.Normal) return;
        const int WM_NCLBUTTONDOWN = 0x00A1;
        BeginInvoke((Action)(() =>
        {
            if (_closed || IsDisposed || !IsHandleCreated || WindowState != FormWindowState.Normal) return;
            Point cursor = Cursor.Position;
            int screen = unchecked((cursor.Y << 16) | (cursor.X & 0xFFFF));
            ReleaseCapture();
            SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)hit, new IntPtr(screen));
        }));
    }

    private async Task NotifyWindowStateAsync(bool force = false)
    {
        if (_closed || IsDisposed || !_pageReady || _environment is null) return;
        bool maximized = WindowState == FormWindowState.Maximized;
        if (!force && _lastMaximizedSent == maximized) return;
        _lastMaximizedSent = maximized;
        try
        {
            CoreWebView2? core = _webView.CoreWebView2;
            if (core is null) return;
            await core.ExecuteScriptAsync(
                "window.dispatchEvent(new CustomEvent('rh-window-state', { detail: { maximized: " +
                (maximized ? "true" : "false") + " } }));");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_pageReady) _ = NotifyWindowStateAsync();
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_NCHITTEST = 0x0084;
        if (m.Msg == WM_NCHITTEST && !_closed && WindowState != FormWindowState.Minimized && IsHandleCreated)
        {
            long packed = m.LParam.ToInt64();
            var screenPoint = new Point(unchecked((short)(packed & 0xFFFF)), unchecked((short)((packed >> 16) & 0xFFFF)));
            Point clientPoint = PointToClient(screenPoint);
            int hit = WindowChrome.HitTest(clientPoint, ClientSize, WindowState == FormWindowState.Maximized, DeviceDpi);
            if (hit != 0)
            {
                m.Result = (IntPtr)hit;
                return;
            }
        }
        base.WndProc(ref m);
    }

    /// <summary>
    /// WebView2 冷启动期间由原生 GDI+ 先绘制品牌启动画面，避免暴露深色空窗口或首绘空档。
    /// 该路径不访问网络，也不读取或显示任何连接凭据。
    /// </summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        if (_pageReady || _webView.Visible)
        {
            base.OnPaint(e);
            return;
        }
        if (!_firstPaintLogged)
        {
            _firstPaintLogged = true;
            _backend.Log("SPLASH painted ms=" + _bootClock.ElapsedMilliseconds);
        }
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        Rectangle bounds = ClientRectangle;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        float w = bounds.Width, h = bounds.Height;
        float s = DeviceDpi / 96f;
        float cx = w / 2f, cy = h / 2f;

        using (var background = new LinearGradientBrush(bounds, Color.FromArgb(249, 246, 238), Color.FromArgb(235, 233, 225), 122f))
            g.FillRectangle(background, bounds);
        using (var blueGlow = new SolidBrush(Color.FromArgb(15, 36, 86, 240)))
            g.FillEllipse(blueGlow, w - 470f * s, -270f * s, 720f * s, 720f * s);
        using (var warmGlow = new SolidBrush(Color.FromArgb(25, 242, 190, 114)))
            g.FillEllipse(warmGlow, -300f * s, h - 330f * s, 620f * s, 620f * s);

        Bitmap artwork = BrandArtwork.Value;
        float logoSize = 86f * s;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.DrawImage(artwork,
            new RectangleF(cx - logoSize / 2f, cy - 113f * s, logoSize, logoSize),
            new RectangleF(0, 0, artwork.Width, artwork.Height),
            GraphicsUnit.Pixel);

        using var centered = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
        using (var titleFont = new Font("Microsoft YaHei UI", 26f * s, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var titleBrush = new SolidBrush(Color.FromArgb(24, 34, 48)))
            g.DrawString("Remote Helper", titleFont, titleBrush, new PointF(cx, cy - 7f * s), centered);
        using (var subFont = new Font("Microsoft YaHei UI", 13.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var subBrush = new SolidBrush(Color.FromArgb(111, 123, 137)))
            g.DrawString("本地远程桌面工作台", subFont, subBrush, new PointF(cx, cy + 26f * s), centered);

        const string loadingText = "正在准备本机工作台…";
        using var loadingFont = new Font("Microsoft YaHei UI", 12.5f * s, FontStyle.Regular, GraphicsUnit.Pixel);
        SizeF textSize = g.MeasureString(loadingText, loadingFont, PointF.Empty, StringFormat.GenericTypographic);
        float spinnerSize = 17f * s, gap = 9f * s, progressY = cy + 77f * s;
        float totalWidth = spinnerSize + gap + textSize.Width;
        float startX = cx - totalWidth / 2f;
        var spinnerRect = new RectangleF(startX, progressY - spinnerSize / 2f, spinnerSize, spinnerSize);
        using (var track = new Pen(Color.FromArgb(35, 36, 86, 240), 2.3f * s))
        using (var moving = new Pen(Color.FromArgb(36, 86, 240), 2.3f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            g.DrawEllipse(track, spinnerRect);
            g.DrawArc(moving, spinnerRect, _spinnerAngle, 95f);
        }
        using (var loadingBrush = new SolidBrush(Color.FromArgb(96, 109, 125)))
            g.DrawString(loadingText, loadingFont, loadingBrush, new PointF(startX + spinnerSize + gap, progressY - textSize.Height / 2f), StringFormat.GenericTypographic);

        using (var footFont = new Font("Microsoft YaHei UI", 11.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var footBrush = new SolidBrush(Color.FromArgb(139, 146, 155)))
            g.DrawString("本地运行  ·  凭据加密保存在这台 Windows", footFont, footBrush, new PointF(cx, h - 48f * s), centered);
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
            if (!EmbeddedAssets.HasUi)
                throw new InvalidOperationException("程序内嵌的界面资源不完整，请重新下载完整的 RemoteHelper.exe。");

            string userData = Path.Combine(_backend.DataDir, "WebView2");
            Directory.CreateDirectory(userData);
            _environment = await CoreWebView2Environment.CreateAsync(null, userData, null);
            await _webView.EnsureCoreWebView2Async(_environment);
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
            core.WebMessageReceived += OnWebMessageReceived;
            core.NavigationStarting += (_, e) =>
            {
                if (!e.Uri.StartsWith("https://" + Backend.VirtualHost + "/", StringComparison.OrdinalIgnoreCase)) e.Cancel = true;
            };
            core.NavigationCompleted += (_, e) =>
            {
                if (!e.IsSuccess) _backend.Log("NAVIGATION FAILED status=" + e.WebErrorStatus);
            };

            // 界面与 API 使用不同的虚拟源，全部在进程内应答，不把任何本地文件夹暴露给 WebView。
            core.AddWebResourceRequestedFilter(
                "https://" + Backend.VirtualHost + "/*",
                CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            core.AddWebResourceRequestedFilter(
                "https://" + Backend.ApiHost + "/*",
                CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += OnWebResourceRequested;
            var domLoaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            core.DOMContentLoaded += (_, _) => domLoaded.TrySetResult(true);
            core.Navigate("https://" + Backend.VirtualHost + "/index.html#token=" + _token);
            _backend.Log("HOST READY pid=" + Environment.ProcessId + " mode=webview2-inproc");
            await domLoaded.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await RevealPageAsync(core);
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

    private async Task RevealPageAsync(CoreWebView2 core)
    {
        bool marked = false;
        var wait = Stopwatch.StartNew();
        while (wait.ElapsedMilliseconds < 15000)
        {
            try
            {
                string value = await core.ExecuteScriptAsync("document.documentElement.dataset.rhReady === '1'");
                marked = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
            }
            catch (COMException) { }
            if (marked) break;
            await Task.Delay(35);
        }
        _backend.Log($"UI READY marked={marked.ToString().ToLowerInvariant()} wait-ms={wait.ElapsedMilliseconds}");
        // 隐藏的 WebView 可能被合成器节流，生成首帧预览在实机上曾等待两分钟以上。
        // 页面已经准备好数据和重绘，直接揭示窗口，让可见页面自己的渲染循环接管首帧。
        _bootTimer.Stop();
        _pageReady = true;
        _webView.Visible = true;
        _webView.BringToFront();
        Invalidate();
        await NotifyWindowStateAsync(true);
        _backend.Log($"UI SHOWN ms={_bootClock.ElapsedMilliseconds}");
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        CoreWebView2Environment? environment = _environment;
        if (environment is null) return;
        try
        {
            var resourceUri = new Uri(e.Request.Uri);
            if (string.Equals(resourceUri.Scheme, "https", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(resourceUri.Host, Backend.VirtualHost, StringComparison.OrdinalIgnoreCase))
            {
                ServeEmbeddedUi(e, environment, resourceUri, e.Request.Method.ToUpperInvariant());
                return;
            }
        }
        catch (UriFormatException) { }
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
                if ((method == "POST" && (uri.AbsolutePath == "/api/usb-discovery" ||
                                          uri.AbsolutePath == "/api/usb-lan-address" ||
                                          uri.AbsolutePath.StartsWith("/api/records/", StringComparison.Ordinal) &&
                                          (uri.AbsolutePath.EndsWith("/ssh-workspace", StringComparison.Ordinal) ||
                                           uri.AbsolutePath.EndsWith("/device-info", StringComparison.Ordinal) ||
                                           uri.AbsolutePath.EndsWith("/diagnose", StringComparison.Ordinal) ||
                                           uri.AbsolutePath.EndsWith("/diagnostic-export", StringComparison.Ordinal)))) ||
                    (method == "GET" && (uri.AbsolutePath == "/api/update-check" || uri.AbsolutePath == "/api/statuses")))
                {
                    // Keep the native window responsive while ADB enumeration,
                    // SSH authentication/SFTP setup and the read-only GitHub
                    // update check run in the background. WebView2 completion
                    // is marshalled back after the blocking work has finished.
                    CoreWebView2Deferral deferral = e.GetDeferral();
                    _ = RunBackgroundRequestAsync(environment, e, deferral, method, pathAndQuery, uri.Host,
                        requestOrigin, Header(e.Request.Headers, "X-Remote-Helper-Token"), body);
                    return;
                }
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
        WriteApiResponse(environment, e, method, requestOrigin, pathAndQuery, result);
    }

    private async Task RunBackgroundRequestAsync(CoreWebView2Environment environment,
        CoreWebView2WebResourceRequestedEventArgs e, CoreWebView2Deferral deferral,
        string method, string pathAndQuery, string host, string? requestOrigin, string? token, string body)
    {
        ApiResponse result;
        try
        {
            result = await Task.Run(() => _backend.Handle(method, pathAndQuery, host, requestOrigin, token, body));
        }
        catch (Exception ex)
        {
            _backend.Log("BRIDGE background error " + ex.GetType().Name + ": " + ex.Message);
            result = MakeError(500, "INTERNAL_ERROR", "服务内部错误，请查看日志。");
        }
        try
        {
            if (!_closed && !IsDisposed && IsHandleCreated)
            {
                await InvokeAsync(new Action(() =>
                {
                    try
                    {
                        if (!IsDisposed)
                            WriteApiResponse(environment, e, method, requestOrigin, pathAndQuery, result);
                    }
                    catch (Exception ex)
                    {
                        _backend.Log("BRIDGE background response failed " + ex.GetType().Name + ": " + ex.Message);
                    }
                }));
            }
        }
        catch (Exception ex)
        {
            _backend.Log("BRIDGE background marshal failed " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            try { deferral.Complete(); } catch { /* window closed before the response */ }
        }
    }

    private void WriteApiResponse(CoreWebView2Environment environment, CoreWebView2WebResourceRequestedEventArgs e,
        string method, string? requestOrigin, string pathAndQuery, ApiResponse result)
    {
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

    private void ServeEmbeddedUi(CoreWebView2WebResourceRequestedEventArgs e, CoreWebView2Environment environment, Uri uri, string method)
    {
        if (method != "GET")
        {
            var empty = new MemoryStream(Array.Empty<byte>(), writable: false);
            e.Response = environment.CreateWebResourceResponse(empty, 405, "Method Not Allowed",
                "Allow: GET\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nContent-Type: text/plain; charset=utf-8\r\n");
            return;
        }
        byte[] payload;
        string contentType;
        if (uri.AbsolutePath == "/favicon.ico" && EmbeddedAssets.HasBranding)
        {
            payload = EmbeddedAssets.ReadApplicationIcon();
            contentType = "image/x-icon";
        }
        else if (!EmbeddedAssets.TryGetUi(uri.AbsolutePath, out payload, out contentType))
        {
            if (uri.AbsolutePath != "/favicon.ico")
                _backend.Log("UI RESOURCE missing path=" + uri.AbsolutePath);
            byte[] missing = Encoding.UTF8.GetBytes("Not Found");
            var notFound = new MemoryStream(missing, writable: false);
            e.Response = environment.CreateWebResourceResponse(notFound, 404, "Not Found",
                "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nContent-Type: text/plain; charset=utf-8\r\n");
            return;
        }
        var stream = new MemoryStream(payload, writable: false);
        string headers = "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nX-Frame-Options: DENY\r\n" +
            "Content-Type: " + contentType + "\r\n";
        e.Response = environment.CreateWebResourceResponse(stream, 200, "OK", headers);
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
        202 => "Accepted",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        409 => "Conflict",
        413 => "Payload Too Large",
        502 => "Bad Gateway",
        503 => "Service Unavailable",
        504 => "Gateway Timeout",
        _ => "Internal Server Error",
    };
}
