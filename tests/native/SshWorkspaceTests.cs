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
        public Task UploadAsync(string localPath, string remoteDirectory, string transferId, Action<SshTransferProgress> progress, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DownloadAsync(string remotePath, string localPath, string transferId, Action<SshTransferProgress> progress, CancellationToken cancellationToken) => Task.CompletedTask;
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
                if (Code(() => session.UploadAsync(upload, remoteDir, "up-2", _ => { }, CancellationToken.None).GetAwaiter().GetResult()) != "REMOTE_EXISTS")
                    throw new Exception("overwrite not refused");

                string download = Path.Combine(localDir, "renamed-copy.bin");
                var downEvents = new List<SshTransferProgress>();
                session.DownloadAsync(remoteFile, download, "down-1", downEvents.Add, CancellationToken.None).GetAwaiter().GetResult();
                if (Text(File.ReadAllBytes(download)) != Text(payload)) throw new Exception("download bytes changed");
                if (!downEvents.Any(e => e.State == "completed" && e.Done == payload.Length))
                    throw new Exception("download completion missing");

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
