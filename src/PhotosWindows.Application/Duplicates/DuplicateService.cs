using System.Numerics;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Organization;
using PhotosWindows.Domain;

namespace PhotosWindows.Application.Duplicates;

public enum DuplicateKind
{
    /// <summary>Identical bytes (same SHA-256).</summary>
    Exact = 0,

    /// <summary>Visually similar (perceptual hash) — a suggestion only.</summary>
    Similar = 1,
}

public sealed record DuplicateGroup(DuplicateKind Kind, IReadOnlyList<Asset> Assets, int MaxDistance);

/// <summary>
/// Finds duplicates. Never deletes anything automatically: resolving a group moves the items the user did not keep
/// to Recently Deleted, from where they can still be recovered.
/// </summary>
public sealed class DuplicateService
{
    public const int DefaultSimilarityThreshold = 6;
    private readonly IAssetRepository _assets;
    private readonly IDuplicateDismissalRepository _dismissals;
    private readonly OrganizationService _organization;

    public DuplicateService(IAssetRepository assets, IDuplicateDismissalRepository dismissals, OrganizationService organization)
    {
        _assets = assets;
        _dismissals = dismissals;
        _organization = organization;
    }

    public async Task<IReadOnlyList<DuplicateGroup>> FindAsync(bool includeSimilar, int threshold, CancellationToken ct)
    {
        var dismissed = await _dismissals.GetDismissedAsync(ct).ConfigureAwait(false);
        var groups = new List<(DuplicateKind Kind, List<long> Ids, int Distance)>();
        var inExact = new HashSet<long>();

        foreach (var ids in await _assets.GetExactDuplicateGroupsAsync(ct).ConfigureAwait(false))
        {
            var filtered = RemoveDismissed(ids, dismissed);
            if (filtered.Count < 2) continue;
            groups.Add((DuplicateKind.Exact, filtered, 0));
            inExact.UnionWith(filtered);
        }

        if (includeSimilar)
        {
            var hashes = await _assets.GetPerceptualHashesAsync(ct).ConfigureAwait(false);
            foreach (var (ids, distance) in FindSimilarClusters(hashes, Math.Clamp(threshold, 0, 7), dismissed, ct))
            {
                if (ids.All(inExact.Contains)) continue;
                groups.Add((DuplicateKind.Similar, ids, distance));
            }
        }

        var result = new List<DuplicateGroup>();
        var byId = (await _assets.GetManyAsync(groups.SelectMany(g => g.Ids).ToHashSet(), ct).ConfigureAwait(false)).ToDictionary(a => a.Id);
        foreach (var g in groups)
        {
            var assets = g.Ids.Where(byId.ContainsKey).Select(id => byId[id]);
            var visible = assets.Where(a => !a.IsInTrash).OrderBy(a => a.CaptureDate.LocalDateTime).ThenBy(a => a.Id).ToList();
            if (visible.Count >= 2) result.Add(new DuplicateGroup(g.Kind, visible, g.Distance));
        }

        return result;
    }

