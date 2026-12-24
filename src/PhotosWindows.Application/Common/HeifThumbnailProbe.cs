using System.Buffers.Binary;
using PhotosWindows.Application.Abstractions;

namespace PhotosWindows.Application.Common;

/// <summary>
/// Tells from the HEIF container whether the file stores a thumbnail image (an item referenced with 'thmb' in the
/// 'iref' box of 'meta'), reading only the first boxes of the file.
/// <para>
/// Why: when a HEIC has no stored thumbnail, Windows still "returns" one by decoding and scaling the whole image — as
/// costly as a full decode (575–740 ms, ~350 ms CPU) and with its own HEVC decoder — and WinRT's GetThumbnailAsync
/// throws ArgumentException for about half of them. Measured on Windows 11 with a large library of phone photos: 0 of 30 HEICs
/// without camera EXIF and 14 of 100 camera HEICs had no 'thmb'; for them the app decoded the image twice, and that
/// raised private memory to ~3 GB while only one counted full decode was running.
/// </para>
/// </summary>
public static class HeifThumbnailProbe
{
    /// <summary>Most 'meta' boxes are a few KB; anything above this is treated as unknown.</summary>
    internal const int MaxMetaBytes = 1 << 20;

    /// <summary>True or false when the container says so; null when it cannot be read (callers keep their old behaviour).</summary>
    public static bool? HasThumbnail(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            return HasThumbnail(stream);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            // A stream that rejects a position (should not happen after the bounds checks): unknown.
            return null;
        }
    }

    /// <summary>
    /// Colour space of the main image, from its 'colr' property; null when it has none, is not understood or cannot be read.
    /// Windows converts the full image with it but not the embedded thumbnail: a Display P3 photo looked duller in the grid
    /// than in the viewer (measured: 212,74,58 against 230,58,45).
    /// </summary>
    public static ColorProfile? ReadColorProfile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            return ReadColorProfile(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public static ColorProfile? ReadColorProfile(Stream stream) => ReadMeta(stream) is { } meta ? MetaColorProfile(meta) : null;

    public static bool? HasThumbnail(Stream stream) => ReadMeta(stream) is { } meta ? MetaHasThumbnail(meta) : null;

    /// <summary>The body of the 'meta' box, or null when the file does not start like a HEIF or the box is not credible.</summary>
    private static byte[]? ReadMeta(Stream stream)
    {
        // Top-level boxes: ftyp, meta, (mdat…). 'meta' comes before the image data in every HEIC seen so far.
        Span<byte> header = stackalloc byte[16];
        for (var i = 0; i < 8; i++)
        {
            if (!TryReadHeader(stream, header, out var size, out var type, out var headerLength)) return null;
            if (type == "meta")
            {
                var body = size - headerLength;
                if (body is < 4 or > MaxMetaBytes) return null;
                var meta = new byte[body];
                if (stream.ReadAtLeast(meta, meta.Length, throwOnEndOfStream: false) != meta.Length) return null;
                return meta;
            }

            if (type == "mdat" || size < headerLength) return null;
            if (!stream.CanSeek) return null;
            // A size beyond the end of the file (corrupt, or a lying 64-bit size) is unknown, not an error: Seek would
            // throw ArgumentOutOfRangeException for offsets a stream cannot represent.
            var skip = size - headerLength;
            if (skip > stream.Length - stream.Position) return null;
            stream.Seek(skip, SeekOrigin.Current);
        }

        return null;
    }

    /// <summary>The 'meta' FullBox body: version/flags, then child boxes; looks for a 'thmb' reference in 'iref'.</summary>
    internal static bool? MetaHasThumbnail(ReadOnlySpan<byte> meta)
    {
        var children = meta[4..];
        while (children.Length >= 8)
        {
            if (!TryBox(children, out var size, out var type, out var headerLength)) return null;
            if (type == "iref")
            {
                // FullBox: version (0 → 16-bit item ids, 1 → 32-bit), flags; then SingleItemTypeReference boxes.
                var refs = children[headerLength..(int)size];
                if (refs.Length < 4) return null;
                refs = refs[4..];
                while (refs.Length >= 8)
                {
                    if (!TryBox(refs, out var refSize, out var refType, out _)) return null;
                    if (refType == "thmb") return true;
                    refs = refs[(int)refSize..];
                }

                return false;
            }

            children = children[(int)size..];
        }

        return false; // no 'iref' at all: nothing references a thumbnail
    }

    /// <summary>
    /// 'pitm' names the main item; 'iprp' holds the list of properties ('ipco') and which ones each item has ('ipma').
    /// Reading the item's own property matters: a file can also describe a depth or gain map, with another colour space.
    /// </summary>
    internal static ColorProfile? MetaColorProfile(ReadOnlySpan<byte> meta)
    {
        if (meta.Length < 4 || !TryFind(meta[4..], "pitm", out var pitm) || !TryFind(meta[4..], "iprp", out var iprp)) return null;
        if (!TryFind(iprp, "ipco", out var properties) || !TryFind(iprp, "ipma", out var links)) return null;
        if (pitm.Length < (pitm.Length > 0 && pitm[0] > 0 ? 8 : 6) || links.Length < 8) return null;
        var main = pitm[0] == 0 ? BinaryPrimitives.ReadUInt16BigEndian(pitm[4..]) : BinaryPrimitives.ReadUInt32BigEndian(pitm[4..]);

        var (wideIds, wideLinks) = (links[0] > 0, (links[3] & 1) != 0);
        var items = BinaryPrimitives.ReadUInt32BigEndian(links[4..]);
        links = links[8..];
        for (uint i = 0; i < items; i++)
        {
            var idLength = wideIds ? 4 : 2;
            if (links.Length < idLength + 1) return null;
            var id = wideIds ? BinaryPrimitives.ReadUInt32BigEndian(links) : BinaryPrimitives.ReadUInt16BigEndian(links);
            int count = links[idLength];
            links = links[(idLength + 1)..];
            if (links.Length < count * (wideLinks ? 2 : 1)) return null;
            for (var k = 0; k < count && id == main; k++)
            {
                var index = wideLinks ? BinaryPrimitives.ReadUInt16BigEndian(links[(k * 2)..]) & 0x7FFF : links[k] & 0x7F;
                if (index > 0 && Nth(properties, index, "colr") is { } profile) return profile;
            }

            if (id == main) return null;
            links = links[(count * (wideLinks ? 2 : 1))..];
        }

        return null;

        static ColorProfile? Nth(ReadOnlySpan<byte> boxes, int index, string wanted)
        {
            while (boxes.Length >= 8 && TryBox(boxes, out var size, out var type, out var headerLength))
            {
                if (--index == 0) return type == wanted ? Parse(boxes[headerLength..(int)size]) : null;
                boxes = boxes[(int)size..];
            }

            return null;
        }

        static ColorProfile? Parse(ReadOnlySpan<byte> colr)
        {
            if (colr.Length < 4) return null;
            var kind = System.Text.Encoding.ASCII.GetString(colr[..4]);
            if (kind is "prof" or "rICC") return colr.Length > 128 ? new ColorProfile(colr[4..].ToArray(), DisplayP3: false) : null;
            // nclx: colour primaries 12 are those of Display P3 (SMPTE EG 432-1); 1 are those of sRGB.
            return kind == "nclx" && colr.Length >= 6 && BinaryPrimitives.ReadUInt16BigEndian(colr[4..]) == 12 ? new ColorProfile(null, DisplayP3: true) : null;
        }
    }

    private static bool TryFind(ReadOnlySpan<byte> boxes, string wanted, out ReadOnlySpan<byte> body)
    {
        while (boxes.Length >= 8 && TryBox(boxes, out var size, out var type, out var headerLength))
        {
            if (type == wanted)
            {
                body = boxes[headerLength..(int)size];
                return true;
            }

            boxes = boxes[(int)size..];
        }

        body = default;
        return false;
    }

    private static bool TryReadHeader(Stream stream, Span<byte> buffer, out long size, out string type, out int headerLength)
    {
        size = 0;
        type = string.Empty;
        headerLength = 8;
        if (stream.ReadAtLeast(buffer[..8], 8, throwOnEndOfStream: false) != 8) return false;
        size = BinaryPrimitives.ReadUInt32BigEndian(buffer);
        type = System.Text.Encoding.ASCII.GetString(buffer[4..8]);
        if (size == 1)
        {
            if (stream.ReadAtLeast(buffer[8..16], 8, throwOnEndOfStream: false) != 8) return false;
            size = (long)BinaryPrimitives.ReadUInt64BigEndian(buffer[8..16]);
            headerLength = 16;
        }

        return size >= headerLength || size == 0;
    }

    private static bool TryBox(ReadOnlySpan<byte> data, out long size, out string type, out int headerLength)
    {
        size = BinaryPrimitives.ReadUInt32BigEndian(data);
        type = System.Text.Encoding.ASCII.GetString(data[4..8]);
        headerLength = 8;
        if (size == 1)
        {
            if (data.Length < 16) return false;
            size = (long)BinaryPrimitives.ReadUInt64BigEndian(data[8..16]);
            headerLength = 16;
        }
        else if (size == 0)
        {
            size = data.Length; // extends to the end of the parent
        }

        return size >= headerLength && size <= data.Length;
    }
}
