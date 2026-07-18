using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using GzipSeekable.Internal;
using GzipSeekable.Vendored.SharpZipLib.Zip.Compression;
using Microsoft.Extensions.Logging;

namespace GzipSeekable;

/// <summary>
/// A zran-style random-access index over a gzip stream: resume points every
/// <see cref="GzipIndexOptions.TargetSpanBytes"/> of output, each carrying the ≤32 KiB deflate
/// window and the sub-byte bit offset needed to resume decoding at a deflate block boundary, plus
/// fill spans for long single-byte runs. Multi-member gzip is handled natively: every member start
/// is a stateless resume point. Each member's CRC32/ISIZE trailer is verified during the build, and
/// a sample of points is byte-verified with a shadow decoder resumed from the just-captured
/// snapshot (a mismatch is a hard error - a bug, never something to heal around).
///
/// The persisted format ("GZSKIDX1") is a header (magic, a fingerprint of the compressed stream,
/// uncompressed length and record count - both zero until finalised, so a torn file is rejected)
/// followed by typed records in proof order: member-start point, mid-member point (window inline),
/// fill span. <see cref="LoadOrBuild(Stream, string, GzipIndexOptions?, IProgress{GzipIndexProgress}?)"/>
/// appends each sealed record to <c>indexPath + ".wip"</c> and flushes, so build memory stays flat
/// and an INTERRUPTED build resumes from the last sealed point - checkpoints are exact, so no
/// fast-forward decode is needed.
/// </summary>
public sealed class GzipIndex : IDisposable
{
    private static readonly byte[] Magic = { 0x47, 0x5A, 0x53, 0x4B, 0x49, 0x44, 0x58, 0x31 }; // "GZSKIDX1"

    // header: magic(8) + compressedLength i64 + crc32 of the compressed stream's first 64 KiB
    // u32 (together the fingerprint) + uncompressedLength i64 + recordCount i32 (both 0 until
    // finalised).
    private const int HeaderSize = 8 + 8 + 4 + 8 + 4;
    private const int UncompressedLengthOffset = 8 + 8 + 4;
    private const long FingerprintProbeBytes = 64 * 1024;

    private const byte KindMemberStart = 0;
    private const byte KindMidMember = 1;
    private const byte KindFillSpan = 2;

    private const int OutputBufferSize = 256 * 1024;
    private const int InputBufferSize = 512 * 1024;
    private const int WindowSize = 32768;

    private readonly List<GzipIndexPoint> _points;
    private readonly List<GzipFillSpan> _fillSpans;
    private readonly string? _indexFilePath;
    private readonly long _fingerprintLength;
    private readonly uint _fingerprintCrc;
    private int _windowLoadCount;

    private GzipIndex(
        List<GzipIndexPoint> points,
        List<GzipFillSpan> fillSpans,
        long uncompressedLength,
        string? indexFilePath,
        long fingerprintLength,
        uint fingerprintCrc
    )
    {
        _points = points;
        _fillSpans = fillSpans;
        UncompressedLength = uncompressedLength;
        _indexFilePath = indexFilePath;
        _fingerprintLength = fingerprintLength;
        _fingerprintCrc = fingerprintCrc;
    }

    /// <summary>The resume points, ascending by uncompressed offset; the first is always at 0.</summary>
    public IReadOnlyList<GzipIndexPoint> Points => _points;

    /// <summary>Long single-byte runs served without decoding; sorted and non-overlapping.</summary>
    public IReadOnlyList<GzipFillSpan> FillSpans => _fillSpans;

    /// <summary>Total decompressed length of the stream.</summary>
    public long UncompressedLength { get; }

    /// <summary>How many resume-point spans were byte-verified during the build.</summary>
    public int VerifiedPointCount { get; private set; }

    /// <summary>Diagnostic: how many windows have been lazily inflated so far.</summary>
    internal int WindowLoadCount => Volatile.Read(ref _windowLoadCount);

    /// <summary>Diagnostic: sealed records recovered from an interrupted build's .wip file.</summary>
    internal int PointsRecoveredFromWip { get; private set; }

    /// <inheritdoc/>
    public void Dispose() { }

    // ================================================================= windows (lazy)

    /// <summary>Inflates the point's window snapshot (empty for member starts). Windows live in
    /// the index file (or in memory for unsaved builds) and are inflated per call.</summary>
    internal byte[] LoadWindow(GzipIndexPoint point)
    {
        if (point.WindowRawLength == 0)
        {
            return Array.Empty<byte>();
        }
        Interlocked.Increment(ref _windowLoadCount);
        return Inflate(GetDeflatedWindow(point), point.WindowRawLength);
    }

    private byte[] GetDeflatedWindow(GzipIndexPoint point)
    {
        if (point.WindowDeflatedLength == 0)
        {
            return Array.Empty<byte>();
        }
        if (point.WindowDeflatedInMemory != null)
        {
            return point.WindowDeflatedInMemory;
        }
        if (_indexFilePath == null || point.WindowPositionInFile < 0)
        {
            throw new InvalidOperationException("This index has no backing file to load the window from.");
        }
        using var fs = File.OpenRead(_indexFilePath);
        fs.Position = point.WindowPositionInFile;
        var blob = new byte[point.WindowDeflatedLength];
        ReadExactly(fs, blob, blob.Length);
        return blob;
    }

    /// <summary>Opens a forward decode of <paramref name="source"/> resumed at
    /// <paramref name="point"/> (loading its window lazily).</summary>
    internal Stream OpenResume(Stream source, GzipIndexPoint point)
    {
        var window = point.IsMemberStart ? Array.Empty<byte>() : LoadWindow(point);
        return new GzipResumeStream(source, point.CompressedOffset, point.Bits, window);
    }

    // ================================================================= build

