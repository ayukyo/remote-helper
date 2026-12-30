using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace RemoteHelper;

/// <summary>向界面返回可操作的环境准备错误；不包含远端命令输出或任何密码。</summary>
internal sealed class ProvisionException : Exception
{
    public string Code { get; }
    public ProvisionException(string code, string message) : base(message) { Code = code; }
}

public sealed record PrepareRequest(string Host, int RdpPort, string Username, string Password, string? PinnedHostKey);
public sealed record PrepareProgress(string Stage, string Message);
public sealed record PrepareOutcome(string Stage, string Message, bool AlreadyReady, bool Installed, bool Configured, bool ServiceRestarted, bool CredentialsUpdated)
{
    public bool Changed => Installed || Configured || ServiceRestarted || CredentialsUpdated;
}

public interface IRemotePreparer
{
    Task<PrepareOutcome> PrepareAsync(PrepareRequest request, Action<string, string> progress, Func<string, bool> trustHostKey, CancellationToken cancellationToken);
}

public interface IRemotePreparerInspector
{
    Task<ProvisionReport> InspectAsync(PrepareRequest request, Func<string, bool> trustHostKey, CancellationToken cancellationToken);
}

/// <summary>仅用于探测 TCP 端口是否已接受连接，不发送 RDP 凭据或任何应用数据。</summary>
internal static class RemotePortProbe
{
    public static async Task<bool> IsOpenAsync(string host, int port, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(1200));
        try
        {
            await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}

/// <summary>
/// 以已保存的设备账号经 SSH 准备 Ubuntu 桌面。常规路径只补齐 RDP 必需的软件包和用户级配置；
/// Jetson Orin NX / Nano、GNOME 42 / Xorg 无屏且使用原厂基线时，另外配置虚拟显示和仅 root 可读的开机密钥环恢复。
/// Jetson AGX Thor（Ubuntu 24.04 / GNOME 46）只走常规路径。不修改 GDM 登录配置或受支持 Orin 型号以外的 Xorg。
/// 密码只经 SSH 加密通道送入远端终端读取，不进入命令行或日志。
/// </summary>
internal sealed partial class RemoteProvisioner : IRemotePreparer, IRemotePreparerInspector
{
    private const int SshPort = 22;
    private const string UnsupportedSystem = "自动准备目前仅支持 Ubuntu 22.04 / 24.04 的 GNOME 桌面。";
    private const string NoDesktop = "没有检测到设备上已登录的 GNOME 桌面会话。请先登录 Ubuntu 桌面，再重试连接。";
    private const string HostKeyMismatch = "设备的 SSH 主机指纹与本机记录的不一致，已停止准备。若确认设备已重装系统，请先删除该连接并重新添加，再确认新指纹。";

    public Task<PrepareOutcome> PrepareAsync(PrepareRequest request, Action<string, string> progress, Func<string, bool> trustHostKey, CancellationToken cancellationToken)
        => Task.Run(() => PrepareCore(request, progress, trustHostKey, cancellationToken), cancellationToken);

    private static ProvisionException Fail(string code, string message) => new(code, message);

    internal static bool IsGnome42HeadlessCandidate(IReadOnlyDictionary<string, string> found)
        => (!found.TryGetValue("thor", out string? thor) || thor != "1")
            && found.TryGetValue("jetson", out string? jetson) && jetson == "1"
            && found.TryGetValue("grd_major", out string? major) && major == "42"
            && found.TryGetValue("xorg_running", out string? xorgRunning) && xorgRunning == "1";

