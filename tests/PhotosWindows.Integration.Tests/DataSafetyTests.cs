using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Backup;
using PhotosWindows.Application.Common;
using PhotosWindows.Application.Devices;
using PhotosWindows.Application.Export;
using PhotosWindows.Application.Import;
using PhotosWindows.Application.Library;
using PhotosWindows.Application.Maintenance;
using PhotosWindows.Application.Thumbnails;
using PhotosWindows.Domain;
using PhotosWindows.Infrastructure.Logging;
using PhotosWindows.Integration.Tests.Support;

namespace PhotosWindows.Integration.Tests;

/// <summary>Nothing is lost or left half done: two windows, full disks, interrupted copies, changed originals.</summary>
public class DataSafetyTests
{
    /// <summary>A disk whose free space the test decides.</summary>
    private sealed class FakeVolume : IVolumeInspector
    {
        public long? Free { get; set; }
        public long? FreeBytes(string path) => Free;
        public long? MaxFileBytes(string path) => null;
    }

    private static (TestHost Host, FakeVolume Volume) HostWithVolume(Action<IServiceCollection>? more = null)
    {
        var volume = new FakeVolume();
        return (new TestHost(s =>
        {
            s.AddSingleton<IVolumeInspector>(volume);
            more?.Invoke(s);
        }), volume);
    }

    private static string Photos(TestHost host, string folder, int count, int seed = 0, int width = 120)
    {
        var dir = host.SourceDir(folder);
        for (var i = 0; i < count; i++) Fixtures.Jpeg(Path.Combine(dir, $"{folder}{i:000}.jpg"), new Fixtures.PhotoSpec { Seed = seed + i, Width = width, Height = width * 2 / 3 });
        return dir;
    }

    // ---- 1.1 Two windows ----

    [Fact]
    public async Task A_second_app_cannot_open_the_library_and_never_interrupts_the_first_ones_import()
    {
        await using var first = new TestHost();
        var library = await first.CreateLibraryAsync();
        var job = await first.Jobs.CreateJobAsync(ImportMode.AddInPlace, false, ["Z:\\x.jpg"], DateTime.UtcNow, CancellationToken.None);
        await first.Jobs.SetJobStatusAsync(job, ImportJobStatus.Running, null, CancellationToken.None);

        await using var second = new TestHost();
        var refused = await Assert.ThrowsAsync<LibraryOpenException>(() => second.Libs.OpenAsync(library.RootPath, CancellationToken.None));

        Assert.Equal(LibraryOpenError.InUse, refused.Error);
        Assert.Null(second.Get<ILibraryContext>().Current);
        Assert.Equal(ImportJobStatus.Running, (await first.Jobs.GetJobAsync(job, CancellationToken.None))!.Status);

        // Closing the first one is enough to open it in the second, and its own reopening always works.
        await first.Libs.OpenAsync(library.RootPath, CancellationToken.None);
        first.Libs.Close();
        await second.Libs.OpenAsync(library.RootPath, CancellationToken.None);
        Assert.Equal(ImportJobStatus.Interrupted, (await second.Jobs.GetJobAsync(job, CancellationToken.None))!.Status);
    }

    [Fact]
    public async Task A_lock_file_left_by_a_crash_does_not_block_the_library()
    {
        await using var host = new TestHost();
        var library = await host.CreateLibraryAsync();
        host.Libs.Close();
        await File.WriteAllTextAsync(Path.Combine(library.RootPath, LibraryManager.LockFileName), "left behind");
        Assert.Equal(library.RootPath, (await host.Libs.OpenAsync(library.RootPath, CancellationToken.None)).RootPath);
    }

    [Fact]
    public async Task Failing_to_open_another_library_keeps_the_current_one_open_and_locked()
    {
        await using var host = new TestHost();
        var library = await host.CreateLibraryAsync();
        await Assert.ThrowsAsync<LibraryOpenException>(() => host.Libs.OpenAsync(host.Sources, CancellationToken.None));
        Assert.Equal(library.RootPath, host.Get<ILibraryContext>().Current!.RootPath);
        await using var other = new TestHost();
        Assert.Equal(LibraryOpenError.InUse, (await Assert.ThrowsAsync<LibraryOpenException>(() => other.Libs.OpenAsync(library.RootPath, CancellationToken.None))).Error);
    }

