using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

namespace RemoteHelper;

/// <summary>
/// In-process ZIP/TAR/TAR.GZ codec for SFTP transfers. Only plain files and directories
/// cross this boundary; links and special files are never followed or created.
/// </summary>
internal static class SshArchiveCodec
{
    public const int MaxEntries = 100000;
    internal const long MaxExtractedBytes = 4L * 1024 * 1024 * 1024;
    internal const long ExpansionGraceBytes = 256L * 1024 * 1024;
    internal const long MaxExpansionRatio = 100;
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string? FormatOf(string path)
    {
        string name = SshWorkspacePaths.FileName(path).ToLowerInvariant();
        if (name.EndsWith(".tar.gz", StringComparison.Ordinal)) return "tar.gz";
        if (name.EndsWith(".tgz", StringComparison.Ordinal)) return "tar.gz";
        if (name.EndsWith(".zip", StringComparison.Ordinal)) return "zip";
        if (name.EndsWith(".tar", StringComparison.Ordinal)) return "tar";
        return null;
    }

    public static string Extension(string format) => format switch
    {
        "zip" => ".zip", "tar" => ".tar", "tar.gz" => ".tar.gz",
        _ => throw new SshWorkspaceException("UNSUPPORTED_ARCHIVE", "不支持此压缩格式。支持 ZIP、TAR 与 TAR.GZ。")
    };

    public static string ArchiveName(string name, string format)
    {
        string extension = Extension(format);
        name = name.Trim();
        if (!name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) name += extension;
        if (!SshWorkspacePaths.IsValidName(name) || !IsPortableSegment(name))
            throw new SshWorkspaceException("INVALID_NAME", "压缩包名称包含当前平台不支持的字符。");
        return name;
    }

    public static string Stem(string archiveName)
    {
        string lower = archiveName.ToLowerInvariant();
        foreach (string suffix in new[] { ".tar.gz", ".tgz", ".zip", ".tar" })
            if (lower.EndsWith(suffix, StringComparison.Ordinal))
                return archiveName[..^suffix.Length];
        throw new SshWorkspaceException("UNSUPPORTED_ARCHIVE", "不支持此压缩格式。支持 ZIP、TAR 与 TAR.GZ。");
    }

    /// <summary>Validate a name for both POSIX remote hosts and Windows local staging.</summary>
    public static bool IsPortableSegment(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name == "." || name == "..") return false;
        if (name.EndsWith('.') || name.EndsWith(' ') || Encoding.UTF8.GetByteCount(name) > 255) return false;
        foreach (char c in name)
            if (c < 32 || c == 127 || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|') return false;
        int dot = name.IndexOf('.');
        string stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ');
        return !ReservedNames.Contains(stem);
    }

    public static string NormalizeRelative(string raw, out bool directory)
    {
        directory = raw.EndsWith('/');
        if (string.IsNullOrEmpty(raw) || raw.IndexOf('\0') >= 0 || raw[0] is '/' or '\\')
            throw Unsafe();
        string trimmed = directory ? raw.TrimEnd('/') : raw;
        if (trimmed.Length == 0) return "";
        var parts = new List<string>();
        foreach (string part in trimmed.Split('/'))
        {
            if (part == ".") continue;
            if (!IsPortableSegment(part)) throw Unsafe();
            parts.Add(part);
            if (parts.Count > 256) throw Unsafe();
        }
        return string.Join('/', parts);
    }