    /// <summary>
    /// Builds an in-memory index by decoding <paramref name="compressed"/> once, verifying a sample
    /// of resume points inline against a shadow decode of their spans. Deflated window snapshots
    /// are held in memory; prefer
    /// <see cref="LoadOrBuild(Stream, string, GzipIndexOptions?, IProgress{GzipIndexProgress}?)"/>
    /// for large streams (flat memory, resumable, persistent).
    /// </summary>
    public static GzipIndex Build(
        Stream compressed,
        GzipIndexOptions? options = null,
        IProgress<GzipIndexProgress>? progress = null
    )
    {
        ValidateForBuild(compressed);
        options ??= new GzipIndexOptions();
        var fingerprint = ComputeFingerprint(compressed);
        var sink = new MemorySink();
        var built = BuildCore(compressed, options, progress, sink, null, null);
        return new GzipIndex(
            sink.SealedPoints,
            sink.FillSpans,
            built.TotalUncompressed,
            indexFilePath: null,
            fingerprint.Length,
            fingerprint.Crc
        )
        {
            VerifiedPointCount = built.Verified,
        };
    }

    private static void ValidateForBuild(Stream compressed)
    {
        if (compressed is null)
        {
            throw new ArgumentNullException(nameof(compressed));
        }
        if (!compressed.CanSeek)
        {
            throw new ArgumentException(
                "The compressed stream must be seekable to build an index over it.",
                nameof(compressed)
            );
        }
    }

    private readonly struct BuildResult
    {
        public readonly long TotalUncompressed;
        public readonly int Verified;

        public BuildResult(long totalUncompressed, int verified)
        {
            TotalUncompressed = totalUncompressed;
            Verified = verified;
        }
    }

    /// <summary>A block boundary observed inside Inflate(): its point data is captured immediately
    /// (window and bit position are boundary-time-only state), but span bookkeeping happens later,
    /// when the drained output reaches the boundary's offset - several boundaries can fire inside
    /// one Inflate() call, so they queue.</summary>
    private sealed class BoundaryCapture
    {
        public long UncompressedOffset;
        public long CompressedOffset;
        public int Bits;
        public byte[] Window = Array.Empty<byte>();
    }

