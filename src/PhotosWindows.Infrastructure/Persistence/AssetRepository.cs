using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Domain;
using SQLitePCL;

namespace PhotosWindows.Infrastructure.Persistence;

public sealed class AssetRepository : IAssetRepository
{
    private const string SummaryColumns = """
        a.id, a.uid, a.media_type, a.capture_local, a.pixel_width, a.pixel_height, a.orientation, a.duration_ms,
        a.is_favorite, a.edit_version, a.has_live_video, a.has_raw_pair, a.original_available, a.thumb_state, a.file_name, a.deleted_utc
        """;

    private readonly SqliteDb _db;
    private readonly IClock _clock;

    public AssetRepository(SqliteDb db, IClock clock)
    {
        _db = db;
        _clock = clock;
    }

    public Task<long> InsertAsync(NewAssetRecord record, CancellationToken cancellationToken) =>
        _db.WriteTogetherAsync(async (c, t) =>
        {
            var a = record.Asset;
            var id = await c.ExecuteScalarAsync<long>("""
                INSERT INTO assets (uid, media_type, capture_local, capture_offset_min, date_source, imported_utc, file_modified_utc,
                    pixel_width, pixel_height, orientation, duration_ms, file_name, format, file_size,
                    camera_make, camera_model, lens, f_number, exposure_s, iso, focal_mm, latitude, longitude, altitude,
                    title, description, rating, is_favorite, is_hidden, has_live_video, has_raw_pair, thumb_state, metadata_json)
                VALUES (@Uid, @MediaType, @CaptureLocal, @OffsetMin, @DateSource, @Imported, @Modified,
                    @W, @H, @Orientation, @DurationMs, @FileName, @Format, @FileSize,
                    @Make, @Model, @Lens, @FNumber, @Exposure, @Iso, @Focal, @Lat, @Lon, @Alt,
                    @Title, @Description, @Rating, @Favorite, @Hidden, @Live, @RawPair, @Thumb, NULL);
                SELECT last_insert_rowid();
                """, new
            {
                Uid = a.Uid.ToString("D"),
                MediaType = (int)a.MediaType,
                CaptureLocal = DbFormat.Local(a.CaptureDate.LocalDateTime),
                OffsetMin = a.CaptureDate.UtcOffset is { } o ? (int?)o.TotalMinutes : null,
                DateSource = (int)a.CaptureDate.Source,
                Imported = DbFormat.Utc(a.ImportedUtc),
                Modified = DbFormat.Utc(a.FileModifiedUtc),
                W = a.PixelWidth,
                H = a.PixelHeight,
                a.Orientation,
                DurationMs = a.Duration is { } d ? (long?)d.TotalMilliseconds : null,
                a.FileName,
                a.Format,
                a.FileSize,
                a.Camera.Make,
                a.Camera.Model,
                a.Camera.Lens,
                a.Camera.FNumber,
                Exposure = a.Camera.ExposureTimeSeconds,
                a.Camera.Iso,
                Focal = a.Camera.FocalLengthMm,
                Lat = a.Location?.Latitude,
                Lon = a.Location?.Longitude,
                Alt = a.Location?.Altitude,
                a.Title,
                a.Description,
                a.Rating,
                Favorite = a.IsFavorite ? 1 : 0,
                Hidden = a.IsHidden ? 1 : 0,
                Live = a.HasLiveVideo ? 1 : 0,
                RawPair = a.HasRawPair ? 1 : 0,
                Thumb = (int)a.ThumbnailState,
            }, t).ConfigureAwait(false);

            foreach (var file in record.Files)
            {
                file.AssetId = id;
                file.Id = await InsertFileAsync(c, t, file).ConfigureAwait(false);
            }

            if (record.Keywords.Count > 0)
            {
                await KeywordRepository.AddInTransactionAsync(c, t, [id], record.Keywords).ConfigureAwait(false);
                await RefreshFtsAsync(c, t, [id]).ConfigureAwait(false);
            }
            else
            {
                // The same row as RefreshFtsAsync without reading back what was just written: it is a new photo, in no album.
                await c.ExecuteAsync("""
                    INSERT INTO assets_fts (rowid, file_name, title, description, keywords, camera, lens, albums, format)
                    VALUES (@id, @FileName, coalesce(@Title, ''), coalesce(@Description, ''), '', trim(coalesce(@Make, '') || ' ' || coalesce(@Model, '')), coalesce(@Lens, ''), '', @Format)
                    """, new { id, a.FileName, a.Title, a.Description, a.Camera.Make, a.Camera.Model, a.Camera.Lens, a.Format }, t).ConfigureAwait(false);
            }

            a.Id = id;
            return id;
        }, cancellationToken);

    private static Task<long> InsertFileAsync(SqliteConnection c, SqliteTransaction t, AssetFile file) =>
        c.ExecuteScalarAsync<long>("""
            INSERT INTO asset_files (asset_id, role, storage_mode, stored_path, stored_path_key, size_bytes, sha256, file_modified_utc, format, is_available, last_verified_utc)
            VALUES (@AssetId, @Role, @Mode, @Path, @Key, @Size, @Sha, @Modified, @Format, @Available, @Verified);
            SELECT last_insert_rowid();
            """, new
        {
            file.AssetId,
            Role = (int)file.Role,
            Mode = (int)file.StorageMode,
            Path = file.StoredPath,
            Key = DbFormat.PathKey(file.StoredPath),
            Size = file.SizeBytes,
            Sha = file.Sha256,
            Modified = DbFormat.Utc(file.FileModifiedUtc),
            file.Format,
            Available = file.IsAvailable ? 1 : 0,
            Verified = DbFormat.Utc(file.LastVerifiedUtc == default ? DateTime.UtcNow : file.LastVerifiedUtc),
        }, t);

