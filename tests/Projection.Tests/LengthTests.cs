using EngineeredWood.Parquet;
using EngineeredWood.Parquet.Metadata;
using KeelMatrix.ParquetPrune;

internal static partial class FooterAdmissionTests
{
    private static async Task CheckLengths(FooterCase basis)
    {
        const ParquetPruneError invalid = ParquetPruneError.InvalidFile;
        var date = basis with
        {
            Type = PhysicalType.Int32,
            Modern = new LogicalType.DateType(),
            Orders = [ColumnOrder.TypeDefined, ColumnOrder.TypeDefined],
            Stats = new() { MaxValue = BitConverter.GetBytes(100), IsMaxValueExact = true }
        };
        await Check(date with { Width = 3 }, invalid);
        await Check(date with { Width = 8 });
        foreach (var type in new[] { PhysicalType.Int32, PhysicalType.Int64 })
        {
            var plain = basis with { Type = type, Orders = [ColumnOrder.TypeDefined, ColumnOrder.TypeDefined] };
            await CheckIntegerLength(plain, type == PhysicalType.Int32 ? 32 : 64, true);
        }
        foreach (var (type, bits) in new[] { (PhysicalType.Int32, 32), (PhysicalType.Int64, 64),
            (PhysicalType.Boolean, 1), (PhysicalType.Float, 32), (PhysicalType.Double, 64), (PhysicalType.Int96, 96) })
        {
            var field = basis with { Type = type };
            foreach (int? width in new int?[] { null, 1, bits })
                await Check(field with { Width = width });
            if (type is PhysicalType.Float or PhysicalType.Double or PhysicalType.Int96)
                await CheckCapacity(field with { Width = 1 }, 2);
            foreach (int width in new[] { int.MinValue, -1, 0, bits + 1, int.MaxValue })
                await Check(field with { Width = width }, invalid);
        }
        foreach (var field in new[] { basis with { Type = PhysicalType.ByteArray },
            basis with { Type = PhysicalType.ByteArray, Modern = new LogicalType.StringType() } })
        {
            await Check(field with { Width = 8 });
            await Check(field with { Width = int.MaxValue });
            await Check(field with { Width = 0 }, invalid);
            await Check(field with { Width = -1 }, invalid);
            await Check(field with { Width = 8, Stats = new() { Max = [65] } });
            await Check(field with { Width = 8, Stats = new() { Max = [65, 66] } }, invalid);
            await Check(field with { Width = 8, Stats = new() { MaxValue = [65, 66], IsMaxValueExact = false } });
        }
        var flag = basis with { Type = PhysicalType.Boolean, Orders = date.Orders };
        await CheckCapacity(flag, 2);
        await Check(flag with { Stats = new() { MaxValue = [0], DistinctCount = 2 } }, invalid);
        await Check(flag with { Stats = new() { Min = [1], DistinctCount = 2 } }, invalid);
        foreach (bool single in new[] { true, false })
        {
            var floating = basis with { Type = single ? PhysicalType.Float : PhysicalType.Double, Width = 1, Rows = 3 };
            byte[] Value(int n) => single ? BitConverter.GetBytes((float)n) : BitConverter.GetBytes((double)n);
            await Check(floating with { Stats = new() { Min = Value(1), Max = Value(2), NanCount = 1 } }, invalid);
            await Check(floating with { Stats = new() { Min = Value(1), Max = Value(2), NanCount = 0 } });
        }
        await CheckBinaryDecimals(basis with { Type = PhysicalType.ByteArray, Orders = date.Orders });
        await CheckByteIntervals(basis with { Type = PhysicalType.ByteArray, Orders = date.Orders });
        var binary = basis with { Type = PhysicalType.FixedLenByteArray };
        foreach (int? width in new int?[] { null, -1, 0 })
            await Check(binary with { Width = width }, invalid);
        foreach (int width in new[] { 1, 65536 })
            await Check(binary with { Width = width, Stats = new() { Max = new byte[width] } });
        await Check(binary with { Width = 65537 }, ParquetPruneError.UnsupportedProfile);
    }

