using System.Diagnostics;

/// <summary>
/// Says when an operation has become clearly slower, on a PC nobody knows. What each one takes on the PC of
/// docs/PERFORMANCE.md is scaled by how long a fixed calculation takes here and there, and then multiplied by a wide margin:
/// it is meant to find the mistakes that make something many times slower (a query for each album instead of one for all
/// of them, a transaction for each photo), not a loss of 20 %. For that, "compare".
/// </summary>
internal static class PerformanceGuard
{
    /// <summary>What <see cref="Reference"/> takes on the PC where the times below were measured.</summary>
    private const double ReferenceThere = 22.5;

    /// <summary>Milliseconds there, and how many times as long it may take. The ones that use every processor have more margin.</summary>
    private static readonly (string Operation, double There, double Margin)[] Limits =
    [
        ("editor: move a control", 5.3, 7),
        ("viewer: open 12 MP, not cached", 45, 7),
        ("export: 12 MP edited and sharp", 163, 7),
        ("grid thumbnail of 12 MP", 11.3, 5),
        ("grid: read and group 50,000", 72, 5),
        ("next pending thumbnails of 50,000", 0.11, 20),
        ("search by name in 50,000", 2.3, 10),
        ("find similar in 50,000", 120, 7),
        ("list of 200 albums of 1,000, in 50,000", 18.5, 7),
        ("import 4,000 small photos in place", 1044, 10),
    ];

    public static async Task<int> RunAsync(string data, string work)
    {
        var scale = Math.Max(1, Reference() / ReferenceThere);
        var samples = await LabOperations.RunAsync(data, work, ["editor", "viewer", "export", "thumb", "grid", "pending", "search", "similar", "albums", "import"], [50_000], 5);
        var slow = 0;
        Console.WriteLine($"This PC takes {scale:0.0} times as long as the reference one.");
        Console.WriteLine("| Operation | Now (median) | Limit | |");
        Console.WriteLine("|---|---|---|---|");
        foreach (var (operation, there, margin) in Limits)
        {
            var now = Stats.Of(samples[operation].Ms).Median;
            var limit = there * margin * scale;
            if (now > limit) slow++;
            Console.WriteLine($"| {operation} | {now:0.0} ms | {limit:0} ms | {(now > limit ? "TOO SLOW" : "ok")} |");
        }

        return slow == 0 ? 0 : 1;
    }

    /// <summary>A calculation that has nothing to do with the app, one processor, the best of several times.</summary>
    private static double Reference()
    {
        var best = double.MaxValue;
        var values = new double[4096];
        for (var i = 0; i < values.Length; i++) values[i] = i;
        for (var round = 0; round < 12; round++)
        {
            var start = Stopwatch.GetTimestamp();
            for (var pass = 0; pass < 2000; pass++)
            {
                for (var i = 1; i < values.Length; i++) values[i] = values[i] * 0.999 + values[i - 1] * 0.001;
            }

            best = Math.Min(best, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }

        return values[^1] < 0 ? double.MaxValue : best; // the result is used, so the loop is not optimised away
    }
}
