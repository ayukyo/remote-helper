using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoteHelper;

internal sealed class ProvisioningPolicy
{
    public int SchemaVersion { get; set; }
    public int RdpPort { get; set; }
    public ProbePolicy Probe { get; set; } = new();
    public List<ProfilePolicy> Profiles { get; set; } = new();
    public List<ActionPolicy> Actions { get; set; } = new();

    internal sealed class ProbePolicy
    {
        public bool ReadOnly { get; set; }
        public bool ChangesDesktop { get; set; }
        public bool MayCreateTemporaryScript { get; set; }
    }

    internal sealed class ProfilePolicy
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public List<string> OsFamilies { get; set; } = new();
        public List<string> OsVersions { get; set; } = new();
        public string Desktop { get; set; } = "";
    }

    internal sealed class ActionPolicy
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        public string Risk { get; set; } = "";
        public bool RequiresSudo { get; set; }
    }

    private static readonly Lazy<ProvisioningPolicy> Current = new(Load);

    internal static ProvisioningPolicy Instance => Current.Value;

    private static ProvisioningPolicy Load()
    {
        using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("RemoteHelper.Assets.provisioning.policy.json")
            ?? throw new InvalidOperationException("provisioning policy is not embedded");
        ProvisioningPolicy policy = JsonSerializer.Deserialize<ProvisioningPolicy>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("provisioning policy is empty");
        if (policy.SchemaVersion != 1 || policy.RdpPort != 3389 || policy.Profiles.Count == 0 || policy.Actions.Count == 0)
            throw new InvalidOperationException("provisioning policy is invalid");
        return policy;
    }
}

public sealed record CapabilityStatus(string Id, string Title, string Status, string Value, string Detail);
public sealed record PlannedAction(string Id, string Title, string Description, string Risk, bool RequiresSudo, bool Selected, string Reason);
public sealed record ProvisionReport(
    string Profile,
    bool Supported,
    bool RemoteReady,
    bool Ready,
    bool? PortReachable,
    string Summary,
    IReadOnlyList<CapabilityStatus> Capabilities,
    IReadOnlyList<PlannedAction> Actions,
    IReadOnlyList<string> Warnings)
{
    public bool IsSelected(string id) => Actions.Any(a => a.Id == id && a.Selected);
    /// <summary>执行器与体检报告共用此门槛；存在未知项、受保护基线或无法修复的组件缺失时不运行动作。</summary>
    public bool CanPrepare { get; init; }
}

/// <summary>将只读探测值转成能力清单和最小动作集。策略来自同一份随包 JSON。</summary>
internal static class ProvisioningPlanner
{
    private static PlannedAction Meta(string id, bool selected, string reason)
    {
        ProvisioningPolicy.ActionPolicy item = ProvisioningPolicy.Instance.Actions.First(a => a.Id == id);
        return new PlannedAction(item.Id, item.Title, item.Description, item.Risk, item.RequiresSudo, selected, reason);
    }

    private static CapabilityStatus Cap(string id, string title, string status, string value, string detail)
        => new(id, title, status, value, detail);

