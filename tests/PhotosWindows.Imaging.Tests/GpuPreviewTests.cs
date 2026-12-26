using System.Runtime.Versioning;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Domain;
using PhotosWindows.Imaging.Gpu;
using Xunit.Abstractions;

namespace PhotosWindows.Imaging.Tests;

/// <summary>
/// The preview of the graphics card against the one of the processor, which is the definition. They run on the software card
/// that comes with Windows, so that the result does not depend on the PC.
/// </summary>
[SupportedOSPlatform("windows")]
public class GpuPreviewTests(ITestOutputHelper output)
{
    [Fact]
    public void Every_control_looks_the_same_as_in_the_saved_photo()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var gpu = GpuPreview.TryCreate(software: true);
        Assert.NotNull(gpu);
        var random = new Random(20261225);
        // A control added to the editor has to be tried here too.
        var untried = typeof(EditRecipe).GetProperties().Where(p => p.PropertyType == typeof(double) && p.Name != nameof(EditRecipe.StraightenDegrees)).ToList();
        long values = 0, different = 0, twoOrMore = 0;
        var most = 0;
        for (var round = 0; round < 250; round++)
        {
            double Value(double min) => random.Next(3) == 0 ? 0 : min + random.NextDouble() * (1 - min);
            var recipe = EditRecipe.Identity with
            {
                Exposure = Value(-1) * 2, Temperature = Value(-1), Tint = Value(-1), Highlights = Value(-1), Shadows = Value(-1), Brightness = Value(-1), Contrast = Value(-1),
                Vibrance = Value(-1), Saturation = Value(-1), BlackAndWhite = Value(0), Vignette = Value(0), Sharpness = Value(0),
            };
            untried.RemoveAll(p => (double)p.GetValue(recipe)! != 0);
            var (width, height) = (random.Next(1, 200), random.Next(1, 150));
            var photo = Photo(random, width, height);
            var expected = (byte[])photo.Pixels.Clone();
            ToneProcessor.Apply(expected, width, height, recipe);

            using var picture = gpu.CreatePicture(width, height, onScreen: false);
            picture.Load(photo);
            picture.Draw(recipe);
            var actual = picture.Read();
            for (var i = 0; i < actual.Length; i++)
            {
                var d = Math.Abs(actual[i] - expected[i]);
                if (d == 0) continue;
                different++;
                most = Math.Max(most, d);
                if (d > 1) twoOrMore++;
                Assert.True(d <= 1 || recipe.Sharpness > 0, $"{d} levels without sharpening, round {round}, {recipe}");
            }

            values += actual.Length;
        }

        Assert.Empty(untried.Select(p => p.Name));
        // Their arithmetic is not the same in the last bit, so now and then a value is rounded to the other side, and
        // sharpening makes that difference bigger. It has to be as rare as this.
        output.WriteLine($"{values:N0} values, {different:N0} different, {twoOrMore:N0} by more than one level, {most} at most");
        Assert.True(different < values * 2e-5, $"{different} of {values}");
        Assert.True(twoOrMore < values * 1e-5, $"{twoOrMore} of {values}");
        Assert.True(most <= 5, $"{most}");
    }

    [Fact]
    public void A_photo_without_changes_is_exactly_the_photo()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var gpu = GpuPreview.TryCreate(software: true);
        var photo = Photo(new Random(1), 257, 131);
        using var picture = gpu!.CreatePicture(257, 131, onScreen: false);
        picture.Load(photo);
        picture.Draw(EditRecipe.Identity);
        Assert.True(photo.Pixels.AsSpan().SequenceEqual(picture.Read()));

        // Another photo in the same place, after an edit with every step.
        picture.Draw(EditRecipe.Identity with { Exposure = 1, Sharpness = 1, Vignette = 1 });
        var other = Photo(new Random(2), 257, 131);
        picture.Load(other);
        picture.Draw(EditRecipe.Identity);
        Assert.True(other.Pixels.AsSpan().SequenceEqual(picture.Read()));
    }

    [Fact]
    public void Leaving_the_editor_while_it_draws_is_not_a_crash()
    {
        if (!OperatingSystem.IsWindows()) return;
        for (var round = 0; round < 10; round++)
        {
            var gpu = GpuPreview.TryCreate(software: true)!;
            var picture = gpu.CreatePicture(300, 200, onScreen: false);
            picture.Load(Photo(new Random(round), 300, 200));
            var drawing = Task.Run(() =>
            {
                for (var i = 0; i < 1000; i++) picture.Draw(EditRecipe.Identity with { Exposure = i / 1000.0, Sharpness = 0.5 });
            });
            Thread.Sleep(round);
            picture.Dispose();
            gpu.Dispose();
            picture.Dispose(); // twice is not an error
            var ex = Record.Exception(() => drawing.GetAwaiter().GetResult());
            Assert.True(ex is null or ObjectDisposedException, ex?.ToString());
        }
    }

    [Fact]
    public void Sizes_that_do_not_match_are_refused()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var gpu = GpuPreview.TryCreate(software: true);
        using var picture = gpu!.CreatePicture(10, 10, onScreen: false);
        Assert.Throws<ArgumentException>(() => picture.Load(Photo(new Random(1), 10, 9)));
        Assert.Throws<ArgumentOutOfRangeException>(() => gpu.CreatePicture(0, 10));
        var tooBig = Record.Exception(() => gpu.CreatePicture(100_000_000, 10));
        Assert.True(tooBig is not null && GpuPreview.IsGpuError(tooBig), tooBig?.ToString());
    }

    private static RasterImage Photo(Random random, int width, int height)
    {
        var pixels = new byte[width * height * 4];
        random.NextBytes(pixels);
        for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        return new RasterImage(width, height, pixels) { IsOpaque = true };
    }
}
