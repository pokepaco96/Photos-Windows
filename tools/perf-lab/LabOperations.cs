using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Duplicates;
using PhotosWindows.Application.Export;
using PhotosWindows.Application.Import;
using PhotosWindows.Application.Library;
using PhotosWindows.Application.People;
using PhotosWindows.Application.Thumbnails;
using PhotosWindows.Domain;
using PhotosWindows.Imaging;
using PhotosWindows.Infrastructure;
using PhotosWindows.Infrastructure.Settings;
using SkiaSharp;

/// <summary>For each repetition: how long it took, the memory it asked .NET for, and how long the garbage collector stopped it.</summary>
internal sealed record Measured(List<double> Ms, List<double> AllocatedMb, List<double> PausedMs);

/// <summary>Each operation is what somebody waits for, from beginning to end, and not one function on its own.</summary>
internal static class LabOperations
{
    private static readonly EditRecipe Edit = EditRecipe.Identity with { Exposure = 0.5, Contrast = 0.3, Shadows = 0.2, Highlights = -0.2, Saturation = 0.2, Vibrance = 0.2, Brightness = 0.1, Temperature = 0.1 };
    private static readonly EditRecipe EditedSharp = EditRecipe.Identity with { Exposure = 0.5, Contrast = 0.3, Shadows = 0.2, Saturation = 0.2, Sharpness = 0.5, Vignette = 0.3 };
    private static readonly Dictionary<string, Measured> Samples = new(StringComparer.Ordinal);
    private static readonly CancellationToken None = CancellationToken.None;

    public static async Task<Dictionary<string, Measured>> RunAsync(string data, string work, string[] ops, int[] sizes, int reps)
    {
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(work);
        bool Wanted(string op) => ops.Length == 0 || ops.Contains(op, StringComparer.Ordinal);
        if (Wanted("editor") || Wanted("viewer") || Wanted("export") || Wanted("strip") || Wanted("thumb")) await ImagesAsync(data, Wanted, reps);
        if (Wanted("grid") || Wanted("pending") || Wanted("albums") || Wanted("similar") || Wanted("search"))
        {
            foreach (var items in sizes) await CatalogAsync(work, Wanted, items, reps);
        }

        if (Wanted("people")) await PeopleAsync(work, reps);
        if (Wanted("import")) await ImportAsync(data, work, Math.Max(3, reps / 2));
        if (Wanted("thumbs")) await ThumbnailsAsync(data, work, Math.Max(3, reps / 2));
        if (Wanted("exports")) await ExportsAsync(data, work, Math.Max(3, reps / 2));
        if (Wanted("tiles")) await TilesAsync(data, work, reps);
        return Samples;
    }

    private static async Task Measure(string name, int warmUp, int reps, Func<Task> action, Func<Task>? before = null)
    {
        for (var i = -warmUp; i < reps; i++)
        {
            if (before is not null) await before();
            var start = Mark.Now;
            await action();
            if (i >= 0) Add(name, start);
        }
    }

    // ---------------- Images ----------------

