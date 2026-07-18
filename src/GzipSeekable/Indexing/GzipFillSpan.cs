namespace GzipSeekable;

/// <summary>
/// A long single-byte run of the decompressed stream (zeros in disk images, 0xFF in flash dumps),
/// recorded during the index build. Reads inside a fill span are served by filling the buffer
/// directly - no window load, no decoding, no compressed I/O. The spans are sorted and
/// non-overlapping; they also serve as sparse-extent metadata for consumers.
/// </summary>
public sealed class GzipFillSpan
{
    /// <summary>Where the run starts in the decompressed output.</summary>
    public long UncompressedOffset { get; }

    /// <summary>Length of the run in bytes.</summary>
    public long Length { get; }

    /// <summary>The byte the run consists of.</summary>
    public byte FillByte { get; }

    internal GzipFillSpan(long uncompressedOffset, long length, byte fillByte)
    {
        UncompressedOffset = uncompressedOffset;
        Length = length;
        FillByte = fillByte;
    }

    /// <inheritdoc/>
    public override string ToString() =>
        $"0x{FillByte:X2} x {Length:N0} at {UncompressedOffset:N0}";
}
