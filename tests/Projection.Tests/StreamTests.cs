using KeelMatrix.ParquetPrune;

internal sealed class ObservedStream : Stream
{
    private readonly MemoryStream contents = new();
    internal int Writes { get; private set; }
    internal Action<int>? OnWrite { get; init; }
    internal byte[] ToArray() => contents.ToArray();
    public override bool CanRead => contents.CanRead;
    public override bool CanWrite => contents.CanWrite;
    public override bool CanSeek => contents.CanSeek;
    public override long Length => contents.Length;
    public override long Position { get => contents.Position; set => contents.Position = value; }
    public override void Flush() => contents.Flush();
    public override long Seek(long offset, SeekOrigin origin) => contents.Seek(offset, origin);
    public override void SetLength(long value) => contents.SetLength(value);
    public override int Read(byte[] buffer, int offset, int count) => contents.Read(buffer, offset, count);
    public override void WriteByte(byte value) => Write([value]);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
        WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> data)
    {
        Writes++;
        OnWrite?.Invoke(Writes);
        contents.Write(data);
    }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Write(data.Span);
        return ValueTask.CompletedTask;
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) contents.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class SourceStream(byte[] data, bool seek = true, bool read = true) : MemoryStream(data, false)
{
    public override bool CanSeek => seek;
    public override bool CanRead => read;
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
        base.ReadAsync(buffer[..Math.Min(buffer.Length, 7)], token);
}

internal sealed class DestinationStream(bool seek, bool write) : MemoryStream
{
    public override bool CanSeek => seek;
    public override bool CanWrite => write;
}

internal static class StreamTests
{
    private sealed class MetadataSource(byte[] bytes) : MemoryStream(bytes, false)
    {
        private readonly int footer = bytes.Length - 8 - System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(bytes.Length - 8));

        public override long Position
        {
            get => base.Position;
            set
            {
                Assert(value < 4 || value >= footer);
                base.Position = value;
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long position = base.Seek(offset, origin);
            Assert(position < 4 || position >= footer);
            return position;
        }

        public override int ReadByte()
        {
            CheckRead(1);
            return base.ReadByte();
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            CheckRead(count);
            return base.ReadAsync(buffer, offset, count, token);
        }

        public override int Read(Span<byte> buffer)
        {
            CheckRead(buffer.Length);
            return base.Read(buffer);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            CheckRead(count);
            return base.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            CheckRead(buffer.Length);
            return base.ReadAsync(buffer, token);
        }

        private void CheckRead(int count) => Assert(Position >= footer || Position + count <= 4);
    }

    internal static async Task CheckRefusal(byte[] file, string[] keep, ParquetPruneError expected)
    {
        using var input = new MetadataSource(file);
        using var output = new ObservedStream();
        var error = await Throws<ParquetPruneException>(() => ParquetPruner.PruneAsync(input, output, keep));
        string message = expected == ParquetPruneError.InvalidFile ? "The Parquet file is malformed."
            : "The file uses an unsupported Parquet feature.";
        Assert(error.Error == expected && error.Message == message && error.InnerException == null
            && input.CanRead && output.CanWrite && output.Writes == 0 && output.Position == 0 && output.Length == 0);
    }

