using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using GzipSeekable.Vendored.SharpZipLib.Zip.Compression;

namespace GzipSeekable.Tests;

/// <summary>
/// Micro-tests for the [GzipSeekable addition] hooks in the vendored SharpZipLib inflater:
/// BlockBoundary, UnconsumedInputBits, TotalOutIncludingPending, CopyWindow, and the carried
/// PrimeBits/PrimeForResume - culminating in the full zran round-trip (capture a point at a block
/// boundary, resume a fresh inflater from window + bit offset, byte parity with the original).
/// </summary>
[TestClass]
public class InflaterAdditionTests
{
    const int WindowSize = 32768;

    static byte[] MakeContent(int length, int seed)
    {
        var random = new Random(seed);
        var content = new byte[length];
        //mix incompressible and compressible regions so deflate emits varied block types
        random.NextBytes(content);
        for (var region = 0; region < length; region += 64 * 1024)
        {
            if ((region / (64 * 1024)) % 2 == 0) continue;
            var end = Math.Min(region + 64 * 1024, length);
            for (var i = region; i < end; i++) content[i] = (byte)(i % 251);
        }
        return content;
    }

    static byte[] RawDeflate(byte[] content)
    {
        using var ms = new MemoryStream();
        using (var deflate = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(content, 0, content.Length);
        }
        return ms.ToArray();
    }

    sealed class Capture
    {
        public long UncompressedOffset;
        public long CompressedOffset;
        public int Bits;
        public byte[] Window = Array.Empty<byte>();
    }

    /// <summary>Decodes raw deflate with the boundary callback armed, returning output + captures.</summary>
    static (byte[] Output, List<Capture> Captures) DecodeCapturingBoundaries(byte[] raw)
    {
        var inflater = new Inflater(noHeader: true);
        var captures = new List<Capture>();
        long fedEnd = 0;
        var scratch = new byte[WindowSize];

        inflater.BlockBoundary = () =>
        {
            var bitPos = fedEnd * 8 - inflater.UnconsumedInputBits;
            var r = (int)(bitPos & 7);
            var have = inflater.CopyWindow(scratch);
            var window = new byte[have];
            Array.Copy(scratch, window, have);
            captures.Add(new Capture
            {
                UncompressedOffset = inflater.TotalOutIncludingPending,
                CompressedOffset = r == 0 ? bitPos >> 3 : (bitPos >> 3) + 1,
                Bits = r == 0 ? 0 : 8 - r,
                Window = window,
            });
        };

        var output = new MemoryStream();
        var outBuf = new byte[64 * 1024];
        const int chunk = 7919; //deliberately odd-sized chunks to exercise the bit accounting
        while (!inflater.IsFinished)
        {
            if (inflater.IsNeedingInput)
            {
                var n = (int)Math.Min(chunk, raw.Length - fedEnd);
                if (n <= 0) break;
                inflater.SetInput(raw, (int)fedEnd, n);
                fedEnd += n;
            }
            int produced;
            while ((produced = inflater.Inflate(outBuf, 0, outBuf.Length)) > 0)
            {
                output.Write(outBuf, 0, produced);
            }
        }
        return (output.ToArray(), captures);
    }

    [TestMethod]
    public void BlockBoundary_FiresWithConsistentOffsets()
    {
        var content = MakeContent(2 * 1024 * 1024, seed: 42);
        var raw = RawDeflate(content);
        var (output, captures) = DecodeCapturingBoundaries(raw);

        CollectionAssert.AreEqual(content, output, "decode parity");
        Assert.IsTrue(captures.Count >= 3, $"expected multiple block boundaries, got {captures.Count}");

        long prevU = -1, prevBitPos = -1;
        foreach (var c in captures)
        {
            Assert.IsTrue(c.UncompressedOffset > prevU, "uncompressed offsets strictly ascending");
            Assert.IsTrue(c.UncompressedOffset > 0 && c.UncompressedOffset < content.Length, "boundary inside stream");
            Assert.IsTrue(c.Bits >= 0 && c.Bits <= 7, "bits in range");
            var bitPos = c.CompressedOffset * 8 - c.Bits;
            Assert.IsTrue(bitPos > prevBitPos, "compressed bit positions strictly ascending");
            Assert.IsTrue(c.CompressedOffset > 0 && c.CompressedOffset <= raw.Length, "compressed offset inside stream");
            var expectedWindow = Math.Min(WindowSize, c.UncompressedOffset);
            Assert.AreEqual(expectedWindow, c.Window.Length, "window length is min(32k, produced)");
            prevU = c.UncompressedOffset;
            prevBitPos = bitPos;
        }
    }

