using System.Collections.Generic;

namespace GzipSeekable.Internal;

internal static class FillSpanMap
{
    /// <summary>Binary search for the fill span containing <paramref name="position"/>, or -1.</summary>
    public static int Find(IReadOnlyList<GzipFillSpan> fills, long position)
    {
        var lo = 0;
        var hi = fills.Count - 1;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            var fill = fills[mid];
            if (position < fill.UncompressedOffset)
            {
                hi = mid - 1;
            }
            else if (position >= fill.UncompressedOffset + fill.Length)
            {
                lo = mid + 1;
            }
            else
            {
                return mid;
            }
        }
        return -1;
    }

    /// <summary>The start of the first fill span beginning after <paramref name="position"/>,
    /// or <see cref="long.MaxValue"/> when there is none.</summary>
    public static long NextStart(IReadOnlyList<GzipFillSpan> fills, long position)
    {
        var lo = 0;
        var hi = fills.Count - 1;
        var result = long.MaxValue;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (fills[mid].UncompressedOffset > position)
            {
                result = fills[mid].UncompressedOffset;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }
        return result;
    }
}
