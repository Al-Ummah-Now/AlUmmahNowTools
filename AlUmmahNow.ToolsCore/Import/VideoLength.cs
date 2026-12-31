using System.Buffers.Binary;

namespace AlUmmahNow.ToolsCore.Import;

/// <summary>How long a video is, from the few bytes in its file that say so: MP4 and MOV, Matroska and WebM.</summary>
internal static class VideoLength
{
    /// <summary>In seconds; null: the file does not say, or it is another kind.</summary>
    public static async Task<double?> ReadAsync(Stream stream, long size, CancellationToken ct)
    {
        try
        {
            var head = await BytesAsync(stream, 0, 8, ct).ConfigureAwait(false);
            if (head is [0x1A, 0x45, 0xDF, 0xA3, ..]) return await MatroskaAsync(stream, size, ct).ConfigureAwait(false);
            return await BoxAsync(stream, 0, size, "moov", ct).ConfigureAwait(false) is var (from, to)
                && await BoxAsync(stream, from, to, "mvhd", ct).ConfigureAwait(false) is var (at, _) ? Known(await MovieAsync(stream, at, ct).ConfigureAwait(false)) : null;
        }
        catch (EndOfStreamException) { return null; }
    }

    private static double? Known(double seconds) => double.IsFinite(seconds) && seconds > 0 ? seconds : null;

    private static async Task<byte[]> BytesAsync(Stream stream, long at, int count, CancellationToken ct)
    {
        var bytes = new byte[count];
        stream.Position = at;
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return bytes;
    }

    // ---------------------------------------------------------------- MP4

    private const int BoxesMost = 10_000;

    /// <summary>Where the content of the first box of this kind is, between two places.</summary>
    private static async Task<(long From, long To)?> BoxAsync(Stream stream, long from, long to, string kind, CancellationToken ct)
    {
        for (var boxes = 0; from + 8 <= to && boxes < BoxesMost; boxes++)
        {
            var head = await BytesAsync(stream, from, 8, ct).ConfigureAwait(false);
            long length = BinaryPrimitives.ReadUInt32BigEndian(head);
            var skip = 8;
            if (length == 1)
            {
                if (from + 16 > to) return null;
                (length, skip) = (BinaryPrimitives.ReadInt64BigEndian(await BytesAsync(stream, from + 8, 8, ct).ConfigureAwait(false)), 16);
            }
            else if (length == 0) length = to - from;
            if (length < skip || length > to - from) return null;
            if (System.Text.Encoding.Latin1.GetString(head, 4, 4) == kind) return (from + skip, from + length);
            from += length;
        }
        return null;
    }

    private static async Task<double> MovieAsync(Stream stream, long at, CancellationToken ct)
    {
        var wide = (await BytesAsync(stream, at, 4, ct).ConfigureAwait(false))[0] == 1;
        var body = await BytesAsync(stream, at + (wide ? 20 : 12), wide ? 12 : 8, ct).ConfigureAwait(false);
        double units = wide ? BinaryPrimitives.ReadUInt64BigEndian(body.AsSpan(4)) : BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(4));
        // All ones: not known
        return units >= (wide ? ulong.MaxValue : uint.MaxValue) ? double.NaN : units / BinaryPrimitives.ReadUInt32BigEndian(body);
    }

    // ---------------------------------------------------------------- Matroska

    private const uint Segment = 0x18538067, Info = 0x1549A966, Scale = 0x2AD7B1, Duration = 0x4489;

    private static async Task<double?> MatroskaAsync(Stream stream, long size, CancellationToken ct)
    {
        if (await ElementAsync(stream, 0, size, Segment, ct).ConfigureAwait(false) is not var (from, to)
            || await ElementAsync(stream, from, to, Info, ct).ConfigureAwait(false) is not var (info, end)
            || await ElementAsync(stream, info, end, Duration, ct).ConfigureAwait(false) is not var (at, stop)) return null;
        double scale = 1_000_000;
        if (await ElementAsync(stream, info, end, Scale, ct).ConfigureAwait(false) is var (s, e) && e - s is > 0 and <= 8)
            scale = (await BytesAsync(stream, s, (int)(e - s), ct).ConfigureAwait(false)).Aggregate(0UL, (value, b) => value << 8 | b);
        var length = (int)Math.Min(stop - at, 9);
        if (length is not (4 or 8)) return null;
        var bytes = await BytesAsync(stream, at, length, ct).ConfigureAwait(false);
        return Known((length == 4 ? BinaryPrimitives.ReadSingleBigEndian(bytes) : BinaryPrimitives.ReadDoubleBigEndian(bytes)) * scale / 1e9);
    }

    private static async Task<(long From, long To)?> ElementAsync(Stream stream, long from, long to, uint kind, CancellationToken ct)
    {
        for (var elements = 0; from + 2 <= to && elements < BoxesMost; elements++)
        {
            var head = await BytesAsync(stream, from, (int)Math.Min(12, to - from), ct).ConfigureAwait(false);
            var idLength = System.Numerics.BitOperations.LeadingZeroCount((uint)head[0]) - 24 + 1;
            if (idLength > 4 || idLength >= head.Length) return null;
            uint id = 0;
            for (var i = 0; i < idLength; i++) id = id << 8 | head[i];
            var sizeLength = System.Numerics.BitOperations.LeadingZeroCount((uint)head[idLength]) - 24 + 1;
            if (sizeLength > 8 || idLength + sizeLength > head.Length) return null;
            long length = head[idLength] & (0xFF >> sizeLength);
            var open = length == 0xFF >> sizeLength;
            for (var i = 1; i < sizeLength; i++)
            {
                length = length << 8 | head[idLength + i];
                open &= head[idLength + i] == 0xFF;
            }
            var content = from + idLength + sizeLength;
            // A live recording does not say where it ends
            var end = open || length > to - content ? to : content + length;
            if (id == kind) return (content, end);
            from = end;
        }
        return null;
    }
}
