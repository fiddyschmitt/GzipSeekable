# Vendored: SharpZipLib inflater (v1.4.2)

Source: https://github.com/icsharpcode/SharpZipLib at tag `v1.4.2`, MIT licensed (per-file headers
retained; upstream license in `LICENSE` alongside this file). Files taken verbatim from
`src/ICSharpCode.SharpZipLib/`:

- `Zip/Compression/Inflater.cs`, `InflaterDynHeader.cs`, `InflaterHuffmanTree.cs`
- `Zip/Compression/Streams/StreamManipulator.cs`, `OutputWindow.cs`
- `Checksum/Adler32.cs`, `IChecksum.cs`
- `Core/Exceptions/*.cs`

Local modifications (marked `[GzipSeekable addition]` in the code; the priming/resume additions
were originally proven in clonezilla-util's libGZip on a 45.4 GB production image across all bit
values 0-7):

1. Namespaces rewritten `ICSharpCode.SharpZipLib` → `GzipSeekable.Vendored.SharpZipLib` so a real
   SharpZipLib package reference in a consuming app can never collide.
2. `StreamManipulator.PrimeBits(bitCount, value)` — zlib `inflatePrime()` equivalent.
3. `Inflater.PrimeForResume(window, bitCount, bitsValue)` — zlib `inflateSetDictionary()` (raw mode)
   + `inflatePrime()` in one call.
4. `Inflater.BlockBoundary` — optional callback invoked exactly once each time a NON-final deflate
   block ends (zlib `Z_BLOCK` flush equivalent); the index builder captures checkpoints there.
5. `Inflater.UnconsumedInputBits` — bit-precise count of fed-but-unconsumed input, so a caller
   tracking absolute input offsets can compute the decode cursor's bit position (zran point math).
6. `Inflater.TotalOutIncludingPending` — decoded byte count including bytes still pending in the
   output window (`TotalOut` alone lags at a block boundary).
7. `Inflater.CopyWindow(buffer)` / `OutputWindow.CopyWindow(output, totalBytesWritten)` — read-only
   snapshot of the last ≤32 KiB of decompressed history (the zran checkpoint window); consumes
   nothing.
8. `OutputWindow.Repeat` overlapping-copy batching — upstream copied overlapping (length >
   distance) matches byte-at-a-time, which dominated sparse-image decode (a zero run is a
   distance-1 match). Distance 1 is now a vector fill and longer periods a doubling copy;
   decode output is identical.

Why vendored at all: building and serving zran access points requires priming the bit buffer,
preloading the 32 KB window, and observing deflate block boundaries. No BCL or maintained NuGet
inflater exposes these: the BCL's DeflateStream exposes none of them (and a bit-shifted input
stream is NOT a valid substitute - stored blocks re-align to the original byte grid), and
ZLibDotNet 0.1.1 (which has the right priming API) was found to mis-decode real DEFLATE streams
(`invalid code -- missing end-of-block` mid-stream). SharpZipLib's inflater is 20+ years
battle-tested; the additions above are small and guarded.
