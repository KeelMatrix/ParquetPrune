using System.Buffers.Binary;
using EngineeredWood.Parquet;
using EngineeredWood.Parquet.Metadata;
using KeelMatrix.ParquetPrune;

internal static class WriterFooterTests
{
    // The writer supplies two groups of two rows with genuine pages. Vary only the
    // second subject's footer, preserving the page bytes and the sibling declaration.
    internal static async Task Prepare(string writerFile, string directory)
    {
        var file = File.ReadAllBytes(writerFile);
        var metadata = Decode(file, out int footerStart);
        var group = metadata.RowGroups[1];
        var subject = group.Columns[0].MetaData!;
        StreamTests.Assert(metadata.RowGroups.Count == 2 && group.NumRows == 2 && group.Columns.Count == 2
            && subject.PathInSchema!.Single() == "subject" && subject.EncodingStats?.Count > 0);
        var stats = subject.Statistics;
        if (subject.Type == PhysicalType.ByteArray)
        {
            // A shortened text bound may end between scalars, or exactly at the end of the value.
            Statistics Text(byte[] lower) => new()
            {
                MinValue = lower,
                MaxValue = "cb"u8.ToArray(),
                IsMinValueExact = false,
                IsMaxValueExact = false,
                NullCount = 0
            };
            var compact = Text("caf"u8.ToArray());
            File.WriteAllBytes(Path.Combine(directory, "compact.parquet"), Variant(compact, subject.TotalUncompressedSize, subject.EncodingStats));
            await ExpectMalformed(Variant(Text([0x63, 0x61, 0x66, 0xc3]), subject.TotalUncompressedSize, subject.EncodingStats));
            return;
        }
        if (subject.Type == PhysicalType.Int64)
        {
            // An Arrow duration still needs a correctly encoded Parquet INT64 endpoint.
            await ExpectMalformed(Variant(new() { MinValue = new byte[7] }, subject.TotalUncompressedSize, subject.EncodingStats));
            return;
        }
        if (subject.Type == PhysicalType.Double)
        {
            stats = DoubleStats(1.25, 1);
            await ExpectMalformed(Variant(DoubleStats(2.25, 1), subject.TotalUncompressedSize, subject.EncodingStats));
            await ExpectMalformed(Variant(DoubleStats(1.25, 2), subject.TotalUncompressedSize, subject.EncodingStats));
            var legacy = new Statistics
            {
                Min = stats.Min,
                Max = stats.Max,
                MinValue = BitConverter.GetBytes(1.0),
                MaxValue = BitConverter.GetBytes(2.0),
                IsMinValueExact = false,
                IsMaxValueExact = false
            };
            File.WriteAllBytes(Path.Combine(directory, "older.parquet"), Variant(legacy, subject.TotalUncompressedSize, subject.EncodingStats, omitOrder: true));
        }
        foreach (var name in new[] { "counted", "implicit" })
        {
            var pages = name == "counted" ? subject.EncodingStats : null;
            File.WriteAllBytes(Path.Combine(directory, name + ".parquet"), Variant(stats, subject.TotalUncompressedSize, pages));
            if (name == "implicit" && subject.Type == PhysicalType.Int32)
                foreach (int bytes in new[] { 0, 16 }) await ExpectMalformed(Variant(stats, bytes, pages));
        }

        byte[] Variant(Statistics? statistics, long raw, IReadOnlyList<PageEncodingStats>? counts, bool omitOrder = false)
        {
            var changed = new ColumnMetaData
            {
                Type = subject.Type,
                PathInSchema = subject.PathInSchema,
                Codec = subject.Codec,
                Encodings = subject.Encodings,
                NumValues = subject.NumValues,
                DataPageOffset = subject.DataPageOffset,
                DictionaryPageOffset = subject.DictionaryPageOffset,
                TotalCompressedSize = subject.TotalCompressedSize,
                TotalUncompressedSize = raw,
                Statistics = statistics,
                EncodingStats = counts
            };
            var updated = new RowGroup
            {
                Columns = [new() { FileOffset = group.Columns[0].FileOffset, MetaData = changed }, group.Columns[1]],
                TotalByteSize = group.TotalByteSize - subject.TotalUncompressedSize + raw,
                TotalCompressedSize = group.TotalCompressedSize,
                NumRows = group.NumRows,
                Ordinal = group.Ordinal
            };
            var footer = MetadataEncoder.EncodeFileMetaData(new()
            {
                RowGroups = [metadata.RowGroups[0], updated],
                Version = metadata.Version,
                Schema = metadata.Schema,
                NumRows = metadata.NumRows,
                CreatedBy = metadata.CreatedBy,
                KeyValueMetadata = metadata.KeyValueMetadata,
                ColumnOrders = omitOrder ? null : metadata.ColumnOrders
            });
            return ReplaceFooter(file, footerStart, footer);
        }
    }