    private static PrepareOutcome PrepareCore(PrepareRequest request, Action<string, string> progress, Func<string, bool> trustHostKey, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        SshClient? client = null;
        ShellStream? shell = null;
        var temporary = new List<string>();
        bool hostKeyRejected = false;
        try
        {
            progress("detect", "正在通过 SSH 检查系统与远程桌面状态…");
            var info = new ConnectionInfo(request.Host, SshPort, request.Username, new PasswordAuthenticationMethod(request.Username, request.Password));
            client = new SshClient(info);
            client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(15);
            client.KeepAliveInterval = TimeSpan.FromSeconds(5);
            client.HostKeyReceived += (_, args) =>
            {
                string? fingerprint = args.FingerPrintSHA256;
                bool accepted = !string.IsNullOrEmpty(fingerprint) && trustHostKey(fingerprint);
                if (!accepted) hostKeyRejected = true;
                args.CanTrust = accepted;
            };
            try { client.Connect(); }
            catch (SshAuthenticationException)
            {
                throw Fail("SSH_AUTH_FAILED", "SSH 登录失败。请检查设备的用户名和已保存密码，并确认设备允许密码方式登录 22 端口。");
            }
            catch (Exception) when (hostKeyRejected)
            {
                throw Fail("SSH_HOST_KEY_CHANGED", HostKeyMismatch);
            }
            catch (Exception ex) when (ex is SshConnectionException or SshOperationTimeoutException or SocketException or IOException or SshException)
            {
                throw Fail("SSH_UNREACHABLE", "无法通过 SSH 连接到设备（22 端口）。请确认设备在线、网络可达且 SSH 服务已开启。");
            }
            ct.ThrowIfCancellationRequested();

            string detectPath = UploadScript(client, temporary, BuildDetectScript());
            CommandResult detect = RunCommand(client, "bash " + Quote(detectPath), TimeSpan.FromSeconds(20));
            Dictionary<string, string> found = ParseDetection(detect.Output);
            string error = found.TryGetValue("ERR", out string? err) ? err : "";
            if (error.Length > 0)
            {
                if (error is "OS_UNSUPPORTED" or "OS_VERSION" or "NO_OS_RELEASE") throw Fail("UNSUPPORTED_SYSTEM", UnsupportedSystem);
                if (error is "NO_DESKTOP_SESSION" or "NO_DBUS" or "NO_GNOME_SESSION") throw Fail("NO_GNOME_SESSION", NoDesktop);
                throw Fail("PREPARE_FAILED", "无法识别设备当前的桌面环境，未做任何修改。");
            }
            if (detect.ExitCode != 0 || !found.ContainsKey("installed") || !found.ContainsKey("rdp_port"))
                throw Fail("PREPARE_FAILED", "无法检查设备当前的桌面环境，未做任何修改。");
            if (!found.TryGetValue("desktop_checked", out string? desktopChecked) || desktopChecked != "1")
                throw Fail("NO_GNOME_SESSION", NoDesktop);

            bool installed = found["installed"] == "1";
            bool grdctl = found.TryGetValue("grdctl", out string? gc) && gc == "1";
            bool thorBaseline = found.TryGetValue("thor", out string? thor) && thor == "1";
            ProvisionReport report = ProvisioningPlanner.Build(found);
            if (!report.Supported)
                throw Fail("UNSUPPORTED_SYSTEM", UnsupportedSystem);
            if (!report.RemoteReady && !report.CanPrepare)
                throw Fail("PREPARE_BLOCKED", "设备状态存在未知项、受保护基线或无法自动修复的组件缺失，未做任何修改。请先查看能力体检提示，处理后再重试。");
            if (report.RemoteReady)
            {
                progress("verify", "远端服务能力已满足，正在确认端口可达…");
                bool reachable = RemotePortProbe.IsOpenAsync(request.Host, request.RdpPort, ct).GetAwaiter().GetResult();
                if (!reachable)
                    throw Fail("RDP_PORT_BLOCKED", "设备上的远程桌面服务和监听已就绪，但本机无法连接 3389。请检查网络、防火墙或端口映射；未重复修改设备。");
                progress("verify", thorBaseline ? "Jetson AGX Thor 远程桌面已就绪" : "远程桌面已就绪");
                return new PrepareOutcome("verify", thorBaseline ? "Jetson AGX Thor 的远程桌面已就绪，无需修改设备" : "远程桌面已就绪，无需修改设备", true, false, false, false, false);
            }
            if (installed && !grdctl)
                throw Fail("RDP_CONFIGURE_FAILED", "设备已安装远程桌面组件，但缺少 grdctl 配置工具，无法自动准备。");

            // Thor (T5000) uses Ubuntu 24.04 and GNOME Remote Desktop 46 on Xorg.  It is
            // handled by the ordinary GNOME path below; never apply the guarded Orin
            // GNOME 42 headless-display and keyring changes to it.
            bool gnome42OnJetson = IsGnome42HeadlessCandidate(found);
            int uid = 0;
            int monitorCount = -1;
            bool needsHeadlessDisplay = false;
            bool needsKeyring = false;
            bool restoreDisplay = false;
            if (gnome42OnJetson)
            {
                if (!found.TryGetValue("uid", out string? uidValue) || !int.TryParse(uidValue, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out uid) || uid <= 0)
                    throw Fail("PREPARE_FAILED", "无法确认 Jetson 上的桌面用户，未做任何修改。");
                if (!found.TryGetValue("gdm_ready", out string? gdmReady) || gdmReady != "1")
                    throw Fail("HEADLESS_GDM_UNSUPPORTED", "这台 Jetson 未处于自动登录的 Xorg 基线，未做任何修改。请先按设备基线配置该用户的 GDM 自动登录和 Xorg 会话，再重试。");
                if (!found.TryGetValue("keyring_locked", out string? locked) || (locked != "0" && locked != "1"))
                    throw Fail("KEYRING_UNAVAILABLE", "无法读取 Jetson 的登录密钥环状态，未做任何修改。请确认桌面已登录且用户会话总线可用后重试。");
                bool physicalDisplay = found.GetValueOrDefault("physical_display") == "1";
                string xorgState = found.GetValueOrDefault("xorg_state", "");
                string monitorsState = found.GetValueOrDefault("monitors_xml", "");
                bool knownDisplay = xorgState is "stock" or "managed" && monitorsState is "absent" or "managed";
                restoreDisplay = physicalDisplay && (xorgState == "managed" || monitorsState == "managed") && knownDisplay;
                if (!restoreDisplay && (!found.TryGetValue("monitor_count", out string? countValue) || !int.TryParse(countValue, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out monitorCount)))
                    throw Fail("HEADLESS_DISPLAY_PROBE_FAILED", "无法读取 Jetson 的 xrandr 显示输出状态，未做任何修改。请确认当前是已登录的 Xorg 桌面会话。");
                if (!physicalDisplay && monitorCount == 0 && !knownDisplay)
                {
                    throw Fail("HEADLESS_DISPLAY_UNSUPPORTED", "检测到 Jetson 无可用显示输出，但 Xorg 或 monitors.xml 不是已知基线，未做任何修改。仅自动处理原厂 Xorg 且原先没有 monitors.xml 的无屏设备。");
                }
                needsHeadlessDisplay = report.IsSelected("display");
                needsKeyring = report.IsSelected("keyring");
            }

            shell = client.CreateShellStream("xterm", 200, 50, 0, 0, 8192);
            ShellResult echoOff = RunInShell(shell, "stty -echo", 10000);
            if (echoOff.ExitCode != 0)
                throw Fail("PREPARE_FAILED", "无法为远端凭据输入关闭终端回显，已停止自动准备。");

            bool needsSudo = !installed || needsKeyring || needsHeadlessDisplay;
            if (needsSudo)
            {
                ShellResult sudo = RunInShell(shell, "sudo -S -p '' -v", 10000, request.Password);
                if (sudo.ExitCode != 0)
                    throw Fail("SUDO_DENIED", "无法取得设备的 sudo 权限。请检查该用户的 sudo 权限和已保存密码。");
            }
            if (!installed)
            {
                progress("install", "正在安装 GNOME 远程桌面，可能需要几分钟…");
                string installPath = UploadScript(client, temporary, InstallScript);
                ct.ThrowIfCancellationRequested();
                ShellResult install = RunInShell(shell, "sudo -n env DEBIAN_FRONTEND=noninteractive bash " + Quote(installPath), 600000);
                if (install.ExitCode != 0)
                    throw Fail("PACKAGE_INSTALL_FAILED", "GNOME 远程桌面组件安装失败。请确认设备有可用的 Ubuntu 软件源，或稍后重试。");
            }
            ct.ThrowIfCancellationRequested();

            if (gnome42OnJetson)
            {
                if (needsKeyring)
                {
                    progress("keyring", "正在准备并解锁设备登录密钥环…");
                    string keyringPath = UploadScript(client, temporary, HeadlessGnome42Scripts.BuildInstallKeyring(uid));
                    ct.ThrowIfCancellationRequested();
                    ShellResult keyring = RunInShell(shell, "sudo -n bash " + Quote(keyringPath), 130000, request.Password);
                    if (keyring.ExitCode != 0)
                    {
                        if (keyring.ExitCode == 61)
                            throw Fail("KEYRING_EXISTING_UNKNOWN", "设备已有不同的密钥环恢复文件或权限异常，未覆盖它们。请先按设备文档检查已有解锁组件，再重试。");
                        if (keyring.ExitCode == 65)
                            throw Fail("KEYRING_UNLOCK_FAILED", "未能解锁设备的登录密钥环，未修改显示配置。请确认保存的设备密码与登录密钥环密码一致；本机已解锁过密钥环时，可先在设备上更改密钥环密码后重试。");
                        throw Fail("KEYRING_INSTALL_FAILED", "未能安装登录密钥环恢复组件，未修改显示配置。请检查设备上 systemd、python3 与 D-Bus 是否正常。");
                    }
                    ct.ThrowIfCancellationRequested();
                }

                if (needsHeadlessDisplay)
                {
                    if (restoreDisplay)
                    {
                        progress("display", "检测到实体显示器，正在恢复原厂 Xorg 与桌面显示布局…");
                        string restoreDisplayPath = UploadScript(client, temporary, HeadlessGnome42Scripts.BuildRestoreDisplay(uid));
                        ShellResult restored = RunInShell(shell, "sudo -n bash " + Quote(restoreDisplayPath), 60000);
                        if (restored.ExitCode != 0)
                            throw Fail("DISPLAY_RESTORE_FAILED", "未能恢复 Jetson 的原厂显示配置，未重启图形会话（校验码 " + restored.ExitCode + "）。请检查设备是否仍为本程序写入的已知基线，且原厂备份完好。");
                    }
                    else
                    {
                        progress("display", "正在配置 Jetson 虚拟显示，准备重启图形会话…");
                        string displayPath = UploadScript(client, temporary, HeadlessGnome42Scripts.BuildConfigureDisplay(uid));
                        ShellResult display = RunInShell(shell, "sudo -n bash " + Quote(displayPath), 60000);
                        if (display.ExitCode != 0)
                            throw Fail("HEADLESS_DISPLAY_CONFIG_FAILED", "未能安全写入 Jetson 无屏显示基线，未重启图形会话（校验码 " + display.ExitCode + "）。请检查设备基线或已有自定义显示配置；本程序不会覆盖未知配置。");
                        string monitorsPath = UploadScript(client, temporary, HeadlessGnome42Scripts.BuildConfigureMonitors(uid));
                        ShellResult monitors = RunInShell(shell, "bash " + Quote(monitorsPath), 20000);
                        if (monitors.ExitCode != 0)
                            throw Fail("HEADLESS_MONITORS_CONFIG_FAILED", "未能写入 Jetson 虚拟显示的桌面布局，未重启图形会话（校验码 " + monitors.ExitCode + "）。请检查用户配置目录权限或已有的自定义显示布局；本程序不会覆盖未知配置。");
                    }
                    ct.ThrowIfCancellationRequested();
                    progress("display", restoreDisplay ? "原厂显示配置已恢复，正在重启图形会话并等待实体显示器输出就绪…" : "无屏显示配置已写入，正在重启图形会话并等待虚拟显示就绪…");
                    ShellResult restart = RunInShell(shell, "sudo -n systemctl restart gdm3", 60000);
                    if (restart.ExitCode != 0)
                        throw Fail("DISPLAY_RESTART_FAILED", restoreDisplay ? "原厂显示配置已恢复，但重启 GDM 失败。备份位于 /var/backups/remote-helper/headless-gnome42，请检查设备图形会话后重试。" : "无屏显示配置已写入，但重启 GDM 失败。备份位于 /var/backups/remote-helper/headless-gnome42，请检查设备图形会话后重试。");
                    string waitPath = UploadScript(client, temporary, HeadlessGnome42Scripts.WaitForDisplayScript);
                    ShellResult ready = RunInShell(shell, "bash " + Quote(waitPath), 65000);
                    if (ready.ExitCode != 0)
                        throw Fail("DISPLAY_NOT_READY", restoreDisplay ? "原厂显示配置已恢复，但自动登录后的图形会话或实体显示器输出未就绪。请检查 HDMI 线缆与显示器，并等待设备完成登录后重试；原配置备份位于 /var/backups/remote-helper/headless-gnome42。" : "无屏显示配置已写入，但自动登录后的图形会话或虚拟显示未就绪。请等待设备完成登录后重试；原配置备份位于 /var/backups/remote-helper/headless-gnome42。");
                    progress("keyring", "正在为新图形会话恢复登录密钥环…");
                    string restorePath = UploadScript(client, temporary, HeadlessGnome42Scripts.RestoreKeyringScript);
                    ShellResult restore = RunInShell(shell, "sudo -n bash " + Quote(restorePath), 110000);
                    if (restore.ExitCode != 0)
                        throw Fail("KEYRING_RESTORE_FAILED", restoreDisplay ? "原厂显示配置已恢复，但图形会话重启后未能恢复登录密钥环。请确认保存的设备密码与登录密钥环密码一致，然后重试连接。" : "无屏显示已配置，但图形会话重启后未能恢复登录密钥环。请确认保存的设备密码与登录密钥环密码一致，然后重试连接。");
                }
            }
            ct.ThrowIfCancellationRequested();

            progress("configure", installed ? "正在配置远程桌面登录与 TLS…" : "正在启用远程桌面、保护连接并设置登录账户…");
            string configurePath = UploadScript(client, temporary, ConfigureScript);
            ShellResult configure = RunInShell(shell, "bash " + Quote(configurePath), 90000);
            if (configure.ExitCode != 0)
                throw Fail("RDP_CONFIGURE_FAILED", "未能完成远程桌面配置。请确认当前登录的 GNOME 桌面会话仍然有效。");
            ct.ThrowIfCancellationRequested();

            string credentialsPath = UploadScript(client, temporary, CredentialsScript);
            ShellResult credentials = RunInShell(shell, "bash " + Quote(credentialsPath) + " " + Quote(request.Username), 30000, request.Password);
            if (credentials.ExitCode != 0)
                throw Fail("RDP_CONFIGURE_FAILED", "未能设置远程桌面登录账户。请确认当前 GNOME 会话有效且设备的密钥环已解锁。");
            ct.ThrowIfCancellationRequested();

            progress("start", "正在启动远程桌面服务…");
            string startPath = UploadScript(client, temporary, StartScript);
            ShellResult start = RunInShell(shell, "bash " + Quote(startPath), 90000);
            if (start.ExitCode != 0)
                throw Fail("RDP_START_FAILED", "远程桌面服务启动失败。设备的桌面会话可能已退出，请重新登录桌面后再试。");

            progress("verify", "正在确认远程桌面端口已就绪…");
            for (int attempt = 0; attempt < 30; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (RemotePortProbe.IsOpenAsync(request.Host, request.RdpPort, ct).GetAwaiter().GetResult())
                    return new PrepareOutcome("verify", gnome42OnJetson ? "远程桌面及所需的显示与登录环境已准备就绪" : thorBaseline ? (installed ? "Jetson AGX Thor 的远程桌面已配置并准备就绪" : "Jetson AGX Thor 的远程桌面已安装、启用并准备就绪") : installed ? "远程桌面已安装、启用并准备就绪" : "远程桌面已启用并准备就绪", false, !installed, true, true, true);
                ct.WaitHandle.WaitOne(300);
            }
            throw Fail("RDP_NOT_READY", "远程桌面服务已启动，但 3389 端口尚未接受连接。请确认设备的 GNOME 桌面仍处于登录状态后重试。");
        }
        catch (ProvisionException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is SshException or SshOperationTimeoutException or SocketException or IOException)
        {
            throw Fail("SSH_UNREACHABLE", "与设备的 SSH 会话意外中断，请确认设备仍在线后重试。");
        }
        catch (Exception)
        {
            throw Fail("PREPARE_FAILED", "准备远程桌面时发生错误，设备可能只完成了部分配置。请稍后重试。");
        }
        finally
        {
            try
            {
                if (client is { IsConnected: true } && temporary.Count > 0)
                    RunCommand(client, "rm -f " + string.Join(" ", temporary.Select(Quote)), TimeSpan.FromSeconds(5));
            }
            catch { /* 临时脚本不含任何密码；会话已断时由 /tmp 生命周期清理 */ }
            try { shell?.Dispose(); } catch { }
            try { client?.Dispose(); } catch { }
        }
    }

