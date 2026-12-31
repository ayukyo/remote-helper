using System.Text;
using System.Text.Json;
using RemoteHelper;

internal static class RdpWakeTests
{
    private const string Token = "native-test-token";

    private static void Assert(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static JsonElement Body(ApiResponse response) => JsonDocument.Parse(response.Body).RootElement;

    private static ApiResponse Add(Backend backend, string json)
        => backend.Handle("POST", "/api/records", Backend.ApiHost, null, Token, json);

    private static ApiResponse Connect(Backend backend, string id)
        => backend.Handle("POST", "/api/records/" + id + "/connect", Backend.ApiHost, null, Token, "{}");

    private static string NewDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "rh-rdp-wake-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static void RunAll(Action<string, Action> run)
    {
        Console.WriteLine();
        Console.WriteLine("== RDP desktop wake ==");

        run("RDP wake: empty saved credentials skip without probing or executing", () =>
        {
            int reached = 0, executed = 0;
            var wake = new RdpDesktopWake(_ => { reached++; return true; }, (_, _, _) => { executed++; return new RdpWakeResult("UNLOCKED"); });
            Assert(wake.TryWake("host.example", "", "secret").Outcome == "SKIPPED_NO_SAVED_PASSWORD", "blank user must skip");
            Assert(wake.TryWake("host.example", "user", null).Outcome == "SKIPPED_NO_SAVED_PASSWORD", "null password must skip");
            Assert(wake.TryWake("host.example", "user", "").Outcome == "SKIPPED_NO_SAVED_PASSWORD", "empty password must skip");
            Assert(wake.TryWake("", "user", "secret").Outcome == "SKIPPED_NO_SAVED_PASSWORD", "blank host must skip");
            Assert(reached == 0 && executed == 0, "skip must not touch network");
        });

        run("RDP wake: unavailable SSH, thrown executor and unexpected output stay non-fatal", () =>
        {
            var unreachable = new RdpDesktopWake(_ => false, (_, _, _) => throw new InvalidOperationException("must not execute"));
            Assert(unreachable.TryWake("host.example", "user", "secret").Outcome == "SSH_UNAVAILABLE", "closed SSH -> unavailable");
            var thrown = new RdpDesktopWake(_ => true, (_, _, _) => throw new InvalidOperationException("contains-secret-marker"));
            var result = thrown.TryWake("host.example", "user", "secret");
            Assert(result.Outcome == "SSH_ERROR" && !result.Outcome.Contains("secret"), "executor error maps to safe token");
            Assert(new RdpWakeResult("UNLOCKED").Unlocked && new RdpWakeResult("ALREADY_UNLOCKED").Unlocked, "only success tokens mean unlocked");
            Assert(!new RdpWakeResult("LOCKED_UNSUPPORTED").Unlocked && !new RdpWakeResult("SSH_ERROR").Unlocked, "failures never claim unlocked");
        });

        run("RDP wake: parsing accepts only final known token and reports missing Python", () =>
        {
            Assert(RdpDesktopWake.ParseResult("banner\r\nUNLOCKED\r\n", 0).Outcome == "UNLOCKED", "last known line wins");
            Assert(RdpDesktopWake.ParseResult("noise\nLOCKED_WAYLAND_NOT_A_TOKEN\n", 0).Outcome == "WAKE_UNAVAILABLE", "unknown token fails closed");
            Assert(RdpDesktopWake.ParseResult("", 127).Outcome == "PYTHON_UNAVAILABLE", "exit 127 signals missing interpreter");
            Assert(RdpDesktopWake.ParseResult(null, 0).Outcome == "WAKE_UNAVAILABLE", "empty output is not success");
            Assert(!RdpDesktopWake.ParseResult("UNLOCKED disguised", 0).Unlocked, "partial line must not unlock");
            Assert(RdpDesktopWake.ParseResult("XSESSION_FIXED\r\nALREADY_UNLOCKED\r\n", 0).Outcome == "ALREADY_UNLOCKED", "compatibility result cannot mask wake outcome");
        });

        run("RDP wake: command carries only base64 script and generated script has required safety gates", () =>
        {
            string command = RdpDesktopWake.BuildRemoteCommand();
            string encoded = RemoteScript.Parse(RdpWakeScript.Script).ToBase64();
            Assert(command == "python3 -c 'import base64;exec(base64.b64decode(\"" + encoded + "\").decode(\"utf-8\"))'", "fixed command shape");
            Assert(command.StartsWith("python3 -c ") && command.Contains("preview-secret") == false, "no password marker in fixed command");
            string script = RdpWakeScript.Script;
            Assert(script.Contains("sys.stdin.buffer.readline()"), "password arrives on stdin");
            Assert(script.Contains("libXtst.so.6") && script.Contains("XTestFakeKeyEvent"), "uses XTest key events");
            Assert(script.Contains("LOCKED_UNSUPPORTED") && script.Contains("props.get(\"Type\") != \"x11\""), "Wayland/locked session is refused explicitly");
            Assert(script.Contains("ALREADY_UNLOCKED") && script.Contains("UNLOCKED") && script.Contains("LOCKED_UNLOCK_FAILED"), "reports verified outcomes");
            Assert(script.Contains("_ensure_xsession_compat") && script.Contains("XSESSION_FIXED") && script.Contains("XSESSION_ALREADY_COMPATIBLE"), "repairs NVIDIA xsession shell compatibility");
            Assert(script.Contains(".remote-helper-backup-") && script.Contains("os.replace(candidate, path)"), "keeps a backup and publishes the repair atomically");
            Assert(script.Contains("gnome-shell") && script.Contains("DISPLAY") && script.Contains("XAUTHORITY"), "discovers display from live GNOME environment");
            Assert(!script.Contains("subprocess.Popen") && !script.Contains("os.system"), "does not launch shells");
        });

        run("RDP wake: backend unlocks before credential deployment and mstsc launch", () =>
        {
            string dir = NewDir();
            string secret = "Rdp-Wake-Secret!42";
            var steps = new List<string>();
            var wake = new RdpDesktopWake(
                host => { steps.Add("probe:" + host); return true; },
                (host, user, password) =>
                {
                    steps.Add("wake:" + host + ":" + user + ":" + (password == secret ? "same-secret" : "wrong-secret"));
                    return new RdpWakeResult("UNLOCKED");
                });
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"),
                (target, user, password) => steps.Add("credential:" + target + ":" + user),
                remote => { steps.Add("launch:" + remote); return 1; }, _ => { }, desktopWake: wake);
            string created = Add(backend, JsonSerializer.Serialize(new { alias = "ubuntu", host = "10.9.150.108", username = "nvidia", password = secret })).Body;
            string id = Body(new ApiResponse { Body = created }).GetProperty("record").GetProperty("id").GetString() ?? "";
            var response = Connect(backend, id);
            Assert(response.Status == 200, "connect succeeds: " + response.Body);
            Assert(steps.SequenceEqual(new[]
            {
                "probe:10.9.150.108", "wake:10.9.150.108:nvidia:same-secret",
                "credential:TERMSRV/10.9.150.108:nvidia", "launch:/v:10.9.150.108:3389",
            }), "order probe -> unlock -> credential -> launch: " + string.Join(" | ", steps));
            string log = File.ReadAllText(Path.Combine(dir, "logs", "host.log"));
            Assert(log.Contains("RDP_WAKE host=10.9.150.108 outcome=UNLOCKED"), "log records outcome and host");
            Assert(!log.Contains(secret) && !response.Body.Contains(secret), "password never appears in log or API response");
        });

        run("RDP wake: unsupported or failed wake still attempts normal mstsc launch", () =>
        {
            string dir = NewDir();
            var wakes = new List<string>();
            var wake = new RdpDesktopWake(_ => true, (host, user, password) => new RdpWakeResult("LOCKED_UNSUPPORTED"));
            int launched = 0;
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, remote => { launched++; return 1; }, _ => { }, desktopWake: wake);
            string id = Body(Add(backend, JsonSerializer.Serialize(new { host = "wayland.example", username = "u", password = "pw" }))).GetProperty("record").GetProperty("id").GetString() ?? "";
            var response = Connect(backend, id);
            Assert(response.Status == 200 && launched == 1, "Wayland/session refusal preserves the original launch path");
            string log = File.ReadAllText(Path.Combine(dir, "logs", "host.log"));
            Assert(log.Contains("outcome=LOCKED_UNSUPPORTED") && !log.Contains("\"pw\""), "wayland outcome logged without password");
        });