    [TestMethod]
    public void CopyWindow_MatchesContentTail()
    {
        var content = MakeContent(1024 * 1024, seed: 7);
        var raw = RawDeflate(content);
        var (_, captures) = DecodeCapturingBoundaries(raw);
        Assert.IsTrue(captures.Count > 0);

        foreach (var c in captures)
        {
            var expected = new byte[c.Window.Length];
            Array.Copy(content, c.UncompressedOffset - c.Window.Length, expected, 0, expected.Length);
            CollectionAssert.AreEqual(expected, c.Window, $"window at u={c.UncompressedOffset} matches content tail");
        }
    }

    [TestMethod]
    public void ZranRoundTrip_ResumeFromEveryCapturedPoint()
    {
        var content = MakeContent(2 * 1024 * 1024, seed: 1234);
        var raw = RawDeflate(content);
        var (_, captures) = DecodeCapturingBoundaries(raw);
        Assert.IsTrue(captures.Count >= 3);

        foreach (var c in captures)
        {
            var resumed = new Inflater(noHeader: true);
            var feedFrom = c.CompressedOffset;
            if (c.Bits > 0)
            {
                var priming = raw[c.CompressedOffset - 1];
                resumed.PrimeForResume(c.Window, c.Bits, priming >> (8 - c.Bits));
            }
            else
            {
                resumed.PrimeForResume(c.Window, 0, 0);
            }

            //decode the remainder and compare to the original content from the capture point
            var expectedLength = content.Length - (int)c.UncompressedOffset;
            var produced = new MemoryStream();
            var outBuf = new byte[64 * 1024];
            var fed = (int)feedFrom;
            while (!resumed.IsFinished && produced.Length < expectedLength)
            {
                if (resumed.IsNeedingInput)
                {
                    var n = Math.Min(8192, raw.Length - fed);
                    if (n <= 0) break;
                    resumed.SetInput(raw, fed, n);
                    fed += n;
                }
                int got;
                while ((got = resumed.Inflate(outBuf, 0, outBuf.Length)) > 0)
                {
                    produced.Write(outBuf, 0, got);
                }
            }

            Assert.AreEqual(expectedLength, (int)produced.Length, $"resumed length from u={c.UncompressedOffset}");
            var expected = new byte[expectedLength];
            Array.Copy(content, (int)c.UncompressedOffset, expected, 0, expectedLength);
            CollectionAssert.AreEqual(expected, produced.ToArray(), $"resume parity from u={c.UncompressedOffset} bits={c.Bits}");
        }
    }

    [TestMethod]
    public void UnconsumedInputBits_TracksSetInputAndPriming()
    {
        var inflater = new Inflater(noHeader: true);
        Assert.AreEqual(0L, inflater.UnconsumedInputBits);

        var primed = new Inflater(noHeader: true);
        primed.PrimeForResume(Array.Empty<byte>(), 3, 0b101);
        Assert.AreEqual(3L, primed.UnconsumedInputBits, "primed bits count as unconsumed input");
    }

    [TestMethod]
    public void BlockBoundary_NotInvokedForFinalBlock()
    {
        //a tiny input compresses to a single (final) block: no boundary should fire
        var content = MakeContent(1024, seed: 5);
        var raw = RawDeflate(content);
        var (output, captures) = DecodeCapturingBoundaries(raw);
        CollectionAssert.AreEqual(content, output);
        Assert.AreEqual(0, captures.Count, "single final block produces no boundary callback");
    }
}
