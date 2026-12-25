using Microsoft.Extensions.DependencyInjection;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Import;
using PhotosWindows.Application.Library;
using PhotosWindows.Application.Thumbnails;
using PhotosWindows.Domain;
using PhotosWindows.Imaging;
using PhotosWindows.Integration.Tests.Support;

namespace PhotosWindows.Integration.Tests;

/// <summary>What makes thumbnails and the viewer fast, and what must not change because of it.</summary>
public class ThumbnailSpeedTests
{
    private sealed class FakePc : IPcActivity
    {
        public volatile bool Free;
        private int _allowed;

        /// <summary>How many times it has said that the PC is free.</summary>
        public int Allowed => Volatile.Read(ref _allowed);

        public bool IsFree => Free && Interlocked.Increment(ref _allowed) > 0;
    }

    private static async Task ImportAsync(TestHost host, int photos)
    {
        await host.CreateLibraryAsync();
        var dir = host.SourceDir("lib");
        for (var i = 0; i < photos; i++) Fixtures.Jpeg(Path.Combine(dir, $"IMG_{i:0000}.jpg"), new Fixtures.PhotoSpec { Width = 900, Height = 600, Seed = i });
        await host.Import.ImportAsync(new ImportRequest([dir], ImportMode.AddInPlace), null, CancellationToken.None);
    }

    [Fact]
    public async Task The_hash_stored_with_the_thumbnail_is_the_one_read_from_its_file()
    {
        await using var host = new TestHost();
        await ImportAsync(host, 12);
        Assert.Equal(12, await host.Thumbnails.ProcessPendingAsync(40, CancellationToken.None)); // one step per photo, not two
        var (renderer, hasher) = (host.Get<IImageRenderer>(), host.Get<IPerceptualHasher>());
        foreach (var asset in await host.AllAsync())
        {
            Assert.Equal(ThumbnailState.Ready, asset.ThumbnailState);
            var file = Path.Combine(host.Root, "thumbnail.jpg");
            await File.WriteAllBytesAsync(file, host.Thumbnails.TryGetCached(asset, ThumbnailSize.Small)!.Jpeg!);
            Assert.Equal(hasher.Compute(await renderer.DecodeOrientedAsync(file, FormatFamily.Jpeg, 64, CancellationToken.None)), (await host.Assets.GetAsync(asset.Id, CancellationToken.None))!.PerceptualHash);
        }
    }

    [Fact]
    public async Task A_free_pc_uses_every_processor_and_gives_them_back_at_once()
    {
        var pc = new FakePc();
        GridScrollStarvationTests.CountingSlowRenderer? renderer = null;
        await using var host = new TestHost(s => s.AddSingleton<IPcActivity>(pc).AddSingleton<IImageRenderer>(sp =>
            renderer = new GridScrollStarvationTests.CountingSlowRenderer(ActivatorUtilities.CreateInstance<SkiaImageRenderer>(sp), TimeSpan.FromMilliseconds(80))));
        await ImportAsync(host, 120);
        var usual = host.Get<ISettingsStore>().Load().MaxBackgroundWorkers;

        // Somebody is working: the usual number.
        await host.Thumbnails.ProcessPendingAsync(8, CancellationToken.None);
        Assert.InRange(renderer!.PeakConcurrent, 1, usual);

        // Nobody is: all of them, and more photos in each batch.
        var before = renderer.Started;
        pc.Free = true;
        var batch = host.Thumbnails.ProcessPendingAsync(20, CancellationToken.None);
        while (renderer.PeakConcurrent <= usual) await Task.Delay(5).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.InRange(renderer.PeakConcurrent, usual + 1, Math.Max(usual, Environment.ProcessorCount));

        // The mouse moves: nothing new is started, although most of the batch is left. Each photo asks first, and those that
        // had their answer already may still be on their way to the decoder.
        pc.Free = false;
        await batch.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.InRange(renderer.Started - before, 1, pc.Allowed);
        Assert.True((await host.AllAsync()).Count(a => a.ThumbnailState == ThumbnailState.Pending) > 40);
    }

    [Fact]
    public async Task Someone_who_asked_for_one_worker_has_one_on_a_free_pc_too()
    {
        GridScrollStarvationTests.CountingSlowRenderer? renderer = null;
        await using var host = new TestHost(s => s.AddSingleton<IPcActivity>(new FakePc { Free = true }).AddSingleton<IImageRenderer>(sp =>
            renderer = new GridScrollStarvationTests.CountingSlowRenderer(ActivatorUtilities.CreateInstance<SkiaImageRenderer>(sp), TimeSpan.FromMilliseconds(20))));
        var settings = host.Get<ISettingsStore>();
        settings.Save(settings.Load() with { MaxBackgroundWorkers = 0 });
        await ImportAsync(host, 10);
        while (await host.Thumbnails.ProcessPendingAsync(40, CancellationToken.None) > 0) { }
        Assert.Equal(1, renderer!.PeakConcurrent);
    }

