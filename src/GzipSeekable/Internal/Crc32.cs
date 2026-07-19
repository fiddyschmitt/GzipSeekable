namespace GzipSeekable.Internal;

/// <summary>Standard IEEE (zlib/gzip) CRC-32, slicing-by-8: the per-member gzip CRC folds every
/// decoded byte, so on multi-TB images the table-per-byte form was a build bottleneck.</summary>
internal static class Crc32
{
    // Tables[0] is the classic byte table; Tables[1..7] extend it so eight bytes fold per step.
    private static readonly uint[][] Tables = BuildTables();

    private static uint[][] BuildTables()
    {
        var tables = new uint[8][];
        for (var t = 0; t < 8; t++)
        {
            tables[t] = new uint[256];
        }
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }
            tables[0][n] = c;
        }
        for (var n = 0; n < 256; n++)
        {
            var c = tables[0][n];
            for (var t = 1; t < 8; t++)
            {
                c = tables[0][c & 0xFF] ^ (c >> 8);
                tables[t][n] = c;
            }
        }
        return tables;
    }

    public static uint Compute(byte[] buffer, int offset, int count) =>
        Finish(Update(Begin(), buffer, offset, count));

    // ---- incremental form, used for the per-member gzip CRC that accumulates across buffer
    // chunks (and survives interrupted-build resume via GzipIndexPoint.MemberCrc32SoFar, which
    // stores the RAW state below - not the finalised value).

    /// <summary>Initial raw state for an incremental CRC.</summary>
    public static uint Begin() => 0xFFFFFFFFu;

    /// <summary>Folds <paramref name="count"/> bytes into a raw state (slicing-by-8).</summary>
    public static uint Update(uint state, byte[] buffer, int offset, int count)
    {
        var t0 = Tables[0];
        var t1 = Tables[1];
        var t2 = Tables[2];
        var t3 = Tables[3];
        var t4 = Tables[4];
        var t5 = Tables[5];
        var t6 = Tables[6];
        var t7 = Tables[7];
        var i = offset;
        var end = offset + count;
        while (end - i >= 8)
        {
            var lo = state
                ^ (uint)(buffer[i] | (buffer[i + 1] << 8) | (buffer[i + 2] << 16) | (buffer[i + 3] << 24));
            var hi = (uint)(
                buffer[i + 4] | (buffer[i + 5] << 8) | (buffer[i + 6] << 16) | (buffer[i + 7] << 24)
            );
            state =
                t7[lo & 0xFF]
                ^ t6[(lo >> 8) & 0xFF]
                ^ t5[(lo >> 16) & 0xFF]
                ^ t4[lo >> 24]
                ^ t3[hi & 0xFF]
                ^ t2[(hi >> 8) & 0xFF]
                ^ t1[(hi >> 16) & 0xFF]
                ^ t0[hi >> 24];
            i += 8;
        }
        while (i < end)
        {
            state = t0[(state ^ buffer[i++]) & 0xFF] ^ (state >> 8);
        }
        return state;
    }

    /// <summary>Folds a single byte into a raw state.</summary>
    public static uint UpdateByte(uint state, byte value) =>
        Tables[0][(state ^ value) & 0xFF] ^ (state >> 8);

    /// <summary>Finalises a raw state into the standard CRC-32 value.</summary>
    public static uint Finish(uint state) => state ^ 0xFFFFFFFFu;
}
