using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GzipSeekable.Tests.TestData;

namespace GzipSeekable.Tests;

/// <summary>Persistence: save/load round-trips, LoadOrBuild, fingerprints, interrupted-build
/// resume, and lazy window loading.</summary>
[TestClass]
public class IndexTests
{
    private static GzipIndexOptions Opts() => new() { TargetSpanBytes = 128 * 1024 };

    private static string TempIndexPath() =>
        Path.Combine(Path.GetTempPath(), $"gzipseekable-test-{Guid.NewGuid():N}.gzsi");

    [TestMethod]
    public void SaveLoad_RoundTrip()
    {
        var content = MakeContent(4 * 1024 * 1024, seed: 20);
        var gz = MakeGz(content);
        using var ms = new MemoryStream(gz);
        using var built = GzipIndex.Build(ms, Opts());
        var path = TempIndexPath();
        try
        {
            built.Save(path);
            using var loaded = GzipIndex.Load(path);
            Assert.AreEqual(built.Points.Count, loaded.Points.Count, "point count");
            Assert.AreEqual(built.FillSpans.Count, loaded.FillSpans.Count, "fill count");
            Assert.AreEqual(built.UncompressedLength, loaded.UncompressedLength, "length");
            for (var i = 0; i < built.Points.Count; i++)
            {
                Assert.AreEqual(built.Points[i].UncompressedOffset, loaded.Points[i].UncompressedOffset);
                Assert.AreEqual(built.Points[i].CompressedOffset, loaded.Points[i].CompressedOffset);
                Assert.AreEqual(built.Points[i].Bits, loaded.Points[i].Bits);
                Assert.AreEqual(built.Points[i].IsMemberStart, loaded.Points[i].IsMemberStart);
            }

            // serve from the loaded index: windows come from the file
            using var stream = new GzipIndexedStream(ms, loaded, leaveOpen: true);
            AssertSame(content, ReadAt(stream, 0, content.Length), "loaded-index parity");
            Assert.IsTrue(loaded.WindowLoadCount > 0, "mid-member windows were loaded lazily from the file");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void LoadOrBuild_SecondCallIsAPureLoad()
    {
        var content = MakeContent(2 * 1024 * 1024, seed: 21);
        var gz = MakeGz(content);
        using var ms = new MemoryStream(gz);
        var path = TempIndexPath();
        try
        {
            using (var first = GzipIndex.LoadOrBuild(ms, path, Opts()))
            {
                Assert.IsTrue(first.Points.Count > 1);
            }
            Assert.IsFalse(File.Exists(path + ".wip"), "no .wip after a finalised build");

            ms.Position = 0;
            using var second = GzipIndex.LoadOrBuild(ms, path, Opts());
            Assert.AreEqual(second.Points.Count, second.VerifiedPointCount, "a pure load marks all points verified");
            using var stream = new GzipIndexedStream(ms, second, leaveOpen: true);
            AssertSame(content, ReadAt(stream, 0, content.Length), "reloaded parity");
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".wip");
        }
    }

    [TestMethod]
    public void Load_UnfinalisedFileThrows()
    {
        var content = MakeContent(4 * 1024 * 1024, seed: 22);
        var gz = MakeGz(content);
        var path = TempIndexPath();
        try
        {
            // interrupt a build mid-stream: the .wip stays behind, unfinalised
            using (var throwing = new ThrowAfterReadingStream(new MemoryStream(gz), gz.Length / 2))
            {
                Assert.ThrowsException<IOException>(() => GzipIndex.LoadOrBuild(throwing, path, Opts()));
            }
            Assert.IsTrue(File.Exists(path + ".wip"), "interrupted build leaves a .wip");
            Assert.ThrowsException<InvalidDataException>(() => GzipIndex.Load(path + ".wip"));
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".wip");
        }
    }