    private static async Task ImagesAsync(string data, Func<string, bool> wanted, int reps)
    {
        var jpeg = TwelveMegapixels(data);
        var renderer = new SkiaImageRenderer([]);
        if (wanted("editor"))
        {
            var small = await renderer.DecodeOrientedAsync(jpeg, FormatFamily.Jpeg, 1600, None);
            await Measure("editor: move a control", 10, reps * 3, async () =>
            {
#if LAB_BEFORE
                // The preview went to the screen as a JPEG that WinUI decoded again.
                Decode((await renderer.RenderAsync(small, Edit, 1600, EncodeOptions.PreviewJpeg, None)).Encoded);
#else
                Show(await renderer.RenderPixelsAsync(small, Edit, 1600, None));
#endif
            });
        }

        if (wanted("viewer"))
        {
            await Measure("viewer: open 12 MP, not cached", 2, reps, async () =>
            {
#if LAB_BEFORE
                Decode((await renderer.RenderAsync(jpeg, FormatFamily.Jpeg, EditRecipe.Identity, 2048, EncodeOptions.ThumbnailJpeg, None)).Encoded);
#else
                Show(await renderer.RenderPixelsAsync(jpeg, FormatFamily.Jpeg, EditRecipe.Identity, 2048, None)); // the copy for the cache is made later
#endif
            });
        }

        if (wanted("export"))
        {
            await Measure("export: 12 MP edited and sharp", 1, Math.Max(3, reps), () => renderer.RenderAsync(jpeg, FormatFamily.Jpeg, EditedSharp, null, EncodeOptions.PreviewJpeg, None));
        }

        if (wanted("strip"))
        {
            // A panorama cut from a photo: all its width and a fifth of the height.
            var strip = EditRecipe.Identity with { Crop = new NormalizedRect(0, 0.4, 1, 0.2) };
            await Measure("viewer size of a wide strip of 12 MP", 2, reps, () => renderer.RenderAsync(jpeg, FormatFamily.Jpeg, strip, 2048, EncodeOptions.PreviewJpeg, None));
            await Measure("grid thumbnail of a wide strip of 12 MP", 2, reps, () => renderer.RenderAsync(jpeg, FormatFamily.Jpeg, strip, 360, EncodeOptions.ThumbnailJpeg, None));
        }

        if (wanted("thumb")) await Measure("grid thumbnail of 12 MP", 3, reps * 2, () => renderer.RenderAsync(jpeg, FormatFamily.Jpeg, EditRecipe.Identity, 360, EncodeOptions.ThumbnailJpeg, None));
    }

#if LAB_BEFORE
    private static void Decode(byte[] jpeg)
    {
        using var bitmap = SKBitmap.Decode(jpeg);
        if (bitmap is null) throw new InvalidOperationException("The preview could not be read back.");
    }
#else
    private static readonly byte[] Screen = GC.AllocateUninitializedArray<byte>(2048 * 2048 * 4);

    /// <summary>What a WriteableBitmap needs: the pixels copied into it.</summary>
    private static void Show(RasterImage picture) => picture.Pixels.CopyTo(Screen, 0);
#endif

    private static string TwelveMegapixels(string data)
    {
        var path = Path.Combine(data, "12mp.jpg");
        if (File.Exists(path)) return path;
        using var bitmap = new SKBitmap(4032, 3024);
        var random = new Random(1);
        using (var canvas = new SKCanvas(bitmap))
        {
            using var paint = new SKPaint { IsAntialias = true };
            canvas.Clear(SKColors.SkyBlue);
            for (var i = 0; i < 900; i++)
            {
                paint.Color = new SKColor((uint)random.Next() | 0xFF000000);
                canvas.DrawCircle(random.Next(4032), random.Next(3024), random.Next(4, 300), paint);
            }
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 92);
        File.WriteAllBytes(path, encoded.ToArray());
        return path;
    }

    // ---------------- Catalog ----------------

    private static async Task CatalogAsync(string work, Func<string, bool> wanted, int items, int reps)
    {
        await using var host = await Host.CreateAsync(work);
        await SyntheticCatalog.FillAsync(host.Library.DatabasePath, items, pendingThumbnails: Math.Min(25_000, items / 2));
        var assets = host.Get<IAssetRepository>();
        if (wanted("grid"))
        {
            await Measure($"grid: read and group {items:N0}", 2, reps, async () => GridTimeline.Split(await assets.QueryAsync(new AssetQuery(), None), GroupingMode.Days, CultureInfo.InvariantCulture));
        }

        if (wanted("pending")) await Measure($"next pending thumbnails of {items:N0}", 2, reps * 3, () => assets.GetIdsWithThumbnailStateAsync(ThumbnailState.Pending, 200, None));
        if (wanted("search")) await Measure($"search by name in {items:N0}", 2, reps, () => assets.QueryAsync(new AssetQuery { Text = "IMG_0001" }, None));
        if (wanted("similar")) await Measure($"find similar in {items:N0}", 1, reps, () => host.Get<DuplicateService>().FindAsync(true, DuplicateService.DefaultSimilarityThreshold, None));
        if (wanted("albums"))
        {
            await SyntheticCatalog.AddAlbumsAsync(host.Library.DatabasePath, 200, 1000, items);
            await Measure($"list of 200 albums of 1,000, in {items:N0}", 2, reps, () => host.Get<IAlbumRepository>().GetAlbumsAsync(None));
        }
    }

    /// <summary>Grouping the faces of a library: reading them, comparing them and saving the groups.</summary>
    private static async Task PeopleAsync(string work, int reps)
    {
        const int Faces = 10_000;
        await using var host = await Host.CreateAsync(work);
        var people = host.Get<PeopleService>();
        await SyntheticCatalog.FillAsync(host.Library.DatabasePath, Faces, pendingThumbnails: 0);
        await SyntheticCatalog.AddFacesAsync(host.Library.DatabasePath, Faces, people.ModelVersion);
        await Measure($"group {Faces:N0} faces", 1, reps, () => people.RegroupAsync(None), () => SyntheticCatalog.UngroupFacesAsync(host.Library.DatabasePath));
        if ((await people.GetPeopleAsync(None)).Count < 400) throw new InvalidOperationException("The faces were not grouped.");
    }

