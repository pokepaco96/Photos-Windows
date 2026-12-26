using System.Diagnostics;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Backup;
using PhotosWindows.Application.Library;
using PhotosWindows.Domain;
using PhotosWindows.Integration.Tests.Support;
using Xunit.Abstractions;

namespace PhotosWindows.Integration.Tests;

/// <summary>
/// The app is killed (power cut, Task Manager) at many different moments of its long operations. Whatever the moment, the
/// catalog must open, no photo may be lost or duplicated, and the work can go on.
/// </summary>
public class CrashTests(ITestOutputHelper output)
{
    private readonly Random _random = new(20261224);

    /// <summary>Runs the harness and kills it after <paramref name="milliseconds"/> of work. True when it had not finished.</summary>
    private static bool RunAndKill(string operation, TestHost host, string library, string argument, int milliseconds)
    {
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { Path.Combine(AppContext.BaseDirectory, "PhotosWindows.CrashHarness.dll"), operation, Path.Combine(host.Root, "harness-profile"), library, argument }) info.ArgumentList.Add(a);
        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync();
        if (process.StandardOutput.ReadLine() != "READY") throw new InvalidOperationException("The harness did not start: " + errors.GetAwaiter().GetResult());
        if (process.WaitForExit(milliseconds))
        {
            if (process.ExitCode != 0) throw new InvalidOperationException($"{operation} failed: " + errors.GetAwaiter().GetResult());
            return false;
        }

