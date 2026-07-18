namespace GzipSeekable.Internal;

/// <summary>Standard IEEE (zlib) CRC-32, as used by xz framing checks and index fingerprints.</summary>
internal static class Crc32
{
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }
            table[n] = c;
        }
        return table;
    }

    public static uint Compute(byte[] buffer, int offset, int count)
    {
        var crc = 0xFFFFFFFFu;
        for (var i = 0; i < count; i++)
        {
            crc = Table[(crc ^ buffer[offset + i]) & 0xFF] ^ (crc >> 8);
        }
        return crc ^ 0xFFFFFFFFu;
    }

    // ---- incremental form, used for the per-member gzip CRC that accumulates across buffer
    // chunks (and survives interrupted-build resume via GzipIndexPoint.MemberCrc32SoFar, which
    // stores the RAW state below - not the finalised value).

    /// <summary>Initial raw state for an incremental CRC.</summary>
    public static uint Begin() => 0xFFFFFFFFu;

    /// <summary>Folds <paramref name="count"/> bytes into a raw state.</summary>
    public static uint Update(uint state, byte[] buffer, int offset, int count)
    {
        for (var i = 0; i < count; i++)
        {
            state = Table[(state ^ buffer[offset + i]) & 0xFF] ^ (state >> 8);
        }
        return state;
    }

    /// <summary>Folds a single byte into a raw state.</summary>
    public static uint UpdateByte(uint state, byte value) =>
        Table[(state ^ value) & 0xFF] ^ (state >> 8);

    /// <summary>Finalises a raw state into the standard CRC-32 value.</summary>
    public static uint Finish(uint state) => state ^ 0xFFFFFFFFu;
}