    // ---- 1.2 and 1.3 Importing from the phone in batches ----

    private static FakeDevice Phone(TestHost host, int photos)
    {
        var device = new FakeDevice();
        foreach (var file in Directory.EnumerateFiles(Photos(host, "phone", photos, 300)).Order(StringComparer.Ordinal)) device.AddFile("100APPLE", file);
        return device;
    }

    private static long Staged(string root) => Directory.Exists(root) ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) : 0;

    [Fact]
    public async Task The_phone_is_imported_in_batches_that_are_safe_before_the_next_one_starts()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var device = Phone(host, 20);
        var items = await device.ListMediaAsync(null, CancellationToken.None);
        var coordinator = host.Get<PhoneImportCoordinator>();
        coordinator.BatchFiles = 4;
        long most = 0;
        var inLibrary = new List<int>();
        device.AfterRead = _ =>
        {
            most = Math.Max(most, Staged(coordinator.StagingRoot));
            inLibrary.Add(host.AllAsync().GetAwaiter().GetResult().Count);
        };

        var result = await coordinator.ImportAsync(device, items, items, PhoneImportMode.KeepOnDevice, null, null, CancellationToken.None);

        Assert.Equal((20, false, false), (result.Imported, result.DeviceLost, result.DiskFull));
        Assert.True(inLibrary[^1] >= 16, $"only {inLibrary[^1]} photos were in the library while the last batch arrived");
        Assert.True(most <= items.Sum(i => i.Size ?? 0) / 20 * 6, $"{most} bytes were staged at once");
        Assert.Equal(0, Staged(coordinator.StagingRoot));
    }

    [Fact]
    public async Task A_phone_that_does_not_fit_is_refused_before_reading_it_and_a_disk_that_fills_up_keeps_what_was_stored()
    {
        var (host, volume) = HostWithVolume();
        await using var _ = host;
        await host.CreateLibraryAsync();
        var device = Phone(host, 12);
        var items = await device.ListMediaAsync(null, CancellationToken.None);
        var coordinator = host.Get<PhoneImportCoordinator>();
        coordinator.BatchFiles = 4;
        volume.Free = 1000;
        await Assert.ThrowsAsync<InsufficientSpaceException>(() => coordinator.ImportAsync(device, items, items, PhoneImportMode.KeepOnDevice, null, null, CancellationToken.None));
        Assert.DoesNotContain(device.Log, l => l.StartsWith("read", StringComparison.OrdinalIgnoreCase));

        volume.Free = long.MaxValue;
        var reads = 0;
        device.AfterRead = _ => { if (++reads == 6) throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070)); };
        var result = await coordinator.ImportAsync(device, items, items, PhoneImportMode.DeleteAfterVerifiedCopy, new DeviceDeleteConsent(items.Count, DateTime.UtcNow), null, CancellationToken.None);
        Assert.True(result.DiskFull);
        Assert.InRange(result.Imported, 4, 6);
        Assert.Equal(0, result.Deleted);
        Assert.Equal(12, device.Names.Count);
        Assert.Equal(result.Imported, (await host.AllAsync()).Count);
    }

    [Fact]
    public async Task What_a_crash_left_from_the_phone_is_removed()
    {
        await using var host = new TestHost();
        var library = await host.CreateLibraryAsync();
        var coordinator = host.Get<PhoneImportCoordinator>();
        var own = Path.Combine(coordinator.StagingRoot, "abc", "0", "IMG_1.jpg");
        var sibling = Path.Combine(host.Libraries, $".photoswindows-incoming-{library.Id:N}", "abc", "IMG_2.jpg");
        var foreign = Path.Combine(host.Libraries, ".photoswindows-incoming-other", "abc", "IMG_3.jpg");
        foreach (var file in new[] { own, sibling, foreign })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, "x");
        }

        coordinator.CleanStaging();

        Assert.False(File.Exists(own));
        Assert.False(Directory.Exists(Path.GetDirectoryName(Path.GetDirectoryName(sibling)!)));
        Assert.True(File.Exists(foreign), "another library's folder was touched");
    }

    // ---- 1.4 Free space ----

    [Fact]
    public async Task Importing_copies_says_before_starting_that_they_do_not_fit()
    {
        var (host, volume) = HostWithVolume();
        await using var _ = host;
        var library = await host.CreateLibraryAsync();
        var dir = Photos(host, "in", 4);
        volume.Free = 1000;

        var error = await Assert.ThrowsAsync<InsufficientSpaceException>(() => host.ImportAsync(dir, ImportMode.CopyToLibrary));

        Assert.True(error.RequiredBytes > error.AvailableBytes);
        Assert.Empty(await host.Jobs.GetJobsAsync(5, CancellationToken.None));
        Assert.Empty(Directory.EnumerateFiles(library.OriginalsPath, "*", SearchOption.AllDirectories));

        // Photos already in the library may be most of them: the user can go on, and adding without copying never asks.
        Assert.Equal(4, (await host.Import.ImportAsync(new ImportRequest([dir], ImportMode.CopyToLibrary) { AllowLowSpace = true }, null, CancellationToken.None)).NewAssetIds.Count);
        Assert.Equal(3, (await host.ImportAsync(Photos(host, "ref", 3, 50), ImportMode.AddInPlace)).NewAssetIds.Count);
    }

    [Fact]
    public async Task A_disk_that_fills_up_stops_the_import_which_continues_later_without_losing_anything()
    {
        var (full, smallDisk) = (false, true);
        await using var host = new TestHost(s => s.Intercept<IAssetRepository>((method, _) =>
        {
            if (method == "InsertAsync" && full) throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070));
        }));
        var settings = host.Get<ISettingsStore>();
        settings.Save(settings.Load() with { MaxBackgroundWorkers = 1 });
        var library = await host.CreateLibraryAsync();
        var dir = Photos(host, "in", 12);
        host.Import.AssetImported += (_, _) => full = smallDisk;

        await Assert.ThrowsAsync<InsufficientSpaceException>(() => host.ImportAsync(dir, ImportMode.CopyToLibrary));

        var job = Assert.Single(await host.Jobs.GetJobsAsync(5, CancellationToken.None));
        Assert.Equal((ImportJobStatus.Interrupted, 0), (job.Status, job.Failed));
        Assert.Empty(Directory.EnumerateFiles(library.OriginalsPath, "*" + PathSafety.PartialSuffix, SearchOption.AllDirectories));

        (full, smallDisk) = (false, false); // there is room now
        await host.Import.ResumeAsync(job.Id, null, CancellationToken.None);
        Assert.Equal(12, (await host.AllAsync()).Count);
        Assert.Equal(12, Directory.EnumerateFiles(library.OriginalsPath, "*.jpg", SearchOption.AllDirectories).Count());
    }

    [Fact]
    public async Task Exporting_checks_the_space_and_leaves_no_half_written_file()
    {
        var (host, volume) = HostWithVolume();
        await using var _ = host;
        await host.CreateLibraryAsync();
        await host.ImportAsync(Photos(host, "in", 3), ImportMode.AddInPlace);
        var ids = (await host.AllAsync()).Select(a => a.Id).ToList();
        var output = Path.Combine(host.Root, "out");
        volume.Free = 10;
        await Assert.ThrowsAsync<InsufficientSpaceException>(() => host.Export.ExportAsync(ids, output, new ExportOptions { Kind = ExportKind.Original }, null, CancellationToken.None));
        Assert.False(Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any());
        volume.Free = long.MaxValue;
        Assert.Equal(3, (await host.Export.ExportAsync(ids, output, new ExportOptions(), null, CancellationToken.None)).Count(r => r.Error is null));
    }

    // ---- 1.12 Library backup that can continue ----

    [Fact]
    public async Task An_interrupted_library_backup_continues_and_does_not_copy_again_what_is_intact()
    {
        var (host, volume) = HostWithVolume();
        await using var _ = host;
        await host.CreateLibraryAsync();
        await host.ImportAsync(Photos(host, "in", 10, width: 300), ImportMode.CopyToLibrary);
        var destination = Path.Combine(host.Root, "backups");
        using var stop = new CancellationTokenSource();
        var seen = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Backup.CreateBackupAsync(destination, true,
            new Immediate<BackupProgress>(p => { if (p.Stage == "originals" && ++seen == 6) stop.Cancel(); }), stop.Token));
        Assert.Empty(BackupService.FindBackups(destination));
        var partial = Assert.Single(Directory.EnumerateDirectories(destination));
        var copied = Directory.EnumerateFiles(Path.Combine(partial, "originals"), "*.jpg", SearchOption.AllDirectories).ToList();
        Assert.InRange(copied.Count, 3, 9);

        // One of the copies is damaged and another is no longer in the library.
        await File.WriteAllTextAsync(copied[0], "damaged");
        await File.WriteAllTextAsync(Path.Combine(partial, "originals", "stray.jpg"), "not ours");
        var intact = copied[1];
        var created = File.GetCreationTimeUtc(intact);

        var backup = await host.Backup.CreateBackupAsync(destination, true, null, CancellationToken.None);

        var check = await host.Backup.VerifyAsync(backup, CancellationToken.None);
        Assert.True(check.IsValid, string.Join(";", check.Problems));
        Assert.Equal(10, check.Manifest!.Files.Count(f => f.Path.StartsWith("originals/", StringComparison.Ordinal)));
        Assert.Equal(created, File.GetCreationTimeUtc(Path.Combine(backup, Path.GetRelativePath(partial, intact))));
        Assert.Equal([backup], Directory.EnumerateDirectories(destination));

        volume.Free = 10;
        host.Clock.UtcNow = host.Clock.UtcNow.AddMinutes(1);
        await Assert.ThrowsAsync<InsufficientSpaceException>(() => host.Backup.CreateBackupAsync(destination, true, null, CancellationToken.None));
    }

    [Fact]
    public async Task Verifying_and_restoring_report_progress_and_can_be_cancelled()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        await host.ImportAsync(Photos(host, "in", 5), ImportMode.CopyToLibrary);
        var backup = await host.Backup.CreateBackupAsync(Path.Combine(host.Root, "b"), true, null, CancellationToken.None);
        var reports = new List<BackupProgress>();
        await host.Backup.VerifyAsync(backup, new Immediate<BackupProgress>(reports.Add), CancellationToken.None);
        Assert.Contains(reports, r => r.Total == 7 && r.Done == 7);

        using var stop = new CancellationTokenSource();
        var before = Directory.EnumerateDirectories(host.Libraries).Order().ToList();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Backup.RestoreAsNewLibraryAsync(backup, host.Libraries,
            new Immediate<BackupProgress>(p => { if (p.Stage == "restore" && p.Done == 3) stop.Cancel(); }), stop.Token));
        Assert.Equal(before, Directory.EnumerateDirectories(host.Libraries).Order());
        Assert.NotNull(host.Get<ILibraryContext>().Current);
    }

    // ---- 1.5 Moved files ----

    [Fact]
    public async Task Looking_for_moved_files_reports_progress_and_can_be_cancelled()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var dir = Photos(host, "in", 6);
        await host.ImportAsync(dir, ImportMode.AddInPlace);
        var moved = Path.Combine(host.Sources, "moved");
        Directory.Move(dir, moved);
        var report = await host.Maintenance.VerifyAsync(false, null, CancellationToken.None);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Maintenance.RelinkMissingAsync(report.MissingFiles, host.Sources, null, stop.Token));
        var progress = new List<RelinkProgress>();
        Assert.Equal(6, await host.Maintenance.RelinkMissingAsync(report.MissingFiles, host.Sources, new Immediate<RelinkProgress>(progress.Add), CancellationToken.None));
        Assert.Equal((6, 6), (progress[^1].Relinked, progress[^1].Total));
    }

    // ---- 1.8 Originals changed outside the app ----

    [Fact]
    public async Task An_original_changed_outside_the_app_is_read_again_and_keeps_what_the_user_wrote()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var dir = Photos(host, "in", 2);
        await host.ImportAsync(dir, ImportMode.AddInPlace);
        while (await host.Thumbnails.ProcessPendingAsync(20, CancellationToken.None) > 0) { }
        var photo = (await host.AllAsync())[0];
        await host.Organization.UpdateDetailsAsync(photo.Id, new AssetDetailsUpdate("My title", "My words", 4, new GeoLocation(1, 2)), CancellationToken.None);
        await host.Organization.AddKeywordsAsync([photo.Id], ["mine"], CancellationToken.None);
        var path = (await host.Assets.GetOriginalFileAsync(photo.Id, CancellationToken.None))!.StoredPath;
        var oldThumbnail = await host.Thumbnails.TryGetCached(photo, ThumbnailSize.Small)!.ReadAsync(CancellationToken.None);
        Assert.NotNull(oldThumbnail);

        File.Delete(path);
        Fixtures.Jpeg(path, new Fixtures.PhotoSpec { Seed = 900, Width = 200, Height = 300 });
        var written = (Fixtures.Sha256(path), File.GetLastWriteTimeUtc(path));
        var report = await host.Maintenance.VerifyAsync(true, null, CancellationToken.None);
        var changed = Assert.Single(report.ChangedFiles);

        Assert.Equal(1, await host.Maintenance.RefreshChangedAsync(report.ChangedFiles, null, CancellationToken.None));

        Assert.Equal(written, (Fixtures.Sha256(path), File.GetLastWriteTimeUtc(path)));
        var asset = (await host.Assets.GetAsync(photo.Id, CancellationToken.None))!;
        Assert.Equal((200, 300, "My title", "My words", 4), (asset.PixelWidth, asset.PixelHeight, asset.Title, asset.Description, asset.Rating));
        Assert.Equal(1, asset.Location!.Value.Latitude);
        Assert.Equal(["mine"], await host.Organization.GetKeywordsForAsync(photo.Id, CancellationToken.None));
        Assert.Equal((written.Item1, new FileInfo(path).Length), ((await host.Assets.GetOriginalFileAsync(photo.Id, CancellationToken.None))!.Sha256, asset.FileSize));
        Assert.Equal((ThumbnailState.Pending, null), (asset.ThumbnailState, asset.PerceptualHash));
        while (await host.Thumbnails.ProcessPendingAsync(20, CancellationToken.None) > 0) { }
        Assert.NotEqual(oldThumbnail, await host.Thumbnails.TryGetCached(photo, ThumbnailSize.Small)!.ReadAsync(CancellationToken.None));
        Assert.True((await host.Maintenance.VerifyAsync(true, null, CancellationToken.None)).IsHealthy);
        Assert.Equal(changed.Id, (await host.Assets.GetOriginalFileAsync(photo.Id, CancellationToken.None))!.Id);
    }

    // ---- 1.10 Logs ----

    [Fact]
    public async Task Logs_have_no_paths_or_file_names_but_keep_the_error_and_the_stack()
    {
        await using var host = new TestHost();
        var folder = Path.Combine(host.Root, "logs");
        using (var provider = new RollingFileLoggerProvider(folder))
        {
            var logger = provider.CreateLogger("Test.Category");
            try
            {
                using var _ = File.OpenRead(Path.Combine(host.Root, "Familia Secreta", "Boda de Alguien.heic"));
            }
            catch (IOException ex)
            {
                logger.LogWarning(ex, "Import failed for {File}", "Boda de Alguien.heic");
                logger.LogError(new InvalidOperationException(@"Sharing violation on \\nas\Familia Secreta\Boda de Alguien.mov", ex), "Opened library {Name} at {Path}", "Familia Secreta", @"D:\Fotos de Familia Secreta\x");
                logger.LogInformation("Import {JobId} finished: {Imported} imported in {Elapsed}", 7, 12, TimeSpan.FromSeconds(3));
            }
        }

        var text = await File.ReadAllTextAsync(Assert.Single(Directory.EnumerateFiles(folder)));
        Assert.DoesNotContain("Secreta", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Alguien", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("nas", text, StringComparison.Ordinal);
        Assert.Contains("NotFoundException", text);
        Assert.Contains("InvalidOperationException", text);
        Assert.Contains(".heic", text);
        Assert.Contains("Logs_have_no_paths", text); // the stack is there
        Assert.Contains("Import 7 finished: 12 imported", text);
        Assert.Contains("HRESULT 0x", text);
    }
}

/// <summary>Reports on the calling thread, so a test can react at an exact step.</summary>
public sealed class Immediate<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}