    /// <summary>
    /// Clusters 64-bit hashes whose Hamming distance is ≤ <paramref name="threshold"/> (≤ 7).
    /// Uses 8 bands of 8 bits: by the pigeonhole principle two hashes within distance 7 share at least one band,
    /// so only bucket-mates are compared instead of every pair.
    /// </summary>
    internal static IReadOnlyList<(List<long> Ids, int MaxDistance)> FindSimilarClusters(IReadOnlyList<(long Id, ulong Hash)> hashes, int threshold, IReadOnlySet<(long, long)> dismissed, CancellationToken ct)
    {
        // Everything below works on positions in id order (the smaller position is the smaller id). Comparing the same
        // pair again in another band changes nothing, so pairs are not remembered: that set held every pair compared,
        // 2.6 GB for 50,000 photos.
        var items = hashes.OrderBy(h => h.Id).ToArray();
        var parent = new int[items.Length];
        for (var i = 0; i < parent.Length; i++) parent[i] = i;
        var maxDistance = new int[items.Length];

        int Find(int x)
        {
            while (parent[x] != x) x = parent[x] = parent[parent[x]];
            return x;
        }

        var start = new int[257];
        var bucketHash = new ulong[items.Length];
        var bucketItem = new int[items.Length];
        for (var shift = 0; shift < 64; shift += 8)
        {
            ct.ThrowIfCancellationRequested();
            // Counting sort by this band: each bucket ends up contiguous, so the comparison below runs over plain arrays.
            Array.Clear(start);
            foreach (var item in items) start[(byte)(item.Hash >> shift) + 1]++;
            for (var b = 0; b < 256; b++) start[b + 1] += start[b];
            var next = (int[])start.Clone();
            for (var i = 0; i < items.Length; i++)
            {
                var slot = next[(byte)(items[i].Hash >> shift)]++;
                bucketHash[slot] = items[i].Hash;
                bucketItem[slot] = i;
            }

            for (var bucket = 0; bucket < 256; bucket++)
            {
                var (from, to) = (start[bucket], start[bucket + 1]);
                if (to - from > 5000) continue; // degenerate buckets (e.g. blank images) are skipped
                ct.ThrowIfCancellationRequested();
                for (var i = from; i < to; i++)
                {
                    var hash = bucketHash[i];
                    for (var j = i + 1; j < to; j++)
                    {
                        var d = BitOperations.PopCount(hash ^ bucketHash[j]);
                        if (d > threshold) continue;
                        var (a, b) = (bucketItem[i], bucketItem[j]);
                        if (dismissed.Count > 0 && dismissed.Contains((items[a].Id, items[b].Id))) continue;
                        var ra = Find(a);
                        var rb = Find(b);
                        var md = Math.Max(d, Math.Max(maxDistance[ra], maxDistance[rb]));
                        if (ra != rb) parent[rb] = ra;
                        maxDistance[ra] = md;
                    }
                }
            }
        }

        var clusters = new Dictionary<int, List<long>>();
        var sizes = new int[items.Length];
        for (var i = 0; i < items.Length; i++) sizes[Find(i)]++;
        for (var i = 0; i < items.Length; i++)
        {
            var root = Find(i);
            if (sizes[root] < 2) continue;
            if (!clusters.TryGetValue(root, out var ids)) clusters[root] = ids = new List<long>(sizes[root]);
            ids.Add(items[i].Id);
        }

        return clusters.Select(c => (c.Value, maxDistance[c.Key])).ToList();
    }

    /// <summary>Keeps <paramref name="keepId"/> and moves the other members to Recently Deleted.</summary>
    public async Task ResolveAsync(DuplicateGroup group, long keepId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (group.Assets.All(a => a.Id != keepId)) throw new ArgumentException("The item to keep must belong to the group.", nameof(keepId));
        var others = group.Assets.Where(a => a.Id != keepId).Select(a => a.Id).ToList();
        await _organization.MoveToTrashAsync(others, ct).ConfigureAwait(false);
    }

    /// <summary>Marks every pair in the group as "not duplicates" so it is not suggested again.</summary>
    public async Task DismissAsync(DuplicateGroup group, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(group);
        for (var i = 0; i < group.Assets.Count; i++)
        {
            for (var j = i + 1; j < group.Assets.Count; j++)
            {
                await _dismissals.DismissAsync(group.Assets[i].Id, group.Assets[j].Id, ct).ConfigureAwait(false);
            }
        }
    }

    private static List<long> RemoveDismissed(IReadOnlyList<long> ids, IReadOnlySet<(long, long)> dismissed)
    {
        // An exact group is dismissed when all its pairs were dismissed.
        var allDismissed = true;
        for (var i = 0; i < ids.Count && allDismissed; i++)
        {
            for (var j = i + 1; j < ids.Count; j++)
            {
                if (!dismissed.Contains((Math.Min(ids[i], ids[j]), Math.Max(ids[i], ids[j])))) { allDismissed = false; break; }
            }
        }

        return allDismissed ? [] : ids.ToList();
    }
}
