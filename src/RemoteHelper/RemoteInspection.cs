using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace RemoteHelper;

internal sealed partial class RemoteProvisioner
{
    /// <summary>只读能力体检：仅运行探测脚本和 TCP 可达性检查，不启动准备、不配置桌面。</summary>
    public Task<ProvisionReport> InspectAsync(PrepareRequest request, Func<string, bool> trustHostKey, CancellationToken cancellationToken)
        => Task.Run(() => InspectCore(request, trustHostKey, cancellationToken), cancellationToken);

    internal static ProvisionReport UnsupportedReport(string detail)
    {
        // 未支持的系统也返回完整的固定能力与动作清单，桌面界面无需特判结构。
        ProvisionReport blocked = ProvisioningPlanner.Build(new Dictionary<string, string>
        {
            ["os_family"] = "unsupported", ["desktop_checked"] = "0"
        });
        return blocked with { Summary = detail, Warnings = new[] { detail } };
    }

    private static ProvisionReport InspectCore(PrepareRequest request, Func<string, bool> trustHostKey, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        SshClient? client = null;
        var temporary = new List<string>();
        bool hostKeyRejected = false;
        try
        {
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
                if (error is "OS_UNSUPPORTED" or "OS_VERSION" or "NO_OS_RELEASE")
                    return UnsupportedReport(UnsupportedSystem);
                return UnsupportedReport("无法识别设备当前的桌面环境，未修改设备。");
            }
            if (detect.ExitCode != 0 || !found.ContainsKey("installed") || !found.ContainsKey("rdp_port") || !found.ContainsKey("desktop_checked"))
                throw Fail("PREPARE_FAILED", "无法检查设备当前的桌面环境，未修改设备。");
            ct.ThrowIfCancellationRequested();
            bool reachable = RemotePortProbe.IsOpenAsync(request.Host, request.RdpPort, ct).GetAwaiter().GetResult();
            ProvisionReport report = ProvisioningPlanner.Build(found, reachable, found["desktop_checked"] == "1");
            return report;
        }
        catch (ProvisionException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is SshException or SshOperationTimeoutException or SocketException or IOException)
        {
            throw Fail("SSH_UNREACHABLE", "与设备的 SSH 会话意外中断，请确认设备仍在线后重试。");
        }
        catch (Exception)
        {
            throw Fail("PREPARE_FAILED", "体检远程桌面时发生错误，未修改设备。");
        }
        finally
        {
            try
            {
                if (client is { IsConnected: true } && temporary.Count > 0)
                    RunCommand(client, "rm -f " + string.Join(" ", temporary.Select(Quote)), TimeSpan.FromSeconds(5));
            }
            catch { }
            try { client?.Dispose(); } catch { }
        }
    }
}
