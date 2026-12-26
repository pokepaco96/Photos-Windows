using System.Collections.Concurrent;
using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PhotosWindows.Application.Abstractions;

namespace PhotosWindows.Infrastructure.Persistence;

/// <summary><see cref="IThumbnailStore"/> in a small database of its own, apart from the catalog and its backups.</summary>
public sealed class SqliteThumbnailStore(SqliteDb db, ILogger<SqliteThumbnailStore> logger) : IThumbnailStore
{
    public const string FileName = "small.db";
    private readonly ConcurrentDictionary<string, bool> _created = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _creating = new(1, 1);

    public static string PathOf(LibraryInfo library) => Path.Combine(library.ThumbnailsPath, FileName);

    public StoredThumbnail? Read(LibraryInfo library, Guid uid)
    {
        var path = PathOf(library);
        if (!_created.ContainsKey(path) && !File.Exists(path)) return null;
        try
        {
            using var connection = new SqliteConnection(SqliteDb.BuildConnectionString(path));
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT jpeg, version, revision FROM thumbnails WHERE uid = $uid";
            command.Parameters.AddWithValue("$uid", uid.ToByteArray());
            using var reader = command.ExecuteReader(CommandBehavior.SingleRow);
            return reader.Read() ? new StoredThumbnail((byte[])reader.GetValue(0), reader.GetInt32(1), reader.GetInt32(2)) : null;
        }
        catch (SqliteException ex)
        {
            Mend(path, ex);
            return null; // it is made again
        }
    }

    public async Task SaveAsync(LibraryInfo library, Guid uid, StoredThumbnail thumbnail)
    {
        var path = PathOf(library);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await CreateAsync(path).ConfigureAwait(false);
                await db.WriteTogetherAsync(path, (c, t) => c.ExecuteAsync("INSERT OR REPLACE INTO thumbnails (uid, version, revision, jpeg) VALUES (@uid, @Version, @Revision, @Jpeg)",
                    new { uid = uid.ToByteArray(), thumbnail.Version, thumbnail.Revision, thumbnail.Jpeg }, t), CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (SqliteException ex) when (attempt == 1 && Mend(path, ex))
            {
                // Once more, in a new file.
            }
        }
    }

    public async Task DeleteAsync(LibraryInfo library, IReadOnlyCollection<Guid> uids)
    {
        var path = PathOf(library);
        if (!File.Exists(path)) return;
        try
        {
            await db.WriteTogetherAsync(path, (c, t) => c.ExecuteAsync("DELETE FROM thumbnails WHERE uid = @uid", uids.Select(u => new { uid = u.ToByteArray() }), t), CancellationToken.None).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            Mend(path, ex);
        }
    }

    public async Task ClearAsync(LibraryInfo library)
    {
        var path = PathOf(library);
        if (!File.Exists(path) || await TryDeleteAsync(path).ConfigureAwait(false)) return;
        // Somebody is reading it at this moment.
        try
        {
            await db.WriteTogetherAsync(path, (c, t) => c.ExecuteAsync("DELETE FROM thumbnails", transaction: t), CancellationToken.None).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            Mend(path, ex);
        }
    }

    private async Task CreateAsync(string path)
    {
        if (_created.ContainsKey(path)) return;
        await _creating.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_created.ContainsKey(path)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var connection = await SqliteDb.OpenAsync(path, CancellationToken.None).ConfigureAwait(false);
            // A thumbnail takes 10 to 30 KB: with bigger pages it is in one or two pieces.
            await connection.ExecuteAsync("PRAGMA page_size = 16384; PRAGMA journal_mode = WAL; CREATE TABLE IF NOT EXISTS thumbnails (uid BLOB PRIMARY KEY, version INTEGER NOT NULL, revision INTEGER NOT NULL, jpeg BLOB NOT NULL);").ConfigureAwait(false);
            _created[path] = true;
        }
        finally
        {
            _creating.Release();
        }
    }

    /// <summary>
    /// The file is damaged, or it was deleted while the app was open: nothing in it is worth more than making it again. True
    /// when it is worth trying again.
    /// </summary>
    private bool Mend(string path, SqliteException error)
    {
        const int NoTable = 1, Corrupt = 11, CannotOpen = 14, NotADatabase = 26;
        if (error.SqliteErrorCode is not (NoTable or Corrupt or CannotOpen or NotADatabase))
        {
            logger.LogWarning(error, "The thumbnail store could not be used");
            return false;
        }

        _created.TryRemove(path, out _);
        if (error.SqliteErrorCode is not (Corrupt or NotADatabase)) return true;
        logger.LogWarning(error, "The thumbnail store is damaged; its thumbnails are made again");
        return TryDeleteAsync(path).GetAwaiter().GetResult(); // never needs the caller's thread
    }

    private async Task<bool> TryDeleteAsync(string path)
    {
        await SqliteDb.CheckpointsAsync(path).ConfigureAwait(false);
        await _creating.WaitAsync().ConfigureAwait(false);
        try
        {
            using (var connection = new SqliteConnection(SqliteDb.BuildConnectionString(path))) SqliteConnection.ClearPool(connection);
            // The database first: while somebody has it open Windows refuses, and nothing has been touched.
            foreach (var file in new[] { path, path + "-wal", path + "-shm" }) File.Delete(file);
            _created.TryRemove(path, out _);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation(ex, "The thumbnail store is in use");
            return false;
        }
        finally
        {
            _creating.Release();
        }
    }
}
