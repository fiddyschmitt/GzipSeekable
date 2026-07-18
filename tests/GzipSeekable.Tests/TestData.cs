using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using GzipSeekable.Internal;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GzipSeekable.Tests;

/// <summary>Synthetic gzip fixture generation and read helpers shared by the test classes.</summary>
internal static class TestData
{
    /// <summary>Mixed content: pseudorandom regions, compressible regions, and (optionally)
    /// single-byte fill runs both above and below the fill-span threshold.</summary>
    public static byte[] MakeContent(int length, int seed, bool withFillRuns = false)
    {
        var random = new Random(seed);
        var content = new byte[length];
        random.NextBytes(content);
        for (var region = 0; region < length; region += 64 * 1024)
        {
            if ((region / (64 * 1024)) % 2 == 0)
            {
                continue;
            }
            var end = Math.Min(region + 64 * 1024, length);
            for (var i = region; i < end; i++)
            {
                content[i] = (byte)(i % 251);
            }
        }
        if (withFillRuns && length >= 8 * 1024 * 1024)
        {
            // one qualifying zero run, one qualifying 0xFF run, one sub-threshold zero run
            Fill(content, length / 4, 3 * 1024 * 1024, 0x00);
            Fill(content, (int)(length * 0.7), 2 * 1024 * 1024, 0xFF);
            Fill(content, length / 10, 64 * 1024, 0x00);
        }
        return content;
    }

    private static void Fill(byte[] content, int start, int count, byte value)
    {
        var end = Math.Min(start + count, content.Length);
        for (var i = start; i < end; i++)
        {
            content[i] = value;
        }
    }

    /// <summary>One gzip member via the BCL compressor (dynamic-Huffman blocks).</summary>
    public static byte[] MakeGz(byte[] content, CompressionLevel level = CompressionLevel.Optimal)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, level, leaveOpen: true))
        {
            gz.Write(content, 0, content.Length);
        }
        return ms.ToArray();
    }

    /// <summary>Concatenated gzip members, one per content piece (an empty piece makes an empty member).</summary>
    public static byte[] MakeGzMembers(params byte[][] pieces)
    {
        using var ms = new MemoryStream();
        foreach (var piece in pieces)
        {
            var member = MakeGz(piece);
            ms.Write(member, 0, member.Length);
        }
        return ms.ToArray();
    }

    public static byte[] Concat(params byte[][] pieces)
    {
        var total = 0;
        foreach (var piece in pieces)
        {
            total += piece.Length;
        }
        var result = new byte[total];
        var offset = 0;
        foreach (var piece in pieces)
        {
            Array.Copy(piece, 0, result, offset, piece.Length);
            offset += piece.Length;
        }
        return result;
    }

    /// <summary>A hand-written gzip member with the requested optional header fields (FEXTRA,
    /// FNAME, FCOMMENT, FHCRC), a raw-deflate payload, and a correct trailer.</summary>
    public static byte[] MakeGzWithHeaderFields(
        byte[] content,
        bool fextra = false,
        bool fname = false,
        bool fcomment = false,
        bool fhcrc = false,
        bool corruptHeaderCrc = false
    )
    {
        using var ms = new MemoryStream();
        var header = new List<byte> { 0x1F, 0x8B, 8 };
        byte flg = 0;
        if (fhcrc) flg |= 2;
        if (fextra) flg |= 4;
        if (fname) flg |= 8;
        if (fcomment) flg |= 16;
        header.Add(flg);
        header.AddRange(new byte[] { 0, 0, 0, 0 }); // MTIME
        header.Add(0); // XFL
        header.Add(255); // OS = unknown
        if (fextra)
        {
            var payload = new byte[] { 1, 2, 3, 4, 5 };
            header.Add((byte)payload.Length);
            header.Add(0);
            header.AddRange(payload);
        }
        if (fname)
        {
            foreach (var c in "fixture.bin") header.Add((byte)c);
            header.Add(0);
        }
        if (fcomment)
        {
            foreach (var c in "a comment") header.Add((byte)c);
            header.Add(0);
        }
        var headerBytes = header.ToArray();
        ms.Write(headerBytes, 0, headerBytes.Length);
        if (fhcrc)
        {
            var crc16 = (int)(Crc32.Compute(headerBytes, 0, headerBytes.Length) & 0xFFFF);
            if (corruptHeaderCrc)
            {
                crc16 ^= 0x5555;
            }
            ms.WriteByte((byte)(crc16 & 0xFF));
            ms.WriteByte((byte)((crc16 >> 8) & 0xFF));
        }
        using (var deflate = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(content, 0, content.Length);
        }
        var crc = Crc32.Compute(content, 0, content.Length);
        WriteUInt32(ms, crc);
        WriteUInt32(ms, (uint)content.Length);
        return ms.ToArray();
    }

    public static void WriteUInt32(Stream s, uint value)
    {
        s.WriteByte((byte)(value & 0xFF));
        s.WriteByte((byte)((value >> 8) & 0xFF));
        s.WriteByte((byte)((value >> 16) & 0xFF));
        s.WriteByte((byte)((value >> 24) & 0xFF));
    }

    /// <summary>Reads exactly <paramref name="length"/> bytes at <paramref name="offset"/>, looping
    /// over the short reads a span-bounded stream legitimately returns.</summary>
    public static byte[] ReadAt(Stream stream, long offset, int length)
    {
        stream.Position = offset;
        var result = new byte[length];
        var total = 0;
        while (total < length)
        {
            var n = stream.Read(result, total, length - total);
            if (n <= 0)
            {
                break;
            }
            total += n;
        }
        Assert.AreEqual(length, total, $"short read at {offset}");
        return result;
    }

    public static byte[] Slice(byte[] source, long offset, int length)
    {
        var result = new byte[length];
        Array.Copy(source, offset, result, 0, length);
        return result;
    }

    public static void AssertSame(byte[] expected, byte[] actual, string context)
    {
        Assert.AreEqual(expected.Length, actual.Length, $"{context}: length");
        for (var i = 0; i < expected.Length; i++)
        {
            if (expected[i] != actual[i])
            {
                Assert.Fail($"{context}: first difference at index {i} (expected 0x{expected[i]:X2}, got 0x{actual[i]:X2})");
            }
        }
    }

    /// <summary>A seekable wrapper that fails with an IOException after a byte budget - used to
    /// interrupt index builds mid-stream.</summary>
    public sealed class ThrowAfterReadingStream : Stream
    {
        private readonly Stream _inner;
        private long _budget;

        public ThrowAfterReadingStream(Stream inner, long budget)
        {
            _inner = inner;
            _budget = budget;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_budget <= 0)
            {
                throw new IOException("Injected interruption for testing.");
            }
            var n = _inner.Read(buffer, offset, (int)Math.Min(count, _budget));
            _budget -= n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

        public override void Flush() { }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
