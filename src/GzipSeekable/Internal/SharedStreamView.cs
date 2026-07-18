using System;
using System.IO;

namespace GzipSeekable.Internal;

/// <summary>
/// A read-only cursor over a shared stream. Each view keeps its own position; the underlying
/// stream's position is only touched inside the shared lock, so any number of views can read the
/// same source concurrently (or interleaved, as the index builder does) without corrupting each
/// other's progress.
/// </summary>
internal sealed class SharedStreamView : Stream
{
    private readonly Stream _source;
    private readonly object _gate;
    private long _position;

    public SharedStreamView(Stream source, object gate)
    {
        _source = source;
        _gate = gate;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        lock (_gate)
        {
            _source.Position = _position;
            var read = _source.Read(buffer, offset, count);
            _position += read;
            return read;
        }
    }

    public override long Length
    {
        get
        {
            lock (_gate)
            {
                return _source.Length;
            }
        }
    }

    public override long Position
    {
        get => _position;
        set => _position = value;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        _position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        return _position;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;

    public override void Flush() { }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();
}
