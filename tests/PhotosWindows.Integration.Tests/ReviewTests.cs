using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Backup;
using PhotosWindows.Application.Common;
using PhotosWindows.Application.Export;
using PhotosWindows.Application.Import;
using PhotosWindows.Application.Library;
using PhotosWindows.Application.Maintenance;
using PhotosWindows.Application.Memories;
using PhotosWindows.Application.People;
using PhotosWindows.Application.Places;
using PhotosWindows.Application.Search;
using PhotosWindows.Application.Thumbnails;
using PhotosWindows.Domain;
using PhotosWindows.Infrastructure.Logging;
using PhotosWindows.Infrastructure.Settings;
using PhotosWindows.Integration.Tests.Support;

namespace PhotosWindows.Integration.Tests;

/// <summary>What the complete reading of the code for version 0.3.0 found, each with the case that showed it.</summary>
public class ReviewTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(30);

    // ---------------- Import ----------------

    [Theory]
    [InlineData(ImportMode.CopyToLibrary)]
    [InlineData(ImportMode.AddInPlace)]
    public async Task A_damaged_photo_and_its_raw_of_the_same_size_do_not_wait_for_each_other_for_ever(ImportMode mode)
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var dir = host.SourceDir("pair");
        var raw = Fixtures.FakeRaw(Path.Combine(dir, "IMG_1.dng"));
        await File.WriteAllBytesAsync(Path.Combine(dir, "IMG_1.jpg"), new byte[new FileInfo(raw).Length]); // not a photo at all

        var result = await host.ImportAsync(dir, mode).WaitAsync(Soon);

        Assert.Equal((1, 1), (result.Imported, result.Skipped));
        Assert.Equal("IMG_1.dng", Assert.Single(await host.AllAsync()).FileName);
    }

    [Fact]
    public async Task A_sidecar_that_is_not_one_is_reported_and_the_import_reaches_the_end()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var dir = host.SourceDir("side");
        Fixtures.Jpeg(Path.Combine(dir, "IMG_1.jpg"));
        await File.WriteAllTextAsync(Path.Combine(dir, "IMG_1.xmp"), "nothing of this is XMP, only its name");
        var reports = new List<ImportProgress>();

        var result = await host.Import.ImportAsync(new ImportRequest([dir], ImportMode.CopyToLibrary), new InlineReports(reports), CancellationToken.None);

        var items = await host.Jobs.GetItemsAsync(result.JobId, null, CancellationToken.None);
        Assert.DoesNotContain(items, i => i.Status == ImportItemStatus.Pending);
        Assert.Equal(ImportItemStatus.Unsupported, items.Single(i => i.SourcePath.EndsWith(".xmp", StringComparison.Ordinal)).Status);
        Assert.Equal(reports[^1].Total, reports[^1].Processed);
    }

    [Fact]
    public async Task A_sidecar_written_with_a_byte_order_mark_is_attached()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var dir = host.SourceDir("side");
        Fixtures.Jpeg(Path.Combine(dir, "IMG_1.jpg"));
        var xmp = Fixtures.Xmp(Path.Combine(dir, "IMG_1.xmp"), "Evening", ["sea"], 4);
        await File.WriteAllTextAsync(xmp, await File.ReadAllTextAsync(xmp), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var result = await host.ImportAsync(dir, ImportMode.CopyToLibrary);

        var asset = (await host.Assets.GetAsync(result.NewAssetIds.Single(), CancellationToken.None))!;
        Assert.Equal(("Evening", 4), (asset.Title, asset.Rating));
        Assert.Contains(await host.Assets.GetFilesAsync(asset.Id, CancellationToken.None), f => f.Role == FileRole.Sidecar);
    }

    [Fact]
    public async Task An_import_cancelled_before_its_first_file_can_be_resumed_at_once()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var file = Fixtures.Jpeg(Path.Combine(host.SourceDir("one"), "IMG_1.jpg"));
        var job = await host.Jobs.CreateJobAsync(ImportMode.CopyToLibrary, false, [file], DateTime.UtcNow, CancellationToken.None);

        var cancelled = await host.Import.ResumeAsync(job, null, new CancellationToken(canceled: true));

        Assert.Equal(ImportJobStatus.Cancelled, cancelled.Status);
        Assert.Equal(ImportJobStatus.Cancelled, (await host.Jobs.GetJobAsync(job, CancellationToken.None))!.Status);
        Assert.Equal(1, (await host.Import.ResumeAsync(job, null, CancellationToken.None)).Imported);
    }

    [Fact]
    public async Task An_identical_photo_in_recently_deleted_is_said_to_be_there()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var dir = host.SourceDir("again");
        Fixtures.Jpeg(Path.Combine(dir, "IMG_1.jpg"));
        await host.Assets.MoveToTrashAsync((await host.ImportAsync(dir, ImportMode.CopyToLibrary)).NewAssetIds.ToList(), DateTime.UtcNow, CancellationToken.None);

        var again = await host.ImportAsync(dir, ImportMode.CopyToLibrary);

        var item = Assert.Single(await host.Jobs.GetItemsAsync(again.JobId, null, CancellationToken.None));
        Assert.Equal((ImportItemStatus.Duplicate, "An identical file is in Recently deleted."), (item.Status, item.Message));
    }

    private sealed class InlineReports(List<ImportProgress> all) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value)
        {
            lock (all) all.Add(value);
        }
    }

    // ---------------- Dates and metadata ----------------

    [Theory]
    [InlineData("WhatsApp Image 2023-04-15 at 14.22.33.jpeg", "2023-04-15 14:22:33")]
    [InlineData("WhatsApp Image 2023-04-15 at 2.22.33 PM.jpeg", "2023-04-15 14:22:33")]
    [InlineData("WhatsApp Image 2023-04-15 at 12.22.33 AM (1).jpeg", "2023-04-15 00:22:33")]
    [InlineData("Imagen de WhatsApp 2023-04-15 a las 14.22.33_ab12.jpg", "2023-04-15 14:22:33")]
    [InlineData("Screenshot 2023-04-15 at 9.05.07.png", "2023-04-15 09:05:07")]
    public void The_time_after_a_word_in_a_file_name_counts(string name, string expected)
    {
        Assert.True(DateParsing.TryParseFromFileName(name, out var date));
        Assert.Equal(expected, date.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("+14:30")]
    [InlineData("-14:01")]
    public void An_offset_no_date_can_have_is_not_taken(string text) => Assert.False(DateParsing.TryParseOffset(text, out _));

    [Theory]
    [InlineData(0.8, 1.78, 6.765)]
    [InlineData(0.4, 2.0, 24)]
    [InlineData(0.004, 11, 400)]
    [InlineData(1.0 / 8000, 1.2, 50)]
    [InlineData(1.3, 5.6, 4.2)]
    [InlineData(30, 22, 1200)]
    public async Task Exported_exposure_aperture_and_focal_length_are_those_of_the_photo(double exposure, double aperture, double focal)
    {
        await using var host = new TestHost();
        var file = Fixtures.Jpeg(Path.Combine(host.SourceDir("exif"), "a.jpg"), new Fixtures.PhotoSpec { Exposure = exposure, FNumber = aperture, Focal = focal });

        var read = host.Get<IMetadataReader>().Read(file, FormatFamily.Jpeg).Camera;

        Assert.Equal(exposure, read.ExposureTimeSeconds!.Value, exposure * 0.005);
        Assert.Equal(aperture, read.FNumber!.Value, 0.005);
        Assert.Equal(focal, read.FocalLengthMm!.Value, 0.005);
    }

    [Fact]
    public void A_very_long_description_and_odd_characters_do_not_break_the_exported_metadata()
    {
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xDA, 0, 2, 9, 9, 0xFF, 0xD9];
        var long_ = string.Concat(Enumerable.Repeat("a\U0001F3D6&", 40_000));
        var metadata = new ExportMetadata(null, CameraInfo.Empty, null, 1, 1, "Tab\tand\u0001bell\u0007", long_, ["sea", "sun\u0000"], 3);

        var written = JpegMetadataWriter.Inject(jpeg, metadata, includeLocation: false, includeDescriptive: true);

        Assert.True(written.Length < 70_000);
        var text = Encoding.UTF8.GetString(JpegMetadataWriter.BuildXmp(metadata)!);
        var xml = System.Xml.Linq.XDocument.Parse(text[text.IndexOf("<x:xmpmeta", StringComparison.Ordinal)..text.IndexOf("<?xpacket end", StringComparison.Ordinal)]);
        var words = xml.Descendants().Where(e => !e.HasElements && e.Value.Length > 0).Select(e => e.Value).ToList();
        Assert.Contains("Tab\tandbell", words);
        Assert.Contains("sun", words);
        Assert.Contains(words, w => w.Length > 1000 && long_.StartsWith(w, StringComparison.Ordinal));
    }

    // ---------------- Copies ----------------

    [Fact]
    public async Task Restoring_a_backup_works_although_an_earlier_attempt_was_cut_short()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        Fixtures.Jpeg(Path.Combine(host.SourceDir("in"), "IMG_1.jpg"));
        await host.ImportAsync(host.SourceDir("in"), ImportMode.CopyToLibrary);
        var backup = await host.Backup.CreateBackupAsync(host.SourceDir("backups"), includeManagedOriginals: true, null, CancellationToken.None);
        var target = host.SourceDir("restored");
        var first = (await host.Backup.RestoreAsNewLibraryAsync(backup, target, CancellationToken.None)).RootPath;
        host.Libs.Close();
        // The power went off while the first photos were being copied.
        Directory.Move(first, first + ".partial");
        var left = Directory.EnumerateFiles(first + ".partial", "*", SearchOption.AllDirectories).ToList();

        var restored = await host.Backup.RestoreAsNewLibraryAsync(backup, target, CancellationToken.None);

        Assert.Single(await host.AllAsync());
        Assert.NotEqual(first + ".partial", restored.RootPath);
        Assert.All(left, f => Assert.True(File.Exists(f))); // not made by this attempt: left as it was
    }

    [Fact]
    public async Task Moving_the_cache_works_although_a_file_of_the_old_one_cannot_be_deleted()
    {
        await using var host = new TestHost();
        var library = await host.CreateLibraryAsync();
        var stubborn = Path.Combine(library.CachePath, "read-only.jpg");
        await File.WriteAllTextAsync(stubborn, "x");
        File.SetAttributes(stubborn, FileAttributes.ReadOnly);
        try
        {
            var moved = await host.Libs.SetCacheLocationAsync(host.SourceDir("cache"), CancellationToken.None);
            Assert.NotEqual(library.CachePath, moved.CachePath);
        }
        finally
        {
            if (File.Exists(stubborn)) File.SetAttributes(stubborn, FileAttributes.Normal);
        }
    }

    // ---------------- Maintenance ----------------

    [Fact]
    public async Task Checking_the_contents_goes_on_when_another_program_has_a_photo_open()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var dir = host.SourceDir("in");
        for (var i = 0; i < 3; i++) Fixtures.Jpeg(Path.Combine(dir, $"IMG_{i}.jpg"), new Fixtures.PhotoSpec { Seed = i });
        await host.ImportAsync(dir, ImportMode.AddInPlace);
        await File.AppendAllTextAsync(Path.Combine(dir, "IMG_2.jpg"), "changed");

        VerificationReport report;
        await using (new FileStream(Path.Combine(dir, "IMG_0.jpg"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            report = await host.Maintenance.VerifyAsync(verifyContentHashes: true, null, CancellationToken.None);
        }

        Assert.Equal(3, report.CheckedFiles);
        Assert.EndsWith("IMG_2.jpg", Assert.Single(report.ChangedFiles).StoredPath, StringComparison.Ordinal);
        Assert.Empty(report.MissingFiles);
    }

    [Fact]
    public async Task Cleaning_unfinished_copies_leaves_those_in_use()
    {
        if (!OperatingSystem.IsWindows()) return; // elsewhere a file in use can be deleted: there is nothing to check
        await using var host = new TestHost();
        var library = await host.CreateLibraryAsync();
        var (busy, free) = (Path.Combine(library.OriginalsPath, "a.jpg" + PathSafety.PartialSuffix), Path.Combine(library.OriginalsPath, "b.jpg" + PathSafety.PartialSuffix));
        await File.WriteAllTextAsync(busy, "x");
        await File.WriteAllTextAsync(free, "x");
        var report = await host.Maintenance.VerifyAsync(false, null, CancellationToken.None);

        await using (new FileStream(busy, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(1, host.Maintenance.CleanPartialFiles(report));
        }

        Assert.Equal((true, false), (File.Exists(busy), File.Exists(free)));
    }

    // ---------------- Thumbnails ----------------

    [Fact]
    public async Task Photos_on_a_disconnected_disk_do_not_keep_the_background_work_running_for_ever()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var dir = host.SourceDir("disk");
        for (var i = 0; i < 3; i++) Fixtures.Jpeg(Path.Combine(dir, $"IMG_{i}.jpg"), new Fixtures.PhotoSpec { Seed = i });
        await host.ImportAsync(dir, ImportMode.AddInPlace);
        Directory.Move(dir, dir + "-away");

        Assert.Equal(3, await host.Thumbnails.ProcessPendingAsync(40, CancellationToken.None));
        Assert.Equal(0, await host.Thumbnails.ProcessPendingAsync(40, CancellationToken.None));
        Assert.Equal(0, await host.Assets.CountPendingThumbnailsAsync(CancellationToken.None));

        // Back again: what is looked at is made at once, and the rest after the check of the library.
        Directory.Move(dir + "-away", dir);
        var ids = (await host.AllAsync()).Select(a => a.Id).ToList();
        Assert.NotNull(await host.Thumbnails.GetOrCreateAsync(ids[0], ThumbnailSize.Small, ThumbnailPriority.Interactive, CancellationToken.None));
        Assert.True((await host.AllAsync())[0].IsAvailable);
        await host.Maintenance.VerifyAsync(false, null, CancellationToken.None);
        Assert.Equal(2, await host.Assets.CountPendingThumbnailsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Deleting_for_good_cleans_the_library_it_began_in()
    {
        TestHost? running = null;
        var other = string.Empty;
        await using var host = new TestHost(s => s.Intercept<IFileDeleter>((method, _) =>
        {
            if (method == nameof(IFileDeleter.Delete)) running!.Libs.OpenAsync(other, CancellationToken.None).GetAwaiter().GetResult();
        }));
        running = host;
        other = (await host.CreateLibraryAsync("Other")).RootPath;
        var library = await host.CreateLibraryAsync("First");
        Fixtures.Jpeg(Path.Combine(host.SourceDir("in"), "IMG_1.jpg"));
        await host.ImportAsync(host.SourceDir("in"), ImportMode.CopyToLibrary);
        var asset = (await host.Assets.GetAsync((await host.AllAsync()).Single().Id, CancellationToken.None))!;
        await host.Thumbnails.ProcessPendingAsync(10, CancellationToken.None);
        Assert.NotNull(host.Get<IThumbnailStore>().Read(library, asset.Uid));
        await host.Assets.MoveToTrashAsync([asset.Id], DateTime.UtcNow, CancellationToken.None);

        await host.Organization.DeletePermanentlyAsync(await host.Organization.PlanPermanentDeletionAsync([asset.Id], false, CancellationToken.None), CancellationToken.None);

        Assert.Equal(other, host.Get<ILibraryContext>().Current!.RootPath);
        Assert.Null(host.Get<IThumbnailStore>().Read(library, asset.Uid));
    }

    // ---------------- People ----------------

    private static TestHost WithFaces(Action<IServiceCollection>? more = null) => new(s =>
    {
        s.AddSingleton<IFaceDetector>(new TestOnlyFaceDetector());
        s.AddSingleton<IFaceEmbedder>(new TestOnlyFaceEmbedder());
        more?.Invoke(s);
    });

    private static async Task<IReadOnlyList<Face>> ImportFacesAsync(TestHost host, string name, IReadOnlyList<SyntheticFace> faces, ImportMode mode = ImportMode.CopyToLibrary)
    {
        var dir = host.SourceDir(name);
        FaceFixtures.Photo(Path.Combine(dir, name + ".jpg"), faces, seed: name.Length);
        var id = (await host.ImportAsync(dir, mode)).NewAssetIds.Single();
        var people = host.Get<PeopleService>();
        await people.EnableAsync(CancellationToken.None);
        await people.AnalyzeAsync(null, null, CancellationToken.None);
        return await people.GetFacesOfAssetAsync(id, CancellationToken.None);
    }

    private static List<string> Crops(LibraryInfo library)
    {
        var folder = Path.Combine(library.CachePath, "faces");
        return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToList() : [];
    }

    [Fact]
    public async Task Deleting_a_photo_for_good_also_deletes_the_pictures_of_its_faces()
    {
        await using var host = WithFaces();
        var library = await host.CreateLibraryAsync();
        var face = Assert.Single(await ImportFacesAsync(host, "one", [new(0, 0.1f, 0.2f, 0.4f)]));
        Assert.NotNull(await host.Get<PeopleService>().GetFaceThumbnailAsync(face.Id, CancellationToken.None));
        Assert.Single(Crops(library));
        await host.Assets.MoveToTrashAsync([face.AssetId], DateTime.UtcNow, CancellationToken.None);

        await host.Organization.DeletePermanentlyAsync(await host.Organization.PlanPermanentDeletionAsync([face.AssetId], false, CancellationToken.None), CancellationToken.None);

        Assert.Empty(Crops(library));
    }

    [Fact]
    public async Task A_new_face_never_shows_the_picture_of_a_deleted_one()
    {
        await using var host = WithFaces();
        await host.CreateLibraryAsync();
        var people = host.Get<PeopleService>();
        var first = Assert.Single(await ImportFacesAsync(host, "one", [new(0, 0.1f, 0.2f, 0.4f)]));
        var before = await File.ReadAllBytesAsync((await people.GetFaceThumbnailAsync(first.Id, CancellationToken.None))!);
        await host.Assets.MoveToTrashAsync([first.AssetId], DateTime.UtcNow, CancellationToken.None);
        await host.Organization.DeletePermanentlyAsync(await host.Organization.PlanPermanentDeletionAsync([first.AssetId], false, CancellationToken.None), CancellationToken.None);

        var second = Assert.Single(await ImportFacesAsync(host, "another", [new(1, 0.5f, 0.3f, 0.3f)]));

        Assert.Equal(first.Id, second.Id); // SQLite gives the number again: the reason this happened
        Assert.NotEqual(before, await File.ReadAllBytesAsync((await people.GetFaceThumbnailAsync(second.Id, CancellationToken.None))!));
    }

    [Fact]
    public async Task Deleting_all_face_data_leaves_no_picture_even_with_one_in_use_for_a_moment()
    {
        await using var host = WithFaces();
        var library = await host.CreateLibraryAsync();
        var people = host.Get<PeopleService>();
        var faces = await ImportFacesAsync(host, "three", [new(0, 0.05f, 0.1f, 0.25f), new(1, 0.4f, 0.4f, 0.25f), new(2, 0.7f, 0.1f, 0.25f)]);
        foreach (var f in faces) Assert.NotNull(await people.GetFaceThumbnailAsync(f.Id, CancellationToken.None));
        var told = 0;
        people.Changed += (_, _) => told++;

        var inUse = new FileStream(Crops(library)[0], FileMode.Open, FileAccess.Read, FileShare.Read);
        var closing = Task.Run(async () =>
        {
            await Task.Delay(300);
            await inUse.DisposeAsync();
        });
        await people.DeleteAllDataAsync(CancellationToken.None);
        await closing;

        Assert.Empty(Crops(library));
        Assert.True(told > 0);
    }

    [Fact]
    public async Task The_same_face_asked_for_several_times_at_once_is_always_answered()
    {
        await using var host = WithFaces();
        await host.CreateLibraryAsync();
        var faces = await ImportFacesAsync(host, "three", [new(0, 0.05f, 0.1f, 0.25f), new(1, 0.4f, 0.4f, 0.25f), new(2, 0.7f, 0.1f, 0.25f)]);
        var people = host.Get<PeopleService>();
        for (var round = 0; round < 10; round++)
        {
            foreach (var f in faces)
            {
                foreach (var crop in Crops(host.Get<ILibraryContext>().Current!)) File.Delete(crop);
                var asked = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => people.GetFaceThumbnailAsync(f.Id, CancellationToken.None))));
                Assert.All(asked, Assert.NotNull);
            }
        }
    }

    [Theory]
    [InlineData(4, 4)]
    [InlineData(1, 300)]
    [InlineData(300, 7)]
    public void A_face_of_a_tiny_picture_can_be_cut_out(int width, int height)
    {
        var crop = PeopleService.CropSquare(new RasterImage(width, height, new byte[width * height * 4]), new FaceBox(0.2f, 0.2f, 0.5f, 0.5f), 0.35f);
        Assert.Equal(crop.Width, crop.Height);
        Assert.InRange(crop.Width, 1, Math.Min(width, height));
    }

    [Fact]
    public async Task Photos_on_a_disconnected_disk_are_analysed_when_it_is_back()
    {
        await using var host = WithFaces();
        await host.CreateLibraryAsync();
        var people = host.Get<PeopleService>();
        var dir = host.SourceDir("disk");
        FaceFixtures.Photo(Path.Combine(dir, "a.jpg"), [new(0, 0.1f, 0.2f, 0.4f)]);
        await host.ImportAsync(dir, ImportMode.AddInPlace);
        await people.EnableAsync(CancellationToken.None);
        Directory.Move(dir, dir + "-away");
        await people.AnalyzeAsync(null, null, CancellationToken.None);
        Directory.Move(dir + "-away", dir);
        await host.Maintenance.VerifyAsync(false, null, CancellationToken.None);

        Assert.Equal(1, (await people.AnalyzeAsync(null, null, CancellationToken.None)).FacesFound);
    }

    [Fact]
    public async Task One_photo_the_codec_cannot_read_does_not_end_the_analysis()
    {
        await using var host = WithFaces(s => s.Intercept<IImageRenderer>((method, args) =>
        {
            if (method == nameof(IImageRenderer.DecodeOrientedAsync) && args[0] is string path && path.EndsWith("bad.jpg", StringComparison.Ordinal)) throw new System.Runtime.InteropServices.COMException("E_FAIL", unchecked((int)0x80004005));
        }));
        await host.CreateLibraryAsync();
        var dir = host.SourceDir("in");
        FaceFixtures.Photo(Path.Combine(dir, "bad.jpg"), [new(0, 0.1f, 0.2f, 0.4f)], seed: 1);
        FaceFixtures.Photo(Path.Combine(dir, "good.jpg"), [new(1, 0.1f, 0.2f, 0.4f)], seed: 2);
        await host.ImportAsync(dir, ImportMode.AddInPlace);
        var people = host.Get<PeopleService>();
        await people.EnableAsync(CancellationToken.None);

        var result = await people.AnalyzeAsync(null, null, CancellationToken.None);

        Assert.Equal((1, 1, 1), (result.Analyzed, result.Failed, result.FacesFound));
    }

    [Fact]
    public async Task Leaving_out_more_photos_than_the_catalogue_takes_parameters_works()
    {
        await using var host = WithFaces();
        await host.CreateLibraryAsync();
        var face = Assert.Single(await ImportFacesAsync(host, "one", [new(0, 0.1f, 0.2f, 0.4f)]));
        // "Select all" in a library of 40,000 photos; the others do not matter here.
        var ids = Enumerable.Range(1_000_000, 40_000).Select(i => (long)i).Append(face.AssetId).ToList();
        var people = host.Get<IPeopleRepository>();

        Assert.Empty(await people.GetAssetsToAnalyzeAsync("m", int.MaxValue, ids.SkipLast(1).ToList(), CancellationToken.None));
        await people.IncludeAssetsAsync(ids, CancellationToken.None);
        await people.ResetAnalysisAsync(ids, CancellationToken.None);
        await people.IgnoreFacesAsync(ids, CancellationToken.None);
        Assert.Single(await people.GetFacesOfAssetAsync(face.AssetId, CancellationToken.None));
    }

    // ---------------- Memories, search, smart albums ----------------

    [Fact]
    public async Task Memories_made_while_the_library_changes_are_made_again()
    {
        TestHost? running = null;
        var change = false;
        await using var host = new TestHost(s => s.Intercept<IMemoryRepository>((method, _) =>
        {
            if (method == nameof(IMemoryRepository.GetHiddenAsync) && change) running!.Get<MemoriesService>().Invalidate();
        }));
        running = host;
        await host.CreateLibraryAsync();
        var memories = host.Get<MemoriesService>();
        change = true;
        var old = await memories.GetAsync(false, CancellationToken.None);
        change = false;

        var now = await memories.GetAsync(false, CancellationToken.None);

        Assert.NotSame(old, now);
        Assert.Same(now, await memories.GetAsync(false, CancellationToken.None));
    }

    [Fact]
    public async Task Memories_know_about_what_was_just_imported_and_about_new_places()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var memories = host.Get<MemoriesService>();
        Assert.Equal(0, (await memories.GetAsync(false, CancellationToken.None)).ItemsConsidered);
        Fixtures.Jpeg(Path.Combine(host.SourceDir("in"), "IMG_1.jpg"));
        var ids = (await host.ImportAsync(host.SourceDir("in"), ImportMode.AddInPlace)).NewAssetIds.ToList();
        var imported = await memories.GetAsync(false, CancellationToken.None);
        Assert.Equal(1, imported.ItemsConsidered);

        await host.Get<PlacesService>().SetLocationAsync(ids, new GeoLocation(40, -3, null), CancellationToken.None);

        Assert.NotSame(imported, await memories.GetAsync(false, CancellationToken.None));
    }

    [Theory]
    [InlineData("favorita")]
    [InlineData("favoritas")]
    [InlineData("favorito")]
    public void Favourites_are_found_in_either_gender(string word) => Assert.True(SearchService.Parse(word).Favorite);

    [Theory]
    [InlineData("editada")]
    [InlineData("editado")]
    [InlineData("editadas")]
    public void Edited_photos_are_found_in_either_gender_and_number(string word) => Assert.True(SearchService.Parse(word).Edited);

    [Fact]
    public async Task A_smart_album_by_import_date_uses_the_days_of_the_user()
    {
        await using var host = new TestHost();
        host.Clock.UtcNow = new DateTime(2025, 3, 14, 23, 30, 0, DateTimeKind.Utc); // half past midnight of the 15th at one hour from UTC
        await host.CreateLibraryAsync();
        Fixtures.Jpeg(Path.Combine(host.SourceDir("in"), "IMG_1.jpg"));
        await host.ImportAsync(host.SourceDir("in"), ImportMode.AddInPlace);

        async Task<int> CountAsync(SmartOperator op, string day) => await host.Assets.CountAsync(
            new AssetQuery { Smart = new SmartAlbumDefinition(SmartMatch.All, [new SmartRule(SmartField.ImportDate, op, day)]) }, CancellationToken.None);

        Assert.Equal((1, 0), (await CountAsync(SmartOperator.After, "2025-03-14"), await CountAsync(SmartOperator.Before, "2025-03-15")));
        Assert.Equal((0, 1), (await CountAsync(SmartOperator.After, "2025-03-15"), await CountAsync(SmartOperator.Before, "2025-03-16")));
    }

    // ---------------- Settings and log ----------------

    [Fact]
    public async Task Settings_another_program_has_open_neither_stop_the_app_nor_are_lost()
    {
        await using var host = new TestHost();
        var paths = host.Get<IAppPaths>();
        var first = new JsonSettingsStore(paths, NullLogger<JsonSettingsStore>.Instance);
        first.Save(first.Load() with { MaxBackgroundWorkers = 3 });
        var store = new JsonSettingsStore(paths, NullLogger<JsonSettingsStore>.Instance);

        await using (new FileStream(paths.SettingsFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(new AppSettings().MaxBackgroundWorkers, store.Load().MaxBackgroundWorkers);
        }

        store.Update(s => s with { MemoriesPreferFavorites = !s.MemoriesPreferFavorites });
        Assert.Equal(3, new JsonSettingsStore(paths, NullLogger<JsonSettingsStore>.Instance).Load().MaxBackgroundWorkers);
    }

    [Fact]
    public async Task Something_logged_after_the_log_was_closed_is_ignored()
    {
        await using var host = new TestHost();
        var provider = new RollingFileLoggerProvider(host.SourceDir("logs"));
        var logger = provider.CreateLogger("late");
        provider.Dispose();

        logger.LogWarning("The app is already closing");
        provider.Dispose();
    }

    // ---------------- Duplicates ----------------

    [Fact]
    public async Task Identical_photos_are_found_without_those_in_recently_deleted()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var dir = host.SourceDir("in");
        Fixtures.Jpeg(Path.Combine(dir, "a.jpg"), new Fixtures.PhotoSpec { Seed = 1 });
        File.Copy(Path.Combine(dir, "a.jpg"), Path.Combine(dir, "b.jpg"));
        File.Copy(Path.Combine(dir, "a.jpg"), Path.Combine(dir, "c.jpg"));
        Fixtures.Jpeg(Path.Combine(dir, "d.jpg"), new Fixtures.PhotoSpec { Seed = 2 });
        await host.ImportAsync(dir, ImportMode.AddInPlace, duplicates: true);
        var ids = (await host.AllAsync()).Where(a => a.FileName != "d.jpg").Select(a => a.Id).Order().ToList();
        Assert.Equal(3, ids.Count);

        Assert.Equal(ids, Assert.Single(await host.Assets.GetExactDuplicateGroupsAsync(CancellationToken.None)).Order());
        await host.Organization.MoveToTrashAsync([ids[1]], CancellationToken.None);
        Assert.Equal([ids[0], ids[2]], Assert.Single(await host.Assets.GetExactDuplicateGroupsAsync(CancellationToken.None)).Order());
        await host.Organization.MoveToTrashAsync([ids[2]], CancellationToken.None);
        Assert.Empty(await host.Assets.GetExactDuplicateGroupsAsync(CancellationToken.None));
    }

    // ---------------- Errors ----------------

    [Fact]
    public void Every_error_of_the_system_has_its_own_text()
    {
        static IOException Windows(int code) => new("x", unchecked((int)0x80070000) | code);
        Assert.Equal(UserError.InUse, UserErrors.Of(Windows(32)));
        Assert.Equal(UserError.InUse, UserErrors.Of(Windows(33)));
        Assert.Equal(UserError.Disconnected, UserErrors.Of(Windows(21)));
        Assert.Equal(UserError.Disconnected, UserErrors.Of(Windows(1167)));
        Assert.Equal(UserError.DiskFull, UserErrors.Of(Windows(112)));
        Assert.Equal(UserError.AccessDenied, UserErrors.Of(new UnauthorizedAccessException()));
        Assert.Equal(UserError.NotFound, UserErrors.Of(new DirectoryNotFoundException()));
        Assert.Equal(UserError.NoNetwork, UserErrors.Of(new HttpRequestException("x"))); // it is not an IOException: it left the activity bar busy for ever
        Assert.Equal(UserError.NoNetwork, UserErrors.Of(new TaskCanceledException("x", new TimeoutException())));
        Assert.Equal(UserError.Cancelled, UserErrors.Of(new TaskCanceledException()));
        Assert.Equal(UserError.PictureDamaged, UserErrors.Of(new MediaDecodeException("x")));
        Assert.Equal(UserError.InUse, UserErrors.Of(new MediaDecodeException("x", Windows(32))));
        Assert.Equal(UserError.PhotoGone, UserErrors.Of(new InvalidOperationException("x", new IOException("y").Because(UserError.PhotoGone))));
        Assert.Null(UserErrors.Of(new IOException("x")));
        Assert.Null(UserErrors.Of(null));
    }

    [Fact]
    public async Task What_could_not_be_deleted_says_why()
    {
        await using var host = new TestHost(s => s.Intercept<IFileDeleter>((method, _) =>
        {
            if (method == nameof(IFileDeleter.Delete)) throw new IOException("x", unchecked((int)0x80070020));
        }));
        await host.CreateLibraryAsync();
        Fixtures.Jpeg(Path.Combine(host.SourceDir("in"), "IMG_1.jpg"));
        await host.ImportAsync(host.SourceDir("in"), ImportMode.CopyToLibrary);
        var ids = (await host.AllAsync()).Select(a => a.Id).ToList();
        await host.Organization.MoveToTrashAsync(ids, CancellationToken.None);

        var result = await host.Organization.DeletePermanentlyAsync(await host.Organization.PlanPermanentDeletionAsync(ids, false, CancellationToken.None), CancellationToken.None);

        var error = Assert.Single(result.Errors);
        Assert.Equal(UserError.InUse, UserErrors.Of(error.Cause));
        Assert.True(File.Exists(error.Path));
    }

    // ---------------- Backups ----------------

    [Fact]
    public void Every_problem_of_a_backup_is_known_by_its_name()
    {
        var written = typeof(BackupProblems).GetFields().Where(f => f.IsLiteral).Select(f => (f.Name, (string)f.GetRawConstantValue()!)).ToList();
        Assert.Equal(written, BackupProblems.All);
        Assert.All(written, p => Assert.Equal((p.Name, "2021/a.jpg"), BackupProblems.Split(p.Item2 + "2021/a.jpg")));
        Assert.Null(BackupProblems.Split("Something else"));
    }

    [Fact]
    public async Task Checking_a_backup_goes_on_after_a_file_that_cannot_be_read()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        for (var i = 0; i < 3; i++) Fixtures.Jpeg(Path.Combine(host.SourceDir("in"), $"IMG_{i}.jpg"), new Fixtures.PhotoSpec { Seed = i });
        await host.ImportAsync(host.SourceDir("in"), ImportMode.CopyToLibrary);
        var originals = host.Get<OriginalsBackupService>();
        var plain = (await originals.CreateAsync(host.SourceDir("plain"), false, null, CancellationToken.None)).Folder;
        var library = await host.Backup.CreateBackupAsync(host.SourceDir("library"), includeManagedOriginals: true, null, CancellationToken.None);
        string Find(string folder, string name) => Directory.EnumerateFiles(folder, name, SearchOption.AllDirectories).Single();

        await using (new FileStream(Find(plain, "IMG_0.jpg"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        await using (new FileStream(Find(library, "IMG_0.jpg"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await File.AppendAllTextAsync(Find(plain, "IMG_1.jpg"), "x");
            await File.AppendAllTextAsync(Find(library, "IMG_1.jpg"), "x");
            foreach (var problems in new[] { (await originals.VerifyAsync(plain, null, CancellationToken.None)).Problems, (await host.Backup.VerifyAsync(library, CancellationToken.None)).Problems })
            {
                Assert.Equal(["SizeDiffers", "Unreadable"], problems.Select(p => BackupProblems.Split(p)!.Value.Name).Order());
            }
        }
    }

    [Fact]
    public async Task An_unfinished_backup_with_a_damaged_list_does_not_hide_the_others()
    {
        await using var host = new TestHost();
        var info = await host.CreateLibraryAsync();
        Fixtures.Jpeg(Path.Combine(host.SourceDir("in"), "IMG_1.jpg"));
        await host.ImportAsync(host.SourceDir("in"), ImportMode.CopyToLibrary);
        var originals = host.Get<OriginalsBackupService>();
        var destination = host.SourceDir("disk");
        var good = (await originals.CreateAsync(destination, false, null, CancellationToken.None)).Folder;
        Directory.Move(good, good + OriginalsBackupService.PartialSuffix);
        var damaged = good + "-2" + OriginalsBackupService.PartialSuffix;
        Directory.CreateDirectory(damaged);
        await File.WriteAllTextAsync(Path.Combine(damaged, OriginalsManifest.FileName), "{ \"libraryId\": \"" + info.Id);

        Assert.Equal([good + OriginalsBackupService.PartialSuffix], originals.FindUnfinished(destination));
    }

    [Fact]
    public async Task A_backup_or_a_copy_from_a_phone_says_that_it_is_running()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        Fixtures.Jpeg(Path.Combine(host.SourceDir("in"), "IMG_1.jpg"));
        await host.ImportAsync(host.SourceDir("in"), ImportMode.CopyToLibrary);
        var originals = host.Get<OriginalsBackupService>();
        var seen = new List<bool>();

        Assert.False(originals.IsRunning);
        await originals.CreateAsync(host.SourceDir("disk"), false, new Reports<OriginalsProgress>(_ => seen.Add(originals.IsRunning)), CancellationToken.None);

        Assert.NotEmpty(seen);
        Assert.All(seen, Assert.True);
        Assert.False(originals.IsRunning);
    }

    private sealed class Reports<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    // ---------------- Videos and models ----------------

    /// <summary>Does what the test says when a frame is asked for.</summary>
    private sealed class Frames(Func<string, RasterImage?> answer) : IVideoFrameExtractor
    {
        public Task<RasterImage?> ExtractPosterFrameAsync(string path, int maxLongSide, CancellationToken cancellationToken) => Task.FromResult(answer(path));
    }

    [Fact]
    public async Task A_video_is_not_given_up_because_windows_was_busy()
    {
        var busy = true;
        await using var host = new TestHost(s => s.AddSingleton<IVideoFrameExtractor>(new Frames(_ => busy ? throw new DecoderBusyException("stuck") : new RasterImage(64, 48, new byte[64 * 48 * 4], 1))));
        await host.CreateLibraryAsync();
        Fixtures.QuickTime(Path.Combine(host.SourceDir("in"), "v.mov"), TimeSpan.FromSeconds(5), new DateTime(2020, 1, 1));
        await host.ImportAsync(host.SourceDir("in"), ImportMode.AddInPlace);

        Assert.Equal(0, await host.Thumbnails.ProcessPendingAsync(10, CancellationToken.None)); // 0: the background work rests before it tries again
        Assert.Equal(1, await host.Assets.CountPendingThumbnailsAsync(CancellationToken.None));

        busy = false;
        Assert.Equal(1, await host.Thumbnails.ProcessPendingAsync(10, CancellationToken.None));
        Assert.Equal(0, await host.Assets.CountPendingThumbnailsAsync(CancellationToken.None));
        Assert.NotNull(await host.Thumbnails.GetOrCreateAsync((await host.AllAsync())[0].Id, ThumbnailSize.Small, CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_disk_unplugged_while_a_thumbnail_is_made_does_not_leave_the_photo_without_one(bool throws)
    {
        var unplug = true;
        await using var host = new TestHost(s => s.AddSingleton<IVideoFrameExtractor>(new Frames(path =>
        {
            if (!unplug) return new RasterImage(64, 48, new byte[64 * 48 * 4], 1);
            File.Move(path, path + ".away");
            return throws ? throw new IOException("The device is not connected.") : null;
        })));
        await host.CreateLibraryAsync();
        var video = Path.Combine(host.SourceDir("disk"), "v.mov");
        Fixtures.QuickTime(video, TimeSpan.FromSeconds(5), new DateTime(2020, 1, 1));
        await host.ImportAsync(host.SourceDir("disk"), ImportMode.AddInPlace);
        await host.Thumbnails.ProcessPendingAsync(10, CancellationToken.None);
        Assert.False((await host.AllAsync()).Single().IsAvailable);

        unplug = false;
        File.Move(video + ".away", video);
        await host.Maintenance.VerifyAsync(false, null, CancellationToken.None);

        Assert.Equal(1, await host.Assets.CountPendingThumbnailsAsync(CancellationToken.None));
        Assert.Equal(1, await host.Thumbnails.ProcessPendingAsync(10, CancellationToken.None));
    }

    [Fact]
    public void A_model_replaced_while_it_is_used_lives_until_its_last_user_ends()
    {
        var made = new List<Thing>();
        using var shared = new SharedUntilReplaced<Thing>(() =>
        {
            made.Add(new Thing());
            return made[^1];
        });
        var (a, b) = (shared.Rent(), shared.Rent());
        Assert.Same(a.Value, b.Value);

        shared.Reset();
        using (var next = shared.Rent()) Assert.NotSame(a.Value, next.Value);
        Assert.False(made[0].Disposed);
        a.Dispose();
        a.Dispose(); // twice counts once
        Assert.False(made[0].Disposed);
        b.Dispose();
        Assert.True(made[0].Disposed);
        Assert.False(made[1].Disposed); // nobody uses it, and it has not been replaced

        shared.Reset();
        Assert.True(made[1].Disposed);
        Assert.Equal(2, made.Count);
    }

    private sealed class Thing : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }
}
