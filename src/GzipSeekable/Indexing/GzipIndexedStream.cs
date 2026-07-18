using System;
using System.Collections.Generic;
using System.IO;
using GzipSeekable.Internal;

namespace GzipSeekable;

/// <summary>A recommended contiguous read range: the span that a seek to a given offset lands in.</summary>
public readonly struct GzipSpanRecommendation
{
    /// <summary>First uncompressed offset of the span (the containing point's offset).</summary>
    public long Start { get; }

    /// <summary>One past the last uncompressed offset of the span (the next point, or end of stream).</summary>
    public long End { get; }

    internal GzipSpanRecommendation(long start, long end)
    {
        Start = start;
        End = end;
    }
}

/// <summary>
/// Random-access, seekable, read-only view over a gzip stream, backed by a
/// <see cref="GzipIndex"/> of verified resume points. A read within a span resumes decoding at the
/// span's point and decodes forward, so seek cost is bounded by the index's span size. One instance
/// is not thread-safe; use <see cref="CreateView"/> for cheap independent cursors over the same
/// source.
/// </summary>
public sealed class GzipIndexedStream : Stream
{
    private readonly Stream _compressed;
    private readonly object _gate;
    private readonly bool _ownsSource;
    private readonly List<Mapping> _mappings;
    private readonly IReadOnlyList<GzipFillSpan> _fillSpans;
    private long _position;
    private byte[]? _skipScratch;

    /// <summary>The index this stream seeks with.</summary>
    public GzipIndex Index { get; }

    /// <summary>Wraps <paramref name="compressed"/> (which must be seekable) using
    /// <paramref name="index"/> to serve random-access reads.</summary>
    public GzipIndexedStream(Stream compressed, GzipIndex index, bool leaveOpen = false)
        : this(compressed, index, ownsSource: !leaveOpen, gate: new object()) { }

    private GzipIndexedStream(Stream compressed, GzipIndex index, bool ownsSource, object gate)
    {
        _compressed = compressed ?? throw new ArgumentNullException(nameof(compressed));
        Index = index ?? throw new ArgumentNullException(nameof(index));
        if (!compressed.CanSeek)
        {
            throw new ArgumentException("The compressed stream must be seekable.", nameof(compressed));
        }
        _ownsSource = ownsSource;
        _gate = gate;
        _fillSpans = index.FillSpans;

        _mappings = new List<Mapping>(index.Points.Count);
        for (var i = 0; i < index.Points.Count; i++)
        {
            var point = index.Points[i];
            var next = i + 1 < index.Points.Count ? index.Points[i + 1] : null;
            _mappings.Add(
                new Mapping
                {
                    UncompressedStartByte = point.UncompressedOffset,
                    UncompressedEndByte = next?.UncompressedOffset ?? index.UncompressedLength,
                    Tag = i,
                }
            );
        }
    }

    /// <summary>An independent cursor over the same source: its own position, sharing the underlying
    /// stream (via a lock) and the index. Views may be read concurrently. Disposing a view never
    /// closes the shared source.</summary>
    public GzipIndexedStream CreateView() => new(_compressed, Index, ownsSource: false, _gate);

    /// <summary>The span a seek to <paramref name="startOffset"/> lands in: reading forward to
    /// <see cref="GzipSpanRecommendation.End"/> costs only one resume.</summary>
    public GzipSpanRecommendation GetRecommendation(long startOffset)
    {
        var mapping = BlockMap.Find(_mappings, startOffset);
        if (mapping == null)
        {
            return new GzipSpanRecommendation(startOffset, startOffset);
        }
        return new GzipSpanRecommendation(mapping.UncompressedStartByte, mapping.UncompressedEndByte);
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count)
    {
        if (buffer == null)
        {
            throw new ArgumentNullException(nameof(buffer));
        }
        if (count == 0)
        {
            return 0;
        }

        // Fill-span fast path: bytes inside a recorded single-byte run are produced directly -
        // no window load, no decoder, no compressed I/O.
        var fillIndex = FillSpanMap.Find(_fillSpans, _position);
        if (fillIndex >= 0)
        {
            var fill = _fillSpans[fillIndex];
            var bytesLeftInFill = fill.UncompressedOffset + fill.Length - _position;
            var filled = (int)Math.Min(count, Math.Min(bytesLeftInFill, Length - _position));
            if (filled <= 0)
            {
                return 0;
            }
            buffer.AsSpan(offset, filled).Fill(fill.FillByte);
            _position += filled;
            return filled;
        }

        var mapping = BlockMap.Find(_mappings, _position);
        if (mapping == null)
        {
            return 0;
        }

        // Never serve past this span from this point's resume: only output WITHIN the span is
        // guaranteed. A short read makes the caller re-enter and resume at the next point.
        var bytesLeftInSpan = mapping.UncompressedEndByte - _position;
        count = (int)Math.Min(count, bytesLeftInSpan);

        // Stop at the next fill span, so the following read takes the fast path instead of
        // decoding bytes we could produce for free.
        var nextFillStart = FillSpanMap.NextStart(_fillSpans, _position);
        if (nextFillStart < _position + count)
        {
            count = (int)(nextFillStart - _position);
        }

        var point = Index.Points[mapping.Tag];
        var positionInSpan = _position - mapping.UncompressedStartByte;

        var source = new SharedStreamView(_compressed, _gate);
        using var resume = Index.OpenResume(source, point);

        if (positionInSpan > 0)
        {
            _skipScratch ??= new byte[512 * 1024];
            var toSkip = positionInSpan;
            while (toSkip > 0)
            {
                var want = (int)Math.Min(_skipScratch.Length, toSkip);
                var skipped = resume.Read(_skipScratch, 0, want);
                if (skipped <= 0)
                {
                    return 0;
                }
                toSkip -= skipped;
            }
        }

        var total = 0;
        while (total < count)
        {
            var n = resume.Read(buffer, offset + total, count - total);
            if (n == 0)
            {
                break;
            }
            total += n;
        }

        _position += total;
        return total;
    }

    /// <inheritdoc/>
    public override bool CanRead => true;

    /// <inheritdoc/>
    public override bool CanSeek => true;

    /// <inheritdoc/>
    public override bool CanWrite => false;

    /// <inheritdoc/>
    public override long Length => Index.UncompressedLength;

    /// <inheritdoc/>
    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        if (target < 0)
        {
            throw new IOException("Attempted to seek before the beginning of the stream.");
        }
        _position = target;
        return _position;
    }

    /// <inheritdoc/>
    public override void Flush() { }

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing && _ownsSource)
        {
            _compressed.Dispose();
        }
        base.Dispose(disposing);
    }
}
