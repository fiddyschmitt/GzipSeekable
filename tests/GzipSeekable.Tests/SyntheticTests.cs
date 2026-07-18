using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GzipSeekable.Tests.TestData;

namespace GzipSeekable.Tests;

/// <summary>
/// Self-contained build+serve tests over synthetic gzip fixtures (no external files). Spans are
/// deliberately small (128 KiB, above the 64 KiB clamp) so a few MiB of content yields many points.
/// </summary>
[TestClass]
public class SyntheticTests
{
    private static GzipIndexOptions Opts(long span = 128 * 1024) =>
        new() { TargetSpanBytes = span };

    [TestMethod]
    public void SingleMember_SequentialParity()
    {
        var content = MakeContent(6 * 1024 * 1024, seed: 1);
        var gz = MakeGz(content);
        using var ms = new MemoryStream(gz);
        using var index = GzipIndex.Build(ms, Opts());
        Assert.AreEqual(content.Length, index.UncompressedLength, "uncompressed length");
        Assert.IsTrue(index.Points.Count >= 3, $"expected several points, got {index.Points.Count}");
        Assert.IsTrue(index.Points[0].IsMemberStart && index.Points[0].UncompressedOffset == 0, "first point is the member start at 0");

        using var stream = new GzipIndexedStream(ms, index, leaveOpen: true);
        var whole = ReadAt(stream, 0, content.Length);
        AssertSame(content, whole, "sequential");
    }

    [TestMethod]
    public void RandomSeeks_MatchContent()
    {
        var content = MakeContent(6 * 1024 * 1024, seed: 2);
        var gz = MakeGz(content);
        using var ms = new MemoryStream(gz);
        using var index = GzipIndex.Build(ms, Opts());
        using var stream = new GzipIndexedStream(ms, index, leaveOpen: true);

        var random = new Random(1234);
        for (var i = 0; i < 200; i++)
        {
            var offset = random.Next(content.Length);
            var length = Math.Min(random.Next(1, 200_000), content.Length - (int)offset);
            var got = ReadAt(stream, offset, length);
            AssertSame(Slice(content, offset, length), got, $"read {i} at {offset}+{length}");
        }
    }

    [TestMethod]
    public void Boundaries_BitsVarietyAndDensity()
    {
        var content = MakeContent(8 * 1024 * 1024, seed: 3);
        var gz = MakeGz(content);
        using var ms = new MemoryStream(gz);
        using var index = GzipIndex.Build(ms, Opts());

        Assert.IsTrue(index.Points.Any(p => p.Bits > 0), "dynamic-Huffman blocks should yield sub-byte boundaries");
        for (var i = 1; i < index.Points.Count; i++)
        {
            Assert.IsTrue(
                index.Points[i].UncompressedOffset > index.Points[i - 1].UncompressedOffset,
                "points strictly ascending"
            );
        }
    }

    [TestMethod]
    public void StoredBlocks_ByteAlignedPoints()
    {
        var content = MakeContent(4 * 1024 * 1024, seed: 4);
        var gz = MakeGz(content, CompressionLevel.NoCompression);
        using var ms = new MemoryStream(gz);
        using var index = GzipIndex.Build(ms, Opts());

        foreach (var point in index.Points)
        {
            Assert.AreEqual(0, point.Bits, $"stored-block boundary at {point.UncompressedOffset} should be byte-aligned");
        }
        using var stream = new GzipIndexedStream(ms, index, leaveOpen: true);
        AssertSame(content, ReadAt(stream, 0, content.Length), "stored-block parity");
    }

    [TestMethod]
    public void MultiMember_SeeksAcrossBoundaries()
    {
        var a = MakeContent(3 * 1024 * 1024, seed: 5);
        var b = MakeContent(2 * 1024 * 1024, seed: 6);
        var c = MakeContent(1 * 1024 * 1024, seed: 7);
        var content = Concat(a, b, c);
        var gz = MakeGzMembers(a, b, c);
        using var ms = new MemoryStream(gz);
        using var index = GzipIndex.Build(ms, Opts());

        var memberStarts = index.Points.Where(p => p.IsMemberStart).Select(p => p.UncompressedOffset).ToArray();
        CollectionAssert.AreEqual(
            new long[] { 0, a.Length, a.Length + b.Length },
            memberStarts,
            "member-start points at exact offsets"
        );

        using var stream = new GzipIndexedStream(ms, index, leaveOpen: true);
        // reads straddling both member boundaries
        foreach (var boundary in new[] { a.Length, a.Length + b.Length })
        {
            var start = boundary - 70_000;
            var got = ReadAt(stream, start, 140_000);
            AssertSame(Slice(content, start, 140_000), got, $"straddle at {boundary}");
        }
        AssertSame(content, ReadAt(stream, 0, content.Length), "multi-member sequential");
    }