    public static string SafeCombine(string root, string relative)
    {
        if (relative.Length == 0) return Path.GetFullPath(root);
        bool directory;
        string normalized = NormalizeRelative(relative, out directory);
        string rootFull = Path.GetFullPath(root);
        string candidate = Path.GetFullPath(Path.Combine(rootFull, normalized.Replace('/', Path.DirectorySeparatorChar)));
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!candidate.StartsWith(rootFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison))
            throw Unsafe();
        return candidate;
    }

    private static SshWorkspaceException Unsafe() => new("ARCHIVE_UNSAFE", "压缩包包含不安全的路径或文件名，已拒绝解压。");
    private static SshWorkspaceException Invalid() => new("ARCHIVE_INVALID", "压缩包损坏、重复或格式无效，无法解压。");
    private static SshWorkspaceException Unsupported() => new("ARCHIVE_UNSUPPORTED", "压缩包包含符号链接、硬链接或特殊文件，无法安全解压。");

    internal sealed record Node(string FullPath, string Relative, bool IsDirectory, long Length);

    internal static List<Node> Scan(string contentRoot, CancellationToken ct) => Walk(contentRoot, ct);

    private static List<Node> Walk(string contentRoot, CancellationToken ct)
    {
        string root = Path.GetFullPath(contentRoot);
        if (!Directory.Exists(root)) throw new SshWorkspaceException("LOCAL_IO_FAILED", "本地暂存目录不可用。");
        var nodes = new List<Node>();
        void Visit(string directory, string prefix)
        {
            ct.ThrowIfCancellationRequested();
            var dirs = Directory.GetDirectories(directory);
            var files = Directory.GetFiles(directory);
            Array.Sort(dirs, StringComparer.Ordinal);
            Array.Sort(files, StringComparer.Ordinal);
            foreach (string dir in dirs)
            {
                var info = new DirectoryInfo(dir);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new SshWorkspaceException("ARCHIVE_UNSUPPORTED", "暂存目录中存在符号链接，无法打包。");
                string relative = CombineRelative(prefix, info.Name);
                if (nodes.Count >= MaxEntries) throw new SshWorkspaceException("ARCHIVE_TOO_LARGE", "文件数量过多，无法打包。");
                nodes.Add(new Node(dir, relative, true, 0));
                Visit(dir, relative);
            }
            foreach (string file in files)
            {
                var info = new FileInfo(file);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new SshWorkspaceException("ARCHIVE_UNSUPPORTED", "暂存目录中存在符号链接，无法打包。");
                string relative = CombineRelative(prefix, info.Name);
                if (nodes.Count >= MaxEntries) throw new SshWorkspaceException("ARCHIVE_TOO_LARGE", "文件数量过多，无法打包。");
                bool isDir;
                string normalized = NormalizeRelative(relative, out isDir);
                nodes.Add(new Node(file, normalized, false, info.Length));
            }
        }
        Visit(root, "");
        return nodes;
    }

    private static string CombineRelative(string prefix, string name)
    {
        if (!IsPortableSegment(name)) throw new SshWorkspaceException("ARCHIVE_UNSAFE_NAME", "文件 “" + name + "” 的名称包含当前平台不支持的字符。");
        return prefix.Length == 0 ? name : prefix + "/" + name;
    }

    private static void Copy(Stream input, Stream output, long expected, long remainingBudget, CancellationToken ct)
    {
        if (expected < 0 || expected > remainingBudget) throw new SshWorkspaceException("ARCHIVE_TOO_LARGE", "压缩包内容超出可用磁盘空间或安全限制。");
        byte[] buffer = new byte[81920];
        long copied = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read = input.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            copied += read;
            if (copied > expected || copied > remainingBudget) throw Invalid();
            output.Write(buffer, 0, read);
        }
        if (copied != expected) throw Invalid();
    }

    public static void CreateArchive(string contentRoot, string archivePath, string format, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string extension = Extension(format);
        var nodes = Walk(contentRoot, ct);
        bool complete = false;
        try
        {
            using (var output = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            {
                if (format == "zip")
                {
                    using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8);
                    foreach (Node node in nodes)
                    {
                        ct.ThrowIfCancellationRequested();
                        var entry = zip.CreateEntry(node.IsDirectory ? node.Relative + "/" : node.Relative, CompressionLevel.Optimal);
                        if (node.IsDirectory) continue;
                        using var source = new FileStream(node.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
                        using Stream target = entry.Open();
                        Copy(source, target, node.Length, node.Length, ct);
                    }
                }
                else
                {
                    Stream? compressed = format == "tar.gz" ? new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true) : null;
                    try
                    {
                        using (var writer = new TarWriter(compressed ?? output, TarEntryFormat.Pax, leaveOpen: true))
                        {
                            foreach (Node node in nodes)
                            {
                                ct.ThrowIfCancellationRequested();
                                DateTime modified = node.IsDirectory ? Directory.GetLastWriteTimeUtc(node.FullPath) : File.GetLastWriteTimeUtc(node.FullPath);
                                if (node.IsDirectory)
                                {
                                    var entry = new PaxTarEntry(TarEntryType.Directory, node.Relative + "/") { ModificationTime = modified };
                                    writer.WriteEntry(entry);
                                }
                                else
                                {
                                    using var source = new FileStream(node.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
                                    var entry = new PaxTarEntry(TarEntryType.RegularFile, node.Relative)
                                    {
                                        ModificationTime = modified,
                                        DataStream = source
                                    };
                                    writer.WriteEntry(entry);
                                }
                            }
                        }
                        // The tar writer must emit its trailer before GZip writes its footer.
                    }
                    finally { compressed?.Dispose(); }
                }
            }
            ct.ThrowIfCancellationRequested();
            complete = true;
        }
        finally
        {
            if (!complete) { try { File.Delete(archivePath); } catch { } }
        }
    }

    public static void ExtractArchive(string archivePath, string format, string destinationRoot, CancellationToken ct) =>
        ExtractArchive(archivePath, format, destinationRoot, ct, MaxExtractedBytes, ExpansionGraceBytes, MaxExpansionRatio);

    internal static void ExtractArchive(string archivePath, string format, string destinationRoot, CancellationToken ct,
        long maxExtractedBytes, long expansionGraceBytes, long maxExpansionRatio)
    {
        _ = Extension(format);
        ct.ThrowIfCancellationRequested();
        var archiveInfo = new FileInfo(archivePath);
        if (!archiveInfo.Exists) throw Invalid();
        long archiveLength = archiveInfo.Length;
        string destination = Path.GetFullPath(destinationRoot);
        Directory.CreateDirectory(destination);
        long free;
        try { free = new DriveInfo(Path.GetPathRoot(destination)!).AvailableFreeSpace; }
        catch { free = 64L * 1024 * 1024; }
        long reserve = 32L * 1024 * 1024;
        long budget = free > reserve ? free - reserve : free / 2;
        if (maxExtractedBytes <= 0 || expansionGraceBytes < 0 || maxExpansionRatio <= 0) throw new ArgumentOutOfRangeException(nameof(maxExtractedBytes));
        long expansionBudget = archiveLength > long.MaxValue / maxExpansionRatio
            ? maxExtractedBytes
            : Math.Min(maxExtractedBytes, Math.Max(expansionGraceBytes, archiveLength * maxExpansionRatio));
        budget = Math.Min(budget, expansionBudget);
        long extracted = 0;
        int count = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Begin(string raw, bool declaredDirectory, out string relative, out string target, out bool isDirectory)
        {
            ct.ThrowIfCancellationRequested();
            if (++count > MaxEntries) throw new SshWorkspaceException("ARCHIVE_TOO_LARGE", "压缩包内项目过多，无法解压。");
            string normalized = NormalizeRelative(raw, out bool suffixDirectory);
            isDirectory = declaredDirectory || suffixDirectory;
            relative = normalized.Replace('/', Path.DirectorySeparatorChar);
            if (normalized.Length == 0) { target = destination; return; }
            if (!seen.Add(relative)) throw Invalid();
            // Reject file/folder name collisions that would behave differently on Windows and Linux.
            int slash = relative.LastIndexOf(Path.DirectorySeparatorChar);
            while (slash > 0)
            {
                string parent = relative[..slash];
                if (files.Contains(parent)) throw Invalid();
                slash = relative.LastIndexOf(Path.DirectorySeparatorChar, slash - 1);
                if (slash < 0) break;
            }
            target = SafeCombine(destination, normalized);
            if (!isDirectory) files.Add(relative);
        }

        try
        {
            if (format == "zip")
            {
                using var archive = ZipFile.OpenRead(archivePath);
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    int unixType = (entry.ExternalAttributes >> 16) & 0xF000;
                    if (unixType != 0 && unixType != 0x4000 && unixType != 0x8000) throw Unsupported();
                    bool declaredDir = entry.FullName.EndsWith('/') || unixType == 0x4000 || (unixType == 0 && (entry.ExternalAttributes & 0x10) != 0);
                    Begin(entry.FullName, declaredDir, out string relative, out string target, out bool isDir);
                    if (relative.Length == 0)
                    {
                        if (isDir) continue;
                        throw Invalid();
                    }
                    if (isDir)
                    {
                        if (entry.Length > 0) throw Invalid();
                        Directory.CreateDirectory(target);
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    using Stream input = entry.Open();
                    using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
                    Copy(input, output, entry.Length, budget - extracted, ct);
                    extracted += entry.Length;
                }
            }
            else
            {
                using var file = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
                using Stream? gzip = format == "tar.gz" ? new GZipStream(file, CompressionMode.Decompress, leaveOpen: true) : null;
                using var reader = new TarReader(gzip ?? file, leaveOpen: true);
                TarEntry? entry;
                while ((entry = reader.GetNextEntry()) != null)
                {
                    bool isDir = entry.EntryType == TarEntryType.Directory;
                    bool isFile = entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile;
                    if (!isDir && !isFile) throw Unsupported();
                    Begin(entry.Name, isDir, out string relative, out string target, out bool directory);
                    if (relative.Length == 0)
                    {
                        if (directory) continue;
                        throw Invalid();
                    }
                    if (directory)
                    {
                        if (entry.Length != 0) throw Invalid();
                        Directory.CreateDirectory(target);
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    if (entry.DataStream is null)
                    {
                        // TarReader returns no DataStream for an empty regular file.
                        if (entry.Length != 0) throw Invalid();
                        using var empty = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1);
                        continue;
                    }
                    using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
                    Copy(entry.DataStream, output, entry.Length, budget - extracted, ct);
                    extracted += entry.Length;
                }
            }
        }
        catch (SshWorkspaceException) { throw; }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException or OverflowException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            if (ex is IOException && !(ex is FileNotFoundException) && ex.HResult == unchecked((int)0x80070070))
                throw new SshWorkspaceException("ARCHIVE_TOO_LARGE", "空间不足，无法解压压缩包。");
            if (ex is InvalidDataException) throw Invalid();
            throw new SshWorkspaceException("ARCHIVE_INVALID", "无法解压此压缩包，请检查文件是否损坏或包含不支持的条目。");
        }
    }
}
