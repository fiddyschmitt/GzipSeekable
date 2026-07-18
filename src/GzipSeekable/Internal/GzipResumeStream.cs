using System;
using System.IO;
using GzipSeekable.Vendored.SharpZipLib.Zip.Compression;

namespace GzipSeekable.Internal;

/// <summary>
/// A forward-only decode of a gzip stream resumed at a zran access point: primes a fresh raw
/// inflater with the point's ≤32 KiB window and split bits, then pumps. When a member's DEFLATE
/// stream finishes mid-read, continues natively into the next member (skip trailer, parse header,
/// fresh inflater) - member boundaries need no special handling by callers. This is the one resume
/// primitive shared by serving (<see cref="GzipIndexedStream"/>) and build-time shadow
/// verification. The startup prologue (position at CompressedOffset - 1, prime the top Bits bits)
/// is the proven zran convention.
/// </summary>
internal sealed class GzipResumeStream : Stream
{
    private readonly Stream _source;
    private readonly byte[] _inputBuffer = new byte[128 * 1024];
    private Inflater _inflater;
    private long _fedEndAbs;
    private bool _ended;

    public GzipResumeStream(Stream source, long compressedOffset, int bits, byte[] window)
    {
        _source = source;
        _inflater = new Inflater(noHeader: true);
        if (bits > 0)
        {
            _source.Position = compressedOffset - 1;
            var priming = _source.ReadByte();
            if (priming < 0)
            {
                throw new GzipFormatException(
                    $"gzip resume: could not read the split byte at offset {compressedOffset - 1:N0}."
                );
            }
            _inflater.PrimeForResume(window, bits, priming >> (8 - bits));
        }
        else if (window.Length > 0)
        {
            _inflater.PrimeForResume(window, 0, 0);
        }
        _fedEndAbs = compressedOffset;
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_ended || count == 0)
        {
            return 0;
        }
        while (true)
        {
            var produced = _inflater.Inflate(buffer, offset, count);
            if (produced > 0)
            {
                return produced;
            }
            if (_inflater.IsFinished)
            {
                if (!AdvanceToNextMember())
                {
                    _ended = true;
                    return 0;
                }
                continue;
            }
            if (_inflater.IsNeedingInput)
            {
                _source.Position = _fedEndAbs;
                var got = _source.Read(_inputBuffer, 0, _inputBuffer.Length);
                if (got <= 0)
                {
                    // truncated compressed data: end here rather than spin
                    _ended = true;
                    return 0;
                }
                _inflater.SetInput(_inputBuffer, 0, got);
                _fedEndAbs += got;
                continue;
            }
            _ended = true;
            return 0;
        }
    }

    /// <summary>The member's DEFLATE stream just finished: skip its trailer and, if another member
    /// follows, restart decoding there. Trailer values are not re-verified here - the index build
    /// already verified them.</summary>
    private bool AdvanceToNextMember()
    {
        var bitPosEnd = _fedEndAbs * 8 - _inflater.UnconsumedInputBits;
        var trailerOffset = (bitPosEnd + 7) >> 3;
        _source.Position = trailerOffset + 8; // skip CRC32 + ISIZE
        if (GzipContainer.ClassifyNext(_source) != TrailerFollow.NextMember)
        {
            return false;
        }
        var header = GzipContainer.ParseHeader(_source);
        _inflater = new Inflater(noHeader: true);
        _fedEndAbs = header.DeflateStart;
        return true;
    }

    /// <inheritdoc/>
    public override bool CanRead => true;

    /// <inheritdoc/>
    public override bool CanSeek => false;

    /// <inheritdoc/>
    public override bool CanWrite => false;

    /// <inheritdoc/>
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc/>
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc/>
    public override void Flush() { }

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();
}
