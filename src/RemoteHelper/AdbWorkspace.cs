using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace RemoteHelper;

/// <summary>
/// Workspace over the bundled ADB executable. The device needs no SSH server or new software:
/// terminal is ADB's forced PTY and file transfers use `cat` streams plus atomic staging.
/// One instance belongs to one native window and owns only its own child processes.
/// </summary>
internal sealed class AdbWorkspaceSession : ISshWorkspaceSession
{
    private readonly string _adb, _serial, _alias;
    private readonly Action<string> _log;
    private readonly object _sync = new();
    private Process? _terminal;
    private CancellationTokenSource? _transferCts;
    private bool _disposed;
    private int _cols = 100, _rows = 30;

    public string Transport => "adb";
    public string Alias => _alias;
    public string Host => _serial;
    public string Username => "root (ADB)";
    // /userdata is the large, user-facing partition on the RK Buildroot systems.
    public string Home => "/userdata";
    public event Action<byte[]>? Output;
    public event Action<string, string>? ShellClosed;

    public AdbWorkspaceSession(string adb, string serial, string alias, Action<string> log)
    {
        _adb = adb; _serial = serial; _alias = string.IsNullOrWhiteSpace(alias) ? serial : alias; _log = log;
    }

    private static string Q(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";
    private static bool IsHexDigest(string value) => value.Length == 64 && value.All(c => Uri.IsHexDigit(c));

    private Process Spawn(params string[] arguments)
    {
        lock (_sync) { if (_disposed) throw new SshWorkspaceException("DEVICE_CONNECTION_LOST", "工作台已经关闭。"); }
        var start = new ProcessStartInfo
        {
            FileName = _adb, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("-s"); start.ArgumentList.Add(_serial);
        foreach (string arg in arguments) start.ArgumentList.Add(arg);
        try { return Process.Start(start) ?? throw new InvalidOperationException("adb did not start"); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new SshWorkspaceException("ADB_UNAVAILABLE", "无法启动内置 ADB 工具，请重新打开工作台。");
        }
    }

    private static void KillQuietly(Process process)
    {
        try { if (!process.HasExited) process.Kill(true); } catch { }
    }

    private async Task<(int ExitCode, string StdOut, string StdErr)> RunTextAsync(string command, CancellationToken ct)
    {
        using Process process = Spawn("shell", command);
        return await FinishTextAsync(process, ct).ConfigureAwait(false);
    }

    private async Task<(int ExitCode, string StdOut, string StdErr)> RunRawAsync(CancellationToken ct, params string[] arguments)
    {
        using Process process = Spawn(arguments);
        return await FinishTextAsync(process, ct).ConfigureAwait(false);
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> FinishTextAsync(Process process, CancellationToken ct)
    {
        Task<string> output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using CancellationTokenRegistration cancel = ct.Register(() => KillQuietly(process));
        try { await process.WaitForExitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { KillQuietly(process); throw; }
        return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }

    private async Task<string> ShellOkAsync(string command, CancellationToken ct)
    {
        var result = await RunTextAsync(command, ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            _log("ADB-WORKSPACE command failed exit=" + result.ExitCode);
            throw new SshWorkspaceException("SSH_OPERATION_FAILED", "RK 设备拒绝了文件操作，请确认路径仍然存在且有足够权限。");
        }
        return result.StdOut.Replace("\r", "");
    }

    private string Normalize(string? path) => SshWorkspacePaths.Normalize(Home, path);

    private async Task<string> RemoteDigestAsync(string path, CancellationToken ct)
    {
        string output = await ShellOkAsync("sha256sum -- " + Q(path), ct).ConfigureAwait(false);
        string token = output.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (!IsHexDigest(token)) throw new SshWorkspaceException("SSH_OPERATION_FAILED", "RK 设备无法返回 SHA-256 摘要，请确认设备带 sha256sum 工具。");
        return token.ToLowerInvariant();
    }

    public Task StartTerminalAsync(int cols, int rows, CancellationToken cancellationToken)
    {
        if (cols > 0) _cols = Math.Clamp(cols, 20, 300);
        if (rows > 0) _rows = Math.Clamp(rows, 5, 120);
        Process process;
        lock (_sync)
        {
            if (_disposed) throw new SshWorkspaceException("DEVICE_CONNECTION_LOST", "工作台已经关闭。");
            if (_terminal is not null) return Task.CompletedTask;
            process = Spawn("shell", "-tt", $"export TERM=xterm-256color; stty rows {_rows} cols {_cols} 2>/dev/null; exec /bin/sh");
            _terminal = process;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var buffer = new byte[16384];
                while (true)
                {
                    int read = await process.StandardOutput.BaseStream.ReadAsync(buffer).ConfigureAwait(false);
                    if (read <= 0) break;
                    Output?.Invoke(buffer[..read]);
                }
                string state = process.HasExited && process.ExitCode == 0 ? "closed" : "error";
                ShellClosed?.Invoke(state, state == "closed" ? "" : "ADB 终端会话已断开。");
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { ShellClosed?.Invoke("closed", ""); }
            finally { KillQuietly(process); process.Dispose(); lock (_sync) { if (ReferenceEquals(_terminal, process)) _terminal = null; } }
        });
        return Task.CompletedTask;
    }

    public async Task SendInputAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        Process process;
        lock (_sync) process = _terminal ?? throw new SshWorkspaceException("TERMINAL_NOT_READY", "ADB 终端尚未就绪。");
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw new SshWorkspaceException("TERMINAL_NOT_READY", "ADB 终端已经断开。");
        }
    }

    // ADB's forced PTY is created at the initial dimensions. VTE fit events must not
    // send shell control bytes or restart the session just because the window resized.
    public void ResizeTerminal(int cols, int rows) { }

    public async Task<SshListResult> ListAsync(string? path, CancellationToken cancellationToken)
    {
        string directory = Normalize(path);
        if (directory != "/") await ShellOkAsync("test -d " + Q(directory), cancellationToken).ConfigureAwait(false);
        string command = "for f in " + Q(directory == "/" ? "/" : directory + "/") + "* " + Q(directory == "/" ? "/" : directory + "/") + ".[!.]* " + Q(directory == "/" ? "/" : directory + "/") + "..?*; do [ -e \"$f\" ] || [ -L \"$f\" ] || continue; stat -c '%f %s %Y %n' \"$f\" 2>/dev/null || true; done";
        string output = await ShellOkAsync(command, cancellationToken).ConfigureAwait(false);
        var result = new SshListResult { Path = directory, Home = Home, Parent = SshWorkspacePaths.Parent(directory) };
        foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] fields = line.Split(' ', 4);
            if (fields.Length != 4 || !long.TryParse(fields[0], System.Globalization.NumberStyles.HexNumber, null, out long mode)
                || !long.TryParse(fields[1], out long size) || !long.TryParse(fields[2], out long modified) || fields[3].Length == 0) continue;
            string name = fields[3];
            int slash = name.LastIndexOf('/');
            if (slash >= 0) name = name[(slash + 1)..];
            if (name is "." or "..") continue;
            int kind = (int)(mode & 0xF000);
            bool link = kind == 0xA000, dir = kind == 0x4000, file = kind == 0x8000;
            if (!link && !dir && !file) continue;
            result.Entries.Add(new SshWorkspaceEntry { Name = name, Path = SshWorkspacePaths.Combine(directory, name), IsDir = dir, IsFile = file, IsSymlink = link, Size = size, Modified = modified });
        }
        result.Entries.Sort((a, b) => a.IsDir != b.IsDir ? (a.IsDir ? -1 : 1) : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return result;
    }

