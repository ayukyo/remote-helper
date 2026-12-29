using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace RemoteHelper;

internal sealed class UsbLanException : Exception
{
    public int Status { get; }
    public string Code { get; }
    public UsbLanException(int status, string code, string message) : base(message)
    {
        Status = status;
        Code = code;
    }
}

internal sealed record DeviceLanAddress(string Address, string Interface, bool IsDefaultRoute);

/// <summary>
/// Reads the LAN addresses of the NVIDIA USB peer. The USB gateway is only the
/// SSH transport to the board; it is never returned as the board's LAN address.
/// </summary>
internal static class NvidiaUsbLan
{
    internal const string QueryCommand = "ip -o -4 addr show scope global; echo __RH_DEFAULT__; ip -4 route show default";
    private static readonly Regex AddressLine = new(@"^\d+:\s+(\S+)\s+inet\s+(\d{1,3}(?:\.\d{1,3}){3})/\d+\b.*\bscope\s+global\b", RegexOptions.CultureInvariant);
    private static readonly Regex DefaultLine = new(@"^default\b.*\bdev\s+(\S+)", RegexOptions.CultureInvariant);
    private static readonly Regex VirtualInterface = new(@"^(?:lo|l4tbr.*|usb\d*|rndis.*|docker.*|br-.*|veth.*|virbr.*|tun\d*|tap\d*|wg\d*|tailscale.*|zt.*|podman.*|flannel.*|cni.*|kube.*)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static IReadOnlyList<DeviceLanAddress> ParseAddresses(string output)
    {
        var addresses = new List<DeviceLanAddress>();
        bool routes = false;
        var defaultDevices = new List<string>();
        foreach (string raw in (output ?? "").Split('\n'))
        {
            string line = raw.Trim();
            if (line == "__RH_DEFAULT__") { routes = true; continue; }
            if (!routes)
            {
                Match match = AddressLine.Match(line);
                if (!match.Success) continue;
                string iface = match.Groups[1].Value;
                string address = match.Groups[2].Value;
                if (!System.Net.IPAddress.TryParse(address, out System.Net.IPAddress? parsed) ||
                    parsed.AddressFamily != AddressFamily.InterNetwork) continue;
                if (IsExcluded(iface, address)) continue;
                if (addresses.Any(item => item.Address == address && item.Interface == iface)) continue;
                addresses.Add(new DeviceLanAddress(address, iface, false));
            }
            else
            {
                Match match = DefaultLine.Match(line);
                if (match.Success && !defaultDevices.Contains(match.Groups[1].Value)) defaultDevices.Add(match.Groups[1].Value);
            }
        }
        return addresses
            .OrderBy(item => defaultDevices.IndexOf(item.Interface) is int index && index >= 0 ? index : int.MaxValue)
            .ThenBy(item => item.Interface, StringComparer.Ordinal)
            .Select(item => item with { IsDefaultRoute = defaultDevices.Contains(item.Interface) })
            .ToList();
    }

    private static bool IsExcluded(string iface, string address)
    {
        if (iface.Length == 0 || VirtualInterface.IsMatch(iface)) return true;
        if (address.StartsWith("192.168.55.", StringComparison.Ordinal) ||
            address.StartsWith("169.254.", StringComparison.Ordinal) ||
            address.StartsWith("127.", StringComparison.Ordinal) ||
            address.StartsWith("0.", StringComparison.Ordinal)) return true;
        byte[] bytes = System.Net.IPAddress.Parse(address).GetAddressBytes();
        return bytes[0] >= 224; // multicast / reserved
    }

    internal static IReadOnlyList<DeviceLanAddress> Query(string gateway, string username, string password)
    {
        var info = new ConnectionInfo(gateway, 22, username, new PasswordAuthenticationMethod(username, password))
        {
            Timeout = TimeSpan.FromSeconds(8),
        };
        using var client = new SshClient(info)
        {
            // This is a temporary, explicitly requested read over the directly attached
            // USB peer. Do not pin/persist its host key as the LAN card's identity.
            KeepAliveInterval = TimeSpan.FromSeconds(2),
        };
        client.HostKeyReceived += (_, e) => e.CanTrust = true;
        try
        {
            client.Connect();
            if (!client.IsConnected) throw new UsbLanException(502, "USB_LAN_UNAVAILABLE", "无法通过 USB 连接设备，请检查数据线后重试。");
            using SshCommand command = client.CreateCommand(QueryCommand);
            command.CommandTimeout = TimeSpan.FromSeconds(8);
            string output = command.Execute() ?? "";
            if (command.ExitStatus != 0)
                throw new UsbLanException(502, "USB_LAN_UNREADABLE", "设备未返回网络接口信息，请确认设备系统支持 ip -4 命令。");
            return ParseAddresses(output);
        }
        catch (UsbLanException) { throw; }
        catch (Exception ex) when (ex is SshAuthenticationException or AuthenticationException)
        {
            throw new UsbLanException(422, "USB_LOGIN_FAILED", "无法登录 USB 设备，请检查这台设备的用户名和密码。");
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException or SshOperationTimeoutException or SshConnectionException or SshException)
        {
            throw new UsbLanException(502, "USB_LAN_UNAVAILABLE", "无法通过 USB 连接设备，请检查数据线和设备状态后重试。");
        }
    }
}
