using Microsoft.Extensions.DependencyInjection;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Common;
using PhotosWindows.Application.Devices;
using PhotosWindows.Application.Import;
using PhotosWindows.Application.Library;
using PhotosWindows.Application.Thumbnails;
using PhotosWindows.Domain;
using PhotosWindows.Infrastructure.Logging;
using PhotosWindows.Integration.Tests.Support;

namespace PhotosWindows.Integration.Tests;

/// <summary>What a second person found reading the whole change (audit of 2026-12-25): each test fails without its correction.</summary>
public sealed class SecondReviewTests
{
    [Fact]
    public async Task A_backup_brings_the_photos_that_arrive_while_it_is_being_made()
    {
        Action? whenCatalogIsCopied = null;
        await using var host = new TestHost(s => s.Intercept<ICatalogStore>((method, _) =>
        {
            if (method != nameof(ICatalogStore.BackupToAsync)) return;
            Interlocked.Exchange(ref whenCatalogIsCopied, null)?.Invoke();
        }));
        await host.CreateLibraryAsync();
        Fixtures.Jpeg(Path.Combine(host.SourceDir("before"), "a.jpg"), new Fixtures.PhotoSpec { Seed = 1 });
        Fixtures.Jpeg(Path.Combine(host.SourceDir("phone"), "b.jpg"), new Fixtures.PhotoSpec { Seed = 2 });
        await host.ImportAsync(host.SourceDir("before"), ImportMode.CopyToLibrary);
        whenCatalogIsCopied = () => host.ImportAsync(host.SourceDir("phone"), ImportMode.CopyToLibrary).GetAwaiter().GetResult();

        var backup = await host.Backup.CreateBackupAsync(Path.Combine(host.Root, "backups"), includeManagedOriginals: true, null, CancellationToken.None);
        var restored = await host.Backup.RestoreAsNewLibraryAsync(backup, host.Libraries, CancellationToken.None);

        var photos = await host.AllAsync();
        Assert.Equal(2, photos.Count);
        foreach (var photo in photos) Assert.True(File.Exists(restored.Resolve((await host.Assets.GetOriginalFileAsync(photo.Id, CancellationToken.None))!)), photo.FileName + " is in the catalog of the backup but its file did not come");
    }

    [Fact]
    public async Task While_a_catalog_is_being_restored_the_library_belongs_to_this_copy_of_the_app()
    {
        string? root = null;
        var free = new List<bool>();
        await using var host = new TestHost(s => s.Intercept<ICatalogStore>((method, _) =>
        {
            if (method != nameof(ICatalogStore.ReleaseConnections) || root is null) return;
            using var other = LibraryLock.TryTake(root);
            free.Add(other is not null);
        }));
        var library = await host.CreateLibraryAsync();
        var backup = await host.Backup.CreateBackupAsync(Path.Combine(host.Root, "backups"), false, null, CancellationToken.None);
        root = library.RootPath;
        await host.Backup.RestoreCatalogInPlaceAsync(backup, CancellationToken.None);
        root = null;
        Assert.NotEmpty(free);
        Assert.DoesNotContain(true, free);
    }

