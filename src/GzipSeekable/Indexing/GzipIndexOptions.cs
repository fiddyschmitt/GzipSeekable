using Microsoft.Extensions.Logging;

namespace GzipSeekable;

/// <summary>Options for building a <see cref="GzipIndex"/>.</summary>
public sealed class GzipIndexOptions
{
    /// <summary>
    /// Target decompressed bytes per resume point. Each mid-member point stores a snapshot of the
    /// 32 KiB deflate window (typically 8-16 KiB compressed), so points are cheap and dense spans
    /// are affordable: a cold read decodes on average half a span from the nearest point (managed
    /// DEFLATE decodes at roughly 50 MB/s, so the 4 MiB default costs ~40 ms average, ~80 ms worst
    /// case). Default 4 MiB.
    /// </summary>
    public long TargetSpanBytes { get; set; } = 4L * 1024 * 1024;

    /// <summary>Deflate level used to compress window snapshots inside the index file.</summary>
    public System.IO.Compression.CompressionLevel WindowCompressionLevel { get; set; } =
        System.IO.Compression.CompressionLevel.Optimal;

    /// <summary>
    /// How many resume-point spans to byte-verify against a shadow decoder during the build.
    /// A gzip checkpoint captures the resume state EXACTLY (the 32 KiB window plus the bit offset
    /// fully determine continuation - Huffman tables are per-block and points sit on block
    /// boundaries), and every point uses the identical code path, so verifying the first few
    /// confirms the fork is correct for this stream while the rest are correct by construction.
    /// Verifying all of them would double the build's decode work for no extra safety. Set very
    /// large to verify every span. Default 3.
    /// </summary>
    public int VerifiedSampleSpans { get; set; } = 3;

    /// <summary>
    /// Minimum length of a single-repeated-byte run (zeros in disk images, 0xFF in flash dumps) to
    /// record as a <see cref="GzipFillSpan"/>, letting reads inside it skip decompression entirely.
    /// Clamped to at least 4x the build's decode-output buffer (256 KiB) so the trailing-run scan
    /// cannot miss a qualifying run; set to <see cref="long.MaxValue"/> to disable. Default 1 MiB.
    /// </summary>
    public long FillSpanThreshold { get; set; } = 1024 * 1024;

    /// <summary>
    /// Verify each gzip member's CRC32 and length (ISIZE) against its trailer during the build.
    /// The build decodes every byte anyway, so this converts silent input corruption into a loud
    /// early failure instead of a poisoned index. Default true.
    /// </summary>
    public bool VerifyMemberCrc { get; set; } = true;

    /// <summary>Optional diagnostics logger.</summary>
    public ILogger? Logger { get; set; }
}

/// <summary>The phase an index build is in.</summary>
public enum GzipIndexPhase
{
    /// <summary>The single sequential decode of the stream, verifying resume points inline.</summary>
    Scanning,
}

/// <summary>A progress report from a <see cref="GzipIndex"/> build.</summary>
public readonly struct GzipIndexProgress
{
    /// <summary>The current build phase.</summary>
    public GzipIndexPhase Phase { get; }

    /// <summary>Compressed bytes consumed so far.</summary>
    public long CompressedBytesProcessed { get; }

    /// <summary>Total compressed bytes.</summary>
    public long CompressedTotalBytes { get; }

    /// <summary>Decompressed bytes produced so far.</summary>
    public long UncompressedBytesProduced { get; }

    /// <summary>Verified resume points planted so far.</summary>
    public int PointCount { get; }

    /// <summary>Overall progress in [0, 1].</summary>
    public double Fraction { get; }

    internal GzipIndexProgress(
        GzipIndexPhase phase,
        long compressedBytesProcessed,
        long compressedTotalBytes,
        long uncompressedBytesProduced,
        int pointCount,
        double fraction
    )
    {
        Phase = phase;
        CompressedBytesProcessed = compressedBytesProcessed;
        CompressedTotalBytes = compressedTotalBytes;
        UncompressedBytesProduced = uncompressedBytesProduced;
        PointCount = pointCount;
        Fraction = fraction;
    }
}
