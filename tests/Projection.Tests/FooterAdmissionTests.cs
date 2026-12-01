using System.Buffers.Binary;
using EngineeredWood.Compression;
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
        PageEncodingStats[]? Pages = null, bool Dictionary = false, long? RawTotal = null,
        bool OmitCompressedTotal = false, long? CompressedTotal = null, short? LastOrdinal = 1, int Children = 2, int? LeafChildren = null,
        ColumnOrder[]? Orders = null, bool Nested = false, int Stored = 64, long? SubjectRaw = null,
        long ControlRaw = 8, CompressionCodec Codec = CompressionCodec.Uncompressed, int DictionaryBytes = 13,
        LogicalType? Modern = null, ConvertedType? Legacy = null, int? Scale = null, int? Precision = null)
    {
        public byte[] File()
        {
            List<SchemaElement> schema = [new() { Name = "schema", NumChildren = Children }];
            if (Nested) schema.Add(new() { Name = "group", NumChildren = 1, RepetitionType = FieldRepetitionType.Optional });
            schema.Add(new()
            {
                Name = "subject",
                Type = Type,
                RepetitionType = Repetition,
                NumChildren = LeafChildren,
                TypeLength = Width,
                LogicalType = Modern,
                ConvertedType = Legacy,
                Scale = Scale,
                Precision = Precision
            });
            schema.Add(new() { Name = "control", Type = PhysicalType.Int32, RepetitionType = FieldRepetitionType.Required });
            List<RowGroup> groups = [];
            for (int g = 0; g < 2; g++)
            {
                List<ColumnChunk> columns = [];
                for (int i = 0; i < 2; i++)
                {
                    int start = 4 + g * (Stored + 8) + i * Stored;
                    bool subject = i == 0;
                    columns.Add(new ColumnChunk
                    {
                        FileOffset = 0,
                        MetaData = new ColumnMetaData
                        {
                            Type = subject ? Type : PhysicalType.Int32,
                            NumValues = Rows,
                            TotalCompressedSize = subject ? Stored : 8,
                            TotalUncompressedSize = g == 0 ? (subject ? Stored : 8) : (subject ? SubjectRaw ?? Stored : ControlRaw),
                            Encodings = g == 1 && subject ? Encodings ?? [Encoding.Plain] : [Encoding.Plain],
                            PathInSchema = [subject ? "subject" : "control"],
                            DictionaryPageOffset = g == 1 && subject && Dictionary ? start : null,
                            DataPageOffset = g == 1 && subject && Dictionary ? (Rows == 0 ? 0 : start + DictionaryBytes) : start,
                            Statistics = g == 1 && subject ? Stats : null,
                            EncodingStats = g == 1 && subject ? Pages : null,
                            Codec = subject ? Codec : CompressionCodec.Uncompressed
                        }
                    });
                }
                groups.Add(new()
                {
                    Columns = columns,
                    NumRows = Rows,
                    TotalByteSize = g == 0 ? Stored + 8 : RawTotal ?? checked((SubjectRaw ?? Stored) + ControlRaw),
                    TotalCompressedSize = OmitCompressedTotal ? null : g == 0 ? Stored + 8 : CompressedTotal ?? Stored + 8,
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
            int footerStart = 4 + 2 * (Stored + 8);
            var file = new byte[footerStart + footer.Length + 8];
            "PAR1"u8.CopyTo(file);
            footer.CopyTo(file, footerStart);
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
            bool subject = keep == "subject";
            bool discardOnly = test.Type == PhysicalType.Int96 || test.Modern is LogicalType.DecimalType
                or LogicalType.DateType or LogicalType.TimeType or LogicalType.TimestampType
                || test.Legacy is >= ConvertedType.Decimal and <= ConvertedType.TimestampMicros;
            var refusal = expected ?? (subject && discardOnly ? ParquetPruneError.UnsupportedProfile : null);
            if (refusal is not null)
            {
                var error = await StreamTests.Throws<ParquetPruneException>(() => ParquetPruner.PruneAsync(input, output, [keep]));
                string message = refusal == ParquetPruneError.InvalidFile ? "The Parquet file is malformed."
                    : "The file uses an unsupported Parquet feature.";
                StreamTests.Assert(error.Error == refusal && error.Message == message && error.InnerException == null
                    && output.Writes == 0 && output.Length == 0);
                continue;
            }

            await ParquetPruner.PruneAsync(input, output, [keep]);
            StreamTests.Assert(output.Writes > 0 && output.Length > 0);
            var bytes = output.ToArray();
            int length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(bytes.Length - 8));
            var metadata = MetadataDecoder.DecodeFileMetaData(bytes.AsSpan(bytes.Length - 8 - length, length));
            var group = metadata.RowGroups[1];
            var column = group.Columns.Single().MetaData!;
            var stats = subject ? test.Stats : null;
            var pages = subject ? test.Pages : null;
            StreamTests.Assert(group.Ordinal == test.LastOrdinal && group.TotalByteSize == (subject ? test.SubjectRaw ?? test.Stored : test.ControlRaw)
                && group.TotalCompressedSize == (subject ? test.Stored : 8) && column.Codec == (subject ? test.Codec : CompressionCodec.Uncompressed)
                && (column.Statistics is null) == (stats is null) && column.Statistics?.NullCount == stats?.NullCount
                && column.Statistics?.DistinctCount == stats?.DistinctCount && column.Statistics?.NanCount == stats?.NanCount
                && column.Statistics?.IsMinValueExact == stats?.IsMinValueExact && column.Statistics?.IsMaxValueExact == stats?.IsMaxValueExact
                && SameBytes(column.Statistics?.Min, stats?.Min) && SameBytes(column.Statistics?.Max, stats?.Max)
                && SameBytes(column.Statistics?.MinValue, stats?.MinValue) && SameBytes(column.Statistics?.MaxValue, stats?.MaxValue)
                && (column.EncodingStats is null ? pages is null : pages != null && column.EncodingStats.SequenceEqual(pages)));
        }
    }

    private static bool SameBytes(byte[]? actual, byte[]? expected) =>
        actual is null ? expected is null : expected != null && actual.AsSpan().SequenceEqual(expected);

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
        foreach (long total in new long[] { 71, 73 })
        {
            await Check(basis with { RawTotal = total }, invalid);
            await Check(basis with { CompressedTotal = total }, invalid);
        }
        await Check(basis with { OmitCompressedTotal = true, LastOrdinal = null });
        await Check(basis with { Codec = CompressionCodec.Snappy, SubjectRaw = long.MaxValue - 8, RawTotal = long.MaxValue });
        await Check(basis with { Codec = CompressionCodec.Snappy, SubjectRaw = long.MaxValue - 7, RawTotal = long.MaxValue }, invalid);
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
        await CheckAnnotationsAndDomains(basis);
        await CheckCardinality(basis);
        await CheckByteBudgets(basis);
        await CheckColumnOrderMembers();
        Console.WriteLine("Kept and dropped footer checks passed for annotations, statistics, byte totals and page counts.");
    }

    private static async Task CheckAnnotationsAndDomains(FooterCase basis)
    {
        const ParquetPruneError invalid = ParquetPruneError.InvalidFile;
        foreach (bool signed in new[] { true, false })
            foreach (var (bits, legacy) in new[] { (8, signed ? ConvertedType.Int8 : ConvertedType.Uint8),
            (16, signed ? ConvertedType.Int16 : ConvertedType.Uint16), (32, signed ? ConvertedType.Int32 : ConvertedType.Uint32),
            (64, signed ? ConvertedType.Int64 : ConvertedType.Uint64) })
            {
                var modern = new LogicalType.IntType(bits, signed);
                var field = basis with
                {
                    Type = bits == 64 ? PhysicalType.Int64 : PhysicalType.Int32,
                    Modern = modern,
                    Legacy = legacy,
                    Orders = [ColumnOrder.TypeDefined, ColumnOrder.TypeDefined]
                };
                foreach (var variant in new[] { field, field with { Modern = null }, field with { Legacy = null } })
                {
                    await Check(variant);
                    await Check(variant with { Type = bits == 64 ? PhysicalType.Int32 : PhysicalType.Int64 }, invalid);
                    if (bits <= 16)
                    {
                        int min = signed ? -(1 << (bits - 1)) : 0;
                        int max = (1 << (signed ? bits - 1 : bits)) - 1;
                        foreach (int value in new[] { min - 1, min, max, max + 1, int.MinValue })
                        {
                            byte[] bound = BitConverter.GetBytes(value);
                            foreach (var stats in new Statistics[] { new() { Min = bound }, new() { Max = bound },
                            new() { MinValue = bound }, new() { MaxValue = bound } })
                                await Check(variant with { Stats = stats }, value < min || value > max ? invalid : null);
                        }
                    }
                    else
                    {
                        byte[] highBit = bits == 32 ? BitConverter.GetBytes(int.MinValue) : BitConverter.GetBytes(long.MinValue);
                        byte[] minusOne = bits == 32 ? BitConverter.GetBytes(-1) : BitConverter.GetBytes(-1L);
                        byte[] zero = new byte[bits / 8];
                        await Check(variant with
                        {
                            Stats = new()
                            {
                                Min = highBit,
                                Max = zero,
                                MinValue = signed ? highBit : zero,
                                MaxValue = signed ? zero : minusOne
                            }
                        });
                        await Check(variant with { Stats = new() { MinValue = signed ? zero : highBit, MaxValue = signed ? highBit : zero } }, invalid);
                        await Check(variant with { Orders = null, Stats = new() { MinValue = minusOne, MaxValue = highBit } });
                    }
                }
                await Check(field with { Modern = new LogicalType.IntType(bits, !signed) }, invalid);
                await Check(field with { Modern = new LogicalType.IntType(bits == 8 ? 16 : 8, signed) }, invalid);
                await Check(field with { Legacy = ConvertedType.Date }, invalid);
                await Check(field with { Modern = new LogicalType.StringType() }, invalid);
            }

        await Check(basis with
        {
            Type = PhysicalType.Int32,
            Modern = new LogicalType.IntType(8, true),
            Stats = new() { MaxValue = BitConverter.GetBytes(130) }
        }, invalid);
        var text = basis with { Type = PhysicalType.ByteArray, Modern = new LogicalType.StringType(), Legacy = ConvertedType.Utf8 };
        await Check(text with { Legacy = ConvertedType.Enum }, invalid);
        await Check(text with { Modern = new LogicalType.EnumType() }, invalid);
        await Check(text with { Modern = new LogicalType.EnumType(), Legacy = ConvertedType.Enum }, ParquetPruneError.UnsupportedProfile);
        var date = basis with { Type = PhysicalType.Int32, Modern = new LogicalType.DateType(), Legacy = ConvertedType.Date };
        var money = basis with { Modern = new LogicalType.DecimalType(2, 12), Legacy = ConvertedType.Decimal, Scale = 2, Precision = 12 };
        foreach (var field in new[] { text, date, money })
        {
            await Check(field);
            await Check(field with { Modern = null });
            await Check(field with { Legacy = null });
            await Check(field with { Type = PhysicalType.Double }, invalid);
            await Check(field with { Legacy = ConvertedType.Int8 }, invalid);
        }
        await Check(money with { Modern = null, Scale = null }, ParquetPruneError.UnsupportedProfile);
        await Check(money with { Modern = null, Precision = null }, invalid);
        await Check(money with { Scale = 3 }, invalid);
        await Check(money with { Precision = 13 }, invalid);
        await Check(money with { Type = PhysicalType.Int32 }, invalid);
        foreach (bool utc in new[] { true, false })
            foreach (bool clock in new[] { true, false })
                foreach (var unit in new[] { TimeUnit.Millis, TimeUnit.Micros, TimeUnit.Nanos })
                {
                    ConvertedType? legacy = (clock, unit) switch
                    {
                        (true, TimeUnit.Millis) => ConvertedType.TimeMillis,
                        (true, TimeUnit.Micros) => ConvertedType.TimeMicros,
                        (false, TimeUnit.Millis) => ConvertedType.TimestampMillis,
                        (false, TimeUnit.Micros) => ConvertedType.TimestampMicros,
                        _ => null
                    };
                    var field = basis with
                    {
                        Type = clock && unit == TimeUnit.Millis ? PhysicalType.Int32 : PhysicalType.Int64,
                        Modern = clock ? new LogicalType.TimeType(utc, unit) : new LogicalType.TimestampType(utc, unit),
                        Legacy = legacy
                    };
                    await Check(field);
                    await Check(field with { Legacy = null });
                    if (legacy.HasValue) await Check(field with { Modern = null });
                    await Check(field with { Legacy = unit == TimeUnit.Millis ? ConvertedType.TimeMicros : ConvertedType.TimeMillis }, invalid);
                    await Check(field with { Type = field.Type == PhysicalType.Int32 ? PhysicalType.Int64 : PhysicalType.Int32 }, invalid);
                }
    }

    private static async Task CheckCardinality(FooterCase basis)
    {
        const ParquetPruneError invalid = ParquetPruneError.InvalidFile;
        var field = basis with { Orders = [ColumnOrder.TypeDefined, ColumnOrder.TypeDefined] };
        var one = BitConverter.GetBytes(1L);
        var two = BitConverter.GetBytes(2L);
        foreach (bool? minExact in new bool?[] { true, false, null })
            foreach (bool? maxExact in new bool?[] { true, false, null })
                foreach (long? count in new long?[] { null, 1, 2 })
                {
                    var pair = new Statistics
                    {
                        MinValue = one,
                        MaxValue = two,
                        IsMinValueExact = minExact,
                        IsMaxValueExact = maxExact,
                        DistinctCount = count
                    };
                    bool different = minExact == true && maxExact == true;
                    await Check(field with { Stats = pair }, different && count == 1 ? invalid : null);
                    await Check(field with { Rows = 1, Repetition = FieldRepetitionType.Required, Stats = pair },
                        different || count == 2 ? invalid : null);
                    await Check(field with
                    {
                        Stats = new()
                        {
                            MinValue = one,
                            MaxValue = one,
                            DistinctCount = count,
                            IsMinValueExact = minExact,
                            IsMaxValueExact = maxExact
                        }
                    }, count == 2 ? invalid : null);
                }
        await Check(field with { Rows = 3, Stats = new() { MinValue = one, MaxValue = two, DistinctCount = 3 } }, invalid);
        var unsigned = field with { Modern = new LogicalType.IntType(64, false), Rows = 3 };
        // In signed physical order, [-1, 0] admits precisely UINT64_MAX and zero.
        var last = BitConverter.GetBytes(ulong.MaxValue);
        var zero = new byte[8];
        await Check(unsigned with
        {
            Stats = new()
            {
                Min = last,
                Max = zero,
                MinValue = zero,
                MaxValue = last,
                IsMinValueExact = true,
                IsMaxValueExact = true,
                DistinctCount = 2
            }
        });
        await Check(unsigned with { Stats = new() { Min = last, Max = zero, DistinctCount = 3 } }, invalid);
        await Check(unsigned with { Stats = new() { Min = last, Max = zero, MinValue = one } }, invalid);
        await Check(unsigned with { Stats = new() { Min = last, Max = zero, MaxValue = two, IsMaxValueExact = true } }, invalid);
        await Check(field with
        {
            Rows = 3,
            Stats = new()
            {
                MinValue = BitConverter.GetBytes(long.MinValue),
                MaxValue = BitConverter.GetBytes(long.MaxValue),
                DistinctCount = 3
            }
        });
        await Check(field with { Stats = new() { MinValue = one, IsMinValueExact = true, DistinctCount = 2 } });
        await Check(field with { Stats = new() { MinValue = one, IsMaxValueExact = true } }, invalid);
        await Check(field with { Stats = new() { MaxValue = two, IsMinValueExact = true } }, invalid);
        await Check(field with
        {
            Stats = new()
            {
                MinValue = one,
                MaxValue = two,
                NullCount = 1,
                IsMinValueExact = true,
                IsMaxValueExact = true
            }
        }, invalid);
        await Check(field with
        {
            Type = PhysicalType.ByteArray,
            Stats = new()
            {
                MinValue = [65],
                MaxValue = [66],
                IsMinValueExact = false,
                IsMaxValueExact = false,
                DistinctCount = 1
            }
        });
        await Check(field with
        {
            Type = PhysicalType.ByteArray,
            Stats = new()
            {
                MinValue = [65],
                MaxValue = [66],
                IsMinValueExact = true,
                IsMaxValueExact = true,
                DistinctCount = 1
            }
        }, invalid);
        await Check(field with
        {
            Type = PhysicalType.Float,
            Stats = new()
            {
                MinValue = BitConverter.GetBytes(1f),
                DistinctCount = 1,
                NanCount = 1
            }
        }, invalid);
        foreach (var type in new[] { PhysicalType.Boolean, PhysicalType.ByteArray, PhysicalType.FixedLenByteArray })
        {
            var singleton = field with { Type = type, Width = type == PhysicalType.FixedLenByteArray ? 1 : null };
            await Check(singleton with { Stats = new() { MinValue = [1], MaxValue = [1], DistinctCount = 1 } });
            await Check(singleton with { Stats = new() { MinValue = [1], MaxValue = [1], DistinctCount = 2 } }, invalid);
        }
        foreach (long? nans in new long?[] { null, 0, 1 })
        {
            await Check(field with
            {
                Rows = 3,
                Type = PhysicalType.Double,
                Stats = new()
                {
                    MinValue = BitConverter.GetBytes(-0.0),
                    MaxValue = BitConverter.GetBytes(0.0),
                    IsMinValueExact = true,
                    IsMaxValueExact = true,
                    DistinctCount = 2,
                    NanCount = nans
                }
            });
        }
        await Check(field with
        {
            Type = PhysicalType.Float,
            Stats = new()
            {
                MinValue = BitConverter.GetBytes(1f),
                MaxValue = BitConverter.GetBytes(2f),
                IsMinValueExact = true,
                IsMaxValueExact = true,
                NanCount = 1
            }
        }, invalid);
    }

    private static async Task CheckByteBudgets(FooterCase basis)
    {
        const ParquetPruneError invalid = ParquetPruneError.InvalidFile;
        basis = basis with { Stored = 61 };
        await Check(basis with { Pages = [new(PageType.DataPage, Encoding.Plain, 62)] }, invalid);
        foreach (bool omit in new[] { true, false })
            foreach (int delta in new[] { -1, 0, 1 })
            {
                var field = basis with { OmitCompressedTotal = omit, SubjectRaw = basis.Stored + delta };
                await Check(field, delta == 0 ? null : invalid);
                await Check(field with { ControlRaw = 8 - delta }, delta == 0 ? null : invalid);
                foreach (var codec in new[] { CompressionCodec.Snappy, CompressionCodec.Gzip, CompressionCodec.Zstd })
                    await Check(field with { Codec = codec });
            }
        foreach (var (page, floor) in new[] { (PageType.DataPage, 17), (PageType.DataPageV2, 21) })
        {
            var field = basis with { Codec = CompressionCodec.Snappy, Pages = [new(page, Encoding.Plain, 2), new(page, Encoding.Plain, 0)] };
            foreach (int delta in new[] { -1, 0, 1 })
            {
                await Check(field with { SubjectRaw = 2 * floor + delta }, delta < 0 ? invalid : null);
                await Check(field with { Stored = 2 * floor + delta, SubjectRaw = 64 }, delta < 0 ? invalid : null);
            }
            await Check(field with { Pages = [new(page, Encoding.Plain, int.MaxValue)] }, invalid);
            await Check(field with { Pages = [new(page, Encoding.Plain, 0)] }, invalid);
            var split = basis with
            {
                Dictionary = true,
                Encodings = [Encoding.Plain, Encoding.RleDictionary],
                Pages = [new(PageType.DictionaryPage, Encoding.Plain, 1), new(page, Encoding.RleDictionary, 1), new(page, Encoding.Plain, 1)]
            };
            await Check(split with { DictionaryBytes = 12 }, invalid);
            await Check(split with { DictionaryBytes = 13, Stored = 13 + 2 * floor });
            await Check(split with { DictionaryBytes = 14, Stored = 13 + 2 * floor }, invalid);
            await Check(split with { Stored = 13 + 2 * floor - 1 }, invalid);
        }
        foreach (int bytes in new[] { 37, 38, 39 })
            await Check(basis with
            {
                Stored = bytes,
                Pages = [new(PageType.DataPage, Encoding.Plain, 1),
                new(PageType.DataPageV2, Encoding.Plain, 1)]
            }, bytes < 38 ? invalid : null);
        foreach (int bytes in new[] { 12, 13, 14 })
            await Check(basis with
            {
                Rows = 0,
                Dictionary = true,
                Stored = bytes,
                Pages = [new(PageType.DictionaryPage, Encoding.Plain, 1)]
            }, bytes < 13 ? invalid : null);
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
