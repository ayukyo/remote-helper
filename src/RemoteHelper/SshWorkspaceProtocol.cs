using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoteHelper;

/// <summary>Structured failures are safe to show in the workspace; they never contain credentials.</summary>
internal sealed class SshWorkspaceException : Exception
{
    public string Code { get; }
    public SshWorkspaceException(string code, string message) : base(message) { Code = code; }
}

internal sealed class SshWorkspaceEntry
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public bool IsDir { get; set; }
    public bool IsSymlink { get; set; }
    public bool IsFile { get; set; }
    public long Size { get; set; }
    public long Modified { get; set; }
}

internal sealed class SshListResult
{
    public string Path { get; set; } = "/";
    public string Home { get; set; } = "/";
    public string Parent { get; set; } = "/";
    public List<SshWorkspaceEntry> Entries { get; set; } = new();
}

internal sealed class SshTransferProgress
{
    public string Id { get; set; } = "";
    public string Direction { get; set; } = "";
    public string State { get; set; } = "";
    public string Name { get; set; } = "";
    public string RemotePath { get; set; } = "";
    public long Total { get; set; }
    public long Done { get; set; }
    public int Skipped { get; set; }
    public bool Verified { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>POSIX path handling shared by the SSH workspace and its tests, independent of a remote host.</summary>
internal static class SshWorkspacePaths
{
    private static readonly HashSet<string> SystemRoots = new(StringComparer.Ordinal)
    {
        "/bin", "/boot", "/dev", "/etc", "/lib", "/lib32", "/lib64", "/libx32", "/proc", "/root", "/run",
        "/sbin", "/srv", "/sys", "/usr", "/var", "/opt", "/media", "/mnt"
    };

    public static string Normalize(string home, string? path)
    {
        if (string.IsNullOrWhiteSpace(home) || home[0] != '/') throw new SshWorkspaceException("INVALID_HOME", "远端返回了无效的主目录。");
        home = Collapse(home);
        if (string.IsNullOrWhiteSpace(path) || path == "." || path == "~") return home;
        path = path.Trim();
        if (path.StartsWith("~/", StringComparison.Ordinal)) path = home + "/" + path[2..];
        if (path[0] != '/') throw new SshWorkspaceException("INVALID_PATH", "远端路径必须从主目录或根目录开始。");
        string value = Collapse(path);
        if (value.Length > 1 && value.EndsWith('/')) value = value[..^1];
        return value;
    }

    private static string Collapse(string path)
    {
        // POSIX permits backslash and control characters in names; only slashes are separators.
        if (path.IndexOf('\0') >= 0) throw new SshWorkspaceException("INVALID_PATH", "远端路径包含无效字符。");
        var parts = new List<string>();
        foreach (string part in path.Split('/'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
            parts.Add(part);
        }
        return "/" + string.Join('/', parts);
    }

    public static string Combine(string parent, string name)
    {
        if (!IsValidName(name)) throw new SshWorkspaceException("INVALID_NAME", "名称不能为空、不能是 . 或 ..，也不能包含 /。");
        return parent == "/" ? "/" + name : parent.TrimEnd('/') + "/" + name;
    }

    public static bool IsValidName(string name)
    {
        return !string.IsNullOrWhiteSpace(name) && name != "." && name != ".." && name.IndexOf('/') < 0 && name.IndexOf('\0') < 0 && name.Length <= 255;
    }

    public static string Parent(string path)
    {
        path = Collapse(path);
        if (path == "/") return "/";
        int slash = path.LastIndexOf('/');
        return slash <= 0 ? "/" : path[..slash];
    }

    /// <summary>Return the literal POSIX basename; backslash is an ordinary filename character on remote Linux hosts.</summary>
    public static string FileName(string path)
    {
        path = Collapse(path);
        if (path == "/") return "";
        return path[(path.LastIndexOf('/') + 1)..];
    }

    public static bool IsAtOrInside(string path, string directory)
    {
        path = Collapse(path);
        directory = Collapse(directory);
        return path == directory || path.StartsWith(directory == "/" ? "/" : directory + "/", StringComparison.Ordinal);
    }

    public static void EnsureMutable(string path, string home)
    {
        path = Collapse(path);
        home = Collapse(home);
        if (path == "/" || SystemRoots.Contains(path) || IsAtOrInside(home, path))
            throw new SshWorkspaceException("PROTECTED_PATH", "已保护系统目录和主目录本身，不能删除或重命名它。");
    }
}

internal static class SshWorkspaceJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };
}

/// <summary>Workspace session boundary. A session is owned by exactly one native window.</summary>
internal interface ISshWorkspaceSession : IDisposable
{
    string Transport => "ssh";
    string Alias { get; }
    string Host { get; }
    string Username { get; }
    string Home { get; }
    event Action<byte[]>? Output;
    event Action<string, string>? ShellClosed;
    Task StartTerminalAsync(int cols, int rows, CancellationToken cancellationToken);
    Task SendInputAsync(byte[] bytes, CancellationToken cancellationToken);
    void ResizeTerminal(int cols, int rows);
    Task<SshListResult> ListAsync(string? path, CancellationToken cancellationToken);
    Task MakeDirectoryAsync(string parent, string name, CancellationToken cancellationToken);
    Task RenameAsync(string path, string newName, CancellationToken cancellationToken);
    Task DeleteAsync(string path, bool recursive, CancellationToken cancellationToken);
    Task UploadAsync(string localPath, string remoteDirectory, string transferId, Action<SshTransferProgress> progress, CancellationToken cancellationToken, bool verifyChecksum = false);
    Task DownloadAsync(string remotePath, string localPath, string transferId, Action<SshTransferProgress> progress, CancellationToken cancellationToken, bool verifyChecksum = false);
    Task DownloadDirectoryAsync(string remotePath, string localParentDirectory, string transferId, Action<SshTransferProgress> progress, CancellationToken cancellationToken);
    Task CompressAsync(string remotePath, string archiveName, string format, string transferId, Action<SshTransferProgress> progress, CancellationToken cancellationToken);
    Task ExtractAsync(string archivePath, string transferId, Action<SshTransferProgress> progress, CancellationToken cancellationToken);
    CancellationToken BeginTransfer();
    void EndTransfer();
    void CancelTransfer();
}