    private readonly record struct CommandResult(int ExitCode, string Output);
    private readonly record struct ShellResult(int ExitCode);

    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    private static CommandResult RunCommand(SshClient client, string command, TimeSpan timeout)
    {
        using SshCommand ssh = client.CreateCommand(command);
        ssh.CommandTimeout = timeout;
        string output = ssh.Execute();
        return new CommandResult(ssh.ExitStatus ?? -1, output);
    }

    private static string UploadScript(SshClient client, List<string> temporary, string content)
    {
        string basename = "/tmp/rh-prepare-" + Guid.NewGuid().ToString("N");
        string b64 = basename + ".b64";
        string script = basename + ".sh";
        temporary.Add(b64);
        temporary.Add(script);
        string payload = RemoteScript.Parse(content).ToBase64();
        const int chunkLength = 1500;
        for (int offset = 0; offset < payload.Length; offset += chunkLength)
        {
            string chunk = payload.Substring(offset, Math.Min(chunkLength, payload.Length - offset));
            string redirect = offset == 0 ? ">" : ">>";
            CommandResult put = RunCommand(client, "umask 077; printf '%s' '" + chunk + "' " + redirect + " " + Quote(b64), TimeSpan.FromSeconds(10));
            if (put.ExitCode != 0) throw new IOException("upload failed");
        }
        CommandResult decode = RunCommand(client, "umask 077; base64 -d " + Quote(b64) + " > " + Quote(script) + " && rm -f " + Quote(b64) + " && chmod 700 " + Quote(script), TimeSpan.FromSeconds(10));
        if (decode.ExitCode != 0) throw new IOException("decode failed");
        return script;
    }

