using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace RemoteHelper;

/// <summary>Optional end-to-end SHA-256 check before a single-file transfer replaces its target.</summary>
internal static class SshTransferIntegrity
{
    internal static async Task<byte[]> Sha256Async(Stream stream, CancellationToken ct)
    {
        return await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
    }

    internal static void EnsureMatch(byte[] localDigest, byte[] remoteDigest)
    {
        if (!CryptographicOperations.FixedTimeEquals(localDigest, remoteDigest))
            throw new SshWorkspaceException("TRANSFER_CHECKSUM_MISMATCH", "传输后的 SHA-256 校验不一致，未替换目标文件。");
    }
}

/// <summary>A named SSH local forward that binds only the IPv4 loopback interface.</summary>
internal sealed class SshForwardTemplate
{
    public string Name { get; set; } = "";
    public int LocalPort { get; set; }
    public string RemoteHost { get; set; } = "";
    public int RemotePort { get; set; }

    public SshForwardTemplate Clone() => new()
    {
        Name = Name, LocalPort = LocalPort, RemoteHost = RemoteHost, RemotePort = RemotePort,
    };
}

/// <summary>One authenticated SSH jump used only to reach the selected workspace host.</summary>
internal sealed class SshWorkspaceHop
{
    public string Host { get; init; } = "";
    public string Username { get; init; } = "";
    public string Password { get; init; } = "";
    public string PrivateKey { get; init; } = "";
    public string KeyPassphrase { get; init; } = "";
    public string HostKey { get; init; } = "";
    public Action<string> AcceptHostKey { get; init; } = _ => { };
    public string Label { get; init; } = "";
}

internal sealed class SshJumpTunnel : IDisposable
{
    public SshClient Client { get; }
    public ForwardedPortDynamic Port { get; }

    public SshJumpTunnel(SshClient client, ForwardedPortDynamic port)
    {
        Client = client;
        Port = port;
    }

    public void Dispose()
    {
        try { Port.Stop(); } catch { }
        try { Client.RemoveForwardedPort(Port); } catch { }
        try { Port.Dispose(); } catch { }
        try { Client.Dispose(); } catch { }
    }
}

/// <summary>Creates independent, authenticated SSH sessions for the embedded workspace.</summary>
internal sealed class SshWorkspaceManager
{
    private readonly Action<string> _log;
    private readonly Func<string, int, string, string, string?, Action<string>, CancellationToken, Task<ISshWorkspaceSession>>? _factory;
    private readonly Func<string, int, string, string, string?, IReadOnlyList<SshWorkspaceHop>, Action<string>, CancellationToken, Task<ISshWorkspaceSession>>? _jumpFactory;
    private readonly Func<string, int, string, string, string?, IReadOnlyList<SshForwardTemplate>, Action<string>, CancellationToken, Task<ISshWorkspaceSession>>? _forwardFactory;

    internal SshWorkspaceManager(Action<string>? log = null,
        Func<string, int, string, string, string?, Action<string>, CancellationToken, Task<ISshWorkspaceSession>>? factory = null,
        Func<string, int, string, string, string?, IReadOnlyList<SshWorkspaceHop>, Action<string>, CancellationToken, Task<ISshWorkspaceSession>>? jumpFactory = null,
        Func<string, int, string, string, string?, IReadOnlyList<SshForwardTemplate>, Action<string>, CancellationToken, Task<ISshWorkspaceSession>>? forwardFactory = null)
    {
        _log = log ?? (_ => { });
        _factory = factory;
        _jumpFactory = jumpFactory;
        _forwardFactory = forwardFactory;
    }

    public Action<ISshWorkspaceSession>? Opener { get; set; }

    public Task OpenAsync(Record record, string password, Action<string> acceptHostKey, CancellationToken cancellationToken = default) =>
        OpenAsync(record, password, "", "", Array.Empty<SshWorkspaceHop>(), acceptHostKey, cancellationToken);

    public Task OpenAsync(Record record, string password, string privateKey, string keyPassphrase,
        Action<string> acceptHostKey, CancellationToken cancellationToken = default) =>
        OpenAsync(record, password, privateKey, keyPassphrase, Array.Empty<SshWorkspaceHop>(), acceptHostKey, cancellationToken);

