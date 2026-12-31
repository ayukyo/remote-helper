using System.Security.Cryptography;
using RemoteHelper;

/// <summary>Explicit real-device probe; CI runs the normal suite because the serial variable is unset.</summary>
internal static class AdbWorkspaceProbe
{
    public static async Task<int> RunAsync(string serial, string adbOverride)
    {
        string local = Path.Combine(Path.GetTempPath(), "rh-adb-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(local);
        string remote = "/userdata/.remote-helper-probe-" + Guid.NewGuid().ToString("N");
        using var connector = new AdbVncConnector(local, adbOverride.Length > 0 ? adbOverride : null);
        using var session = new AdbWorkspaceSession(connector.WorkspaceAdbPath, serial, "probe-rk3576", _ => { });
        try
        {
            var home = await session.ListAsync("/userdata", CancellationToken.None);
            Console.WriteLine($"HOME path={home.Path} entries={home.Entries.Count} home={home.Home}");
            await session.MakeDirectoryAsync("/userdata", Path.GetFileName(remote), CancellationToken.None);
            byte[] source = new byte[1024 * 1024 + 37];
            RandomNumberGenerator.Fill(source);
            string sourceFile = Path.Combine(local, "source.bin");
            await File.WriteAllBytesAsync(sourceFile, source);
            var uploadStates = new List<string>();
            await session.UploadAsync(sourceFile, remote, "probe-upload", p => uploadStates.Add(p.State + ":" + p.Done), CancellationToken.None, true);
            var listed = await session.ListAsync(remote, CancellationToken.None);
            if (listed.Entries.Count != 1 || listed.Entries[0].Name != "source.bin" || listed.Entries[0].Size != source.Length || !listed.Entries[0].IsFile)
                throw new Exception("uploaded file metadata mismatch");
            string destination = Path.Combine(local, "downloaded.bin");
            var downloadStates = new List<string>();
            await session.DownloadAsync(remote + "/source.bin", destination, "probe-download", p => downloadStates.Add(p.State + ":" + p.Done), CancellationToken.None, true);
            byte[] downloaded = await File.ReadAllBytesAsync(destination);
            if (!source.AsSpan().SequenceEqual(downloaded)) throw new Exception("download bytes differ");
            bool duplicateRejected = false;
            try { await session.UploadAsync(sourceFile, remote, "probe-duplicate", _ => { }, CancellationToken.None, false); }
            catch (SshWorkspaceException) { duplicateRejected = true; }
            if (!duplicateRejected) throw new Exception("upload overwrote an existing target");

            var terminalOutput = new System.Text.StringBuilder();
            var closed = new TaskCompletionSource<(string State, string Message)>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Output += bytes => { lock (terminalOutput) terminalOutput.Append(System.Text.Encoding.UTF8.GetString(bytes)); };
            session.ShellClosed += (state, message) => closed.TrySetResult((state, message));
            await session.StartTerminalAsync(100, 30, CancellationToken.None);
            await session.SendInputAsync(System.Text.Encoding.UTF8.GetBytes("echo RH_ADB_TERMINAL_OK\nexit\n"), CancellationToken.None);
            var closeTask = await Task.WhenAny(closed.Task, Task.Delay(10000));
            if (closeTask != closed.Task) throw new Exception("terminal did not close after exit");
            string terminalText;
            lock (terminalOutput) terminalText = terminalOutput.ToString();
            if (!terminalText.Contains("RH_ADB_TERMINAL_OK") || closed.Task.Result.State != "closed")
                throw new Exception("terminal command output or close state missing: " + closed.Task.Result);

            await session.DeleteAsync(remote, true, CancellationToken.None);
            bool missing = false;
            try { await session.ListAsync(remote, CancellationToken.None); } catch (SshWorkspaceException) { missing = true; }
            if (!missing) throw new Exception("remote cleanup did not remove directory");
            Console.WriteLine($"PASS upload=1MiB+37 verified bytes; upload states={string.Join(',', uploadStates.Distinct())}; download states={string.Join(',', downloadStates.Distinct())}; duplicate rejected; terminal output/closed; recursive delete");
            return 0;
        }
        finally
        {
            try { await session.DeleteAsync(remote, true, CancellationToken.None); } catch { }
            try { Directory.Delete(local, true); } catch { }
        }
    }
}
