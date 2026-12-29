using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace RemoteHelper;

// Folder transfer and archive operations use local/remote staging so a failed or cancelled
// job never leaves a partial result at the selected destination.
internal sealed partial class SshWorkspaceSession
{
    private sealed record RemoteItem(string Relative, bool IsDirectory, long Length);
    private sealed record RemotePlan(string Source, string RootName, bool IsDirectory, List<RemoteItem> Items, long Total, int Skipped);

    private sealed class TransferReporter
    {
        private readonly object _sync = new();
        private readonly Action<SshTransferProgress> _sink;
        private readonly string _id, _direction, _remotePath, _name;
        private DateTime _last = DateTime.MinValue;
        public long Total { get; set; }
        public long Done { get; set; }
        public int Skipped { get; set; }
        public string Message { get; set; } = "";

        public TransferReporter(Action<SshTransferProgress> sink, string id, string direction, string remotePath, string name, long total, int skipped)
        {
            _sink = sink; _id = id; _direction = direction; _remotePath = remotePath; _name = name; Total = total; Skipped = skipped;
        }

        public void Notify(string state, bool force = false)
        {
            lock (_sync)
            {
                DateTime now = DateTime.UtcNow;
                if (state == "progress" && !force && (now - _last).TotalMilliseconds < 80) return;
                _last = now;
                _sink(new SshTransferProgress
                {
                    Id = _id, Direction = _direction, State = state, Name = _name, RemotePath = _remotePath,
                    Total = Total, Done = Math.Min(Total, Math.Max(0, Done)), Skipped = Skipped, Message = Message
                });
            }
        }

        public void Complete() { Done = Total; Notify("completed", true); }
    }