    /// <summary>The real renderer; the copy for the cache is written when the test says.</summary>
    private sealed class HeldEncoder(SkiaImageRenderer inner) : IImageRenderer
    {
        public TaskCompletionSource Write { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<RasterImage> RenderPixelsAsync(string sourcePath, FormatFamily family, EditRecipe recipe, int? maxLongSide, CancellationToken cancellationToken) =>
            inner.RenderPixelsAsync(sourcePath, family, recipe, maxLongSide, cancellationToken);

        public async Task<RenderedImage> EncodeAsync(RasterImage image, EncodeOptions encode, CancellationToken cancellationToken)
        {
            await Write.Task;
            return await ((IImageRenderer)inner).EncodeAsync(image, encode, cancellationToken);
        }

        public Task<RenderedImage> RenderAsync(string sourcePath, FormatFamily family, EditRecipe recipe, int? maxLongSide, EncodeOptions encode, CancellationToken cancellationToken) =>
            inner.RenderAsync(sourcePath, family, recipe, maxLongSide, encode, cancellationToken);

        public Task<RenderedImage> RenderAsync(RasterImage source, EditRecipe recipe, int? maxLongSide, EncodeOptions encode, CancellationToken cancellationToken) =>
            inner.RenderAsync(source, recipe, maxLongSide, encode, cancellationToken);

        public Task<RasterImage> DecodeOrientedAsync(string sourcePath, FormatFamily family, int maxLongSide, CancellationToken cancellationToken) =>
            inner.DecodeOrientedAsync(sourcePath, family, maxLongSide, cancellationToken);

        public bool CanDecode(FormatFamily family) => inner.CanDecode(family);

        public (int Width, int Height)? ProbeSize(string sourcePath, FormatFamily family) => inner.ProbeSize(sourcePath, family);
    }

    [Fact]
    public async Task The_viewer_has_the_picture_before_its_copy_is_written_and_the_copy_is_always_written()
    {
        HeldEncoder? renderer = null;
        await using var host = new TestHost(s => s.AddSingleton<IImageRenderer>(sp => renderer = new HeldEncoder(ActivatorUtilities.CreateInstance<SkiaImageRenderer>(sp))));
        await ImportAsync(host, 1);
        var asset = (await host.AllAsync()).Single();
        using var viewer = new CancellationTokenSource();
        var picture = await host.Thumbnails.OpenLargeAsync(asset.Id, viewer.Token).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal((900, 600, true), (picture!.Pixels!.Width, picture.Pixels.Height, picture.Pixels.IsOpaque));
        Assert.Null(picture.Path);
        Assert.Null(host.Thumbnails.TryGetCached(asset, ThumbnailSize.Large));

        // The user has gone to another photo: the copy is written all the same.
        viewer.Cancel();
        renderer!.Write.SetResult();
        for (var i = 0; i < 400 && host.Thumbnails.TryGetCached(asset, ThumbnailSize.Large) is null; i++) await Task.Delay(25);
        var file = host.Thumbnails.TryGetCached(asset, ThumbnailSize.Large)!.Path!;
        var again = await host.Thumbnails.OpenLargeAsync(asset.Id, CancellationToken.None);
        Assert.Equal((null, file), (again!.Pixels, again.Path));
        var copy = await renderer.DecodeOrientedAsync(file, FormatFamily.Jpeg, 2048, CancellationToken.None);
        Assert.Equal((900, 600), (copy.Width, copy.Height));
        for (var i = 0; i < 400 && host.Thumbnails.Stats.ViewerBusy > 0; i++) await Task.Delay(25);
        Assert.Equal(0, host.Thumbnails.Stats.ViewerBusy);
    }

    [Fact]
    public async Task A_photo_that_cannot_be_read_gives_no_picture_and_leaves_no_slot_taken()
    {
        await using var host = new TestHost();
        await ImportAsync(host, 1);
        var asset = (await host.AllAsync()).Single();
        await File.WriteAllTextAsync(Path.Combine(host.SourceDir("lib"), "IMG_0000.jpg"), "not a photo");
        var picture = await host.Thumbnails.OpenLargeAsync(asset.Id, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Null(picture);
        for (var i = 0; i < 400 && host.Thumbnails.Stats.ViewerBusy > 0; i++) await Task.Delay(25);
        Assert.Equal(0, host.Thumbnails.Stats.ViewerBusy);
    }
}