    // ---------------- Import and thumbnails ----------------

    private static async Task ImportAsync(string data, string work, int reps)
    {
        var photos = SmallPhotos(data, 4000);
        for (var i = -1; i < reps; i++)
        {
            await using var host = await Host.CreateAsync(work);
            var start = Mark.Now;
            var result = await host.Get<ImportService>().ImportAsync(new ImportRequest([photos], ImportMode.AddInPlace, false), null, None);
            if (result.Imported != 4000) throw new InvalidOperationException($"{result.Imported} imported");
            if (i >= 0) Add("import 4,000 small photos in place", start);
        }
    }

    private static async Task ThumbnailsAsync(string data, string work, int reps)
    {
        const int Count = 300;
        var photos = Copies(data, Count);
        foreach (var (name, freePc) in new[] { ("PC in use", false), ("nobody at the PC", true) })
        {
            for (var i = 0; i < reps; i++)
            {
                await using var host = await Host.CreateAsync(work, freePc);
                await host.Get<ImportService>().ImportAsync(new ImportRequest([photos], ImportMode.AddInPlace, true), null, None);
                var thumbnails = host.Get<ThumbnailService>();
                var start = Mark.Now;
                while (await thumbnails.ProcessPendingAsync(200, None) > 0)
                {
                }

                Add($"{Count} background thumbnails of 12 MP, {name}", start);
            }
        }
    }

    /// <summary>What "Export" does with a selection: edited photos made again, and originals copied.</summary>
    private static async Task ExportsAsync(string data, string work, int reps)
    {
        await using var host = await Host.CreateAsync(work);
        await host.Get<ImportService>().ImportAsync(new ImportRequest([Copies(data, 300)], ImportMode.AddInPlace, true), null, None);
        var ids = (await host.Get<IAssetRepository>().QueryAsync(new AssetQuery(), None)).Select(a => a.Id).Order().ToList();
        foreach (var id in ids.Take(40)) await host.Get<IEditRepository>().SaveAsync(id, EditedSharp, DateTime.UtcNow, None);
        var folder = Path.Combine(Path.GetDirectoryName(host.Library.RootPath)!, "out");
        foreach (var (name, selected, kind) in new[] { ("export 40 edited photos of 12 MP", ids.Take(40).ToList(), ExportKind.Edited), ("export 300 originals", ids, ExportKind.Original) })
        {
            await Measure(name, 1, reps, async () =>
            {
                var results = await host.Get<ExportService>().ExportAsync(selected, folder, new ExportOptions { Kind = kind }, null, None);
                if (results.Any(r => r.Error is not null)) throw new InvalidOperationException(results.First(r => r.Error is not null).Error);
            }, () =>
            {
                if (Directory.Exists(folder)) foreach (var file in Directory.GetFiles(folder)) File.Delete(file);
                return Task.CompletedTask;
            });
        }
    }

    /// <summary>What the grid does for each tile before decoding it, eight at a time.</summary>
    private static async Task TilesAsync(string data, string work, int reps)
    {
        const int Count = 4000;
        var photos = Pictures(data, Count);
        await using var host = await Host.CreateAsync(work, freePc: true);
        await host.Get<ImportService>().ImportAsync(new ImportRequest([photos], ImportMode.AddInPlace, true), null, None);
        var thumbnails = host.Get<ThumbnailService>();
        while (await thumbnails.ProcessPendingAsync(200, None) > 0)
        {
        }

        var assets = await host.Get<IAssetRepository>().QueryAsync(new AssetQuery(), None);
        await Measure($"find and read {Count:N0} grid thumbnails", 2, reps, () => Parallel.ForEachAsync(assets, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (asset, ct) =>
        {
#if LAB_BEFORE
            var jpeg = await File.ReadAllBytesAsync(thumbnails.TryGetCached(asset, ThumbnailSize.Small)!, ct);
#else
            var jpeg = await thumbnails.TryGetCached(asset, ThumbnailSize.Small)!.ReadAsync(ct);
#endif
            if (jpeg is not { Length: > 1000 }) throw new InvalidOperationException("A thumbnail is missing.");
        }));
    }