    private static async Task CheckBinaryDecimals(FooterCase binary)
    {
        const ParquetPruneError invalid = ParquetPruneError.InvalidFile;
        var small = binary with { Modern = new LogicalType.DecimalType(1, 2) };
        await CheckCapacity(small, 199);
        await CheckCapacity(small with { Type = PhysicalType.FixedLenByteArray, Width = 1 }, 199);
        var field = binary with { Modern = new LogicalType.DecimalType(0, 3), Width = 8 };
        await CheckCapacity(field, 256);
        await Check(field with { Stats = new() { Min = [128], Max = [127] } });
        foreach (byte[] value in new byte[][] { [255, 127], [0, 128] })
        {
            await Check(field with { Stats = new() { Min = value } }, invalid);
            await Check(field with { Stats = new() { MaxValue = value, IsMaxValueExact = true } }, invalid);
            await Check(field with { Stats = new() { MinValue = value } }, value[0] == 0 ? invalid : null);
            await Check(field with { Stats = new() { MaxValue = value } }, value[0] == 0 ? null : invalid);
        }
        await Check(field with { Stats = new() { MinValue = [255, 255], MaxValue = [255], DistinctCount = 2 } }, invalid);
        await Check(field with { Stats = new() { Min = [255], MinValue = [255, 255], DistinctCount = 1 } });
        await Check(field with { Stats = new() { Max = [0], MaxValue = [1], IsMaxValueExact = true } }, invalid);
        await Check(field with { Stats = new() { Max = [0], MaxValue = [1], IsMaxValueExact = false } });
        await Check(field with { Stats = new() { Min = [128], MaxValue = [127], IsMaxValueExact = true, DistinctCount = 1 } }, invalid);
        await Check(field with { Stats = new() { MinValue = [0, 128], MaxValue = [255, 127] }, Orders = null });
        await Check(field with { Stats = new() { MinValue = [0, 128], IsMinValueExact = true }, Orders = null }, invalid);
        await Check(field with { Stats = new() { MinValue = [255], MaxValue = [0], DistinctCount = 2 } });
        await Check(field with { Stats = new() { MinValue = [127], DistinctCount = 2 } }, invalid);
        await Check(field with { Stats = new() { MaxValue = [128], DistinctCount = 2 } }, invalid);
        await Check(small with { Stats = new() { MinValue = [99], DistinctCount = 2 } }, invalid);
        await Check(small with { Stats = new() { MaxValue = [157], DistinctCount = 2 } }, invalid);
        var empty = field with { Width = 7 };
        await Check(empty);
        await Check(empty with { Repetition = FieldRepetitionType.Required }, invalid);
        await Check(empty with { Stats = new() { NullCount = 2 } });
        await Check(empty with { Stats = new() { NullCount = 1 } }, invalid);
        await Check(empty with { Stats = new() { MinValue = [0] } }, invalid);
        await Check(empty with { Stats = new() { DistinctCount = 1 } }, invalid);
    }