    public Task AttachFileAsync(AssetFile file, CancellationToken cancellationToken) =>
        _db.WriteAsync(async (c, t) =>
        {
            file.Id = await InsertFileAsync(c, t, file).ConfigureAwait(false);
            var column = file.Role switch
            {
                FileRole.LiveVideo => "has_live_video",
                FileRole.RawPair => "has_raw_pair",
                _ => null,
            };
            if (column is not null)
            {
                await c.ExecuteAsync($"UPDATE assets SET {column} = 1 WHERE id = @id", new { id = file.AssetId }, t).ConfigureAwait(false);
            }
        }, cancellationToken);

    public Task<Asset?> GetAsync(long id, CancellationToken cancellationToken) =>
        _db.ReadAsync(async c =>
        {
            var row = await c.QuerySingleOrDefaultAsync<AssetRow>("SELECT * FROM assets WHERE id = @id", new { id }).ConfigureAwait(false);
            return row?.ToAsset();
        }, cancellationToken);

    public Task<IReadOnlyList<Asset>> GetManyAsync(IReadOnlyCollection<long> ids, CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<Asset>>(async c =>
        {
            var rows = await c.QueryAsync<AssetRow>("SELECT * FROM assets WHERE id IN (SELECT value FROM json_each(@ids))", new { ids = Json(ids) }).ConfigureAwait(false);
            return rows.Select(r => r.ToAsset()).ToList();
        }, cancellationToken);

    public Task<IReadOnlyList<AssetFile>> GetFilesAsync(long assetId, CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<AssetFile>>(async c =>
            (await c.QueryAsync<FileRow>("SELECT * FROM asset_files WHERE asset_id = @assetId ORDER BY role, id", new { assetId }).ConfigureAwait(false))
            .Select(r => r.ToFile()).ToList(), cancellationToken);

    public Task<IReadOnlyList<AssetFile>> GetFilesOfAsync(IReadOnlyCollection<long> assetIds, CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<AssetFile>>(async c =>
            (await c.QueryAsync<FileRow>("SELECT * FROM asset_files WHERE asset_id IN (SELECT value FROM json_each(@ids)) ORDER BY asset_id, role, id", new { ids = Json(assetIds) }).ConfigureAwait(false))
            .Select(r => r.ToFile()).ToList(), cancellationToken);

    public Task<AssetFile?> GetOriginalFileAsync(long assetId, CancellationToken cancellationToken) =>
        _db.ReadAsync(async c =>
            (await c.QueryFirstOrDefaultAsync<FileRow>("SELECT * FROM asset_files WHERE asset_id = @assetId AND role = 0 ORDER BY id LIMIT 1", new { assetId }).ConfigureAwait(false))?.ToFile(),
            cancellationToken);

    public Task<IReadOnlyList<AssetSummary>> QueryAsync(AssetQuery query, CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<AssetSummary>>(async c =>
        {
            var sql = AssetQuerySql.Build(query, _clock.UtcNow, _clock.LocalZone);
            var limit = query.Limit is { } l ? $" LIMIT {Math.Max(0, l)}" : string.Empty;
            var text = $"SELECT {SummaryColumns} FROM assets a {sql.Joins} {sql.WhereClause} {AssetQuerySql.OrderBy(query.Sort, sql.Joins.Length > 0)}{limit}";
            // Read by position instead of through Dapper: this is the grid's query and returns one row per photo.
            await using var command = c.CreateCommand();
            command.CommandText = text;
            foreach (var name in sql.Parameters.ParameterNames) command.Parameters.AddWithValue("@" + name, sql.Parameters.Get<object>(name));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var result = new List<AssetSummary>();
            var statement = reader.Handle!;
            while (reader.Read())
            {
                if ((result.Count & 0x3FF) == 0) cancellationToken.ThrowIfCancellationRequested();
                result.Add(ReadSummary(statement));
            }

            return result;
        }, cancellationToken);

    /// <summary>
    /// Column order of <see cref="SummaryColumns"/>. Straight from SQLite's own memory: the reader made a string of every
    /// identifier and date (two per photo) only to read a number from it, which was half of the time of this query.
    /// </summary>
    private static AssetSummary ReadSummary(sqlite3_stmt r)
    {
        var width = raw.sqlite3_column_int(r, 4);
        var height = raw.sqlite3_column_int(r, 5);
        if (raw.sqlite3_column_int(r, 6) is >= 5 and <= 8) (width, height) = (height, width);
        var version = raw.sqlite3_column_int(r, 9);
        var uid = raw.sqlite3_column_blob(r, 1);
        if (!Utf8Parser.TryParse(uid, out Guid id, out var read, 'D') || read != uid.Length) throw new FormatException("The catalog has a photo with an invalid identifier.");
        return new AssetSummary(raw.sqlite3_column_int64(r, 0), id, (MediaType)raw.sqlite3_column_int(r, 2), DbFormat.ParseLocal(raw.sqlite3_column_blob(r, 3)),
            width, height,
            IsNull(r, 7) ? null : TimeSpan.FromMilliseconds(raw.sqlite3_column_int64(r, 7)),
            raw.sqlite3_column_int(r, 8) != 0, version > 0, version, raw.sqlite3_column_int(r, 10) != 0, raw.sqlite3_column_int(r, 11) != 0, raw.sqlite3_column_int(r, 12) != 0,
            (ThumbnailState)raw.sqlite3_column_int(r, 13), Encoding.UTF8.GetString(raw.sqlite3_column_blob(r, 14)),
            IsNull(r, 15) ? null : DbFormat.ParseUtc(Encoding.UTF8.GetString(raw.sqlite3_column_blob(r, 15))));
    }

    private static bool IsNull(sqlite3_stmt r, int column) => raw.sqlite3_column_type(r, column) == raw.SQLITE_NULL;

    public Task<int> CountAsync(AssetQuery query, CancellationToken cancellationToken) =>
        _db.ReadAsync(async c =>
        {
            var sql = AssetQuerySql.Build(query, _clock.UtcNow, _clock.LocalZone);
            return (int)await c.ExecuteScalarAsync<long>($"SELECT count(*) FROM assets a {sql.Joins} {sql.WhereClause}", sql.Parameters).ConfigureAwait(false);
        }, cancellationToken);

    public Task<IReadOnlyList<GeoPoint>> QueryGeoPointsAsync(AssetQuery query, CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<GeoPoint>>(async c =>
        {
            var sql = AssetQuerySql.Build(query with { HasLocation = true }, _clock.UtcNow, _clock.LocalZone);
            var limit = query.Limit is { } l ? $" LIMIT {Math.Max(0, l)}" : string.Empty;
            var text = $"SELECT a.id, a.latitude, a.longitude, a.capture_local FROM assets a {sql.Joins} {sql.WhereClause} {AssetQuerySql.OrderBy(query.Sort, sql.Joins.Length > 0)}{limit}";
            var rows = await c.QueryAsync<GeoRow>(new CommandDefinition(text, sql.Parameters, cancellationToken: cancellationToken)).ConfigureAwait(false);
            var result = new List<GeoPoint>();
            foreach (var r in rows)
            {
                // Defensive: rows written by older versions or by hand might hold out-of-range values.
                if (r.Latitude is { } lat && r.Longitude is { } lon && GeoLocation.TryCreate(lat, lon, null, out _))
                {
                    result.Add(new GeoPoint(r.Id, lat, lon, DbFormat.ParseLocal(r.CaptureLocal)));
                }
            }

            return result;
        }, cancellationToken);

    public Task SetLocationAsync(IReadOnlyCollection<long> ids, GeoLocation? location, CancellationToken cancellationToken) =>
        _db.WriteAsync(async (c, t) =>
        {
            await c.ExecuteAsync(
                "UPDATE assets SET latitude = @lat, longitude = @lon, altitude = @alt WHERE id IN (SELECT value FROM json_each(@ids))",
                new { lat = location?.Latitude, lon = location?.Longitude, alt = location?.Altitude, ids = Json(ids) }, t).ConfigureAwait(false);
            await RefreshFtsAsync(c, t, ids).ConfigureAwait(false);
        }, cancellationToken);

    public Task<IReadOnlyList<OriginalFileRow>> GetAllOriginalFilesAsync(CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<OriginalFileRow>>(async c =>
        {
            var rows = await c.QueryAsync<FileRow, OriginalAssetRow, OriginalFileRow>(new CommandDefinition("""
                SELECT f.*, a.uid, a.media_type, a.capture_local, a.date_source, a.file_name
                FROM asset_files f JOIN assets a ON a.id = f.asset_id
                ORDER BY f.asset_id, f.role, f.id
                """, cancellationToken: cancellationToken),
                (f, a) => new OriginalFileRow(f.ToFile(), Guid.Parse(a.Uid), (MediaType)a.MediaType, DbFormat.ParseLocal(a.CaptureLocal), (DateSource)a.DateSource, a.FileName),
                splitOn: "uid").ConfigureAwait(false);
            return rows.ToList();
        }, cancellationToken);

    public Task<AssetFile?> FindFileByStoredPathAsync(string storedPath, CancellationToken cancellationToken) =>
        _db.ReadAsync(async c =>
            (await c.QuerySingleOrDefaultAsync<FileRow>("SELECT * FROM asset_files WHERE stored_path_key = @key", new { key = DbFormat.PathKey(storedPath) }).ConfigureAwait(false))?.ToFile(),
            cancellationToken);

    public Task<IReadOnlyList<(AssetFile File, bool InTrash)>> FindFilesByHashAsync(string sha256, CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<(AssetFile, bool)>>(async c =>
            (await c.QueryAsync<FileRow, long, (AssetFile, bool)>(
                "SELECT f.*, a.deleted_utc IS NOT NULL AS in_trash FROM asset_files f JOIN assets a ON a.id = f.asset_id WHERE f.sha256 = @sha256 ORDER BY in_trash, f.id",
                (f, inTrash) => (f.ToFile(), inTrash != 0), new { sha256 }, splitOn: "in_trash").ConfigureAwait(false)).ToList(),
            cancellationToken);

    public Task<IReadOnlyList<long>> SetFavoriteAsync(IReadOnlyCollection<long> ids, bool favorite, CancellationToken cancellationToken) =>
        UpdateChangedAsync("UPDATE assets SET is_favorite = @v WHERE is_favorite <> @v AND id IN (SELECT value FROM json_each(@ids)) RETURNING id", new { v = favorite ? 1 : 0, ids = Json(ids) }, cancellationToken);

    public Task<IReadOnlyList<long>> SetHiddenAsync(IReadOnlyCollection<long> ids, bool hidden, CancellationToken cancellationToken) =>
        UpdateChangedAsync("UPDATE assets SET is_hidden = @v WHERE is_hidden <> @v AND id IN (SELECT value FROM json_each(@ids)) RETURNING id", new { v = hidden ? 1 : 0, ids = Json(ids) }, cancellationToken);

    public Task<IReadOnlyList<long>> MoveToTrashAsync(IReadOnlyCollection<long> ids, DateTime deletedUtc, CancellationToken cancellationToken) =>
        UpdateChangedAsync("UPDATE assets SET deleted_utc = @d WHERE deleted_utc IS NULL AND id IN (SELECT value FROM json_each(@ids)) RETURNING id", new { d = DbFormat.Utc(deletedUtc), ids = Json(ids) }, cancellationToken);

    private Task<IReadOnlyList<long>> UpdateChangedAsync(string update, object parameters, CancellationToken cancellationToken) =>
        _db.WriteAsync<IReadOnlyList<long>>(async (c, t) => (await c.QueryAsync<long>(update, parameters, t).ConfigureAwait(false)).ToList(), cancellationToken);

    public Task<IReadOnlyList<TrashedAsset>> RestoreFromTrashAsync(IReadOnlyCollection<long> ids, CancellationToken cancellationToken) =>
        _db.WriteAsync<IReadOnlyList<TrashedAsset>>(async (c, t) =>
        {
            var p = new { ids = Json(ids) };
            var trashed = (await c.QueryAsync<(long Id, string Deleted)>("SELECT id, deleted_utc FROM assets WHERE deleted_utc IS NOT NULL AND id IN (SELECT value FROM json_each(@ids))", p, t).ConfigureAwait(false))
                .Select(r => new TrashedAsset(r.Id, DbFormat.ParseUtc(r.Deleted))).ToList();
            await c.ExecuteAsync("UPDATE assets SET deleted_utc = NULL WHERE deleted_utc IS NOT NULL AND id IN (SELECT value FROM json_each(@ids))", p, t).ConfigureAwait(false);
            return trashed;
        }, cancellationToken);

    public Task<int> ReturnToTrashAsync(IReadOnlyCollection<TrashedAsset> assets, CancellationToken cancellationToken) =>
        _db.WriteAsync(async (c, t) =>
        {
            var changed = 0;
            foreach (var sameDate in assets.GroupBy(a => a.DeletedUtc))
            {
                changed += await c.ExecuteAsync("UPDATE assets SET deleted_utc = @d WHERE deleted_utc IS NULL AND id IN (SELECT value FROM json_each(@ids))",
                    new { d = DbFormat.Utc(sameDate.Key), ids = Json(sameDate.Select(a => a.Id).ToList()) }, t).ConfigureAwait(false);
            }

            return changed;
        }, cancellationToken);

    public Task<IReadOnlyList<AssetFile>> RemoveFromCatalogAsync(IReadOnlyCollection<long> ids, CancellationToken cancellationToken) =>
        _db.WriteAsync<IReadOnlyList<AssetFile>>(async (c, t) =>
        {
            var p = new { ids = Json(ids) };
            var files = (await c.QueryAsync<FileRow>("SELECT * FROM asset_files WHERE asset_id IN (SELECT value FROM json_each(@ids))", p, t).ConfigureAwait(false)).Select(r => r.ToFile()).ToList();
            await c.ExecuteAsync("DELETE FROM assets_fts WHERE rowid IN (SELECT value FROM json_each(@ids))", p, t).ConfigureAwait(false);
            await c.ExecuteAsync("DELETE FROM assets WHERE id IN (SELECT value FROM json_each(@ids))", p, t).ConfigureAwait(false);
            return files;
        }, cancellationToken);

    public Task UpdateDetailsAsync(long id, AssetDetailsUpdate update, CancellationToken cancellationToken) =>
        _db.WriteAsync(async (c, t) =>
        {
            await c.ExecuteAsync("""
                UPDATE assets SET title = @Title, description = @Description, rating = @Rating,
                    latitude  = CASE WHEN @Clear = 1 THEN NULL WHEN @Lat IS NULL THEN latitude ELSE @Lat END,
                    longitude = CASE WHEN @Clear = 1 THEN NULL WHEN @Lat IS NULL THEN longitude ELSE @Lon END,
                    altitude  = CASE WHEN @Clear = 1 THEN NULL WHEN @Lat IS NULL THEN altitude ELSE @Alt END
                WHERE id = @id
                """, new
            {
                id,
                Title = string.IsNullOrWhiteSpace(update.Title) ? null : update.Title.Trim(),
                Description = string.IsNullOrWhiteSpace(update.Description) ? null : update.Description.Trim(),
                Rating = Math.Clamp(update.Rating, 0, 5),
                Clear = update.ClearLocation ? 1 : 0,
                Lat = update.Location?.Latitude,
                Lon = update.Location?.Longitude,
                Alt = update.Location?.Altitude,
            }, t).ConfigureAwait(false);
            await RefreshFtsAsync(c, t, [id]).ConfigureAwait(false);
        }, cancellationToken);

    public Task<CaptureSpan?> GetCaptureSpanAsync(IReadOnlyCollection<long> ids, CancellationToken cancellationToken) =>
        _db.ReadAsync(async c =>
        {
            var (count, first, last) = await c.QuerySingleAsync<(long, string?, string?)>(
                "SELECT count(*), min(capture_local), max(capture_local) FROM assets WHERE id IN (SELECT value FROM json_each(@ids))", new { ids = Json(ids) }).ConfigureAwait(false);
            return count == 0 ? null : new CaptureSpan((int)count, DbFormat.ParseLocal(first!), DbFormat.ParseLocal(last!));
        }, cancellationToken);

    public Task<IReadOnlyList<DatedAsset>> ShiftCaptureDatesAsync(IReadOnlyCollection<long> ids, TimeSpan by, CancellationToken cancellationToken) =>
        _db.WriteAsync<IReadOnlyList<DatedAsset>>(async (c, t) =>
        {
            var before = (await c.QueryAsync<(long Id, string Local, long? Offset, long Source)>(
                "SELECT id, capture_local, capture_offset_min, date_source FROM assets WHERE id IN (SELECT value FROM json_each(@ids))", new { ids = Json(ids) }, t).ConfigureAwait(false))
                .Select(r => new DatedAsset(r.Id, new CaptureDate(DbFormat.ParseLocal(r.Local), r.Offset is { } o ? TimeSpan.FromMinutes(o) : null, (DateSource)r.Source))).ToList();
            await SetDatesAsync(c, t, before.Select(d => d with { Date = d.Date.Shift(by) }).ToList()).ConfigureAwait(false);
            return before;
        }, cancellationToken);

    public Task<int> SetCaptureDatesAsync(IReadOnlyCollection<DatedAsset> dates, CancellationToken cancellationToken) =>
        _db.WriteAsync((c, t) => SetDatesAsync(c, t, dates), cancellationToken);

    /// <summary>One statement for all of them: with one per photo, 50,000 took seconds.</summary>
    private static Task<int> SetDatesAsync(SqliteConnection c, SqliteTransaction t, IReadOnlyCollection<DatedAsset> dates)
    {
        var rows = dates.Select(d => new object?[] { d.Id, DbFormat.Local(d.Date.LocalDateTime), (int?)d.Date.UtcOffset?.TotalMinutes, (int)d.Date.Source });
        return c.ExecuteAsync("""
            UPDATE assets SET capture_local = d.local, capture_offset_min = d.offset, date_source = d.source
            FROM (SELECT value ->> 0 AS id, value ->> 1 AS local, value ->> 2 AS offset, value ->> 3 AS source FROM json_each(@rows)) d
            WHERE assets.id = d.id
            """, new { rows = System.Text.Json.JsonSerializer.Serialize(rows) }, t);
    }

    public Task SetThumbnailStateAsync(long id, ThumbnailState state, CancellationToken cancellationToken) =>
        _db.WriteTogetherAsync((c, t) => c.ExecuteAsync("UPDATE assets SET thumb_state = @s WHERE id = @id", new { id, s = (int)state }, t), cancellationToken);

    public Task SetThumbnailReadyAsync(long id, ulong? hash, CancellationToken cancellationToken) =>
        _db.WriteTogetherAsync((c, t) => c.ExecuteAsync("UPDATE assets SET thumb_state = @s, phash = coalesce(@h, phash) WHERE id = @id",
            new { id, s = (int)ThumbnailState.Ready, h = hash is { } value ? unchecked((long)value) : (long?)null }, t), cancellationToken);

    public Task<int> ResetThumbnailStatesAsync(CancellationToken cancellationToken) =>
        _db.WriteAsync((c, t) => c.ExecuteAsync("UPDATE assets SET thumb_state = @pending WHERE thumb_state <> @pending", new { pending = (int)ThumbnailState.Pending }, t), cancellationToken);

    public Task<int> CountPendingThumbnailsAsync(CancellationToken cancellationToken) =>
        _db.ReadAsync(async c => (int)await c.ExecuteScalarAsync<long>("SELECT count(*) FROM assets WHERE thumb_state = 0 AND deleted_utc IS NULL AND original_available = 1").ConfigureAwait(false), cancellationToken);

    public Task SetPerceptualHashAsync(long id, ulong hash, CancellationToken cancellationToken) =>
        _db.WriteTogetherAsync((c, t) => c.ExecuteAsync("UPDATE assets SET phash = @h WHERE id = @id", new { id, h = unchecked((long)hash) }, t), cancellationToken);

    public Task<IReadOnlyList<long>> GetIdsWithThumbnailStateAsync(ThumbnailState state, int limit, CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<long>>(async c =>
            (await c.QueryAsync<long>("SELECT id FROM assets WHERE thumb_state = @s AND deleted_utc IS NULL AND original_available = 1 ORDER BY capture_local DESC LIMIT @limit", new { s = (int)state, limit }).ConfigureAwait(false)).ToList(),
            cancellationToken);

    public Task<IReadOnlyList<(long Id, ulong Hash)>> GetPerceptualHashesAsync(CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<(long, ulong)>>(async c =>
        {
            // By position, like the grid: one small row per photo of the library.
            await using var command = c.CreateCommand();
            command.CommandText = "SELECT id, phash FROM assets WHERE phash IS NOT NULL AND deleted_utc IS NULL";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var result = new List<(long, ulong)>();
            var statement = reader.Handle!;
            while (reader.Read())
            {
                if ((result.Count & 0x3FFF) == 0) cancellationToken.ThrowIfCancellationRequested();
                result.Add((raw.sqlite3_column_int64(statement, 0), unchecked((ulong)raw.sqlite3_column_int64(statement, 1))));
            }

            return result;
        }, cancellationToken);

    public Task<IReadOnlyList<long>> GetPhotosWithoutPerceptualHashAsync(int limit, CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<long>>(async c =>
            // Only photos whose grid thumbnail is ready: the hash is computed from that 360 px JPEG. Hashing a photo
            // before its thumbnail exists decoded the original a second time (a full HEVC decode for many HEICs).
            (await c.QueryAsync<long>("SELECT id FROM assets WHERE phash IS NULL AND media_type = 0 AND deleted_utc IS NULL AND original_available = 1 AND thumb_state = 1 LIMIT @limit", new { limit }).ConfigureAwait(false)).ToList(),
            cancellationToken);

    public Task UpdateFileAvailabilityAsync(long fileId, bool available, DateTime verifiedUtc, CancellationToken cancellationToken) =>
        _db.WriteAsync(async (c, t) =>
        {
            await c.ExecuteAsync("UPDATE asset_files SET is_available = @a, last_verified_utc = @v WHERE id = @fileId", new { fileId, a = available ? 1 : 0, v = DbFormat.Utc(verifiedUtc) }, t).ConfigureAwait(false);
            await c.ExecuteAsync("UPDATE assets SET original_available = @a WHERE id = (SELECT asset_id FROM asset_files WHERE id = @fileId AND role = 0)", new { fileId, a = available ? 1 : 0 }, t).ConfigureAwait(false);
        }, cancellationToken);

    public Task UpdateFileAvailabilityAsync(IReadOnlyCollection<long> fileIds, bool available, DateTime verifiedUtc, CancellationToken cancellationToken) =>
        fileIds.Count == 0 ? Task.CompletedTask : _db.WriteAsync(async (c, t) =>
        {
            var p = new { ids = Json(fileIds), a = available ? 1 : 0, v = DbFormat.Utc(verifiedUtc) };
            await c.ExecuteAsync("UPDATE asset_files SET is_available = @a, last_verified_utc = @v WHERE id IN (SELECT value FROM json_each(@ids))", p, t).ConfigureAwait(false);
            await c.ExecuteAsync("UPDATE assets SET original_available = @a WHERE id IN (SELECT asset_id FROM asset_files WHERE role = 0 AND id IN (SELECT value FROM json_each(@ids)))", p, t).ConfigureAwait(false);
        }, cancellationToken);

    public Task UpdateFileLocationAsync(long fileId, string storedPath, long size, DateTime modifiedUtc, CancellationToken cancellationToken) =>
        _db.WriteAsync(async (c, t) =>
        {
            await c.ExecuteAsync("""
                UPDATE asset_files SET stored_path = @storedPath, stored_path_key = @key, size_bytes = @size, file_modified_utc = @modified,
                    is_available = 1, last_verified_utc = @now WHERE id = @fileId
                """, new { fileId, storedPath, key = DbFormat.PathKey(storedPath), size, modified = DbFormat.Utc(modifiedUtc), now = DbFormat.Utc(_clock.UtcNow) }, t).ConfigureAwait(false);
            await c.ExecuteAsync("""
                UPDATE assets SET original_available = 1, file_name = @name
                WHERE id = (SELECT asset_id FROM asset_files WHERE id = @fileId AND role = 0)
                """, new { fileId, name = Path.GetFileName(storedPath) }, t).ConfigureAwait(false);
        }, cancellationToken);

    public Task RefreshOriginalAsync(AssetFile file, Asset current, CancellationToken cancellationToken) =>
        _db.WriteAsync(async (c, t) =>
        {
            await c.ExecuteAsync("""
                UPDATE asset_files SET size_bytes = @Size, sha256 = @Sha, file_modified_utc = @Modified, is_available = 1, last_verified_utc = @Now WHERE id = @Id
                """, new { file.Id, Size = file.SizeBytes, Sha = file.Sha256, Modified = DbFormat.Utc(file.FileModifiedUtc), Now = DbFormat.Utc(_clock.UtcNow) }, t).ConfigureAwait(false);
            if (file.Role != FileRole.Original) return;
            await c.ExecuteAsync("""
                UPDATE assets SET original_available = 1, file_size = @Size, file_modified_utc = @Modified,
                    pixel_width = @W, pixel_height = @H, orientation = @Orientation, duration_ms = @DurationMs,
                    camera_make = @Make, camera_model = @Model, lens = @Lens, f_number = @FNumber, exposure_s = @Exposure, iso = @Iso, focal_mm = @Focal,
                    capture_local      = CASE WHEN date_source = @Manual THEN capture_local ELSE @CaptureLocal END,
                    capture_offset_min = CASE WHEN date_source = @Manual THEN capture_offset_min ELSE @OffsetMin END,
                    date_source        = CASE WHEN date_source = @Manual THEN date_source ELSE @DateSource END,
                    latitude  = CASE WHEN latitude IS NULL THEN @Lat ELSE latitude END,
                    longitude = CASE WHEN latitude IS NULL THEN @Lon ELSE longitude END,
                    altitude  = CASE WHEN latitude IS NULL THEN @Alt ELSE altitude END,
                    thumb_state = 0, phash = NULL
                WHERE id = @AssetId
                """, new
            {
                file.AssetId,
                Size = file.SizeBytes,
                Modified = DbFormat.Utc(file.FileModifiedUtc),
                W = current.PixelWidth,
                H = current.PixelHeight,
                current.Orientation,
                DurationMs = current.Duration is { } d ? (long?)d.TotalMilliseconds : null,
                current.Camera.Make,
                current.Camera.Model,
                current.Camera.Lens,
                current.Camera.FNumber,
                Exposure = current.Camera.ExposureTimeSeconds,
                current.Camera.Iso,
                Focal = current.Camera.FocalLengthMm,
                Manual = (int)DateSource.Manual,
                CaptureLocal = DbFormat.Local(current.CaptureDate.LocalDateTime),
                OffsetMin = current.CaptureDate.UtcOffset is { } o ? (int?)o.TotalMinutes : null,
                DateSource = (int)current.CaptureDate.Source,
                Lat = current.Location?.Latitude,
                Lon = current.Location?.Longitude,
                Alt = current.Location?.Altitude,
            }, t).ConfigureAwait(false);
            await RefreshFtsAsync(c, t, [file.AssetId]).ConfigureAwait(false);
        }, cancellationToken);

    public Task<IReadOnlyList<AssetFile>> GetAllFilesAsync(CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<AssetFile>>(async c =>
            (await c.QueryAsync<FileRow>("SELECT * FROM asset_files ORDER BY id").ConfigureAwait(false)).Select(r => r.ToFile()).ToList(),
            cancellationToken);

    public Task<IReadOnlyList<IReadOnlyList<long>>> GetExactDuplicateGroupsAsync(CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<IReadOnlyList<long>>>(async c =>
        {
            // The repeated hashes come from their index alone; only the files that have one of them are looked up (looking
            // up the photo of every file took thirty times as long). Which of them are in the library is decided after.
            var rows = await c.QueryAsync<(string Sha, long AssetId)>("""
                SELECT f.sha256, f.asset_id FROM asset_files f CROSS JOIN assets a ON a.id = f.asset_id
                WHERE f.role = 0 AND a.deleted_utc IS NULL AND f.sha256 IN (
                    SELECT sha256 FROM asset_files WHERE sha256 IS NOT NULL GROUP BY sha256 HAVING count(*) > 1)
                ORDER BY f.sha256, f.asset_id
                """).ConfigureAwait(false);
            return rows.GroupBy(r => r.Sha).Select(g => (IReadOnlyList<long>)g.Select(x => x.AssetId).Distinct().ToList()).Where(g => g.Count > 1).ToList();
        }, cancellationToken);

    public Task<LibraryStatistics> GetStatisticsAsync(CancellationToken cancellationToken) =>
        _db.ReadAsync(async c =>
        {
            var s = await c.QuerySingleAsync<StatsRow>("""
                SELECT
                  (SELECT count(*) FROM assets WHERE media_type = 0 AND deleted_utc IS NULL) AS photos,
                  (SELECT count(*) FROM assets WHERE media_type = 1 AND deleted_utc IS NULL) AS videos,
                  (SELECT count(*) FROM assets WHERE is_hidden = 1 AND deleted_utc IS NULL) AS hidden,
                  (SELECT count(*) FROM assets WHERE deleted_utc IS NOT NULL) AS trash,
                  (SELECT count(*) FROM albums) AS albums,
                  (SELECT coalesce(sum(size_bytes), 0) FROM asset_files WHERE storage_mode = 0) AS referenced_bytes,
                  (SELECT coalesce(sum(size_bytes), 0) FROM asset_files WHERE storage_mode = 1) AS managed_bytes,
                  (SELECT count(*) FROM asset_files WHERE is_available = 0) AS unavailable,
                  (SELECT count(*) FROM assets WHERE thumb_state = 0) AS pending_thumbs
                """).ConfigureAwait(false);
            return new LibraryStatistics((int)s.Photos, (int)s.Videos, (int)s.Hidden, (int)s.Trash, (int)s.Albums, s.ReferencedBytes, s.ManagedBytes, (int)s.Unavailable, (int)s.PendingThumbs);
        }, cancellationToken);

    public Task<IReadOnlyList<string>> GetDistinctValuesAsync(SmartField field, CancellationToken cancellationToken)
    {
        var sql = field switch
        {
            SmartField.Camera => "SELECT DISTINCT trim(CASE WHEN camera_model LIKE camera_make || '%' THEN camera_model ELSE coalesce(camera_make,'') || ' ' || coalesce(camera_model,'') END) AS v FROM assets WHERE (camera_model IS NOT NULL OR camera_make IS NOT NULL) AND is_hidden = 0 AND deleted_utc IS NULL ORDER BY v",
            SmartField.CaptureDate => "SELECT DISTINCT substr(capture_local, 1, 4) AS v FROM assets WHERE is_hidden = 0 AND deleted_utc IS NULL AND capture_local >= '1826' ORDER BY v DESC",
            SmartField.Lens => "SELECT DISTINCT lens FROM assets WHERE lens IS NOT NULL ORDER BY lens",
            SmartField.Format => "SELECT DISTINCT format FROM assets ORDER BY format",
            SmartField.Keyword => "SELECT name FROM keywords ORDER BY name",
            _ => throw new ArgumentOutOfRangeException(nameof(field), field, "No distinct list for this field."),
        };
        return _db.ReadAsync<IReadOnlyList<string>>(async c => (await c.QueryAsync<string>(sql).ConfigureAwait(false)).Where(v => !string.IsNullOrWhiteSpace(v)).ToList(), cancellationToken);
    }

    public Task RefreshSearchIndexAsync(IReadOnlyCollection<long>? ids, CancellationToken cancellationToken) =>
        _db.WriteAsync((c, t) => RefreshFtsAsync(c, t, ids), cancellationToken);

    /// <summary>Rebuilds FTS rows. Must be called inside the transaction that changed the indexed data.</summary>
    internal static async Task RefreshFtsAsync(SqliteConnection c, SqliteTransaction t, IReadOnlyCollection<long>? ids)
    {
        var filter = ids is null ? string.Empty : "WHERE a.id IN (SELECT value FROM json_each(@ids))";
        var deleteFilter = ids is null ? string.Empty : "WHERE rowid IN (SELECT value FROM json_each(@ids))";
        var p = new { ids = ids is null ? "[]" : Json(ids) };
        await c.ExecuteAsync($"DELETE FROM assets_fts {deleteFilter}", p, t).ConfigureAwait(false);
        await c.ExecuteAsync($"""
            INSERT INTO assets_fts (rowid, file_name, title, description, keywords, camera, lens, albums, format)
            SELECT a.id, a.file_name, coalesce(a.title, ''), coalesce(a.description, ''),
                coalesce((SELECT group_concat(k.name, ' ') FROM asset_keywords ak JOIN keywords k ON k.id = ak.keyword_id WHERE ak.asset_id = a.id), ''),
                trim(coalesce(a.camera_make, '') || ' ' || coalesce(a.camera_model, '')),
                coalesce(a.lens, ''),
                coalesce((SELECT group_concat(al.name, ' ') FROM album_assets x JOIN albums al ON al.id = x.album_id WHERE x.asset_id = a.id), ''),
                a.format
            FROM assets a {filter}
            """, p, t).ConfigureAwait(false);
    }

    internal static string Json(IEnumerable<long> ids) => JsonSerializer.Serialize(ids);

    // ---- Row types (SQLite returns INTEGER as long and REAL as double) ----
#pragma warning disable CA1812 // Instantiated by Dapper
    private sealed class StatsRow
    {
        public long Photos { get; set; }
        public long Videos { get; set; }
        public long Hidden { get; set; }
        public long Trash { get; set; }
        public long Albums { get; set; }
        public long ReferencedBytes { get; set; }
        public long ManagedBytes { get; set; }
        public long Unavailable { get; set; }
        public long PendingThumbs { get; set; }
    }

    private sealed class GeoRow
    {
        public long Id { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public string CaptureLocal { get; set; } = "";
    }

    internal sealed class AssetRow
    {
        public long Id { get; set; }
        public string Uid { get; set; } = "";
        public long MediaType { get; set; }
        public string CaptureLocal { get; set; } = "";
        public long? CaptureOffsetMin { get; set; }
        public long DateSource { get; set; }
        public string ImportedUtc { get; set; } = "";
        public string FileModifiedUtc { get; set; } = "";
        public long PixelWidth { get; set; }
        public long PixelHeight { get; set; }
        public long Orientation { get; set; }
        public long? DurationMs { get; set; }
        public string FileName { get; set; } = "";
        public string Format { get; set; } = "";
        public long FileSize { get; set; }
        public string? CameraMake { get; set; }
        public string? CameraModel { get; set; }
        public string? Lens { get; set; }
        public double? FNumber { get; set; }
        public double? ExposureS { get; set; }
        public long? Iso { get; set; }
        public double? FocalMm { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public double? Altitude { get; set; }
        public string? Title { get; set; }
        public string? Description { get; set; }
        public long Rating { get; set; }
        public long IsFavorite { get; set; }
        public long IsHidden { get; set; }
        public string? DeletedUtc { get; set; }
        public long EditVersion { get; set; }
        public long HasLiveVideo { get; set; }
        public long HasRawPair { get; set; }
        public long ThumbState { get; set; }
        public long OriginalAvailable { get; set; }
        public long? Phash { get; set; }
        public string? MetadataJson { get; set; }

        public Asset ToAsset()
        {
            GeoLocation? location = null;
            if (Latitude is { } lat && Longitude is { } lon && GeoLocation.TryCreate(lat, lon, Altitude, out var g))
            {
                location = g;
            }

            return new Asset
            {
                Id = Id,
                Uid = Guid.Parse(Uid),
                MediaType = (MediaType)MediaType,
                CaptureDate = new CaptureDate(DbFormat.ParseLocal(CaptureLocal), CaptureOffsetMin is { } o ? TimeSpan.FromMinutes(o) : null, (DateSource)DateSource),
                ImportedUtc = DbFormat.ParseUtc(ImportedUtc),
                FileModifiedUtc = DbFormat.ParseUtc(FileModifiedUtc),
                PixelWidth = (int)PixelWidth,
                PixelHeight = (int)PixelHeight,
                Orientation = (int)Orientation,
                Duration = DurationMs is { } d ? TimeSpan.FromMilliseconds(d) : null,
                FileName = FileName,
                Format = Format,
                FileSize = FileSize,
                Camera = new CameraInfo(CameraMake, CameraModel, Lens, FNumber, ExposureS, Iso is { } i ? (int)i : null, FocalMm),
                Location = location,
                Title = Title,
                Description = Description,
                Rating = (int)Rating,
                IsFavorite = IsFavorite != 0,
                IsHidden = IsHidden != 0,
                DeletedUtc = DbFormat.ParseUtcOrNull(DeletedUtc),
                HasEdits = EditVersion > 0,
                HasLiveVideo = HasLiveVideo != 0,
                HasRawPair = HasRawPair != 0,
                ThumbnailState = (ThumbnailState)ThumbState,
                PerceptualHash = Phash is { } h ? unchecked((ulong)h) : null,
            };
        }
    }

    private sealed class OriginalAssetRow
    {
        public string Uid { get; set; } = "";
        public long MediaType { get; set; }
        public string CaptureLocal { get; set; } = "";
        public long DateSource { get; set; }
        public string FileName { get; set; } = "";
    }

    internal sealed class FileRow
    {
        public long Id { get; set; }
        public long AssetId { get; set; }
        public long Role { get; set; }
        public long StorageMode { get; set; }
        public string StoredPath { get; set; } = "";
        public long SizeBytes { get; set; }
        public string Sha256 { get; set; } = "";
        public string FileModifiedUtc { get; set; } = "";
        public string Format { get; set; } = "";
        public long IsAvailable { get; set; }
        public string LastVerifiedUtc { get; set; } = "";

        public AssetFile ToFile() => new()
        {
            Id = Id,
            AssetId = AssetId,
            Role = (FileRole)Role,
            StorageMode = (StorageMode)StorageMode,
            StoredPath = StoredPath,
            SizeBytes = SizeBytes,
            Sha256 = Sha256,
            FileModifiedUtc = DbFormat.ParseUtc(FileModifiedUtc),
            Format = Format,
            IsAvailable = IsAvailable != 0,
            LastVerifiedUtc = DbFormat.ParseUtc(LastVerifiedUtc),
        };
    }
#pragma warning restore CA1812
}
