using System.Collections.Generic;

namespace GzipSeekable.Internal;

/// <summary>One span of the uncompressed-to-point table behind an indexed stream.</summary>
internal sealed class Mapping
{
    public long UncompressedStartByte;
    public long UncompressedEndByte;
    public int Tag; // index into the point table
}

internal static class BlockMap
{
    /// <summary>Binary search for the span whose uncompressed range contains <paramref name="position"/>.</summary>
    public static Mapping? Find(List<Mapping> spans, long position)
    {
        var lo = 0;
        var hi = spans.Count - 1;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            var mapping = spans[mid];
            if (position < mapping.UncompressedStartByte)
            {
                hi = mid - 1;
            }
            else if (position >= mapping.UncompressedEndByte)
            {
                lo = mid + 1;
            }
            else
            {
                return mapping;
            }
        }
        return null;
    }
}