    private async Task<RemotePlan> PlanRemoteAsync(string source, CancellationToken ct)
    {
        string name = SshWorkspacePaths.FileName(source);
        if (!SshArchiveCodec.IsPortableSegment(name))
            throw new SshWorkspaceException("ARCHIVE_UNSAFE_NAME", "名称 “" + name + "” 包含当前平台不支持的字符。");
        var items = new List<RemoteItem>();
        long total = 0;
        int skipped = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ValidateRelative(string relative)
        {
            string normalized = relative.Replace('/', '\\');
            if (!names.Add(normalized))
                throw new SshWorkspaceException("ARCHIVE_UNSAFE_NAME", "源目录中存在仅大小写不同的同名项目，无法安全打包或下载。");
        }

        return await RunSftp(async sftp =>
        {
            SftpFileAttributes rootAttrs = await sftp.GetAttributesAsync(source, ct).ConfigureAwait(false);
            if (rootAttrs.IsSymbolicLink)
                throw new SshWorkspaceException("ARCHIVE_UNSUPPORTED", "不支持直接下载、压缩或解压符号链接，请选择实际的文件或文件夹。");
            if (rootAttrs.IsDirectory)
            {
                async Task Visit(string directory, string prefix)
                {
                    var children = await ReadDirectoryAsync(sftp, directory, ct).ConfigureAwait(false);
                    foreach (ISftpFile child in children)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (child.Name is "." or "..") continue;
                        if (child.IsSymbolicLink) { skipped++; continue; }
                        string relative = prefix.Length == 0 ? child.Name : prefix + "/" + child.Name;
                        if (!SshArchiveCodec.IsPortableSegment(child.Name))
                            throw new SshWorkspaceException("ARCHIVE_UNSAFE_NAME", "文件 “" + child.Name + "” 的名称包含当前平台不支持的字符。");
                        if (items.Count >= SshArchiveCodec.MaxEntries)
                            throw new SshWorkspaceException("ARCHIVE_TOO_LARGE", "源目录中的项目数量过多，无法安全处理。");
                        ValidateRelative(relative);
                        if (child.IsDirectory)
                        {
                            items.Add(new RemoteItem(relative, true, 0));
                            await Visit(SshWorkspacePaths.Combine(directory, child.Name), relative).ConfigureAwait(false);
                        }
                        else if (child.IsRegularFile)
                        {
                            if (child.Length < 0 || total > long.MaxValue - child.Length)
                                throw new SshWorkspaceException("ARCHIVE_TOO_LARGE", "源目录总大小超出可处理范围。");
                            total += child.Length;
                            items.Add(new RemoteItem(relative, false, child.Length));
                        }
                        else { skipped++; names.Remove(relative.Replace('/', '\\')); }
                    }
                }
                await Visit(source, "").ConfigureAwait(false);
                return new RemotePlan(source, name, true, items, total, skipped);
            }
            if (!rootAttrs.IsRegularFile)
                throw new SshWorkspaceException("ARCHIVE_UNSUPPORTED", "只支持普通文件或文件夹，不能处理特殊文件。");
            if (rootAttrs.Size < 0 || rootAttrs.Size > long.MaxValue)
                throw new SshWorkspaceException("ARCHIVE_TOO_LARGE", "文件大小超出可处理范围。");
            items.Add(new RemoteItem("", false, rootAttrs.Size));
            return new RemotePlan(source, name, false, items, rootAttrs.Size, 0);
        }, ct).ConfigureAwait(false);
    }

    private static string StagingPath(string parent, string suffix) =>
        Path.Combine(parent, ".remote-helper-" + Guid.NewGuid().ToString("N") + suffix);

    // Reserve the final name atomically with an empty placeholder. Publishing later replaces
    // only this reservation; a competitor that wins the race can never be overwritten.
    private static async Task ReserveRemoteFileAsync(SftpClient sftp, string target, string code, string message, CancellationToken ct)
    {
        try
        {
            using var placeholder = await sftp.OpenAsync(target, FileMode.CreateNew, FileAccess.Write, ct).ConfigureAwait(false);
        }
        catch
        {
            ct.ThrowIfCancellationRequested();
            bool occupied = false;
            try { occupied = await sftp.ExistsAsync(target, CancellationToken.None).ConfigureAwait(false); } catch { }
            if (occupied) throw new SshWorkspaceException(code, message);
            throw;
        }
    }

    private static async Task ReserveRemoteDirectoryAsync(SftpClient sftp, string target, string code, string message, CancellationToken ct)
    {
        try { await sftp.CreateDirectoryAsync(target, ct).ConfigureAwait(false); }
        catch
        {
            ct.ThrowIfCancellationRequested();
            bool occupied = false;
            try { occupied = await sftp.ExistsAsync(target, CancellationToken.None).ConfigureAwait(false); } catch { }
            if (occupied) throw new SshWorkspaceException(code, message);
            throw;
        }
    }

    private static async Task CleanupReservedFileAsync(SftpClient sftp, string target)
    {
        try
        {
            SftpFileAttributes attrs = await sftp.GetAttributesAsync(target, CancellationToken.None).ConfigureAwait(false);
            if (attrs.IsRegularFile && !attrs.IsSymbolicLink && attrs.Size == 0)
                await sftp.DeleteFileAsync(target, CancellationToken.None).ConfigureAwait(false);
        }
        catch { /* best effort: never remove a path that no longer matches our empty reservation */ }
    }

    private static async Task CleanupReservedDirectoryAsync(SftpClient sftp, string target)
    {
        try
        {
            var children = await ReadDirectoryAsync(sftp, target, CancellationToken.None).ConfigureAwait(false);
            if (children.Count == 0)
                await sftp.DeleteDirectoryAsync(target, CancellationToken.None).ConfigureAwait(false);
        }
        catch { /* best effort: leave a populated or already-published target untouched */ }
    }

    private static string CombineRemoteRelative(string root, string relative)
    {
        if (relative.Length == 0) return root;
        foreach (string part in relative.Split('/'))
            if (!SshWorkspacePaths.IsValidName(part) || part is "." or "..")
                throw new SshWorkspaceException("INVALID_PATH", "远端相对路径无效。");
        return root == "/" ? "/" + relative : root.TrimEnd('/') + "/" + relative;
    }

    private static void CleanupLocal(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); else if (File.Exists(path)) File.Delete(path); }
        catch { /* best effort cleanup of a private staging path */ }
    }

    private static async Task DownloadPlanRawAsync(SftpClient sftp, RemotePlan plan, string contentRoot, TransferReporter reporter, CancellationToken ct)
    {
        long completed = 0;
        foreach (RemoteItem item in plan.Items)
        {
            ct.ThrowIfCancellationRequested();
            string local = item.Relative.Length == 0 ? contentRoot : SshArchiveCodec.SafeCombine(contentRoot, item.Relative);
            if (item.IsDirectory) { Directory.CreateDirectory(local); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(local)!);
            string remote = CombineRemoteRelative(plan.Source, item.Relative);
            long before = completed;
            long length = item.Length;
            var watcher = new Progress<DownloadFileProgressReport>(r =>
            {
                reporter.Done = Math.Min(reporter.Total, before + (long)Math.Min((ulong)Math.Max(0, length), r.TotalBytesDownloaded));
                reporter.Notify("progress");
            });
            await using (var output = new FileStream(local, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await sftp.DownloadFileAsync(remote, output, watcher, ct).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
            }
            completed = before + length;
            reporter.Done = completed;
            reporter.Notify("progress");
        }
    }

    public async Task DownloadDirectoryAsync(string remotePath, string localParentDirectory, string transferId, Action<SshTransferProgress> progress, CancellationToken ct)
    {
        EnsureOpen();
        string source = SshWorkspacePaths.Normalize(_home, remotePath);
        await _transferGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RemotePlan plan = await PlanRemoteAsync(source, ct).ConfigureAwait(false);
            if (!plan.IsDirectory) throw new SshWorkspaceException("NOT_DIRECTORY", "所选项目不是文件夹。");
            string? parentError = null;
            string parent;
            try
            {
                parent = Path.GetFullPath(localParentDirectory);
                if (!Directory.Exists(parent)) parentError = "本地保存位置不存在。";
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                parent = ""; parentError = "本地保存位置无效。";
            }
            if (parentError is not null) throw new SshWorkspaceException("LOCAL_IO_FAILED", parentError);
            string target = Path.Combine(parent, plan.RootName);
            if (File.Exists(target) || Directory.Exists(target))
                throw new SshWorkspaceException("PATH_EXISTS", "本地已存在同名项目：" + plan.RootName + "。请先重命名或删除它。");
            string staging = StagingPath(parent, ".part");
            var reporter = new TransferReporter(progress, transferId, "download", plan.Source, plan.RootName, plan.Total, plan.Skipped);
            reporter.Notify("started", true);
            try
            {
                Directory.CreateDirectory(staging);
                string content = SshArchiveCodec.SafeCombine(staging, plan.RootName);
                Directory.CreateDirectory(content);
                await _sftpGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    EnsureOpen();
                    await DownloadPlanRawAsync(_sftp!, plan, content, reporter, ct).ConfigureAwait(false);
                }
                finally { _sftpGate.Release(); }
                ct.ThrowIfCancellationRequested();
                if (File.Exists(target) || Directory.Exists(target))
                    throw new SshWorkspaceException("PATH_EXISTS", "本地已存在同名项目：" + plan.RootName + "。");
                Directory.Move(content, target);
                reporter.Complete();
            }
            finally
            {
                CleanupLocal(staging);
            }
        }
        catch (SshWorkspaceException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { throw MapTransferFailure(ex, ct); }
        finally { _transferGate.Release(); }
    }

    public async Task CompressAsync(string remotePath, string archiveName, string format, string transferId, Action<SshTransferProgress> progress, CancellationToken ct)
    {
        EnsureOpen();
        string source = SshWorkspacePaths.Normalize(_home, remotePath);
        string directory = SshWorkspacePaths.Parent(source);
        string tempRoot = "";
        await _transferGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RemotePlan plan = await PlanRemoteAsync(source, ct).ConfigureAwait(false);
            string finalName = SshArchiveCodec.ArchiveName(archiveName, format);
            string target = SshWorkspacePaths.Combine(directory, finalName);
            if (target == source) throw new SshWorkspaceException("INVALID_NAME", "压缩包名称不能与源项目相同。");
            SshWorkspacePaths.EnsureMutable(target, _home);
            bool exists = await RunSftp(s => s.ExistsAsync(target, ct), ct).ConfigureAwait(false);
            if (exists) throw new SshWorkspaceException("REMOTE_EXISTS", "远端已存在同名压缩包：" + finalName + "。请先重命名或删除它。");
            tempRoot = StagingPath(Path.GetTempPath(), "").TrimEnd(Path.DirectorySeparatorChar);
            string payload = Path.Combine(tempRoot, "payload");
            var reporter = new TransferReporter(progress, transferId, "compress", target, finalName, plan.Total, plan.Skipped);
            reporter.Notify("started", true);
            try
            {
                Directory.CreateDirectory(payload);
                string localRoot = SshArchiveCodec.SafeCombine(payload, plan.RootName);
                if (plan.IsDirectory) Directory.CreateDirectory(localRoot);
                await _sftpGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    EnsureOpen();
                    await DownloadPlanRawAsync(_sftp!, plan, localRoot, reporter, ct).ConfigureAwait(false);
                }
                finally { _sftpGate.Release(); }
                ct.ThrowIfCancellationRequested();
                string localArchive = Path.Combine(tempRoot, finalName);
                await Task.Run(() => SshArchiveCodec.CreateArchive(payload, localArchive, format, ct), ct).ConfigureAwait(false);
                long archiveLength = new FileInfo(localArchive).Length;
                if (plan.Total > long.MaxValue - archiveLength)
                    throw new SshWorkspaceException("ARCHIVE_TOO_LARGE", "压缩包大小超出可处理范围。");
                long baseDone = plan.Total;
                reporter.Total = plan.Total + archiveLength;
                reporter.Done = baseDone;
                reporter.Notify("progress", true);
                await _sftpGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    EnsureOpen();
                    SftpClient sftp = _sftp!;
                    if (await sftp.ExistsAsync(target, ct).ConfigureAwait(false))
                        throw new SshWorkspaceException("REMOTE_EXISTS", "远端已存在同名压缩包：" + finalName + "。");
                    string tempRemote = SshWorkspacePaths.Combine(directory, ".remote-helper-" + Guid.NewGuid().ToString("N") + ".part");
                    var watcher = new Progress<UploadFileProgressReport>(r =>
                    {
                        reporter.Done = Math.Min(reporter.Total, baseDone + (long)Math.Min((ulong)Math.Max(0, archiveLength), r.TotalBytesUploaded));
                        reporter.Notify("progress");
                    });
                    bool published = false;
                    bool reserved = false;
                    try
                    {
                        await ReserveRemoteFileAsync(sftp, target, "REMOTE_EXISTS", "远端已存在同名压缩包：" + finalName + "。请先重命名或删除它。", ct).ConfigureAwait(false);
                        reserved = true;
                        await using (var input = new FileStream(localArchive, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                            await sftp.UploadFileAsync(input, tempRemote, false, watcher, ct).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        // Explicit POSIX rename atomically replaces our own reservation, including when it is empty.
                        sftp.RenameFile(tempRemote, target, true);
                        published = true;
                        reserved = false;
                    }
                    finally
                    {
                        if (!published) { try { if (await sftp.ExistsAsync(tempRemote, CancellationToken.None).ConfigureAwait(false)) await sftp.DeleteFileAsync(tempRemote, CancellationToken.None).ConfigureAwait(false); } catch { } }
                        if (reserved) await CleanupReservedFileAsync(sftp, target).ConfigureAwait(false);
                    }
                }
                finally { _sftpGate.Release(); }
                reporter.Complete();
            }
            finally { if (tempRoot.Length > 0) CleanupLocal(tempRoot); }
        }
        catch (SshWorkspaceException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { throw MapTransferFailure(ex, ct); }
        finally { _transferGate.Release(); }
    }

    public async Task ExtractAsync(string archivePath, string transferId, Action<SshTransferProgress> progress, CancellationToken ct)
    {
        EnsureOpen();
        string source = SshWorkspacePaths.Normalize(_home, archivePath);
        string directory = SshWorkspacePaths.Parent(source);
        string archiveName = SshWorkspacePaths.FileName(source);
        string? format = SshArchiveCodec.FormatOf(archiveName);
        if (format is null) throw new SshWorkspaceException("UNSUPPORTED_ARCHIVE", "不支持此压缩格式。支持 ZIP、TAR 与 TAR.GZ。");
        string stem = SshArchiveCodec.Stem(archiveName).Trim();
        if (!SshArchiveCodec.IsPortableSegment(stem))
            throw new SshWorkspaceException("INVALID_NAME", "无法根据压缩包名称生成安全的输出文件夹名称。");
        string target = SshWorkspacePaths.Combine(directory, stem);
        SshWorkspacePaths.EnsureMutable(target, _home);
        string tempRoot = "";
        await _transferGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            SftpFileAttributes attrs = await RunSftp(s => s.GetAttributesAsync(source, ct), ct).ConfigureAwait(false);
            if (!attrs.IsRegularFile || attrs.IsSymbolicLink)
                throw new SshWorkspaceException("UNSUPPORTED_ARCHIVE", "请选择普通的 ZIP、TAR 或 TAR.GZ 文件。");
            long archiveLength = attrs.Size;
            bool exists = await RunSftp(s => s.ExistsAsync(target, ct), ct).ConfigureAwait(false);
            if (exists) throw new SshWorkspaceException("PATH_EXISTS", "解压目标文件夹已存在：" + stem + "。请先重命名或删除它。");
            tempRoot = StagingPath(Path.GetTempPath(), "").TrimEnd(Path.DirectorySeparatorChar);
            string localArchive = Path.Combine(tempRoot, archiveName);
            string extractedRoot = Path.Combine(tempRoot, "extracted");
            var reporter = new TransferReporter(progress, transferId, "extract", target, archiveName, archiveLength, 0);
            reporter.Notify("started", true);
            try
            {
                Directory.CreateDirectory(tempRoot);
                await _sftpGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    EnsureOpen();
                    await using var output = new FileStream(localArchive, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    var watcher = new Progress<DownloadFileProgressReport>(r =>
                    {
                        reporter.Done = (long)Math.Min((ulong)Math.Max(0, archiveLength), r.TotalBytesDownloaded);
                        reporter.Notify("progress");
                    });
                    await _sftp!.DownloadFileAsync(source, output, watcher, ct).ConfigureAwait(false);
                    await output.FlushAsync(ct).ConfigureAwait(false);
                }
                finally { _sftpGate.Release(); }
                ct.ThrowIfCancellationRequested();
                await Task.Run(() => SshArchiveCodec.ExtractArchive(localArchive, format, extractedRoot, ct), ct).ConfigureAwait(false);
                var nodes = SshArchiveCodec.Scan(extractedRoot, ct);
                long extractedTotal = 0;
                foreach (var node in nodes)
                {
                    if (node.IsDirectory) continue;
                    if (extractedTotal > long.MaxValue - node.Length) throw new SshWorkspaceException("ARCHIVE_TOO_LARGE", "解压后的文件总大小超出可处理范围。");
                    extractedTotal += node.Length;
                }
                if (archiveLength > long.MaxValue - extractedTotal) throw new SshWorkspaceException("ARCHIVE_TOO_LARGE", "解压后的文件总大小超出可处理范围。");
                long baseDone = archiveLength;
                reporter.Total = archiveLength + extractedTotal;
                reporter.Done = baseDone;
                reporter.Notify("progress", true);
                await _sftpGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    EnsureOpen();
                    SftpClient sftp = _sftp!;
                    if (await sftp.ExistsAsync(target, ct).ConfigureAwait(false))
                        throw new SshWorkspaceException("PATH_EXISTS", "解压目标文件夹已存在：" + stem + "。");
                    string remoteStaging = SshWorkspacePaths.Combine(directory, ".remote-helper-" + Guid.NewGuid().ToString("N") + ".part");
                    bool published = false;
                    bool reserved = false;
                    try
                    {
                        await ReserveRemoteDirectoryAsync(sftp, target, "PATH_EXISTS", "解压目标文件夹已存在：" + stem + "。", ct).ConfigureAwait(false);
                        reserved = true;
                        await sftp.CreateDirectoryAsync(remoteStaging, ct).ConfigureAwait(false);
                        long completed = 0;
                        foreach (var node in nodes)
                        {
                            ct.ThrowIfCancellationRequested();
                            string remote = CombineRemoteRelative(remoteStaging, node.Relative);
                            if (node.IsDirectory) { await sftp.CreateDirectoryAsync(remote, ct).ConfigureAwait(false); continue; }
                            long before = completed;
                            long length = node.Length;
                            var watcher = new Progress<UploadFileProgressReport>(r =>
                            {
                                reporter.Done = Math.Min(reporter.Total, baseDone + before + (long)Math.Min((ulong)Math.Max(0, length), r.TotalBytesUploaded));
                                reporter.Notify("progress");
                            });
                            await using (var input = new FileStream(node.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                                await sftp.UploadFileAsync(input, remote, false, watcher, ct).ConfigureAwait(false);
                            completed = before + length;
                            reporter.Done = Math.Min(reporter.Total, baseDone + completed);
                            reporter.Notify("progress");
                        }
                        ct.ThrowIfCancellationRequested();
                        // POSIX rename can replace an empty directory, but fails if another process put anything in it.
                        sftp.RenameFile(remoteStaging, target, true);
                        published = true;
                        reserved = false;
                    }
                    finally
                    {
                        if (!published) { try { await DeleteRemoteTreeRawAsync(sftp, remoteStaging, CancellationToken.None).ConfigureAwait(false); } catch { } }
                        if (reserved) await CleanupReservedDirectoryAsync(sftp, target).ConfigureAwait(false);
                    }
                }
                finally { _sftpGate.Release(); }
                reporter.Complete();
            }
            finally { if (tempRoot.Length > 0) CleanupLocal(tempRoot); }
        }
        catch (SshWorkspaceException) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { throw MapTransferFailure(ex, ct); }
        finally { _transferGate.Release(); }
    }

    private static async Task DeleteRemoteTreeRawAsync(SftpClient sftp, string path, CancellationToken ct)
    {
        SftpFileAttributes attrs;
        try { attrs = await sftp.GetAttributesAsync(path, ct).ConfigureAwait(false); }
        catch (SftpPathNotFoundException) { return; }
        if (attrs.IsDirectory && !attrs.IsSymbolicLink)
        {
            var children = await ReadDirectoryAsync(sftp, path, ct).ConfigureAwait(false);
            foreach (ISftpFile child in children)
            {
                if (child.Name is "." or "..") continue;
                await DeleteRemoteTreeRawAsync(sftp, SshWorkspacePaths.Combine(path, child.Name), ct).ConfigureAwait(false);
            }
            await sftp.DeleteDirectoryAsync(path, ct).ConfigureAwait(false);
        }
        else await sftp.DeleteFileAsync(path, ct).ConfigureAwait(false);
    }

    private static SshWorkspaceException MapTransferFailure(Exception ex, CancellationToken ct)
    {
        if (ex is SshWorkspaceException known) return known;
        if (ex is SftpPathNotFoundException or FileNotFoundException or DirectoryNotFoundException)
            return new SshWorkspaceException("PATH_NOT_FOUND", "文件或目录不存在。");
        if (ex is SftpPermissionDeniedException)
            return new SshWorkspaceException("PERMISSION_DENIED", "没有权限执行该文件操作。");
        if (ex is IOException or UnauthorizedAccessException)
            return new SshWorkspaceException("LOCAL_IO_FAILED", "本地暂存或保存失败：" + ex.Message);
        return new SshWorkspaceException("TRANSFER_FAILED", "文件操作失败：" + ex.Message);
    }
}
