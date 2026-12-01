using System.Buffers.Binary;
using EngineeredWood.Parquet.Metadata;
using KeelMatrix.ParquetPrune;

internal static class FileLimitTests
{
    internal static async Task Run()
    {
        CheckArrowSize(new byte[1 << 20], false);
        CheckArrowSize(new byte[(1 << 20) + 1], true);
        string base64 = Convert.ToBase64String(new byte[12]);
        _ = ProfileGate.DecodeArrowValue(base64.PadRight(1_400_000));
        ExpectLimit(() => ProfileGate.DecodeArrowValue(base64.PadRight(1_400_001)));

        byte[] fixture = File.ReadAllBytes("tests/Fixtures/removed-temporal-decimal-arrow.parquet");
        using var fullSize = new PaddedSource(fixture, 1L << 40);
        using var destination = new ObservedStream();
        var result = await ParquetPruner.PruneAsync(fullSize, destination, ["id"]);
        StreamTests.Assert(result.InputBytes == (1L << 40) && result.RowCount == 3);
        using var oversized = new PaddedSource(fixture, (1L << 40) + 1);
        using var empty = new ObservedStream();
        var tooLarge = await StreamTests.Throws<ParquetPruneException>(() => ParquetPruner.PruneAsync(oversized, empty, ["id"]));
        StreamTests.Assert(tooLarge.Error == ParquetPruneError.LimitExceeded && empty.Writes == 0);

        foreach (int bytes in new[] { 8 << 20, (8 << 20) + 1 })
        {
            var complete = new byte[bytes + 12];
            "PAR1"u8.CopyTo(complete);
            BinaryPrimitives.WriteInt32LittleEndian(complete.AsSpan(4 + bytes), bytes);
            "PAR1"u8.CopyTo(complete.AsSpan(8 + bytes));
            using var source = new MemoryStream(complete);
            var failure = await StreamTests.Throws<ParquetPruneException>(() => ParquetPruner.PruneAsync(source, empty, ["id"]));
            StreamTests.Assert(failure.Error == (bytes == 8 << 20 ? ParquetPruneError.InvalidFile : ParquetPruneError.LimitExceeded));
            StreamTests.Assert(empty.Writes == 0);
        }

        // Mutate the decoded IPC bytes and preserve the surrounding Thrift representation.
        int size = BinaryPrimitives.ReadInt32LittleEndian(fixture.AsSpan(fixture.Length - 8));
        var footer = MetadataDecoder.DecodeFileMetaData(fixture.AsSpan(fixture.Length - 8 - size, size));
        var encoded = footer.KeyValueMetadata!.Single().Value!;
        var envelope = Convert.FromBase64String(encoded);
        var rng = new Random(91);
        byte[] needle = System.Text.Encoding.ASCII.GetBytes(encoded);
        int offset = fixture.AsSpan().IndexOf(needle);
        StreamTests.Assert(offset > 0);
        int refusals = 0;
        long start = GC.GetTotalAllocatedBytes(true);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 1024; i++)
        {
            byte[] changed = envelope.ToArray();
            changed[rng.Next(changed.Length)] ^= (byte)(1 << rng.Next(8));
            byte[] input = fixture.ToArray();
            System.Text.Encoding.ASCII.GetBytes(Convert.ToBase64String(changed), input.AsSpan(offset, needle.Length));
            using var source = new MemoryStream(input);
            using var output = new ObservedStream();
            try { await ParquetPruner.PruneAsync(source, output, ["id"]); }
            catch (ParquetPruneException) { StreamTests.Assert(output.Writes == 0); refusals++; }
        }
        Console.WriteLine($"Arrow IPC corpus: {refusals} refusals, {1024 - refusals} admitted, " +
            $"{timer.ElapsedMilliseconds} ms, {GC.GetTotalAllocatedBytes(true) - start} allocated bytes");
    }

    private static void CheckArrowSize(byte[] bytes, bool over)
    {
        var text = Convert.ToBase64String(bytes);
        if (over) ExpectLimit(() => ProfileGate.DecodeArrowValue(text));
        else StreamTests.Assert(ProfileGate.DecodeArrowValue(text).Length == bytes.Length);
    }

    private static void ExpectLimit(Action run)
    {
        try { run(); }
        catch (ParquetPruneException error) when (error.Error == ParquetPruneError.LimitExceeded) { return; }
        throw new InvalidDataException("Expected a protective limit.");
    }

    // A valid file with unreferenced padding before the original footer.
    private sealed class PaddedSource(byte[] file, long length) : Stream
    {
        private readonly int footerStart = file.Length - 8 - BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(file.Length - 8));
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get; set; }
        public override ValueTask<int> ReadAsync(Memory<byte> data, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            long gap = Length - file.Length;
            int count = (int)Math.Min(data.Length, Length - Position);
            if (Position < footerStart)
            {
                count = (int)Math.Min(count, footerStart - Position);
                file.AsMemory((int)Position, count).CopyTo(data);
            }
            else if (Position < footerStart + gap)
            {
                count = (int)Math.Min(count, footerStart + gap - Position);
                data.Span[..count].Clear();
            }
            else file.AsMemory((int)(Position - gap), count).CopyTo(data);
            Position += count;
            return ValueTask.FromResult(count);
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
