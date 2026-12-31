using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace RemoteHelper;

/// <summary>独立 SSH 终端 + SFTP 文件窗口。静态页面由虚拟 HTTPS 源内嵌应答，不开放本地端口。</summary>
internal sealed class SshWorkspaceForm : Form
{
    internal const string VirtualHost = "ssh.remote-helper.local";
    private readonly ISshWorkspaceSession _session;
    private readonly CoreWebView2Environment _environment;
    private readonly Action<string> _log;
    private readonly WebView2 _webView;
    private bool _closed;
    private bool _transferBusy;
    private bool _terminalStarted;
    private bool? _lastMaximizedSent;

    public SshWorkspaceForm(ISshWorkspaceSession session, CoreWebView2Environment environment, Action<string> log)
    {
        _session = session;
        _environment = environment;
        _log = log;
        using (var iconBytes = new MemoryStream(EmbeddedAssets.ReadApplicationIcon(), writable: false))
        using (var source = new Icon(iconBytes))
            Icon = (Icon)source.Clone();
        Text = "Remote Helper · SSH 工作台 · " + session.Alias;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        // The embedded workbench draws its own dark title bar and window
        // controls. Removing the native frame also removes Win11's pale outer
        // border; Windows still supplies moving, resizing and maximizing.
        FormBorderStyle = FormBorderStyle.None;
        BackColor = Color.FromArgb(17, 23, 31);
        WindowSizing.ApplyDefaultWindowSize(this);
        WindowCorners.Apply(this, 24);
        _webView = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(17, 23, 31) };
        Controls.Add(_webView);
        _session.Output += OnOutput;
        _session.ShellClosed += OnShellClosed;
        Shown += async (_, _) => await InitializeAsync();
        FormClosing += (_, _) => _closed = true;
        FormClosed += (_, _) =>
        {
            _closed = true;
            _session.Output -= OnOutput;
            _session.ShellClosed -= OnShellClosed;
            try { _session.Dispose(); } catch { }
            try { _webView.Dispose(); } catch { }
            _log("SSH WINDOW closed host=" + _session.Host);
        };
    }

    public void RequestClose()
    {
        try
        {
            if (_closed || IsDisposed || Disposing) return;
            if (InvokeRequired) { BeginInvoke(new Action(RequestClose)); return; }
            Close();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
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
            if (!EmbeddedAssets.HasSsh) throw new InvalidOperationException("程序内嵌的 SSH 工作台资源不完整，请重新下载完整的 RemoteHelper.exe。");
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
            core.NavigationStarting += (_, e) => { if (!IsAllowed(e.Uri)) e.Cancel = true; };
            core.FrameNavigationStarting += (_, e) => { if (!IsAllowed(e.Uri)) e.Cancel = true; };
            core.AddWebResourceRequestedFilter("https://" + VirtualHost + "/*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += OnWebResourceRequested;
            core.WebMessageReceived += OnWebMessageReceived;
            core.NavigationCompleted += (_, e) =>
            {
                if (e.IsSuccess) { _log("SSH WINDOW ready host=" + _session.Host); return; }
                _log("SSH WINDOW navigation failed status=" + e.WebErrorStatus);
                if (_closed || IsDisposed) return;
                MessageBox.Show(this, "内置 SSH 工作台页面加载失败（" + e.WebErrorStatus + "）。\r\n请关闭此窗口后重试。", "Remote Helper", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                RequestClose();
            };
            core.Navigate("https://" + VirtualHost + "/index.html");
        }
        catch (Exception ex) when (ex is WebView2RuntimeNotFoundException or COMException or InvalidOperationException or ObjectDisposedException)
        {
            _log("SSH WINDOW init failed: " + ex.GetType().Name);
            if (_closed || IsDisposed) return;
            MessageBox.Show(this, "无法启动内置 SSH 工作台窗口。\r\n\r\n" + ex.Message, "Remote Helper", MessageBoxButtons.OK, MessageBoxIcon.Error);
            RequestClose();
        }
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        try
        {
            var uri = new Uri(e.Request.Uri);
            if (!IsAllowed(uri.AbsoluteUri)) return;
            if (!string.Equals(e.Request.Method, "GET", StringComparison.OrdinalIgnoreCase))
            {
                Respond(e, Array.Empty<byte>(), 405, "Method Not Allowed", "Allow: GET\r\nContent-Type: text/plain; charset=utf-8\r\n");
                return;
            }
            if (!EmbeddedAssets.TryGetSsh(uri.AbsolutePath, out byte[] payload, out string contentType))
            {
                Respond(e, Encoding.UTF8.GetBytes("Not Found"), 404, "Not Found", "Content-Type: text/plain; charset=utf-8\r\n");
                return;
            }
            string security = "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nX-Frame-Options: DENY\r\n";
            if (contentType.StartsWith("text/html", StringComparison.Ordinal))
                security += "Content-Security-Policy: default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src data:; font-src 'self'; connect-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'\r\n";
            Respond(e, payload, 200, "OK", "Content-Type: " + contentType + "\r\n" + security);
        }
        catch (Exception ex) when (ex is UriFormatException or COMException or ObjectDisposedException or InvalidOperationException or ArgumentException)
        {
            _log("SSH RESOURCE error: " + ex.GetType().Name);
        }
    }

    private void Respond(CoreWebView2WebResourceRequestedEventArgs e, byte[] payload, int status, string reason, string headers)
    {
        var stream = new MemoryStream(payload, writable: false);
        e.Response = _environment.CreateWebResourceResponse(stream, status, reason, headers);
    }

    private void OnOutput(byte[] chunk)
    {
        Dispatch(() => Post(new { t = "output", d = Convert.ToBase64String(chunk) }));
    }

    private void OnShellClosed(string state, string message)
    {
        Dispatch(() => Post(new { t = "shell", state, message }));
    }

    private static string ReadText(JsonElement root, string name)
        => root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static bool ReadFlag(JsonElement root, string name)
        => root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(e.WebMessageAsJson);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            string type = ReadText(root, "t");
            string id = ReadText(root, "id");
            bool live = id.Length is > 0 and <= 64;
            switch (type)
            {
                case "init":
                    if (_terminalStarted) return;
                    _terminalStarted = true;
                    int cols = root.TryGetProperty("cols", out JsonElement c) && c.TryGetInt32(out int cv) ? cv : 100;
                    int rows = root.TryGetProperty("rows", out JsonElement r) && r.TryGetInt32(out int rv) ? rv : 30;
                    _lastMaximizedSent = WindowState == FormWindowState.Maximized;
                    Post(new { t = "ready", host = _session.Host, alias = _session.Alias, username = _session.Username, home = _session.Home, transport = _session.Transport, maximized = _lastMaximizedSent == true });
                    _ = StartTerminalAsync(cols, rows);
                    return;
                case "input":
                {
                    if (ReadText(root, "d").Length is 0 or > 262144) return;
                    byte[] input;
                    try { input = Convert.FromBase64String(ReadText(root, "d")); }
                    catch (FormatException) { LogRejected("input"); return; }
                    _ = SendInputAsync(input);
                    return;
                }
                case "resize":
                    if (root.TryGetProperty("cols", out JsonElement rc) && rc.TryGetInt32(out int rcols) &&
                        root.TryGetProperty("rows", out JsonElement rr) && rr.TryGetInt32(out int rrows))
                        _session.ResizeTerminal(rcols, rrows);
                    return;
                case "list":
                    if (!live) return;
                    _ = QueryAsync(id, "list", () => _session.ListAsync(ReadText(root, "path"), CancellationToken.None));
                    return;
                case "mkdir":
                    if (!live) return;
                    _ = ActionAsync(id, () => _session.MakeDirectoryAsync(ReadText(root, "path"), ReadText(root, "name"), CancellationToken.None));
                    return;
                case "rename":
                    if (!live) return;
                    _ = ActionAsync(id, () => _session.RenameAsync(ReadText(root, "path"), ReadText(root, "newName"), CancellationToken.None));
                    return;
                case "delete":
                    if (!live) return;
                    _ = ActionAsync(id, () => _session.DeleteAsync(ReadText(root, "path"), ReadFlag(root, "recursive"), CancellationToken.None));
                    return;
                case "upload":
                    if (live) PickUploads(id, ReadText(root, "path"), ReadText(root, "lang"), ReadFlag(root, "verify"));
                    return;
                case "download":
                    if (live) PickDownload(id, ReadText(root, "path"), ReadText(root, "lang"), ReadFlag(root, "isDir"), ReadFlag(root, "verify"));
                    return;
                case "compress":
                    if (!live) return;
                    if (_transferBusy) { ReplyError(id, new SshWorkspaceException("TRANSFER_BUSY", "已有文件正在处理，请等待完成或先取消。"), true); return; }
                    Reply(id, new { started = true });
                    _ = RunCompressAsync(ReadText(root, "path"), ReadText(root, "name"), ReadText(root, "format"));
                    return;
                case "extract":
                    if (!live) return;
                    if (_transferBusy) { ReplyError(id, new SshWorkspaceException("TRANSFER_BUSY", "已有文件正在处理，请等待完成或先取消。"), true); return; }
                    Reply(id, new { started = true });
                    _ = RunExtractAsync(ReadText(root, "path"));
                    return;
                case "cancel-transfer":
                    _session.CancelTransfer();
                    if (live) Reply(id, new { canceled = true });
                    return;
                case "window":
                    HandleWindowAction(ReadText(root, "action"), ReadText(root, "edge"));
                    return;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ObjectDisposedException or COMException)
        {
            _log("SSH MESSAGE error: " + ex.GetType().Name);
        }
    }

    private void LogRejected(string what) => _log("SSH rejected malformed " + what);

    private void HandleWindowAction(string action, string edge)
    {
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
                _log("SSH WINDOW resize edge=" + edge + " hit=" + hit);
                BeginNativeMoveOrResize(hit);
                return;
            default:
                return;
        }
        _log("SSH WINDOW chrome action=" + action + " state=" + WindowState);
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

    private void NotifyWindowState(bool force = false)
    {
        bool maximized = WindowState == FormWindowState.Maximized;
        if (!force && _lastMaximizedSent == maximized) return;
        _lastMaximizedSent = maximized;
        if (_terminalStarted) Post(new { t = "window", maximized });
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        NotifyWindowState();
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_NCHITTEST = 0x0084;
        if (m.Msg == WM_NCHITTEST && !_closed && WindowState != FormWindowState.Minimized && IsHandleCreated)
        {
            long packed = m.LParam.ToInt64();
            var screenPoint = new Point(unchecked((short)(packed & 0xFFFF)), unchecked((short)((packed >> 16) & 0xFFFF)));
            Point clientPoint = PointToClient(screenPoint);
            int hit = WindowChrome.HitTest(
                clientPoint,
                ClientSize,
                WindowState == FormWindowState.Maximized,
                DeviceDpi,
                WindowChrome.SshCaptionHeightDip,
                WindowChrome.SshHeaderControlsWidthDip);
            if (hit != 0)
            {
                m.Result = (IntPtr)hit;
                return;
            }
        }
        base.WndProc(ref m);
    }

    private async Task StartTerminalAsync(int cols, int rows)
    {
        try
        {
            await _session.StartTerminalAsync(cols, rows, CancellationToken.None);
            Dispatch(() => Post(new { t = "shell", state = "open", message = "" }));
        }
        catch (Exception ex) when (ex is SshWorkspaceException or InvalidOperationException or ObjectDisposedException)
        {
            _terminalStarted = false;
            string message = ex is SshWorkspaceException ? ex.Message : "SSH 终端启动失败。";
            _log("SSH terminal start failed type=" + ex.GetType().Name);
            Dispatch(() => Post(new { t = "shell", state = "error", message }));
        }
    }

    private async Task SendInputAsync(byte[] input)
    {
        try { await _session.SendInputAsync(input, CancellationToken.None); }
        catch (Exception ex) when (ex is SshWorkspaceException or InvalidOperationException or ObjectDisposedException)
        {
            string message = ex is SshWorkspaceException ? ex.Message : "SSH 终端写入失败。";
            Dispatch(() => Post(new { t = "shell", state = "error", message }));
        }
    }

    private async Task QueryAsync<T>(string id, string kind, Func<Task<T>> action)
    {
        try { Reply(id, (object?)await action() ?? new { }); }
        catch (Exception ex) when (ex is SshWorkspaceException or InvalidOperationException or ObjectDisposedException or UnauthorizedAccessException or IOException)
        {
            ReplyError(id, ex);
        }
    }

    private async Task ActionAsync(string id, Func<Task> action)
    {
        try { await action(); Reply(id, new { }); }
        catch (Exception ex) when (ex is SshWorkspaceException or InvalidOperationException or ObjectDisposedException or UnauthorizedAccessException or IOException)
        {
            ReplyError(id, ex);
        }
    }

    private void PickUploads(string id, string remoteDirectory, string lang, bool verifyChecksum)
    {
        if (_transferBusy) { ReplyError(id, new SshWorkspaceException("TRANSFER_BUSY", "已有文件正在传输，请等待完成或先取消。"), true); return; }
        bool english = lang.StartsWith("en", StringComparison.OrdinalIgnoreCase);
        using var dialog = new OpenFileDialog
        {
            Multiselect = true,
            CheckFileExists = true,
            Title = english ? "Choose files to upload" : "选择要上传到远端的文件",
            Filter = english ? "All files (*.*)|*.*" : "所有文件 (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK || dialog.FileNames.Length == 0)
        {
            Reply(id, new { canceled = true, files = 0 });
            return;
        }
        Reply(id, new { canceled = false, files = dialog.FileNames.Length });
        _ = RunUploadsAsync(dialog.FileNames, remoteDirectory, verifyChecksum);
    }

    private void PickDownload(string id, string remotePath, string lang, bool isDir, bool verifyChecksum)
    {
        if (_transferBusy) { ReplyError(id, new SshWorkspaceException("TRANSFER_BUSY", "已有文件正在传输，请等待完成或先取消。"), true); return; }
        bool english = lang.StartsWith("en", StringComparison.OrdinalIgnoreCase);
        string name = remotePath.TrimEnd('/');
        int slash = name.LastIndexOf('/');
        if (slash >= 0) name = name[(slash + 1)..];
        if (isDir)
        {
            using var folder = new FolderBrowserDialog
            {
                UseDescriptionForTitle = true,
                Description = english ? "Choose where to save the folder “" + name + "”" : "选择保存文件夹 “" + name + "” 的位置（将在此处创建同名文件夹）",
                ShowNewFolderButton = true,
                SelectedPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            };
            if (folder.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(folder.SelectedPath))
            {
                Reply(id, new { canceled = true });
                return;
            }
            string parent = folder.SelectedPath;
            Reply(id, new { canceled = false, name, isDir = true });
            _ = RunDownloadDirectoryAsync(remotePath, parent);
            return;
        }
        foreach (char bad in Path.GetInvalidFileNameChars()) name = name.Replace(bad, '_');
        if (name.Length == 0 || name == "." || name == "..") name = "download";
        using var dialog = new SaveFileDialog
        {
            OverwritePrompt = true,
            AddExtension = false,
            FileName = name,
            Title = english ? "Save remote file as" : "选择远端文件的保存位置"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            Reply(id, new { canceled = true });
            return;
        }
        string localPath = dialog.FileName;
        Reply(id, new { canceled = false, name });
        _ = RunDownloadAsync(remotePath, localPath, verifyChecksum);
    }

    private void EmitTransfer(SshTransferProgress p)
    {
        Dispatch(() => Post(new { t = "transfer", p.Id, p.Direction, p.State, p.Name, p.RemotePath, p.Total, p.Done, p.Skipped, p.Verified, p.Message }));
    }

    private async Task RunUploadsAsync(string[] localPaths, string remoteDirectory, bool verifyChecksum)
    {
        _transferBusy = true;
        try
        {
            foreach (string path in localPaths)
            {
                CancellationToken token = _session.BeginTransfer();
                string tid = Guid.NewGuid().ToString("N");
                try
                {
                    await Task.Run(() => _session.UploadAsync(path, remoteDirectory, tid, EmitTransfer, token, verifyChecksum));
                }
                catch (OperationCanceledException)
                {
                    EmitTransfer(new SshTransferProgress { Id = tid, Direction = "upload", State = "canceled", Name = Path.GetFileName(path), RemotePath = remoteDirectory });
                    break;
                }
                catch (Exception ex)
                {
                    string message = ErrorMessage(ex, "上传");
                    _log("SSH upload failed type=" + ex.GetType().Name + " code=" + (ex as SshWorkspaceException)?.Code);
                    EmitTransfer(new SshTransferProgress { Id = tid, Direction = "upload", State = "failed", Name = Path.GetFileName(path), RemotePath = remoteDirectory, Message = message });
                }
                finally { _session.EndTransfer(); }
                if (_closed) break;
            }
        }
        finally { _transferBusy = false; }
    }

    private async Task RunDownloadAsync(string remotePath, string localPath, bool verifyChecksum)
    {
        _transferBusy = true;
        CancellationToken token = _session.BeginTransfer();
        string tid = Guid.NewGuid().ToString("N");
        try
        {
            await Task.Run(() => _session.DownloadAsync(remotePath, localPath, tid, EmitTransfer, token, verifyChecksum));
        }
        catch (OperationCanceledException)
        {
            EmitTransfer(new SshTransferProgress { Id = tid, Direction = "download", State = "canceled", Name = Path.GetFileName(localPath), RemotePath = remotePath });
        }
        catch (Exception ex)
        {
            string message = ErrorMessage(ex, "下载");
            _log("SSH download failed type=" + ex.GetType().Name + " code=" + (ex as SshWorkspaceException)?.Code);
            EmitTransfer(new SshTransferProgress { Id = tid, Direction = "download", State = "failed", Name = Path.GetFileName(localPath), RemotePath = remotePath, Message = message });
        }
        finally
        {
            _session.EndTransfer();
            _transferBusy = false;
        }
    }

    private async Task RunDownloadDirectoryAsync(string remotePath, string localParent)
    {
        _transferBusy = true;
        CancellationToken token = _session.BeginTransfer();
        string tid = Guid.NewGuid().ToString("N");
        string name = remotePath.TrimEnd('/');
        int slash = name.LastIndexOf('/');
        if (slash >= 0) name = name[(slash + 1)..];
        try
        {
            await Task.Run(() => _session.DownloadDirectoryAsync(remotePath, localParent, tid, EmitTransfer, token));
        }
        catch (OperationCanceledException)
        {
            EmitTransfer(new SshTransferProgress { Id = tid, Direction = "download", State = "canceled", Name = name, RemotePath = remotePath });
        }
        catch (Exception ex)
        {
            string message = ErrorMessage(ex, "文件夹下载");
            _log("SSH folder download failed type=" + ex.GetType().Name + " code=" + (ex as SshWorkspaceException)?.Code);
            EmitTransfer(new SshTransferProgress { Id = tid, Direction = "download", State = "failed", Name = name, RemotePath = remotePath, Message = message });
        }
        finally
        {
            _session.EndTransfer();
            _transferBusy = false;
        }
    }

    private async Task RunCompressAsync(string remotePath, string archiveName, string format)
    {
        _transferBusy = true;
        CancellationToken token = _session.BeginTransfer();
        string tid = Guid.NewGuid().ToString("N");
        try
        {
            await Task.Run(() => _session.CompressAsync(remotePath, archiveName, format, tid, EmitTransfer, token));
        }
        catch (OperationCanceledException)
        {
            EmitTransfer(new SshTransferProgress { Id = tid, Direction = "compress", State = "canceled", Name = archiveName, RemotePath = remotePath });
        }
        catch (Exception ex)
        {
            string message = ErrorMessage(ex, "压缩");
            _log("SSH compress failed type=" + ex.GetType().Name + " code=" + (ex as SshWorkspaceException)?.Code);
            EmitTransfer(new SshTransferProgress { Id = tid, Direction = "compress", State = "failed", Name = archiveName, RemotePath = remotePath, Message = message });
        }
        finally
        {
            _session.EndTransfer();
            _transferBusy = false;
        }
    }

    private async Task RunExtractAsync(string archivePath)
    {
        _transferBusy = true;
        CancellationToken token = _session.BeginTransfer();
        string tid = Guid.NewGuid().ToString("N");
        string name = archivePath.TrimEnd('/');
        int slash = name.LastIndexOf('/');
        if (slash >= 0) name = name[(slash + 1)..];
        try
        {
            await Task.Run(() => _session.ExtractAsync(archivePath, tid, EmitTransfer, token));
        }
        catch (OperationCanceledException)
        {
            EmitTransfer(new SshTransferProgress { Id = tid, Direction = "extract", State = "canceled", Name = name, RemotePath = archivePath });
        }
        catch (Exception ex)
        {
            string message = ErrorMessage(ex, "解压");
            _log("SSH extract failed type=" + ex.GetType().Name + " code=" + (ex as SshWorkspaceException)?.Code);
            EmitTransfer(new SshTransferProgress { Id = tid, Direction = "extract", State = "failed", Name = name, RemotePath = archivePath, Message = message });
        }
        finally
        {
            _session.EndTransfer();
            _transferBusy = false;
        }
    }

    private static string ErrorMessage(Exception ex, string action)
        => ex is SshWorkspaceException workspace ? workspace.Message : action + "失败，请检查远端连接与本地文件权限。";

    private void Reply(string id, object result)
    {
        Post(new { t = "reply", id, ok = true, result });
    }

    private void ReplyError(string id, Exception ex, bool preDialog = false)
    {
        SshWorkspaceException error = ex as SshWorkspaceException ?? new SshWorkspaceException("SSH_OPERATION_FAILED", "远端操作失败，请重试。");
        if (!preDialog) _log("SSH request failed code=" + error.Code);
        Post(new { t = "reply", id, ok = false, error = new { code = error.Code, message = error.Message } });
    }

    private void Dispatch(Action action)
    {
        if (_closed || IsDisposed || Disposing) return;
        try
        {
            if (InvokeRequired) BeginInvoke(action);
            else action();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
    }

    private void Post(object payload)
    {
        if (_closed || IsDisposed || Disposing) return;
        try
        {
            CoreWebView2? core = _webView.CoreWebView2;
            if (core is null) return;
            core.PostWebMessageAsJson(JsonSerializer.Serialize(payload, SshWorkspaceJson.Options));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or COMException)
        {
            _log("SSH message post failed: " + ex.GetType().Name);
        }
    }
}