    private static BuildResult BuildCore(
        Stream compressed,
        GzipIndexOptions options,
        IProgress<GzipIndexProgress>? progress,
        IIndexSink sink,
        GzipIndexPoint? resumePoint,
        byte[]? resumeWindowDeflated
    )
    {
        var logger = options.Logger;
        var target = Math.Max(64L * 1024, options.TargetSpanBytes);
        var sampleSpans = options.VerifiedSampleSpans;
        var trackFills = options.FillSpanThreshold != long.MaxValue;
        var fillThreshold = trackFills
            ? Math.Max(4L * OutputBufferSize, options.FillSpanThreshold)
            : long.MaxValue;
        var compressedTotal = compressed.Length;
        var gate = new object();
        var verified = 0;

        // ---- fill-run tracker (output-space, continuous across members). The threshold is clamped
        // above the decode-output buffer size, so a qualifying run always spans buffers and only a
        // buffer's TRAILING run can begin one. On a resumed build, runs recorded before the
        // interruption are re-observed and suppressed via lastRecordedFillEnd; a run still open at
        // the interruption is re-recorded (possibly with a truncated start - an under-approximation,
        // which is always safe).
        long lastRecordedFillEnd = 0;
        foreach (var fill in sink.FillSpans)
        {
            lastRecordedFillEnd = Math.Max(lastRecordedFillEnd, fill.UncompressedOffset + fill.Length);
        }
        var fillRunActive = false;
        byte fillRunByte = 0;
        long fillRunStart = 0;
        long fillRunLength = 0;

        void CloseFillRun()
        {
            if (fillRunActive && fillRunLength >= fillThreshold && fillRunStart >= lastRecordedFillEnd)
            {
                sink.AppendFillSpan(new GzipFillSpan(fillRunStart, fillRunLength, fillRunByte));
                lastRecordedFillEnd = fillRunStart + fillRunLength;
            }
            fillRunActive = false;
            fillRunLength = 0;
        }

        void TrackFillRuns(byte[] buffer, int bufOffset, int count, long outputOffset)
        {
            if (count == 0)
            {
                return;
            }
            var truth = buffer.AsSpan(bufOffset, count);
            var scanFrom = 0;
            if (fillRunActive)
            {
                var firstDifferent = SpanHelpers.IndexOfNot(truth, fillRunByte);
                if (firstDifferent < 0)
                {
                    fillRunLength += truth.Length; // the whole buffer extends the run
                    return;
                }
                fillRunLength += firstDifferent;
                scanFrom = firstDifferent;
                CloseFillRun();
            }

            // Only a trailing run can grow past the (buffer-sized-plus) threshold.
            var lastByte = truth[truth.Length - 1];
            var tailStart = SpanHelpers.LastIndexOfNot(truth, lastByte) + 1;
            if (tailStart < scanFrom)
            {
                tailStart = scanFrom;
            }
            fillRunActive = true;
            fillRunByte = lastByte;
            fillRunStart = outputOffset + tailStart;
            fillRunLength = truth.Length - tailStart;
        }

        // ---- decode state
        var view = new SharedStreamView(compressed, gate);
        var inputBuffer = new byte[InputBufferSize];
        var outBuf = new byte[OutputBufferSize];
        var windowScratch = new byte[WindowSize];
        var spanBuffer = new MemoryStream();
        var shadowScratch = new byte[1 << 16];
        var pendingCaptures = new Queue<BoundaryCapture>();

        GzipIndexPoint? currentPoint = null;
        byte[]? currentWindowRaw = null;
        var currentSealed = true;
        var accumulate = verified < sampleSpans;

        long uAbs = 0;            // absolute uncompressed offset of drained output
        long fedEndAbs = 0;       // absolute compressed offset just past the last SetInput chunk
        long memberOutBase = 0;   // uAbs at the current inflater's creation (member start or resume point)
        long memberStartU = 0;    // uAbs at the current member's start (for the ISIZE check)
        var memberCrc = Crc32.Begin();
        var memberProduced = false;
        GzipIndexPoint? pendingMemberStart = null;
        Inflater inflater = null!;
        long lastCapturedOffset = 0;
        long lastReportedU = 0;

        // Verify only the first few spans (see GzipIndexOptions.VerifiedSampleSpans): a gzip
        // checkpoint restores exactly or not at all, and every point uses the same code path, so a
        // small sample confirms the fork while the rest are correct by construction.
        void CloseSpan()
        {
            if (currentPoint != null && accumulate)
            {
                VerifySpan(
                    compressed,
                    gate,
                    currentPoint,
                    currentWindowRaw,
                    spanBuffer.GetBuffer(),
                    (int)spanBuffer.Length,
                    shadowScratch
                );
                verified++;
            }
            spanBuffer.SetLength(0);
            accumulate = verified < sampleSpans;
        }

        void SealCurrent()
        {
            if (currentSealed || currentPoint == null)
            {
                return;
            }
            var deflated =
                currentWindowRaw == null || currentWindowRaw.Length == 0
                    ? Array.Empty<byte>()
                    : Deflate(currentWindowRaw, options.WindowCompressionLevel);
            currentPoint.WindowRawLength = currentWindowRaw?.Length ?? 0;
            sink.AppendPoint(currentPoint, deflated);
            currentSealed = true;
            currentWindowRaw = null; // drop the raw window: build memory stays flat
        }

        void ReportProgress()
        {
            progress?.Report(
                new GzipIndexProgress(
                    GzipIndexPhase.Scanning,
                    Math.Min(compressedTotal, fedEndAbs),
                    compressedTotal,
                    uAbs,
                    sink.SealedPoints.Count,
                    compressedTotal > 0 ? Math.Min(1.0, (double)fedEndAbs / compressedTotal) : 1.0
                )
            );
        }

        void ArmBoundary()
        {
            var owner = inflater;
            owner.BlockBoundary = () =>
            {
                var u = memberOutBase + owner.TotalOutIncludingPending;
                if (u - lastCapturedOffset < target)
                {
                    return;
                }
                var bitPos = fedEndAbs * 8 - owner.UnconsumedInputBits;
                var r = (int)(bitPos & 7);
                var have = owner.CopyWindow(windowScratch);
                var window = new byte[have];
                Array.Copy(windowScratch, window, have);
                pendingCaptures.Enqueue(
                    new BoundaryCapture
                    {
                        UncompressedOffset = u,
                        CompressedOffset = r == 0 ? bitPos >> 3 : (bitPos >> 3) + 1,
                        Bits = r == 0 ? 0 : 8 - r,
                        Window = window,
                    }
                );
                lastCapturedOffset = u;
            };
        }

        void StartMember(long deflateStart)
        {
            inflater = new Inflater(noHeader: true);
            ArmBoundary();
            fedEndAbs = deflateStart;
            memberOutBase = uAbs;
            memberStartU = uAbs;
            memberCrc = Crc32.Begin();
            memberProduced = false;
            pendingMemberStart = GzipIndexPoint.MemberStart(uAbs, deflateStart);
            pendingCaptures.Clear();
            // density is measured from the member-start point that will be sealed at first output
            lastCapturedOffset = Math.Max(lastCapturedOffset, uAbs);
        }

        void EmitOutput(byte[] buffer, int count)
        {
            var bufPos = 0;
            while (count > 0)
            {
                if (!memberProduced)
                {
                    // first output byte of this member: seal the deferred member-start point (an
                    // empty member never reaches here, so it contributes no point)
                    CloseSpan();
                    SealCurrent();
                    currentPoint = pendingMemberStart!;
                    sink.AppendPoint(currentPoint, null);
                    currentSealed = true;
                    currentWindowRaw = Array.Empty<byte>();
                    pendingMemberStart = null;
                    memberProduced = true;
                }
                if (pendingCaptures.Count > 0 && pendingCaptures.Peek().UncompressedOffset == uAbs)
                {
                    var cap = pendingCaptures.Dequeue();
                    CloseSpan();
                    SealCurrent();
                    var point = GzipIndexPoint.MidMember(cap.UncompressedOffset, cap.CompressedOffset, cap.Bits);
                    point.HasMemberCrc = true;
                    point.MemberCrc32SoFar = memberCrc;
                    currentPoint = point;
                    currentWindowRaw = cap.Window;
                    currentSealed = false;
                    ReportProgress();
                }
                var upTo = count;
                if (pendingCaptures.Count > 0)
                {
                    upTo = (int)Math.Min(upTo, pendingCaptures.Peek().UncompressedOffset - uAbs);
                }
                if (accumulate)
                {
                    spanBuffer.Write(buffer, bufPos, upTo);
                }
                if (trackFills)
                {
                    TrackFillRuns(buffer, bufPos, upTo, uAbs);
                }
                memberCrc = Crc32.Update(memberCrc, buffer, bufPos, upTo);
                uAbs += upTo;
                bufPos += upTo;
                count -= upTo;
                if (progress != null && uAbs - lastReportedU >= 16L << 20)
                {
                    lastReportedU = uAbs;
                    ReportProgress();
                }
            }
        }

        void PumpMember()
        {
            while (!inflater.IsFinished)
            {
                if (inflater.IsNeedingInput)
                {
                    view.Position = fedEndAbs;
                    var got = view.Read(inputBuffer, 0, inputBuffer.Length);
                    if (got <= 0)
                    {
                        throw new GzipFormatException(
                            $"gzip stream truncated mid-member at compressed offset {fedEndAbs:N0}."
                        );
                    }
                    inflater.SetInput(inputBuffer, 0, got);
                    fedEndAbs += got;
                }
                int produced;
                while ((produced = inflater.Inflate(outBuf, 0, outBuf.Length)) > 0)
                {
                    EmitOutput(outBuf, produced);
                }
            }
            // a capture exactly at the member's end would anchor an empty span; drop leftovers
            pendingCaptures.Clear();
        }

        // ---- entry: fresh build parses the first member header; a resumed build re-enters the
        // member its point lies in (exact checkpoints need no fast-forward decode).
        if (resumePoint != null)
        {
            logger?.LogInformation(
                "Resuming the gzip random-access index build from uncompressed offset {Offset:N0} ({Count:N0} sealed records kept; exact checkpoints need no fast-forward decode).",
                resumePoint.UncompressedOffset,
                sink.SealedPoints.Count + sink.FillSpans.Count
            );
            uAbs = resumePoint.UncompressedOffset;
            currentPoint = resumePoint;
            currentSealed = true;
            lastCapturedOffset = resumePoint.UncompressedOffset;
            memberProduced = true;
            if (resumePoint.IsMemberStart)
            {
                memberOutBase = resumePoint.UncompressedOffset;
                memberStartU = memberOutBase;
                memberCrc = Crc32.Begin();
                currentWindowRaw = Array.Empty<byte>();
                inflater = new Inflater(noHeader: true);
            }
            else
            {
                if (!resumePoint.HasMemberCrc)
                {
                    throw new InvalidDataException(
                        "The partial gzip index's resume point lacks a member CRC snapshot."
                    );
                }
                memberOutBase = resumePoint.UncompressedOffset;
                memberStartU = 0;
                foreach (var p in sink.SealedPoints)
                {
                    if (p.IsMemberStart && p.UncompressedOffset <= resumePoint.UncompressedOffset)
                    {
                        memberStartU = p.UncompressedOffset;
                    }
                }
                memberCrc = resumePoint.MemberCrc32SoFar;
                currentWindowRaw =
                    resumeWindowDeflated == null || resumeWindowDeflated.Length == 0
                        ? Array.Empty<byte>()
                        : Inflate(resumeWindowDeflated, resumePoint.WindowRawLength);
                inflater = new Inflater(noHeader: true);
                if (resumePoint.Bits > 0)
                {
                    view.Position = resumePoint.CompressedOffset - 1;
                    var priming = view.ReadByte();
                    if (priming < 0)
                    {
                        throw new InvalidDataException(
                            "The partial gzip index's resume point lies outside the stream."
                        );
                    }
                    inflater.PrimeForResume(currentWindowRaw, resumePoint.Bits, priming >> (8 - resumePoint.Bits));
                }
                else if (currentWindowRaw.Length > 0)
                {
                    inflater.PrimeForResume(currentWindowRaw, 0, 0);
                }
            }
            ArmBoundary();
            fedEndAbs = resumePoint.CompressedOffset;
        }
        else
        {
            logger?.LogInformation(
                "Building gzip random-access index ({Length:N0} compressed bytes, target span {Span:N0}).",
                compressedTotal,
                target
            );
            uAbs = 0;
            fedEndAbs = 0;
            view.Position = 0;
            var header = GzipContainer.ParseHeader(view);
            StartMember(header.DeflateStart);
        }

        // ---- member loop
        while (true)
        {
            PumpMember();

            // the member's deflate stream ended: its trailer starts at the next byte boundary
            var bitPosEnd = fedEndAbs * 8 - inflater.UnconsumedInputBits;
            var trailerOffset = (bitPosEnd + 7) >> 3;
            view.Position = trailerOffset;
            var (crcStored, isizeStored) = GzipContainer.ReadTrailer(view);
            if (options.VerifyMemberCrc)
            {
                var crcComputed = Crc32.Finish(memberCrc);
                var lengthComputed = (uint)(uAbs - memberStartU);
                if (crcComputed != crcStored)
                {
                    throw new GzipFormatException(
                        $"gzip member CRC mismatch (member starting at uncompressed {memberStartU:N0}): "
                            + $"trailer 0x{crcStored:X8}, computed 0x{crcComputed:X8}. The compressed data is corrupt."
                    );
                }
                if (lengthComputed != isizeStored)
                {
                    throw new GzipFormatException(
                        $"gzip member ISIZE mismatch (member starting at uncompressed {memberStartU:N0}): "
                            + $"trailer {isizeStored:N0}, computed {lengthComputed:N0} (mod 2^32)."
                    );
                }
            }

            var follow = GzipContainer.ClassifyNext(view);
            if (follow == TrailerFollow.NextMember)
            {
                var header = GzipContainer.ParseHeader(view);
                StartMember(header.DeflateStart);
                continue;
            }
            if (follow == TrailerFollow.ZeroPadding)
            {
                logger?.LogWarning("Trailing zero padding after the last gzip member was ignored.");
                break;
            }
            if (follow == TrailerFollow.EndOfStream)
            {
                break;
            }
            throw new GzipFormatException(
                $"Trailing garbage after the gzip member ending at compressed offset {trailerOffset + 8:N0}."
            );
        }

        // Close and verify the final span, then seal the last point.
        CloseSpan();
        SealCurrent();
        CloseFillRun();
        spanBuffer.Dispose();

        sink.Finalise(uAbs);

        logger?.LogInformation(
            "Finished gzip index: {Count} resume points ({Verified} byte-verified), {Fills} fill spans over {Length:N0} uncompressed bytes.",
            sink.SealedPoints.Count,
            verified,
            sink.FillSpans.Count,
            uAbs
        );

        progress?.Report(
            new GzipIndexProgress(
                GzipIndexPhase.Scanning,
                compressedTotal,
                compressedTotal,
                uAbs,
                sink.SealedPoints.Count,
                1.0
            )
        );

        return new BuildResult(uAbs, verified);
    }