    private static Dictionary<string, string> ParseDetection(string output)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("ERR:", StringComparison.Ordinal))
            {
                found["ERR"] = line[4..].Trim();
                continue;
            }
            if (!line.StartsWith("DETECT ", StringComparison.Ordinal)) continue;
            foreach (string part in line[7..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = part.IndexOf('=');
                if (equals > 0) found[part[..equals]] = part[(equals + 1)..];
            }
        }
        return found;
    }

    /// <summary>
    /// 在 PTY 上运行命令并等待唯一的结果标记。SSH.NET 的 ShellStream.Expect 在输出了登录
    /// 横幅的 PTY 上会漏掉标记，因此这里自行累积 DataAvailable 数据，并兼容被拆成多块读取的输出。
    /// 标记的各个片段在命令回显中分开书写，只有远端真正执行 printf 后才会形成完整标记。
    /// </summary>
    private static ShellResult RunInShell(ShellStream shell, string command, int timeoutMs, string? secretLine = null)
    {
        string id = Guid.NewGuid().ToString("N");
        string marker = "__RH_" + id + "__";
        string line = command + "; rc=$?; printf '\\n__%s%s__:%s\\n' 'RH_' '" + id + "' \"$rc\"";
        shell.WriteLine(line);
        if (secretLine is not null)
        {
            Thread.Sleep(450);
            shell.WriteLine(secretLine);
        }
        var elapsed = Stopwatch.StartNew();
        var output = new StringBuilder();
        while (elapsed.ElapsedMilliseconds < timeoutMs)
        {
            bool readAny = false;
            while (shell.DataAvailable)
            {
                string chunk = shell.Read();
                if (chunk.Length == 0) break;
                AppendShellOutput(output, chunk);
                readAny = true;
            }
            int? result = TryReadShellExitCode(output, marker);
            if (result.HasValue) return new ShellResult(result.Value);
            if (!readAny) Thread.Sleep(30);
        }
        throw Fail("PREPARE_TIMEOUT", "设备执行准备步骤超时，请确认设备网络和桌面会话正常后重试。");
    }

    /// <summary>累积 PTY 数据块，并保留足够尾部以容纳一条完整标记。</summary>
    internal static void AppendShellOutput(StringBuilder output, string chunk)
    {
        output.Append(chunk);
        // 命令正常不产生业务输出（apt 等步骤也已重定向）；保留尾部以防异常输出耗尽内存或截断标记。
        if (output.Length > 131072) output.Remove(0, output.Length - 65536);
    }

    /// <summary>只接受由完整 printf 标记产生的数字退出码；登录横幅、回显与分块边界不应影响判断。</summary>
    internal static int? TryReadShellExitCode(StringBuilder output, string marker)
    {
        Match status = Regex.Match(output.ToString(), Regex.Escape(marker) + @":(?<rc>\d+)\s*\n", RegexOptions.CultureInvariant);
        return status.Success && int.TryParse(status.Groups["rc"].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int code)
            ? code
            : null;
    }

    internal static string BuildDetectScript() => DetectScript
        .Replace("__STOCK_XORG_SHA256__", HeadlessGnome42Scripts.StockXorgSha256, StringComparison.Ordinal)
        .Replace("__XORG_MANAGED_SHA256__", HeadlessGnome42Scripts.ManagedXorgSha256, StringComparison.Ordinal)
        .Replace("__MONITORS_MANAGED_SHA256__", HeadlessGnome42Scripts.ManagedMonitorsSha256, StringComparison.Ordinal);

    // 所有脚本均上传到随机命名的 /tmp 文件，不插入密码，也不记录远端输出。
    // 只有 Jetson / GNOME Remote Desktop 42 / Xorg 的组合会读取额外字段，常规 GNOME 路径保持原行为。
    private const string DetectScript = """
#!/bin/sh
set -u
if [ ! -r /etc/os-release ]; then echo 'ERR:NO_OS_RELEASE'; exit 1; fi
. /etc/os-release
case " ${ID:-} ${ID_LIKE:-} " in
  *" ubuntu "*) ;;
  *) echo 'ERR:OS_UNSUPPORTED'; exit 1 ;;
esac
case "${VERSION_ID:-}" in
  22.04|24.04) ;;
  *) echo 'ERR:OS_VERSION'; exit 1 ;;
esac
if ! command -v systemctl >/dev/null 2>&1; then echo 'ERR:NO_SYSTEMD'; exit 1; fi
uid="$(id -u)"
runtime="/run/user/$uid"
export XDG_RUNTIME_DIR="$runtime"
desktop_checked=0
if [ -d "$runtime" ] && [ -S "$runtime/bus" ] && pgrep -u "$uid" -x gnome-shell >/dev/null 2>&1; then desktop_checked=1; fi
installed=0
if dpkg-query -W -f='${Status}' gnome-remote-desktop 2>/dev/null | grep -q 'install ok installed'; then installed=1; fi
grdctl=0
if command -v grdctl >/dev/null 2>&1; then grdctl=1; fi
service_enabled=0
if [ "$desktop_checked" = 1 ]; then
  enabled_state="$(systemctl --user is-enabled gnome-remote-desktop.service 2>/dev/null || true)"
  case "$enabled_state" in enabled|enabled-runtime) service_enabled=1 ;; esac
fi
service_active=0
if [ "$desktop_checked" = 1 ]; then
  active_state="$(systemctl --user is-active gnome-remote-desktop.service 2>/dev/null || true)"
  case "$active_state" in active|active-runtime) service_active=1 ;; esac
fi
tls_configured=0
if [ "$installed" = 1 ] && [ "$grdctl" = 1 ] && command -v gsettings >/dev/null 2>&1; then
  cert="$(gsettings get org.gnome.desktop.remote-desktop.rdp tls-cert 2>/dev/null | tr -d "'\"")"
  key="$(gsettings get org.gnome.desktop.remote-desktop.rdp tls-key 2>/dev/null | tr -d "'\"")"
  case "$cert:$key" in /*:/*) [ -s "$cert" ] && [ -s "$key" ] && tls_configured=1 ;; esac
fi
rdp_port=0
if command -v ss >/dev/null 2>&1; then
  if ss -H -ltn 2>/dev/null | grep -Eq ':3389[[:space:]]'; then rdp_port=1; fi
elif awk 'NR > 1 && $4 == "0A" { split($2, a, ":"); if (a[length(a)] == "0D3D") found=1 } END { exit !found }' /proc/net/tcp /proc/net/tcp6 2>/dev/null; then
  rdp_port=1
fi
jetson=0
if [ -r /sys/firmware/devicetree/base/model ] && grep -qaE 'Jetson Orin (NX|Nano)' /sys/firmware/devicetree/base/model; then jetson=1; fi
thor=0
if [ -r /sys/firmware/devicetree/base/model ] && grep -qaE 'Jetson( AGX)? Thor' /sys/firmware/devicetree/base/model; then thor=1; fi
grd_major=0
if [ "$installed" = 1 ]; then
  version="$(dpkg-query -W -f='${Version}' gnome-remote-desktop 2>/dev/null)"
  version="${version#*:}"
  version_major="${version%%.*}"
  case "$version_major" in
    ''|*[!0-9]*) ;;
    *) grd_major="$version_major" ;;
  esac
fi
xorg_running=0
if pgrep -x Xorg >/dev/null 2>&1; then xorg_running=1; fi
gdm_ready=0
if [ -r /etc/gdm3/custom.conf ]; then
  gdm_ready="$(awk -v user="$(id -un)" '
    /^[[:space:]]*\[/ {
      section=$0
      gsub(/[][[:space:]]/, "", section)
      next
    }
    section == "daemon" {
      line=$0
      sub(/[[:space:]]*#.*/, "", line)
      if (index(line, "=") == 0) next
      key=substr(line, 1, index(line, "=") - 1)
      value=substr(line, index(line, "=") + 1)
      gsub(/[[:space:]]/, "", key)
      gsub(/^[[:space:]]+|[[:space:]]+$/, "", value)
      gsub(/^"|"$/, "", value)
      if (key == "AutomaticLoginEnable") enable=tolower(value)
      if (key == "AutomaticLogin") login=value
      if (key == "WaylandEnable") wayland=tolower(value)
    }
    END { print ((enable == "true" && login == user && wayland == "false") ? 1 : 0) }
  ' /etc/gdm3/custom.conf 2>/dev/null || echo 0)"
fi
xorg_state=missing
if [ -L /etc/X11/xorg.conf ]; then
  xorg_state=unsafe
elif [ -f /etc/X11/xorg.conf ]; then
  xorg_sum="$(sha256sum /etc/X11/xorg.conf 2>/dev/null | awk '{print $1}')"
  case "$xorg_sum" in
    __STOCK_XORG_SHA256__) xorg_state=stock ;;
    __XORG_MANAGED_SHA256__) xorg_state=managed ;;
    *) xorg_state=other ;;
  esac
fi
monitors_xml=absent
if [ -L "$HOME/.config" ] || [ -L "$HOME/.config/monitors.xml" ]; then
  monitors_xml=unsafe
elif [ -f "$HOME/.config/monitors.xml" ]; then
  monitors_sum="$(sha256sum "$HOME/.config/monitors.xml" 2>/dev/null | awk '{print $1}')"
  if [ "$monitors_sum" = "__MONITORS_MANAGED_SHA256__" ]; then monitors_xml=managed; else monitors_xml=other; fi
fi
monitor_count=-1
if command -v xrandr >/dev/null 2>&1 && [ -r "$runtime/gdm/Xauthority" ]; then
  listed="$(DISPLAY=:0 XAUTHORITY="$runtime/gdm/Xauthority" timeout 5 xrandr --listmonitors 2>/dev/null)"
  count="$(printf '%s\n' "$listed" | awk '/^Monitors:/ { print $2; exit }')"
  case "$count" in
    ''|*[!0-9]*) ;;
    *) monitor_count="$count" ;;
  esac
fi
raw_display=0
for status in /sys/class/drm/card*-*/status; do
  [ -r "$status" ] || continue
  connector="${status%/status}"
  connector="${connector##*/}"
  case "$connector" in
    *-Writeback-*) continue ;;
  esac
  if [ "$(cat "$status" 2>/dev/null)" = "connected" ]; then raw_display=1; fi
done
# HDMI 热拔出后，内核连接器状态可能短暂保留 connected。原厂布局可直接以
# Xorg 的 RandR 输出为准；仅受管布局会用固定虚拟输出遮住实体屏，需保留
# 内核状态来识别应还原的实体显示器。两者都无法确认时才按原厂逻辑判为无屏。
physical_display=$raw_display
if [ "$raw_display" = 1 ] && [ "$xorg_state" != "managed" ] && [ "$monitors_xml" != "managed" ]; then
  case "$monitor_count" in
    ''|*[!0-9]*) ;;
    *)
      outputs="$(DISPLAY=:0 XAUTHORITY="$runtime/gdm/Xauthority" timeout 5 xrandr --query 2>/dev/null)"
      query_rc=$?
      if [ "$query_rc" = 0 ]; then
        physical_display=0
        if printf '%s' "$outputs" | grep -Eq '^[^[:space:]].* connected( primary)?[[:space:]]'; then physical_display=1; fi
      fi
      ;;
  esac
fi
keyring_locked=-1
if command -v busctl >/dev/null 2>&1; then
  # 先确认 Secret Service 已有所有者，避免体检本身提前激活一个空密钥环实例。
  owner="$(busctl --user --no-pager call org.freedesktop.DBus /org/freedesktop/DBus org.freedesktop.DBus GetConnectionUnixProcessID s org.freedesktop.secrets 2>/dev/null)"
  owner_pid="${owner#u }"
  case "$owner_pid" in
    ''|*[!0-9]*|0*) ;;
    *)
      locked="$(busctl --user --no-pager get-property org.freedesktop.secrets /org/freedesktop/secrets/aliases/default org.freedesktop.Secret.Collection Locked 2>/dev/null)"
      if [ "$locked" = "b true" ]; then keyring_locked=1; fi
      if [ "$locked" = "b false" ]; then keyring_locked=0; fi
      ;;
  esac
fi
unlock_present=0
if [ -e /etc/systemd/system/gnome-rdp-keyring-unlock.service ] || [ -L /etc/systemd/system/gnome-rdp-keyring-unlock.service ] || \
   [ -e /usr/local/libexec/gnome-rdp-keyring-unlock ] || [ -L /usr/local/libexec/gnome-rdp-keyring-unlock ] || \
   [ -e /etc/gnome-rdp ] || [ -L /etc/gnome-rdp ]; then unlock_present=1; fi
printf 'DETECT os_family=%s os_version=%s desktop=gnome desktop_checked=%s installed=%s grdctl=%s tls_configured=%s service_enabled=%s service_active=%s rdp_port=%s uid=%s jetson=%s thor=%s grd_major=%s xorg_running=%s gdm_ready=%s xorg_state=%s monitors_xml=%s monitor_count=%s keyring_locked=%s unlock_present=%s\n' \
  "${ID:-unknown}" "${VERSION_ID:-unknown}" "$desktop_checked" "$installed" "$grdctl" "$tls_configured" "$service_enabled" "$service_active" "$rdp_port" "$uid" "$jetson" "$thor" "$grd_major" "$xorg_running" "$gdm_ready" "$xorg_state" "$monitors_xml" "$monitor_count" "$keyring_locked" "$unlock_present"
echo "DETECT physical_display=$physical_display"
exit 0
""";

    private const string InstallScript = """
#!/bin/bash
set -u
export DEBIAN_FRONTEND=noninteractive
export LC_ALL=C
command -v apt-get >/dev/null 2>&1 || exit 30
candidate="$(apt-cache policy gnome-remote-desktop 2>/dev/null | awk '/Candidate:/ { print $2; exit }')"
if [ -z "$candidate" ] || [ "$candidate" = "(none)" ]; then
  apt-get update -qq >/dev/null 2>&1 || exit 31
fi
apt-get install -y -qq --no-install-recommends gnome-remote-desktop >/dev/null 2>&1 || exit 32
command -v grdctl >/dev/null 2>&1 || exit 33
exit 0
""";

    private const string ConfigureScript = """
#!/bin/bash
set -u
export XDG_RUNTIME_DIR="/run/user/$(id -u)"
[ -S "$XDG_RUNTIME_DIR/bus" ] || exit 20
export DBUS_SESSION_BUS_ADDRESS="unix:path=$XDG_RUNTIME_DIR/bus"
command -v grdctl >/dev/null 2>&1 || exit 21
command -v gsettings >/dev/null 2>&1 || exit 22
dir="$HOME/.local/share/gnome-remote-desktop"
umask 077
mkdir -p "$dir" || exit 23
cert="$(gsettings get org.gnome.desktop.remote-desktop.rdp tls-cert 2>/dev/null | tr -d "'\"")"
key="$(gsettings get org.gnome.desktop.remote-desktop.rdp tls-key 2>/dev/null | tr -d "'\"")"
if [ -z "$cert" ] || [ ! -s "$cert" ] || [ -z "$key" ] || [ ! -s "$key" ]; then
  cert="$dir/rh-rdp-tls.crt"
  key="$dir/rh-rdp-tls.key"
  if [ ! -s "$cert" ] || [ ! -s "$key" ]; then
    command -v openssl >/dev/null 2>&1 || exit 24
    openssl req -x509 -newkey rsa:3072 -nodes -days 825 -sha256 -subj "/CN=RemoteHelper RDP" -keyout "$key" -out "$cert" >/dev/null 2>&1 || exit 25
  fi
fi
grdctl rdp set-tls-cert "$cert" >/dev/null 2>&1 || exit 26
grdctl rdp set-tls-key "$key" >/dev/null 2>&1 || exit 27
grdctl rdp disable-view-only >/dev/null 2>&1 || exit 28
grdctl rdp enable >/dev/null 2>&1 || exit 29
exit 0
""";

    private const string CredentialsScript = """
#!/bin/bash
set -u
export XDG_RUNTIME_DIR="/run/user/$(id -u)"
export DBUS_SESSION_BUS_ADDRESS="unix:path=$XDG_RUNTIME_DIR/bus"
IFS= read -r -s rdp_password || exit 40
rdp_user="$1"
if [ -z "$rdp_user" ] || [ -z "$rdp_password" ]; then unset rdp_password; exit 41; fi
grdctl rdp set-credentials "$rdp_user" "$rdp_password" >/dev/null 2>&1
rc=$?
unset rdp_password
exit "$rc"
""";

    private const string StartScript = """
#!/bin/bash
set -u
export XDG_RUNTIME_DIR="/run/user/$(id -u)"
export DBUS_SESSION_BUS_ADDRESS="unix:path=$XDG_RUNTIME_DIR/bus"
systemctl --user daemon-reload >/dev/null 2>&1 || exit 50
systemctl --user enable gnome-remote-desktop.service >/dev/null 2>&1 || exit 51
systemctl --user reset-failed gnome-remote-desktop.service >/dev/null 2>&1 || true
systemctl --user restart gnome-remote-desktop.service >/dev/null 2>&1 || exit 52
exit 0
""";
}
