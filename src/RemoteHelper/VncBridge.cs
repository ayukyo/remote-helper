using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace RemoteHelper;

/// <summary>
/// 预览页与 adb forward 之间的进程内 VNC 桥接：维护一条到 127.0.0.1:localPort 的 TCP 连接。
/// 收发的字节由 VncViewerForm 通过 WebView2 WebMessage（base64）交给 noVNC，
/// 因此 Windows 端不需要开启任何本机监听端口，也不依赖回环防火墙放行规则。
/// </summary>
internal sealed class VncBridge
{
    private readonly Func<CancellationToken, Task<Stream>> _connect;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly TaskCompletionSource<bool> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Stream? _stream;
    private Task? _run;
    private string? _failure;
    private int _started;
    private int _disposed;
    private int _closedReported;

    /// <summary>TCP 已连上 adb forward，可以开始 VNC 握手（在后台线程触发）。</summary>
    public Action? Opened { get; set; }
    /// <summary>收到设备 VNC 发来的字节，每个数组都是独立副本（在后台线程触发）。</summary>
    public Action<byte[]>? DataReceived { get; set; }
    /// <summary>连接结束；clean 表示主动关闭或远端正常断开（在后台线程触发，仅一次）。</summary>
    public Action<bool, string>? Closed { get; set; }
    /// <summary>连接或收发失败的用户可读原因（在后台线程触发）。</summary>
    public Action<string>? ErrorOccurred { get; set; }

    public VncBridge(int port, Action<string> log)
        : this(cancellationToken => OpenLoopbackAsync(port, cancellationToken), log)
    {
    }

    internal VncBridge(Func<CancellationToken, Task<Stream>> connect, Action<string> log)
    {
        _connect = connect;
        _log = log;
    }

    public Task Completion => _done.Task;

    private static async Task<Stream> OpenLoopbackAsync(int port, CancellationToken cancellationToken)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token).ConfigureAwait(false);
            return client.GetStream();
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>开始连接与收发；重复调用无效。</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        _run = Task.Run(RunAsync);
    }

    /// <summary>排队发送客户端到 VNC 的字节；由单一写循环按顺序写入 TCP，避免分片乱序。</summary>
    public bool Send(byte[] data)
    {
        if (data.Length == 0 || Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _closedReported) != 0) return false;
        return _outgoing.Writer.TryWrite(data);
    }

    private async Task RunAsync()
    {
        Stream stream;
        try
        {
            stream = await _connect(_cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                Finish(true, string.Empty);
                return;
            }
            string connectReason = Describe(ex);
            ReportError(ex, connectReason);
            Finish(false, connectReason);
            return;
        }

        _stream = stream;
        if (Volatile.Read(ref _disposed) != 0)
        {
            try { stream.Dispose(); } catch { /* already gone */ }
            Finish(true, string.Empty);
            return;
        }

        try { Opened?.Invoke(); }
        catch (Exception ex) { _log("VNC bridge opened callback failed: " + ex.GetType().Name + ": " + ex.Message); }
        Task writer = Task.Run(() => WriteLoopAsync(stream, _cts.Token));
        bool clean = true;
        string reason = string.Empty;
        try
        {
            byte[] buffer = new byte[64 * 1024];
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), _cts.Token).ConfigureAwait(false);
                if (read <= 0) break;
                byte[] chunk = new byte[read];
                Buffer.BlockCopy(buffer, 0, chunk, 0, read);
                DataReceived?.Invoke(chunk);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            if (Volatile.Read(ref _disposed) == 0) { clean = false; reason = Describe(ex); }
        }
        catch (Exception ex)
        {
            clean = false;
            reason = Describe(ex);
        }

        _cts.Cancel();
        _outgoing.Writer.TryComplete();
        try { stream.Dispose(); } catch { /* already gone */ }
        try { await writer.ConfigureAwait(false); } catch { /* write loop reports its own failure */ }
        string? failure = Volatile.Read(ref _failure);
        if (failure is not null) { clean = false; reason = failure; }
        if (Volatile.Read(ref _disposed) != 0) { clean = true; reason = string.Empty; }
        Finish(clean, reason);
    }

    private async Task WriteLoopAsync(Stream stream, CancellationToken cancellationToken)
    {
        try
        {
            while (await _outgoing.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (_outgoing.Reader.TryRead(out byte[]? chunk))
                    await stream.WriteAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException)
        {
            // 读循环发现远端关闭后会先取消 _cts：此后写入侧因取消/释放抛出的异常属于同一次关闭，不应再报错。
            if (Volatile.Read(ref _disposed) == 0 && !cancellationToken.IsCancellationRequested)
            {
                string reason = Describe(ex);
                Volatile.Write(ref _failure, reason);
                ReportError(ex, reason);
                try { _cts.Cancel(); } catch { /* already cancelled */ }
                try { stream.Dispose(); } catch { /* already gone */ }
            }
        }
    }

    private static string Describe(Exception ex)
    {
        if (ex is OperationCanceledException or TimeoutException)
            return "连接 adb 转发端口超时，请检查 USB 连接与设备 VNC 服务。";
        if (ex is SocketException socket)
            return socket.SocketErrorCode == SocketError.ConnectionRefused
                ? "adb 转发端口拒绝连接，请重新连接设备。"
                : "无法连接 adb 转发端口：" + socket.Message;
        return ex.Message;
    }

    private void ReportError(Exception ex, string reason)
    {
        _log("VNC bridge error: " + ex.GetType().Name + ": " + ex.Message);
        try { ErrorOccurred?.Invoke(reason); }
        catch (Exception callbackError) { _log("VNC bridge error callback failed: " + callbackError.GetType().Name + ": " + callbackError.Message); }
    }

    private void Finish(bool clean, string reason)
    {
        if (Interlocked.Exchange(ref _closedReported, 1) != 0) return;
        _outgoing.Writer.TryComplete();
        try { Closed?.Invoke(clean, reason); }
        catch (Exception ex) { _log("VNC bridge closed callback failed: " + ex.GetType().Name + ": " + ex.Message); }
        _done.TrySetResult(true);
    }

    /// <summary>关闭连接；可由窗口关闭、页面 close 消息或切换会话调用，可重复调用。</summary>
    public async Task DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            _outgoing.Writer.TryComplete();
            try { _stream?.Dispose(); } catch { /* already gone */ }
        }
        Task? run = _run;
        if (run is null)
        {
            _done.TrySetResult(true);
            return;
        }
        try { await run.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
        catch (TimeoutException) { _log("VNC bridge dispose timed out"); }
        catch (Exception ex) { _log("VNC bridge dispose failed: " + ex.GetType().Name + ": " + ex.Message); }
    }
}