    public Task OpenAsync(Record record, string password, string privateKey, string keyPassphrase,
        IReadOnlyList<SshWorkspaceHop> jumps,
        Action<string> acceptHostKey, CancellationToken cancellationToken = default)
        => OpenAsync(record, password, privateKey, keyPassphrase, jumps, Array.Empty<SshForwardTemplate>(), acceptHostKey, cancellationToken);

    public async Task OpenAsync(Record record, string password, string privateKey, string keyPassphrase,
        IReadOnlyList<SshWorkspaceHop> jumps, IReadOnlyList<SshForwardTemplate> forwards,
        Action<string> acceptHostKey, CancellationToken cancellationToken = default)
    {
        if (record.Kind != Backend.RdpKind || string.IsNullOrWhiteSpace(record.Username)
            || (string.IsNullOrEmpty(password) && string.IsNullOrEmpty(privateKey)))
            throw new SshWorkspaceException("SSH_CREDENTIALS_MISSING", "SSH 终端和文件互传需要远程桌面连接中的用户名，以及密码或 SSH 私钥。");
        if (jumps.Count > 8) throw new SshWorkspaceException("SSH_JUMP_LIMIT", "SSH 跳板机最多支持 8 台。");
        if (Opener is null) throw new SshWorkspaceException("SSH_UI_UNAVAILABLE", "当前窗口无法打开 SSH 工作台。");
        string host = record.Host.Trim();
        string pin = record.SshHostKey ?? "";
        ISshWorkspaceSession session;
        try
        {
            // This method is awaited by both the desktop bridge and the Linux client
            // through synchronous wrappers. Never resume on the caller's UI context:
            // the desktop request pump must not be needed to finish an SSH handshake.
            session = _forwardFactory is not null
                ? await _forwardFactory(host, 22, record.Username, password, pin, forwards, acceptHostKey, cancellationToken).ConfigureAwait(false)
                : _jumpFactory is not null
                ? await _jumpFactory(host, 22, record.Username, password, pin, jumps, acceptHostKey, cancellationToken).ConfigureAwait(false)
                : _factory is null
                    ? await Task.Run(() => Connect(host, 22, record.Username, password, privateKey, keyPassphrase, pin, jumps, forwards, acceptHostKey, cancellationToken), cancellationToken).ConfigureAwait(false)
                    : await _factory(host, 22, record.Username, password, pin, acceptHostKey, cancellationToken).ConfigureAwait(false);
        }
        catch (SshWorkspaceException ex)
        {
            _log("SSH-WORKSPACE connect failed host=" + host + " code=" + ex.Code);
            throw;
        }
        catch (Exception ex) when (ex is SshAuthenticationException or AuthenticationException)
        {
            _log("SSH-WORKSPACE authentication failed host=" + host + " type=" + ex.GetType().Name);
            throw new SshWorkspaceException("SSH_AUTH_FAILED", "SSH 登录失败，请检查设备上的用户名以及密码或私钥。");
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException or SshOperationTimeoutException or OperationCanceledException)
        {
            _log("SSH-WORKSPACE connect timed out host=" + host + " type=" + ex.GetType().Name);
            throw new SshWorkspaceException("SSH_CONNECT_FAILED", "无法连接设备的 SSH 服务（端口 22），请检查网络或稍后重试。");
        }
        catch (Exception ex)
        {
            _log("SSH-WORKSPACE connect failed host=" + host + " type=" + ex.GetType().Name + ": " + ex.Message);
            throw new SshWorkspaceException("SSH_CONNECT_FAILED", "无法建立 SSH 连接，请检查设备连接后重试。");
        }
        try
        {
            Opener(session);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    internal static AuthenticationMethod BuildAuthentication(string username, string password, string privateKey, string keyPassphrase)
    {
        if (string.IsNullOrEmpty(privateKey)) return new PasswordAuthenticationMethod(username, password);
        return new PrivateKeyAuthenticationMethod(username, LoadPrivateKey(privateKey, keyPassphrase));
    }

    private static PrivateKeyFile LoadPrivateKey(string privateKey, string keyPassphrase)
    {
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(privateKey);
            return new PrivateKeyFile(new MemoryStream(bytes, writable: false),
                string.IsNullOrEmpty(keyPassphrase) ? null : keyPassphrase);
        }
        catch (Exception)
        {
            // Library parse errors can include fragments of the input. Never log them.
            throw new SshWorkspaceException("SSH_KEY_INVALID", "无法读取 SSH 私钥，请检查私钥文件格式与口令。");
        }
    }

    internal static void ValidatePrivateKey(string privateKey, string keyPassphrase)
    {
        var key = LoadPrivateKey(privateKey, keyPassphrase);
        GC.KeepAlive(key);
    }

    private ISshWorkspaceSession Connect(string host, int port, string username, string password, string privateKey, string keyPassphrase, string pin,
        IReadOnlyList<SshWorkspaceHop> jumps, IReadOnlyList<SshForwardTemplate> forwards, Action<string> acceptHostKey, CancellationToken ct)
    {
        var tunnels = new List<SshJumpTunnel>();
        string proxyHost = "";
        uint proxyPort = 0;
        try
        {
            foreach (SshWorkspaceHop hop in jumps)
            {
                ct.ThrowIfCancellationRequested();
                string label = string.IsNullOrWhiteSpace(hop.Label) ? hop.Host : hop.Label;
                _log("SSH-JUMP connecting index=" + (tunnels.Count + 1));
                SshClient jumpClient;
                try
                {
                    jumpClient = CreateClient(hop.Host, 22, hop.Username, hop.Password, hop.PrivateKey, hop.KeyPassphrase, proxyHost, proxyPort);
                    var jumpPin = new HostKeyPin(hop.HostKey);
                    jumpPin.Attach(jumpClient);
                    jumpClient.Connect();
                    if (!jumpClient.IsConnected) throw new SshException("SSH jump connection was not established.");
                    _log("SSH-JUMP authenticated index=" + (tunnels.Count + 1));
                    jumpPin.Commit(hop.AcceptHostKey);
                    var forward = new ForwardedPortDynamic("127.0.0.1", 0);
                    jumpClient.AddForwardedPort(forward);
                    forward.Start();
                    if (!forward.IsStarted || forward.BoundPort == 0) throw new SshException("SSH jump forwarding did not start.");
                    tunnels.Add(new SshJumpTunnel(jumpClient, forward));
                    _log("SSH-JUMP tunnel ready index=" + tunnels.Count);
                    proxyHost = "127.0.0.1";
                    proxyPort = forward.BoundPort;
                }
                catch (SshWorkspaceException ex) when (ex.Code is "SSH_HOST_KEY_CHANGED" or "SSH_KEY_INVALID")
                {
                    throw new SshWorkspaceException(ex.Code, "跳板机“" + label + "”：" + ex.Message);
                }
                catch (Exception ex) when (ex is SshAuthenticationException or AuthenticationException)
                {
                    throw new SshWorkspaceException("SSH_JUMP_FAILED", "跳板机“" + label + "”登录失败，请检查用户名以及密码或私钥。");
                }
                catch (SshWorkspaceException)
                {
                    throw;
                }
                catch (Exception)
                {
                    throw new SshWorkspaceException("SSH_JUMP_FAILED", "无法连接跳板机“" + label + "”，请检查地址、跳板链路与登录凭据。");
                }
            }

            var info = CreateClientInfo(host, port, username, password, privateKey, keyPassphrase, proxyHost, proxyPort);
            var client = new SshClient(info);
            _log("SSH-WORKSPACE connecting target via_jumps=" + tunnels.Count);
            var targetPin = new HostKeyPin(pin);
            targetPin.Attach(client);
            try
            {
                ct.ThrowIfCancellationRequested();
                client.Connect();
                if (!client.IsConnected) throw new SshException("SSH connection was not established.");
                _log("SSH-WORKSPACE target authenticated");
                targetPin.Commit(acceptHostKey);
                string verified = targetPin.Accepted;
                var session = new SshWorkspaceSession(client, host, port, username, password, verified, privateKey, keyPassphrase,
                    tunnels, proxyHost, (int)proxyPort, forwards);
                tunnels = new List<SshJumpTunnel>();
                return session;
            }
            catch
            {
                try { client.Dispose(); } catch { }
                throw;
            }
        }
        finally
        {
            for (int i = tunnels.Count - 1; i >= 0; i--) tunnels[i].Dispose();
        }
    }

    internal static ConnectionInfo CreateClientInfo(string host, int port, string username, string password, string privateKey, string keyPassphrase,
        string proxyHost, uint proxyPort)
    {
        AuthenticationMethod auth = BuildAuthentication(username, password, privateKey, keyPassphrase);
        ConnectionInfo info = proxyPort > 0
            ? new ConnectionInfo(host, port, username, ProxyTypes.Socks5, proxyHost, (int)proxyPort, null, null, auth)
            : new ConnectionInfo(host, port, username, auth);
        info.Timeout = TimeSpan.FromSeconds(12);
        return info;
    }

    private static SshClient CreateClient(string host, int port, string username, string password, string privateKey, string keyPassphrase,
        string proxyHost, uint proxyPort) =>
        new(CreateClientInfo(host, port, username, password, privateKey, keyPassphrase, proxyHost, proxyPort));

    private sealed class HostKeyPin
    {
        private readonly string _pin;
        public string Accepted { get; private set; }
        public bool Changed { get; private set; }

        public HostKeyPin(string pin)
        {
            _pin = pin;
            Accepted = pin;
        }

        public void Attach(SshClient client)
        {
            client.HostKeyReceived += (_, e) =>
            {
                string fp = e.FingerPrintSHA256 ?? "";
                if (fp.Length == 0) { e.CanTrust = false; return; }
                if (_pin.Length == 0)
                {
                    // TOFU is committed by Backend only after this hop authenticates.
                    Accepted = fp;
                    Changed = true;
                    e.CanTrust = true;
                    return;
                }
                e.CanTrust = string.Equals(_pin, fp, StringComparison.Ordinal);
                if (!e.CanTrust) throw new SshWorkspaceException("SSH_HOST_KEY_CHANGED", "设备 SSH 主机密钥发生变化，已拒绝连接。请先核实设备身份。");
            };
        }

        public void Commit(Action<string> acceptHostKey)
        {
            if (Changed) acceptHostKey(Accepted);
        }
    }
}

/// <summary>One SSH.NET terminal and SFTP session; no local listening sockets or subprocesses are used.</summary>
internal sealed partial class SshWorkspaceSession : ISshWorkspaceSession
{
    private readonly SshClient _client;
    private readonly string _host, _username, _password, _privateKey, _keyPassphrase;
    private readonly int _port;
    private readonly string _acceptedFingerprint;
    private readonly IReadOnlyList<SshJumpTunnel> _jumpTunnels;
    private readonly string _proxyHost;
    private readonly int _proxyPort;
    private readonly List<ForwardedPortLocal> _forwardPorts = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _sftpGate = new(1, 1);
    private readonly SemaphoreSlim _transferGate = new(1, 1);
    private CancellationTokenSource? _transferCts;
    private CancellationTokenSource? _terminalCts;
    private ShellStream? _shell;
    private SftpClient? _sftp;
    private string _home = "";
    private bool _disposed;
    private int _columns = 100, _rows = 30;

