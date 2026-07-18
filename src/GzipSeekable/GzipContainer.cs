using System.IO;
using GzipSeekable.Internal;

namespace GzipSeekable;

/// <summary>What follows a gzip member's trailer.</summary>
internal enum TrailerFollow
{
    /// <summary>Another gzip member header starts here.</summary>
    NextMember,

    /// <summary>Only zero bytes remain (block-device padding after a gzip image; tolerated).</summary>
    ZeroPadding,

    /// <summary>Nothing remains.</summary>
    EndOfStream,

    /// <summary>Non-gzip, non-zero bytes remain.</summary>
    Garbage,
}

/// <summary>A parsed gzip member header.</summary>
internal readonly struct GzipMemberHeader
{
    /// <summary>Absolute offset of the member's first DEFLATE byte (just past the header).</summary>
    public readonly long DeflateStart;

    public GzipMemberHeader(long deflateStart)
    {
        DeflateStart = deflateStart;
    }
}

/// <summary>
/// Byte-precise RFC 1952 gzip container parsing: member headers (all optional fields, FHCRC
/// verified), trailers, and classification of what follows a trailer. The DEFLATE payload itself
/// is decoded by the vendored inflater.
/// </summary>
internal static class GzipContainer
{
    private const byte Id1 = 0x1F;
    private const byte Id2 = 0x8B;
    private const int FlagHcrc = 2;
    private const int FlagExtra = 4;
    private const int FlagName = 8;
    private const int FlagComment = 16;
    private const int FlagReserved = 0xE0;

    /// <summary>Cap on FNAME/FCOMMENT/FEXTRA so a corrupt stream fails fast instead of scanning
    /// gigabytes for a zero terminator.</summary>
    private const int MaxVariableFieldBytes = 64 * 1024;

    /// <summary>
    /// Parses a member header starting at <paramref name="stream"/>.Position, leaving the position
    /// at the member's first DEFLATE byte. Throws <see cref="GzipFormatException"/> on violations.
    /// </summary>
    public static GzipMemberHeader ParseHeader(Stream stream)
    {
        var headerStart = stream.Position;
        var crc = Crc32.Begin();

        int Next(string what)
        {
            var b = stream.ReadByte();
            if (b < 0)
            {
                throw new GzipFormatException(
                    $"gzip header truncated ({what}) at offset {stream.Position:N0}."
                );
            }
            crc = Crc32.UpdateByte(crc, (byte)b);
            return b;
        }

        if (Next("ID1") != Id1 || Next("ID2") != Id2)
        {
            throw new GzipFormatException($"Not a gzip member at offset {headerStart:N0} (bad magic).");
        }
        var cm = Next("CM");
        if (cm != 8)
        {
            throw new GzipFormatException(
                $"gzip member at offset {headerStart:N0} uses unsupported compression method {cm} (expected 8 = deflate)."
            );
        }
        var flg = Next("FLG");
        if ((flg & FlagReserved) != 0)
        {
            throw new GzipFormatException(
                $"gzip member at offset {headerStart:N0} has reserved FLG bits set (0x{flg:X2})."
            );
        }
        for (var i = 0; i < 6; i++) // MTIME(4) + XFL + OS
        {
            Next("MTIME/XFL/OS");
        }

        if ((flg & FlagExtra) != 0)
        {
            var xlen = Next("XLEN") | (Next("XLEN") << 8);
            if (xlen > MaxVariableFieldBytes)
            {
                throw new GzipFormatException($"gzip FEXTRA field is implausibly large ({xlen} bytes).");
            }
            for (var i = 0; i < xlen; i++)
            {
                Next("FEXTRA");
            }
        }
        if ((flg & FlagName) != 0)
        {
            SkipZeroTerminated("FNAME");
        }
        if ((flg & FlagComment) != 0)
        {
            SkipZeroTerminated("FCOMMENT");
        }

        void SkipZeroTerminated(string what)
        {
            for (var i = 0; ; i++)
            {
                if (i > MaxVariableFieldBytes)
                {
                    throw new GzipFormatException($"gzip {what} field is unterminated after {MaxVariableFieldBytes} bytes.");
                }
                if (Next(what) == 0)
                {
                    return;
                }
            }
        }

        if ((flg & FlagHcrc) != 0)
        {
            var expected = (int)(Crc32.Finish(crc) & 0xFFFF);
            var b0 = stream.ReadByte();
            var b1 = stream.ReadByte();
            if (b0 < 0 || b1 < 0)
            {
                throw new GzipFormatException($"gzip header truncated (FHCRC) at offset {stream.Position:N0}.");
            }
            var stored = b0 | (b1 << 8);
            if (stored != expected)
            {
                throw new GzipFormatException(
                    $"gzip header CRC mismatch for member at offset {headerStart:N0}: stored 0x{stored:X4}, computed 0x{expected:X4}."
                );
            }
        }

        return new GzipMemberHeader(stream.Position);
    }

    /// <summary>Reads a member trailer (CRC32 + ISIZE, both little-endian) at the current position.</summary>
    public static (uint Crc32, uint ISize) ReadTrailer(Stream stream)
    {
        var bytes = new byte[8];
        var offset = 0;
        while (offset < 8)
        {
            var read = stream.Read(bytes, offset, 8 - offset);
            if (read <= 0)
            {
                throw new GzipFormatException($"gzip trailer truncated at offset {stream.Position:N0}.");
            }
            offset += read;
        }
        var crc = (uint)(bytes[0] | (bytes[1] << 8) | (bytes[2] << 16) | (bytes[3] << 24));
        var isize = (uint)(bytes[4] | (bytes[5] << 8) | (bytes[6] << 16) | (bytes[7] << 24));
        return (crc, isize);
    }

    /// <summary>
    /// Classifies what follows at the current position. For <see cref="TrailerFollow.NextMember"/>
    /// the position is restored to the member's first byte; for the other outcomes the position is
    /// unspecified.
    /// </summary>
    public static TrailerFollow ClassifyNext(Stream stream)
    {
        var start = stream.Position;
        var first = stream.ReadByte();
        if (first < 0)
        {
            return TrailerFollow.EndOfStream;
        }
        if (first == Id1)
        {
            var second = stream.ReadByte();
            if (second == Id2)
            {
                stream.Position = start;
                return TrailerFollow.NextMember;
            }
            return TrailerFollow.Garbage;
        }
        if (first != 0)
        {
            return TrailerFollow.Garbage;
        }

        // all-zero run to EOF = padding (e.g. a gzip image dd'd onto a block device); anything
        // non-zero after it is garbage
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0)
            {
                return TrailerFollow.ZeroPadding;
            }
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] != 0)
                {
                    return TrailerFollow.Garbage;
                }
            }
        }
    }
}
