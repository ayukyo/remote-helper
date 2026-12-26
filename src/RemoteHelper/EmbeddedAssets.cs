using System.Reflection;
using System.Text;

namespace RemoteHelper;

/// <summary>
/// 随程序集发布的只读资源。界面和首次启动种子不再依赖 EXE 旁的文件；
/// 单文件发布时这些资源会随主程序集一起打包。
/// </summary>
internal static class EmbeddedAssets
{
    private const string Prefix = "RemoteHelper.Assets.";
    private static readonly Assembly Assembly = typeof(EmbeddedAssets).Assembly;
    private static readonly IReadOnlyDictionary<string, string> UiTypes =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["index.html"] = "text/html; charset=utf-8",
            ["app.js"] = "text/javascript; charset=utf-8",
            ["i18n.js"] = "text/javascript; charset=utf-8",
            ["remote-core.js"] = "text/javascript; charset=utf-8",
        };
    private static readonly Lazy<IReadOnlyDictionary<string, string>> VncNames = new(() =>
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        const string vncPrefix = Prefix + "vnc.";
        foreach (string fullName in Assembly.GetManifestResourceNames())
        {
            if (!fullName.StartsWith(vncPrefix, StringComparison.Ordinal)) continue;
            string relative = fullName[vncPrefix.Length..].Replace('\\', '/');
            map[relative] = fullName;
        }
        return map;
    });
    private static readonly Lazy<IReadOnlyDictionary<string, string>> SshNames = new(() =>
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        const string sshPrefix = Prefix + "ssh.";
        foreach (string fullName in Assembly.GetManifestResourceNames())
        {
            if (!fullName.StartsWith(sshPrefix, StringComparison.Ordinal)) continue;
            map[fullName[sshPrefix.Length..].Replace('\\', '/')] = fullName;
        }
        return map;
    });

    private static byte[] ReadBytes(string name)
    {
        using Stream? stream = Assembly.GetManifestResourceStream(Prefix + name);
        if (stream is null) throw new InvalidOperationException("程序内嵌资源缺失：" + name);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    public static string ReadText(string name) => new UTF8Encoding(false, true).GetString(ReadBytes(name));

    public static bool HasUi => UiTypes.Keys.All(name => Assembly.GetManifestResourceInfo(Prefix + "ui." + name) is not null);

    public static bool HasBranding =>
        Assembly.GetManifestResourceInfo(Prefix + "branding.app.ico") is not null &&
        Assembly.GetManifestResourceInfo(Prefix + "branding.splash.png") is not null;

    public static byte[] ReadApplicationIcon() => ReadBytes("branding.app.ico");

    public static byte[] ReadSplashBrand() => ReadBytes("branding.splash.png");

    /// <summary>随单文件 EXE 内嵌的 ADB 工具，不依赖目标电脑已安装 platform-tools。</summary>
    public static byte[] ReadBundledAdbFile(string name)
    {
        string resource = name switch
        {
            "adb.exe" => "adb.adb.exe",
            "AdbWinApi.dll" => "adb.AdbWinApi.dll",
            "AdbWinUsbApi.dll" => "adb.AdbWinUsbApi.dll",
            _ => throw new InvalidOperationException("未知的内置 ADB 文件：" + name),
        };
        return ReadBytes(resource);
    }

    public static bool HasBundledAdb =>
        Assembly.GetManifestResourceInfo(Prefix + "adb.adb.exe") is not null &&
        Assembly.GetManifestResourceInfo(Prefix + "adb.AdbWinApi.dll") is not null &&
        Assembly.GetManifestResourceInfo(Prefix + "adb.AdbWinUsbApi.dll") is not null;

    public static bool HasVnc => VncNames.Value.ContainsKey("viewer.html") &&
                                 VncNames.Value.ContainsKey("viewer.js") &&
                                 VncNames.Value.ContainsKey("viewer.css") &&
                                 VncNames.Value.ContainsKey("core/rfb.js");

    public static bool HasSsh => SshNames.Value.ContainsKey("index.html") &&
                                 SshNames.Value.ContainsKey("workspace.js") &&
                                 SshNames.Value.ContainsKey("workspace.css") &&
                                 SshNames.Value.ContainsKey("vendor/xterm/xterm.js") &&
                                 SshNames.Value.ContainsKey("vendor/xterm/xterm.css") &&
                                 SshNames.Value.ContainsKey("vendor/xterm/addon-fit.js");

    /// <summary>只应答随程序发布的固定 SSH 工作台资源；不读取磁盘页面，不允许路径穿越。</summary>
    public static bool TryGetSsh(string relativePath, out byte[] payload, out string contentType)
    {
        string relative = (relativePath ?? string.Empty).Replace('\\', '/').TrimStart('/');
        contentType = relative.ToLowerInvariant() switch
        {
            var path when path.EndsWith(".html", StringComparison.Ordinal) => "text/html; charset=utf-8",
            var path when path.EndsWith(".js", StringComparison.Ordinal) => "text/javascript; charset=utf-8",
            var path when path.EndsWith(".css", StringComparison.Ordinal) => "text/css; charset=utf-8",
            var path when path.EndsWith(".txt", StringComparison.Ordinal) => "text/plain; charset=utf-8",
            _ => string.Empty,
        };
        if (relative.Length == 0 || contentType.Length == 0 || relative.Contains("..", StringComparison.Ordinal) ||
            relative.Contains("//", StringComparison.Ordinal) || relative.Contains(':') ||
            !SshNames.Value.TryGetValue(relative, out string? resourceName))
        {
            payload = Array.Empty<byte>();
            contentType = string.Empty;
            return false;
        }
        using Stream? stream = Assembly.GetManifestResourceStream(resourceName);
        if (stream is null) { payload = Array.Empty<byte>(); contentType = string.Empty; return false; }
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        payload = buffer.ToArray();
        return true;
    }

    /// <summary>
    /// 只提供随程序内嵌的固定 viewer/noVNC 资源；拒绝目录遍历、查询串或未知扩展名。
    /// </summary>
    public static bool TryGetVnc(string relativePath, out byte[] payload, out string contentType)
    {
        string relative = (relativePath ?? string.Empty).Replace('\\', '/').TrimStart('/');
        contentType = relative.ToLowerInvariant() switch
        {
            var path when path.EndsWith(".html", StringComparison.Ordinal) => "text/html; charset=utf-8",
            var path when path.EndsWith(".js", StringComparison.Ordinal) => "text/javascript; charset=utf-8",
            var path when path.EndsWith(".css", StringComparison.Ordinal) => "text/css; charset=utf-8",
            var path when path.EndsWith(".txt", StringComparison.Ordinal) => "text/plain; charset=utf-8",
            _ => string.Empty,
        };
        if (relative.Length == 0 || contentType.Length == 0 || relative.Contains("..", StringComparison.Ordinal) ||
            relative.Contains("//", StringComparison.Ordinal) || relative.Contains(':'))
        {
            payload = Array.Empty<byte>();
            return false;
        }
        if (!VncNames.Value.TryGetValue(relative, out string? resourceName))
        {
            payload = Array.Empty<byte>();
            return false;
        }
        using Stream? stream = Assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            payload = Array.Empty<byte>();
            contentType = string.Empty;
            return false;
        }
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        payload = buffer.ToArray();
        return true;
    }

    /// <summary>仅映射固定的界面文件；不接受任意路径、目录遍历或外部文件。</summary>
    public static bool TryGetUi(string absolutePath, out byte[] payload, out string contentType)
    {
        string name = absolutePath.TrimStart('/');
        if (name.Length == 0) name = "index.html";
        if (!UiTypes.TryGetValue(name, out contentType!))
        {
            payload = Array.Empty<byte>();
            return false;
        }
        try
        {
            payload = ReadBytes("ui." + name);
            return true;
        }
        catch (InvalidOperationException)
        {
            payload = Array.Empty<byte>();
            return false;
        }
    }
}
