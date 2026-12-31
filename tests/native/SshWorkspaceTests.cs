using System.Collections.Concurrent;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using RemoteHelper;

/// <summary>Workspace contract tests. Live SSH coverage is opt-in and targets one explicitly supplied host.</summary>
internal static class SshWorkspaceTests
{
    private sealed class InertSession : ISshWorkspaceSession
    {
        public string Alias => "test";
        public string Host => "test.invalid";
        public string Username => "test";
        public string Home => "/home/test";
        public bool Disposed { get; private set; }
        public event Action<byte[]>? Output { add { } remove { } }
        public event Action<string, string>? ShellClosed { add { } remove { } }
        public Task StartTerminalAsync(int cols, int rows, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendInputAsync(byte[] bytes, CancellationToken cancellationToken) => Task.CompletedTask;
        public void ResizeTerminal(int cols, int rows) { }
        public Task<SshListResult> ListAsync(string? path, CancellationToken cancellationToken) => Task.FromResult(new SshListResult());
        public Task MakeDirectoryAsync(string parent, string name, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RenameAsync(string path, string newName, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DeleteAsync(string path, bool recursive, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task UploadAsync(string localPath, string remoteDirectory, string transferId, Action<SshTransferProgress> progress, CancellationToken cancellationToken, bool verifyChecksum = false) => Task.CompletedTask;
        public Task DownloadAsync(string remotePath, string localPath, string transferId, Action<SshTransferProgress> progress, CancellationToken cancellationToken, bool verifyChecksum = false) => Task.CompletedTask;
        public Task DownloadDirectoryAsync(string remotePath, string localParentDirectory, string transferId, Action<SshTransferProgress> progress, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task CompressAsync(string remotePath, string archiveName, string format, string transferId, Action<SshTransferProgress> progress, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ExtractAsync(string archivePath, string transferId, Action<SshTransferProgress> progress, CancellationToken cancellationToken) => Task.CompletedTask;
        public CancellationToken BeginTransfer() => CancellationToken.None;
        public void EndTransfer() { }
        public void CancelTransfer() { }
        public void Dispose() => Disposed = true;
    }

    private static string Code(Action action)
    {
        try { action(); }
        catch (SshWorkspaceException ex) { return ex.Code; }
        return "NO_ERROR";
    }

    private static string Text(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    public static void RunAll(Action<string, Action> run)
    {
        run("SSH 路径：规范化、名称边界与受保护目录", () =>
        {
            const string home = "/home/orbbec";
            if (SshWorkspacePaths.Normalize(home, null) != home) throw new Exception("default home");
            if (SshWorkspacePaths.Normalize(home, "~/work/../logs/") != "/home/orbbec/logs") throw new Exception("tilde + parent");
            if (SshWorkspacePaths.Normalize(home, "/../../etc") != "/etc") throw new Exception("root clamp");
            if (SshWorkspacePaths.Combine("/", "a") != "/a" || SshWorkspacePaths.Combine("/tmp", "a") != "/tmp/a") throw new Exception("combine");
            if (SshWorkspacePaths.Parent("/home/orbbec") != "/home" || SshWorkspacePaths.Parent("/") != "/") throw new Exception("parent");
            foreach (string? bad in new[] { "", "   ", "a/b", "..", ".", "a\0b", new string('a', 256) })
                if (SshWorkspacePaths.IsValidName(bad!)) throw new Exception("invalid name accepted");
            if (Code(() => SshWorkspacePaths.Combine("/tmp", "../escape")) != "INVALID_NAME") throw new Exception("name traversal accepted");
            if (Code(() => SshWorkspacePaths.Normalize("relative", "x")) != "INVALID_HOME") throw new Exception("invalid home accepted");
            if (Code(() => SshWorkspacePaths.Normalize(home, "relative")) != "INVALID_PATH") throw new Exception("relative path accepted");
            foreach (string guarded in new[] { "/", "/etc", "/opt", "/home", home })
                if (Code(() => SshWorkspacePaths.EnsureMutable(guarded, home)) != "PROTECTED_PATH") throw new Exception("protected path allowed: " + guarded);
            if (Code(() => SshWorkspacePaths.EnsureMutable("/home/orbbec/a", home)) != "NO_ERROR") throw new Exception("regular home file rejected");
            if (Code(() => SshWorkspacePaths.EnsureMutable("/tmp/remote-helper-test", home)) != "NO_ERROR") throw new Exception("regular tmp file rejected");
        });

        run("SSH 工作台：凭据与窗口守卫、连接错误脱敏、打开失败释放", () =>
        {
            int calls = 0;
            var manager = new SshWorkspaceManager(factory: (_, _, _, _, _, _, _) => { calls++; return Task.FromResult<ISshWorkspaceSession>(new InertSession()); });
            var record = new Record { Kind = Backend.RdpKind, Host = "192.0.2.1", Username = "user" };
            manager.Opener = _ => { };
            if (Code(() => manager.OpenAsync(record, "", _ => { }).GetAwaiter().GetResult()) != "SSH_CREDENTIALS_MISSING") throw new Exception("empty password allowed");
            record.Username = " ";
            if (Code(() => manager.OpenAsync(record, "secret", _ => { }).GetAwaiter().GetResult()) != "SSH_CREDENTIALS_MISSING") throw new Exception("empty username allowed");
            record.Kind = Backend.AdbVncKind; record.Username = "user";
            if (Code(() => manager.OpenAsync(record, "secret", _ => { }).GetAwaiter().GetResult()) != "SSH_CREDENTIALS_MISSING") throw new Exception("RK allowed");
            if (calls != 0) throw new Exception("factory called before validation");

            record.Kind = Backend.RdpKind;
            manager.Opener = null;
            if (Code(() => manager.OpenAsync(record, "secret", _ => { }).GetAwaiter().GetResult()) != "SSH_UI_UNAVAILABLE") throw new Exception("missing opener allowed");
            ISshWorkspaceSession? shown = null;
            var logs = new List<string>();
            var failures = new SshWorkspaceManager(logs.Add, (_, _, _, _, _, _, _) =>
            {
                throw new SshWorkspaceException("SSH_HOST_KEY_CHANGED", "fingerprint mismatch");
            }) { Opener = session => shown = session };
            if (Code(() => failures.OpenAsync(record, "secret", _ => { }).GetAwaiter().GetResult()) != "SSH_HOST_KEY_CHANGED") throw new Exception("pin error redacted");
            if (logs.Any(line => line.Contains("secret"))) throw new Exception("password leaked to log");

            var auth = new SshWorkspaceManager(factory: (_, _, _, _, _, _, _) => Task.FromException<ISshWorkspaceSession>(new AuthenticationException("fixture"))) { Opener = _ => { } };
            if (Code(() => auth.OpenAsync(record, "secret", _ => { }).GetAwaiter().GetResult()) != "SSH_AUTH_FAILED") throw new Exception("auth error not mapped");

            var disposed = new InertSession();
            var openerFailure = new SshWorkspaceManager(factory: (_, _, _, _, _, _, _) => Task.FromResult<ISshWorkspaceSession>(disposed)) { Opener = _ => throw new InvalidOperationException("window") };
            bool threw = false;
            try { openerFailure.OpenAsync(record, "secret", _ => { }).GetAwaiter().GetResult(); } catch (InvalidOperationException) { threw = true; }
            if (!threw || !disposed.Disposed) throw new Exception("session not released when opener failed");
        });

        run("SSH 工作台：不从调用方 UI 上下文恢复，避免桌面端同步桥接死锁", () =>
        {
            var context = new NonPumpingSynchronizationContext();
            var previous = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(context);
                var manager = new SshWorkspaceManager(factory: async (_, _, _, _, _, _, _) =>
                {
                    await Task.Delay(20).ConfigureAwait(false);
                    return new InertSession();
                });
                ISshWorkspaceSession? opened = null;
                manager.Opener = session => opened = session;
                var opening = manager.OpenAsync(new Record { Kind = Backend.RdpKind, Host = "192.0.2.1", Username = "user" }, "secret", _ => { });
                var finished = opening.Wait(TimeSpan.FromSeconds(3));
                if (!finished || opened is null) throw new Exception("SSH open captured the caller synchronization context");
                if (context.PostCount != 0) throw new Exception("SSH open posted a continuation back to the caller UI");
            }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
        });

        run("SSH 归档：ZIP、TAR、TAR.GZ 往返保真，文件名与嵌套目录保持", () =>
        {
            string root = Path.Combine(Path.GetTempPath(), "remote-helper-archive-unit-" + Guid.NewGuid().ToString("N"));
            try
            {
                string content = Path.Combine(root, "payload");
                Directory.CreateDirectory(Path.Combine(content, "docs", "nested"));
                File.WriteAllBytes(Path.Combine(content, "hello.txt"), Encoding.UTF8.GetBytes("hello archive"));
                File.WriteAllBytes(Path.Combine(content, "docs", "空文件.bin"), Array.Empty<byte>());
                byte[] binary = new byte[140000];
                new Random(7411).NextBytes(binary);
                File.WriteAllBytes(Path.Combine(content, "docs", "nested", "data.bin"), binary);
                var expected = SshArchiveCodec.Scan(content, CancellationToken.None)
                    .Where(n => !n.IsDirectory).ToDictionary(n => n.Relative, n => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(n.FullPath))));
                foreach (string format in new[] { "zip", "tar", "tar.gz" })
                {
                    try
                    {
                    string name = SshArchiveCodec.ArchiveName("示例归档", format);
                    if (SshArchiveCodec.FormatOf(name) != format) throw new Exception("archive format not detected: " + format);
                    if (SshArchiveCodec.Stem(name) != "示例归档") throw new Exception("archive stem mismatch: " + format);
                    string archive = Path.Combine(root, name);
                    string extracted = Path.Combine(root, "out-" + format.Replace('.', '-'));
                    SshArchiveCodec.CreateArchive(content, archive, format, CancellationToken.None);
                    SshArchiveCodec.ExtractArchive(archive, format, extracted, CancellationToken.None);
                    var actual = SshArchiveCodec.Scan(extracted, CancellationToken.None)
                        .Where(n => !n.IsDirectory).ToDictionary(n => n.Relative, n => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(n.FullPath))));
                    if (actual.Count != expected.Count || expected.Any(pair => !actual.TryGetValue(pair.Key, out string? hash) || hash != pair.Value))
                        throw new Exception("archive roundtrip mismatch: " + format);
                    if (Code(() => SshArchiveCodec.ExtractArchive(Path.Combine(root, "missing.zip"), "zip", Path.Combine(root, "missing-out"), CancellationToken.None)) != "ARCHIVE_INVALID")
                        throw new Exception("missing archive did not fail closed");
                    }
                    catch (SshWorkspaceException ex) { throw new Exception("format " + format + ": " + ex.Code + " " + ex.Message); }
                }
                if (SshArchiveCodec.ArchiveName("demo", "zip") != "demo.zip" || Code(() => SshArchiveCodec.ArchiveName("demo", "rar")) != "UNSUPPORTED_ARCHIVE")
                    throw new Exception("archive naming contract mismatch");
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        });

        run("SSH 归档：拒绝路径穿越、链接条目、重复名称与不安全工作区名称", () =>
        {
            string root = Path.Combine(Path.GetTempPath(), "remote-helper-archive-safety-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                string evil = Path.Combine(root, "evil.zip");
                using (var zip = System.IO.Compression.ZipFile.Open(evil, System.IO.Compression.ZipArchiveMode.Create))
                {
                    var entry = zip.CreateEntry("../escaped.txt");
                    using var writer = new StreamWriter(entry.Open());
                    writer.Write("must not escape");
                }
                string evilOut = Path.Combine(root, "evil-out");
                if (Code(() => SshArchiveCodec.ExtractArchive(evil, "zip", evilOut, CancellationToken.None)) != "ARCHIVE_UNSAFE")
                    throw new Exception("zip traversal accepted");
                if (File.Exists(Path.Combine(root, "escaped.txt")) || File.Exists(Path.Combine(root, "evil-out", "escaped.txt")))
                    throw new Exception("traversal wrote outside destination");

                string link = Path.Combine(root, "link.zip");
                using (var zip = System.IO.Compression.ZipFile.Open(link, System.IO.Compression.ZipArchiveMode.Create))
                {
                    var entry = zip.CreateEntry("link");
                    entry.ExternalAttributes = unchecked(unchecked((int)0xA1FF) << 16);
                    using var writer = new StreamWriter(entry.Open());
                    writer.Write("target");
                }
                if (Code(() => SshArchiveCodec.ExtractArchive(link, "zip", Path.Combine(root, "link-out"), CancellationToken.None)) != "ARCHIVE_UNSUPPORTED")
                    throw new Exception("zip symlink accepted");

                string duplicate = Path.Combine(root, "duplicate.zip");
                using (var zip = System.IO.Compression.ZipFile.Open(duplicate, System.IO.Compression.ZipArchiveMode.Create))
                {
                    using (var writer = new StreamWriter(zip.CreateEntry("a.txt").Open())) writer.Write("1");
                    using (var writer = new StreamWriter(zip.CreateEntry("A.TXT").Open())) writer.Write("2");
                }
                if (Code(() => SshArchiveCodec.ExtractArchive(duplicate, "zip", Path.Combine(root, "duplicate-out"), CancellationToken.None)) != "ARCHIVE_INVALID")
                    throw new Exception("case-colliding entries accepted");

                foreach (string bad in new[] { "a/b.zip", "CON.zip", "bad:name.zip", "../x.zip", "CON .zip" })
                {
                    if (Code(() => SshArchiveCodec.ArchiveName(bad, "zip")) == "NO_ERROR") throw new Exception("unsafe archive name accepted: " + bad);
                }
                foreach (string bad in new[] { "../", "/abs", "a\\b", "CON", "a:b" })
                {
                    bool isDir;
                    if (Code(() => SshArchiveCodec.NormalizeRelative(bad, out isDir)) == "NO_ERROR") throw new Exception("unsafe relative path accepted: " + bad);
                }
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        });

        run("SFTP 校验：SHA-256 摘要一致才通过，任意一位不同即拒绝", () =>
        {
            byte[] content = Encoding.UTF8.GetBytes("remote-helper checksum test\n");
            using var stream = new MemoryStream(content);
            byte[] digest = SshTransferIntegrity.Sha256Async(stream, CancellationToken.None).GetAwaiter().GetResult();
            if (!digest.SequenceEqual(SHA256.HashData(content))) throw new Exception("stream hash did not match SHA-256");
            SshTransferIntegrity.EnsureMatch(digest, (byte[])digest.Clone());
            byte[] changed = (byte[])digest.Clone();
            changed[0] ^= 0x01;
            if (Code(() => SshTransferIntegrity.EnsureMatch(digest, changed)) != "TRANSFER_CHECKSUM_MISMATCH")
                throw new Exception("different digest was accepted");
        });

        if (!string.Equals(Environment.GetEnvironmentVariable("REMOTE_HELPER_SSH_E2E"), "1", StringComparison.Ordinal)) return;
        run("SSH 实机：真实 SSH 终端、SFTP 保真传输、重命名与递归清理", () =>
        {
            string host = Environment.GetEnvironmentVariable("REMOTE_HELPER_SSH_HOST") ?? "";
            string username = Environment.GetEnvironmentVariable("REMOTE_HELPER_SSH_USER") ?? "";
            string password = Environment.GetEnvironmentVariable("REMOTE_HELPER_SSH_PASSWORD") ?? "";
            if (host.Length == 0 || username.Length == 0 || password.Length == 0) throw new Exception("live SSH variables missing");
            ISshWorkspaceSession? opened = null;
            string fingerprint = "";
            string localDir = Path.Combine(Path.GetTempPath(), "remote-helper-ssh-e2e-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(localDir);
            string remoteName = ".remote-helper-e2e-" + Guid.NewGuid().ToString("N");
            string remoteDir = "/tmp/" + remoteName;
            bool created = false;
            var manager = new SshWorkspaceManager(message => { if (message.Contains(password)) throw new Exception("password leaked in log"); })
            {
                Opener = session => opened = session
            };
            try
            {
                manager.OpenAsync(new Record { Kind = Backend.RdpKind, Host = host, Username = username, Port = 3389 },
                    password, fp => fingerprint = fp).GetAwaiter().GetResult();
                var session = opened ?? throw new Exception("opener received no session");
                if (session.Home.Length == 0 || session.Home[0] != '/') throw new Exception("invalid remote home");
                _ = session.ListAsync(null, CancellationToken.None).GetAwaiter().GetResult();

                session.MakeDirectoryAsync("/tmp", remoteName, CancellationToken.None).GetAwaiter().GetResult();
                created = true;
                if (!session.ListAsync("/tmp", CancellationToken.None).GetAwaiter().GetResult().Entries.Any(e => e.Name == remoteName && e.IsDir))
                    throw new Exception("new remote directory missing");

                byte[] payload = new byte[196833];
                new Random(4711).NextBytes(payload);
                string upload = Path.Combine(localDir, "sample data.bin");
                File.WriteAllBytes(upload, payload);
                var upEvents = new List<SshTransferProgress>();
                session.UploadAsync(upload, remoteDir, "up-1", upEvents.Add, CancellationToken.None).GetAwaiter().GetResult();
                string remoteFile = SshWorkspacePaths.Combine(remoteDir, Path.GetFileName(upload));
                if (!session.ListAsync(remoteDir, CancellationToken.None).GetAwaiter().GetResult().Entries.Any(e => e.Name == "sample data.bin" && e.IsFile && e.Size == payload.Length))
                    throw new Exception("uploaded file metadata mismatch");
                if (!upEvents.Any(e => e.State == "completed" && e.Done == payload.Length))
                    throw new Exception("upload completion missing");
                if (upEvents.Any(e => e.Verified) || upEvents.Any(e => e.State == "verifying"))
                    throw new Exception("checksum unexpectedly enabled on default upload");
                if (Code(() => session.UploadAsync(upload, remoteDir, "up-2", _ => { }, CancellationToken.None).GetAwaiter().GetResult()) != "REMOTE_EXISTS")
                    throw new Exception("overwrite not refused");

                string download = Path.Combine(localDir, "renamed-copy.bin");
                var downEvents = new List<SshTransferProgress>();
                session.DownloadAsync(remoteFile, download, "down-1", downEvents.Add, CancellationToken.None).GetAwaiter().GetResult();
                if (Text(File.ReadAllBytes(download)) != Text(payload)) throw new Exception("download bytes changed");
                if (!downEvents.Any(e => e.State == "completed" && e.Done == payload.Length))
                    throw new Exception("download completion missing");
                if (downEvents.Any(e => e.Verified) || downEvents.Any(e => e.State == "verifying"))
                    throw new Exception("checksum unexpectedly enabled on default download");

                string verifiedUpload = Path.Combine(localDir, "verified-upload.bin");
                File.WriteAllBytes(verifiedUpload, payload);
                var verifiedUpEvents = new List<SshTransferProgress>();
                session.UploadAsync(verifiedUpload, remoteDir, "up-verified", verifiedUpEvents.Add, CancellationToken.None, true).GetAwaiter().GetResult();
                if (!verifiedUpEvents.Any(e => e.State == "verifying") || !verifiedUpEvents.Any(e => e.State == "completed" && e.Verified && e.Done == payload.Length))
                    throw new Exception("verified upload did not report verification and completion");
                string verifiedRemote = SshWorkspacePaths.Combine(remoteDir, "verified-upload.bin");
                string verifiedDownload = Path.Combine(localDir, "verified-download.bin");
                var verifiedDownEvents = new List<SshTransferProgress>();
                session.DownloadAsync(verifiedRemote, verifiedDownload, "down-verified", verifiedDownEvents.Add, CancellationToken.None, true).GetAwaiter().GetResult();
                if (!verifiedDownEvents.Any(e => e.State == "verifying") || !verifiedDownEvents.Any(e => e.State == "completed" && e.Verified && e.Done == payload.Length))
                    throw new Exception("verified download did not report verification and completion");
                if (Text(File.ReadAllBytes(verifiedDownload)) != Text(payload))
                    throw new Exception("verified download bytes changed");

                session.RenameAsync(remoteFile, "renamed.bin", CancellationToken.None).GetAwaiter().GetResult();
                var renamed = session.ListAsync(remoteDir, CancellationToken.None).GetAwaiter().GetResult().Entries;
                if (!renamed.Any(e => e.Name == "renamed.bin" && e.IsFile) || renamed.Any(e => e.Name == "sample data.bin"))
                    throw new Exception("rename visibility mismatch");
                if (Code(() => session.DeleteAsync(remoteDir, false, CancellationToken.None).GetAwaiter().GetResult()) != "DIRECTORY_DELETE_CONFIRMATION")
                    throw new Exception("directory delete lacked confirmation guard");

                var chunks = new ConcurrentQueue<byte[]>();
                session.Output += bytes => chunks.Enqueue(bytes);
                session.StartTerminalAsync(100, 30, CancellationToken.None).GetAwaiter().GetResult();
                session.ResizeTerminal(132, 43);
                session.SendInputAsync(Encoding.UTF8.GetBytes("echo $((47*53))\n"), CancellationToken.None).GetAwaiter().GetResult();
                DateTime deadline = DateTime.UtcNow.AddSeconds(15);
                string screen = "";
                while (DateTime.UtcNow < deadline)
                {
                    screen = Encoding.UTF8.GetString(chunks.ToArray().SelectMany(c => c).ToArray());
                    if (screen.Contains("2491", StringComparison.Ordinal)) break;
                    Thread.Sleep(100);
                }
                if (!screen.Contains("2491", StringComparison.Ordinal)) throw new Exception("terminal did not return computed output");

                // Live archive scenarios deliberately use only this run's random /tmp directory.
                string folder = "数据-for-archive";
                string sourceDir = SshWorkspacePaths.Combine(remoteDir, folder);
                session.MakeDirectoryAsync(remoteDir, folder, CancellationToken.None).GetAwaiter().GetResult();
                session.MakeDirectoryAsync(sourceDir, "子目录", CancellationToken.None).GetAwaiter().GetResult();
                string nestedDir = SshWorkspacePaths.Combine(sourceDir, "子目录");
                session.MakeDirectoryAsync(nestedDir, "空目录", CancellationToken.None).GetAwaiter().GetResult();
                byte[] nestedBytes = Encoding.UTF8.GetBytes("中文内容与line endings\nsecond line\r\n");
                string nestedLocal = Path.Combine(localDir, "文本 输入.txt");
                File.WriteAllBytes(nestedLocal, nestedBytes);
                session.UploadAsync(nestedLocal, nestedDir, "up-nested", _ => { }, CancellationToken.None).GetAwaiter().GetResult();
                string nestedRemote = SshWorkspacePaths.Combine(nestedDir, "文本 输入.txt");
                string emptyLocal = Path.Combine(localDir, "zero.bin");
                File.WriteAllBytes(emptyLocal, Array.Empty<byte>());
                session.UploadAsync(emptyLocal, sourceDir, "up-empty", _ => { }, CancellationToken.None).GetAwaiter().GetResult();
                session.UploadAsync(upload, sourceDir, "up-payload-copy", _ => { }, CancellationToken.None).GetAwaiter().GetResult();

                string folderDownloadParent = Path.Combine(localDir, "folder-downloads");
                Directory.CreateDirectory(folderDownloadParent);
                var folderEvents = new List<SshTransferProgress>();
                session.DownloadDirectoryAsync(sourceDir, folderDownloadParent, "dir-download", folderEvents.Add, CancellationToken.None).GetAwaiter().GetResult();
                string savedFolder = Path.Combine(folderDownloadParent, folder);
                if (!Directory.Exists(Path.Combine(savedFolder, "子目录", "空目录"))) throw new Exception("directory download lost an empty directory");
                if (Text(File.ReadAllBytes(Path.Combine(savedFolder, "子目录", "文本 输入.txt"))) != Text(nestedBytes)) throw new Exception("directory download changed nested content");
                string savedRootFile = Path.Combine(savedFolder, "sample data.bin");
                if (!File.Exists(savedRootFile)) throw new Exception("directory download omitted root file; local=" + string.Join("|", Directory.GetFileSystemEntries(savedFolder, "*", SearchOption.AllDirectories)) + "; remote=" + string.Join("|", session.ListAsync(remoteDir, CancellationToken.None).GetAwaiter().GetResult().Entries.Select(e => e.Name)));
                if (Text(File.ReadAllBytes(savedRootFile)) != Text(payload)) throw new Exception("directory download changed binary content");
                if (!folderEvents.Any(e => e.State == "completed")) throw new Exception("directory download completion missing");
                if (Code(() => session.DownloadDirectoryAsync(sourceDir, folderDownloadParent, "dir-download-2", _ => { }, CancellationToken.None).GetAwaiter().GetResult()) != "PATH_EXISTS")
                    throw new Exception("directory download overwrote local folder");
                if (Directory.GetFileSystemEntries(folderDownloadParent).Length != 1) throw new Exception("directory download left staging files");

                foreach (string format in new[] { "zip", "tar", "tar.gz" })
                {
                    string stem = "包-" + format.Replace(".", "-");
                    string expectedName = stem + "." + format;
                    var archiveEvents = new List<SshTransferProgress>();
                    session.CompressAsync(sourceDir, stem, format, "compress-" + format, archiveEvents.Add, CancellationToken.None).GetAwaiter().GetResult();
                    string archiveRemote = SshWorkspacePaths.Combine(remoteDir, expectedName);
                    var archiveEntries = session.ListAsync(remoteDir, CancellationToken.None).GetAwaiter().GetResult().Entries;
                    if (!archiveEntries.Any(e => e.Name == expectedName && e.IsFile && e.Size > 0)) throw new Exception("compressed archive missing: " + format);
                    if (!archiveEvents.Any(e => e.State == "completed")) throw new Exception("compress completion missing: " + format);
                    string localArchive = Path.Combine(localDir, expectedName);
                    session.DownloadAsync(archiveRemote, localArchive, "download-archive-" + format, _ => { }, CancellationToken.None).GetAwaiter().GetResult();
                    if (Code(() => session.CompressAsync(sourceDir, stem, format, "compress-duplicate-" + format, _ => { }, CancellationToken.None).GetAwaiter().GetResult()) != "REMOTE_EXISTS")
                        throw new Exception("compress overwrote existing archive: " + format);
                    var duplicateDownload = Path.Combine(localDir, "duplicate-" + expectedName);
                    session.DownloadAsync(archiveRemote, duplicateDownload, "download-duplicate-" + format, _ => { }, CancellationToken.None).GetAwaiter().GetResult();
                    if (Text(File.ReadAllBytes(localArchive)) != Text(File.ReadAllBytes(duplicateDownload))) throw new Exception("refused compress changed existing archive: " + format);
                    if (session.ListAsync(remoteDir, CancellationToken.None).GetAwaiter().GetResult().Entries.Any(e => e.Name.StartsWith(".remote-helper-", StringComparison.Ordinal)))
                        throw new Exception("failed compress left remote temporary entry: " + format);

                    var extractEvents = new List<SshTransferProgress>();
                    session.ExtractAsync(archiveRemote, "extract-" + format, extractEvents.Add, CancellationToken.None).GetAwaiter().GetResult();
                    string extractedRemote = SshWorkspacePaths.Combine(remoteDir, stem);
                    if (session.ListAsync(SshWorkspacePaths.Combine(SshWorkspacePaths.Combine(extractedRemote, folder), "子目录"), CancellationToken.None).GetAwaiter().GetResult().Entries.All(e => e.Name != "空目录"))
                        throw new Exception("extract lost an empty directory: " + format);
                    foreach (var pair in new[] { (nestedRemote, nestedBytes), (SshWorkspacePaths.Combine(sourceDir, "sample data.bin"), payload), (SshWorkspacePaths.Combine(sourceDir, "zero.bin"), Array.Empty<byte>()) })
                    {
                        string relative = pair.Item1[(sourceDir.Length + 1)..];
                        string localCheck = Path.Combine(localDir, format + "-check-" + Guid.NewGuid().ToString("N"));
                        session.DownloadAsync(SshWorkspacePaths.Combine(extractedRemote, folder) + "/" + relative, localCheck, "extract-check-" + format, _ => { }, CancellationToken.None).GetAwaiter().GetResult();
                        if (Text(File.ReadAllBytes(localCheck)) != Text(pair.Item2)) throw new Exception("archive round-trip changed content: " + format + "/" + relative);
                    }
                    if (!extractEvents.Any(e => e.State == "completed")) throw new Exception("extract completion missing: " + format);
                    if (Code(() => session.ExtractAsync(archiveRemote, "extract-duplicate-" + format, _ => { }, CancellationToken.None).GetAwaiter().GetResult()) != "PATH_EXISTS")
                        throw new Exception("extract overwrote existing folder: " + format);
                }
                string singleRemote = SshWorkspacePaths.Combine(remoteDir, "renamed.bin");
                session.CompressAsync(singleRemote, "single-file", "tar.gz", "compress-single", _ => { }, CancellationToken.None).GetAwaiter().GetResult();
                string singleArchive = SshWorkspacePaths.Combine(remoteDir, "single-file.tar.gz");
                session.ExtractAsync(singleArchive, "extract-single", _ => { }, CancellationToken.None).GetAwaiter().GetResult();
                string singleCheck = Path.Combine(localDir, "single-check.bin");
                session.DownloadAsync(SshWorkspacePaths.Combine(SshWorkspacePaths.Combine(remoteDir, "single-file"), "renamed.bin"), singleCheck, "download-single", _ => { }, CancellationToken.None).GetAwaiter().GetResult();
                if (Text(File.ReadAllBytes(singleCheck)) != Text(payload)) throw new Exception("single-file archive round-trip changed content");
                Console.WriteLine("  INFO  SSH live archives passed; directory download, zip/tar/tar.gz round-trips and overwrite guards verified");

                session.DeleteAsync(remoteDir, true, CancellationToken.None).GetAwaiter().GetResult();
                created = false;
                if (session.ListAsync("/tmp", CancellationToken.None).GetAwaiter().GetResult().Entries.Any(e => e.Name == remoteName))
                    throw new Exception("recursive delete did not clean remote directory");
                if (fingerprint.Length == 0) throw new Exception("host fingerprint not reported");
                Console.WriteLine("  INFO  SSH live host verified; terminal output, upload/download SHA-256, rename and cleanup passed");
            }
            finally
            {
                if (created && opened is not null)
                    try { opened.DeleteAsync(remoteDir, true, CancellationToken.None).GetAwaiter().GetResult(); } catch { }
                try { opened?.Dispose(); } catch { }
                try { Directory.Delete(localDir, true); } catch { }
            }
        });
    }

    private sealed class NonPumpingSynchronizationContext : SynchronizationContext
    {
        public int PostCount;
        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref PostCount);
            // Intentionally never pump the callback: this models a UI thread
            // already blocked inside WebView2's synchronous request handler.
        }
    }
}
