using System.Globalization;
using Microsoft.Data.Sqlite;

/// <summary>Rows written straight to the catalog (no files behind them): what is measured is reading them through the app.</summary>
internal static class SyntheticCatalog
{
    private const string Utc = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

    public static async Task FillAsync(string database, int items, int pendingThumbnails)
    {
        await using var c = await OpenAsync(database);
        await using var t = (SqliteTransaction)await c.BeginTransactionAsync();
        await using var asset = Command(c, t, """
            INSERT INTO assets (id, uid, media_type, capture_local, capture_offset_min, date_source, imported_utc, file_modified_utc, pixel_width, pixel_height,
                orientation, duration_ms, file_name, format, file_size, camera_make, camera_model, latitude, longitude, thumb_state, phash, is_favorite, is_hidden, deleted_utc)
            VALUES ($id, $uid, $type, $capture, 60, 1, $imported, $imported, 4032, 3024, 6, $duration, $name, $format, 2500000, 'QA', 'QA Cam 1', $lat, $lon, $thumb, $phash, $favorite, $hidden, $deleted)
            """);
        await using var file = Command(c, t, """
            INSERT INTO asset_files (asset_id, role, storage_mode, stored_path, stored_path_key, size_bytes, sha256, file_modified_utc, format, is_available, last_verified_utc)
            VALUES ($id, 0, 0, $path, $key, 2500000, $sha, $imported, $format, 1, $imported)
            """);
        await using var text = Command(c, t, """
            INSERT INTO assets_fts (rowid, file_name, title, description, keywords, camera, lens, albums, format) VALUES ($id, $name, '', '', '', 'QA QA Cam 1', '', '', $format)
            """);
        var random = new Random(7);
        var start = new DateTime(2014, 1, 1, 9, 0, 0);
        var imported = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        ulong previous = 0;
        for (var i = 1; i <= items; i++)
        {
            var video = i % 15 == 0;
            // 3 % near duplicates (a burst): a couple of bits away from the previous photo.
            var hash = i % 33 == 0 ? previous ^ (1UL << random.Next(64)) ^ (1UL << random.Next(64)) : (ulong)random.NextInt64(long.MinValue, long.MaxValue);
            previous = hash;
            var name = $"IMG_{i:000000}.{(video ? "MOV" : "HEIC")}";
            var path = $"Z:\\qa\\{i / 400:0000}\\{name}";
            var format = video ? "MOV" : "HEIC";
            await RunAsync(asset, ("$id", i), ("$uid", new Guid(i, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10).ToString("D")), ("$type", video ? 1 : 0),
                ("$capture", start.AddMinutes(i * 700.0 * 9000 / Math.Max(9000, items)).ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture)),
                ("$imported", imported.AddSeconds(i).ToString(Utc, CultureInfo.InvariantCulture)), ("$duration", video ? 12_000 : null), ("$name", name), ("$format", format),
                ("$lat", i % 2 == 0 ? 40 + random.NextDouble() : null), ("$lon", i % 2 == 0 ? -3 - random.NextDouble() : null),
                ("$thumb", i <= pendingThumbnails ? 0 : 1), ("$phash", video ? null : unchecked((long)hash)), ("$favorite", i % 20 == 0 ? 1 : 0),
                ("$hidden", i % 400 == 0 ? 1 : 0), ("$deleted", i % 300 == 0 ? imported.ToString(Utc, CultureInfo.InvariantCulture) : null));
            await RunAsync(file, ("$id", i), ("$path", path), ("$key", path.ToUpperInvariant()), ("$sha", i.ToString("x64", CultureInfo.InvariantCulture)),
                ("$imported", imported.ToString(Utc, CultureInfo.InvariantCulture)), ("$format", format));
            await RunAsync(text, ("$id", i), ("$name", name), ("$format", format));
        }

        await t.CommitAsync();
    }

    public static async Task AddAlbumsAsync(string database, int albums, int photos, int items)
    {
        await using var c = await OpenAsync(database);
        await using var t = (SqliteTransaction)await c.BeginTransactionAsync();
        await using var album = Command(c, t, "INSERT INTO albums (id, uid, name, kind, sort_order, created_utc) VALUES ($id, $uid, $name, 0, $id, '2026-01-01T00:00:00.0000000Z')");
        await using var member = Command(c, t, "INSERT OR IGNORE INTO album_assets (album_id, asset_id, position, added_utc) VALUES ($album, $asset, $position, '2026-01-01T00:00:00.0000000Z')");
        for (var a = 1; a <= albums; a++)
        {
            await RunAsync(album, ("$id", a), ("$uid", new Guid(a, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9).ToString("D")), ("$name", $"Album {a:000}"));
            for (var p = 0; p < photos; p++) await RunAsync(member, ("$album", a), ("$asset", 1 + ((a * 211L + p * 37L) % items)), ("$position", p));
        }

        await t.CommitAsync();
    }

    private static async Task<SqliteConnection> OpenAsync(string database)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        await c.OpenAsync();
        return c;
    }

    private static SqliteCommand Command(SqliteConnection c, SqliteTransaction t, string sql)
    {
        var command = c.CreateCommand();
        command.Transaction = t;
#pragma warning disable CA2100 // Constant texts of this file.
        command.CommandText = sql;
#pragma warning restore CA2100
        return command;
    }

    private static async Task RunAsync(SqliteCommand command, params (string Name, object? Value)[] values)
    {
        foreach (var (name, value) in values)
        {
            if (command.Parameters.Contains(name)) command.Parameters[name].Value = value ?? DBNull.Value;
            else command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        await command.ExecuteNonQueryAsync();
    }
}
