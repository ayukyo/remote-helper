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
/// 以已保存的设备账号经 SSH 准备 Ubuntu 桌面。只补齐 RDP 必需的软件包、用户级配置和服务，
/// 不改 GDM/Xorg/显示器/登录设置。密码只经 SSH 加密通道送入远端终端读取，不进入命令行、文件或日志。
/// </summary>
internal sealed class RemoteProvisioner : IRemotePreparer
{
    private const int SshPort = 22;
    private const string UnsupportedSystem = "自动准备目前仅支持 Ubuntu 22.04 / 24.04 的 GNOME 桌面。";
    private const string NoDesktop = "没有检测到设备上已登录的 GNOME 桌面会话。请先登录 Ubuntu 桌面，再重试连接。";
    private const string HostKeyMismatch = "设备的 SSH 主机指纹与本机记录的不一致，已停止准备。若确认设备已重装系统，请先删除该连接并重新添加，再确认新指纹。";

    public Task<PrepareOutcome> PrepareAsync(PrepareRequest request, Action<string, string> progress, Func<string, bool> trustHostKey, CancellationToken cancellationToken)
        => Task.Run(() => PrepareCore(request, progress, trustHostKey, cancellationToken), cancellationToken);

    private static ProvisionException Fail(string code, string message) => new(code, message);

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

            string detectPath = UploadScript(client, temporary, DetectScript);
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

            bool installed = found["installed"] == "1";
            bool grdctl = found.TryGetValue("grdctl", out string? gc) && gc == "1";
            bool remoteListening = found["rdp_port"] == "1";
            if (remoteListening)
            {
                progress("verify", "远程桌面端口已就绪");
                return new PrepareOutcome("verify", "远程桌面已就绪，无需修改设备", true, false, false, false, false);
            }
            if (installed && !grdctl)
                throw Fail("RDP_CONFIGURE_FAILED", "设备已安装远程桌面组件，但缺少 grdctl 配置工具，无法自动准备。");
            shell = client.CreateShellStream("xterm", 200, 50, 0, 0, 8192);
            ShellResult echoOff = RunInShell(shell, "stty -echo", 10000);
            if (echoOff.ExitCode != 0)
                throw Fail("PREPARE_FAILED", "无法为远端凭据输入关闭终端回显，已停止自动准备。");

            if (!installed)
            {
                progress("install", "正在安装 GNOME 远程桌面，可能需要几分钟…");
                ShellResult sudo = RunInShell(shell, "sudo -S -p '' -v", 10000, request.Password);
                if (sudo.ExitCode != 0)
                    throw Fail("SUDO_DENIED", "无法取得设备的 sudo 权限。请检查该用户的 sudo 权限和已保存密码。");
                string installPath = UploadScript(client, temporary, InstallScript);
                ct.ThrowIfCancellationRequested();
                ShellResult install = RunInShell(shell, "sudo -n env DEBIAN_FRONTEND=noninteractive bash " + Quote(installPath), 600000);
                if (install.ExitCode != 0)
                    throw Fail("PACKAGE_INSTALL_FAILED", "GNOME 远程桌面组件安装失败。请确认设备有可用的 Ubuntu 软件源，或稍后重试。");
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
                    return new PrepareOutcome("verify", installed ? "远程桌面已安装、启用并准备就绪" : "远程桌面已启用并准备就绪", false, !installed, true, true, true);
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
        string payload = Convert.ToBase64String(new UTF8Encoding(false).GetBytes(content));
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

    // 所有脚本均以固定内容上传到随机命名的 /tmp 文件，不插入密码，也不记录远端输出。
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
if [ ! -d "$runtime" ] || [ ! -S "$runtime/bus" ]; then echo 'ERR:NO_DESKTOP_SESSION'; exit 1; fi
if ! pgrep -u "$uid" -x gnome-shell >/dev/null 2>&1; then echo 'ERR:NO_GNOME_SESSION'; exit 1; fi
installed=0
if dpkg-query -W -f='${Status}' gnome-remote-desktop 2>/dev/null | grep -q 'install ok installed'; then installed=1; fi
grdctl=0
if command -v grdctl >/dev/null 2>&1; then grdctl=1; fi
rdp_port=0
if command -v ss >/dev/null 2>&1; then
  if ss -H -ltn 2>/dev/null | grep -Eq ':3389[[:space:]]'; then rdp_port=1; fi
elif awk 'NR > 1 && $4 == "0A" { split($2, a, ":"); if (a[length(a)] == "0D3D") found=1 } END { exit !found }' /proc/net/tcp /proc/net/tcp6 2>/dev/null; then
  rdp_port=1
fi
printf 'DETECT installed=%s grdctl=%s rdp_port=%s\n' "$installed" "$grdctl" "$rdp_port"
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
