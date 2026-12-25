using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Domain;

namespace PhotosWindows.Infrastructure.Persistence;

public sealed class KeywordRepository : IKeywordRepository
{
    private readonly SqliteDb _db;

    public KeywordRepository(SqliteDb db) => _db = db;

    public Task<IReadOnlyList<Keyword>> GetAllAsync(CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<Keyword>>(async c =>
            (await c.QueryAsync<(long Id, string Name, long Count)>("""
                SELECT k.id, k.name, count(a.id) FROM keywords k
                LEFT JOIN asset_keywords ak ON ak.keyword_id = k.id
                LEFT JOIN assets a ON a.id = ak.asset_id AND a.is_hidden = 0 AND a.deleted_utc IS NULL
                GROUP BY k.id ORDER BY k.name COLLATE NOCASE
                """).ConfigureAwait(false)).Select(r => new Keyword(r.Id, r.Name, (int)r.Count)).ToList(),
            cancellationToken);

    public Task<IReadOnlyList<string>> GetForAssetAsync(long assetId, CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<string>>(async c =>
            (await c.QueryAsync<string>("SELECT k.name FROM asset_keywords ak JOIN keywords k ON k.id = ak.keyword_id WHERE ak.asset_id = @assetId ORDER BY k.name COLLATE NOCASE", new { assetId }).ConfigureAwait(false)).ToList(),
            cancellationToken);

    public Task AddAsync(IReadOnlyCollection<long> assetIds, IReadOnlyCollection<string> keywords, CancellationToken cancellationToken) =>
        _db.WriteAsync(async (c, t) =>
        {
            await AddInTransactionAsync(c, t, assetIds, keywords).ConfigureAwait(false);
            await AssetRepository.RefreshFtsAsync(c, t, assetIds).ConfigureAwait(false);
        }, cancellationToken);

    internal static async Task AddInTransactionAsync(SqliteConnection c, SqliteTransaction t, IReadOnlyCollection<long> assetIds, IEnumerable<string> keywords)
    {
        foreach (var raw in keywords)
        {
            var name = raw?.Trim();
            if (string.IsNullOrEmpty(name)) continue;
            if (name.Length > LibraryRules.MaxNameLength) name = name[..LibraryRules.MaxNameLength];
            await c.ExecuteAsync("INSERT INTO keywords(name) VALUES (@name) ON CONFLICT(name) DO NOTHING", new { name }, t).ConfigureAwait(false);
            var keywordId = await c.ExecuteScalarAsync<long>("SELECT id FROM keywords WHERE name = @name", new { name }, t).ConfigureAwait(false);
            await c.ExecuteAsync(
                "INSERT OR IGNORE INTO asset_keywords(asset_id, keyword_id) SELECT value, @keywordId FROM json_each(@ids)",
                new { keywordId, ids = AssetRepository.Json(assetIds) }, t).ConfigureAwait(false);
        }
    }

    public Task RemoveAsync(IReadOnlyCollection<long> assetIds, string keyword, CancellationToken cancellationToken) =>
        _db.WriteAsync(async (c, t) =>
        {
            await c.ExecuteAsync(
                "DELETE FROM asset_keywords WHERE keyword_id = (SELECT id FROM keywords WHERE name = @keyword) AND asset_id IN (SELECT value FROM json_each(@ids))",
                new { keyword = keyword.Trim(), ids = AssetRepository.Json(assetIds) }, t).ConfigureAwait(false);
            await AssetRepository.RefreshFtsAsync(c, t, assetIds).ConfigureAwait(false);
        }, cancellationToken);

    public Task RenameAsync(IReadOnlyCollection<long> keywordIds, string newName, CancellationToken cancellationToken)
    {
        var name = LibraryRules.NormalizeName(newName, nameof(newName));
        return _db.WriteAsync(async (c, t) =>
        {
            var renamed = (await c.QueryAsync<(long Id, string Name)>("SELECT id, name FROM keywords WHERE id IN (SELECT value FROM json_each(@ids)) ORDER BY id", new { ids = AssetRepository.Json(keywordIds) }, t).ConfigureAwait(false)).ToList();
            if (renamed.Count == 0) return;
            var target = await c.ExecuteScalarAsync<long?>("SELECT id FROM keywords WHERE name = @name", new { name }, t).ConfigureAwait(false) ?? renamed[0].Id;
            var others = AssetRepository.Json(renamed.Select(k => k.Id).Where(id => id != target).ToList());
            await c.ExecuteAsync("INSERT OR IGNORE INTO asset_keywords(asset_id, keyword_id) SELECT asset_id, @target FROM asset_keywords WHERE keyword_id IN (SELECT value FROM json_each(@others))", new { target, others }, t).ConfigureAwait(false);
            await c.ExecuteAsync("DELETE FROM keywords WHERE id IN (SELECT value FROM json_each(@others))", new { others }, t).ConfigureAwait(false);
            // Also when it already had that name: "dog" can be renamed to "Dog".
            if (renamed.Any(k => k.Id == target)) await c.ExecuteAsync("UPDATE keywords SET name = @name WHERE id = @target", new { name, target }, t).ConfigureAwait(false);
            await RenameInSmartAlbumsAsync(c, t, renamed.Select(k => k.Name).ToHashSet(StringComparer.OrdinalIgnoreCase), name).ConfigureAwait(false);

            var ids = (await c.QueryAsync<long>("SELECT asset_id FROM asset_keywords WHERE keyword_id = @target", new { target }, t).ConfigureAwait(false)).ToList();
            await AssetRepository.RefreshFtsAsync(c, t, ids).ConfigureAwait(false);
        }, cancellationToken);
    }

    private static async Task RenameInSmartAlbumsAsync(SqliteConnection c, SqliteTransaction t, HashSet<string> names, string name)
    {
        foreach (var (id, json) in (await c.QueryAsync<(long Id, string Json)>("SELECT id, smart_json FROM albums WHERE smart_json IS NOT NULL", transaction: t).ConfigureAwait(false)).ToList())
        {
            if (JsonSerializer.Deserialize<SmartAlbumDefinition>(json, AlbumRepository.JsonOptions) is not { } album) continue;
            var rules = album.Rules.Select(r => r is { Field: SmartField.Keyword, Operator: SmartOperator.Is or SmartOperator.IsNot } && names.Contains(r.Value.Trim()) ? r with { Value = name } : r).ToList();
            if (rules.SequenceEqual(album.Rules)) continue;
            await c.ExecuteAsync("UPDATE albums SET smart_json = @json WHERE id = @id", new { id, json = JsonSerializer.Serialize(album with { Rules = rules }, AlbumRepository.JsonOptions) }, t).ConfigureAwait(false);
        }
    }

    public Task DeleteAsync(IReadOnlyCollection<long> keywordIds, CancellationToken cancellationToken) =>
        _db.WriteAsync(async (c, t) =>
        {
            var p = new { keywords = AssetRepository.Json(keywordIds) };
            var ids = (await c.QueryAsync<long>("SELECT DISTINCT asset_id FROM asset_keywords WHERE keyword_id IN (SELECT value FROM json_each(@keywords))", p, t).ConfigureAwait(false)).ToList();
            await c.ExecuteAsync("DELETE FROM keywords WHERE id IN (SELECT value FROM json_each(@keywords))", p, t).ConfigureAwait(false);
            await AssetRepository.RefreshFtsAsync(c, t, ids).ConfigureAwait(false);
        }, cancellationToken);
}
