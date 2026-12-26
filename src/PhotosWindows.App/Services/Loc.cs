using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Windows.ApplicationModel.Resources;

namespace PhotosWindows.App.Services;

/// <summary>Localised strings from Strings/&lt;lang&gt;/Resources.resw (en-US, es-ES). Missing keys fall back to the key itself.</summary>
public static class Loc
{
    private static readonly Lazy<ResourceLoader?> Loader = new(() =>
    {
        try
        {
            return new ResourceLoader();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or FileNotFoundException)
        {
            return null;
        }
    });

    /// <summary>Those already asked for: the language is that of the start, and each tile of the grid asks for its own again.</summary>
    private static readonly ConcurrentDictionary<string, string> Known = new(StringComparer.Ordinal);

    public static string Get(string key) => Known.GetOrAdd(key, static k => Find(k));

    private static string Find(string key)
    {
        try
        {
            var value = Loader.Value?.GetString(key);
            return string.IsNullOrEmpty(value) ? key : value;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return key;
        }
    }

    public static string Format(string key, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, Get(key), args);

    /// <summary>A text that says how many: <paramref name="key"/>_One for 1, <paramref name="key"/>_Many otherwise.</summary>
    public static string Count(string key, int count) => Format(count == 1 ? key + "_One" : key + "_Many", count);
}