    private static async Task CheckByteIntervals(FooterCase binary)
    {
        const ParquetPruneError invalid = ParquetPruneError.InvalidFile;
        foreach (var field in Spellings(binary with { Modern = new LogicalType.StringType(), Legacy = ConvertedType.Utf8 }).Prepend(binary))
        {
            bool text = field != binary;
            var narrow = field with { Width = 8 };
            await Check(narrow with { Stats = new() { MinValue = "ab"u8.ToArray(), MaxValue = "az"u8.ToArray() } }, invalid);
            await Check(narrow with { Stats = new() { MinValue = text ? [0xc2, 0x80] : [255, 254] } }, invalid);
            await Check(narrow with { Stats = new() { MinValue = text ? [127] : [255] } });
            await Check(narrow with { Stats = new() { MinValue = "ab"u8.ToArray(), MaxValue = [99], DistinctCount = 2 } });
            await Check(narrow with { Stats = new() { MinValue = "ab"u8.ToArray(), IsMinValueExact = true } }, invalid);
            foreach (byte[] value in new[] { "é"u8.ToArray(), "€"u8.ToArray(), "😀"u8.ToArray(), "e\u0301"u8.ToArray() })
            {
                var exact = new Statistics { MinValue = value, IsMinValueExact = true };
                await Check(field with { Width = 8 * value.Length, Stats = exact });
                await Check(field with { Width = 8 * value.Length - 1, Stats = exact }, invalid);
            }
            foreach (byte[] bytes in new byte[][] { [195], [192, 175], [237, 160, 128], [244, 144, 128, 128] })
                await Check(field with { Width = 32, Stats = new() { MaxValue = bytes, IsMaxValueExact = false } }, text ? invalid : null);
            await Check(field with { Width = 7, Stats = new() { Max = [], DistinctCount = 1 } });
            await Check(field with { Width = 7, Stats = new() { Max = [0] } }, invalid);
            // Both orders must admit each observed endpoint.
            await Check(narrow with { Stats = new() { Min = [1], Max = [2], MinValue = [2] } }, invalid);
            foreach (int bits in new[] { 1, 7, 8, 9, 15, 16 })
            {
                int capacity = bits < 8 ? 1 : bits < 16 ? (text ? 129 : 257) : (text ? 18433 : 65793);
                await CheckCapacity(field with { Width = bits }, capacity);
            }
            foreach (long count in new long[] { 1, 2, 3 })
            {
                await Check(narrow with { Rows = 3, Stats = new() { MinValue = "ab"u8.ToArray(), MaxValue = [98], DistinctCount = count } }, count > 1 ? invalid : null);
                await Check(narrow with { Rows = 3, Stats = new() { MaxValue = [], DistinctCount = count } }, count > 1 ? invalid : null);
                await Check(field with { Rows = 3, Stats = new() { MinValue = [97], MaxValue = [97, 0], DistinctCount = count } }, count > 2 ? invalid : null);
                byte[] last = text ? [0xc2, 0x80] : [255];
                await Check(field with
                {
                    Width = text ? 16 : 8,
                    Rows = 3,
                    Stats = new() { Min = last, Max = [0], MinValue = [0], MaxValue = last, DistinctCount = count }
                }, count == 2 ? null : invalid);
            }
        }
        var fixedByte = binary with { Type = PhysicalType.FixedLenByteArray, Width = 1 };
        await CheckCapacity(fixedByte, 256);
        await Check(fixedByte with { Stats = new() { MaxValue = [0], DistinctCount = 2 } }, invalid);
        await Check(fixedByte with { Stats = new() { MaxValue = [0], DistinctCount = 1 } });
    }

    private static async Task CheckCapacity(FooterCase field, int capacity)
    {
        await Check(field with { Rows = capacity + 1, Stats = new() { DistinctCount = capacity } });
        await Check(field with { Rows = capacity + 1, Stats = new() { DistinctCount = capacity + 1 } }, ParquetPruneError.InvalidFile);
    }

    private static async Task CheckIntegerLength(FooterCase field, int bits, bool signed)
    {
        const ParquetPruneError invalid = ParquetPruneError.InvalidFile;
        foreach (int width in new[] { 1, 3, bits })
            await Check(field with { Width = width });
        foreach (int width in new[] { -1, 0, bits + 1 })
            await Check(field with { Width = width }, invalid);

        var narrow = field with { Width = 3 };
        byte[] Endpoint(int n) => bits == 64 ? BitConverter.GetBytes((long)n) : BitConverter.GetBytes(n);
        int min = signed ? -4 : 0, max = signed ? 3 : 7;
        await Check(narrow with { Stats = new() { Min = Endpoint(min), Max = Endpoint(max) } });
        await Check(narrow with { Stats = new() { Max = Endpoint(max + 1) } }, invalid);
        await Check(narrow with { Stats = new() { Min = Endpoint(min - 1) } }, invalid);
        await Check(narrow with { Stats = new() { MinValue = Endpoint(min), IsMinValueExact = true } });
        await Check(narrow with { Stats = new() { MaxValue = Endpoint(max), IsMaxValueExact = true } });
        await Check(narrow with { Stats = new() { MinValue = Endpoint(min - 1), IsMinValueExact = true } }, invalid);
        if (signed)
        {
            await Check(narrow with { Stats = new() { MinValue = Endpoint(min - 1), IsMinValueExact = false } });
            await Check(narrow with { Stats = new() { MaxValue = Endpoint(min - 1), IsMaxValueExact = false } }, invalid);
        }
        await Check(narrow with { Stats = new() { MaxValue = Endpoint(max + 1), IsMaxValueExact = true } }, invalid);
        await Check(narrow with { Stats = new() { MaxValue = Endpoint(max + 1), IsMaxValueExact = false } });
        await Check(narrow with { Stats = new() { MinValue = Endpoint(max + 1), IsMinValueExact = false } }, invalid);
        await Check(narrow with { Rows = 9, Stats = new() { DistinctCount = 9 } }, invalid);
        await Check(narrow with { Rows = 8, Stats = new() { DistinctCount = 8 } });
        await Check(narrow with { Stats = new() { MaxValue = [1] } }, invalid);
    }
}
