using System.Buffers.Binary;
using EngineeredWood.Parquet;
using EngineeredWood.Parquet.Metadata;
using KeelMatrix.ParquetPrune;

internal static class FooterAdmissionTests
{
    // Two fields and two groups let the same declaration be checked in either selection.
    // The page bytes are opaque to admission. Interoperability tests check real pages.
    private sealed record FooterCase(
        PhysicalType Type = PhysicalType.Int64, FieldRepetitionType? Repetition = FieldRepetitionType.Optional,
        int? Width = null, Statistics? Stats = null, int Rows = 2, Encoding[]? Encodings = null,
        PageEncodingStats[]? Pages = null, bool Dictionary = false, long RawTotal = 16,
        long? CompressedTotal = 16, short? LastOrdinal = 1, int Children = 2, int? LeafChildren = null,
        ColumnOrder[]? Orders = null, bool Nested = false, long SubjectRaw = 8)
    {
        public byte[] File()
        {
            List<SchemaElement> schema = [new() { Name = "schema", NumChildren = Children }];
            if (Nested) schema.Add(new() { Name = "group", NumChildren = 1, RepetitionType = FieldRepetitionType.Optional });
            schema.Add(new() { Name = "subject", Type = Type, RepetitionType = Repetition, NumChildren = LeafChildren, TypeLength = Width });
            schema.Add(new() { Name = "control", Type = PhysicalType.Int32, RepetitionType = FieldRepetitionType.Required });
            List<RowGroup> groups = [];
            for (int g = 0; g < 2; g++)
            {
                List<ColumnChunk> columns = [];
                for (int i = 0; i < 2; i++)
                {
                    int start = 4 + (2 * g + i) * 8;
                    bool subject = i == 0;
                    columns.Add(new ColumnChunk
                    {
                        FileOffset = 0,
                        MetaData = new ColumnMetaData
                        {
                            Type = subject ? Type : PhysicalType.Int32,
                            NumValues = Rows,
                            TotalCompressedSize = 8,
                            TotalUncompressedSize = subject ? SubjectRaw : 8,
                            Encodings = subject ? Encodings ?? [Encoding.Plain] : [Encoding.Plain],
                            PathInSchema = [subject ? "subject" : "control"],
                            DictionaryPageOffset = subject && Dictionary ? start : null,
                            DataPageOffset = subject && Dictionary ? start + 2 : start,
                            Statistics = subject ? Stats : null,
                            EncodingStats = subject ? Pages : null,
                            Codec = EngineeredWood.Compression.CompressionCodec.Uncompressed
                        }
                    });
                }
                groups.Add(new()
                {
                    Columns = columns,
                    NumRows = Rows,
                    TotalByteSize = RawTotal,
                    TotalCompressedSize = CompressedTotal,
                    Ordinal = g == 1 ? LastOrdinal : (short)0
                });
            }
            var footer = MetadataEncoder.EncodeFileMetaData(new FileMetaData
            {
                Version = 2,
                Schema = schema,
                NumRows = Rows * 2L,
                RowGroups = groups,
                ColumnOrders = Orders
            });
            var file = new byte[36 + footer.Length + 8];
            "PAR1"u8.CopyTo(file);
            footer.CopyTo(file, 36);
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(file.Length - 8), footer.Length);
            "PAR1"u8.CopyTo(file.AsSpan(file.Length - 4));
            return file;
        }
    }

    private static async Task Check(FooterCase test, ParquetPruneError? expected = null)
    {
        byte[] file = test.File();
        foreach (string keep in new[] { "control", "subject" })
        {
            using var input = new MemoryStream(file);
            using var output = new ObservedStream();
            if (expected is null)
            {
                if (test.Type == PhysicalType.Int96 && keep == "subject") continue;
                await ParquetPruner.PruneAsync(input, output, [keep]);
                if (keep == "subject")
                {
                    var bytes = output.ToArray();
                    int length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(bytes.Length - 8));
                    var metadata = MetadataDecoder.DecodeFileMetaData(bytes.AsSpan(bytes.Length - 8 - length, length));
                    var column = metadata.RowGroups[1].Columns[0].MetaData!;
                    StreamTests.Assert(metadata.RowGroups[1].Ordinal == test.LastOrdinal && column.Statistics?.NullCount == test.Stats?.NullCount
                        && column.Statistics?.DistinctCount == test.Stats?.DistinctCount && column.Statistics?.NanCount == test.Stats?.NanCount
                        && (column.EncodingStats is null ? test.Pages is null : column.EncodingStats.SequenceEqual(test.Pages!)));
                }
            }
            else
            {
                if (test.Type == PhysicalType.Int96 && keep == "subject") continue;
                var error = await StreamTests.Throws<ParquetPruneException>(() => ParquetPruner.PruneAsync(input, output, [keep]));
                StreamTests.Assert(error.Error == expected && error.Message == new ParquetPruneException(expected.Value).Message
                    && error.InnerException == null && output.Writes == 0);
            }
        }
    }

    internal static async Task Run()
    {
        const ParquetPruneError invalid = ParquetPruneError.InvalidFile;
        const ParquetPruneError unsupported = ParquetPruneError.UnsupportedProfile;
        var basis = new FooterCase();
        await Check(basis with { Stats = new() { NullCount = 3 } }, invalid);
        foreach (int rows in new[] { 0, 1, 2 })
        {
            foreach (long? n in new long?[] { null, 0, rows })
                await Check(basis with { Rows = rows, Stats = new() { NullCount = n, DistinctCount = rows - (n ?? 0) } });
            foreach (int n in new[] { -1, rows + 1 })
            {
                await Check(basis with { Rows = rows, Stats = new() { NullCount = n } }, invalid);
                await Check(basis with { Rows = rows, Stats = new() { DistinctCount = n } }, invalid);
                await Check(basis with { Type = PhysicalType.Float, Rows = rows, Stats = new() { NanCount = n } }, invalid);
            }
        }
        await Check(basis with { Repetition = FieldRepetitionType.Required, Stats = new() { NullCount = 0 } });
        await Check(basis with { Repetition = FieldRepetitionType.Required, Stats = new() { NullCount = 1 } }, invalid);
        await Check(basis with { Stats = new() { NullCount = 1, DistinctCount = 2 } }, invalid);
        await Check(basis with { Stats = new() { NanCount = 0 } }, invalid);
        await Check(basis with { Rows = 3, Type = PhysicalType.Boolean, Stats = new() { DistinctCount = 3 } }, invalid);
        foreach (var type in new[] { PhysicalType.Float, PhysicalType.Double })
        {
            await Check(basis with { Type = type, Stats = new() { NullCount = 1, NanCount = 1 } });
            await Check(basis with { Type = type, Stats = new() { NullCount = 1, NanCount = 2 } }, invalid);
        }
        foreach (var (type, width) in new[] { (PhysicalType.Boolean, 1), (PhysicalType.Int32, 4), (PhysicalType.Int64, 8),
            (PhysicalType.Int96, 12), (PhysicalType.Float, 4), (PhysicalType.Double, 8), (PhysicalType.FixedLenByteArray, 3) })
        {
            var typed = basis with { Type = type, Width = type == PhysicalType.FixedLenByteArray ? width : null };
            foreach (int size in new[] { width - 1, width, width + 1 })
            {
                var bytes = new byte[size];
                foreach (var stats in new Statistics[] { new() { Min = bytes }, new() { Max = bytes },
                    new() { MinValue = bytes }, new() { MaxValue = bytes } })
                    await Check(typed with { Stats = stats }, size == width ? null : invalid);
            }
        }
        await Check(basis with { Type = PhysicalType.ByteArray, Stats = new() { MinValue = [], MaxValue = [255] } });
        await Check(basis with { Stats = new() { Min = BitConverter.GetBytes(1L), Max = BitConverter.GetBytes(-1L) } }, invalid);
        await Check(basis with { Stats = new() { NullCount = 2, MinValue = new byte[8] } }, invalid);
        await Check(basis with { Type = PhysicalType.Float, Stats = new() { NanCount = 0, Min = BitConverter.GetBytes(float.NaN) } }, invalid);
        foreach (long total in new long[] { 15, 17 })
        {
            await Check(basis with { RawTotal = total }, invalid);
            await Check(basis with { CompressedTotal = total }, invalid);
        }
        await Check(basis with { CompressedTotal = null, LastOrdinal = null });
        await Check(basis with { SubjectRaw = long.MaxValue - 8, RawTotal = long.MaxValue });
        await Check(basis with { SubjectRaw = long.MaxValue - 7, RawTotal = long.MaxValue }, invalid);
        foreach (short ordinal in new short[] { -1, 0, 2 }) await Check(basis with { LastOrdinal = ordinal }, invalid);
        await Check(basis with { Children = 1 }, invalid);
        await Check(basis with { Children = 3 }, invalid);
        await Check(basis with { LeafChildren = 1 }, invalid);
        await Check(basis with { Repetition = null }, invalid);
        await Check(basis with { Orders = [] }, invalid);
        await Check(basis with { Orders = [ColumnOrder.TypeDefined, ColumnOrder.TypeDefined, ColumnOrder.TypeDefined] }, invalid);
        await Check(basis with { Nested = true }, unsupported);
        await Check(basis with { Repetition = FieldRepetitionType.Repeated }, unsupported);
        await Check(basis with { Orders = [ColumnOrder.TypeDefined] }, invalid);
        await Check(basis with { Orders = [ColumnOrder.TypeDefined, ColumnOrder.TypeDefined] });
        await Check(basis with { Type = PhysicalType.Float, Orders = [ColumnOrder.Ieee754TotalOrder, ColumnOrder.TypeDefined] }, unsupported);
        await Check(basis with { Encodings = [] }, invalid);
        await Check(basis with { Encodings = [Encoding.DeltaLengthByteArray] }, invalid);
        await Check(basis with { Encodings = [Encoding.Rle, Encoding.BitPacked, Encoding.Plain] });
        await Check(basis with { Pages = [] }, invalid);
        await Check(basis with { Encodings = [Encoding.Rle] }, invalid);
        await Check(basis with { Encodings = [Encoding.Plain, Encoding.BitPacked], Pages = [new(PageType.DataPage, Encoding.Plain, 1)] });
        await Check(basis with { Encodings = [Encoding.Plain, Encoding.BitPacked], Pages = [new(PageType.DataPageV2, Encoding.Plain, 1)] }, invalid);
        foreach (var page in new[] { PageType.DataPage, PageType.DataPageV2 })
        {
            foreach (var (type, encoding) in new[] { (PhysicalType.Boolean, Encoding.Rle), (PhysicalType.Int64, Encoding.DeltaBinaryPacked),
                (PhysicalType.ByteArray, Encoding.DeltaLengthByteArray), (PhysicalType.FixedLenByteArray, Encoding.DeltaByteArray),
                (PhysicalType.Double, Encoding.ByteStreamSplit) })
                await Check(basis with
                {
                    Type = type,
                    Width = type == PhysicalType.FixedLenByteArray ? 3 : null,
                    Encodings = [Encoding.Rle, encoding],
                    Pages = [new(page, encoding, 1)]
                });
            await Check(basis with { Encodings = [Encoding.Rle, Encoding.Plain], Pages = [new(page, Encoding.Rle, 1)] }, invalid);
            await Check(basis with { Encodings = [Encoding.BitPacked, Encoding.Plain], Pages = [new(page, Encoding.BitPacked, 1)] }, invalid);
            await Check(basis with { Pages = [new(page, Encoding.DeltaBinaryPacked, 1)] }, invalid);
            await Check(basis with
            {
                Dictionary = true,
                Encodings = [Encoding.Plain, Encoding.RleDictionary],
                Pages = [new(PageType.DictionaryPage, Encoding.Plain, 1), new(page, Encoding.RleDictionary, 1), new(page, Encoding.Plain, 1)]
            });
        }
        await Check(basis with { Encodings = [Encoding.Plain, Encoding.RleDictionary], Pages = [new(PageType.DataPage, Encoding.RleDictionary, 1)] }, invalid);
        await Check(basis with { Dictionary = true, Encodings = [Encoding.RleDictionary], Pages = [new(PageType.DictionaryPage, Encoding.RleDictionary, 1)] }, invalid);
        await Check(basis with
        {
            Dictionary = true,
            Encodings = [Encoding.PlainDictionary],
            Pages = [new(PageType.DictionaryPage, Encoding.PlainDictionary, 1), new(PageType.DataPage, Encoding.PlainDictionary, 1)]
        });
        await Check(basis with { Dictionary = true, Pages = [new(PageType.DictionaryPage, Encoding.Plain, 2), new(PageType.DataPage, Encoding.Plain, 1)] }, invalid);
        await CheckColumnOrderMembers();
        Console.WriteLine("Footer counts, widths, group totals, schema structure and encoding declarations passed.");
    }

    private static async Task CheckColumnOrderMembers()
    {
        // In this footer the final field is a list of two empty TYPE_ORDER structs.
        var valid = new FooterCase(Orders: [ColumnOrder.TypeDefined, ColumnOrder.TypeDefined]).File();
        int lastMember = valid.Length - 8 - 4;
        StreamTests.Assert(valid[lastMember] == 0x1c);
        foreach (byte member in new byte[] { 0x15, 0x25, 0x35 })
        {
            var file = (byte[])valid.Clone();
            file[lastMember] = member; // known union member with an i32 wire type
            using var input = new MemoryStream(file);
            using var destination = new ObservedStream();
            var error = await StreamTests.Throws<ParquetPruneException>(() => ParquetPruner.PruneAsync(input, destination, ["control"]));
            StreamTests.Assert(error.Error == ParquetPruneError.InvalidFile && error.Message == "The Parquet file is malformed."
                && destination.Writes == 0);
        }
    }
}
