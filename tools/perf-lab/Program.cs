using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

// Performance lab. Synthetic data only.
//
//   dotnet run -c Release --project tools/perf-lab -- run --data D:\lab\data --work D:\lab\work [--ops editor,grid] [--items 4000,50000,100000] [--reps 7] [--json out.json]
//   dotnet run -c Release --project tools/perf-lab -- compare --before old\PerfLab.exe --after new\PerfLab.exe --data D:\lab\data --work D:\lab\work [--rounds 5] [--ops ...] [--json out.json]
//   dotnet run -c Release --project tools/perf-lab -- guard --data D:\lab\data --work D:\lab\work
//
// "compare" alternates both programs (one process each time, and each round starts with the other one), so what the PC is
// doing meanwhile affects both the same. Every sample counts: median, 95th percentile and range.
// "guard" is for GitHub Actions: it fails when something takes several times longer than it should (PerformanceGuard).
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture; // the operations are found by their names, with numbers in them
var options = new Dictionary<string, string>(StringComparer.Ordinal);
for (var i = 1; i < args.Length; i++)
{
    if (args[i].StartsWith("--", StringComparison.Ordinal)) options[args[i][2..]] = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : "true";
}

string Required(string name) => options.TryGetValue(name, out var v) ? v : throw new ArgumentException($"--{name} is needed");
int Number(string name, int fallback) => options.TryGetValue(name, out var v) ? int.Parse(v, CultureInfo.InvariantCulture) : fallback;
var sizes = options.TryGetValue("items", out var counts) ? counts.Split(',').Select(n => int.Parse(n, CultureInfo.InvariantCulture)).ToArray() : [50_000];
var ops = options.TryGetValue("ops", out var list) ? list.Split(',') : [];

switch (args.Length > 0 ? args[0] : "")
{
    case "run":
    {
        var samples = await LabOperations.RunAsync(Required("data"), Required("work"), ops, sizes, Number("reps", 7));
        foreach (var (name, m) in samples) Console.WriteLine($"{name,-44} {Stats.Of(m.Ms)}; {Stats.Of(m.AllocatedMb).Median:0.00} MB, stopped {m.PausedMs.Average():0.00} ms");
        if (options.TryGetValue("json", out var json)) await File.WriteAllTextAsync(json, JsonSerializer.Serialize(samples));
        break;
    }

    case "compare":
        await CompareAsync();
        break;
    case "guard":
        return await PerformanceGuard.RunAsync(Required("data"), Required("work"));
    default:
        Console.Error.WriteLine("usage: run | compare | guard (see Program.cs)");
        return 2;
}

return 0;

async Task CompareAsync()
{
    var work = Required("work");
    Directory.CreateDirectory(work);
    var programs = new[] { ("before", Required("before")), ("after", Required("after")) };
    var all = new Dictionary<string, Dictionary<string, Measured>>(StringComparer.Ordinal) { ["before"] = [], ["after"] = [] };
    for (var round = 0; round < Number("rounds", 5); round++)
    {
        foreach (var (label, exe) in round % 2 == 0 ? programs : programs.Reverse())
        {
            var json = Path.Combine(work, $"round-{round}-{label}.json");
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true };
            foreach (var a in new[] { "run", "--data", Required("data"), "--work", Path.Combine(work, label), "--items", string.Join(',', sizes), "--reps", Number("reps", 5).ToString(CultureInfo.InvariantCulture), "--json", json }) start.ArgumentList.Add(a);
            if (ops.Length > 0)
            {
                start.ArgumentList.Add("--ops");
                start.ArgumentList.Add(string.Join(',', ops));
            }

            using var process = Process.Start(start)!;
            await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new InvalidOperationException($"{label} ended with code {process.ExitCode}");
            foreach (var (name, m) in JsonSerializer.Deserialize<Dictionary<string, Measured>>(await File.ReadAllTextAsync(json))!)
            {
                if (!all[label].TryGetValue(name, out var into)) all[label][name] = into = new Measured([], [], []);
                into.Ms.AddRange(m.Ms);
                into.AllocatedMb.AddRange(m.AllocatedMb);
                into.PausedMs.AddRange(m.PausedMs);
            }
        }

        Console.Error.WriteLine($"round {round + 1} done");
    }

    var rows = all["after"].Keys.Where(all["before"].ContainsKey).Select(name => (Name: name, Before: Stats.Of(all["before"][name].Ms), After: Stats.Of(all["after"][name].Ms))).ToList();
    Console.WriteLine("| Operation | Before: median (p95, range) | After: median (p95, range) | Change | n |");
    Console.WriteLine("|---|---|---|---|---|");
    foreach (var (name, before, after) in rows)
    {
        Console.WriteLine($"| {name} | {before} | {after} | {(after.Median / before.Median - 1) * 100:+0;-0;0} % | {before.Count}+{after.Count} |");
    }

    Console.WriteLine();
    Console.WriteLine("| Operation | Memory asked for, MB: before → after | Stopped by the garbage collector, ms: before → after |");
    Console.WriteLine("|---|---|---|");
    foreach (var name in rows.Select(r => r.Name))
    {
        var (b, a) = (all["before"][name], all["after"][name]);
        Console.WriteLine($"| {name} | {Stats.Of(b.AllocatedMb).Median:0.0} → {Stats.Of(a.AllocatedMb).Median:0.0} | {b.PausedMs.Average():0.00} → {a.PausedMs.Average():0.00} |");
    }

    if (options.TryGetValue("json", out var report))
    {
        await File.WriteAllTextAsync(report, JsonSerializer.Serialize(rows.Select(r => new { r.Name, r.Before, r.After, BeforeSamples = all["before"][r.Name], AfterSamples = all["after"][r.Name] }), new JsonSerializerOptions { WriteIndented = true }));
    }
}

internal sealed record Stats(double Median, double P95, double Min, double Max, int Count)
{
    public static Stats Of(IReadOnlyCollection<double> samples)
    {
        var s = samples.Order().ToArray();
        var median = s.Length % 2 == 1 ? s[s.Length / 2] : (s[s.Length / 2 - 1] + s[s.Length / 2]) / 2;
        return new Stats(median, s[(int)Math.Ceiling(s.Length * 0.95) - 1], s[0], s[^1], s.Length);
    }

    public override string ToString()
    {
        static string F(double v) => v.ToString(v < 10 ? "0.00" : v < 100 ? "0.0" : "0", CultureInfo.InvariantCulture);
        return $"{F(Median)} ms ({F(P95)}, {F(Min)}–{F(Max)})";
    }
}
