using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RemoteHelper;

internal sealed record ReleaseUpdateInfo(string Status, string CurrentVersion, string? LatestVersion, string? ReleaseUrl);

/// <summary>
/// Read-only release metadata check. It never downloads or executes a release asset.
/// </summary>
internal static class ReleaseUpdater
{
    public const string Available = "available";
    public const string UpToDate = "up_to_date";
    public const string Unavailable = "unavailable";
    public const string LatestReleaseApi = "https://api.github.com/repos/ayukyo/remote-helper/releases/latest";
    public const string ReleaseTagBase = Backend.ProjectUrl + "/releases/tag/";
    private const int MaxResponseBytes = 256 * 1024;
    private static readonly Regex VersionPattern = new(
        @"^[vV]?(?<major>0|[1-9]\d{0,8})\.(?<minor>0|[1-9]\d{0,8})\.(?<patch>0|[1-9]\d{0,8})(?:-(?<pre>[0-9A-Za-z.-]+))?$",
        RegexOptions.CultureInvariant);
    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RemoteHelper", Backend.AppVersion));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    /// <summary>Fetch only the official latest-release metadata; no token and no credentials.</summary>
    public static string FetchLatestReleaseJson(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
        using HttpResponseMessage response = Client.Send(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length > MaxResponseBytes)
            throw new InvalidDataException("Release metadata is too large.");
        using Stream stream = response.Content.ReadAsStream(cancellationToken);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes) throw new InvalidDataException("Release metadata is too large.");
            buffer.Write(chunk, 0, read);
        }
        return new UTF8Encoding(false, true).GetString(buffer.ToArray());
    }

    public static ReleaseUpdateInfo UnavailableResult(string currentVersion)
    {
        string current = TryParseVersion(currentVersion, out ParsedVersion parsed) ? parsed.Display : currentVersion.Trim();
        return new ReleaseUpdateInfo(Unavailable, current, null, null);
    }

    public static ReleaseUpdateInfo Evaluate(string json, string currentVersion)
    {
        if (!TryParseVersion(currentVersion, out ParsedVersion current))
            return UnavailableResult(currentVersion);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return UnavailableResult(current.Display);
            foreach (string flag in new[] { "draft", "prerelease" })
            {
                if (!root.TryGetProperty(flag, out JsonElement value)) continue;
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return UnavailableResult(current.Display);
                if (value.ValueKind == JsonValueKind.True) return UnavailableResult(current.Display);
            }
            if (!root.TryGetProperty("tag_name", out JsonElement tag) || tag.ValueKind != JsonValueKind.String)
                return UnavailableResult(current.Display);
            string? rawTag = tag.GetString();
            if (string.IsNullOrWhiteSpace(rawTag) || rawTag.Length > 128 || rawTag != rawTag.Trim())
                return UnavailableResult(current.Display);
            if (!TryParseVersion(rawTag, out ParsedVersion latest)) return UnavailableResult(current.Display);
            if (latest.CompareTo(current) > 0)
            {
                string url = ReleaseTagBase + Uri.EscapeDataString(rawTag);
                return new ReleaseUpdateInfo(Available, current.Display, latest.Display, url);
            }
            return new ReleaseUpdateInfo(UpToDate, current.Display, latest.Display, null);
        }
        catch (JsonException)
        {
            return UnavailableResult(current.Display);
        }
    }

    private static bool TryParseVersion(string? value, out ParsedVersion version)
    {
        version = default!;
        if (string.IsNullOrEmpty(value)) return false;
        Match match = VersionPattern.Match(value);
        if (!match.Success) return false;
        if (!int.TryParse(match.Groups["major"].Value, out int major) ||
            !int.TryParse(match.Groups["minor"].Value, out int minor) ||
            !int.TryParse(match.Groups["patch"].Value, out int patch)) return false;
        string? pre = match.Groups["pre"].Success ? match.Groups["pre"].Value : null;
        if (pre is not null)
        {
            foreach (string identifier in pre.Split('.'))
            {
                if (identifier.Length == 0) return false;
                bool numeric = identifier.All(char.IsAsciiDigit);
                if (numeric && identifier.Length > 1 && identifier[0] == '0') return false;
                if (numeric && !int.TryParse(identifier, out _)) return false;
            }
        }
        version = new ParsedVersion(major, minor, patch, pre,
            $"{major}.{minor}.{patch}" + (pre is null ? "" : "-" + pre));
        return true;
    }

    private sealed record ParsedVersion(int Major, int Minor, int Patch, string? Pre, string Display) : IComparable<ParsedVersion>
    {
        public int CompareTo(ParsedVersion? other)
        {
            if (other is null) return 1;
            int core = Major.CompareTo(other.Major);
            if (core == 0) core = Minor.CompareTo(other.Minor);
            if (core == 0) core = Patch.CompareTo(other.Patch);
            if (core != 0) return core;
            if (Pre is null) return other.Pre is null ? 0 : 1;
            if (other.Pre is null) return -1;
            string[] left = Pre.Split('.');
            string[] right = other.Pre.Split('.');
            for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
            {
                bool leftNumeric = left[i].All(char.IsAsciiDigit);
                bool rightNumeric = right[i].All(char.IsAsciiDigit);
                int compared;
                if (leftNumeric && rightNumeric) compared = int.Parse(left[i]).CompareTo(int.Parse(right[i]));
                else if (leftNumeric != rightNumeric) compared = leftNumeric ? -1 : 1;
                else compared = string.CompareOrdinal(left[i], right[i]);
                if (compared != 0) return compared;
            }
            return left.Length.CompareTo(right.Length);
        }
    }
}