    public async Task MakeDirectoryAsync(string parent, string name, CancellationToken cancellationToken)
    {
        string directory = Normalize(parent), target = SshWorkspacePaths.Combine(directory, name);
        await ShellOkAsync("mkdir -- " + Q(target), cancellationToken).ConfigureAwait(false);
    }

    public async Task RenameAsync(string path, string newName, CancellationToken cancellationToken)
    {
        string source = Normalize(path), target = SshWorkspacePaths.Combine(SshWorkspacePaths.Parent(source), newName);
        SshWorkspacePaths.EnsureMutable(source, Home);
        await ShellOkAsync("test ! -e " + Q(target) + " && mv -- " + Q(source) + " " + Q(target), cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string path, bool recursive, CancellationToken cancellationToken)
    {
        string target = Normalize(path);
        SshWorkspacePaths.EnsureMutable(target, Home);
        await ShellOkAsync((recursive ? "rm -rf -- " : "rm -f -- ") + Q(target), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// ADB's own push protocol moves the bytes; staging keeps the original target invisible
    /// until the optional digest has been checked. Cancelling kills adb and removes staging.
    /// </summary>
    public async Task UploadAsync(string localPath, string remoteDirectory, string transferId, Action<SshTransferProgress> progress, CancellationToken ct, bool verifyChecksum = false)
    {
        string directory = Normalize(remoteDirectory), name = Path.GetFileName(localPath);
        if (!SshWorkspacePaths.IsValidName(name)) throw new SshWorkspaceException("INVALID_NAME", "本地文件名无法用于远端。");
        string target = SshWorkspacePaths.Combine(directory, name);
        long length = new FileInfo(localPath).Length;
        await ShellOkAsync("test ! -e " + Q(target) + " && test ! -L " + Q(target), ct).ConfigureAwait(false);
        string temp = SshWorkspacePaths.Combine(directory, ".remote-helper-" + Guid.NewGuid().ToString("N") + ".part");
        progress(new SshTransferProgress { Id = transferId, Direction = "upload", State = "started", Name = name, RemotePath = target, Total = length });
        bool published = false;
        try
        {
            var moved = await RunRawAsync(ct, "push", localPath, temp).ConfigureAwait(false);
            if (moved.ExitCode != 0)
            {
                _log("ADB-WORKSPACE push failed exit=" + moved.ExitCode);
                throw new SshWorkspaceException("SSH_OPERATION_FAILED", "ADB 上传失败，请检查 RK 目录权限和剩余空间。");
            }
            ct.ThrowIfCancellationRequested();
            if (verifyChecksum)
            {
                progress(new SshTransferProgress { Id = transferId, Direction = "upload", State = "verifying", Name = name, RemotePath = target, Total = length, Done = length });
                string remote = await RemoteDigestAsync(temp, ct).ConfigureAwait(false);
                string localHash;
                await using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                localHash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false)).ToLowerInvariant();
                SshTransferIntegrity.EnsureMatch(Convert.FromHexString(localHash), Convert.FromHexString(remote));
                ct.ThrowIfCancellationRequested();
            }
            await ShellOkAsync("mv -- " + Q(temp) + " " + Q(target), ct).ConfigureAwait(false);
            published = true;
            progress(new SshTransferProgress { Id = transferId, Direction = "upload", State = "completed", Name = name, RemotePath = target, Total = length, Done = length, Verified = verifyChecksum });
        }
        finally
        {
            if (!published)
            {
                try { await RunTextAsync("rm -f -- " + Q(temp), CancellationToken.None).ConfigureAwait(false); } catch { }
            }
        }
    }

    public async Task DownloadAsync(string remotePath, string localPath, string transferId, Action<SshTransferProgress> progress, CancellationToken ct, bool verifyChecksum = false)
    {
        string source = Normalize(remotePath), name = Path.GetFileName(localPath);
        string stat = await ShellOkAsync("stat -c '%f %s' " + Q(source), ct).ConfigureAwait(false);
        string[] meta = stat.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (meta.Length != 2 || !long.TryParse(meta[0], System.Globalization.NumberStyles.HexNumber, null, out long mode)
            || ((int)(mode & 0xF000)) != 0x8000 || !long.TryParse(meta[1], out long length))
            throw new SshWorkspaceException("INVALID_PATH", "请选择普通文件下载；RK 文件夹下载暂未开放。");
        progress(new SshTransferProgress { Id = transferId, Direction = "download", State = "started", Name = name, RemotePath = source, Total = length });
        string temp = Path.Combine(Path.GetDirectoryName(localPath)!, ".remote-helper-" + Guid.NewGuid().ToString("N") + ".part");
        bool published = false;
        try
        {
            var pulled = await RunRawAsync(ct, "pull", source, temp).ConfigureAwait(false);
            if (pulled.ExitCode != 0 || !File.Exists(temp))
            {
                _log("ADB-WORKSPACE pull failed exit=" + pulled.ExitCode);
                throw new SshWorkspaceException("SSH_OPERATION_FAILED", "ADB 下载失败，请确认 RK 文件仍然存在且本机保存目录可写。");
            }
            ct.ThrowIfCancellationRequested();
            if (verifyChecksum)
            {
                progress(new SshTransferProgress { Id = transferId, Direction = "download", State = "verifying", Name = name, RemotePath = source, Total = length, Done = length });
                string remote = await RemoteDigestAsync(source, ct).ConfigureAwait(false);
                string localHash;
                await using (var fs = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    localHash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false)).ToLowerInvariant();
                SshTransferIntegrity.EnsureMatch(Convert.FromHexString(localHash), Convert.FromHexString(remote));
                ct.ThrowIfCancellationRequested();
            }
            File.Move(temp, localPath, true); published = true;
            progress(new SshTransferProgress { Id = transferId, Direction = "download", State = "completed", Name = name, RemotePath = source, Total = length, Done = length, Verified = verifyChecksum });
        }
        finally
        {
            if (!published) { try { if (File.Exists(temp)) File.Delete(temp); } catch { } }
        }
    }

