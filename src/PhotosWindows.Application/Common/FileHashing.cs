using System.Buffers;
using System.Security.Cryptography;

namespace PhotosWindows.Application.Common;

public static class FileHashing
{
    private const int BufferSize = 1024 * 1024;

    /// <summary>Streams the file through SHA-256 (lower-case hex). The file is opened read-only.</summary>
    public static async Task<string> Sha256Async(string path, CancellationToken cancellationToken)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await ReadAheadAsync(path, chunk =>
        {
            sha.AppendData(chunk.Span);
            return ValueTask.CompletedTask;
        }, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    /// <summary>
    /// Reads the file in order, asking the disk for the next megabyte while <paramref name="use"/> works on the previous
    /// one. Buffers are pooled: one megabyte allocated per file filled the large object heap during an import.
    /// </summary>
    private static async Task ReadAheadAsync(string path, Func<ReadOnlyMemory<byte>, ValueTask> use, CancellationToken cancellationToken)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var current = ArrayPool<byte>.Shared.Rent(BufferSize);
        var next = ArrayPool<byte>.Shared.Rent(BufferSize);
        var reading = ValueTask.FromResult(0);
        var pending = false;
        try
        {
            var read = await input.ReadAsync(current, cancellationToken).ConfigureAwait(false);
            while (read > 0)
            {
                reading = input.ReadAsync(next, cancellationToken);
                pending = true;
                await use(current.AsMemory(0, read)).ConfigureAwait(false);
                pending = false;
                read = await reading.ConfigureAwait(false);
                (current, next) = (next, current);
            }
        }
        finally
        {
            if (pending)
            {
                // Something failed while the disk was still filling the other buffer: it must finish before the pool
                // gives that buffer to someone else.
                try
                {
                    await reading.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
                {
                    // The first error is the one to report.
                }
            }

            ArrayPool<byte>.Shared.Return(current);
            ArrayPool<byte>.Shared.Return(next);
        }
    }

    /// <summary>
    /// Copies <paramref name="source"/> to a NEW file <paramref name="destination"/> (never overwrites) while hashing
    /// the bytes read, so the source is read exactly once. The destination is flushed to disk before returning.
    /// On failure or cancellation the partial destination is deleted; a file that already had that name is left alone.
    /// </summary>
    public static async Task<string> CopyWithHashAsync(string source, string destination, CancellationToken cancellationToken)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Outside the try: when the name is taken this throws, and the file there belongs to someone else (deleting it
        // destroyed the finished copy of another import worker with a photo of the same name).
        var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0, FileOptions.Asynchronous);
        try
        {
            await using (output.ConfigureAwait(false))
            {
                await ReadAheadAsync(source, async chunk =>
                {
                    // Written and hashed at the same time: both only read the buffer.
                    var writing = output.WriteAsync(chunk, cancellationToken);
                    sha.AppendData(chunk.Span);
                    await writing.ConfigureAwait(false);
                }, cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }

            File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
            return Convert.ToHexStringLower(sha.GetHashAndReset());
        }
        catch
        {
            TryDelete(destination);
            throw;
        }
    }

    /// <summary>Deletes a half-written file of ours; a failure is ignored (verification reports what is left).</summary>
    internal static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
            // Left behind as *.pwpartial; library verification reports and cleans these files.
        }
        catch (UnauthorizedAccessException)
        {
            // Same as above.
        }
    }
}

public static class PathSafety
{
    /// <summary>True when <paramref name="candidate"/> is <paramref name="root"/> or inside it (after full path normalisation).</summary>
    public static bool IsUnder(string candidate, string root)
    {
        var c = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return c.Equals(r, comparison) || c.StartsWith(r + Path.DirectorySeparatorChar, comparison);
    }

    /// <summary>Replaces characters that are invalid in Windows file names.</summary>
    public static string SanitizeFileName(string name)
    {
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars()) { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };
        var chars = name.Select(ch => invalid.Contains(ch) || char.IsControl(ch) ? '_' : ch).ToArray();
        var result = new string(chars).Trim().TrimEnd('.');
        return result.Length == 0 ? "untitled" : result;
    }

    /// <summary>
    /// Returns a path in <paramref name="directory"/> that does not exist yet, appending " (n)" before the extension if needed.
    /// With <paramref name="reserve"/>, also one that nobody else has: it takes the name, or answers that it was taken.
    /// </summary>
    public static string UniquePath(string directory, string fileName, Func<string, bool>? reserve = null)
    {
        var safe = SanitizeFileName(fileName);
        var stem = Path.GetFileNameWithoutExtension(safe);
        var ext = Path.GetExtension(safe);
        var candidate = Path.Combine(directory, safe);
        for (var i = 1; File.Exists(candidate) || File.Exists(candidate + PartialSuffix) || (reserve is not null && !reserve(candidate)); i++)
        {
            candidate = Path.Combine(directory, $"{stem} ({i}){ext}");
        }

        return candidate;
    }

    /// <summary>The names <see cref="UniquePath"/> found taken before it chose <paramref name="chosen"/>.</summary>
    internal static IEnumerable<string> NamesBefore(string chosen, string directory, string fileName)
    {
        var safe = SanitizeFileName(fileName);
        var candidate = Path.Combine(directory, safe);
        for (var i = 1; candidate != chosen; i++)
        {
            yield return candidate;
            if (i > 10_000) yield break;
            candidate = Path.Combine(directory, $"{Path.GetFileNameWithoutExtension(safe)} ({i}){Path.GetExtension(safe)}");
        }
    }

    public const string PartialSuffix = ".pwpartial";
}
