using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace PhotosWindows.Integration.Tests;

/// <summary>
/// Every text the user sees, or a screen reader says, exists in both languages. Reads the XAML and the string resources of the
/// app: a new control with a text only in English fails here.
/// </summary>
public sealed partial class LocalizedTextTests
{
    private static readonly XName Uid = XName.Get("Uid", "http://schemas.microsoft.com/winfx/2006/xaml");

    /// <summary>Attributes with a text, and how their resource is written after the Uid.</summary>
    private static readonly Dictionary<string, string> Texts = new[]
    {
        "Text", "Content", "Header", "PlaceholderText", "Label", "Title", "Message", "Description", "OnContent", "OffContent", "PrimaryButtonText", "SecondaryButtonText", "CloseButtonText",
    }.ToDictionary(n => n, n => n).Concat(new Dictionary<string, string>
    {
        ["AutomationProperties.Name"] = "[using:Microsoft.UI.Xaml.Automation]AutomationProperties.Name",
        ["AutomationProperties.HelpText"] = "[using:Microsoft.UI.Xaml.Automation]AutomationProperties.HelpText",
        ["ToolTipService.ToolTip"] = "[using:Microsoft.UI.Xaml.Controls]ToolTipService.ToolTip",
    }).ToDictionary();

    /// <summary>The same in every language.</summary>
    private static readonly string[] Names = ["Photos Windows", "RAW"];

    [GeneratedRegex(@"\p{L}{2}")]
    private static partial Regex Word();

    /// <summary>A text written in the code instead of taken from the resources.</summary>
    [GeneratedRegex("""(?:SetName\([^,;]+, |SetHelpText\([^,;]+, |\b(?:Text|Content|Header|Title|PlaceholderText|Message|PrimaryButtonText|CloseButtonText) = )"[^"{]*\p{L}{2}""")]
    private static partial Regex WrittenInCode();

    [GeneratedRegex("""Loc\.(?<method>Get|Format|Count)\("(?<key>\w+)"(?<rest>.)""")]
    private static partial Regex UsedInCode();