    // Resume from the point's snapshot and byte-compare its span against the true output.
    private static void VerifySpan(
        Stream compressed,
        object gate,
        GzipIndexPoint point,
        byte[]? windowRaw,
        byte[] trueSpan,
        int trueLength,
        byte[] scratch
    )
    {
        var shadowView = new SharedStreamView(compressed, gate);
        using var shadow = new GzipResumeStream(
            shadowView,
            point.CompressedOffset,
            point.Bits,
            windowRaw ?? Array.Empty<byte>()
        );

        var offset = 0;
        while (offset < trueLength)
        {
            var want = Math.Min(scratch.Length, trueLength - offset);
            var read = shadow.Read(scratch, 0, want);
            if (read <= 0)
            {
                throw new GzipIndexVerificationException(
                    $"gzip index verification: shadow decode ended {trueLength - offset} bytes early "
                        + $"at point uncompressed={point.UncompressedOffset:N0} "
                        + $"(compressed {point.CompressedOffset:N0}, bits {point.Bits}). "
                        + "Suspect: window snapshot or bit priming."
                );
            }
            for (var i = 0; i < read; i++)
            {
                if (scratch[i] != trueSpan[offset + i])
                {
                    var absolute = point.UncompressedOffset + offset + i;
                    throw new GzipIndexVerificationException(
                        $"gzip index verification: resume DIVERGED at absolute offset {absolute:N0} "
                            + $"(byte {offset + i:N0} of the span from point uncompressed={point.UncompressedOffset:N0}, "
                            + $"compressed {point.CompressedOffset:N0}, bits {point.Bits}); "
                            + $"shadow=0x{scratch[i]:X2} true=0x{trueSpan[offset + i]:X2}. "
                            + (point.IsMemberStart
                                ? "Suspect: member-start decode path."
                                : "Suspect: window snapshot or bit priming.")
                    );
                }
            }
            offset += read;
        }
    }