    public string Alias => _host;
    public string Host => _host;
    public string Username => _username;
    public string Home => _home;
    public event Action<byte[]>? Output;
    public event Action<string, string>? ShellClosed;

    public SshWorkspaceSession(SshClient client, string host, int port, string username, string password, string acceptedFingerprint,
        string privateKey = "", string keyPassphrase = "", IReadOnlyList<SshJumpTunnel>? jumpTunnels = null,
        string proxyHost = "", int proxyPort = 0, IReadOnlyList<SshForwardTemplate>? forwards = null)
    {
        _client = client;
        _host = host; _port = port; _username = username; _password = password; _acceptedFingerprint = acceptedFingerprint;
        _privateKey = privateKey; _keyPassphrase = keyPassphrase;
        _jumpTunnels = jumpTunnels ?? Array.Empty<SshJumpTunnel>();
        _proxyHost = proxyHost; _proxyPort = proxyPort;
        try
        {
            _sftp = ConnectSftp();
            _home = string.IsNullOrEmpty(_sftp.WorkingDirectory) ? "/" : SshWorkspacePaths.Normalize("/", _sftp.WorkingDirectory);
            StartForwards(forwards ?? Array.Empty<SshForwardTemplate>());
        }
        catch
        {
            try { _sftp?.Dispose(); } catch { }
            throw;
        }
    }

