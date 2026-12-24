using System.Data;
using System.Globalization;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PhotosWindows.Application.Abstractions;

namespace PhotosWindows.Infrastructure.Persistence;

/// <summary>
/// Opens connections to the catalog of the current library and runs work with limited retries on
/// transient lock errors (SQLITE_BUSY / SQLITE_LOCKED).
/// </summary>
public sealed class SqliteDb
{
    private const int MaxAttempts = 4;
    private readonly ILibraryContext _context;
    private readonly ILogger<SqliteDb> _logger;

    /// <summary>Native connections that already have the app's settings (weak: closed connections disappear).</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> Configured = [];

    static SqliteDb()
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
    }

    public SqliteDb(ILibraryContext context, ILogger<SqliteDb> logger)
    {
        _context = context;
        _logger = logger;
    }

    /// <param name="pooled">
    /// Pooled connections keep the file open after Dispose. Use <c>false</c> for one-off access to files that may be
    /// moved or deleted afterwards (backups, restores): Windows cannot rename or delete a file with an open handle.
    /// </param>
    public static string BuildConnectionString(string databasePath, bool readOnly = false, bool pooled = true) => new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Private,
        Pooling = pooled,
        DefaultTimeout = 30,
    }.ToString();

    public static async Task<SqliteConnection> OpenAsync(string databasePath, CancellationToken cancellationToken, bool readOnly = false, bool pooled = true)
    {
        var connection = new SqliteConnection(BuildConnectionString(databasePath, readOnly, pooled));
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            // These settings belong to the native connection, and a pooled one keeps them: set them only the first time
            // it is used. Every catalog call opens a connection; repeating them was a fifth of a small write.
            // wal_autocheckpoint: moving the write-ahead log into the catalog waits for the physical disk. The default does it
            // every 4 MB, which is every ~60 imported photos; 32 MB makes imports several times faster on this work.
            if (connection.Handle is { } handle && !Configured.TryGetValue(handle, out _))
            {
                await connection.ExecuteAsync("PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL; PRAGMA temp_store = MEMORY; PRAGMA wal_autocheckpoint = 8000; PRAGMA journal_size_limit = 67108864;").ConfigureAwait(false);
                Configured.AddOrUpdate(handle, Configured);
            }

            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken) =>
        OpenAsync(_context.RequireCurrent().DatabasePath, cancellationToken);

    public Task<T> ReadAsync<T>(Func<SqliteConnection, Task<T>> work, CancellationToken cancellationToken) =>
        OffUiThread(() => RetryAsync(async () =>
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            return await work(connection).ConfigureAwait(false);
        }, cancellationToken));

    /// <summary>
    /// SQLite has no asynchronous I/O: its "async" methods run to the end on the calling thread. Called from the UI,
    /// a query of the whole library (or a wait of seconds for an import's write lock) froze the window. Callers with a
    /// synchronization context (the UI) are moved to the thread pool here, once for every repository.
    /// </summary>
    private static Task<T> OffUiThread<T>(Func<Task<T>> work) =>
        SynchronizationContext.Current is null ? work() : Task.Run(work);

    /// <summary>Runs <paramref name="work"/> inside a single IMMEDIATE transaction, committing on success.</summary>
    public Task<T> WriteAsync<T>(Func<SqliteConnection, SqliteTransaction, Task<T>> work, CancellationToken cancellationToken) =>
        OffUiThread(() => RetryAsync(async () =>
        {
            // SQLite allows one writer and makes the others sleep and try again (up to 100 ms each time), in no order: with
            // eight import workers most of the time went there. Inside the app they queue instead.
            using var turn = await TakeTurnAsync(cancellationToken).ConfigureAwait(false);
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            // deferred:false => BEGIN IMMEDIATE, so writers queue on the lock instead of failing at upgrade time.
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
            var result = await work(connection, transaction).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }, cancellationToken));

    public Task WriteAsync(Func<SqliteConnection, SqliteTransaction, Task> work, CancellationToken cancellationToken) =>
        WriteAsync<bool>(async (c, t) => { await work(c, t).ConfigureAwait(false); return true; }, cancellationToken);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Writers = new(StringComparer.OrdinalIgnoreCase);

    private async Task<Turn> TakeTurnAsync(CancellationToken cancellationToken)
    {
        var writer = Writers.GetOrAdd(_context.RequireCurrent().DatabasePath, _ => new SemaphoreSlim(1, 1));
        await writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Turn(writer);
    }

    private readonly struct Turn(SemaphoreSlim writer) : IDisposable
    {
        public void Dispose() => writer.Release();
    }

    private async Task<T> RetryAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (SqliteException ex) when (IsTransient(ex) && attempt < MaxAttempts)
            {
                _logger.LogWarning("Catalog busy (SQLite {Code}); retry {Attempt}/{Max}.", ex.SqliteErrorCode, attempt, MaxAttempts - 1);
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt * attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransient(SqliteException ex) => ex.SqliteErrorCode is 5 or 6; // SQLITE_BUSY, SQLITE_LOCKED
}

/// <summary>Canonical text encodings used in the catalog so values sort and compare correctly.</summary>
internal static class DbFormat
{
    public const string LocalFormat = "yyyy-MM-dd'T'HH:mm:ss.fff";
    public const string UtcFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

    public static string Local(DateTime value) => value.ToString(LocalFormat, CultureInfo.InvariantCulture);

    public static string Utc(DateTime value) =>
        (value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value).ToString(UtcFormat, CultureInfo.InvariantCulture);

    public static string? Utc(DateTime? value) => value is { } v ? Utc(v) : null;

    public static DateTime ParseLocal(string value) =>
        TryParseFixed(value, 23, out var fast) ? fast
        : DateTime.SpecifyKind(DateTime.ParseExact(value, LocalFormat, CultureInfo.InvariantCulture), DateTimeKind.Unspecified);

    /// <summary>
    /// "yyyy-MM-ddTHH:mm:ss.fff" by position. The grid reads one date per photo of the library: ParseExact was the
    /// largest single cost of that query. Anything unexpected is left to ParseExact.
    /// </summary>
    private static bool TryParseFixed(string s, int length, out DateTime value)
    {
        value = default;
        if (s.Length != length || s[4] != '-' || s[7] != '-' || s[10] != 'T' || s[13] != ':' || s[16] != ':' || s[19] != '.') return false;
        int Digits(int start, int count)
        {
            var n = 0;
            for (var i = start; i < start + count; i++)
            {
                var d = s[i] - '0';
                if ((uint)d > 9) return -1;
                n = n * 10 + d;
            }

            return n;
        }

        int y = Digits(0, 4), mo = Digits(5, 2), d = Digits(8, 2), h = Digits(11, 2), mi = Digits(14, 2), sec = Digits(17, 2), ms = Digits(20, 3);
        if (y < 1 || mo is < 1 or > 12 || d < 1 || d > DateTime.DaysInMonth(y, mo) || h is < 0 or > 23 || mi is < 0 or > 59 || sec is < 0 or > 59 || ms < 0) return false;
        value = new DateTime(y, mo, d, h, mi, sec, ms, DateTimeKind.Unspecified);
        return true;
    }

    public static DateTime ParseUtc(string value) =>
        DateTime.ParseExact(value, UtcFormat, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    public static DateTime? ParseUtcOrNull(string? value) => value is null ? null : ParseUtc(value);

    /// <summary>Windows paths are case-insensitive; this key enforces uniqueness the way the OS does.</summary>
    public static string PathKey(string storedPath) => storedPath.Replace('/', '\\').ToUpperInvariant();
}
