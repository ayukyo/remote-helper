using System.Text;

namespace RemoteHelper;

/// <summary>
/// The single transport boundary for scripts executed on SSH targets.
/// Script text is LF-normalized before UTF-8 encoding, independent of the checkout's line endings.
/// </summary>
internal sealed class RemoteScript
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private RemoteScript(string text) => Text = text;

    internal string Text { get; }

    internal static RemoteScript Parse(string? source)
    {
        string text = NormalizeLf(source ?? string.Empty);
        if (text.Contains('\0')) throw new ArgumentException("Remote scripts cannot contain NUL characters.", nameof(source));
        return new RemoteScript(text);
    }

    internal static string NormalizeLf(string value) =>
        value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    internal byte[] ToUtf8Bytes() => Utf8.GetBytes(Text);

    internal string ToBase64() => Convert.ToBase64String(ToUtf8Bytes());
}