    private void StartForwards(IReadOnlyList<SshForwardTemplate> forwards)
    {
        foreach (SshForwardTemplate item in forwards)
        {
            var port = new ForwardedPortLocal("127.0.0.1", (uint)item.LocalPort, item.RemoteHost, (uint)item.RemotePort);
            try
            {
                _client.AddForwardedPort(port);
                port.Start();
                if (!port.IsStarted) throw new SshException("SSH local forwarding did not start.");
                _forwardPorts.Add(port);
            }
            catch (Exception)
            {
                try { if (port.IsStarted) port.Stop(); } catch { }
                try { _client.RemoveForwardedPort(port); } catch { }
                try { port.Dispose(); } catch { }
                foreach (ForwardedPortLocal started in _forwardPorts)
                {
                    try { started.Stop(); } catch { }
                    try { _client.RemoveForwardedPort(started); } catch { }
                    try { started.Dispose(); } catch { }
                }
                _forwardPorts.Clear();
                throw new SshWorkspaceException("SSH_FORWARD_FAILED", "无法启动本地端口转发“" + item.Name + "”（127.0.0.1:" + item.LocalPort + "）。本地端口可能已被占用。");
            }
        }
    }

    private SftpClient ConnectSftp()
    {
        var info = SshWorkspaceManager.CreateClientInfo(_host, _port, _username, _password, _privateKey, _keyPassphrase,
            _proxyHost, (uint)_proxyPort);
        var sftp = new SftpClient(info);
        sftp.HostKeyReceived += (_, e) =>
        {
            e.CanTrust = string.Equals(_acceptedFingerprint, e.FingerPrintSHA256, StringComparison.Ordinal);
        };
        try
        {
            sftp.Connect();
            if (!sftp.IsConnected) throw new SshWorkspaceException("SFTP_CONNECT_FAILED", "无法建立 SFTP 文件服务连接。");
            return sftp;
        }
        catch (SshWorkspaceException) { sftp.Dispose(); throw; }
        catch (Exception) { sftp.Dispose(); throw new SshWorkspaceException("SFTP_CONNECT_FAILED", "设备未开放 SFTP 文件服务，终端仍可使用。"); }
    }

