namespace PhotosWindows.Domain;

public enum AssetSort
{
    CaptureDateAscending = 0,
    CaptureDateDescending = 1,
    ImportDateDescending = 2,
    FileNameAscending = 3,
    /// <summary>Manual order of a regular album.</summary>
    AlbumOrder = 4,
}

/// <summary>Built-in library scopes that map to sidebar sections.</summary>
public enum LibraryScope
{
    All = 0,
    Photos = 1,
    Videos = 2,
    Favorites = 3,
    RecentlyAdded = 4,
    Hidden = 5,
    RecentlyDeleted = 6,
    Edited = 7,
    WithLocation = 8,
    LivePhotos = 9,
    Raw = 10,
    /// <summary>Visible assets without GPS (linked from Places so they can be found and fixed).</summary>
    WithoutLocation = 11,
}

/// <summary>Combinable filter set used by the grid, the search page and smart albums.</summary>
public sealed record AssetQuery
{
    public LibraryScope Scope { get; init; } = LibraryScope.All;
    public string? Text { get; init; }
    public MediaType? MediaType { get; init; }
    public bool? Favorite { get; init; }
    public bool? Edited { get; init; }
    public bool? HasLocation { get; init; }
    public DateTime? From { get; init; }
    public DateTime? To { get; init; }
    public string? Camera { get; init; }
    public string? Lens { get; init; }
    public string? Format { get; init; }
    public IReadOnlyList<string> Keywords { get; init; } = [];
    public long? AlbumId { get; init; }
    /// <summary>Only photos with a face in this group (People).</summary>
    public long? PersonId { get; init; }
    public int? MinRating { get; init; }
    /// <summary>Optional bounding box: (minLat, minLon, maxLat, maxLon).</summary>
    public (double MinLat, double MinLon, double MaxLat, double MaxLon)? Area { get; init; }
    /// <summary>Restricts the result to these asset ids (e.g. the photos of a Places cluster).</summary>
    public IReadOnlyCollection<long>? Ids { get; init; }
    /// <summary>Rules of a smart album, combined (AND) with the other filters.</summary>
    public SmartAlbumDefinition? Smart { get; init; }
    public AssetSort Sort { get; init; } = AssetSort.CaptureDateDescending;
    public int? Limit { get; init; }
}

public enum SmartMatch
{
    All = 0,
    Any = 1,
}

public enum SmartField
{
    MediaType = 0,
    Favorite = 1,
    Keyword = 2,
    CaptureDate = 3,
    Camera = 4,
    Lens = 5,
    FileName = 6,
    Title = 7,
    Rating = 8,
    Edited = 9,
    HasLocation = 10,
    Album = 11,
    Format = 12,
    ImportDate = 13,
}

public enum SmartOperator
{
    Is = 0,
    IsNot = 1,
    Contains = 2,
    DoesNotContain = 3,
    Before = 4,
    After = 5,
    InLastDays = 6,
    GreaterOrEqual = 7,
    LessOrEqual = 8,
}

public sealed record SmartRule(SmartField Field, SmartOperator Operator, string Value);

public sealed record SmartAlbumDefinition(SmartMatch Match, IReadOnlyList<SmartRule> Rules)
{
    public static SmartAlbumDefinition Empty { get; } = new(SmartMatch.All, []);
}

/// <summary>Checks that a smart rule's value has the right shape for its field, so invalid rules are refused when saved.</summary>
public enum SmartRuleProblem
{
    MissingValue,
    NotTrueOrFalse,
    NotAMediaType,
    NotARating,
    NotAnAlbum,
    NotADayCount,
    NotADate,
    TooLong,
}

public static class SmartRuleValidator
{
    /// <summary>What is wrong with a rule, in English; null when it is valid.</summary>
    public static string? Validate(SmartRule rule) => Check(rule) switch
    {
        null => null,
        SmartRuleProblem.MissingValue => $"The rule for {rule.Field} needs a value.",
        SmartRuleProblem.NotTrueOrFalse => $"Use true or false for {rule.Field}.",
        SmartRuleProblem.NotAMediaType => "Use Photo or Video.",
        SmartRuleProblem.NotARating => "Rating must be a number from 0 to 5.",
        SmartRuleProblem.NotAnAlbum => "Album rules need an album id.",
        SmartRuleProblem.NotADayCount => "Enter a number of days.",
        SmartRuleProblem.NotADate => "Dates must use the format YYYY-MM-DD.",
        _ => "The value is too long.",
    };

    public static SmartRuleProblem? Check(SmartRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var v = rule.Value?.Trim() ?? string.Empty;
        if (v.Length == 0) return SmartRuleProblem.MissingValue;
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        switch (rule.Field)
        {
            case SmartField.Favorite or SmartField.Edited or SmartField.HasLocation:
                return v.ToLowerInvariant() is "true" or "false" or "1" or "0" or "yes" or "no" ? null : SmartRuleProblem.NotTrueOrFalse;
            case SmartField.MediaType:
                return Enum.TryParse<MediaType>(v, ignoreCase: true, out var type) && Enum.IsDefined(type) ? null : SmartRuleProblem.NotAMediaType;
            case SmartField.Rating:
                return int.TryParse(v, System.Globalization.NumberStyles.Integer, ci, out var r) && r is >= 0 and <= 5 ? null : SmartRuleProblem.NotARating;
            case SmartField.Album:
                return long.TryParse(v, System.Globalization.NumberStyles.Integer, ci, out _) ? null : SmartRuleProblem.NotAnAlbum;
            case SmartField.CaptureDate or SmartField.ImportDate:
                if (rule.Operator == SmartOperator.InLastDays)
                {
                    return int.TryParse(v, System.Globalization.NumberStyles.Integer, ci, out var d) && d is > 0 and <= 100_000 ? null : SmartRuleProblem.NotADayCount;
                }

                return DateTime.TryParseExact(v, "yyyy-MM-dd", ci, System.Globalization.DateTimeStyles.None, out _) ? null : SmartRuleProblem.NotADate;
            default:
                return v.Length <= LibraryRules.MaxNameLength ? null : SmartRuleProblem.TooLong;
        }
    }
}