    internal static ProvisionReport Build(IReadOnlyDictionary<string, string> found, bool? portReachable = null, bool desktopChecked = true)
    {
        string family = found.TryGetValue("os_family", out string? f) ? f : "";
        string version = found.TryGetValue("os_version", out string? v) ? v : "";
        string desktop = found.TryGetValue("desktop", out string? d) ? d : "";
        ProvisioningPolicy.ProfilePolicy? profile = ProvisioningPolicy.Instance.Profiles.FirstOrDefault(p =>
            p.OsFamilies.Contains(family) && p.OsVersions.Contains(version) && p.Desktop == desktop);
        var caps = new List<CapabilityStatus>();
        var warnings = new List<string>();
        bool supported = profile is not null && desktopChecked;
        caps.Add(Cap("system", "操作系统与桌面", supported ? "ok" : "blocked", (family + " " + version).Trim(),
            supported ? profile!.Title : "当前自动准备策略尚未支持这个系统或桌面。"));
        if (found.ContainsKey("desktop_checked") && found["desktop_checked"] != "1")
        {
            caps.Add(Cap("desktop", "GNOME 桌面会话", "blocked", "", found.GetValueOrDefault("desktop_detail", "桌面会话未确认。")));
        }
        else
        {
            caps.Add(Cap("desktop", "GNOME 桌面会话", supported ? "ok" : "unknown", desktop, supported ? "已登录的 GNOME 会话可供远程桌面使用。" : "桌面会话状态未知。"));
        }

        string Binary(string key)
        {
            string value = found.TryGetValue(key, out string? raw) ? raw : "";
            return value == "1" ? "ok" : value == "0" ? "missing" : "unknown";
        }
        caps.Add(Cap("package", "远程桌面软件包", Binary("installed"), found.GetValueOrDefault("installed", ""), "缺少时只安装 gnome-remote-desktop 软件包。"));
        caps.Add(Cap("control-tool", "grdctl 配置工具", Binary("grdctl"), found.GetValueOrDefault("grdctl", ""), "用于配置 TLS、凭据和启用远程桌面。"));
        caps.Add(Cap("tls", "TLS 证书与密钥", Binary("tls_configured"), found.GetValueOrDefault("tls_configured", ""), "只检查已配置路径的证书和私钥是否存在为非空文件。"));
        caps.Add(Cap("service-enabled", "远程桌面服务启用状态", Binary("service_enabled"), found.GetValueOrDefault("service_enabled", ""), "来自当前桌面用户的 systemd 用户实例。"));
        caps.Add(Cap("service-active", "远程桌面服务运行状态", Binary("service_active"), found.GetValueOrDefault("service_active", ""), "active 才视为正在运行；端口监听本身不能证明服务健康。"));
        caps.Add(Cap("listener", "远端 3389 监听", Binary("rdp_port"), found.GetValueOrDefault("rdp_port", ""), "这是设备上的监听状态，不等同于本机网络可达或 RDP 登录成功。"));

        bool gnome42 = RemoteProvisioner.IsGnome42HeadlessCandidate(found);
        int monitors = -1;
        bool monitorKnown = int.TryParse(found.GetValueOrDefault("monitor_count"), out monitors);
        bool physical = found.GetValueOrDefault("physical_display") == "1";
        string xorgState = found.GetValueOrDefault("xorg_state", "");
        string monitorsState = found.GetValueOrDefault("monitors_xml", "");
        bool managedDisplay = xorgState == "managed" || monitorsState == "managed";
        bool knownDisplay = xorgState is "stock" or "managed" && monitorsState is "absent" or "managed";
        // 物理显示器可能被旧的强制虚拟输出遮住；先按内核 DRM 连接状态识别，
        // 只还原本程序写入且哈希确知的配置，不把实体显示器误改成无屏设备。
        bool restoreDisplay = supported && gnome42 && physical && managedDisplay && knownDisplay;
        string displayStatus;
        string displayDetail;
        if (!supported)
        {
            displayStatus = "unknown";
            displayDetail = "系统或桌面不受策略支持，未确认桌面显示输出。";
        }
        else if (!gnome42)
        {
            displayStatus = "ok";
            displayDetail = "使用系统现有桌面显示；不应用 Jetson GNOME 42 专用显示变更。";
        }
        else if (physical && managedDisplay)
        {
            displayStatus = restoreDisplay ? "missing" : "blocked";
            displayDetail = restoreDisplay
                ? "检测到物理显示器接入，当前仍使用本程序写入的虚拟显示配置；需要恢复原厂 Xorg 与显示布局。"
                : "检测到物理显示器接入，但 Xorg 或 monitors.xml 不是已知基线；不会覆盖。";
        }
        else if (!monitorKnown)
        {
            displayStatus = "unknown";
            displayDetail = "未能读取 xrandr 输出数；显示动作不会在状态未知时执行。";
        }
        else if (monitors > 0)
        {
            displayStatus = "ok";
            displayDetail = "检测到有效显示输出，无需配置虚拟显示。";
        }
        else if (physical)
        {
            displayStatus = "blocked";
            displayDetail = "检测到物理显示器已接入，但 Xorg 未报告可用显示输出；不会启用虚拟显示或覆盖现有配置。";
        }
        else
        {
            displayStatus = knownDisplay ? "missing" : "blocked";
            displayDetail = knownDisplay ? "无物理显示输出，需要配置已管理的虚拟显示。" : "无显示输出且 Xorg 或 monitors.xml 不是已知基线；不会覆盖。";
        }
        caps.Add(Cap("display", "桌面显示输出", displayStatus, monitorKnown && gnome42 ? monitors.ToString() : "", displayDetail));

        string keyringStatus;
        string keyringDetail;
        if (!supported)
        {
            keyringStatus = "unknown";
            keyringDetail = "系统或桌面不受策略支持，未确认登录密钥环状态。";
        }
        else if (!gnome42)
        {
            keyringStatus = "ok";
            keyringDetail = "使用当前登录会话的密钥环；不安装 Jetson GNOME 42 专用解锁组件。";
        }
        else
        {
            string locked = found.GetValueOrDefault("keyring_locked", "");
            bool unlocked = locked == "0";
            bool present = found.GetValueOrDefault("unlock_present", "") == "1";
            keyringStatus = locked is not ("0" or "1") ? "unknown" : unlocked && present ? "ok" : "missing";
            keyringDetail = locked is "0" or "1"
                ? (unlocked && present ? "密钥环已解锁且开机解锁组件已安装。" : !unlocked ? "密钥环已锁定，远程桌面无法保存登录凭据。" : "密钥环已解锁，但缺少已管理的开机解锁组件。")
                : "无法读取登录密钥环锁定状态；不会在状态未知时执行。";
        }
        caps.Add(Cap("keyring", "登录密钥环", keyringStatus, gnome42 ? found.GetValueOrDefault("keyring_locked", "") : "", keyringDetail));

        bool installed = found.GetValueOrDefault("installed") == "1";
        var remoteCaps = caps.Where(c => c.Id is not ("system" or "desktop" or "display" or "keyring")).ToList();
        bool remoteReady = supported
            && remoteCaps.All(c => c.Status == "ok")
            && displayStatus == "ok" && keyringStatus == "ok";
        // 只有明确读到 grdctl 缺失时才认定为不可自动修复的组件损坏；
        // 读不到状态保留为 unknown，避免把探测失败误报成缺失。
        bool brokenComponent = installed && found.GetValueOrDefault("grdctl") == "0";
        bool remoteKnown = remoteCaps.All(c => c.Status is "ok" or "missing");
        bool localKnownAndActionable = displayStatus is "ok" or "missing" && keyringStatus is "ok" or "missing";
        bool canPrepare = supported && !remoteReady && !brokenComponent && remoteKnown && localKnownAndActionable;
        bool needsInstall = canPrepare && !installed;
        bool needsKeyring = canPrepare && gnome42 && keyringStatus == "missing";
        bool needsDisplay = canPrepare && gnome42 && displayStatus == "missing";
        bool needsActions = canPrepare;
        if (supported && gnome42 && physical && displayStatus == "blocked")
            warnings.Add("检测到物理显示器接入，但显示输出未正常显示或配置不在受管基线；自动准备会停止，不会覆盖显示配置。");
        else if (supported && gnome42 && displayStatus == "blocked")
            warnings.Add("显示配置不在已知基线，自动准备会停止且不会重启图形会话。");
        if (supported && gnome42 && !monitorKnown)
            warnings.Add("无法读取显示输出数，自动准备会停止且不会修改显示配置。");
        if (supported && gnome42 && keyringStatus == "unknown")
            warnings.Add("无法确认登录密钥环状态，自动准备会停止。");
        if (supported && brokenComponent)
            warnings.Add("远程桌面软件包已安装，但缺少 grdctl 配置工具；自动准备不会重装或修改该软件包，请先修复软件源中的组件。");
        if (supported && !remoteKnown && !brokenComponent)
            warnings.Add("存在无法读取的远程桌面能力；重新体检并确认状态前不会执行准备动作。");

        var actions = new List<PlannedAction>
        {
            Meta("install", needsInstall, installed ? "软件包已安装，无需操作。" : !supported ? "系统不受当前策略支持。" : "缺少远程桌面软件包。"),
            Meta("keyring", needsKeyring, !gnome42 ? "不适用：不是 Jetson GNOME 42 Xorg 适配基线。" : keyringStatus == "ok" ? "解锁组件存在且密钥环已解锁。" : keyringStatus == "unknown" ? "状态未知，需要重新体检。" : "需要启用密钥环开机恢复。"),
            Meta("display", needsDisplay, !gnome42 ? "不适用：不是 Jetson GNOME 42 Xorg 适配基线。" : displayStatus == "ok" ? "已有显示输出，无需配置。" : displayStatus == "blocked" ? "显示基线未知或未就绪，不会执行。" : displayStatus == "unknown" ? "状态未知，需要重新体检。" : restoreDisplay ? "检测到物理显示器接入，恢复本程序写入前的原厂显示配置。" : "无显示输出且属于已知可恢复基线。"),
            Meta("configure", needsActions, !supported ? "系统不受当前策略支持。" : remoteReady ? "远端远程桌面能力已满足。" : needsActions ? "有未满足的能力，确保 TLS、非仅查看和远程桌面启用。" : "存在阻断项，不会修改配置。"),
            Meta("credentials", needsActions, !supported ? "系统不受当前策略支持。" : remoteReady ? "无需更改凭据；连接时仍由 RDP 客户端验证密码。" : needsActions ? "为本次会话更新远程桌面凭据。" : "存在阻断项，不会更新凭据。"),
            Meta("start", needsActions, !supported ? "系统不受当前策略支持。" : remoteReady ? "服务已运行且监听正常。" : needsActions ? "使配置生效并重启用户级服务。" : "存在阻断项，不会重启服务。"),
        };

        bool portBlocked = remoteReady && portReachable == false;
        bool ready = remoteReady && portReachable == true;
        if (portBlocked)
            warnings.Add("远端服务已就绪，但本机无法连接 3389；TCP 探测不等同于 RDP 握手，请检查网络、防火墙或端口转发。");
        string summary;
        if (!supported) summary = "当前系统或桌面尚未被策略支持，未修改设备。";
        else if (portBlocked) summary = "设备本地能力已就绪，但本机无法连接 3389。请检查网络、防火墙或端口映射；重复准备不会修改设备。";
        else if (remoteReady && portReachable == true) summary = "远端服务、TLS、监听及所需显示/密钥环检查通过；本机 3389 端口可达。尚需 RDP 客户端完成登录握手。";
        else if (remoteReady) summary = "远端服务、TLS、监听及所需显示/密钥环检查通过；尚需确认本机到 3389 的网络可达性，并由 RDP 客户端完成登录握手。";
        else if (!needsActions) summary = "存在自动准备不会越过的阻断项，请先处理警告后重新体检。";
        else summary = "发现未满足的能力；仅准备计划中标记的动作，不重新执行已确认可跳过的动作。";
        return new ProvisionReport(profile?.Id ?? "unsupported", supported, remoteReady, ready, portReachable, summary, caps, actions, warnings) { CanPrepare = canPrepare };
    }
}