    [TestMethod]
    public void EmptyMember_ProducesNoPoint()
    {
        var a = MakeContent(1024 * 1024, seed: 8);
        var b = MakeContent(1024 * 1024, seed: 9);
        var content = Concat(a, b);
        var gz = MakeGzMembers(a, Array.Empty<byte>(), b);
        using var ms = new MemoryStream(gz);
        using var index = GzipIndex.Build(ms, Opts());

        Assert.AreEqual(content.Length, index.UncompressedLength);
        // the empty member contributes no point; b's member start is at a.Length
        Assert.IsTrue(index.Points.All(p => p.UncompressedOffset < content.Length), "no point at EOF");
        Assert.AreEqual(2, index.Points.Count(p => p.IsMemberStart), "two producing members");
        using var stream = new GzipIndexedStream(ms, index, leaveOpen: true);
        AssertSame(content, ReadAt(stream, 0, content.Length), "empty-member parity");
    }

    [TestMethod]
    public void HeaderVariants_Parsed()
    {
        var content = MakeContent(512 * 1024, seed: 10);
        var gz = MakeGzWithHeaderFields(content, fextra: true, fname: true, fcomment: true, fhcrc: true);
        using var ms = new MemoryStream(gz);
        using var index = GzipIndex.Build(ms, Opts());
        using var stream = new GzipIndexedStream(ms, index, leaveOpen: true);
        AssertSame(content, ReadAt(stream, 0, content.Length), "header-variant parity");
    }

    [TestMethod]
    public void CorruptedHeaderCrc_Throws()
    {
        var content = MakeContent(64 * 1024, seed: 11);
        var gz = MakeGzWithHeaderFields(content, fhcrc: true, corruptHeaderCrc: true);
        using var ms = new MemoryStream(gz);
        var ex = Assert.ThrowsException<GzipFormatException>(() => GzipIndex.Build(ms, Opts()));
        StringAssert.Contains(ex.Message, "header CRC");
    }

    [TestMethod]
    public void TrailingZeroPadding_Tolerated()
    {
        var content = MakeContent(1024 * 1024, seed: 12);
        var gz = Concat(MakeGz(content), new byte[4096]); // block-device-style zero padding
        using var ms = new MemoryStream(gz);
        using var index = GzipIndex.Build(ms, Opts());
        using var stream = new GzipIndexedStream(ms, index, leaveOpen: true);
        AssertSame(content, ReadAt(stream, 0, content.Length), "padding parity");
    }

    [TestMethod]
    public void TrailingGarbage_Throws()
    {
        var content = MakeContent(256 * 1024, seed: 13);
        var gz = Concat(MakeGz(content), new byte[] { 0x42, 0x42, 0x42 });
        using var ms = new MemoryStream(gz);
        var ex = Assert.ThrowsException<GzipFormatException>(() => GzipIndex.Build(ms, Opts()));
        StringAssert.Contains(ex.Message, "garbage");
    }

    [TestMethod]
    public void FillSpans_DetectedAndServedWithoutDecoder()
    {
        var content = MakeContent(16 * 1024 * 1024, seed: 14, withFillRuns: true);
        var gz = MakeGz(content);
        using var ms = new MemoryStream(gz);
        using var index = GzipIndex.Build(ms, Opts(512 * 1024));

        Assert.IsTrue(index.FillSpans.Count >= 2, $"expected the two qualifying runs, got {index.FillSpans.Count}");
        Assert.IsTrue(index.FillSpans.Any(f => f.FillByte == 0x00));
        Assert.IsTrue(index.FillSpans.Any(f => f.FillByte == 0xFF));

        using var stream = new GzipIndexedStream(ms, index, leaveOpen: true);
        var loadsBefore = index.WindowLoadCount;
        var fill = index.FillSpans[0];
        var got = ReadAt(stream, fill.UncompressedOffset + 1000, 100_000);
        AssertSame(Slice(content, fill.UncompressedOffset + 1000, 100_000), got, "fill read");
        Assert.AreEqual(loadsBefore, index.WindowLoadCount, "fill reads load no windows");

        AssertSame(content, ReadAt(stream, 0, content.Length), "fill fixture parity");
    }

    [TestMethod]
    public void MemberCrcMismatch_ThrowsDuringBuild()
    {
        var content = MakeContent(512 * 1024, seed: 15);
        var gz = MakeGz(content);
        gz[gz.Length - 5] ^= 0xFF; // corrupt the trailer CRC's last byte
        using var ms = new MemoryStream(gz);
        var ex = Assert.ThrowsException<GzipFormatException>(() => GzipIndex.Build(ms, Opts()));
        StringAssert.Contains(ex.Message, "CRC mismatch");

        ms.Position = 0;
        using var index = GzipIndex.Build(ms, new GzipIndexOptions { TargetSpanBytes = 128 * 1024, VerifyMemberCrc = false });
        Assert.AreEqual(content.Length, index.UncompressedLength, "salvage build succeeds without CRC verification");
    }
}
