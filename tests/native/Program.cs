using System.ComponentModel;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RemoteHelper;

internal static class Program
{
    private const string Token = "native-test-token";
    private const string Host = Backend.ApiHost;
    private static int _passed;
    private static int _failed;

    private static string Check(bool ok, string name, string detail = "")
    {
        if (!ok) throw new Exception("断言失败：" + name + (detail.Length > 0 ? " [" + detail + "]" : ""));
        return name;
    }

    private static JsonElement Body(ApiResponse response) => JsonDocument.Parse(response.Body).RootElement;
    private static ApiResponse Req(Backend backend, string method, string path, string? body = null, string? token = Token, string? host = Host, string? origin = null)
        => backend.Handle(method, path, host, origin, token, body);

    private static string NewDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "remote-helper-native-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Utf8Sha256(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static void Run(string name, Action body)
    {
        try
        {
            body();
            _passed++;
            Console.WriteLine("  PASS  " + name);
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine("  FAIL  " + name);
            Console.WriteLine("        " + ex.GetType().Name + ": " + ex.Message.Replace("\r", "").Replace("\n", " | "));
            if (Environment.GetEnvironmentVariable("REMOTE_HELPER_TEST_TRACE") == "1") Console.WriteLine(ex.StackTrace);
        }
    }

    private static ApiResponse Add(Backend backend, string json) => Req(backend, "POST", "/api/records", json);

    private static string Id(ApiResponse response) => Body(response).GetProperty("record").GetProperty("id").GetString() ?? "";