    [TestMethod]
    public void FingerprintMismatch_Rebuilds()
    {
        var contentA = MakeContent(2 * 1024 * 1024, seed: 23);
        var contentB = MakeContent(2 * 1024 * 1024, seed: 24); // same length, different bytes
        var gzA = MakeGz(contentA);
        var gzB = MakeGz(contentB);
        var path = TempIndexPath();
        try
        {
            using (var msA = new MemoryStream(gzA))
            {
                using var _ = GzipIndex.LoadOrBuild(msA, path, Opts());
            }
            using var msB = new MemoryStream(gzB);
            using var rebuilt = GzipIndex.LoadOrBuild(msB, path, Opts());
            using var stream = new GzipIndexedStream(msB, rebuilt, leaveOpen: true);
            AssertSame(contentB, ReadAt(stream, 0, contentB.Length), "index was rebuilt for the new stream");
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".wip");
        }
    }

    [TestMethod]
    public void InterruptedBuild_ResumesToIdenticalIndex()
    {
        var content = MakeContent(8 * 1024 * 1024, seed: 25, withFillRuns: true);
        var gz = MakeGz(content);
        var path = TempIndexPath();
        var referencePath = TempIndexPath();
        try
        {
            // reference: uninterrupted build
            using (var ms = new MemoryStream(gz))
            {
                using var _ = GzipIndex.LoadOrBuild(ms, referencePath, Opts());
            }

            // interrupted build, then resume
            using (var throwing = new ThrowAfterReadingStream(new MemoryStream(gz), gz.Length / 2))
            {
                Assert.ThrowsException<IOException>(() => GzipIndex.LoadOrBuild(throwing, path, Opts()));
            }
            using var msResume = new MemoryStream(gz);
            using var resumed = GzipIndex.LoadOrBuild(msResume, path, Opts());
            Assert.IsTrue(resumed.PointsRecoveredFromWip > 0, "resume kept sealed records");

            using var reference = GzipIndex.Load(referencePath);
            Assert.AreEqual(reference.Points.Count, resumed.Points.Count, "same point count as a scratch build");
            for (var i = 0; i < reference.Points.Count; i++)
            {
                Assert.AreEqual(reference.Points[i].UncompressedOffset, resumed.Points[i].UncompressedOffset, $"point {i} offset");
                Assert.AreEqual(reference.Points[i].CompressedOffset, resumed.Points[i].CompressedOffset, $"point {i} compressed");
                Assert.AreEqual(reference.Points[i].Bits, resumed.Points[i].Bits, $"point {i} bits");
            }
            Assert.AreEqual(reference.FillSpans.Count, resumed.FillSpans.Count, "same fill spans");
            Assert.AreEqual(reference.UncompressedLength, resumed.UncompressedLength);

            using var stream = new GzipIndexedStream(msResume, resumed, leaveOpen: true);
            AssertSame(content, ReadAt(stream, 0, content.Length), "resumed-index parity (member CRC verified across the resume)");
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".wip");
            File.Delete(referencePath);
            File.Delete(referencePath + ".wip");
        }
    }

    [TestMethod]
    public void WipFingerprintMismatch_StartsFresh()
    {
        var contentA = MakeContent(4 * 1024 * 1024, seed: 26);
        var contentB = MakeContent(4 * 1024 * 1024, seed: 27);
        var gzA = MakeGz(contentA);
        var gzB = MakeGz(contentB);
        var path = TempIndexPath();
        try
        {
            using (var throwing = new ThrowAfterReadingStream(new MemoryStream(gzA), gzA.Length / 2))
            {
                Assert.ThrowsException<IOException>(() => GzipIndex.LoadOrBuild(throwing, path, Opts()));
            }
            using var msB = new MemoryStream(gzB);
            using var built = GzipIndex.LoadOrBuild(msB, path, Opts());
            Assert.AreEqual(0, built.PointsRecoveredFromWip, "a stale .wip from another stream is discarded");
            using var stream = new GzipIndexedStream(msB, built, leaveOpen: true);
            AssertSame(contentB, ReadAt(stream, 0, contentB.Length), "fresh-build parity");
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".wip");
        }
    }

    [TestMethod]
    public void LazyWindows_LoadOnlyOnResume()
    {
        var content = MakeContent(4 * 1024 * 1024, seed: 28);
        var gz = MakeGz(content);
        using var ms = new MemoryStream(gz);
        var path = TempIndexPath();
        try
        {
            using (var _ = GzipIndex.LoadOrBuild(ms, path, Opts()))
            {
            }
            ms.Position = 0;
            using var loaded = GzipIndex.Load(path);
            Assert.AreEqual(0, loaded.WindowLoadCount, "Load inflates no windows");

            var midMember = loaded.Points.First(p => !p.IsMemberStart);
            using var stream = new GzipIndexedStream(ms, loaded, leaveOpen: true);
            _ = ReadAt(stream, midMember.UncompressedOffset + 100, 1000);
            Assert.AreEqual(1, loaded.WindowLoadCount, "one mid-span read loads exactly one window");
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".wip");
        }
    }
}

/// <summary>Sampled shadow verification bookkeeping.</summary>
[TestClass]
public class CheckpointTests
{
    [TestMethod]
    public void VerifiedPointCount_IsTheSampleSize()
    {
        var content = MakeContent(6 * 1024 * 1024, seed: 30);
        var gz = MakeGz(content);
        using var ms = new MemoryStream(gz);
        using var index = GzipIndex.Build(ms, new GzipIndexOptions { TargetSpanBytes = 128 * 1024 });
        Assert.IsTrue(index.Points.Count > 3, "fixture yields more points than the sample");
        Assert.AreEqual(3, index.VerifiedPointCount, "default sample size");

        ms.Position = 0;
        using var all = GzipIndex.Build(
            ms,
            new GzipIndexOptions { TargetSpanBytes = 128 * 1024, VerifiedSampleSpans = int.MaxValue }
        );
        Assert.AreEqual(all.Points.Count, all.VerifiedPointCount, "verify-everything mode");
    }
}
