namespace GzipSeekable;

/// <summary>
/// One resume point in a gzip stream. A point sits on a deflate block boundary and carries
/// everything needed to resume decoding there (zran semantics): the last 32 KiB of decompressed
/// history (stored DEFLATE-compressed in the index and loaded lazily, per read that resumes here)
/// and the sub-byte bit offset of the next block's first bit. The one exception is a member start,
/// which is a stateless resume (the deflate window resets at a gzip member boundary), so it needs
/// no window.
/// </summary>
public sealed class GzipIndexPoint
{
    /// <summary>Where this point's span starts in the decompressed output (absolute).</summary>
    public long UncompressedOffset { get; }

    /// <summary>
    /// Absolute compressed offset where decoding resumes: the first whole byte of the resumed
    /// stream. When <see cref="Bits"/> is non-zero, the top <see cref="Bits"/> bits of the byte at
    /// <c>CompressedOffset - 1</c> also belong to the resumed stream (zran convention). For a
    /// member start this is the member's first deflate byte (past the gzip header).
    /// </summary>
    public long CompressedOffset { get; }

    /// <summary>Number of bits (0-7) of the byte before <see cref="CompressedOffset"/> that belong
    /// to the resumed stream. Always 0 for member starts and boundaries after stored blocks.</summary>
    public int Bits { get; }

    /// <summary>True when this point is a gzip member start: a stateless, always-sound resume that
    /// needs no window snapshot (the deflate window resets at a member boundary).</summary>
    public bool IsMemberStart { get; }

    /// <summary>Whether <see cref="MemberCrc32SoFar"/> was recorded (built points: yes).</summary>
    internal bool HasMemberCrc { get; set; }

    /// <summary>Running CRC32 of the current member's decompressed output up to
    /// <see cref="UncompressedOffset"/> - lets an interrupted build resume with member CRC
    /// verification intact.</summary>
    internal uint MemberCrc32SoFar { get; set; }

    // ---- lazy window: the raw history snapshot is stored DEFLATE-compressed either in the
    // index file (WindowPositionInFile) or in memory (in-memory builds). It is inflated only when
    // a read actually resumes at this point, never on index load.

    /// <summary>Inflated (raw) window length in bytes; 0 = no window (member starts).</summary>
    internal int WindowRawLength { get; set; }

    /// <summary>Length of the deflated window blob; 0 = no window.</summary>
    internal int WindowDeflatedLength { get; set; }

    /// <summary>Offset of the deflated window blob within the index file, or -1 when in memory.</summary>
    internal long WindowPositionInFile { get; set; } = -1;

    /// <summary>The deflated window blob for in-memory builds (null once persisted).</summary>
    internal byte[]? WindowDeflatedInMemory { get; set; }

    internal GzipIndexPoint(long uncompressedOffset, long compressedOffset, int bits, bool isMemberStart)
    {
        UncompressedOffset = uncompressedOffset;
        CompressedOffset = compressedOffset;
        Bits = bits;
        IsMemberStart = isMemberStart;
    }

    internal static GzipIndexPoint MemberStart(long uncompressedOffset, long compressedOffset) =>
        new(uncompressedOffset, compressedOffset, bits: 0, isMemberStart: true);

    internal static GzipIndexPoint MidMember(long uncompressedOffset, long compressedOffset, int bits) =>
        new(uncompressedOffset, compressedOffset, bits, isMemberStart: false);

    /// <inheritdoc/>
    public override string ToString() =>
        $"Uncompressed {UncompressedOffset:N0} == compressed {CompressedOffset:N0}"
        + (Bits > 0 ? $" -{Bits}b" : "")
        + (IsMemberStart ? " (member start)" : "");
}