    private static Statistics DoubleStats(double modern, int distinct) => new()
    {
        Min = BitConverter.GetBytes(1.25),
        Max = BitConverter.GetBytes(1.25),
        MinValue = BitConverter.GetBytes(modern),
        MaxValue = BitConverter.GetBytes(modern),
        IsMinValueExact = true,
        IsMaxValueExact = true,
        NullCount = 0,
        NanCount = 0,
        DistinctCount = distinct
    };

    internal static async Task ExpectMalformed(byte[] file, string first = "subject", string second = "control")
    {
        foreach (string[] keep in new string[][] { [first], [second], [second, first] })
        {
            using var input = new MemoryStream(file);
            using var output = new ObservedStream();
            var error = await StreamTests.Throws<ParquetPruneException>(() => ParquetPruner.PruneAsync(input, output, keep));
            StreamTests.Assert(error.Error == ParquetPruneError.InvalidFile && error.Message == "The Parquet file is malformed."
                && error.InnerException == null && output.Writes == 0 && output.Length == 0);
        }
    }

    internal static void CheckProjection(string source, string output, string keep)
    {
        var before = Decode(File.ReadAllBytes(source), out _);
        var after = Decode(File.ReadAllBytes(output), out int footerStart);
        StreamTests.Assert((before.ColumnOrders == null) == (after.ColumnOrders == null));
        long position = 4;
        for (int i = 0; i < before.RowGroups.Count; i++)
        {
            var original = before.RowGroups[i].Columns.Select(c => c.MetaData!).Single(c => c.PathInSchema!.Single() == keep);
            var group = after.RowGroups[i];
            var column = group.Columns.Single().MetaData!;
            long delta = position - (original.DictionaryPageOffset ?? original.DataPageOffset);
            var pages = original.EncodingStats;
            StreamTests.Assert(column.PathInSchema!.Single() == keep && column.DataPageOffset == original.DataPageOffset + delta
                && column.DictionaryPageOffset == original.DictionaryPageOffset + delta && group.TotalByteSize == original.TotalUncompressedSize
                && group.TotalCompressedSize == original.TotalCompressedSize && FooterAdmissionTests.SameStatistics(column.Statistics, original.Statistics)
                && (pages == null ? column.EncodingStats == null : column.EncodingStats != null && column.EncodingStats.SequenceEqual(pages)));
            position += original.TotalCompressedSize;
        }
        StreamTests.Assert(position == footerStart);
    }

    internal static byte[] ReplaceFooter(byte[] file, int footerStart, byte[] footer)
    {
        var bytes = new byte[footerStart + footer.Length + 8];
        file.AsSpan(0, footerStart).CopyTo(bytes);
        footer.CopyTo(bytes, footerStart);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(bytes.Length - 8), footer.Length);
        "PAR1"u8.CopyTo(bytes.AsSpan(bytes.Length - 4));
        return bytes;
    }

    internal static FileMetaData Decode(byte[] file, out int start)
    {
        int size = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(file.Length - 8));
        start = file.Length - 8 - size;
        return MetadataDecoder.DecodeFileMetaData(file.AsSpan(start, size));
    }
}