    private static string App()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PhotosWindows.sln"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Repository root not found."), "src", "PhotosWindows.App");
    }

    private static Dictionary<string, string> Resources(string language) =>
        XDocument.Load(Path.Combine(App(), "Strings", language, "Resources.resw")).Root!.Elements("data").ToDictionary(d => d.Attribute("name")!.Value, d => d.Element("value")!.Value);

    private static IEnumerable<(string File, string Text)> Sources(string pattern) => Directory.EnumerateFiles(App(), pattern, SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(App(), f).Replace('\\', '/'))
        .Where(f => !f.StartsWith("bin/", StringComparison.Ordinal) && !f.StartsWith("obj/", StringComparison.Ordinal))
        .Select(f => (f, File.ReadAllText(Path.Combine(App(), f))));

    /// <summary>What is wrong in a piece of XAML, for the texts of <paramref name="resources"/>.</summary>
    private static IEnumerable<string> Untranslated(string file, string xaml, IReadOnlyDictionary<string, string> resources)
    {
        foreach (var element in XDocument.Parse(xaml).Descendants())
        {
            var uid = element.Attribute(Uid)?.Value;
            var who = $"{file}: {element.Name.LocalName} {uid}";
            if (uid is not null && !resources.Keys.Any(k => k.StartsWith(uid + ".", StringComparison.Ordinal))) yield return $"{who} has no resources";
            foreach (var attribute in element.Attributes())
            {
                var text = attribute.Value;
                if (!Texts.TryGetValue(attribute.Name.LocalName, out var property) || text.StartsWith('{') || !Word().IsMatch(text) || Names.Contains(text.Trim())) continue;
                if (uid is null || !resources.ContainsKey($"{uid}.{property}")) yield return $"{who} {attribute.Name.LocalName}=\"{text}\"";
            }

            // Written between the tags: <x:String>Light</x:String>.
            foreach (var text in element.Nodes().OfType<XText>().Select(t => t.Value.Trim()))
            {
                if (Word().IsMatch(text) && !Names.Contains(text)) yield return $"{who} \"{text}\"";
            }
        }
    }

    [Fact]
    public void Every_text_of_the_pages_has_a_resource()
    {
        var resources = Resources("es-ES");
        Assert.Empty(Sources("*.xaml").SelectMany(s => Untranslated(s.File, s.Text, resources)));
    }

    [Fact]
    public void A_new_text_only_in_English_is_found()
    {
        const string start = """<Page xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">""";
        string[] Check(string xaml) => Untranslated("New.xaml", $"{start}{xaml}</Page>", Resources("es-ES")).ToArray();
        Assert.Empty(Check("""<Button x:Uid="Edit_FlipH" AutomationProperties.Name="Flip horizontally" ToolTipService.ToolTip="Flip horizontally" /><TextBlock Text="{x:Bind Title}" /><TextBlock Text="2 × 3" />"""));
        Assert.Single(Check("""<Button AutomationProperties.Name="Send" />"""));
        Assert.Single(Check("""<Button x:Uid="Edit_FlipH" Content="Flip" />"""));
        Assert.Single(Check("""<Button x:Uid="Nothing_Here" />"""));
        Assert.Single(Check("""<x:String>Light</x:String>"""));
    }

    [Fact]
    public void The_code_takes_its_texts_from_the_resources()
    {
        Assert.Matches(WrittenInCode(), """AutomationProperties.SetName(box, "Crop corner");""");
        Assert.Matches(WrittenInCode(), """new TextBlock { Text = "Nothing here" }""");
        Assert.DoesNotMatch(WrittenInCode(), """AutomationProperties.SetName(box, Loc.Get("Crop_Area"));""");
        Assert.Empty(Sources("*.cs").SelectMany(s => WrittenInCode().Matches(s.Text).Select(m => $"{s.File}: {m.Value}")));
    }

    /// <summary>The services say these things in English; the app looks for their text by name.</summary>
    [Theory]
    [InlineData("en-US")]
    [InlineData("es-ES")]
    public void Everything_the_services_say_has_a_text(string language)
    {
        static IEnumerable<string> Constants(Type type) => type.GetFields().Where(f => f.IsLiteral).Select(f => f.Name);
        var wanted = Enum.GetNames<PhotosWindows.Application.Common.UserError>().Select(n => "UserError_" + n)
            .Concat(Enum.GetNames<PhotosWindows.Application.Library.LibraryOpenError>().Select(n => "LibraryError_" + n))
            .Concat(Constants(typeof(PhotosWindows.Application.Import.ImportMessages)).Select(n => "ImportMessage_" + n))
            .Concat(Constants(typeof(PhotosWindows.Application.Backup.BackupProblems)).Select(n => "BackupProblem_" + n));
        Assert.Empty(wanted.Except(Resources(language).Keys));
    }

    [Fact]
    public void Both_languages_have_the_same_texts_and_every_one_used_in_the_code_exists()
    {
        var (es, en) = (Resources("es-ES"), Resources("en-US"));
        Assert.Equal(en.Keys.Order(), es.Keys.Order());
        // {0}, {1}… are the same in both: a missing one loses a number, an extra one is an error when it is shown.
        Assert.Empty(en.Where(t => !Holes(t.Value).SetEquals(Holes(es[t.Key]))).Select(t => t.Key));
        static HashSet<string> Holes(string text) => Regex.Matches(text, @"\{\d").Select(m => m.Value).ToHashSet();

        // One photo, several photos: neither goes without the other.
        Assert.DoesNotContain(en.Keys, k => k.EndsWith("_One", StringComparison.Ordinal) && !en.ContainsKey(k[..^4] + "_Many"));

        var missing = from s in Sources("*.cs")
                      from Match m in UsedInCode().Matches(s.Text)
                      let key = m.Groups["key"].Value
                      let built = m.Groups["rest"].Value == " " // "Scope_" + name
                      where built ? !en.Keys.Any(k => k.StartsWith(key, StringComparison.Ordinal))
                          : m.Groups["method"].Value == "Count" ? !en.ContainsKey(key + "_One")
                          : !en.ContainsKey(key)
                      select $"{s.File}: {key}";
        Assert.Empty(missing);
    }
}