    // ================================================================= load / build-or-load

    /// <summary>
    /// Loads the index at <paramref name="indexPath"/> if it exists, is finalised, and matches
    /// <paramref name="compressed"/>; otherwise builds one into <c>indexPath + ".wip"</c> (sealed
    /// records are flushed as they are proven, so build memory stays flat and an interrupted build
    /// RESUMES from its last sealed point on the next call) and moves it into place when finalised.
    /// </summary>
    public static GzipIndex LoadOrBuild(
        Stream compressed,
        string indexPath,
        GzipIndexOptions? options = null,
        IProgress<GzipIndexProgress>? progress = null
    )
    {
        options ??= new GzipIndexOptions();
        ValidateForBuild(compressed);
        var fingerprint = ComputeFingerprint(compressed);

        if (File.Exists(indexPath))
        {
            try
            {
                var loaded = Load(indexPath);
                if (
                    loaded._fingerprintLength != fingerprint.Length
                    || loaded._fingerprintCrc != fingerprint.Crc
                )
                {
                    throw new InvalidDataException(
                        "the index's fingerprint does not match the compressed stream"
                    );
                }
                return loaded;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or GzipFormatException)
            {
                options.Logger?.LogWarning(
                    "Could not load gzip index {IndexPath} ({Message}). Rebuilding.",
                    Path.GetFileName(indexPath),
                    ex.Message
                );
            }
        }

        // An interrupted earlier build left sealed, flushed records in the .wip - keep them and
        // resume from the last sealed point (checkpoints are exact, so no fast-forward is needed).
        var wipPath = indexPath + ".wip";
        var sealedPoints = new List<GzipIndexPoint>();
        var fillSpans = new List<GzipFillSpan>();
        long resumeEnd = 0;
        byte[]? resumeWindowDeflated = null;
        if (File.Exists(wipPath))
        {
            try
            {
                using var wipRead = File.OpenRead(wipPath);
                var parsed = ParseIndexFile(wipRead, tolerateTruncatedTail: true);
                if (
                    parsed.FingerprintLength != fingerprint.Length
                    || parsed.FingerprintCrc != fingerprint.Crc
                )
                {
                    options.Logger?.LogWarning(
                        "The partial gzip index was built from a different compressed stream. Starting fresh."
                    );
                }
                else if (parsed.Points.Count > 0)
                {
                    sealedPoints = parsed.Points;
                    fillSpans = parsed.FillSpans;
                    resumeEnd = parsed.BytesConsumed;
                    var last = sealedPoints[sealedPoints.Count - 1];
                    if (!last.IsMemberStart && last.WindowDeflatedLength > 0)
                    {
                        wipRead.Position = last.WindowPositionInFile;
                        resumeWindowDeflated = new byte[last.WindowDeflatedLength];
                        ReadExactly(wipRead, resumeWindowDeflated, resumeWindowDeflated.Length);
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException or GzipFormatException)
            {
                options.Logger?.LogWarning(
                    "Could not read the partial gzip index ({Message}). Starting fresh.",
                    ex.Message
                );
                sealedPoints = new List<GzipIndexPoint>();
                fillSpans = new List<GzipFillSpan>();
                resumeEnd = 0;
                resumeWindowDeflated = null;
            }
        }

        GzipIndex index;
        using (
            var wipFs = new FileStream(
                wipPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.Read
            )
        )
        {
            var sink = new StreamSink(wipFs, sealedPoints, fillSpans, resumeEnd, fingerprint);
            var recovered = sealedPoints.Count + fillSpans.Count;
            var resumePoint = sealedPoints.Count > 0 ? sealedPoints[sealedPoints.Count - 1] : null;
            BuildResult built;
            try
            {
                built = BuildCore(compressed, options, progress, sink, resumePoint, resumeWindowDeflated);
            }
            catch (Exception ex)
                when (resumePoint != null
                    && ex is GzipFormatException or InvalidDataException
                    && ex is not GzipIndexVerificationException
                )
            {
                // e.g. the partial index does not line up with the stream after all - never guess:
                // discard it and rebuild from scratch. (Verification failures are real bugs and
                // deliberately NOT swallowed here.)
                options.Logger?.LogWarning(
                    "Could not resume the gzip index build ({Message}). Rebuilding from scratch.",
                    ex.Message
                );
                sink.Reset();
                recovered = 0;
                built = BuildCore(compressed, options, progress, sink, null, null);
            }

            index = new GzipIndex(
                sink.SealedPoints,
                sink.FillSpans,
                built.TotalUncompressed,
                indexPath,
                fingerprint.Length,
                fingerprint.Crc
            )
            {
                VerifiedPointCount = built.Verified,
                PointsRecoveredFromWip = recovered,
            };
        }
        MoveOverwrite(wipPath, indexPath);
        return index;
    }

    /// <summary>Loads a finalised index from a file. Window
    /// snapshots stay in the file and are inflated lazily, only when a read resumes at a point, so
    /// the file must remain in place while the index is in use.</summary>
    public static GzipIndex Load(string indexPath)
    {
        ParsedIndex parsed;
        using (var fs = File.OpenRead(indexPath))
        {
            parsed = ParseIndexFile(fs, tolerateTruncatedTail: false);
        }
        return new GzipIndex(
            parsed.Points,
            parsed.FillSpans,
            parsed.TotalLength,
            indexPath,
            parsed.FingerprintLength,
            parsed.FingerprintCrc
        )
        {
            VerifiedPointCount = parsed.Points.Count,
        };
    }

    // ================================================================= parse

    private struct ParsedIndex
    {
        public List<GzipIndexPoint> Points;
        public List<GzipFillSpan> FillSpans;
        public long TotalLength;
        public long FingerprintLength;
        public uint FingerprintCrc;
        public long BytesConsumed; // offset just past the last complete record
    }

    /// <summary>
    /// Parses an index file from the stream's start. Windows are never inflated - their
    /// file positions are recorded on the points. <paramref name="tolerateTruncatedTail"/>: an
    /// unfinalised index (zeroed header counts) may end mid-record after an interruption - keep
    /// the complete records instead of throwing (used to resume builds).
    /// </summary>
    private static ParsedIndex ParseIndexFile(FileStream fs, bool tolerateTruncatedTail)
    {
        var reader = new BinaryReader(fs);
        var magic = reader.ReadBytes(8);
        if (magic.Length != 8)
        {
            throw new InvalidDataException("gzip index truncated (magic).");
        }
        if (!BytesEqual(magic, Magic))
        {
            throw new InvalidDataException("Not a gzip random-access index (bad magic).");
        }

        var fingerprintLength = reader.ReadInt64();
        var fingerprintCrc = reader.ReadUInt32();
        var totalLength = reader.ReadInt64();
        var count = reader.ReadInt32();
        var complete = count > 0;
        if (!complete && !tolerateTruncatedTail)
        {
            throw new InvalidDataException(
                "The gzip index was not finalised (interrupted build). LoadOrBuild can resume it."
            );
        }

        var parsed = ParseRecords(fs, reader, complete ? count : -1, tolerateTruncatedTail && !complete);
        parsed.TotalLength = totalLength;
        parsed.FingerprintLength = fingerprintLength;
        parsed.FingerprintCrc = fingerprintCrc;
        if (complete)
        {
            ValidatePoints(parsed.Points);
            ValidateFillSpans(parsed.FillSpans, totalLength);
        }
        return parsed;
    }

    private static ParsedIndex ParseRecords(
        FileStream fs,
        BinaryReader reader,
        int expectedCount,
        bool tolerate
    )
    {
        var points = new List<GzipIndexPoint>();
        var fills = new List<GzipFillSpan>();
        long consumed = fs.Position;

        while (expectedCount < 0 ? fs.Position < fs.Length : points.Count + fills.Count < expectedCount)
        {
            try
            {
                var kind = reader.ReadByte();
                switch (kind)
                {
                    case KindMemberStart:
                    {
                        var uOffset = reader.ReadInt64();
                        var cOffset = reader.ReadInt64();
                        points.Add(GzipIndexPoint.MemberStart(uOffset, cOffset));
                        break;
                    }
                    case KindMidMember:
                    {
                        var uOffset = reader.ReadInt64();
                        var cOffset = reader.ReadInt64();
                        var bits = reader.ReadByte();
                        if (bits > 7)
                        {
                            throw new InvalidDataException($"gzip index point has implausible bit count {bits}.");
                        }
                        var hasCrc = reader.ReadByte();
                        uint crc = 0;
                        if (hasCrc == 1)
                        {
                            crc = reader.ReadUInt32();
                        }
                        else if (hasCrc != 0)
                        {
                            throw new InvalidDataException("gzip index point has an invalid CRC flag.");
                        }
                        var windowRawLength = reader.ReadInt32();
                        var windowDeflatedLength = reader.ReadInt32();
                        if (
                            windowRawLength < 0
                            || windowRawLength > WindowSize
                            || windowDeflatedLength < 0
                        )
                        {
                            throw new InvalidDataException("gzip index point has implausible window lengths.");
                        }
                        var windowPosition = fs.Position;
                        if (fs.Position + windowDeflatedLength > fs.Length)
                        {
                            throw new EndOfStreamException("gzip index truncated inside a window.");
                        }
                        fs.Seek(windowDeflatedLength, SeekOrigin.Current); // lazy: never inflated here

                        var point = GzipIndexPoint.MidMember(uOffset, cOffset, bits);
                        point.HasMemberCrc = hasCrc == 1;
                        point.MemberCrc32SoFar = crc;
                        point.WindowRawLength = windowRawLength;
                        point.WindowDeflatedLength = windowDeflatedLength;
                        point.WindowPositionInFile = windowPosition;
                        points.Add(point);
                        break;
                    }
                    case KindFillSpan:
                    {
                        var uOffset = reader.ReadInt64();
                        var length = reader.ReadInt64();
                        var fillByte = reader.ReadByte();
                        if (length <= 0)
                        {
                            throw new InvalidDataException("gzip index fill span has a non-positive length.");
                        }
                        fills.Add(new GzipFillSpan(uOffset, length, fillByte));
                        break;
                    }
                    default:
                        throw new InvalidDataException($"Unknown gzip index record kind {kind}.");
                }
                consumed = fs.Position;
            }
            catch (EndOfStreamException) when (tolerate)
            {
                break; // torn tail after an interruption: keep the complete records
            }
        }

        return new ParsedIndex
        {
            Points = points,
            FillSpans = fills,
            BytesConsumed = consumed,
        };
    }

    private static void ValidatePoints(List<GzipIndexPoint> points)
    {
        if (points.Count == 0)
        {
            throw new InvalidDataException("The gzip index contains no resume points.");
        }
        if (points[0].UncompressedOffset != 0)
        {
            throw new InvalidDataException("The gzip index's first resume point is not at offset 0.");
        }
        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i];
            if (i > 0 && point.UncompressedOffset <= points[i - 1].UncompressedOffset)
            {
                throw new InvalidDataException("The gzip index's resume points are not strictly ascending.");
            }
            if (point.CompressedOffset < 0 || point.Bits is < 0 or > 7)
            {
                throw new InvalidDataException("The gzip index contains an implausible resume point.");
            }
            if (point.IsMemberStart && (point.Bits != 0 || point.WindowRawLength != 0))
            {
                throw new InvalidDataException("The gzip index contains an invalid member-start point.");
            }
        }
    }