    private async Task UploadStreamingAsync(string localPath, string remoteDirectory, string transferId, Action<SshTransferProgress> progress, CancellationToken ct, bool verifyChecksum = false)
    {
        string directory = Normalize(remoteDirectory), name = Path.GetFileName(localPath);
        if (!SshWorkspacePaths.IsValidName(name)) throw new SshWorkspaceException("INVALID_NAME", "本地文件名无法用于远端。");
        string target = SshWorkspacePaths.Combine(directory, name);
        long length = new FileInfo(localPath).Length;
        await ShellOkAsync("test ! -e " + Q(target) + " && test ! -L " + Q(target), ct).ConfigureAwait(false);
        string temp = SshWorkspacePaths.Combine(directory, ".remote-helper-" + Guid.NewGuid().ToString("N") + ".part");
        progress(new SshTransferProgress { Id = transferId, Direction = "upload", State = "started", Name = name, RemotePath = target, Total = length });
        bool published = false;
        try
        {
            using Process process = Spawn("shell", "cat > " + Q(temp));
            Task<string> err = process.StandardError.ReadToEndAsync(CancellationToken.None);
            Task<string> outText = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            using CancellationTokenRegistration cancel = ct.Register(() => KillQuietly(process));
            long done = 0; DateTime last = DateTime.MinValue;
            try
            {
                await using var input = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                byte[] buffer = new byte[65536];
                while (true)
                {
                    int read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read == 0) break;
                    await process.StandardInput.BaseStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    done += read;
                    DateTime now = DateTime.UtcNow;
                    if ((now - last).TotalMilliseconds >= 80)
                    {
                        last = now;
                        progress(new SshTransferProgress { Id = transferId, Direction = "upload", State = "progress", Name = name, RemotePath = target, Total = length, Done = done });
                    }
                }
                await process.StandardInput.BaseStream.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { KillQuietly(process); throw; }
            catch (IOException)
            {
                KillQuietly(process);
                try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                string detail = (await err.ConfigureAwait(false)).Trim();
                _log("ADB-WORKSPACE upload pipe closed: " + detail);
                throw new SshWorkspaceException("SSH_OPERATION_FAILED", "写入 RK 设备失败（传输通道提前关闭）" + (detail.Length > 0 ? "：" + detail : "。请确认目录权限和剩余空间。"));
            }
            try { process.StandardInput.Close(); } catch { }
            try { await process.WaitForExitAsync(ct).ConfigureAwait(false); } catch (OperationCanceledException) { KillQuietly(process); throw; }
            await err.ConfigureAwait(false);
            await outText.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new SshWorkspaceException("SSH_OPERATION_FAILED", "写入 RK 设备失败，请检查目录权限和剩余空间。");
            ct.ThrowIfCancellationRequested();
            if (verifyChecksum)
            {
                progress(new SshTransferProgress { Id = transferId, Direction = "upload", State = "verifying", Name = name, RemotePath = target, Total = length, Done = length });
                string remote = await RemoteDigestAsync(temp, ct).ConfigureAwait(false);
                string local;
                await using (var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    local = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false)).ToLowerInvariant();
                SshTransferIntegrity.EnsureMatch(Convert.FromHexString(local), Convert.FromHexString(remote));
                ct.ThrowIfCancellationRequested();
            }
            await ShellOkAsync("mv -- " + Q(temp) + " " + Q(target), ct).ConfigureAwait(false);
            published = true;
            progress(new SshTransferProgress { Id = transferId, Direction = "upload", State = "completed", Name = name, RemotePath = target, Total = length, Done = length, Verified = verifyChecksum });
        }
        finally
        {
            if (!published) { try { await RunTextAsync("rm -f -- " + Q(temp), CancellationToken.None).ConfigureAwait(false); } catch { } }
        }
    }

    private async Task DownloadStreamingAsync(string remotePath, string localPath, string transferId, Action<SshTransferProgress> progress, CancellationToken ct, bool verifyChecksum = false)
    {
        string source = Normalize(remotePath), name = Path.GetFileName(localPath);
        string stat = await ShellOkAsync("stat -c '%f %s' " + Q(source), ct).ConfigureAwait(false);
        string[] meta = stat.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (meta.Length != 2 || !long.TryParse(meta[0], System.Globalization.NumberStyles.HexNumber, null, out long mode)
            || ((int)(mode & 0xF000)) != 0x8000 || !long.TryParse(meta[1], out long length))
            throw new SshWorkspaceException("INVALID_PATH", "请选择普通文件下载；RK 文件夹下载暂未开放。");
        progress(new SshTransferProgress { Id = transferId, Direction = "download", State = "started", Name = name, RemotePath = source, Total = length });
        string temp = Path.Combine(Path.GetDirectoryName(localPath)!, ".remote-helper-" + Guid.NewGuid().ToString("N") + ".part");
        bool published = false;
        try
        {
            using (Process process = Spawn("exec-out", "cat " + Q(source)))
            {
                Task<string> err = process.StandardError.ReadToEndAsync(CancellationToken.None);
                using CancellationTokenRegistration cancel = ct.Register(() => KillQuietly(process));
                long done = 0; DateTime last = DateTime.MinValue;
                try
                {
                    await using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    byte[] buffer = new byte[65536];
                    while (true)
                    {
                        int read = await process.StandardOutput.BaseStream.ReadAsync(buffer, ct).ConfigureAwait(false);
                        if (read == 0) break;
                        await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        done += read;
                        DateTime now = DateTime.UtcNow;
                        if ((now - last).TotalMilliseconds >= 80) { last = now; progress(new SshTransferProgress { Id = transferId, Direction = "download", State = "progress", Name = name, RemotePath = source, Total = length, Done = done }); }
                    }
                    await output.FlushAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { KillQuietly(process); throw; }
                try { await process.WaitForExitAsync(ct).ConfigureAwait(false); } catch (OperationCanceledException) { KillQuietly(process); throw; }
                if (process.ExitCode != 0) throw new SshWorkspaceException("SSH_OPERATION_FAILED", "读取 RK 设备文件失败，请确认文件仍然存在。");
            }
            if (verifyChecksum)
            {
                progress(new SshTransferProgress { Id = transferId, Direction = "download", State = "verifying", Name = name, RemotePath = source, Total = length, Done = length });
                string remote = await RemoteDigestAsync(source, ct).ConfigureAwait(false);
                string local;
                await using (var fs = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    local = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false)).ToLowerInvariant();
                SshTransferIntegrity.EnsureMatch(Convert.FromHexString(local), Convert.FromHexString(remote));
                ct.ThrowIfCancellationRequested();
            }
            File.Move(temp, localPath, true); published = true;
            progress(new SshTransferProgress { Id = transferId, Direction = "download", State = "completed", Name = name, RemotePath = source, Total = length, Done = length, Verified = verifyChecksum });
        }
        finally { if (!published) { try { if (File.Exists(temp)) File.Delete(temp); } catch { } } }
    }

    public Task DownloadDirectoryAsync(string remotePath, string localParentDirectory, string transferId, Action<SshTransferProgress> progress, CancellationToken cancellationToken)
        => throw new SshWorkspaceException("ARCHIVE_UNSUPPORTED", "ADB 文件工作台暂不打包文件夹，请逐个下载文件。");
    public Task CompressAsync(string remotePath, string archiveName, string format, string transferId, Action<SshTransferProgress> progress, CancellationToken cancellationToken)
        => throw new SshWorkspaceException("ARCHIVE_UNSUPPORTED", "ADB 文件工作台暂不压缩目录，请逐个上传或下载文件。");
    public Task ExtractAsync(string archivePath, string transferId, Action<SshTransferProgress> progress, CancellationToken cancellationToken)
        => throw new SshWorkspaceException("ARCHIVE_UNSUPPORTED", "ADB 文件工作台暂不解压归档，请在后端终端操作或使用 SSH 工作台。");

    public CancellationToken BeginTransfer()
    {
        lock (_sync)
        {
            if (_transferCts is not null) throw new SshWorkspaceException("TRANSFER_BUSY", "已有文件正在处理，请等待完成或先取消。");
            _transferCts = new CancellationTokenSource();
            return _transferCts.Token;
        }
    }

    public void EndTransfer() { lock (_sync) { _transferCts?.Dispose(); _transferCts = null; } }
    public void CancelTransfer() { lock (_sync) { try { _transferCts?.Cancel(); } catch (ObjectDisposedException) { } } }

    public void Dispose()
    {
        Process? terminal;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true; terminal = _terminal; _terminal = null;
            try { _transferCts?.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (terminal is not null) { KillQuietly(terminal); try { terminal.Dispose(); } catch { } }
    }
}