    private void EnsureOpen()
    {
        lock (_gate) { if (_disposed) throw new ObjectDisposedException(nameof(SshWorkspaceSession)); }
    }

    public async Task StartTerminalAsync(int cols, int rows, CancellationToken cancellationToken)
    {
        EnsureOpen();
        // SSH.NET's shell creation is synchronous. Run it off the UI thread so a
        // slow or unresponsive channel cannot freeze the native window and its
        // close button; keep the open/dispose guards around the shared session.
        await Task.Run(() =>
        {
            EnsureOpen();
            ShellStream shell;
            CancellationToken terminalToken;
            lock (_gate)
            {
                if (_terminalCts is not null) return;
                (_columns, _rows) = ClampSize(cols, rows);
                shell = _client.CreateShellStream("xterm-256color", (uint)_columns, (uint)_rows, 0, 0, 32768);
                _shell = shell;
                _terminalCts = new CancellationTokenSource();
                terminalToken = _terminalCts.Token;
            }
            _ = Task.Run(() => ReadShellAsync(shell, terminalToken));
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task ReadShellAsync(ShellStream shell, CancellationToken ct)
    {
        byte[] buffer = new byte[16384];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await shell.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (n <= 0) break;
                Output?.Invoke(buffer.AsSpan(0, n).ToArray());
            }
            ShellClosed?.Invoke("closed", "SSH 会话已结束。");
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { ShellClosed?.Invoke("error", "SSH 终端连接已断开：" + ex.Message); }
    }

    private static (int cols, int rows) ClampSize(int cols, int rows)
        => (Math.Clamp(cols <= 0 ? 100 : cols, 20, 500), Math.Clamp(rows <= 0 ? 30 : rows, 5, 200));

    public async Task SendInputAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        EnsureOpen();
        if (bytes.Length == 0) return;
        if (bytes.Length > 1024 * 1024) throw new SshWorkspaceException("INPUT_TOO_LARGE", "终端输入片段过大。");
        ShellStream? shell;
        lock (_gate) { shell = _shell; }
        if (shell is null) throw new SshWorkspaceException("TERMINAL_NOT_READY", "SSH 终端尚未就绪。");
        await shell.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await shell.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public void ResizeTerminal(int cols, int rows)
    {
        EnsureOpen();
        lock (_gate)
        {
            (_columns, _rows) = ClampSize(cols, rows);
            if (_shell is not null) _shell.ChangeWindowSize((uint)_columns, (uint)_rows, 0, 0);
        }
    }

    private Task<T> SftpAsync<T>(Func<SftpClient, CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        return RunSftp(async sftp =>
        {
            return await operation(sftp, ct).ConfigureAwait(false);
        }, ct);
    }

    private async Task<T> RunSftp<T>(Func<SftpClient, Task<T>> operation, CancellationToken ct)
    {
        EnsureOpen();
        await _sftpGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureOpen();
            SftpClient sftp = _sftp!;
            return await operation(sftp).ConfigureAwait(false);
        }
        catch (SshWorkspaceException) { throw; }
        catch (Exception ex) when (ex is SftpPathNotFoundException or FileNotFoundException or DirectoryNotFoundException)
        {
            throw new SshWorkspaceException("PATH_NOT_FOUND", "远端路径不存在。");
        }
        catch (Exception ex) when (ex is SftpPermissionDeniedException or UnauthorizedAccessException)
        {
            throw new SshWorkspaceException("PERMISSION_DENIED", "远端没有权限执行该操作。");
        }
        catch (Exception ex) when (ex is OperationCanceledException && ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            throw new SshWorkspaceException("SFTP_FAILED", "远端文件操作失败：" + ex.Message);
        }
        finally { _sftpGate.Release(); }
    }

    private static async Task<List<ISftpFile>> ReadDirectoryAsync(SftpClient sftp, string path, CancellationToken ct)
    {
        var result = new List<ISftpFile>();
        await foreach (ISftpFile item in sftp.ListDirectoryAsync(path, ct).ConfigureAwait(false))
            result.Add(item);
        return result;
    }

    public async Task<SshListResult> ListAsync(string? path, CancellationToken ct)
    {
        EnsureOpen();
        string target = SshWorkspacePaths.Normalize(_home, path);
        // ListDirectory on "." follows the server's login directory and gives real absolute paths.
        var items = await RunSftp(sftp => ReadDirectoryAsync(sftp, target, ct), ct).ConfigureAwait(false);
        var entries = new List<SshWorkspaceEntry>();
        foreach (ISftpFile item in items)
        {
            if (item.Name == "." || item.Name == "..") continue;
            entries.Add(new SshWorkspaceEntry
            {
                Name = item.Name,
                Path = SshWorkspacePaths.Combine(target, item.Name),
                IsDir = item.IsDirectory,
                IsSymlink = item.IsSymbolicLink,
                IsFile = item.IsRegularFile,
                Size = item.IsRegularFile ? item.Length : 0,
                Modified = new DateTimeOffset(item.LastWriteTimeUtc).ToUnixTimeSeconds()
            });
        }
        entries.Sort((a, b) =>
        {
            int group = b.IsDir.CompareTo(a.IsDir);
            return group != 0 ? group : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        return new SshListResult { Path = target, Home = _home, Parent = SshWorkspacePaths.Parent(target), Entries = entries };
    }

    public async Task MakeDirectoryAsync(string parent, string name, CancellationToken ct)
    {
        string target = SshWorkspacePaths.Combine(SshWorkspacePaths.Normalize(_home, parent), name.Trim());
        bool exists = await RunSftp(s => s.ExistsAsync(target, ct), ct).ConfigureAwait(false);
        if (exists) throw new SshWorkspaceException("PATH_EXISTS", "同名文件或文件夹已存在。");
        await RunSftp(async s => { await s.CreateDirectoryAsync(target, ct).ConfigureAwait(false); return true; }, ct).ConfigureAwait(false);
    }

    public async Task RenameAsync(string path, string newName, CancellationToken ct)
    {
        string source = SshWorkspacePaths.Normalize(_home, path);
        SshWorkspacePaths.EnsureMutable(source, _home);
        string target = SshWorkspacePaths.Combine(SshWorkspacePaths.Parent(source), newName.Trim());
        if (source == target) return;
        bool exists = await RunSftp(s => s.ExistsAsync(target, ct), ct).ConfigureAwait(false);
        if (exists) throw new SshWorkspaceException("PATH_EXISTS", "目标名称已存在。");
        await RunSftp(async s => { await s.RenameFileAsync(source, target, ct).ConfigureAwait(false); return true; }, ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string path, bool recursive, CancellationToken ct)
    {
        string target = SshWorkspacePaths.Normalize(_home, path);
        SshWorkspacePaths.EnsureMutable(target, _home);
        SftpFileAttributes attrs = await RunSftp(s => s.GetAttributesAsync(target, ct), ct).ConfigureAwait(false);
        if (attrs.IsDirectory && !attrs.IsSymbolicLink)
        {
            if (!recursive) throw new SshWorkspaceException("DIRECTORY_DELETE_CONFIRMATION", "删除文件夹需要确认将同时删除其中的内容。");
            await DeleteTreeAsync(target, ct).ConfigureAwait(false);
        }
        else
        {
            await RunSftp(async s => { await s.DeleteFileAsync(target, ct).ConfigureAwait(false); return true; }, ct).ConfigureAwait(false);
        }
    }

    private async Task DeleteTreeAsync(string directory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var children = await RunSftp(s => ReadDirectoryAsync(s, directory, ct), ct).ConfigureAwait(false);
        foreach (ISftpFile child in children)
        {
            if (child.Name == "." || child.Name == "..") continue;
            string path = SshWorkspacePaths.Combine(directory, child.Name);
            if (child.IsDirectory && !child.IsSymbolicLink) await DeleteTreeAsync(path, ct).ConfigureAwait(false);
            else await RunSftp(async s => { await s.DeleteFileAsync(path, ct).ConfigureAwait(false); return true; }, ct).ConfigureAwait(false);
        }
        await RunSftp(async s => { await s.DeleteDirectoryAsync(directory, ct).ConfigureAwait(false); return true; }, ct).ConfigureAwait(false);
    }

    public async Task UploadAsync(string localPath, string remoteDirectory, string transferId, Action<SshTransferProgress> progress, CancellationToken ct, bool verifyChecksum = false)
    {
        EnsureOpen();
        string directory = SshWorkspacePaths.Normalize(_home, remoteDirectory);
        string name = Path.GetFileName(localPath);
        if (!SshWorkspacePaths.IsValidName(name)) throw new SshWorkspaceException("INVALID_NAME", "本地文件名无法用于远端。");
        string target = SshWorkspacePaths.Combine(directory, name);
        await _transferGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _sftpGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureOpen();
                SftpClient sftp = _sftp!;
                if (await sftp.ExistsAsync(target, ct).ConfigureAwait(false))
                    throw new SshWorkspaceException("REMOTE_EXISTS", "远端已存在同名文件：" + name + "。请先重命名或删除它。");
                long length = new FileInfo(localPath).Length;
                string temp = SshWorkspacePaths.Combine(directory, ".remote-helper-" + Guid.NewGuid().ToString("N") + ".part");
                var started = new SshTransferProgress { Id = transferId, Direction = "upload", State = "started", Name = name, RemotePath = target, Total = length };
                progress(started);
                DateTime last = DateTime.MinValue;
                var reporter = new Progress<UploadFileProgressReport>(r =>
                {
                    DateTime now = DateTime.UtcNow;
                    if ((now - last).TotalMilliseconds < 80 && r.TotalBytesUploaded < (ulong)length) return;
                    last = now;
                    progress(new SshTransferProgress { Id = transferId, Direction = "upload", State = "progress", Name = name, RemotePath = target, Total = length, Done = (long)Math.Min((ulong)Math.Max(0, length), r.TotalBytesUploaded) });
                });
                bool published = false;
                try
                {
                    await using (var input = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        await sftp.UploadFileAsync(input, temp, false, reporter, ct).ConfigureAwait(false);
                    }
                    ct.ThrowIfCancellationRequested();
                    if (verifyChecksum)
                    {
                        progress(new SshTransferProgress { Id = transferId, Direction = "upload", State = "verifying", Name = name, RemotePath = target, Total = length, Done = length });
                        byte[] localDigest;
                        await using (var localStream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                            localDigest = await SshTransferIntegrity.Sha256Async(localStream, ct).ConfigureAwait(false);
                        byte[] remoteDigest;
                        using (var remoteStream = sftp.OpenRead(temp))
                            remoteDigest = await SshTransferIntegrity.Sha256Async(remoteStream, ct).ConfigureAwait(false);
                        SshTransferIntegrity.EnsureMatch(localDigest, remoteDigest);
                        ct.ThrowIfCancellationRequested();
                    }
                    await sftp.RenameFileAsync(temp, target, ct).ConfigureAwait(false);
                    published = true;
                    progress(new SshTransferProgress { Id = transferId, Direction = "upload", State = "completed", Name = name, RemotePath = target, Total = length, Done = length, Verified = verifyChecksum });
                }
                finally
                {
                    if (!published)
                    {
                        try { if (await sftp.ExistsAsync(temp, CancellationToken.None).ConfigureAwait(false)) await sftp.DeleteFileAsync(temp, CancellationToken.None).ConfigureAwait(false); }
                        catch { /* best-effort cleanup; the final remote path was never touched */ }
                    }
                }
            }
            finally { _sftpGate.Release(); }
        }
        finally { _transferGate.Release(); }
    }

    public async Task DownloadAsync(string remotePath, string localPath, string transferId, Action<SshTransferProgress> progress, CancellationToken ct, bool verifyChecksum = false)
    {
        EnsureOpen();
        string source = SshWorkspacePaths.Normalize(_home, remotePath);
        string name = SshWorkspacePaths.FileName(source);
        await _transferGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _sftpGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureOpen();
                SftpClient sftp = _sftp!;
                SftpFileAttributes attrs = await sftp.GetAttributesAsync(source, ct).ConfigureAwait(false);
                if (attrs.IsDirectory && !attrs.IsSymbolicLink) throw new SshWorkspaceException("IS_DIRECTORY", "不能直接下载文件夹，请选择其中的文件。");
                long length = attrs.Size;
                string temp = localPath + ".remote-helper-" + Guid.NewGuid().ToString("N") + ".part";
                progress(new SshTransferProgress { Id = transferId, Direction = "download", State = "started", Name = name, RemotePath = source, Total = length });
                DateTime last = DateTime.MinValue;
                var reporter = new Progress<DownloadFileProgressReport>(r =>
                {
                    DateTime now = DateTime.UtcNow;
                    if ((now - last).TotalMilliseconds < 80 && r.TotalBytesDownloaded < (ulong)length) return;
                    last = now;
                    progress(new SshTransferProgress { Id = transferId, Direction = "download", State = "progress", Name = name, RemotePath = source, Total = length, Done = (long)Math.Min((ulong)Math.Max(0, length), r.TotalBytesDownloaded) });
                });
                bool published = false;
                try
                {
                    await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        await sftp.DownloadFileAsync(source, output, reporter, ct).ConfigureAwait(false);
                        await output.FlushAsync(ct).ConfigureAwait(false);
                    }
                    ct.ThrowIfCancellationRequested();
                    if (verifyChecksum)
                    {
                        progress(new SshTransferProgress { Id = transferId, Direction = "download", State = "verifying", Name = name, RemotePath = source, Total = length, Done = length });
                        byte[] remoteDigest;
                        using (var remoteStream = sftp.OpenRead(source))
                            remoteDigest = await SshTransferIntegrity.Sha256Async(remoteStream, ct).ConfigureAwait(false);
                        byte[] localDigest;
                        await using (var localStream = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                            localDigest = await SshTransferIntegrity.Sha256Async(localStream, ct).ConfigureAwait(false);
                        SshTransferIntegrity.EnsureMatch(localDigest, remoteDigest);
                        ct.ThrowIfCancellationRequested();
                    }
                    File.Move(temp, localPath, true);
                    published = true;
                    progress(new SshTransferProgress { Id = transferId, Direction = "download", State = "completed", Name = name, RemotePath = source, Total = length, Done = length, Verified = verifyChecksum });
                }
                finally
                {
                    if (!published) { try { File.Delete(temp); } catch { } }
                }
            }
            finally { _sftpGate.Release(); }
        }
        finally { _transferGate.Release(); }
    }

    public void CancelTransfer()
    {
        lock (_gate)
        {
            try { _transferCts?.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public CancellationToken BeginTransfer()
    {
        lock (_gate)
        {
            _transferCts?.Dispose();
            _transferCts = new CancellationTokenSource();
            return _transferCts.Token;
        }
    }

    public void EndTransfer()
    {
        lock (_gate)
        {
            _transferCts?.Dispose();
            _transferCts = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _transferCts?.Cancel(); } catch { }
            try { _terminalCts?.Cancel(); } catch { }
            try { _shell?.Dispose(); } catch { }
            foreach (ForwardedPortLocal port in _forwardPorts)
            {
                try { port.Stop(); } catch { }
                try { _client.RemoveForwardedPort(port); } catch { }
                try { port.Dispose(); } catch { }
            }
            _forwardPorts.Clear();
            try { _sftp?.Dispose(); } catch { }
            try { _client.Dispose(); } catch { }
            for (int i = _jumpTunnels.Count - 1; i >= 0; i--) _jumpTunnels[i].Dispose();
            _terminalCts?.Dispose();
            _transferCts?.Dispose();
            _sftpGate.Dispose();
            _transferGate.Dispose();
        }
    }
}
