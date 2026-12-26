using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Duplicates;
using PhotosWindows.Application.Library;
using PhotosWindows.Application.Maintenance;
using PhotosWindows.Application.Organization;
using PhotosWindows.Domain;
using PhotosWindows.Imaging;
using PhotosWindows.Infrastructure;
using PhotosWindows.Infrastructure.Settings;

/// <summary>
/// Catalog benchmark: a synthetic catalog of N rows (no files, no personal data) and the operations the app runs on it
/// (grid query, background polling, duplicates, emptying the trash, clearing the cache, album order, verification).
/// Uses public services only, so the same file measures an older checkout for a before/after comparison.
/// </summary>
internal static class CatalogBench
{
    public static async Task RunAsync(int items, string work, string? report)
    {
        Directory.CreateDirectory(work);
        var root = Path.Combine(work, "catalog-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddPhotosWindowsCore(new DefaultAppPaths(Path.Combine(root, "appdata")));
        services.AddPhotosWindowsImaging();
        await using var provider = services.BuildServiceProvider();
        var ct = CancellationToken.None;
        var libraries = provider.GetRequiredService<LibraryManager>();
        var library = await libraries.CreateAsync(root, "Bench", ct);
        var assets = provider.GetRequiredService<IAssetRepository>();
        var organization = provider.GetRequiredService<OrganizationService>();
        var results = new List<(string Name, double Ms, string Note)>();

        async Task Measure(string name, int runs, Func<Task<string>> action)
        {
            var times = new List<double>();
            var note = "";
            for (var i = 0; i < runs; i++)
            {
                var sw = Stopwatch.StartNew();
                note = await action();
                times.Add(sw.Elapsed.TotalMilliseconds);
            }

            times.Sort();
            results.Add((name, times[times.Count / 2], note));
            Console.WriteLine($"{name,-34} {times[times.Count / 2],10:0.00} ms   {note}");
        }

        await Fill(library.DatabasePath, items);
        Console.WriteLine($"items: {items:N0}");

        await Measure("grid query (all)", 7, async () => (await assets.QueryAsync(new AssetQuery(), ct)).Count.ToString(CultureInfo.InvariantCulture));
        await Measure("1,000 x GetAsync", 5, async () =>
        {
            for (var i = 1; i <= 1000; i++) await assets.GetAsync(i, ct);
            return "";
        });
        await Measure("statistics (polled every 3 s)", 15, async () => (await assets.GetStatisticsAsync(ct)).PendingThumbnails.ToString(CultureInfo.InvariantCulture));
        await Measure("unhashed photos (every 10 s)", 15, async () => (await assets.GetPhotosWithoutPerceptualHashAsync(100_000, ct)).Count.ToString(CultureInfo.InvariantCulture));
        await Measure("500 x SetThumbnailState", 3, async () =>
        {
            for (var i = 1; i <= 500; i++) await assets.SetThumbnailStateAsync(i, ThumbnailState.Ready, ct);
            return "";
        });
        await Measure("find duplicates (similar)", 3, async () =>
        {
            var before = GC.GetTotalAllocatedBytes();
            var groups = await provider.GetRequiredService<DuplicateService>().FindAsync(true, DuplicateService.DefaultSimilarityThreshold, ct);
            return $"{groups.Count} groups, {(GC.GetTotalAllocatedBytes() - before) / 1048576.0:0} MiB allocated";
        });

        var albumIds = Enumerable.Range(1, Math.Min(items, 2000)).Select(i => (long)i).ToList();
        var album = await organization.CreateAlbumAsync("Album", null, albumIds, ct);
        await Measure("move 1 photo in a 2,000 album", 5, async () =>
        {
            await organization.MoveInAlbumAsync(album, 1000, 10, ct);
            await organization.MoveInAlbumAsync(album, 1000, 999, ct);
            return "2 moves";
        });

        await Measure("clear thumbnail cache", 1, async () =>
        {
            await libraries.ClearCacheAsync(ct);
            return "";
        });

        await Measure("verify, every file missing", 1, async () =>
        {
            var r = await provider.GetRequiredService<LibraryMaintenanceService>().VerifyAsync(false, null, ct);
            return $"{r.MissingFiles.Count} missing";
        });

        var trash = Enumerable.Range(1, items / 2).Select(i => (long)i).ToList();
        await organization.MoveToTrashAsync(trash, ct);
        await Measure("plan emptying half the library", 1, async () => $"{(await organization.PlanPermanentDeletionAsync(trash, false, ct)).Files.Count} files");
        var plan = await organization.PlanPermanentDeletionAsync(trash, false, ct);
        await Measure("empty half the library", 1, async () => $"{(await organization.DeletePermanentlyAsync(plan, ct)).AssetsRemoved} removed");

        if (report is not null)
        {
            await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { items, results = results.Select(r => new { r.Name, r.Ms, r.Note }) }, new JsonSerializerOptions { WriteIndented = true }));
        }

