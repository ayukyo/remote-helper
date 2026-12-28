using System.Net.Sockets;
using Renci.SshNet;

namespace RemoteHelper;

internal sealed record RdpWakeResult(string Outcome)
{
    public bool Unlocked => Outcome is "UNLOCKED" or "ALREADY_UNLOCKED";
}

/// <summary>
/// 标准 RDP 连接前的一个兼容步骤：目标为 Ubuntu GNOME X11 且已锁屏时，
/// 用已保存的账户经 SSH 在本机锁屏界面输入密码解锁，随后再交给 mstsc。
/// 密码只写入 SSH stdin；不可达、Wayland 或未保存凭据时安静跳过，原流程不变。
/// </summary>
internal sealed class RdpDesktopWake
{
    private static readonly HashSet<string> KnownTokens = new(StringComparer.Ordinal)
    {
        "UNLOCKED", "ALREADY_UNLOCKED", "NO_GRAPHICAL_SESSION", "LOCKED_UNSUPPORTED",
        "LOCKED_NO_PASSWORD", "LOCKED_UNSUPPORTED_KEY", "LOCKED_DISPLAY_UNAVAILABLE",
        "LOCKED_UNLOCK_FAILED", "ERROR",
    };

    private readonly Func<string, bool> _reachable;
    private readonly Func<string, string, string, RdpWakeResult> _execute;

    public RdpDesktopWake()
        : this(SshReachable, ExecuteOverSsh)
    {
    }

    internal RdpDesktopWake(Func<string, bool> reachable, Func<string, string, string, RdpWakeResult> execute)
    {
        _reachable = reachable ?? throw new ArgumentNullException(nameof(reachable));
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
    }

    public RdpWakeResult TryWake(string host, string? username, string? password)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            return new RdpWakeResult("SKIPPED_NO_SAVED_PASSWORD");
        try
        {
            if (!_reachable(host)) return new RdpWakeResult("SSH_UNAVAILABLE");
            return _execute(host, username, password);
        }
        catch
        {
            // 调用方只需要结果标识；异常文本可能来自 SSH 库，不写入日志。
            return new RdpWakeResult("SSH_ERROR");
        }
    }

    private static bool SshReachable(string host)
    {
        try
        {
            using var client = new TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(650));
            client.ConnectAsync(host, 22, timeout.Token).GetAwaiter().GetResult();
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    internal static string BuildRemoteCommand()
    {
        // Transport boundary normalizes generated scripts regardless of the checkout line endings.
        string encoded = RemoteScript.Parse(RdpWakeScript.Script).ToBase64();
        return "python3 -c 'import base64;exec(base64.b64decode(\"" + encoded + "\").decode(\"utf-8\"))'";
    }

    internal static RdpWakeResult ParseResult(string? output, int exitStatus)
    {
        if (!string.IsNullOrEmpty(output))
        {
            string[] lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string token = lines[i].Trim();
                if (KnownTokens.Contains(token)) return new RdpWakeResult(token);
            }
        }
        return new RdpWakeResult(exitStatus == 127 ? "PYTHON_UNAVAILABLE" : "WAKE_UNAVAILABLE");
    }

    private static RdpWakeResult ExecuteOverSsh(string host, string username, string password)
    {
        string commandText = BuildRemoteCommand();
        ConnectionInfo info = new(host, 22, username, new PasswordAuthenticationMethod(username, password))
        {
            Timeout = TimeSpan.FromSeconds(3),
        };
        using var client = new SshClient(info);
        client.Connect();
        using SshCommand command = client.CreateCommand(commandText);
        command.CommandTimeout = TimeSpan.FromSeconds(12);
        IAsyncResult pending = command.BeginExecute();
        using (Stream input = command.CreateInputStream())
        using (var writer = new StreamWriter(input) { AutoFlush = true })
        {
            writer.WriteLine(password);
        }
        command.EndExecute(pending);
        return ParseResult(command.Result, command.ExitStatus ?? -1);
    }
}