    private static void Add(string name, Mark start)
    {
        var end = Mark.Now;
        if (!Samples.TryGetValue(name, out var samples)) Samples[name] = samples = new Measured([], [], []);
        samples.Ms.Add(Stopwatch.GetElapsedTime(start.Time, end.Time).TotalMilliseconds);
        samples.AllocatedMb.Add((end.Allocated - start.Allocated) / 1048576.0);
        samples.PausedMs.Add((end.Paused - start.Paused).TotalMilliseconds);
    }

    private readonly record struct Mark(long Time, long Allocated, TimeSpan Paused)
    {
        public static Mark Now => new(Stopwatch.GetTimestamp(), GC.GetTotalAllocatedBytes(), GC.GetTotalPauseDuration());
    }

    private static string SmallPhotos(string data, int count)
    {
        var folder = Path.Combine(data, $"small-{count}");
        if (Directory.Exists(folder)) return folder;
        var temporary = folder + ".tmp";
        using var bitmap = new SKBitmap(64, 48);
        for (var i = 0; i < count; i++)
        {
            bitmap.Erase(new SKColor((uint)(i * 2_654_435_761L) | 0xFF000000));
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 80);
            var path = Path.Combine(temporary, $"{i / 400:00}", $"IMG_{i:000000}.jpg");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [.. encoded.ToArray(), .. BitConverter.GetBytes(i)]);
        }

        Directory.Move(temporary, folder);
        return folder;
    }

    /// <summary>Different pictures whose thumbnails weigh what those of real photos do (about 20 KB).</summary>
    private static string Pictures(string data, int count)
    {
        var folder = Path.Combine(data, $"pictures-{count}");
        if (Directory.Exists(folder)) return folder;
        Directory.CreateDirectory(folder + ".tmp");
        Parallel.For(0, count, i =>
        {
            var random = new Random(i);
            using var bitmap = new SKBitmap(480, 360);
            using (var canvas = new SKCanvas(bitmap))
            {
                using var paint = new SKPaint { IsAntialias = true };
                for (var c = 0; c < 400; c++)
                {
                    paint.Color = new SKColor((uint)random.Next() | 0xFF000000);
                    canvas.DrawCircle(random.Next(480), random.Next(360), random.Next(3, 60), paint);
                }
            }

            using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 88);
            File.WriteAllBytes(Path.Combine(folder + ".tmp", $"IMG_{i:000000}.jpg"), encoded.ToArray());
        });
        Directory.Move(folder + ".tmp", folder);
        return folder;
    }

    private static string Copies(string data, int count)
    {
        var folder = Path.Combine(data, $"12mp-{count}");
        if (Directory.Exists(folder)) return folder;
        var source = File.ReadAllBytes(TwelveMegapixels(data));
        Directory.CreateDirectory(folder + ".tmp");
        for (var i = 0; i < count; i++) File.WriteAllBytes(Path.Combine(folder + ".tmp", $"IMG_{i:0000}.jpg"), [.. source, .. BitConverter.GetBytes(i)]);
        Directory.Move(folder + ".tmp", folder);
        return folder;
    }

#if !LAB_BEFORE
    private sealed class FreePc : IPcActivity
    {
        public bool IsFree => true;
    }
#endif

    /// <summary>The app's services on a new, empty library.</summary>
    private sealed class Host(ServiceProvider services, LibraryInfo library) : IAsyncDisposable
    {
        public LibraryInfo Library { get; } = library;

        public T Get<T>() where T : notnull => services.GetRequiredService<T>();

        public static async Task<Host> CreateAsync(string work, bool freePc = false)
        {
            var root = Path.Combine(work, "lab-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(root);
            var s = new ServiceCollection();
            s.AddLogging(b => b.SetMinimumLevel(LogLevel.Error));
            s.AddPhotosWindowsCore(new DefaultAppPaths(Path.Combine(root, "appdata")));
            s.AddPhotosWindowsImaging();
#if !LAB_BEFORE
            if (freePc) s.AddSingleton<IPcActivity, FreePc>();
#endif
            var provider = s.BuildServiceProvider();
            return new Host(provider, await provider.GetRequiredService<LibraryManager>().CreateAsync(root, "Lab", None));
        }

        public async ValueTask DisposeAsync()
        {
            Get<LibraryManager>().Close();
            await services.DisposeAsync();
        }
    }
}