    private static JsonElement WaitForJob(Backend backend, string jobId, int timeoutMs = 8000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            ApiResponse response = Req(backend, "GET", "/api/prepares/" + jobId);
            Check(response.Status == 200, "准备任务可以查询", response.Body);
            JsonElement job = Body(response).GetProperty("job");
            if (job.GetProperty("status").GetString() is "succeeded" or "failed") return job;
            if (DateTime.UtcNow >= deadline) throw new Exception("等待准备任务超时：" + response.Body);
            Thread.Sleep(20);
        }
    }

    private static string ConnectAuto(Backend backend, string id, int expectedStatus = 202)
    {
        ApiResponse response = Req(backend, "POST", "/api/records/" + id + "/connect", "{}");
        Check(response.Status == expectedStatus, "自动准备连接返回 " + expectedStatus, response.Body);
        return Body(response).GetProperty("jobId").GetString() ?? throw new Exception("响应缺少 jobId");
    }

    [STAThread]
    private static int Main()
    {
        string probeSerial = Environment.GetEnvironmentVariable("REMOTE_HELPER_ADB_PROBE_SERIAL") ?? "";
        if (probeSerial.Length > 0) return AdbWorkspaceProbe.RunAsync(probeSerial, Environment.GetEnvironmentVariable("REMOTE_HELPER_ADB_PROBE_ADB") ?? "").GetAwaiter().GetResult();
        string wifiProbeSerial = Environment.GetEnvironmentVariable("REMOTE_HELPER_WIFI_PROBE_SERIAL") ?? "";
        if (wifiProbeSerial.Length > 0) return AdbWifiProbe.Run(wifiProbeSerial, Environment.GetEnvironmentVariable("REMOTE_HELPER_WIFI_PROBE_ADB") ?? "");
        string orinRecord = Environment.GetEnvironmentVariable("REMOTE_HELPER_ORIN_WIFI_PROBE_RECORD") ?? "";
        if (orinRecord.Length > 0) return OrinWifiProbe.Run(orinRecord, Environment.GetEnvironmentVariable("REMOTE_HELPER_ORIN_WIFI_PROBE_HOST") ?? "");
        Console.WriteLine("== Native backend: vault, DPAPI, records, credential lifecycle ==");
        Run("初始窗口是主显示屏的 2/3，最小尺寸不会撑大默认窗口", () =>
        {
            Check(WindowSizing.ComputeInitialSize(new Size(2880, 1800)) == new Size(1920, 1200), "2880×1800 → 1920×1200");
            Check(WindowSizing.ComputeInitialSize(new Size(1920, 1080)) == new Size(1280, 720), "1920×1080 → 1280×720");
            Check(WindowSizing.ComputeInitialSize(new Size(1366, 768)) == new Size(910, 512), "1366×768 → 向下取整 910×512");
            Check(WindowSizing.ComputeInitialSize(new Size(1, 1)) == new Size(1, 1), "极小正尺寸至少为 1");
            bool rejected = false;
            try { WindowSizing.ComputeInitialSize(new Size(0, 1080)); } catch (ArgumentOutOfRangeException) { rejected = true; }
            Check(rejected, "拒绝非正显示屏尺寸");
            foreach (Size display in new[] { new Size(3840, 2160), new Size(2880, 1800), new Size(1920, 1080), new Size(1366, 768), new Size(1024, 768), new Size(640, 480) })
            {
                Size initial = WindowSizing.ComputeInitialSize(display);
                Size minimum = WindowSizing.ComputeMinimumSize(initial);
                Check(initial.Width * 3 / 2 <= display.Width && initial.Height * 3 / 2 <= display.Height, "初始外框不超过显示屏的 2/3", $"{display.Width}×{display.Height} → {initial.Width}×{initial.Height}");
                Check(minimum.Width <= initial.Width && minimum.Height <= initial.Height, "下限不撑大初始外框", $"{minimum.Width}×{minimum.Height} <= {initial.Width}×{initial.Height}");
            }
            Size expected = WindowSizing.ComputeInitialSize(Screen.PrimaryScreen?.Bounds.Size ?? new Size(1920, 1080));
            using var window = new Form();
            WindowSizing.ApplyDefaultWindowSize(window);
            Check(window.Size == expected && window.MinimumSize == WindowSizing.ComputeMinimumSize(expected), "主窗口与 SSH 工作台共用的默认外框和最小尺寸来自同一计算", window.Size.ToString());
        });

        Run("圆角按 DPI 缩放并拒绝无效参数", () =>
        {
            Check(WindowCorners.CornerDiameter(26, 96) == 52, "96 DPI 主窗口圆角 26 → 直径 52");
            Check(WindowCorners.CornerDiameter(26, 144) == 78, "144 DPI 主窗口圆角按比例放大");
            Check(WindowCorners.CornerDiameter(24, 120) == 60, "120 DPI 查看器圆角 24 → 直径 60");
            bool rejectedRadius = false, rejectedDpi = false;
            try { WindowCorners.CornerDiameter(0, 96); } catch (ArgumentOutOfRangeException) { rejectedRadius = true; }
            try { WindowCorners.CornerDiameter(24, 0); } catch (ArgumentOutOfRangeException) { rejectedDpi = true; }
            Check(rejectedRadius && rejectedDpi, "无效圆角或 DPI 应拒绝");
        });

        Run("跨屏最大化使用原点为零的工作区尺寸，避免副屏工作区原点被重复偏移", () =>
        {
            var primary = new Rectangle(0, 0, 1920, 1040);
            var secondaryLeft = new Rectangle(-2560, 364, 2560, 1394);
            var secondaryRight = new Rectangle(2880, 364, 2560, 1394);
            Check(WindowMaximizer.BoundsFor(primary) == primary, "主屏保持原点为零的工作区");
            Check(WindowMaximizer.BoundsFor(secondaryLeft) == new Rectangle(0, 0, 2560, 1394), "左侧负坐标副屏仅保留工作区尺寸");
            Check(WindowMaximizer.BoundsFor(secondaryRight) == new Rectangle(0, 0, 2560, 1394), "右侧正坐标副屏仅保留工作区尺寸");
            foreach (var invalid in new[] { new Rectangle(0, 0, 0, 1080), new Rectangle(2880, 364, 2560, 0), new Rectangle(0, 0, -1, -1) })
            {
                bool rejected = false;
                try { WindowMaximizer.BoundsFor(invalid); } catch (ArgumentOutOfRangeException) { rejected = true; }
                Check(rejected, "无效工作区尺寸应拒绝", invalid.ToString());
            }
        });

        Run("无边框标题栏命中区域避开内嵌控件并按 DPI 缩放", () =>
        {
            var mainSize = new Size(1280, 720);
            Check(WindowChrome.HitTest(new Point(600, 10), mainSize, false, 96) == WindowChrome.HitCaption, "主窗口顶部空白区用于拖动");
            Check(WindowChrome.HitTest(new Point(1200, 10), mainSize, false, 96) == WindowChrome.HitClient, "主窗口右侧窗控保持可点击");
            foreach (int dpi in new[] { 96, 120, 144, 192 })
                Check(WindowChrome.HitTest(new Point(30, WindowChrome.SshCaptionHeightDip * dpi / 96 - 1), new Size(1920, 1080), false, dpi, WindowChrome.SshCaptionHeightDip, WindowChrome.SshHeaderControlsWidthDip) == WindowChrome.HitCaption,
                    "SSH 标题栏左侧可按 DPI 拖动", dpi.ToString());
            Check(WindowChrome.HitTest(new Point(500, 61), mainSize, false, 96, WindowChrome.SshCaptionHeightDip, WindowChrome.SshHeaderControlsWidthDip) == WindowChrome.HitCaption, "SSH 标题栏 62 DIP 以内仍为标题区域");
            Check(WindowChrome.HitTest(new Point(500, 62), mainSize, false, 96, WindowChrome.SshCaptionHeightDip, WindowChrome.SshHeaderControlsWidthDip) == WindowChrome.HitClient, "SSH 标题栏以下交还页面");
            Check(WindowChrome.HitTest(new Point(999, 20), mainSize, false, 96, WindowChrome.SshCaptionHeightDip, WindowChrome.SshHeaderControlsWidthDip) == WindowChrome.HitCaption, "SSH 状态徽标以左仍可拖动");
            Check(WindowChrome.HitTest(new Point(1000, 20), mainSize, false, 96, WindowChrome.SshCaptionHeightDip, WindowChrome.SshHeaderControlsWidthDip) == WindowChrome.HitClient, "SSH 状态徽标、语言与窗控均可点击");
            Check(WindowChrome.HitTest(new Point(600, 717), mainSize, false, 96, WindowChrome.SshCaptionHeightDip, WindowChrome.SshHeaderControlsWidthDip) == WindowChrome.HitBottom, "SSH 无边框窗口底部保留缩放边");
            foreach (var (edge, hit) in new[] { ("left", WindowChrome.HitLeft), ("right", WindowChrome.HitRight), ("top", WindowChrome.HitTop), ("bottom", WindowChrome.HitBottom),
                ("top-left", WindowChrome.HitTopLeft), ("top-right", WindowChrome.HitTopRight), ("bottom-left", WindowChrome.HitBottomLeft), ("bottom-right", WindowChrome.HitBottomRight) })
                Check(WindowChrome.HitForEdge(edge) == hit, "边框缩放方向 " + edge);
            foreach (string invalidEdge in new[] { "", "diagonal", "bottom-bottom-right", "bottom-right " })
                Check(WindowChrome.HitForEdge(invalidEdge) == 0, "忽略未知边框方向 " + invalidEdge);
            Check(WindowChrome.HitTest(new Point(131, 92), new Size(1920, 1080), false, 144, WindowChrome.SshCaptionHeightDip, WindowChrome.SshHeaderControlsWidthDip) == WindowChrome.HitCaption, "SSH 144 DPI 标题栏按比例增高");
            Check(WindowChrome.HitTest(new Point(1500, 20), new Size(1920, 1080), false, 144, WindowChrome.SshCaptionHeightDip, WindowChrome.SshHeaderControlsWidthDip) == WindowChrome.HitClient, "SSH 144 DPI 右侧控件区按比例保留");
            bool rejectedCaption = false, rejectedControls = false;
            try { WindowChrome.HitTest(new Point(10, 10), mainSize, false, 96, 0, 280); } catch (ArgumentOutOfRangeException) { rejectedCaption = true; }
            try { WindowChrome.HitTest(new Point(10, 10), mainSize, false, 96, 62, -1); } catch (ArgumentOutOfRangeException) { rejectedControls = true; }
            Check(rejectedCaption && rejectedControls, "无效标题栏及控件区尺寸应拒绝");
        });

        Run("首次启动载入示例且磁盘不含明文密码", () =>
        {
            string dir = NewDir();
            string seed = Path.Combine(dir, "seed-input.json");
            File.WriteAllText(seed, "[{\"alias\":\"示例\",\"host\":\"sample.example\",\"username\":\"demo\",\"password\":\"SeedSecret!42\"}]", new UTF8Encoding(false));
            var backend = new Backend(dir, Token, seed, (_, _, _) => { }, _ => 1, _ => { });
            string disk = File.ReadAllText(Path.Combine(dir, "records.json"));
            Check(!disk.Contains("SeedSecret!42") && disk.Contains("passwordProtected"), "磁盘必须只保存密文");
            var boot = Body(Req(backend, "GET", "/api/bootstrap"));
            Check(boot.GetProperty("ok").GetBoolean() && boot.GetProperty("app").GetString() == "remote-helper", "bootstrap ok");
            var r = boot.GetProperty("records")[0];
            Check(r.GetProperty("hasPassword").GetBoolean() && !r.TryGetProperty("passwordProtected", out _), "返回记录仅含 hasPassword");
        });

        Run("内嵌界面与种子自包含：无需旁文件或数据目录中的资源即可启动", () =>
        {
            string? informational = typeof(Backend).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            Check(informational == Backend.AppVersion || (informational?.StartsWith(Backend.AppVersion + "+", StringComparison.Ordinal) ?? false), "运行日志中的应用版本与程序集版本一致", Backend.AppVersion + " / " + informational);
            Check(EmbeddedAssets.HasUi, "四个正式界面资源已嵌入程序集");
            Check(EmbeddedAssets.TryGetUi("/", out byte[] root, out string rootType) && rootType.StartsWith("text/html") && Encoding.UTF8.GetString(root).Contains("<html", StringComparison.OrdinalIgnoreCase), "根路径返回内嵌 HTML");
            Check(EmbeddedAssets.TryGetUi("/index.html", out byte[] index, out string contentType) && index.AsSpan().SequenceEqual(root) && contentType == "text/html; charset=utf-8", "index.html 可直接读取");
            Check(EmbeddedAssets.TryGetUi("/app.js", out byte[] app, out string appType) && app.Length > 1000 && appType == "text/javascript; charset=utf-8", "app.js 已内嵌");
            Check(EmbeddedAssets.TryGetUi("/i18n.js", out byte[] i18n, out string i18nType) && i18n.Length > 1000 && i18nType == "text/javascript; charset=utf-8", "i18n.js 已内嵌");
            Check(EmbeddedAssets.TryGetUi("/remote-core.js", out byte[] core, out string coreType) && core.Length > 1000 && coreType == "text/javascript; charset=utf-8", "remote-core.js 已内嵌");
            Check(!EmbeddedAssets.TryGetUi("/../seed.json", out _, out _) && !EmbeddedAssets.TryGetUi("/ui/index.html", out _, out _) && !EmbeddedAssets.TryGetUi("/missing.js", out _, out _), "仅允许固定的界面资源");

            string dir = NewDir();
            var backend = new Backend(dir, Token);
            var boot = Body(Req(backend, "GET", "/api/bootstrap"));
            var records = boot.GetProperty("records");
            Check(records.GetArrayLength() == 1 && records[0].GetProperty("alias").GetString() == "示例工作站" && records[0].GetProperty("host").GetString() == "192.0.2.47", "无 seedPath 时从程序集读取默认示例");
            Check(!File.Exists(Path.Combine(dir, "seed.json")) && !Directory.Exists(Path.Combine(dir, "ui")), "数据目录不落地 seed.json 或 ui 文件夹");
            Check(File.Exists(Path.Combine(dir, "records.json")), "首次启动仍正常写入本机记录");
        });

        Run("自定义品牌图标内嵌：Windows 可解码多尺寸 ICO、透明 256px 母版与新版标识", () =>
        {
            Check(EmbeddedAssets.HasBranding, "品牌 ICO 与启动画面已嵌入程序集");
            byte[] ico = EmbeddedAssets.ReadApplicationIcon();
            int[] expectedSizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
            bool directoryValid = ico.Length > 6 + expectedSizes.Length * 16 &&
                BitConverter.ToUInt16(ico, 0) == 0 && BitConverter.ToUInt16(ico, 2) == 1 &&
                BitConverter.ToUInt16(ico, 4) == expectedSizes.Length;
            for (int i = 0; directoryValid && i < expectedSizes.Length; i++)
            {
                int entry = 6 + i * 16;
                int width = ico[entry] == 0 ? 256 : ico[entry];
                int height = ico[entry + 1] == 0 ? 256 : ico[entry + 1];
                int length = (int)BitConverter.ToUInt32(ico, entry + 8);
                int offset = (int)BitConverter.ToUInt32(ico, entry + 12);
                bool pngFrame = width == 256 && offset + length <= ico.Length &&
                    ico.AsSpan(offset, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
                bool dibFrame = width < 256 && offset + length <= ico.Length && length >= 40 &&
                    BitConverter.ToUInt32(ico, offset) == 40;
                directoryValid = width == expectedSizes[i] && height == width &&
                    BitConverter.ToUInt16(ico, entry + 4) == 1 && BitConverter.ToUInt16(ico, entry + 6) == 32 &&
                    length > 0 && offset >= 6 + expectedSizes.Length * 16 && (pngFrame || dibFrame);
            }
            Check(directoryValid, "ICO 目录覆盖 16–256px 九种尺寸，32 位 DIB 与 256px PNG 帧齐全");
            using (var iconStream = new MemoryStream(ico, writable: false))
            using (var applicationIcon = new Icon(iconStream))
            using (Bitmap rendered = applicationIcon.ToBitmap())
            {
                Check(rendered.Width == rendered.Height && rendered.Width >= 16, "Win32 图标资源可被 System.Drawing.Icon 解码", $"{rendered.Width}×{rendered.Height}");
                Check(rendered.GetPixel(0, 0).A == 0 && rendered.GetPixel(rendered.Width / 2, rendered.Height / 2).A == 255, "窗口图标保留透明圆角与实心主体");
            }
            byte[] splash = EmbeddedAssets.ReadSplashBrand();
            Check(splash.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }), "启动画面使用内嵌 PNG 母版");
            using (var splashStream = new MemoryStream(splash, writable: false))
            using (var artwork = new Bitmap(splashStream))
            {
                Check(artwork.Width == 256 && artwork.Height == 256, "母版尺寸 256×256");
                Check(artwork.GetPixel(0, 0).A == 0 && artwork.GetPixel(128, 128).A == 255, "母版透明背景与不透明主视觉");
                Color pointerInk = artwork.GetPixel(128, 128);
                Check(pointerInk.B > pointerInk.R + 80, "母版中心为蓝色指针", pointerInk.ToString());
            }
            Check(EmbeddedAssets.TryGetUi("/index.html", out byte[] index, out _), "读取内嵌首页");
            string page = Encoding.UTF8.GetString(index);
            Check(page.Contains("brand-disc", StringComparison.Ordinal) && page.Contains("#1746d2", StringComparison.Ordinal) && !page.Contains("<div class=\"brand-mark\" aria-hidden=\"true\"><svg width=\"19\"", StringComparison.Ordinal), "桌面首页使用新版指针品牌标识，不再绘制旧白箭头");
        });

        Run("健康检查公开；非法 Host/Origin/令牌均被拒绝", () =>
        {
            string dir = NewDir();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 1, _ => { });
            Check(Req(backend, "GET", "/api/health", token: null).Status == 200, "health 无需令牌");
            Check(Req(backend, "GET", "/api/bootstrap", token: null).Status == 401, "无令牌 401");
            Check(Req(backend, "GET", "/api/bootstrap", token: "wrong").Status == 401, "错误令牌 401");
            Check(Req(backend, "GET", "/api/bootstrap", host: "evil.example").Status == 403, "非法 Host 403");
            Check(Req(backend, "GET", "/api/bootstrap", host: "remote-helper.local").Status == 403, "界面源不能冒充 API Host");
            Check(Req(backend, "GET", "/api/bootstrap", host: null).Status == 403, "空 Host 403");
            Check(Req(backend, "GET", "/api/bootstrap", origin: "https://evil.example").Status == 403, "非法 Origin 403");
            Check(Req(backend, "GET", "/api/bootstrap", origin: "https://" + Host).Status == 403, "API 源不能冒充界面 Origin");
            Check(Req(backend, "POST", "/api/shutdown", origin: Backend.AppOrigin).Status == 200, "界面 Origin 访问 API 成功");
            Check(Req(backend, "GET", "/api/health?probe=1").Status == 200, "查询串被忽略");
            Check(Req(backend, "GET", "/api/nope").Status == 405, "未知 API 方法 405");
        });

        Run("新增、编辑保留/更新/清除密码与置顶；非法输入不破坏记录", () =>
        {
            string dir = NewDir();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 1, _ => { });
            string secret = "新密码-Native#73";
            var created = Add(backend, JsonSerializer.Serialize(new { alias = " 新机器 ", host = "box.example", port = 3390, username = " alice ", password = secret, group = " ", pinned = true }));
            Check(created.Status == 201, "新增 201");
            string id = Id(created);
            var r = Body(created).GetProperty("record");
            Check(r.GetProperty("alias").GetString() == "新机器" && r.GetProperty("group").GetString() == "未分组" && r.GetProperty("pinned").GetBoolean(), "默认值与裁剪");
            Check(r.GetProperty("hasPassword").GetBoolean() && !Body(created).GetRawText().Contains(secret), "创建响应不泄露密码");
            Check(!File.ReadAllText(Path.Combine(dir, "records.json")).Contains(secret), "磁盘无明文");
            var updated = Req(backend, "PUT", "/api/records/" + id, "{\"alias\":\"已改名\",\"pinned\":false}");
            Check(updated.Status == 200 && Body(updated).GetProperty("record").GetProperty("alias").GetString() == "已改名" && Body(updated).GetProperty("record").GetProperty("hasPassword").GetBoolean(), "省略 password 时保留");
            var pinned = Req(backend, "PUT", "/api/records/" + id, "{\"pinned\":true}");
            Check(Body(pinned).GetProperty("record").GetProperty("pinned").GetBoolean(), "置顶更新");
            string before = File.ReadAllText(Path.Combine(dir, "records.json"));
            var invalid = Req(backend, "PUT", "/api/records/" + id, "{\"port\":70000}");
            Check(invalid.Status == 400 && Body(invalid).GetProperty("error").GetProperty("code").GetString() == "INVALID_INPUT", "非法端口 400");
            Check(File.ReadAllText(Path.Combine(dir, "records.json")) == before, "非法输入不落盘");
            Check(Req(backend, "POST", "/api/records", "{\"host\":\"bad host\"}").Status == 400, "非法主机 400");
            Check(Add(backend, "not json").Status == 400, "非 JSON 400");
            Check(Add(backend, "{\"host\":\"ok.example\",\"alias\":\"" + new string('a', 81) + "\"}").Status == 400, "过长名称 400");
            var cleared = Req(backend, "PUT", "/api/records/" + id, "{\"password\":\"\"}");
            Check(!Body(cleared).GetProperty("record").GetProperty("hasPassword").GetBoolean(), "空密码清除");
            var reset = Req(backend, "PUT", "/api/records/" + id, JsonSerializer.Serialize(new { password = "second-secret" }));
            Check(Body(reset).GetProperty("record").GetProperty("hasPassword").GetBoolean(), "重新设置密码");
        });

        Run("连接计划：凭据写入、mstsc 参数、仅启动成功后计数", () =>
        {
            string dir = NewDir();
            var writes = new List<(string target, string user, string password)>();
            var launches = new List<string>();
            var cleaned = new List<string>();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (t, u, p) => writes.Add((t, u, p)), r => { launches.Add(r); return 123; }, cleaned.Add);
            string secret = "Connect-Secret!88";
            var created = Add(backend, JsonSerializer.Serialize(new { alias = "工作站", host = "target.example", username = "bob", password = secret }));
            string id = Id(created);
            var connected = Req(backend, "POST", "/api/records/" + id + "/connect", "{}");
            Check(connected.Status == 200, "connect 200", connected.Body);
            Check(writes.Count == 1 && writes[0].target == "TERMSRV/target.example" && writes[0].user == "bob" && writes[0].password == secret, "凭据写入 TERMSRV");
            Check(launches.Count == 1 && launches[0] == "/v:target.example:3389", "mstsc 默认端口");
            var r = Body(connected).GetProperty("record");
            Check(r.GetProperty("useCount").GetInt32() == 1 && r.GetProperty("lastConnectedAt").ValueKind == JsonValueKind.Number, "成功才计数");
            Check(connected.Body.Contains("mstsc /v:target.example:3389") && !connected.Body.Contains(secret), "返回命令且不泄露密码");
            string disk = File.ReadAllText(Path.Combine(dir, "records.json"));
            Check(disk.Contains("\"credentialDeployed\": true") && disk.Contains("TERMSRV/target.example"), "部署状态已持久化");
            Check(cleaned.Count == 0, "成功不清理");
        });

        Run("非默认端口、IPv6 与无密码直连", () =>
        {
            string dir = NewDir();
            var writes = new List<(string target, string user, string password)>();
            var launches = new List<string>();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (t, u, p) => writes.Add((t, u, p)), r => { launches.Add(r); return 1; }, _ => { });
            string ipv6 = Id(Add(backend, "{\"host\":\"fd00::47\",\"port\":3390,\"username\":\"u\",\"password\":\"pw\"}"));
            var res = Req(backend, "POST", "/api/records/" + ipv6 + "/connect", "{}");
            Check(res.Status == 200 && Body(res).GetProperty("target").GetString() == "[fd00::47]:3390", "IPv6 target 加方括号", res.Body);
            Check(writes[0].target == "TERMSRV/[fd00::47]:3390" && launches[0] == "/v:[fd00::47]:3390", "IPv6 凭据目标与命令");
            Check(Body(res).GetProperty("command").GetString() == "mstsc /v:[fd00::47]:3390", "mstsc IPv6");
            string nobody = Id(Add(backend, "{\"host\":\"plain.example\",\"username\":\"u\"}"));
            int before = writes.Count;
            var res2 = Req(backend, "POST", "/api/records/" + nobody + "/connect", "{}");
            Check(res2.Status == 200 && writes.Count == before && Body(res2).GetProperty("record").GetProperty("useCount").GetInt32() == 1, "无密码不写凭据");
        });

        Run("窗口接入后连接使用 UI 线程启动器", () =>
        {
            string dir = NewDir();
            int fallbackLaunches = 0;
            var uiLaunches = new List<string>();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => { fallbackLaunches++; return 1; }, _ => { });
            string id = Id(Add(backend, "{\"host\":\"ui.example\",\"port\":3391,\"username\":\"u\",\"password\":\"secret\"}"));
            backend.UseRdpLauncher(remote => { uiLaunches.Add(remote); return 456; });
            var connected = Req(backend, "POST", "/api/records/" + id + "/connect", "{}");
            Check(connected.Status == 200, "替换启动器后 connect 200", connected.Body);
            Check(fallbackLaunches == 0 && uiLaunches.SequenceEqual(new[] { "/v:ui.example:3391" }), "以替换的启动器为准且只调用一次");
            bool rejectedNull = false;
            try { backend.UseRdpLauncher(null!); } catch (ArgumentNullException) { rejectedNull = true; }
            Check(rejectedNull, "拒绝空启动器");
            Check(Req(backend, "POST", "/api/records/" + id + "/connect", "{}").Status == 200 && uiLaunches.Count == 2, "拒绝空启动器后仍保留原启动器");
        });

        Run("首次启动失败清理本次新写凭据且不计数", () =>
        {
            string dir = NewDir();
            bool fail = true;
            var cleaned = new List<string>();
            var launched = 0;
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => { launched++; if (fail) throw new FileNotFoundException("找不到 Windows 远程桌面程序 mstsc.exe。"); return 1; }, cleaned.Add);
            string id = Id(Add(backend, "{\"host\":\"new.example\",\"port\":3391,\"username\":\"u\",\"password\":\"secret\"}"));
            var res = Req(backend, "POST", "/api/records/" + id + "/connect", "{}");
            Check(res.Status == 500 && Body(res).GetProperty("error").GetProperty("code").GetString() == "LAUNCH_FAILED", "失败映射 LAUNCH_FAILED", res.Body);
            Check(launched == 1 && cleaned.SequenceEqual(new[] { "TERMSRV/new.example:3391" }), "清理本次凭据");
            var r = Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records")[0];
            Check(r.GetProperty("useCount").GetInt32() == 0 && string.IsNullOrEmpty(r.GetProperty("lastConnectedAt").ToString()), "失败不计数");
            fail = false;
            Check(Req(backend, "POST", "/api/records/" + id + "/connect", "{}").Status == 200 && cleaned.Count == 1, "重试成功后不再清理");
        });

        Run("已部署记录启动失败不误删既有凭据", () =>
        {
            string dir = NewDir();
            bool fail = false;
            var cleaned = new List<string>();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => { if (fail) throw new InvalidOperationException("mstsc 启动失败"); return 1; }, cleaned.Add);
            string id = Id(Add(backend, "{\"host\":\"keep.example\",\"username\":\"u\",\"password\":\"secret\"}"));
            Check(Req(backend, "POST", "/api/records/" + id + "/connect", "{}").Status == 200 && cleaned.Count == 0, "首次部署成功");
            fail = true;
            var res = Req(backend, "POST", "/api/records/" + id + "/connect", "{}");
            Check(res.Status == 500 && cleaned.Count == 0, "既有部署失败不清理", res.Body);
            var r = Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records")[0];
            Check(r.GetProperty("useCount").GetInt32() == 1, "失败不增加计数");
        });

        Run("更新端点/密码/删除会清理已部署凭据；撤销恢复需重新部署", () =>
        {
            string dir = NewDir();
            var cleaned = new List<string>();
            var writes = new List<string>();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (t, _, _) => writes.Add(t), _ => 1, cleaned.Add);
            string id = Id(Add(backend, "{\"host\":\"old.example\",\"username\":\"u\",\"password\":\"first\"}"));
            Check(Req(backend, "POST", "/api/records/" + id + "/connect", "{}").Status == 200, "首次部署");
            Check(Req(backend, "PUT", "/api/records/" + id, "{\"password\":\"second\"}").Status == 200 && cleaned.SequenceEqual(new[] { "TERMSRV/old.example" }), "改密码清理旧凭据");
            Check(Req(backend, "POST", "/api/records/" + id + "/connect", "{}").Status == 200 && writes.Count == 2, "再次部署");
            Check(Req(backend, "PUT", "/api/records/" + id, "{\"port\":3390}").Status == 200 && cleaned.Count == 2 && cleaned[1] == "TERMSRV/old.example", "改端口清理旧目标");
            Check(Req(backend, "POST", "/api/records/" + id + "/connect", "{}").Status == 200 && writes[^1] == "TERMSRV/old.example:3390", "新端点重新部署");
            int cleanBefore = cleaned.Count;
            Check(Req(backend, "DELETE", "/api/records/" + id).Status == 200 && cleaned.Count == cleanBefore + 1, "删除清理已部署凭据");
            Check(Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records").GetArrayLength() == 0, "已从列表移除");
            Check(Req(backend, "POST", "/api/records/" + id + "/restore", "{}").Status == 200, "撤销恢复");
            var restored = Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records")[0];
            Check(restored.GetProperty("hasPassword").GetBoolean() && restored.GetProperty("useCount").GetInt32() == 3, "撤销保留记录与计数");
            Check(Req(backend, "POST", "/api/records/" + id + "/restore", "{}").Status == 404, "不可重复撤销");
            Check(Req(backend, "DELETE", "/api/records/" + id).Status == 200 && cleaned.Count == cleanBefore + 1, "恢复后未重新部署，删除不误报清理");
            Check(Req(backend, "POST", "/api/records/" + id + "/restore", "{}").Status == 200, "再次撤销恢复");
            Check(Req(backend, "POST", "/api/records/" + id + "/connect", "{}").Status == 200 && writes.Count == 4, "撤销恢复后连接重新写凭据");
            Check(Req(backend, "DELETE", "/api/records/" + id).Status == 200 && cleaned.Count == cleanBefore + 2, "重新部署后的凭据随删除再次清理");
        });

        Run("损坏的密文给出可操作错误且不启动", () =>
        {
            string dir = NewDir();
            File.WriteAllText(Path.Combine(dir, "records.json"), "{\"version\":1,\"records\":[{\"id\":\"r-broken\",\"alias\":\"旧电脑\",\"host\":\"broken.example\",\"port\":3389,\"username\":\"u\",\"passwordProtected\":\"not-valid-cipher\",\"group\":\"测试\"}]}", new UTF8Encoding(false));
            bool launched = false;
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => { launched = true; return 1; }, _ => { });
            var res = Req(backend, "POST", "/api/records/r-broken/connect", "{}");
            Check(res.Status == 409 && Body(res).GetProperty("error").GetProperty("code").GetString() == "CREDENTIAL_UNAVAILABLE" && Body(res).GetProperty("error").GetProperty("message").GetString()!.Contains("重新输入密码"), "409 凭据不可用", res.Body);
            Check(!launched, "不得启动 mstsc");
        });

        Run("关机请求返回 ok 并标记 Shutdown", () =>
        {
            string dir = NewDir();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 1, _ => { });
            var res = Req(backend, "POST", "/api/shutdown", "{}");
            Check(res.Status == 200 && res.Shutdown && Body(res).GetProperty("ok").GetBoolean(), "shutdown");
        });

        Run("关于：项目链接固定且由本机打开器处理", () =>
        {
            string dir = NewDir();
            var opened = new List<string>();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 1, _ => { },
                externalOpener: url => opened.Add(url));
            Check(Req(backend, "POST", "/api/open-project", "{}", token: null).Status == 401, "未授权不能打开项目主页");
            var ok = Req(backend, "POST", "/api/open-project", "{}");
            Check(ok.Status == 200 && Body(ok).GetProperty("url").GetString() == Backend.ProjectUrl, "返回固定项目地址", ok.Body);
            Check(opened.Count == 1 && opened[0] == "https://github.com/ayukyo/remote-helper", "只打开固定项目地址", string.Join(",", opened));
            Check(Req(backend, "GET", "/api/open-project").Status == 405, "只接受 POST");
            var failing = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 1, _ => { },
                externalOpener: _ => throw new InvalidOperationException("no browser"));
            var failed = Req(failing, "POST", "/api/open-project", "{}");
            Check(failed.Status == 500 && Body(failed).GetProperty("error").GetProperty("code").GetString() == "OPEN_FAILED"
                && Body(failed).GetProperty("error").GetProperty("message").GetString()!.Contains(Backend.ProjectUrl), "打开失败返回可读错误", failed.Body);
        });

        Run("自动准备仅接受完整凭据与默认 RDP 端口，失败校验不落盘", () =>
        {
            string dir = NewDir();
            var fake = new ScriptedPreparer();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 1, _ => { },
                tcpProbe: (_, _, _) => Task.FromResult(false), preparer: fake);

            Check(Add(backend, "{\"host\":\"192.0.2.47\",\"username\":\"demo\",\"autoPrepare\":true}").Status == 400, "无密码不能开启自动准备");
            Check(Add(backend, "{\"host\":\"192.0.2.47\",\"username\":\"\",\"password\":\"pw\",\"autoPrepare\":true}").Status == 400, "无用户名不能开启自动准备");
            Check(Add(backend, "{\"host\":\"192.0.2.47\",\"username\":\"demo\",\"password\":\"pw\",\"port\":3390,\"autoPrepare\":true}").Status == 400, "非 3389 不能开启自动准备");
            Check(Add(backend, JsonSerializer.Serialize(new { host = "192.0.2.47", username = "demo", password = "line1\nline2", autoPrepare = true })).Status == 400, "含换行的密码不能开启自动准备");

            string secret = "Prepare-Native#47";
            var created = Add(backend, JsonSerializer.Serialize(new { alias = "Orin", host = "192.0.2.47", username = "demo", password = secret, autoPrepare = true }));
            Check(created.Status == 201 && Body(created).GetProperty("record").GetProperty("autoPrepare").GetBoolean() && !created.Body.Contains(secret), "有效记录保存自动准备选项");
            string id = Id(created);
            string recordPath = Path.Combine(dir, "records.json");
            string before = File.ReadAllText(recordPath);
            Check(Req(backend, "PUT", "/api/records/" + id, "{\"password\":\"\"}").Status == 400, "保留自动准备时不能清空密码");
            Check(Req(backend, "PUT", "/api/records/" + id, "{\"username\":\"\"}").Status == 400, "保留自动准备时不能清空用户名");
            Check(Req(backend, "PUT", "/api/records/" + id, "{\"port\":3390}").Status == 400, "保留自动准备时不能改端口");
            Check(File.ReadAllText(recordPath) == before, "被拒绝的更新不落盘");
            var plain = Req(backend, "PUT", "/api/records/" + id, "{\"password\":\"\",\"autoPrepare\":false}");
            Check(plain.Status == 200 && !Body(plain).GetProperty("record").GetProperty("autoPrepare").GetBoolean() && !Body(plain).GetProperty("record").GetProperty("hasPassword").GetBoolean(), "关闭自动准备后可清空密码变回普通连接");
            Check(fake.Calls == 0, "保存和编辑不会开始 SSH 准备");
        });

        Run("自动准备异步推进：去重、运行中锁定、成功才启动并计数，记录并固定 SSH 指纹", () =>
        {
            string dir = NewDir();
            var writes = new List<(string target, string user, string password)>();
            var launches = new List<string>();
            string secret = "Prepare-Native#48";
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var fake = new ScriptedPreparer();
            fake.Handler = async (request, progress, trust, _) =>
            {
                Check(request.Host == "192.0.2.47" && request.RdpPort == 3389 && request.Username == "demo" && request.Password == secret && request.PinnedHostKey is null, "首次准备收到完整的连接信息");
                Check(trust("first-fingerprint"), "首次记录 SSH 指纹");
                progress("configure", "正在启用远程桌面并保护连接…");
                started.TrySetResult(true);
                await release.Task.ConfigureAwait(false);
                return new PrepareOutcome("verify", "远程桌面配置完成", false, true, true, true, true);
            };
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (t, u, p) => writes.Add((t, u, p)), r => { launches.Add(r); return 123; }, _ => { },
                tcpProbe: (_, _, _) => Task.FromResult(false), preparer: fake);
            string id = Id(Add(backend, JsonSerializer.Serialize(new { alias = "Orin", host = "192.0.2.47", username = "demo", password = secret, autoPrepare = true })));
            string jobId = ConnectAuto(backend, id);
            Check(started.Task.Wait(5000), "后台已进入 SSH 准备");
            Check(fake.Calls == 1, "预检失败后只调用一次准备器");
            Check(ConnectAuto(backend, id) == jobId && fake.Calls == 1, "相同连接重复点击复用正在执行的任务");
            var running = Body(Req(backend, "GET", "/api/prepares/" + jobId)).GetProperty("job");
            Check(running.GetProperty("status").GetString() == "running" && running.GetProperty("stage").GetString() == "configure" && running.GetProperty("message").GetString()!.Contains("远程桌面"), "运行阶段可查询");
            string before = File.ReadAllText(Path.Combine(dir, "records.json"));
            var busyEdit = Req(backend, "PUT", "/api/records/" + id, "{\"alias\":\"改名\"}");
            var busyDelete = Req(backend, "DELETE", "/api/records/" + id);
            Check(busyEdit.Status == 400 && Body(busyEdit).GetProperty("error").GetProperty("message").GetString()!.Contains("正在准备远程桌面"), "准备中禁止修改", busyEdit.Body);
            Check(busyDelete.Status == 400 && File.ReadAllText(Path.Combine(dir, "records.json")) == before, "准备中禁止删除且不落盘", busyDelete.Body);
            Check(launches.Count == 0 && writes.Count == 0, "设备未就绪时不启动 RDP 或写本机凭据");
            Check(!File.ReadAllText(Path.Combine(dir, "records.json")).Contains(secret), "保存 SSH 指纹时仍不落盘明文密码");

            release.SetResult(true);
            var done = WaitForJob(backend, jobId);
            Check(done.GetProperty("status").GetString() == "succeeded" && done.GetProperty("changed").GetBoolean() && done.GetProperty("installed").GetBoolean() && !done.GetProperty("alreadyReady").GetBoolean(), "成功任务携带准备结果", done.GetRawText());
            var launch = done.GetProperty("launch");
            Check(launch.GetProperty("command").GetString() == "mstsc /v:192.0.2.47:3389" && launch.GetProperty("record").GetProperty("useCount").GetInt32() == 1, "准备后才启动并计数");
            Check(writes.Count == 1 && writes[0].target == "TERMSRV/192.0.2.47" && writes[0].user == "demo" && writes[0].password == secret && launches.SequenceEqual(new[] { "/v:192.0.2.47:3389" }), "成功路径只写一次本机凭据并启动一次");
            Check(!done.GetRawText().Contains(secret) && !File.ReadAllText(Path.Combine(dir, "records.json")).Contains(secret) && !File.ReadAllText(backend.LogPath).Contains(secret), "任务、连接库和日志均不泄露密码");
            Check(File.ReadAllText(Path.Combine(dir, "records.json")).Contains("first-fingerprint"), "SSH 指纹保存在连接库");

            fake.Handler = (request, _, trust, _) =>
            {
                Check(request.PinnedHostKey == "first-fingerprint" && !trust("changed-fingerprint"), "再次连接使用已保存指纹并拒绝变化");
                throw new ProvisionException("SSH_HOST_KEY_CHANGED", "设备的 SSH 主机指纹与本机记录的不一致，已停止准备。");
            };
            string second = ConnectAuto(backend, id);
            var changed = WaitForJob(backend, second);
            Check(changed.GetProperty("status").GetString() == "failed" && changed.GetProperty("error").GetProperty("code").GetString() == "SSH_HOST_KEY_CHANGED", "指纹变化任务失败", changed.GetRawText());
            Check(writes.Count == 1 && launches.Count == 1 && Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records")[0].GetProperty("useCount").GetInt32() == 1, "指纹变化时不启动、不计数");
        });

        Run("自动准备由准备器核验已有远端服务，无需改动仍启动并计数", () =>
        {
            string dir = NewDir();
            var writes = new List<string>();
            var launches = new List<string>();
            var probes = new List<(string host, int port)>();
            var fake = new ScriptedPreparer { Handler = (_, _, _, _) => Task.FromResult(new PrepareOutcome("verify", "远程桌面已就绪，无需修改设备", true, false, false, false, false)) };
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (t, _, _) => writes.Add(t), r => { launches.Add(r); return 1; }, _ => { },
                tcpProbe: (host, port, _) => { probes.Add((host, port)); return Task.FromResult(true); }, preparer: fake);
            string id = Id(Add(backend, "{\"host\":\"ready.example\",\"username\":\"u\",\"password\":\"pw\",\"autoPrepare\":true}"));
            var job = WaitForJob(backend, ConnectAuto(backend, id));
            Check(job.GetProperty("status").GetString() == "succeeded" && job.GetProperty("alreadyReady").GetBoolean() && !job.GetProperty("changed").GetBoolean(), "报告已有监听且未修改", job.GetRawText());
            Check(probes.Count == 0 && fake.Calls == 1, "端口开放不能单独代替远端能力核验，由准备器给出就绪结论");
            Check(launches.SequenceEqual(new[] { "/v:ready.example:3389" }) && writes.SequenceEqual(new[] { "TERMSRV/ready.example" }) && Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records")[0].GetProperty("useCount").GetInt32() == 1, "已有监听仍需要启动且启动成功才计数");
        });

        Run("自动准备启动远程桌面时不持有记录锁，界面状态查询无需等待启动回调", () =>
        {
            string dir = NewDir();
            var writes = new List<string>();
            var launches = new List<string>();
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            string jobId = "";
            bool queryFinishedDuringLaunch = false;
            int queryStatus = 0;
            var fake = new ScriptedPreparer();
            fake.Handler = async (_, _, _, _) =>
            {
                started.TrySetResult(true);
                await release.Task.ConfigureAwait(false);
                return new PrepareOutcome("verify", "远程桌面已就绪，无需修改设备", true, false, false, false, false);
            };
            Backend backend = null!;
            backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (t, _, _) => writes.Add(t), remote =>
            {
                // 真实宿主在启动回调里同步 Invoke 到界面线程；界面轮询需要能取得记录锁。
                Task<ApiResponse> query = Task.Run(() => Req(backend, "GET", "/api/prepares/" + jobId));
                queryFinishedDuringLaunch = query.Wait(3000);
                if (queryFinishedDuringLaunch) queryStatus = query.Result.Status;
                launches.Add(remote);
                return 77;
            }, _ => { }, tcpProbe: (_, _, _) => Task.FromResult(false), preparer: fake);
            string id = Id(Add(backend, "{\"host\":\"ready.example\",\"username\":\"u\",\"password\":\"pw\",\"autoPrepare\":true}"));
            jobId = ConnectAuto(backend, id);
            Check(started.Task.Wait(5000), "后台正在执行准备");
            release.SetResult(true);
            JsonElement done = WaitForJob(backend, jobId, 10000);
            Check(queryFinishedDuringLaunch && queryStatus == 200, "RDP 启动回调等待期间，界面仍能查询准备状态", "完成=" + queryFinishedDuringLaunch + " 状态=" + queryStatus);
            Check(done.GetProperty("status").GetString() == "succeeded" && done.GetProperty("launch").GetProperty("target").GetString() == "ready.example:3389", "状态查询完成后仍正确报告启动成功", done.GetRawText());
            Check(writes.SequenceEqual(new[] { "TERMSRV/ready.example" }) && launches.SequenceEqual(new[] { "/v:ready.example:3389" }), "成功路径只写凭据一次并启动一次");
        });

        Run("PTY 标记解析：忽略横幅与命令回显，跨数据块读取真实退出码", () =>
        {
            const string id = "c0ffee42";
            const string marker = "__RH_" + id + "__";
            var output = new StringBuilder();
            RemoteProvisioner.AppendShellOutput(output, "Welcome to Ubuntu 22.04.5 LTS\r\nLast login: Wed Dec 23 04:53:18 2026\r\n");
            RemoteProvisioner.AppendShellOutput(output, "demo@tegra-ubuntu:~$ stty -echo; rc=$?; printf '\\n__%s%s__:%s\\n' 'RH_' '" + id + "' \"$rc\"\r\n");
            RemoteProvisioner.AppendShellOutput(output, "\r\n");
            Check(!RemoteProvisioner.TryReadShellExitCode(output, marker).HasValue, "回显中的 marker 片段不形成结果");
            RemoteProvisioner.AppendShellOutput(output, "__RH_");
            RemoteProvisioner.AppendShellOutput(output, id);
            Check(!RemoteProvisioner.TryReadShellExitCode(output, marker).HasValue, "半个 marker 不提前返回");
            RemoteProvisioner.AppendShellOutput(output, "__:0");
            Check(!RemoteProvisioner.TryReadShellExitCode(output, marker).HasValue, "换行前不返回");
            RemoteProvisioner.AppendShellOutput(output, "\r\ndemo@tegra-ubuntu:~$ ");
            Check(RemoteProvisioner.TryReadShellExitCode(output, marker) == 0, "分块拼接后读取真实 0 退出码");

            var failure = new StringBuilder("__RH_" + id + "__:32\r\n");
            Check(RemoteProvisioner.TryReadShellExitCode(failure, marker) == 32, "传递远端非零退出码");
            Check(!RemoteProvisioner.TryReadShellExitCode(new StringBuilder("__RH_" + id + "__:999999999999\n"), marker).HasValue, "拒绝溢出退出码");
            Check(!RemoteProvisioner.TryReadShellExitCode(new StringBuilder("__RH_other__:0\r\n"), marker).HasValue, "不匹配其他命令的标记");
        });

        Run("Orin NX / Nano 无屏脚本只匹配原厂或受管 Xorg，并核对完整文件哈希", () =>
        {
            string xorg = HeadlessGnome42Scripts.NormalizeLf(HeadlessGnome42Scripts.XorgConfig) + "\n";
            string monitors = HeadlessGnome42Scripts.NormalizeLf(HeadlessGnome42Scripts.MonitorsConfig) + "\n";
            Check(Utf8Sha256(xorg) == HeadlessGnome42Scripts.ManagedXorgSha256, "受管 Xorg 哈希与生成内容一致");
            Check(Utf8Sha256(monitors) == HeadlessGnome42Scripts.ManagedMonitorsSha256, "受管 monitors 哈希与生成内容一致");
            Check(Utf8Sha256(xorg) != HeadlessGnome42Scripts.StockXorgSha256, "原厂与受管 Xorg 不混淆");

            string display = HeadlessGnome42Scripts.BuildConfigureDisplay(1000);
            string layout = HeadlessGnome42Scripts.BuildConfigureMonitors(1000);
            string detect = RemoteProvisioner.BuildDetectScript();
            Check(!display.Contains('@') && !layout.Contains('@') && !detect.Contains('@') && !display.Contains('\r') && !layout.Contains('\r'), "检测、root 基线和用户布局脚本无未替换占位符或 CRLF");
            Check(display.Contains(HeadlessGnome42Scripts.StockXorgSha256) && display.Contains(HeadlessGnome42Scripts.ManagedXorgSha256) && display.Contains("*) exit 72 ;;"), "root 脚本只接受已知原厂或受管 Xorg");
            Check(display.Contains("xorg.conf.orig") && display.Contains("monitors.xml.absent") && display.Contains("mktemp /etc/X11/.xorg.conf.rh.XXXXXX") && !display.Contains("<monitors version=\"2\">"), "root 脚本先留备份且不再写入用户可写目录");
            Check(layout.Contains("uid=\"$(id -u)\"") && layout.Contains("[ \"$uid\" = 1000 ]") && layout.Contains(HeadlessGnome42Scripts.ManagedMonitorsSha256) && layout.Contains("mv -f -- \"$tmp\" \"$monitors\"") && !layout.Contains("sudo") && !layout.Contains("systemctl"), "monitors 由桌面用户自行核验并安装");
            Check(detect.Contains("grep -qaE 'Jetson Orin (NX|Nano)' /sys/firmware/devicetree/base/model; then jetson=1") && detect.Contains("version%%.*") && detect.Contains("key == \"WaylandEnable\"") && detect.Contains("wayland == \"false\"") && detect.Contains("listmonitors") && detect.Contains("unlock_present") && !detect.Contains("keyring_password"), "无屏检测识别 NX / Nano 型号、版本、自动登录、显示与密钥环状态");
            Check(detect.Contains("GetConnectionUnixProcessID s org.freedesktop.secrets") && detect.IndexOf("GetConnectionUnixProcessID", StringComparison.Ordinal) < detect.IndexOf("get-property org.freedesktop.secrets", StringComparison.Ordinal) && detect.Contains("owner_pid=\"${owner#u }\"") && detect.Contains("case \"$owner_pid\" in"), "体检先无激活地确认 Secret Service 所有者，未就绪时不触发 D-Bus 启动");
        });

        Run("Orin 显示恢复：按内核连接器识别实体显示，只还原哈希确知的受管配置", () =>
        {
            string detect = RemoteProvisioner.BuildDetectScript();
            Check(detect.Contains("for status in /sys/class/drm/card*-*/status") && detect.Contains("*-Writeback-*) continue ;;") && detect.Contains("if [ \"$(cat \"$status\" 2>/dev/null)\" = \"connected\" ]; then raw_display=1; fi") && detect.Contains("echo \"DETECT physical_display=$physical_display\""), "检测使用内核 DRM 连接器状态，排除回写连接器并追加独立字段");
            Check(detect.Contains("raw_display=0") && detect.Contains("physical_display=$raw_display") && detect.Contains("if [ \"$raw_display\" = 1 ] && [ \"$xorg_state\" != \"managed\" ] && [ \"$monitors_xml\" != \"managed\" ]; then"), "保留原厂布局的物理连接基线，仅对非受管布局核实 RandR 状态");
            Check(detect.Contains("outputs=\"$(DISPLAY=:0 XAUTHORITY=\"$runtime/gdm/Xauthority\" timeout 5 xrandr --query 2>/dev/null)\"") && detect.Contains("if [ \"$query_rc\" = 0 ]; then") && detect.Contains("grep -Eq '^[^[:space:]].* connected( primary)?[[:space:]]'"), "成功的 RandR 查询消除热拔除残留；查询失败或受管布局仍保守保留内核状态");
            string restore = HeadlessGnome42Scripts.BuildRestoreDisplay(1000);
            Check(!restore.Contains('@') && !restore.Contains('\r') && restore.StartsWith("#!/bin/bash\n", StringComparison.Ordinal), "显示恢复脚本无未替换占位符或 CRLF");
            Check(restore.Contains("[ \"$(id -u)\" = 0 ] || exit 70") && restore.Contains("uid=1000") && restore.Contains("actual_uid") && restore.Contains("[ -d \"$home\" ] && [ ! -L \"$home\" ]"), "只由 root 为已核实的桌面用户恢复，拒绝链接主目录");
            Check(restore.Contains(HeadlessGnome42Scripts.StockXorgSha256) && restore.Contains(HeadlessGnome42Scripts.ManagedXorgSha256) && restore.Contains(HeadlessGnome42Scripts.ManagedMonitorsSha256) && restore.Contains("*) exit 72 ;;") && restore.Contains("*) mstate=other ;;"), "仅接受已知基线，未知 Xorg 或 monitors 不会覆盖");
            Check(restore.Contains("[ \"$xstate\" = managed ] || [ \"$mstate\" = managed ] || exit 76") && restore.Contains("hash_of()") && restore.Contains("hash_of \"$backup/xorg.conf.orig\"") && restore.Contains("mktemp /etc/X11/.xorg.conf.rh-restore.XXXXXX") && restore.Contains("mv -f -- \"$tmp\" \"$xorg\"") && restore.Contains("rm -f -- \"$monitors\""), "校验原厂备份后原子恢复 Xorg，并只删除哈希匹配的受管显示器布局");
            Check(!restore.Contains("systemctl") && !restore.Contains("gnome-rdp-keyring") && !restore.Contains("/etc/gnome-rdp") && !restore.Contains("keyring-password") && !restore.Contains("rm -rf"), "恢复显示不改动密钥环或重启会话，重启由已验证的执行顺序负责");
            bool badUid = false;
            try { HeadlessGnome42Scripts.BuildRestoreDisplay(0); } catch (ArgumentOutOfRangeException) { badUid = true; }
            Check(badUid, "恢复脚本拒绝非法 uid");
        });

        Run("Orin NX 与 Nano 共用受管分支，其他 Jetson 型号不误入", () =>
        {
            var model = new Regex("Jetson Orin (NX|Nano)", RegexOptions.CultureInvariant);
            Check(model.IsMatch("NVIDIA Jetson Orin NX 16GB") && model.IsMatch("NVIDIA Jetson Orin Nano Engineering Reference Developer Kit Super"), "匹配 NX 与实际 Nano 设备树型号");
            Check(!model.IsMatch("NVIDIA Jetson AGX Orin 64GB") && !model.IsMatch("NVIDIA Jetson AGX Thor T5000"), "不把 AGX Orin 或 Thor 当作受管无屏基线");
            var found = new Dictionary<string, string>
            {
                ["os_family"] = "ubuntu", ["os_version"] = "22.04", ["desktop"] = "gnome", ["desktop_checked"] = "1",
                ["installed"] = "1", ["grdctl"] = "1", ["tls_configured"] = "1", ["service_enabled"] = "1", ["service_active"] = "1", ["rdp_port"] = "1",
                ["jetson"] = "1", ["thor"] = "0", ["grd_major"] = "42", ["xorg_running"] = "1", ["xorg_state"] = "stock", ["monitors_xml"] = "absent",
                ["monitor_count"] = "0", ["keyring_locked"] = "1", ["unlock_present"] = "0",
            };
            ProvisionReport known = ProvisioningPlanner.Build(found, true);
            Check(known.CanPrepare && known.IsSelected("display") && known.IsSelected("keyring") && !known.IsSelected("install"), "检测确认后的 Nano 无屏、锁定状态进入受管显示与密钥环计划");
            found["xorg_state"] = "custom";
            ProvisionReport unknown = ProvisioningPlanner.Build(found, true);
            Check(!unknown.CanPrepare && !unknown.IsSelected("display") && !unknown.IsSelected("keyring"), "Nano 的未知显示基线仍被拒绝");
        });

        Run("Jetson AGX Thor 识别为常规 GNOME 路径，不触发 Orin 无屏改造", () =>
        {
            var orin = new Dictionary<string, string> { ["jetson"] = "1", ["thor"] = "0", ["grd_major"] = "42", ["xorg_running"] = "1" };
            Check(RemoteProvisioner.IsGnome42HeadlessCandidate(orin), "原 Orin NX / GNOME 42 / Xorg 条件保留");
            var thor = new Dictionary<string, string> { ["jetson"] = "1", ["thor"] = "1", ["grd_major"] = "42", ["xorg_running"] = "1" };
            Check(!RemoteProvisioner.IsGnome42HeadlessCandidate(thor), "即使版本标志异常，已识别为 Thor 也拒绝进入 Orin 专用分支");
            thor["grd_major"] = "46";
            thor["jetson"] = "0";
            Check(!RemoteProvisioner.IsGnome42HeadlessCandidate(thor), "Thor 的 GNOME 46 / Xorg 使用常规路径");

            string detect = RemoteProvisioner.BuildDetectScript();
            Check(detect.Contains("thor=0") && detect.Contains("grep -qaE 'Jetson( AGX)? Thor' /sys/firmware/devicetree/base/model; then thor=1; fi") && detect.Contains("thor=%s") && detect.Contains("\"$jetson\" \"$thor\" \"$grd_major\""), "检测脚本独立报告 Thor，不改变 Orin 标志或输出中凭据字段");
            Check(Regex.IsMatch("NVIDIA Jetson AGX Thor T5000 - AVerMedia D331", "Jetson( AGX)? Thor") && Regex.IsMatch("NVIDIA Jetson Thor", "Jetson( AGX)? Thor") && !Regex.IsMatch("NVIDIA Jetson Orin NX", "Jetson( AGX)? Thor") && !Regex.IsMatch("NVIDIA Jetson Orin Nano Engineering Reference Developer Kit Super", "Jetson( AGX)? Thor"), "Thor 型号匹配同时覆盖 T5000 设备树字符串且不误认 Orin NX / Nano");
        });

        Run("Orin NX / Nano 开机等待真实密钥环所有者并安全升级受管组件", () =>
        {
            string unit = HeadlessGnome42Scripts.BuildUnit(1000);
            string install = HeadlessGnome42Scripts.BuildInstallKeyring(1000);
            Check(!unit.Contains('@') && !install.Contains('@') && !install.Contains('\r') && !unit.Contains('\r'), "密钥环 unit 与安装脚本无未替换占位符或 CRLF");
            Check(unit.Contains("User=1000") && unit.Contains("XDG_RUNTIME_DIR=/run/user/1000") && unit.Contains("LoadCredential=keyring-password:/etc/gnome-rdp/keyring-password") && unit.Contains("WantedBy=graphical.target"), "unit 以桌面用户运行且仅 systemd 注入根密钥");
            Check(install.IndexOf("IFS= read -r -s keyring_password", StringComparison.Ordinal) < install.IndexOf("[ -n \"$keyring_password\" ]", StringComparison.Ordinal) && install.Contains("unset keyring_password") && !install.Contains("set -x") && !install.Contains("sys.argv"), "密码在终端关闭回显后读入并在退出时清除");
            Check(install.Contains("cmp -s \"$tmp/helper\" \"$helper\"") && install.Contains("cmp -s \"$tmp/unit\" \"$unit\"") && install.Contains("\"$(stat -c '%u:%a' \"$secret_dir\")\" = \"0:700\"") && install.Contains("\"$(stat -c '%u:%a' \"$secret\")\" = \"0:600\"") && install.Contains("else\n  exit 61"), "部分或未知密钥环组件拒绝覆盖");
            Check(install.Contains("rollback_fresh") && install.Contains("if [ \"$fresh\" = 1 ]; then rollback_fresh; fi") && install.Contains("systemctl enable gnome-rdp-keyring-unlock.service") && install.Contains("systemctl daemon-reload"), "首次安装失败可回滚且恢复组件可开机启动");
            Check(install.Contains("LegacyKeyring") == false && install.Contains("a2bde9c28e0f746d914818ec4ab810e19be3e983e6dd06391df5568f25fff4ab") && install.Contains("1d8d7688a53125f22e63c8d830f3aed7e76a426c9160911b61e406ff7ed0bb0e") && install.Contains("cp -p -- \"$helper\" \"$tmp/previous-helper\"") && install.Contains("rollback_upgrade"), "升级仅匹配上一版已知指纹，保留根密钥并在失败时恢复旧组件");
            Check(!install.Contains("keyring-password\"/") && install.Contains("\"$(stat -c '%u:%g:%a' \"$unit\")\" = \"0:0:644\"") && install.Contains("\"$(stat -c '%u:%g:%a' \"$helper\")\" = \"0:0:755\""), "升级前校验受管文件非链接、所有者和权限，不读取或重写已有密钥");
            Check(HeadlessGnome42Scripts.KeyringHelper.Contains("os.environ[\"CREDENTIALS_DIRECTORY\"]") && HeadlessGnome42Scripts.KeyringHelper.Contains("SO_PEERCRED") && !HeadlessGnome42Scripts.KeyringHelper.Contains("sys.argv"), "helper 从临时凭据目录读取密码并核对密钥环服务身份");
            string helper = HeadlessGnome42Scripts.KeyringHelper;
            int loop = helper.IndexOf("while True:", StringComparison.Ordinal);
            Check(helper.Contains("GetConnectionUnixProcessID") && helper.Contains("service_pid = service_owner()") && helper.IndexOf("if service_pid is not None and unlocked()", loop, StringComparison.Ordinal) > loop && !helper.Contains("busctl + [\"status\""), "先以不激活服务的方式确认 D-Bus 所有者，再查询或解锁密钥环");
            Check(helper.Contains("if pid == service_pid:") && helper.Contains("if accepted and unlocked():") && helper.Contains("time.monotonic() + 90"), "只有控制套接字对端与真实服务所有者一致才发送密码并确认解锁");
            Check(unit.Contains("TimeoutStartSec=120s"), "启动超时覆盖等待登录会话、解锁及刷新远程桌面");
            bool badUid = false;
            try { HeadlessGnome42Scripts.BuildInstallKeyring(-1); } catch (ArgumentOutOfRangeException) { badUid = true; }
            Check(badUid, "非法 uid 被生成器拒绝");
        });

        Run("自动准备失败保留记录并给出原因，不启动不计数，可以重试", () =>
        {
            string dir = NewDir();
            var writes = new List<string>();
            var launches = new List<string>();
            string secret = "Prepare-Native#49";
            var fake = new ScriptedPreparer();
            fake.Handler = (_, progress, _, _) =>
            {
                progress("install", "正在安装 GNOME 远程桌面，可能需要几分钟…");
                throw new ProvisionException("SUDO_DENIED", "无法取得设备的 sudo 权限。请检查该用户的 sudo 权限和已保存密码。");
            };
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (t, _, _) => writes.Add(t), r => { launches.Add(r); return 1; }, _ => { },
                tcpProbe: (_, _, _) => Task.FromResult(false), preparer: fake);
            string id = Id(Add(backend, JsonSerializer.Serialize(new { host = "deny.example", username = "demo", password = secret, autoPrepare = true })));
            var failed = WaitForJob(backend, ConnectAuto(backend, id));
            var error = failed.GetProperty("error");
            Check(failed.GetProperty("status").GetString() == "failed" && error.GetProperty("code").GetString() == "SUDO_DENIED" && error.GetProperty("message").GetString()!.Contains("sudo 权限") && failed.GetProperty("stage").GetString() == "install", "失败携带阶段、原因和处理建议", failed.GetRawText());
            var records = Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records");
            Check(records.GetArrayLength() == 1 && records[0].GetProperty("autoPrepare").GetBoolean() && records[0].GetProperty("hasPassword").GetBoolean() && records[0].GetProperty("useCount").GetInt32() == 0, "失败保留记录和自动准备设置，不计数");
            Check(writes.Count == 0 && launches.Count == 0 && !failed.GetRawText().Contains(secret) && !File.ReadAllText(Path.Combine(dir, "records.json")).Contains(secret), "失败不启动、不写本机凭据、不泄露密码");

            fake.Handler = (_, _, _, _) => Task.FromResult(new PrepareOutcome("verify", "远程桌面已就绪", false, false, true, true, true));
            var retried = WaitForJob(backend, ConnectAuto(backend, id));
            Check(retried.GetProperty("status").GetString() == "succeeded" && launches.SequenceEqual(new[] { "/v:deny.example:3389" }) && writes.Count == 1, "失败后可重试成功");
        });

        Run("设备准备成功后桌面启动失败报告 LAUNCH_FAILED，重试不重复准备", () =>
        {
            string dir = NewDir();
            bool failLaunch = true;
            bool listening = false;
            var cleaned = new List<string>();
            var fake = new ScriptedPreparer { Handler = (_, _, _, _) => Task.FromResult(listening
                ? new PrepareOutcome("verify", "远程桌面已就绪，无需修改设备", true, false, false, false, false)
                : new PrepareOutcome("verify", "远程桌面已就绪", false, true, true, true, true)) };
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => { if (failLaunch) throw new FileNotFoundException("找不到 Windows 远程桌面程序 mstsc.exe。"); return 1; }, cleaned.Add,
                tcpProbe: (_, _, _) => Task.FromResult(listening), preparer: fake);
            string id = Id(Add(backend, "{\"host\":\"launch.example\",\"username\":\"u\",\"password\":\"pw\",\"autoPrepare\":true}"));
            var failed = WaitForJob(backend, ConnectAuto(backend, id));
            Check(failed.GetProperty("status").GetString() == "failed" && failed.GetProperty("error").GetProperty("code").GetString() == "LAUNCH_FAILED" && failed.GetProperty("stage").GetString() == "launch" && failed.GetProperty("error").GetProperty("message").GetString()!.Contains("mstsc.exe"), "桌面启动失败单独报告原因", failed.GetRawText());
            Check(cleaned.SequenceEqual(new[] { "TERMSRV/launch.example" }) && Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records")[0].GetProperty("useCount").GetInt32() == 0, "启动失败清理本次凭据且不计数");
            failLaunch = false;
            listening = true;
            var retried = WaitForJob(backend, ConnectAuto(backend, id));
            Check(retried.GetProperty("status").GetString() == "succeeded" && retried.GetProperty("alreadyReady").GetBoolean() && fake.Calls == 2 && Body(Req(backend, "GET", "/api/bootstrap")).GetProperty("records")[0].GetProperty("useCount").GetInt32() == 1, "重试核验远端已就绪后只启动桌面，不产生修改");
        });

        Run("真实 Windows 凭据写入/读取/删除（临时目标，不触碰 TERMSRV）", () =>
        {
            string target = "RemoteHelper.SelfTest." + Guid.NewGuid().ToString("N");
            try
            {
                NativeCred.WriteGeneric(target, "self-test-user", "自测口令-123");
                string secret = NativeCred.ReadGeneric(target, out string user);
                Check(user == "self-test-user" && secret == "自测口令-123", "CredWrite/CredRead 往返");
                NativeCred.DeleteGeneric(target);
                bool gone = false;
                try { NativeCred.ReadGeneric(target, out _); } catch (Win32Exception) { gone = true; }
                Check(gone, "CredDelete 后读取不到");
            }
            finally
            {
                try { NativeCred.DeleteGeneric(target); } catch { }
            }
        });

        AdbVncTests.RunAll(Run);
        RfbFramebufferTests.RunAll(Run);
        DeviceActionTests.RunAll(Run);
        UsbDiscoveryTests.RunAll(Run);
        ProvisioningTests.RunAll(Run);
        UpdaterTests.RunAll(Run);
        SshWorkspaceTests.RunAll(Run);
        SshKeyTests.RunAll(Run);
        JumpHostTests.RunAll(Run);
        SshForwardTests.RunAll(Run);
        PortableConfigTests.RunAll(Run);
        CredentialBackupTests.RunAll(Run);
        RdpDisplayTests.RunAll(Run);
        DeviceInfoTests.RunAll(Run);
        RdpWakeTests.RunAll(Run);
        RemoteScriptTests.RunAll(Run);
        DiagnosticsTests.RunAll(Run);
        LiveDiagnosticsTests.RunAll(Run);
        LiveDeviceInfoTests.RunAll(Run);
        AdbWifiTests.RunAll(Run);
        OrinWifiTests.RunAll(Run);

        Console.WriteLine();
        Console.WriteLine("Native backend: " + _passed + " passed, " + _failed + " failed");
        return _failed == 0 ? 0 : 1;
    }
}

internal sealed class ScriptedPreparer : IRemotePreparer
{
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);
    public Func<PrepareRequest, Action<string, string>, Func<string, bool>, CancellationToken, Task<PrepareOutcome>> Handler { get; set; } =
        (_, _, _, _) => Task.FromException<PrepareOutcome>(new InvalidOperationException("测试未设置准备器行为"));

    public Task<PrepareOutcome> PrepareAsync(PrepareRequest request, Action<string, string> progress, Func<string, bool> trustHostKey, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        return Handler(request, progress, trustHostKey, cancellationToken);
    }
}