        process.Kill(entireProcessTree: true);
        process.WaitForExit();
        return true;
    }

    /// <summary>How long the operation takes when nobody interrupts it.</summary>
    private static int Duration(Func<bool> run)
    {
        var sw = Stopwatch.StartNew();
        if (run()) throw new InvalidOperationException("The operation did not finish in a minute.");
        return Math.Max(20, (int)sw.ElapsedMilliseconds);
    }

    private static List<(string Path, string Sha)> MakePhotos(string folder, int count, int seed)
    {
        Directory.CreateDirectory(folder);
        return Enumerable.Range(0, count).Select(i =>
        {
            var file = Fixtures.Jpeg(Path.Combine(folder, $"IMG_{i:0000}.jpg"), new Fixtures.PhotoSpec { Seed = seed + i, Width = 90, Height = 60 });
            return (file, Fixtures.Sha256(file));
        }).ToList();
    }

    private static async Task<List<string>> StoredHashesAsync(TestHost host)
    {
        var library = host.Get<ILibraryContext>().Current!;
        var hashes = new List<string>();
        foreach (var asset in await host.AllAsync())
        {
            var file = (await host.Assets.GetOriginalFileAsync(asset.Id, CancellationToken.None))!;
            Assert.Equal(file.Sha256, Fixtures.Sha256(library.Resolve(file)));
            hashes.Add(file.Sha256);
        }

        return hashes;
    }

    [Fact]
    public async Task Killed_while_importing_nothing_is_lost_or_duplicated()
    {
        await using var host = new TestHost();
        var library = await host.CreateLibraryAsync();
        var photos = MakePhotos(host.SourceDir("card"), 400, 0);
        host.Libs.Close();

        var kills = 0;
        var longest = 400;
        for (var i = 0; i < 40 && kills < 14; i++)
        {
            if (RunAndKill("import", host, library.RootPath, Path.Combine(host.Sources, "card"), _random.Next(5, longest))) kills++;
            else longest = Math.Max(20, longest * 3 / 4); // a fast computer, or little left to import: sooner
        }

        output.WriteLine($"import: killed {kills} times");
        Assert.True(kills >= 14, $"only {kills} runs were interrupted");

        await host.Libs.OpenAsync(library.RootPath, CancellationToken.None);
        Assert.Empty(await host.Get<ICatalogStore>().CheckIntegrityAsync(CancellationToken.None));
        var started = await host.Jobs.GetJobsAsync(20, CancellationToken.None);
        foreach (var job in started.Where(j => j.Status == ImportJobStatus.Interrupted)) await host.Import.ResumeAsync(job.Id, null, CancellationToken.None);
        // Every kill came before the import had written its list of files: the user simply imports again.
        if (started.Count == 0) await host.ImportAsync(Path.Combine(host.Sources, "card"), ImportMode.CopyToLibrary);
        var stored = await StoredHashesAsync(host);
        var lost = photos.Where(p => !stored.Contains(p.Sha)).ToList();
        if (lost.Count > 0 || stored.Count != photos.Count)
        {
            var jobs = await host.Jobs.GetJobsAsync(20, CancellationToken.None);
            foreach (var job in jobs)
            {
                var items = await host.Jobs.GetItemsAsync(job.Id, null, CancellationToken.None);
                output.WriteLine($"job {job.Id} {job.Status}: {string.Join(", ", items.GroupBy(i => i.Status).Select(g => $"{g.Key} {g.Count()}"))}; lost: {string.Join(" | ", items.Where(i => lost.Any(l => l.Path == i.SourcePath)).Take(4).Select(i => $"{Path.GetFileName(i.SourcePath)} {i.Status} '{i.Message}'"))}");
            }

            Assert.Fail($"{lost.Count} photos lost, {stored.Count} stored of {photos.Count}, {stored.Count - stored.Distinct().Count()} repeated");
        }

        Assert.All(photos, p => Assert.True(File.Exists(p.Path)));

        // The only thing a kill leaves behind are half copies, which verification lists and removes; no second copy of a photo.
        var report = await host.Maintenance.VerifyAsync(false, null, CancellationToken.None);
        host.Maintenance.CleanPartialFiles(report);
        report = await host.Maintenance.VerifyAsync(true, null, CancellationToken.None);
        Assert.True(report.IsHealthy, $"{report.OrphanManagedFiles.Count} orphans, {report.PartialFiles.Count} partial, {report.MissingFiles.Count} missing");
    }

    [Fact]
    public async Task Killed_while_backing_up_restoring_or_emptying_the_trash_the_library_still_opens_complete()
    {
        await using var host = new TestHost();
        var library = await host.CreateLibraryAsync();
        MakePhotos(host.SourceDir("card"), 120, 5000);
        await host.ImportAsync(Path.Combine(host.Sources, "card"), ImportMode.CopyToLibrary);
        var all = (await StoredHashesAsync(host)).Order().ToList();
        var destination = Path.Combine(host.Root, "backups");
        host.Libs.Close();

        // Backup: each attempt continues the previous one; the last one finishes and is valid.
        var time = Duration(() => RunAndKill("backup", host, library.RootPath, Path.Combine(host.Root, "timing"), 60_000));
        var kills = 0;
        var window = time / 4;
        for (var i = 0; i < 8; i++) if (KilledWithin(ref window, "backup", destination)) kills++;
        await host.Libs.OpenAsync(library.RootPath, CancellationToken.None);
        host.Clock.UtcNow = host.Clock.UtcNow.AddHours(1);
        var backup = await host.Backup.CreateBackupAsync(destination, true, null, CancellationToken.None);
        Assert.True((await host.Backup.VerifyAsync(backup, CancellationToken.None)).IsValid);
        output.WriteLine($"backup: {time} ms, killed {kills} times");
        var total = kills;

        // Restoring the catalog: the library opens afterwards with the old catalog or with the new one, never without.
        host.Libs.Close();
        time = Duration(() => RunAndKill("restore", host, library.RootPath, backup, 60_000));
        kills = 0;
        window = time / 5;
        for (var i = 0; i < 10; i++)
        {
            if (KilledWithin(ref window, "restore", backup)) kills++;
            await host.Libs.OpenAsync(library.RootPath, CancellationToken.None);
            Assert.Equal(all, (await StoredHashesAsync(host)).Order());
            host.Libs.Close();
        }

        output.WriteLine($"restore: {time} ms, killed {kills} times");
        total += kills;

        // Emptying the trash: what was not in it is intact, whatever was reached.
        kills = 0;
        window = 40;
        for (var i = 0; i < 6; i++)
        {
            await host.Libs.OpenAsync(library.RootPath, CancellationToken.None);
            var ids = (await host.AllAsync()).Select(a => a.Id).Take(15).ToList();
            await host.Organization.MoveToTrashAsync(ids, CancellationToken.None);
            var keep = (await StoredHashesAsync(host)).Order().ToList();
            host.Libs.Close();
            if (KilledWithin(ref window, "trash", "-")) kills++;
            await host.Libs.OpenAsync(library.RootPath, CancellationToken.None);
            Assert.Empty(await host.Get<ICatalogStore>().CheckIntegrityAsync(CancellationToken.None));
            Assert.Equal(keep, (await StoredHashesAsync(host)).Order());
            host.Libs.Close();
        }

        output.WriteLine($"trash: killed {kills} times");
        total += kills;
        Assert.True(total >= 16, $"only {total} runs were interrupted");

        // The window comes from one timing, and a disk that stalls right then makes it several times too long: every run
        // would end before its kill. One that got to the end halves it for the next.
        bool KilledWithin(ref int milliseconds, string what, string argument)
        {
            var killed = RunAndKill(what, host, library.RootPath, argument, _random.Next(1, Math.Max(2, milliseconds)));
            if (!killed) milliseconds /= 2;
            return killed;
        }
    }

    /// <summary>
    /// The catalog of a backup uses another kind of journal, and opening it switches it. Killed right then (while restoring),
    /// a transaction is left to undo; the version was read with a read-only connection, which cannot undo it, and the app
    /// said that the catalog was damaged and to restore a backup.
    /// </summary>
    [Fact]
    public async Task A_catalog_with_a_transaction_left_to_undo_is_not_reported_as_damaged()
    {
        await using var host = new TestHost();
        var library = await host.CreateLibraryAsync();
        MakeJpegs(host.SourceDir("j"));
        await host.ImportAsync(Path.Combine(host.Sources, "j"), ImportMode.AddInPlace);
        host.Libs.Close();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var after = Path.Combine(host.Libraries, "After power cut.pwlibrary");
        Directory.CreateDirectory(after);
        File.Copy(Path.Combine(library.RootPath, "library.json"), Path.Combine(after, "library.json"));
        await using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={library.DatabasePath};Pooling=False"))
        {
            await c.OpenAsync();
            void Run(string sql)
            {
                using var command = c.CreateCommand();
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }

            // Copied in the middle of a transaction whose changes have already reached the file, as a power cut leaves it.
            Run("PRAGMA journal_mode = DELETE; PRAGMA cache_size = 1; PRAGMA cache_spill = 1;");
            Run("BEGIN IMMEDIATE; UPDATE assets SET title = 'half done', description = hex(randomblob(3000));");
            Assert.True(File.Exists(library.DatabasePath + "-journal"));
            foreach (var suffix in new[] { "", "-journal" })
            {
                await using var source = new FileStream(library.DatabasePath + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                await using var target = File.Create(Path.Combine(after, "catalog.db" + suffix));
                await source.CopyToAsync(target);
            }

            Run("ROLLBACK;");
        }

        await host.Libs.OpenAsync(after, CancellationToken.None);

        var photos = await host.AllAsync();
        Assert.Equal(12, photos.Count);
        Assert.Null((await host.Assets.GetAsync(photos[0].Id, CancellationToken.None))!.Title);
    }

    private static void MakeJpegs(string folder)
    {
        for (var i = 0; i < 12; i++) Fixtures.Jpeg(Path.Combine(folder, $"{i}.jpg"), new Fixtures.PhotoSpec { Seed = i, Width = 40, Height = 30 });
    }

    /// <summary>After a power cut the latest changes are still in the write-ahead log, and its index file can be missing or useless.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_catalog_with_changes_still_in_its_journal_is_not_reported_as_damaged(bool uselessIndex)
    {
        await using var host = new TestHost();
        var library = await host.CreateLibraryAsync();
        Fixtures.Jpeg(Path.Combine(host.SourceDir("j"), "a.jpg"));
        await host.ImportAsync(Path.Combine(host.Sources, "j"), ImportMode.AddInPlace);
        var after = Path.Combine(host.Libraries, "After power cut.pwlibrary");
        Directory.CreateDirectory(after);
        foreach (var file in new[] { "library.json", "catalog.db", "catalog.db-wal" })
        {
            await using var source = new FileStream(Path.Combine(library.RootPath, file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            await using var target = File.Create(Path.Combine(after, file));
            await source.CopyToAsync(target);
        }

        if (uselessIndex) await File.WriteAllBytesAsync(Path.Combine(after, "catalog.db-shm"), new byte[32768]);
        await host.Libs.OpenAsync(after, CancellationToken.None);

        Assert.Single(await host.AllAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_catalog_left_aside_by_a_crash_while_restoring_is_put_back(bool journalMovedToo)
    {
        await using var host = new TestHost();
        var library = await host.CreateLibraryAsync();
        MakePhotos(host.SourceDir("card"), 3, 9000);
        await host.ImportAsync(Path.Combine(host.Sources, "card"), ImportMode.AddInPlace);
        host.Libs.Close();
        File.Move(library.DatabasePath, library.DatabasePath + BackupService.ReplacedSuffix);
        if (journalMovedToo) await File.WriteAllBytesAsync(library.DatabasePath + BackupService.ReplacedSuffix + "-wal", []);

        await host.Libs.OpenAsync(library.RootPath, CancellationToken.None);

        Assert.Equal(3, (await host.AllAsync()).Count);
        Assert.False(File.Exists(library.DatabasePath + BackupService.ReplacedSuffix));
    }
}