    [Fact]
    public async Task An_import_of_the_restored_catalog_is_not_left_running_for_ever()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var job = await host.Jobs.CreateJobAsync(ImportMode.AddInPlace, false, [Path.Combine(host.Sources, "a.jpg")], DateTime.UtcNow, CancellationToken.None);
        await host.Jobs.SetJobStatusAsync(job, ImportJobStatus.Running, null, CancellationToken.None);
        var backup = await host.Backup.CreateBackupAsync(Path.Combine(host.Root, "backups"), false, null, CancellationToken.None);
        await host.Backup.RestoreCatalogInPlaceAsync(backup, CancellationToken.None);
        Assert.Equal(ImportJobStatus.Interrupted, (await host.Jobs.GetJobAsync(job, CancellationToken.None))!.Status);
    }

    [Fact]
    public async Task Cancelling_when_the_catalog_is_already_restored_does_not_leave_the_app_without_a_library()
    {
        using var cancel = new CancellationTokenSource();
        var copied = false;
        await using var host = new TestHost(s => s.Intercept<ICatalogStore>((method, _) =>
        {
            if (copied && method == nameof(ICatalogStore.ReleaseConnections)) cancel.Cancel();
        }));
        await host.CreateLibraryAsync();
        var backup = await host.Backup.CreateBackupAsync(Path.Combine(host.Root, "backups"), false, null, CancellationToken.None);
        copied = true;
        await host.Backup.RestoreCatalogInPlaceAsync(backup, cancel.Token);
        Assert.True(cancel.IsCancellationRequested);
        Assert.NotNull(host.Libs.Current);
    }

    [Fact]
    public async Task A_second_import_is_refused_before_it_writes_anything_down()
    {
        using var reading = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        await using var host = new TestHost(s => s.Intercept<IMetadataReader>((method, _) =>
        {
            if (method != nameof(IMetadataReader.Read)) return;
            reading.Set();
            goOn.Wait(TimeSpan.FromSeconds(30));
        }));
        await host.CreateLibraryAsync();
        Fixtures.Jpeg(Path.Combine(host.SourceDir("one"), "a.jpg"), new Fixtures.PhotoSpec { Seed = 1 });
        Fixtures.Jpeg(Path.Combine(host.SourceDir("two"), "b.jpg"), new Fixtures.PhotoSpec { Seed = 2 });
        var first = Task.Run(() => host.ImportAsync(host.SourceDir("one"), ImportMode.CopyToLibrary));
        Assert.True(reading.Wait(TimeSpan.FromSeconds(30)));

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => host.ImportAsync(host.SourceDir("two"), ImportMode.CopyToLibrary));
        Assert.Equal(UserError.ImportRunning, UserErrors.Of(refused));
        var phone = new FakeDevice();
        phone.Add("DCIM", "IMG_0001.JPG", [1, 2, 3]);
        var items = await phone.ListMediaAsync(null, CancellationToken.None);
        refused = await Assert.ThrowsAsync<InvalidOperationException>(() => host.Get<PhoneImportCoordinator>().ImportAsync(phone, [.. items], [.. items], PhoneImportMode.KeepOnDevice, null, null, CancellationToken.None));
        Assert.Equal(UserError.ImportRunning, UserErrors.Of(refused));
        Assert.Empty(phone.Log);

        goOn.Set();
        Assert.Equal(1, (await first).Imported);
        Assert.Single(await host.Jobs.GetJobsAsync(10, CancellationToken.None));
        Assert.Equal(1, (await host.ImportAsync(host.SourceDir("two"), ImportMode.CopyToLibrary)).Imported); // and now it can
    }

    [Fact]
    public async Task An_import_that_cannot_start_does_not_block_the_next_ones()
    {
        await using var host = new TestHost();
        Fixtures.Jpeg(Path.Combine(host.SourceDir("one"), "a.jpg"));
        await Assert.ThrowsAnyAsync<Exception>(() => host.Import.ResumeAsync(1, null, CancellationToken.None)); // no library is open
        Assert.False(host.Import.IsRunning);
        await host.CreateLibraryAsync();
        Assert.Equal(1, (await host.ImportAsync(host.SourceDir("one"), ImportMode.CopyToLibrary)).Imported);
    }

    [Fact]
    public async Task Two_photos_with_the_same_name_and_identical_sidecars_enter_together()
    {
        // The first one is saved late: its sidecar is already in the library's folder, and not yet in the catalog.
        var saves = 0;
        await using var host = new TestHost(s => s.Intercept<IAssetRepository>((method, _) =>
        {
            if (method == nameof(IAssetRepository.InsertAsync) && Interlocked.Increment(ref saves) == 1) Thread.Sleep(1500);
        }));
        await host.CreateLibraryAsync();
        foreach (var (folder, seed) in new[] { ("card/100", 1), ("card/101", 2) })
        {
            Fixtures.Jpeg(Path.Combine(host.SourceDir(folder), "IMG_0001.JPG"), new Fixtures.PhotoSpec { Seed = seed });
            Fixtures.Xmp(Path.Combine(host.SourceDir(folder), "IMG_0001.xmp"), "Same", ["trip"]);
        }

        var result = await host.ImportAsync(host.SourceDir("card"), ImportMode.CopyToLibrary);
        Assert.Equal((4, 0), (result.Imported, result.Failed)); // the two photos and their two sidecars
    }

    /// <summary>
    /// A copy that a crash left without a catalog entry is used by one photo, not by all that ask for it at once: the
    /// catalog refused the second one. The same happened, very rarely, with a copy that another photo had just stored.
    /// </summary>
    [Fact]
    public async Task A_copy_without_a_catalog_entry_is_used_by_one_photo_only()
    {
        var saves = 0;
        await using var host = new TestHost(s => s.Intercept<IAssetRepository>((method, _) =>
        {
            if (method == nameof(IAssetRepository.InsertAsync) && Interlocked.Increment(ref saves) == 1) Thread.Sleep(1500);
        }));
        var library = await host.CreateLibraryAsync();
        foreach (var (folder, seed) in new[] { ("card/100", 1), ("card/101", 2) })
        {
            Fixtures.Jpeg(Path.Combine(host.SourceDir(folder), "IMG_0001.JPG"), new Fixtures.PhotoSpec { Seed = seed });
            Fixtures.Xmp(Path.Combine(host.SourceDir(folder), "IMG_0001.xmp"), "Same", ["trip"]);
        }

        // Where the photos go: found out by importing another one of the same date.
        Fixtures.Jpeg(Path.Combine(host.SourceDir("before"), "other.jpg"), new Fixtures.PhotoSpec { Seed = 3 });
        await host.ImportAsync(host.SourceDir("before"), ImportMode.CopyToLibrary);
        Interlocked.Exchange(ref saves, 0);
        var month = Path.GetDirectoryName(Assert.Single(Directory.GetFiles(library.OriginalsPath, "*", SearchOption.AllDirectories)))!;
        File.Copy(Path.Combine(host.SourceDir("card/100"), "IMG_0001.xmp"), Path.Combine(month, "IMG_0001.xmp"));

        var result = await host.ImportAsync(host.SourceDir("card"), ImportMode.CopyToLibrary);
        Assert.Equal((4, 0), (result.Imported, result.Failed));
        Assert.Equal(2, Directory.GetFiles(month, "*.xmp").Length); // the one that was there, and one more
    }

    [Fact]
    public async Task A_cache_folder_that_cannot_be_used_does_not_close_the_library_out()
    {
        await using var host = new TestHost();
        var library = await host.CreateLibraryAsync();
        var blocked = Path.Combine(host.Root, "a file, not a folder");
        await File.WriteAllTextAsync(blocked, "x");

        await Assert.ThrowsAnyAsync<IOException>(() => host.Libs.SetCacheLocationAsync(blocked, CancellationToken.None));
        Assert.Equal(library.CachePath, (await host.Libs.OpenAsync(library.RootPath, CancellationToken.None)).CachePath);

        // The disk where the cache was is not connected today.
        var disk = Path.Combine(host.Root, "disk");
        var moved = await host.Libs.SetCacheLocationAsync(disk, CancellationToken.None);
        Assert.StartsWith(disk, moved.CachePath, StringComparison.OrdinalIgnoreCase);
        host.Libs.Close();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Move(disk, disk + " (unplugged)");
        await File.WriteAllTextAsync(disk, "x");
        var opened = await host.Libs.OpenAsync(library.RootPath, CancellationToken.None);
        Assert.Equal(Path.Combine(library.RootPath, LibraryManager.CacheFolder), opened.CachePath);
        host.Libs.Close();
        File.Delete(disk);
        Directory.Move(disk + " (unplugged)", disk);
        Assert.Equal(moved.CachePath, (await host.Libs.OpenAsync(library.RootPath, CancellationToken.None)).CachePath);
    }

    [Fact]
    public async Task Half_a_copy_of_the_catalog_is_not_left_behind()
    {
        await using var host = new TestHost();
        var library = await host.CreateLibraryAsync();
        host.Libs.Close();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var damaged = Path.Combine(host.Root, "damaged.db");
        var bytes = await File.ReadAllBytesAsync(library.DatabasePath);
        await File.WriteAllBytesAsync(damaged, bytes[..(bytes.Length / 2 / 4096 * 4096)]); // the copy starts, and stops half way
        var target = Path.Combine(host.Root, "copy.db");
        await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => host.Get<ICatalogStore>().BackupDatabaseAsync(damaged, target, CancellationToken.None));
        Assert.False(File.Exists(target));

        // One that was already there is not ours to delete.
        await File.WriteAllTextAsync(target, "an earlier copy");
        await Assert.ThrowsAsync<IOException>(() => host.Get<ICatalogStore>().BackupDatabaseAsync(damaged, target, CancellationToken.None));
        Assert.Equal("an earlier copy", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task A_missing_photo_is_not_linked_to_the_file_of_another_one()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var file = Fixtures.Jpeg(Path.Combine(host.SourceDir("outside"), "a.jpg"), new Fixtures.PhotoSpec { Seed = 1 });
        await host.ImportAsync(host.SourceDir("outside"), ImportMode.AddInPlace);
        await host.ImportAsync(host.SourceDir("outside"), ImportMode.CopyToLibrary, duplicates: true);
        var other = Fixtures.Jpeg(Path.Combine(host.SourceDir("outside"), "b.jpg"), new Fixtures.PhotoSpec { Seed = 2 });
        await host.ImportAsync(host.SourceDir("outside"), ImportMode.AddInPlace);
        File.Delete(file);
        Directory.CreateDirectory(Path.Combine(host.Root, "new place"));
        File.Move(other, Path.Combine(host.Root, "new place", "b.jpg"));

        var report = await host.Maintenance.VerifyAsync(false, null, CancellationToken.None);
        Assert.Equal(2, report.MissingFiles.Count);
        // The whole disk is searched, the library included: b is found; a only has the file of the other photo.
        Assert.Equal(1, await host.Maintenance.RelinkMissingAsync(report.MissingFiles, host.Root, CancellationToken.None));
    }

    [Theory]
    [InlineData(ThumbnailSize.Small)]
    [InlineData(ThumbnailSize.Large)]
    public async Task A_picture_that_cannot_be_kept_is_shown_and_its_photo_is_not_marked_as_unreadable(ThumbnailSize size)
    {
        var full = true;
        await using var host = new TestHost(s => s.Intercept<IThumbnailStore>((method, _) =>
        {
            if (full && method == nameof(IThumbnailStore.SaveAsync)) throw new IOException("There is not enough space on the disk.");
        }));
        var library = await host.CreateLibraryAsync();
        Fixtures.Jpeg(Path.Combine(host.SourceDir("p"), "a.jpg"));
        await host.ImportAsync(host.SourceDir("p"), ImportMode.CopyToLibrary);
        var id = (await host.AllAsync()).Single().Id;
        if (size == ThumbnailSize.Large)
        {
            if (Directory.Exists(library.ThumbnailsPath)) Directory.Delete(library.ThumbnailsPath, recursive: true);
            await File.WriteAllTextAsync(library.ThumbnailsPath, "x");
        }

        // Asked for by the background: after a request from the screen the pending ones wait two seconds.
        var picture = await host.Thumbnails.GetOrCreateAsync(id, size, ThumbnailPriority.Background, CancellationToken.None);
        Assert.NotNull(await picture!.ReadAsync(CancellationToken.None));
        Assert.NotEqual(ThumbnailState.Failed, (await host.AllAsync()).Single().ThumbnailState);

        if (size == ThumbnailSize.Large) File.Delete(library.ThumbnailsPath);
        full = false;
        await host.Thumbnails.ProcessPendingAsync(10, CancellationToken.None);
        Assert.Equal(ThumbnailState.Ready, (await host.AllAsync()).Single().ThumbnailState);
    }

    [Fact]
    public void The_slideshow_waits_for_the_photo_that_is_still_opening()
    {
        var show = new Application.Memories.SlideshowState(3);
        Assert.False(show.Tick(shown: false));
        Assert.Equal(0, show.Index);
        Assert.True(show.Tick(shown: true));
        Assert.Equal(1, show.Index);
    }

    [Theory]
    [InlineData(@"Could not find file 'D:\Ann's photos\Mary O'Neil.jpg'.")]
    [InlineData(@"Could not open D:\Ann's photos\Mary O'Neil.jpg")]
    [InlineData(@"Could not open ""D:\Ann's photos\Mary O'Neil.jpg"" now")]
    public void Paths_with_an_apostrophe_do_not_reach_the_log(string message)
    {
        var text = LogRedactor.Paths(message);
        foreach (var personal in new[] { "Ann", "photos", "Mary", "Neil" }) Assert.DoesNotContain(personal, text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(".jpg", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_quoted_paths_are_hidden_one_by_one()
    {
        var text = LogRedactor.Paths(@"Copied 'D:\a\one.jpg' to 'E:\b\two.png' in 3 ms");
        Assert.Matches("^Copied '<[0-9a-f]{6}\\.jpg>' to '<[0-9a-f]{6}\\.png>' in 3 ms$", text);
    }

    [Fact]
    public void The_album_of_places_is_only_that_of_its_library()
    {
        var here = Guid.NewGuid();
        var saved = new PlacesPreferences { AlbumId = 7, AlbumLibraryId = here };
        Assert.Equal(7, saved.AlbumIn(here));
        Assert.Null(saved.AlbumIn(Guid.NewGuid()));
        Assert.Equal(7, (saved with { AlbumLibraryId = null }).AlbumIn(here)); // saved by 0.2.0, that did not say of which
    }
}
