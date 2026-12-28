using RemoteHelper;

internal static class LiveDeviceInfoTests
{
    // Explicit opt-in: the normal suite never contacts a device or reads secrets.
    public static void RunAll(Action<string, Action> run)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("REMOTE_HELPER_DEVICE_E2E"), "1", StringComparison.Ordinal)) return;
        run("真机只读设备信息：生产 SSH 探针编码后经 Linux sh 返回完整快照", () =>
        {
            string host = Environment.GetEnvironmentVariable("REMOTE_HELPER_DEVICE_HOST") ?? "";
            string user = Environment.GetEnvironmentVariable("REMOTE_HELPER_DEVICE_USER") ?? "";
            string password = Environment.GetEnvironmentVariable("REMOTE_HELPER_DEVICE_PASSWORD") ?? "";
            string expectedHost = Environment.GetEnvironmentVariable("REMOTE_HELPER_DEVICE_EXPECTED_HOST") ?? "";
            if (host.Length == 0 || user.Length == 0 || password.Length == 0 || expectedHost.Length == 0)
                throw new InvalidOperationException("Explicit device E2E requires host, expected host, user and password env vars.");
            if (!string.Equals(host, expectedHost, StringComparison.Ordinal))
                throw new InvalidOperationException("Device E2E host must exactly match the explicitly authorized host.");

            DateTimeOffset started = DateTimeOffset.Now;
            string raw = DeviceInfoCollector.RunSshProbe(host, 22, user, password, "", _ => true, CancellationToken.None);
            DeviceInfoReport report = DeviceInfoCollector.BuildReport(
                DeviceInfoCollector.ParseProbe(raw), "SSH", host, Backend.RdpKind, new List<string>(), started);
            DeviceInfoSection? identity = report.Sections.FirstOrDefault(section => section.Id == "identity");
            if (identity is null || identity.Items.Count == 0 || identity.Items.Any(item => item.Value.Length == 0))
                throw new Exception("Device snapshot is missing identity fields.");
            Console.WriteLine("        verified live device: " + string.Join("; ", identity.Items.Select(item => item.Id + "=" + item.Value)) +
                              " / sections=" + report.Sections.Count);
        });
    }
}
