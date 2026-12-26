using System.Data;
using System.Globalization;
using System.Text;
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
    private readonly CatalogActivity? _activity;

    /// <summary>Native connections that already have the app's settings (weak: closed connections disappear).</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> Configured = [];

    static SqliteDb()
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
    }

    public SqliteDb(ILibraryContext context, ILogger<SqliteDb> logger, CatalogActivity? activity = null)
    {
        _activity = activity;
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
            // wal_autocheckpoint: only a safety net, see CheckpointInBackground.
            if (connection.Handle is { } handle && !Configured.TryGetValue(handle, out _))
            {
                await connection.ExecuteAsync("PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL; PRAGMA temp_store = MEMORY; PRAGMA wal_autocheckpoint = 64000; PRAGMA journal_size_limit = 67108864;").ConfigureAwait(false);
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
            var path = _context.RequireCurrent().DatabasePath;
            var queue = Writers.GetOrAdd(path, _ => new WriterQueue());
            using var turn = await queue.TakeTurnAsync(cancellationToken).ConfigureAwait(false);
            await using var connection = await OpenAsync(path, cancellationToken).ConfigureAwait(false);
            // deferred:false => BEGIN IMMEDIATE, so writers queue on the lock instead of failing at upgrade time.
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken).ConfigureAwait(false);
            var result = await work(connection, transaction).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            CheckpointInBackground(connection, path, queue);
            _activity?.Changed();
            return result;
        }, cancellationToken));

    public Task WriteAsync(Func<SqliteConnection, SqliteTransaction, Task> work, CancellationToken cancellationToken) =>
        WriteAsync<bool>(async (c, t) => { await work(c, t).ConfigureAwait(false); return true; }, cancellationToken);

    /// <summary>
    /// For small writes that many workers make at once (photos of an import, finished thumbnails): the ones waiting at the
    /// same time go in one transaction, because each commit costs several times what the change itself does. Same guarantees
    /// as <see cref="WriteAsync{T}"/>: when it completes the change is committed, and one that fails is undone alone.
    /// </summary>
    /// <remarks><paramref name="work"/> may run in another caller's flow, so it must not read ambient state, and twice if the catalog was busy.</remarks>
    public Task<T> WriteTogetherAsync<T>(Func<SqliteConnection, SqliteTransaction, Task<T>> work, CancellationToken cancellationToken) =>
        WriteTogetherAsync(_context.RequireCurrent().DatabasePath, work, cancellationToken);

    /// <summary>The same in another database.</summary>
    internal Task<T> WriteTogetherAsync<T>(string path, Func<SqliteConnection, SqliteTransaction, Task<T>> work, CancellationToken cancellationToken) =>
        OffUiThread(async () =>
        {
            var queue = Writers.GetOrAdd(path, _ => new WriterQueue());
            var mine = new PendingWrite<T>(work);
            queue.Waiting.Enqueue(mine);
            try
            {
                using var turn = await queue.TakeTurnAsync(cancellationToken).ConfigureAwait(false);
                // Whoever had the turn before may have written this one already.
                while (!mine.Result.Task.IsCompleted) await WriteWaitingAsync(path, queue).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!mine.TryWithdraw())
            {
                // Too late to cancel: another caller is writing it. Its result decides.
            }

            return await mine.Result.Task.ConfigureAwait(false);
        });

    private const int MaxWritesTogether = 64;

    private async Task WriteWaitingAsync(string path, WriterQueue queue)
    {
        var group = new List<PendingWrite>();
        while (group.Count < MaxWritesTogether && queue.Waiting.TryDequeue(out var next))
        {
            if (next.TryTake()) group.Add(next);
        }

        try
        {
            if (group.Count > 0) await RetryAsync(() => WriteGroupAsync(path, queue, group), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            foreach (var write in group) write.Fail(ex);
        }
    }

    private async Task<bool> WriteGroupAsync(string path, WriterQueue queue, List<PendingWrite> group)
    {
        await using var connection = await OpenAsync(path, CancellationToken.None).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable).ConfigureAwait(false);
        var failed = new List<(PendingWrite Write, Exception Error)>();
        foreach (var write in group)
        {
            if (group.Count == 1)
            {
                await write.RunAsync(connection, transaction).ConfigureAwait(false);
                break;
            }

            transaction.Save("one");
            try
            {
                await write.RunAsync(connection, transaction).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not SqliteException { SqliteErrorCode: 5 or 6 })
            {
                try
                {
                    transaction.Rollback("one");
                }
                catch (SqliteException)
                {
                    // A full disk makes SQLite undo the whole transaction by itself: nothing of the group was written.
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex);
                }

                failed.Add((write, ex));
            }

            transaction.Release("one");
        }

        await transaction.CommitAsync().ConfigureAwait(false);
        CheckpointInBackground(connection, path, queue);
        // Before the callers go on: what they read next must not come from a grid kept from before the change (RecentGrids).
        if (!IsThumbnailStore(path)) _activity?.Changed();
        foreach (var (write, error) in failed) write.Fail(error);
        foreach (var write in group) write.Complete(); // no effect on the failed ones
        return true;
    }

    /// <summary>One writer at a time for each catalog, and the small writes waiting to share a transaction.</summary>
    private sealed class WriterQueue
    {
        private readonly SemaphoreSlim _turn = new(1, 1);

        /// <summary>Kilobytes written to the log since the last checkpoint started.</summary>
        public int LogKilobytes;

        /// <summary>The last checkpoint started; it never fails.</summary>
        public Task Checkpoint { get; set; } = Task.CompletedTask;

        public System.Collections.Concurrent.ConcurrentQueue<PendingWrite> Waiting { get; } = new();

        public async Task<Turn> TakeTurnAsync(CancellationToken cancellationToken)
        {
            await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new Turn(_turn);
        }
    }

    private abstract class PendingWrite
    {
        private int _state; // 0 waiting, 1 being written, 2 withdrawn

        public bool TryTake() => Interlocked.CompareExchange(ref _state, 1, 0) == 0;

        public bool TryWithdraw() => Interlocked.CompareExchange(ref _state, 2, 0) == 0;

        public abstract Task RunAsync(SqliteConnection connection, SqliteTransaction transaction);

        public abstract void Complete();

        public abstract void Fail(Exception error);
    }

    private sealed class PendingWrite<T>(Func<SqliteConnection, SqliteTransaction, Task<T>> work) : PendingWrite
    {
        private T _value = default!;

        public TaskCompletionSource<T> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task RunAsync(SqliteConnection connection, SqliteTransaction transaction) =>
            _value = await work(connection, transaction).ConfigureAwait(false);

        public override void Complete() => Result.TrySetResult(_value);

        public override void Fail(Exception error) => Result.TrySetException(error);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, WriterQueue> Writers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Kilobytes in the write-ahead log that start moving them into the database.</summary>
    private const int CheckpointKilobytes = 32_000;

    /// <summary>
    /// Moving the write-ahead log into the catalog waits for the physical disk. SQLite does it inside the commit that fills
    /// the log, and with a busy disk that took 4 to 11 s, with every import worker waiting behind (2 s became 37 s for 4,000
    /// photos). A second connection does it while the writers go on: in this mode it does not block them.
    /// </summary>
    private static void CheckpointInBackground(SqliteConnection connection, string path, WriterQueue queue)
    {
        if (connection.Handle is not { } handle) return;
        // Pages this connection has written since the last question.
        if (SQLitePCL.raw.sqlite3_db_status(handle, SQLITE_DBSTATUS_CACHE_WRITE, out var pages, out _, 1) != SQLitePCL.raw.SQLITE_OK || pages <= 0) return;
        if (Interlocked.Add(ref queue.LogKilobytes, pages * PageKilobytes(path)) < CheckpointKilobytes) return;
        lock (queue)
        {
            if (!queue.Checkpoint.IsCompleted) return; // it goes on counting: the next commit after this one ends starts another
            Interlocked.Exchange(ref queue.LogKilobytes, 0);
            queue.Checkpoint = Task.Run(async () =>
            {
                try
                {
                    await using var own = await OpenAsync(path, CancellationToken.None).ConfigureAwait(false);
                    await own.ExecuteAsync("PRAGMA wal_checkpoint(PASSIVE);").ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
                {
                    // Nothing is lost: the changes stay in the log, and closing the library or a later turn moves them.
                }
            });
        }
    }

    private const int SQLITE_DBSTATUS_CACHE_WRITE = 9;

    private static int PageKilobytes(string path) => IsThumbnailStore(path) ? 16 : 4;

    private static bool IsThumbnailStore(string path) => path.EndsWith(SqliteThumbnailStore.FileName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Waits for the background work on a catalog that is about to be closed, copied or cleaned.</summary>
    internal static Task CheckpointsAsync(string? path = null) =>
        Task.WhenAll(Writers.Where(w => path is null || string.Equals(w.Key, path, StringComparison.OrdinalIgnoreCase)).Select(w => w.Value.Checkpoint));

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

    public static DateTime ParseLocal(string value)
    {
        Span<byte> ascii = stackalloc byte[23];
        return value.Length == 23 && Encoding.UTF8.TryGetBytes(value, ascii, out _) && TryParseFixed(ascii, out var fast) ? fast : ParseAnyLocal(value);
    }

    /// <summary>The same from the text as SQLite keeps it.</summary>
    public static DateTime ParseLocal(ReadOnlySpan<byte> utf8) => TryParseFixed(utf8, out var fast) ? fast : ParseAnyLocal(Encoding.UTF8.GetString(utf8));

    private static DateTime ParseAnyLocal(string value) =>
        DateTime.SpecifyKind(DateTime.ParseExact(value, LocalFormat, CultureInfo.InvariantCulture), DateTimeKind.Unspecified);

    /// <summary>
    /// "yyyy-MM-ddTHH:mm:ss.fff" by position. The grid reads one date per photo of the library: ParseExact was the
    /// largest single cost of that query. Anything unexpected is left to ParseExact.
    /// </summary>
    private static bool TryParseFixed(ReadOnlySpan<byte> s, out DateTime value)
    {
        value = default;
        if (s.Length != 23 || s[4] != '-' || s[7] != '-' || s[10] != 'T' || s[13] != ':' || s[16] != ':' || s[19] != '.') return false;
        static int Digits(ReadOnlySpan<byte> s, int start, int count)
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

        int y = Digits(s, 0, 4), mo = Digits(s, 5, 2), d = Digits(s, 8, 2), h = Digits(s, 11, 2), mi = Digits(s, 14, 2), sec = Digits(s, 17, 2), ms = Digits(s, 20, 3);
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