        libraries.Close();
    }

    /// <summary>Rows written straight to the catalog: what matters here is reading them back through the app's services.</summary>
    private static async Task Fill(string database, int items)
    {
        await using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        await c.OpenAsync();
        await using var t = (SqliteTransaction)await c.BeginTransactionAsync();
        await using var asset = c.CreateCommand();
        asset.Transaction = t;
        asset.CommandText = """
            INSERT INTO assets (id, uid, media_type, capture_local, capture_offset_min, date_source, imported_utc, file_modified_utc, pixel_width, pixel_height,
                orientation, duration_ms, file_name, format, file_size, camera_make, camera_model, latitude, longitude, thumb_state, phash)
            VALUES ($id, $uid, $type, $capture, 60, 1, $imported, $imported, 4032, 3024, 6, $duration, $name, $format, 2500000, 'QA', 'QA Cam 1', $lat, $lon, 1, $phash)
            """;
        await using var file = c.CreateCommand();
        file.Transaction = t;
        file.CommandText = """
            INSERT INTO asset_files (asset_id, role, storage_mode, stored_path, stored_path_key, size_bytes, sha256, file_modified_utc, format, is_available, last_verified_utc)
            VALUES ($id, 0, 0, $path, $key, 2500000, $sha, $imported, $format, 1, $imported)
            """;
        var random = new Random(7);
        var start = new DateTime(2014, 1, 1, 9, 0, 0);
        ulong previous = 0;
        void Set(SqliteCommand cmd, string name, object? value)
        {
            if (cmd.Parameters.Contains(name)) cmd.Parameters[name].Value = value ?? DBNull.Value;
            else cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        for (var i = 1; i <= items; i++)
        {
            var video = i % 15 == 0;
            // 3 % near duplicates (a burst): a couple of bits away from the previous photo.
            var hash = i % 33 == 0 ? previous ^ (1UL << random.Next(64)) ^ (1UL << random.Next(64)) : (ulong)random.NextInt64(long.MinValue, long.MaxValue);
            previous = hash;
            var capture = start.AddMinutes(i * 700.0);
            var path = $"Z:\\qa\\{i / 400:0000}\\IMG_{i:000000}.HEIC";
            const string Utc = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";
            Set(asset, "$id", i);
            Set(asset, "$uid", new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10).ToString("D"));
            Set(asset, "$type", video ? 1 : 0);
            Set(asset, "$capture", capture.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture));
            Set(asset, "$imported", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(i).ToString(Utc, CultureInfo.InvariantCulture));
            Set(asset, "$duration", video ? 12_000 : null);
            Set(asset, "$name", $"IMG_{i:000000}.{(video ? "MOV" : "HEIC")}");
            Set(asset, "$format", video ? "MOV" : "HEIC");
            Set(asset, "$lat", i % 2 == 0 ? 40 + random.NextDouble() : null);
            Set(asset, "$lon", i % 2 == 0 ? -3 - random.NextDouble() : null);
            Set(asset, "$phash", video ? null : unchecked((long)hash));
            await asset.ExecuteNonQueryAsync();
            Set(file, "$id", i);
            Set(file, "$path", path);
            Set(file, "$key", path.ToUpperInvariant());
            Set(file, "$sha", i.ToString("x64", CultureInfo.InvariantCulture));
            Set(file, "$imported", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToString(Utc, CultureInfo.InvariantCulture));
            Set(file, "$format", video ? "MOV" : "HEIC");
            await file.ExecuteNonQueryAsync();
        }

        await t.CommitAsync();
    }
}
