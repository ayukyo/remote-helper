using System.Text.Json;
using System.Text.RegularExpressions;
using RemoteHelper;

internal static class ProvisioningTests
{
    private const string Token = "provisioning-test-token";

    private static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception("断言失败：" + name);
    }

    private static Dictionary<string, string> Baseline(string version = "24.04")
        => new(StringComparer.Ordinal)
        {
            ["os_family"] = "ubuntu",
            ["os_version"] = version,
            ["desktop"] = "gnome",
            ["desktop_checked"] = "1",
            ["installed"] = "1",
            ["grdctl"] = "1",
            ["tls_configured"] = "1",
            ["service_enabled"] = "1",
            ["service_active"] = "1",
            ["rdp_port"] = "1",
        };

    private static ProvisionReport Build(Dictionary<string, string> found, bool? port = true)
        => ProvisioningPlanner.Build(found, port, found.GetValueOrDefault("desktop_checked") == "1");

    private static string Selected(ProvisionReport report)
        => string.Join(",", report.Actions.Where(a => a.Selected).Select(a => a.Id));

    private static void CheckPlan(ProvisionReport report, bool canPrepare, string selected, bool remoteReady, bool ready, string name)
    {
        Check(report.CanPrepare == canPrepare, name + "：准备门槛");
        Check(Selected(report) == selected, name + "：精确动作集");
        Check(report.RemoteReady == remoteReady, name + "：远端就绪");
        Check(report.Ready == ready, name + "：登录前就绪");
    }

    public static void RunAll(Action<string, Action> run)
    {
        run("能力体检：未支持系统仍返回固定十项能力与六个跳过动作", () =>
        {
            const string detail = "无法识别设备当前的桌面环境，未修改设备。";
            ProvisionReport report = RemoteProvisioner.UnsupportedReport(detail);
            Check(!report.Supported && !report.RemoteReady && !report.Ready && !report.CanPrepare, "未支持系统不能准备或连接就绪");
            Check(report.Profile == "unsupported" && report.PortReachable is null, "未支持报告不带可连接结论");
            Check(report.Summary == detail && report.Warnings.SequenceEqual(new[] { detail }), "保留明确原因，不以通用文案替换");
            Check(report.Capabilities.Count == 10 && report.Actions.Count == 6, "固定结构与桌面界面契约一致");
            Check(report.Capabilities.All(c => c.Status != "ok" && (c.Id == "system" ? c.Value == "unsupported" : c.Value.Length == 0) && c.Detail.Length > 0), "不把未知能力显示为正常");
            Check(report.Actions.All(a => !a.Selected && a.RequiresSudo == ProvisioningPolicy.Instance.Actions.Single(p => p.Id == a.Id).RequiresSudo), "全部动作跳过且元数据一致");
        });

        run("能力策略：内嵌 JSON 固定 RDP 3389、读取边界与六个动作元数据", () =>
        {
            ProvisioningPolicy policy = ProvisioningPolicy.Instance;
            Check(policy.SchemaVersion == 1 && policy.RdpPort == 3389, "策略版本与唯一受支持的 RDP 端口");
            Check(policy.Probe.ReadOnly && !policy.Probe.ChangesDesktop && policy.Probe.MayCreateTemporaryScript, "探测不修改桌面，仅允许临时脚本");
            Check(policy.Profiles.Any(p => p.Id == "ubuntu-gnome-rdp" && p.OsFamilies.SequenceEqual(new[] { "ubuntu" }) && p.OsVersions.SequenceEqual(new[] { "22.04", "24.04" }) && p.Desktop == "gnome"), "支持基线为 Ubuntu 22.04/24.04 GNOME");
            string[] ids = policy.Actions.Select(a => a.Id).ToArray();
            Check(ids.SequenceEqual(new[] { "install", "keyring", "display", "configure", "credentials", "start" }), "动作标识与执行器/界面固定集合一致");
            Check(policy.Actions.Where(a => a.RequiresSudo).Select(a => a.Id).SequenceEqual(new[] { "install", "keyring", "display" }), "仅安装、密钥环与显示需要 sudo");
            Check(policy.Actions.All(a => !string.IsNullOrWhiteSpace(a.Title) && !string.IsNullOrWhiteSpace(a.Description) && a.Description != a.Title && !string.IsNullOrWhiteSpace(a.Risk)), "每个动作有独立的名称、说明与风险分类");

            string detect = RemoteProvisioner.BuildDetectScript();
            Check(!Regex.IsMatch(detect, @"(?m)^\s*(sudo|apt-get|apt|systemctl\s+(restart|start|enable)|grdctl\s+set|gsettings\s+set|sed\s+-i)\b"), "设备探测脚本不含安装、写配置、改桌面或重启命令");
            Check(!detect.Contains("pkill") && !detect.Contains("killall") && !detect.Contains("chmod") && !detect.Contains("chown") && !detect.Contains("tee "), "探测脚本不终止进程、不改权限或写配置");
        });

        run("能力体检：Ubuntu 24.04 已就绪，仅 TCP 3389 成功才判定登录前就绪", () =>
        {
            var found = Baseline();
            ProvisionReport unknown = Build(found, null);
            CheckPlan(unknown, false, "", true, false, "未探测 TCP");
            Check(unknown.Capabilities.Count == 10 && unknown.Capabilities.All(c => c.Status == "ok"), "完整十项能力全部通过");
            Check(!unknown.Summary.Contains("3389 端口可达", StringComparison.Ordinal), "未探测时摘要不得声称端口可达");

            ProvisionReport blocked = Build(found, false);
            CheckPlan(blocked, false, "", true, false, "远端正常但本机不通");
            Check(blocked.Warnings.Any(w => w.Contains("本机无法连接 3389", StringComparison.Ordinal) && w.Contains("RDP 握手", StringComparison.Ordinal)), "区分本机 TCP 阻塞与远端配置");
            Check(blocked.PortReachable == false, "保留 TCP 探测结果供 UI 区分网络");

            ProvisionReport ready = Build(found, true);
            CheckPlan(ready, false, "", true, true, "远端与本机探测通过");
            Check(ready.Profile == "ubuntu-gnome-rdp" && ready.PortReachable == true && ready.Warnings.Count == 0, "就绪报告不含动作或警告");
            Check(Build(found, true).Capabilities.All(c => c.Value != "password" && c.Detail.Length > 0), "能力值仅状态，不含凭据");
        });

        run("能力体检：仅执行缺失动作，不安装已有软件、不重启已就绪服务", () =>
        {
            var found = Baseline("22.04");
            ProvisionReport ready = Build(found);
            CheckPlan(ready, false, "", true, true, "Ubuntu 22.04 全就绪");

            found["installed"] = "0"; found["grdctl"] = "0";
            ProvisionReport installMissing = Build(found, false);
            CheckPlan(installMissing, true, "install,configure,credentials,start", false, false, "缺少软件包");
            Check(installMissing.Capabilities.Single(c => c.Id == "package").Status == "missing" && installMissing.Capabilities.Single(c => c.Id == "control-tool").Status == "missing", "包与 grdctl 缺失单独报告");

            found = Baseline(); found["installed"] = "0"; found["grdctl"] = "1";
            CheckPlan(Build(found), true, "install,configure,credentials,start", false, false, "只有软件包缺失");

            found = Baseline(); found["tls_configured"] = "0"; found["service_active"] = "0"; found["rdp_port"] = "0";
            ProvisionReport configureOnly = Build(found, true);
            CheckPlan(configureOnly, true, "configure,credentials,start", false, false, "仅配置、凭据与服务");
            Check(!configureOnly.IsSelected("install") && !configureOnly.IsSelected("keyring") && !configureOnly.IsSelected("display"), "默认路径不选安装、密钥环或显示");
            Check(configureOnly.Actions.Single(a => a.Id == "configure").Reason.Contains("有未满足的能力"), "跳过原因来自实际能力");
        });

        run("能力体检：不支持的 OS、桌面或未知桌面不生成任何动作", () =>
        {
            foreach (string version in new[] { "20.04", "26.04", "" })
            {
                var found = Baseline(version);
                ProvisionReport report = Build(found);
                CheckPlan(report, false, "", false, false, "不支持版本 " + version);
                Check(!report.Supported && report.Capabilities.Single(c => c.Id == "system").Status == "blocked" && report.Actions.Count == 6, "不支持版本阻断且有完整六动作说明");
            }
            var otherDesktop = Baseline(); otherDesktop["desktop"] = "kde";
            CheckPlan(Build(otherDesktop), false, "", false, false, "不支持桌面");
            var unknownDesktop = Baseline(); unknownDesktop["desktop_checked"] = "0"; unknownDesktop["desktop_detail"] = "未检测";
            ProvisionReport noDesktop = Build(unknownDesktop);
            CheckPlan(noDesktop, false, "", false, false, "桌面未确认");
            Check(!noDesktop.Supported && noDesktop.Capabilities.Single(c => c.Id == "desktop").Status == "blocked", "桌面检查失败为阻断，不误当成可用");
            Check(Build(Baseline()).Actions.All(a => a.Id != "unknown"), "报告动作集合固定");
        });

        run("能力体检：未读取的远程能力与已装包但缺 grdctl 均阻止准备", () =>
        {
            foreach (string key in new[] { "installed", "grdctl", "tls_configured", "service_enabled", "service_active", "rdp_port" })
            {
                var found = Baseline(); found.Remove(key);
                ProvisionReport report = Build(found, true);
                CheckPlan(report, false, "", false, false, "未知 " + key);
                Check(report.Capabilities.Any(c => c.Status == "unknown"), "未知能力显式标记 " + key);
                Check(report.Warnings.Any(w => w.Contains("无法读取", StringComparison.Ordinal)), "未知能力有警告 " + key);
            }
            var broken = Baseline(); broken["grdctl"] = "0";
            ProvisionReport toolMissing = Build(broken, false);
            CheckPlan(toolMissing, false, "", false, false, "已装包但缺少 grdctl");
            Check(toolMissing.Capabilities.Single(c => c.Id == "control-tool").Status == "missing" && toolMissing.Warnings.Any(w => w.Contains("不会重装", StringComparison.Ordinal)), "缺失工具不能靠重装/重启掩盖");
            var inconsistent = Baseline(); inconsistent["installed"] = "0"; inconsistent["grdctl"] = "0"; inconsistent["tls_configured"] = "unknown";
            CheckPlan(Build(inconsistent), false, "", false, false, "缺失与未知并存");
        });

        run("能力体检：Orin GNOME 42 无屏只选择虚拟显示，未知基线不执行", () =>
        {
            Dictionary<string, string> Orin(Dictionary<string, string>? changes = null)
            {
                var found = Baseline();
                found["jetson"] = "1"; found["thor"] = "0"; found["grd_major"] = "42"; found["xorg_running"] = "1"; found["uid"] = "1000";
                found["gdm_ready"] = "1"; found["monitor_count"] = "0"; found["xorg_state"] = "stock"; found["monitors_xml"] = "absent";
                found["keyring_locked"] = "0"; found["unlock_present"] = "1";
                if (changes is not null) foreach (var pair in changes) found[pair.Key] = pair.Value;
                return found;
            }

            ProvisionReport headless = Build(Orin());
            CheckPlan(headless, true, "display,configure,credentials,start", false, false, "受管无屏基线");
            Check(headless.Capabilities.Single(c => c.Id == "display").Status == "missing" && headless.Capabilities.Single(c => c.Id == "keyring").Status == "ok", "无屏缺显示但密钥环正常");
            Check(headless.Actions.Single(a => a.Id == "display").Reason.Contains("无显示输出"), "只安排虚拟显示，不安排密钥环或安装");

            foreach (var (key, value) in new[] { ("xorg_state", "custom"), ("xorg_state", ""), ("monitors_xml", "custom"), ("monitors_xml", "") })
            {
                ProvisionReport report = Build(Orin(new() { [key] = value }));
                CheckPlan(report, false, "", false, false, "未知显示基线 " + key);
                Check(report.Capabilities.Single(c => c.Id == "display").Status == "blocked" && report.Warnings.Any(w => w.Contains("显示配置不在已知基线", StringComparison.Ordinal)), "未知基线不覆盖 Xorg/monitors.xml");
            }

            var unknownCount = Orin(); unknownCount.Remove("monitor_count");
            ProvisionReport countUnknown = Build(unknownCount);
            CheckPlan(countUnknown, false, "", false, false, "xrandr 不可读");
            Check(countUnknown.Capabilities.Single(c => c.Id == "display").Status == "unknown" && countUnknown.Actions.All(a => !a.Selected), "未知显示数不选任何动作");

            ProvisionReport physical = Build(Orin(new() { ["monitor_count"] = "1", ["xorg_state"] = "", ["monitors_xml"] = "" }));
            CheckPlan(physical, false, "", true, true, "Orin 有可用显示且密钥环正常");
            Check(physical.Capabilities.Single(c => c.Id == "display").Status == "ok", "有显示不触发虚拟显示");

            var managed = Orin(new() { ["xorg_state"] = "managed", ["monitors_xml"] = "managed" });
            CheckPlan(Build(managed), true, "display,configure,credentials,start", false, false, "受管 baseline 仍可幂等配置");
        });

        run("能力体检：物理显示器接入时恢复受管显示基线，不把虚拟输出当成唯一显示器", () =>
        {
            Dictionary<string, string> Display(string physical, string xorg, string monitors, string count)
            {
                var found = Baseline("22.04");
                found["jetson"] = "1"; found["thor"] = "0"; found["grd_major"] = "42"; found["xorg_running"] = "1"; found["uid"] = "1000";
                found["gdm_ready"] = "1"; found["keyring_locked"] = "0"; found["unlock_present"] = "1";
                found["physical_display"] = physical; found["xorg_state"] = xorg; found["monitors_xml"] = monitors; found["monitor_count"] = count;
                return found;
            }

            // 无屏准备留下的虚拟输出仍在工作时，内核依旧能报告已接入的 HDMI 连接器。
            // 此时 xrandr 的 1 是已知虚拟显示器，不能据此跳过恢复。
            ProvisionReport restore = Build(Display("1", "managed", "managed", "1"));
            CheckPlan(restore, true, "display,configure,credentials,start", false, false, "实体显示器 + 受管虚拟基线");
            CapabilityStatus restoreCap = restore.Capabilities.Single(c => c.Id == "display");
            Check(restoreCap.Status == "missing" && restoreCap.Detail.Contains("物理显示器接入", StringComparison.Ordinal), "实体接入的受管基线需要还原");
            Check(restore.Actions.Single(a => a.Id == "display").Reason.Contains("原厂显示配置", StringComparison.Ordinal), "显示动作明确说明回退原厂");
            Check(!restore.CanPrepare || restore.IsSelected("display") && !restore.IsSelected("keyring"), "只恢复显示，不重复安装缺失组件");

            ProvisionReport virtualOnly = Build(Display("0", "managed", "managed", "1"));
            CheckPlan(virtualOnly, false, "", true, true, "确实无实体显示器时沿用虚拟输出");
            Check(virtualOnly.Capabilities.Single(c => c.Id == "display").Status == "ok", "无实体接入时虚拟输出仍可用");

            ProvisionReport stock = Build(Display("1", "stock", "absent", "1"));
            CheckPlan(stock, false, "", true, true, "原厂基线 + 物理显示器");
            Check(stock.Capabilities.Single(c => c.Id == "display").Status == "ok" && stock.Capabilities.Single(c => c.Id == "display").Value == "1", "原厂基线保留真实输出数");

            ProvisionReport stale = Build(Display("1", "stock", "managed", "1"));
            CheckPlan(stale, true, "display,configure,credentials,start", false, false, "仅残留受管显示布局");
            ProvisionReport staleRoot = Build(Display("1", "managed", "absent", "1"));
            CheckPlan(staleRoot, true, "display,configure,credentials,start", false, false, "仅残留受管 Xorg");

            // 实体线在线但未得到 Xorg 输出时不允许用虚拟配置覆盖实体输出。
            ProvisionReport noOutput = Build(Display("1", "stock", "absent", "0"));
            CheckPlan(noOutput, false, "", false, false, "实体连接但未显示");
            Check(noOutput.Capabilities.Single(c => c.Id == "display").Status == "blocked" && noOutput.Warnings.Any(w => w.Contains("物理显示器", StringComparison.Ordinal)), "未显示的实体输出不启用强制虚拟配置");

            ProvisionReport custom = Build(Display("1", "other", "managed", "1"));
            CheckPlan(custom, false, "", false, false, "未知 Xorg 不恢复");
            Check(custom.Capabilities.Single(c => c.Id == "display").Status == "blocked" && custom.Warnings.Any(w => w.Contains("不会覆盖", StringComparison.Ordinal)), "未知配置保持阻断");
            ProvisionReport customLayout = Build(Display("1", "managed", "other", "1"));
            CheckPlan(customLayout, false, "", false, false, "未知 monitors 不恢复");
            ProvisionReport unknownLinear = Build(Display("unknown", "managed", "managed", "1"));
            CheckPlan(unknownLinear, false, "", true, true, "旧检测缺失实体信息时不禁用虚拟输出");
        });

        run("能力体检：Orin GNOME 42 密钥环仅在缺失时动作，未知锁定状态不绕过", () =>
        {
            Dictionary<string, string> Orin(params (string key, string? value)[] changes)
            {
                var found = Baseline();
                found["jetson"] = "1"; found["thor"] = "0"; found["grd_major"] = "42"; found["xorg_running"] = "1"; found["uid"] = "1000";
                found["gdm_ready"] = "1"; found["monitor_count"] = "1"; found["keyring_locked"] = "0"; found["unlock_present"] = "1";
                foreach (var (key, value) in changes) { if (value is null) found.Remove(key); else found[key] = value; }
                return found;
            }
            ProvisionReport ready = Build(Orin());
            CheckPlan(ready, false, "", true, true, "Orin 显示与密钥环就绪");
            Check(ready.Capabilities.Single(c => c.Id == "display").Value == "1" && ready.Capabilities.Single(c => c.Id == "keyring").Value == "0", "显示数量与解锁状态可见");

            ProvisionReport locked = Build(Orin(("keyring_locked", "1")));
            CheckPlan(locked, true, "keyring,configure,credentials,start", false, false, "密钥环锁定");
            Check(locked.Capabilities.Single(c => c.Id == "keyring").Status == "missing", "锁定视为需恢复");
            ProvisionReport componentMissing = Build(Orin(("unlock_present", "0")));
            CheckPlan(componentMissing, true, "keyring,configure,credentials,start", false, false, "开机解锁组件缺失");
            ProvisionReport bothMissing = Build(Orin(("keyring_locked", "1"), ("unlock_present", "0")));
            CheckPlan(bothMissing, true, "keyring,configure,credentials,start", false, false, "锁定且组件缺失只选一次密钥环");
            ProvisionReport combined = Build(Orin(("monitor_count", "0"), ("keyring_locked", "1"), ("unlock_present", "0"), ("xorg_state", "stock"), ("monitors_xml", "absent")));
            CheckPlan(combined, true, "keyring,display,configure,credentials,start", false, false, "显示和密钥环可组合");

            foreach (var (key, value) in new[] { ("keyring_locked", (string?)null), ("keyring_locked", ""), ("keyring_locked", "unknown") })
            {
                ProvisionReport report = Build(Orin((key, value)));
                CheckPlan(report, false, "", false, false, "未知密钥环状态 " + (value ?? "缺失"));
                Check(report.Capabilities.Single(c => c.Id == "keyring").Status == "unknown" && report.Warnings.Any(w => w.Contains("密钥环状态", StringComparison.Ordinal)), "未知密钥环状态提示且不选动作");
            }
        });

        run("能力体检：Thor 不进入 Orin 的显示/密钥环特殊分支", () =>
        {
            var found = Baseline();
            found["jetson"] = "1"; found["thor"] = "1"; found["grd_major"] = "42"; found["xorg_running"] = "1";
            found["keyring_locked"] = ""; found["monitor_count"] = "0"; found["xorg_state"] = "custom"; found["monitors_xml"] = "custom";
            ProvisionReport report = Build(found);
            CheckPlan(report, false, "", true, true, "Thor 常规路径");
            Check(report.Capabilities.Single(c => c.Id == "display").Status == "ok" && report.Capabilities.Single(c => c.Id == "keyring").Status == "ok" && report.Warnings.Count == 0, "Thor 不因 GNOME42/Xorg 标志被判阻断");
            found["thor"] = "0";
            ProvisionReport orin = Build(found);
            Check(!orin.CanPrepare && !orin.RemoteReady && Selected(orin) == "", "相同状态若确认为 Orin 则被保护性阻断");
        });

        RunInspectApiTests(run);
    }

    private sealed class RecordingInspector : IRemotePreparer, IRemotePreparerInspector
    {
        public int InspectCalls;
        public PrepareRequest? LastRequest;
        public Func<PrepareRequest, Func<string, bool>, CancellationToken, ProvisionReport> Handler =
            (request, trust, _) => Build(Baseline(), true);

        public Task<PrepareOutcome> PrepareAsync(PrepareRequest request, Action<string, string> progress, Func<string, bool> trustHostKey, CancellationToken cancellationToken)
            => throw new InvalidOperationException("体检不得调用准备器");

        public Task<ProvisionReport> InspectAsync(PrepareRequest request, Func<string, bool> trustHostKey, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref InspectCalls);
            LastRequest = request;
            return Task.Run(() => Handler(request, trustHostKey, cancellationToken));
        }
    }

    private static void RunInspectApiTests(Action<string, Action> run)
    {
        static ApiResponse Req(Backend backend, string method, string path, string? body = null, string? token = Token, string? host = Backend.ApiHost, string? origin = null)
            => backend.Handle(method, path, host, origin, token, body);
        static string NewDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "remote-helper-provisioning-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }
        static JsonElement Body(ApiResponse response) => JsonDocument.Parse(response.Body).RootElement;
        static string ErrorCode(ApiResponse response) => Body(response).GetProperty("error").GetProperty("code").GetString() ?? "";
        static string Add(Backend backend, object value)
        {
            ApiResponse response = Req(backend, "POST", "/api/records", JsonSerializer.Serialize(value));
            Check(response.Status == 201, "创建测试连接");
            return Body(response).GetProperty("record").GetProperty("id").GetString() ?? "";
        }
        static (Backend backend, RecordingInspector inspector, string dir, List<string> writes, List<string> launches) Create()
        {
            string dir = NewDir();
            var inspector = new RecordingInspector();
            var writes = new List<string>();
            var launches = new List<string>();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"),
                (_, _, _) => writes.Add("write"), _ => { launches.Add("launch"); return 1; }, _ => writes.Add("cleanup"),
                tcpProbe: (_, _, _) => Task.FromResult(true), preparer: inspector);
            return (backend, inspector, dir, writes, launches);
        }

        run("体检 API：仅授权的默认端口 RDP 连接可读取，不启动或改写记录", () =>
        {
            var (backend, inspector, dir, writes, launches) = Create();
            const string secret = "Inspect-Native#47";
            string id = Add(backend, new { host = "192.0.2.47", username = "demo", password = secret, autoPrepare = false });
            string before = File.ReadAllText(Path.Combine(dir, "records.json"));
            string path = "/api/records/" + id + "/inspect";
            Check(Req(backend, "POST", path, body: null, token: null).Status == 401, "缺少令牌拒绝");
            Check(ErrorCode(Req(backend, "POST", path, token: "wrong")) == "UNAUTHORIZED", "错误令牌拒绝");
            Check(Req(backend, "POST", path, host: "evil.example").Status == 403, "错误 Host 拒绝");
            Check(Req(backend, "POST", path, origin: "https://evil.example").Status == 403, "错误 Origin 拒绝");
            Check(inspector.InspectCalls == 0, "未授权请求不触发 SSH/TCP");

            ApiResponse response = Req(backend, "POST", path, origin: Backend.AppOrigin);
            Check(response.Status == 200, "受权检查返回 200：" + response.Body);
            JsonElement root = Body(response);
            JsonElement report = root.GetProperty("report");
            Check(root.GetProperty("ok").GetBoolean() && report.GetProperty("profile").GetString() == "ubuntu-gnome-rdp"
                && report.GetProperty("ready").GetBoolean() && report.GetProperty("canPrepare").GetBoolean() == false
                && report.GetProperty("portReachable").GetBoolean(), "camelCase 报告包含就绪与只读门槛");
            Check(report.GetProperty("capabilities").GetArrayLength() == 10 && report.GetProperty("actions").GetArrayLength() == 6, "返回完整能力与动作计划");
            Check(report.GetProperty("actions").EnumerateArray().All(a => !a.GetProperty("selected").GetBoolean()), "就绪报告没有任何待执行动作");
            Check(inspector.InspectCalls == 1 && inspector.LastRequest is { } request
                && request.Host == "192.0.2.47" && request.RdpPort == 3389 && request.Username == "demo" && request.Password == secret && request.PinnedHostKey is null,
                "检查器仅收到连接所需信息");
            Check(!response.Body.Contains(secret) && !File.ReadAllText(backend.LogPath).Contains(secret), "响应与本机日志均不含密码");
            Check(File.ReadAllText(Path.Combine(dir, "records.json")) == before, "未确认新指纹时不更改本地记录");
            Check(writes.Count == 0 && launches.Count == 0 && inspector.InspectCalls == 1, "不写本机凭据、不启动 RDP、不调用准备器");
            Check(!backend.Handle("POST", "/api/shutdown", Backend.ApiHost, null, Token, "{}").Body.Contains("shutdown\":false"), "后台可正常关闭");
        });

        run("体检 API：缺用户名/密码、非 3389、RK 与未知记录在探测前明确拒绝", () =>
        {
            var (backend, inspector, _, writes, launches) = Create();
            string noPassword = Add(backend, new { host = "192.0.2.48", username = "demo" });
            string noUsername = Add(backend, new { host = "192.0.2.49", username = "", password = "pw" });
            string port = Add(backend, new { host = "192.0.2.50", username = "demo", password = "pw", port = 3390 });
            string rk = Add(backend, new { kind = "adb-vnc", host = "SERIAL-RK-TEST", port = 5900 });
            foreach (var (id, expected, fragment) in new[] { (noPassword, "MISSING_PASSWORD", "保存密码"), (noUsername, "MISSING_USERNAME", "用户名"), (port, "UNSUPPORTED_RDP_PORT", "3389"), (rk, "INSPECT_UNSUPPORTED", "RK") })
            {
                ApiResponse rejected = Req(backend, "POST", "/api/records/" + id + "/inspect");
                Check(rejected.Status == 409 && ErrorCode(rejected) == expected && Body(rejected).GetProperty("error").GetProperty("message").GetString()!.Contains(fragment, StringComparison.Ordinal), "拒绝 " + expected + "：" + rejected.Body);
            }
            ApiResponse missing = Req(backend, "POST", "/api/records/not-present/inspect");
            Check(missing.Status == 404 && ErrorCode(missing) == "NOT_FOUND", "未知记录返回 404 NOT_FOUND：" + missing.Body);
            Check(inspector.InspectCalls == 0 && writes.Count == 0 && launches.Count == 0, "输入拒绝不触发任何设备或桌面操作");
        });

        run("体检 API：不支持检查器的后端明确返回能力不可用", () =>
        {
            string dir = NewDir();
            var backend = new Backend(dir, Token, Path.Combine(dir, "missing-seed.json"), (_, _, _) => { }, _ => 1, _ => { }, preparer: new ScriptedPreparer());
            string id = Add(backend, new { host = "192.0.2.51", username = "demo", password = "pw" });
            ApiResponse response = Req(backend, "POST", "/api/records/" + id + "/inspect");
            Check(response.Status == 409 && ErrorCode(response) == "INSPECT_UNSUPPORTED", "没有能力检查器时拒绝：" + response.Body);
        });

        run("体检 API：SSH 错误脱敏为稳定代码，不修改或启动", () =>
        {
            var (backend, inspector, dir, writes, launches) = Create();
            const string secret = "Inspect-Secret#99";
            string id = Add(backend, new { host = "192.0.2.52", username = "demo", password = secret });
            inspector.Handler = (_, _, _) => throw new ProvisionException("SSH_AUTH_FAILED", "SSH 登录失败。请检查设备用户名与已保存密码。");
            ApiResponse response = Req(backend, "POST", "/api/records/" + id + "/inspect");
            Check(response.Status == 502 && ErrorCode(response) == "SSH_AUTH_FAILED" && Body(response).GetProperty("error").GetProperty("message").GetString()!.Contains("SSH 登录失败"), "认证失败返回稳定错误码与可读建议");
            Check(!response.Body.Contains(secret) && !File.ReadAllText(backend.LogPath).Contains(secret), "SSH 失败响应与日志不包含密码");
            Check(writes.Count == 0 && launches.Count == 0 && inspector.InspectCalls == 1, "SSH 失败不写入凭据或启动 RDP");
            Check(!File.Exists(Path.Combine(dir, "records.json")) || !File.ReadAllText(Path.Combine(dir, "records.json")).Contains(secret), "记录中不出现明文密码");
        });

        run("体检 API：慢 SSH 不阻塞记录列表与编辑，且不占准备运行锁", () =>
        {
            var (backend, inspector, _, writes, launches) = Create();
            string id = Add(backend, new { host = "192.0.2.53", username = "demo", password = "pw" });
            var entered = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            inspector.Handler = (_, _, _) => { entered.Set(); Check(release.Wait(8000), "测试可释放检查"); return Build(Baseline(), true); };
            Task<ApiResponse> pending = Task.Run(() => Req(backend, "POST", "/api/records/" + id + "/inspect"));
            Check(entered.Wait(4000), "体检在后台进行");
            Task<ApiResponse> bootstrap = Task.Run(() => Req(backend, "GET", "/api/bootstrap"));
            Task<ApiResponse> edit = Task.Run(() => Req(backend, "PUT", "/api/records/" + id, "{\"alias\":\"体检中的改名\"}"));
            Check(bootstrap.Wait(2500) && bootstrap.Result.Status == 200, "体检期间仍可读取连接列表");
            Check(edit.Wait(2500) && edit.Result.Status == 200 && Body(edit.Result).GetProperty("record").GetProperty("alias").GetString() == "体检中的改名", "体检期间仍可编辑该连接（编辑接口负责记录锁）");
            Check(!pending.IsCompleted, "体检仍在等待 SSH");
            release.Set();
            Check(pending.Wait(5000) && pending.Result.Status == 200, "释放后体检完成");
            Check(writes.Count == 0 && launches.Count == 0, "后台体检不启动或写凭据");
        });
    }
}
