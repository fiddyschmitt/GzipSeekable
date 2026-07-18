using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static GzipSeekable.Tests.TestData;

namespace GzipSeekable.Tests;

/// <summary>
/// Parity against real Clonezilla/ddrescue gzip images on the test-resources drive. Skipped
/// (Inconclusive) when the fixtures are absent or clonezilla-util is running (its 10h suite owns
/// the machine then).
/// </summary>
[TestClass]
public class DecodeParityTests
{
    private const string PartcloneGz =
        @"E:\clonezilla-util-test resources\clonezilla images\2022-07-17-16-img_pb-devops1_gz\sda1.ntfs-ptcl-img.gz";

    private const string PartitionImageGz =
        @"E:\clonezilla-util-test resources\drive images\ddrescue backups (even includes deleted)\2021-12-28_pb-devops1_sda1.img.gz";

    private static void GuardFixture(string path)
    {
        if (!File.Exists(path))
        {
            Assert.Inconclusive($"Fixture not present: {path}");
        }
        if (Process.GetProcessesByName("clonezilla-util").Length > 0)
        {
            Assert.Inconclusive("clonezilla-util is running; skipping the heavy fixture test.");
        }
    }

    [DataTestMethod]
    [DataRow(PartcloneGz)]
    [DataRow(PartitionImageGz)]
    public void RealImage_BuildAndFullMd5Parity(string path)
    {
        GuardFixture(path);
        var indexPath = Path.Combine(Path.GetTempPath(), $"gzipseekable-real-{Guid.NewGuid():N}.gzsi");
        try
        {
            using var compressed = File.OpenRead(path);
            using var index = GzipIndex.LoadOrBuild(compressed, indexPath);
            Assert.IsTrue(index.Points.Count > 0);

            // reference decode with the BCL (handles concatenated members natively)
            string referenceMd5;
            using (var refFs = File.OpenRead(path))
            using (var gz = new GZipStream(refFs, CompressionMode.Decompress))
            using (var md5 = MD5.Create())
            {
                referenceMd5 = Convert.ToBase64String(md5.ComputeHash(gz));
            }

            using var stream = new GzipIndexedStream(compressed, index, leaveOpen: true);
            using (var md5 = MD5.Create())
            {
                var buffer = new byte[1024 * 1024];
                stream.Position = 0;
                int n;
                while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    md5.TransformBlock(buffer, 0, n, null, 0);
                }
                md5.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                Assert.AreEqual(referenceMd5, Convert.ToBase64String(md5.Hash!), "full-stream MD5 parity");
            }
        }
        finally
        {
            File.Delete(indexPath);
            File.Delete(indexPath + ".wip");
        }
    }

    [TestMethod]
    public void RealImage_RandomRangeParity()
    {
        GuardFixture(PartcloneGz);
        var indexPath = Path.Combine(Path.GetTempPath(), $"gzipseekable-real-{Guid.NewGuid():N}.gzsi");
        try
        {
            using var compressed = File.OpenRead(PartcloneGz);
            using var index = GzipIndex.LoadOrBuild(compressed, indexPath);
            using var stream = new GzipIndexedStream(compressed, index, leaveOpen: true);

            // reference ranges from a single forward BCL decode
            var random = new Random(99);
            var offsets = new long[12];
            for (var i = 0; i < offsets.Length; i++)
            {
                offsets[i] = (long)(random.NextDouble() * (index.UncompressedLength - 1024 * 1024));
            }
            Array.Sort(offsets);
            const int rangeLength = 1024 * 1024;

            using var refFs = File.OpenRead(PartcloneGz);
            using var gz = new GZipStream(refFs, CompressionMode.Decompress);
            long refPosition = 0;
            var skip = new byte[1024 * 1024];
            var swTotal = Stopwatch.StartNew();
            foreach (var offset in offsets)
            {
                while (refPosition < offset)
                {
                    var want = (int)Math.Min(skip.Length, offset - refPosition);
                    var n = gz.Read(skip, 0, want);
                    Assert.IsTrue(n > 0, "reference decode ended early");
                    refPosition += n;
                }
                var expected = new byte[rangeLength];
                var got = 0;
                while (got < rangeLength)
                {
                    var n = gz.Read(expected, got, rangeLength - got);
                    Assert.IsTrue(n > 0);
                    got += n;
                }
                refPosition += rangeLength;

                var sw = Stopwatch.StartNew();
                var actual = ReadAt(stream, offset, rangeLength);
                sw.Stop();
                AssertSame(expected, actual, $"range at {offset:N0}");
                Console.WriteLine($"range at {offset:N0}: {sw.ElapsedMilliseconds} ms");
            }
            Console.WriteLine($"12 random 1 MiB reads in {swTotal.ElapsedMilliseconds} ms total");
        }
        finally
        {
            File.Delete(indexPath);
            File.Delete(indexPath + ".wip");
        }
    }
}