        run("RDP wake: records without saved password skip the wake step", () =>
        {
            string dir = NewDir();
            int wakeCalls = 0, launches = 0;
            var wake = new RdpDesktopWake(_ => true, (_, _, _) => { wakeCalls++; return new RdpWakeResult("UNLOCKED"); });
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, remote => { launches++; return 1; }, _ => { }, desktopWake: wake);
            string id = Body(Add(backend, JsonSerializer.Serialize(new { host = "plain.example", username = "u" }))).GetProperty("record").GetProperty("id").GetString() ?? "";
            var response = Connect(backend, id);
            Assert(response.Status == 200 && launches == 1 && wakeCalls == 0, "no password = no SSH unlock attempt");
        });

        run("RDP wake: unlock failure leaves launch-failure cleanup and counters unchanged", () =>
        {
            string dir = NewDir();
            int wakeCalls = 0;
            var cleaned = new List<string>();
            var wake = new RdpDesktopWake(_ => true, (_, _, _) => { wakeCalls++; return new RdpWakeResult("SSH_ERROR"); });
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, remote => throw new IOException("mstsc missing"), cleaned.Add, desktopWake: wake);
            string id = Body(Add(backend, JsonSerializer.Serialize(new { host = "fail.example", username = "u", password = "pw" }))).GetProperty("record").GetProperty("id").GetString() ?? "";
            var response = Connect(backend, id);
            Assert(response.Status == 500 && wakeCalls == 1, "failed launch still reports 500 after one safe wake attempt");
            Assert(cleaned.SequenceEqual(new[] { "TERMSRV/fail.example" }), "existing credential cleanup preserved");
            var record = Body(backend.Handle("GET", "/api/bootstrap", Backend.ApiHost, null, Token, null)).GetProperty("records")[0];
            Assert(record.GetProperty("useCount").GetInt32() == 0, "failed launch is not counted");
        });
    }
}
