using RemoteHelper;

/// <summary>Explicit real-device probe; CI runs the normal suite because the serial variable is unset.</summary>
internal static class AdbWifiProbe
{
    public static int Run(string serial, string adbPath)
    {
        if (adbPath.Length == 0) throw new ArgumentException("Set REMOTE_HELPER_WIFI_PROBE_ADB to the bundled adb.exe path.");
        var wifi = new AdbWifi(adbPath, message => Console.WriteLine("LOG " + message));
        WifiSnapshot before = wifi.Probe(serial);
        Console.WriteLine($"PROBE iface={before.iface} state={before.state} ssid={before.ssid} ipv4={before.ipv4} sshListening={before.sshListening} sshReachable={before.sshReachable} networks={before.networks.Count} supported={before.networks.Count(n => n.supported)} saved={before.networks.Count(n => n.saved)} connected={before.networks.Count(n => n.connected)} changed={before.changed}");
        if (before.state != "COMPLETED" || before.ssid.Length == 0 || before.ipv4.Length == 0)
        {
            Console.WriteLine("SKIP idempotent connect: device is not currently connected with IPv4; probe made no network changes");
            return 0;
        }
        WifiSnapshot again = wifi.Connect(serial, before.ssid, null);
        if (again.changed || again.ssid != before.ssid || again.ipv4 != before.ipv4 || again.state != "COMPLETED")
            throw new Exception("Idempotent connect did not preserve the connected Wi-Fi state.");
        Console.WriteLine($"PASS idempotent-connect ssid={again.ssid} ipv4={again.ipv4} changed={again.changed} sshListening={again.sshListening} sshReachable={again.sshReachable}");
        return 0;
    }
}