    internal static async Task Run()
    {
        const string fixtures = "tests/Fixtures";
        var data = File.ReadAllBytes(Path.Combine(fixtures, "uncompressed.parquet"));
        using var shortReads = new SourceStream(data);
        shortReads.Position = 23;
        using var output = new ObservedStream();
        var result = await ParquetPruner.PruneAsync(shortReads, output, ["name", "id"]);
        Assert(result == new ParquetPruneResult(3, 1, 2, 2, data.Length, output.Length) && output.Position == output.Length);
        foreach (string[] selection in new string[][] { [], ["id", "id"], ["ID"], [""], [null!], ["MissingSensitiveValue"], new string[1025] })
        {
            using var destination = new ObservedStream();
            var error = await Throws<ArgumentException>(() => ParquetPruner.PruneAsync(shortReads, destination, selection));
            Assert(!error.Message.Contains("MissingSensitiveValue", StringComparison.Ordinal) && destination.Writes == 0);
        }
        foreach (var file in Directory.EnumerateFiles(fixtures, "*.parquet"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.StartsWith("empty-", StringComparison.Ordinal) || name.StartsWith("removed-", StringComparison.Ordinal) || name == "uncompressed") continue;
            using var input = File.OpenRead(file);
            using var destination = new ObservedStream();
            var error = await Throws<ParquetPruneException>(() => ParquetPruner.PruneAsync(input, destination, ["id"]));
            var expected = name switch
            {
                "arrow-field-count-bomb" or "schema-count-budget" => ParquetPruneError.LimitExceeded,
                "ambiguous-logical-union" or "arrow-nested-type" => ParquetPruneError.UnsupportedProfile,
                "bad-leading-magic" or "chunk-overlap" or "chunk-range-overflow" or "data-offset-outside-chunk"
                    or "dictionary-after-data" or "duplicate-file-version" or "footer-trailing-bytes"
                    or "invalid-utf8-name" or "wrong-schema-element-type" => ParquetPruneError.InvalidFile,
                _ => throw new InvalidDataException("Missing refusal expectation for " + name)
            };
            Assert(error.Error == expected && error.InnerException == null && error.Message == new ParquetPruneException(expected).Message
                && destination.Writes == 0);
        }
        using var empty = new ObservedStream();
        foreach (var pair in new[] { (false, true), (true, false) })
        {
            using var input = new SourceStream(data, pair.Item1, pair.Item2);
            await Throws<ArgumentException>(() => ParquetPruner.PruneAsync(input, empty, ["id"]));
            using var dest = new DestinationStream(pair.Item1, pair.Item2);
            await Throws<ArgumentException>(() => ParquetPruner.PruneAsync(shortReads, dest, ["id"]));
        }
        await Throws<ArgumentException>(() => ParquetPruner.PruneAsync(empty, empty, ["id"]));
        await Throws<ArgumentException>(() => ParquetPruner.PruneAsync(shortReads, output, ["id"]));
        using var cancel = new CancellationTokenSource();
        using var cancelled = new ObservedStream { OnWrite = n => { if (n == 2) cancel.Cancel(); } };
        var aborted = await Throws<OperationCanceledException>(() => ParquetPruner.PruneAsync(shortReads, cancelled, ["id"], cancel.Token));
        Assert(aborted.CancellationToken == cancel.Token && cancelled.Length > 0 && cancelled.CanWrite && shortReads.CanRead);
        await Throws<OperationCanceledException>(() => ParquetPruner.PruneAsync(shortReads, empty, ["id"], cancel.Token));
        Assert(empty.Writes == 0);
        using var broken = new ObservedStream { OnWrite = n => { if (n == 2) throw new IOException("test write failure"); } };
        var io = await Throws<IOException>(() => ParquetPruner.PruneAsync(shortReads, broken, ["id"]));
        Assert(io.Message == "test write failure" && broken.Length > 0 && broken.CanWrite && shortReads.CanRead);

        var random = new Random(713);
        int refused = 0, accepted = 0;
        foreach (var seed in new[] { "uncompressed", "removed-temporal-decimal-arrow" })
        {
            byte[] original = File.ReadAllBytes(Path.Combine(fixtures, seed + ".parquet"));
            int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(original.AsSpan(original.Length - 8));
            for (int i = 0; i < 512; i++)
            {
                var changed = original.ToArray();
                int index = random.Next(changed.Length - 8 - length, changed.Length - 8);
                changed[index] ^= (byte)(1 << random.Next(8));
                using var input = new MemoryStream(changed);
                using var dest = new ObservedStream();
                try { await ParquetPruner.PruneAsync(input, dest, ["id"]); accepted++; }
                catch (ParquetPruneException) { Assert(dest.Writes == 0); refused++; }
                catch (ArgumentException) { Assert(dest.Writes == 0); refused++; }
            }
        }
        Console.WriteLine($"Stream contracts passed. Footer corpus: {refused} refusals, {accepted} admitted.");
    }

    internal static void Assert(bool condition)
    {
        if (!condition) throw new InvalidDataException("Test assertion failed.");
    }
    internal static async Task<T> Throws<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T error) { return error; }
        throw new InvalidDataException("Missing expected " + typeof(T).Name);
    }
}
