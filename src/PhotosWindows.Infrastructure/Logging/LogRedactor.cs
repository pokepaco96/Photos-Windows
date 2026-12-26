using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PhotosWindows.Infrastructure.Logging;

/// <summary>
/// Removes folders and file names from log lines. The log never leaves the PC by itself, but people attach it to a bug
/// report, and the text of an I/O error carries the whole path of the photo. The kind of file and a short code stay, so
/// two lines about the same file can still be matched (the code changes every time the app starts).
/// </summary>
internal static partial class LogRedactor
{
    private static readonly byte[] Salt = RandomNumberGenerator.GetBytes(16);

    /// <summary>Names of message parameters that hold a file, a folder or something the user named.</summary>
    private static readonly HashSet<string> Personal = new(StringComparer.OrdinalIgnoreCase) { "File", "Path", "Folder", "Name", "Library", "Album" };

    public static string Message(string text, object? state)
    {
        if (state is IEnumerable<KeyValuePair<string, object?>> values)
        {
            foreach (var (key, value) in values)
            {
                if (Personal.Contains(key) && value?.ToString() is { Length: > 1 } personal) text = text.Replace(personal, Code(personal), StringComparison.Ordinal);
            }
        }

        return Paths(text);
    }

    public static string Paths(string text)
    {
        text = QuotedPath().Replace(text, m => m.Groups["q"].Value + Code(m.Groups["p"].Value) + m.Groups["q"].Value);
        text = SourceLine().Replace(text, m => " in " + Path.GetFileName(m.Groups["p"].Value.Replace('\\', '/')) + ":line ");
        return BarePath().Replace(text, m => Code(m.Value));
    }

    private static string Code(string value)
    {
        var hash = SHA256.HashData([.. Salt, .. Encoding.UTF8.GetBytes(value.TrimEnd().ToUpperInvariant())]);
        var extension = Extension().Match(value);
        return $"<{Convert.ToHexStringLower(hash.AsSpan(0, 3))}{(extension.Success ? extension.Value.TrimEnd().ToLowerInvariant() : string.Empty)}>";
    }

    // 'D:\a b\c.jpg', "\\nas\x" and '/home/x/y.jpg': up to the closing quote, spaces included. One before a letter is an
    // apostrophe of a name ('D:\Ann's photos\c.jpg'), not the end.
    [GeneratedRegex(@"(?<q>['""])(?<p>(?:[A-Za-z]:[\\/]|\\\\|/)(?:[^'""\r\n]|'(?=\p{L}))*)\k<q>")]
    private static partial Regex QuotedPath();

    // Stack frames of a build with symbols: keep the source file and the line, not where it was compiled.
    [GeneratedRegex(@" in (?<p>(?:[A-Za-z]:[\\/]|/)[^\r\n:]*\.cs):line ")]
    private static partial Regex SourceLine();

    // Without quotes there is no way to know where a path with spaces ends: everything up to a character that cannot be in one.
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:[A-Za-z]:\\|\\\\)(?:[^\r\n:*?""<>|']|'(?=\p{L}))+|(?<=[\s(])/(?:[^\s/:'""<>]+/)+[^\s:'""<>]*")]
    private static partial Regex BarePath();

    [GeneratedRegex(@"\.[A-Za-z0-9]{2,5}\s*$")]
    private static partial Regex Extension();
}
