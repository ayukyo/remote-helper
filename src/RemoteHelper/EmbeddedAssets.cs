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
