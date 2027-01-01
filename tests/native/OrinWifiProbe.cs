using System.Reflection;
using System.Text.Json;
using RemoteHelper;
using Renci.SshNet;

/// <summary>
/// Explicit diagnostics against an already-authorized device on its LAN address.
/// The production USB gateway transport is not replaced in the application; this
/// probe-only transport lets the real NetworkManager rules be checked without USB.
/// </summary>
internal static class OrinWifiProbe
{
    public static int Run(string recordId, string host)
    {
        if (host.Length == 0) throw new ArgumentException("Set REMOTE_HELPER_ORIN_WIFI_PROBE_HOST to the authorized Orin LAN address.");
        string dataDir = Environment.GetEnvironmentVariable("REMOTE_HELPER_DATA_DIR") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteHelper");
        using JsonDocument state = JsonDocument.Parse(File.ReadAllText(Path.Combine(dataDir, "records.json")));
        JsonElement record = state.RootElement.GetProperty("records").EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == recordId);
        string username = record.GetProperty("username").GetString() ?? "";
        string protectedPassword = record.GetProperty("passwordProtected").GetString() ?? "";
        MethodInfo unprotect = typeof(Backend).GetMethod("UnprotectSecret", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingMethodException("Backend.UnprotectSecret");
        string password = (string)(unprotect.Invoke(null, new object[] { protectedPassword }) ?? "");
        try
        {
            var wifi = new OrinWifi(new LanReadOnlyTransport(host), message => Console.WriteLine("LOG " + message));
            WifiSnapshot before = wifi.Probe(username, password);
            Console.WriteLine($"PROBE transport=LAN-SSH-not-USB host={host} iface={before.iface} state={before.state} ssid={before.ssid} ipv4={before.ipv4} sshListening={before.sshListening} sshReachable={before.sshReachable} networks={before.networks.Count} supported={before.networks.Count(n => n.supported)} saved={before.networks.Count(n => n.saved)} connected={before.networks.Count(n => n.connected)} changed={before.changed}");
            if (before.state != "COMPLETED" || before.ssid.Length == 0 || before.ipv4.Length == 0)
            {
                Console.WriteLine("SKIP idempotent connect: real device is not currently connected with IPv4; probe made no network changes");
                return 0;
            }
            // The non-empty placeholder passes the UI rule but is never used: Connect returns
            // before touching the transport when the requested network is already connected.
            WifiSnapshot again = wifi.Connect(username, password, before.ssid, "probe-only-idempotent");
            if (again.changed || again.ssid != before.ssid || again.ipv4 != before.ipv4 || again.state != "COMPLETED")
                throw new Exception("Idempotent connect did not preserve the connected Wi-Fi state.");
            Console.WriteLine($"PASS idempotent-connect transport=LAN-SSH-not-USB ssid={again.ssid} ipv4={again.ipv4} changed={again.changed} sshListening={again.sshListening} sshReachable={again.sshReachable}");
            return 0;
        }
        finally { password = ""; }
    }

    private sealed class LanReadOnlyTransport : IOrinWifiTransport
    {
        private readonly string _host;

        public LanReadOnlyTransport(string host) => _host = host;

        public OrinWifiRemote Read(string username, string password)
        {
            var info = new ConnectionInfo(_host, 22, username, new PasswordAuthenticationMethod(username, password))
            {
                Timeout = TimeSpan.FromSeconds(8),
            };
            using var client = new SshClient(info) { KeepAliveInterval = TimeSpan.FromSeconds(2) };
            client.HostKeyReceived += (_, e) => e.CanTrust = true;
            try
            {
                client.Connect();
                if (!client.IsConnected) throw new WifiOperationException("PROBE_CONNECT_FAILED", "LAN SSH diagnostics connection was not established.", 502);
                return new OrinWifiRemote(
                    Run(client, "LC_ALL=C nmcli -t -f DEVICE,TYPE,STATE,CONNECTION device status"),
                    Run(client, "LC_ALL=C nmcli -t -f IN-USE,SSID,SIGNAL,SECURITY device wifi list"),
                    Run(client, "LC_ALL=C nmcli -t -f NAME,TYPE,ACTIVE connection show"),
                    Run(client, "ip -4 -o addr show"),
                    Run(client, "cat /proc/net/tcp /proc/net/tcp6"));
            }
            catch (WifiOperationException) { throw; }
            catch (Exception ex)
            {
                Console.WriteLine("PROBE SSH failure type=" + ex.GetType().Name);
                throw new WifiOperationException("PROBE_LAN_SSH_FAILED", "LAN SSH diagnostics failed before NetworkManager could be read.", 502);
            }
        }

        public void ConnectNetwork(string username, string password, string ssid, string passphrase)
            => throw new WifiOperationException("PROBE_READ_ONLY", "The diagnostics transport does not change Wi-Fi.", 409);

        public void ConnectSavedNetwork(string username, string password, string profile)
            => throw new WifiOperationException("PROBE_READ_ONLY", "The diagnostics transport does not change Wi-Fi.", 409);

        public void RestoreNetwork(string username, string password, string profile)
            => throw new WifiOperationException("PROBE_READ_ONLY", "The diagnostics transport does not change Wi-Fi.", 409);

        private static AdbWifiCommandResult Run(SshClient client, string command)
        {
            using SshCommand ssh = client.CreateCommand(command);
            ssh.CommandTimeout = TimeSpan.FromSeconds(15);
            string output = ssh.Execute() ?? "";
            string error = ssh.Error ?? "";
            return new AdbWifiCommandResult(ssh.ExitStatus ?? -1, output, error);
        }
    }
}