    private static void ValidateFillSpans(List<GzipFillSpan> fills, long totalLength)
    {
        long previousEnd = 0;
        foreach (var fill in fills)
        {
            if (fill.UncompressedOffset < previousEnd)
            {
                throw new InvalidDataException("The gzip index's fill spans overlap or are unsorted.");
            }
            previousEnd = fill.UncompressedOffset + fill.Length;
            if (previousEnd > totalLength)
            {
                throw new InvalidDataException("A gzip index fill span extends past the end of the stream.");
            }
        }
    }

    private static bool BytesEqual(byte[] a, byte[] b)
    {
        if (a.Length != b.Length)
        {
            return false;
        }
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i])
            {
                return false;
            }
        }
        return true;
    }

    // ================================================================= save

    /// <summary>Saves the index atomically to <paramref name="indexPath"/> (temp file, then move).
    /// Always writes the "GZSKIDX1" format.</summary>
    public void Save(string indexPath)
    {
        var tempPath = indexPath + ".tmp";
        using (var fs = File.Create(tempPath))
        {
            var writer = new BinaryWriter(fs);
            WriteHeader(writer, _fingerprintLength, _fingerprintCrc, UncompressedLength, _points.Count + _fillSpans.Count);
            foreach (var point in _points)
            {
                WritePointRecord(writer, point, GetDeflatedWindow(point), out _);
            }
            foreach (var fill in _fillSpans)
            {
                WriteFillSpanRecord(writer, fill);
            }
            writer.Flush();
        }
        MoveOverwrite(tempPath, indexPath);
    }

    private static void WriteHeader(
        BinaryWriter writer,
        long fingerprintLength,
        uint fingerprintCrc,
        long uncompressedLength,
        int recordCount
    )
    {
        writer.Write(Magic);
        writer.Write(fingerprintLength);
        writer.Write(fingerprintCrc);
        writer.Write(uncompressedLength);
        writer.Write(recordCount);
    }

    private static void WritePointRecord(
        BinaryWriter writer,
        GzipIndexPoint point,
        byte[] deflatedWindow,
        out long windowPosition
    )
    {
        if (point.IsMemberStart)
        {
            writer.Write(KindMemberStart);
            writer.Write(point.UncompressedOffset);
            writer.Write(point.CompressedOffset);
            windowPosition = -1;
            return;
        }
        writer.Write(KindMidMember);
        writer.Write(point.UncompressedOffset);
        writer.Write(point.CompressedOffset);
        writer.Write((byte)point.Bits);
        writer.Write((byte)(point.HasMemberCrc ? 1 : 0));
        if (point.HasMemberCrc)
        {
            writer.Write(point.MemberCrc32SoFar);
        }
        writer.Write(point.WindowRawLength);
        writer.Write(deflatedWindow.Length);
        windowPosition = writer.BaseStream.Position;
        writer.Write(deflatedWindow);
    }

    private static void WriteFillSpanRecord(BinaryWriter writer, GzipFillSpan fill)
    {
        writer.Write(KindFillSpan);
        writer.Write(fill.UncompressedOffset);
        writer.Write(fill.Length);
        writer.Write(fill.FillByte);
    }

    private static void MoveOverwrite(string source, string destination)
    {
        if (File.Exists(destination))
        {
            File.Delete(destination);
        }
        File.Move(source, destination);
    }

    // ================================================================= build sinks

    /// <summary>Where sealed (proven) records go as the build produces them.</summary>
    private interface IIndexSink
    {
        /// <summary>Already-sealed points (non-empty when resuming an interrupted build).</summary>
        List<GzipIndexPoint> SealedPoints { get; }

        /// <summary>Already-recorded fill spans (non-empty when resuming).</summary>
        List<GzipFillSpan> FillSpans { get; }

        void AppendPoint(GzipIndexPoint point, byte[]? deflatedWindow);
        void AppendFillSpan(GzipFillSpan fill);
        void Finalise(long totalUncompressedLength);

        /// <summary>Discard everything and start over (failed resume).</summary>
        void Reset();
    }

    private sealed class MemorySink : IIndexSink
    {
        public List<GzipIndexPoint> SealedPoints { get; private set; } = new();
        public List<GzipFillSpan> FillSpans { get; private set; } = new();

        public void AppendPoint(GzipIndexPoint point, byte[]? deflatedWindow)
        {
            point.WindowDeflatedLength = deflatedWindow?.Length ?? 0;
            point.WindowDeflatedInMemory =
                deflatedWindow != null && deflatedWindow.Length > 0 ? deflatedWindow : null;
            SealedPoints.Add(point);
        }

        public void AppendFillSpan(GzipFillSpan fill) => FillSpans.Add(fill);

        public void Finalise(long totalUncompressedLength) { }

        public void Reset()
        {
            SealedPoints = new List<GzipIndexPoint>();
            FillSpans = new List<GzipFillSpan>();
        }
    }

    /// <summary>Appends each sealed record (typed, windows inline) to the .wip stream and flushes,
    /// so every sealed record survives an interruption; the window bytes are then DROPPED from
    /// memory (the point keeps only its file position). The header's counts stay zeroed
    /// (= incomplete) until <see cref="Finalise"/> patches them.</summary>
    private sealed class StreamSink : IIndexSink
    {
        private readonly FileStream _stream;
        private readonly BinaryWriter _writer;
        private readonly long _fingerprintLength;
        private readonly uint _fingerprintCrc;

        public List<GzipIndexPoint> SealedPoints { get; private set; }
        public List<GzipFillSpan> FillSpans { get; private set; }

        public StreamSink(
            FileStream stream,
            List<GzipIndexPoint> existingSealedPoints,
            List<GzipFillSpan> existingFillSpans,
            long resumeEndOffset,
            (long Length, uint Crc) fingerprint
        )
        {
            _stream = stream;
            _writer = new BinaryWriter(stream);
            _fingerprintLength = fingerprint.Length;
            _fingerprintCrc = fingerprint.Crc;
            SealedPoints = existingSealedPoints;
            FillSpans = existingFillSpans;

            if (SealedPoints.Count > 0)
            {
                // Continue after the last complete record (dropping any torn tail).
                _stream.SetLength(resumeEndOffset);
                _stream.Position = resumeEndOffset;
            }
            else
            {
                Reset(); // also discards any unparseable prior content
            }
        }

        public void AppendPoint(GzipIndexPoint point, byte[]? deflatedWindow)
        {
            WritePointRecord(_writer, point, deflatedWindow ?? Array.Empty<byte>(), out var windowPosition);
            point.WindowDeflatedLength = deflatedWindow?.Length ?? 0;
            point.WindowPositionInFile = windowPosition;
            point.WindowDeflatedInMemory = null; // the file is now the window's home
            _stream.Flush(); // each sealed record survives an interruption
            SealedPoints.Add(point);
        }

        public void AppendFillSpan(GzipFillSpan fill)
        {
            WriteFillSpanRecord(_writer, fill);
            _stream.Flush();
            FillSpans.Add(fill);
        }

        public void Finalise(long totalUncompressedLength)
        {
            var end = _stream.Position;
            _stream.Position = UncompressedLengthOffset;
            _writer.Write(totalUncompressedLength);
            _writer.Write(SealedPoints.Count + FillSpans.Count);
            _stream.Position = end;
            _stream.SetLength(end);
            _stream.Flush();
        }

        public void Reset()
        {
            SealedPoints = new List<GzipIndexPoint>();
            FillSpans = new List<GzipFillSpan>();
            _stream.SetLength(0);
            _stream.Position = 0;
            WriteHeader(_writer, _fingerprintLength, _fingerprintCrc, 0, 0); // zeroed counts = incomplete
            _stream.Flush();
        }
    }

    // ================================================================= helpers

    private static (long Length, uint Crc) ComputeFingerprint(Stream compressed)
    {
        var position = compressed.Position;
        compressed.Position = 0;
        var probe = new byte[(int)Math.Min(compressed.Length, FingerprintProbeBytes)];
        ReadExactly(compressed, probe, probe.Length);
        compressed.Position = position;
        return (compressed.Length, Crc32.Compute(probe, 0, probe.Length));
    }

    private static void ReadExactly(Stream stream, byte[] buffer, int count)
    {
        var offset = 0;
        while (offset < count)
        {
            var read = stream.Read(buffer, offset, count - offset);
            if (read <= 0)
            {
                throw new EndOfStreamException();
            }
            offset += read;
        }
    }

    private static byte[] Deflate(byte[] data, CompressionLevel level)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, level, leaveOpen: true))
        {
            deflate.Write(data, 0, data.Length);
        }
        return output.ToArray();
    }

    private static byte[] Inflate(byte[] data, int expectedLength)
    {
        var result = new byte[expectedLength];
        using var input = new MemoryStream(data);
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        var offset = 0;
        while (offset < expectedLength)
        {
            var read = deflate.Read(result, offset, expectedLength - offset);
            if (read <= 0)
            {
                break;
            }
            offset += read;
        }
        if (offset != expectedLength)
        {
            throw new InvalidDataException("gzip index window inflate produced the wrong length.");
        }
        return result;
    }
}

/// <summary>Thrown when a build-time span verification fails: a resumed shadow decode did not
/// reproduce the true output. This indicates a bug, never bad luck - it is deliberately not healed
/// around or retried.</summary>
internal sealed class GzipIndexVerificationException : GzipFormatException
{
    public GzipIndexVerificationException(string message)
        : base(message) { }
}
