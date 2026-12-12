using EngineeredWood.Parquet;
using EngineeredWood.Parquet.Metadata;
using KeelMatrix.ParquetPrune;

internal static partial class FooterAdmissionTests
{
    private static async Task CheckLengths(FooterCase basis)
    {
        const ParquetPruneError invalid = ParquetPruneError.InvalidFile;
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
        var binary = basis with { Type = PhysicalType.FixedLenByteArray };
        foreach (int? width in new int?[] { null, -1, 0 })
            await Check(binary with { Width = width }, invalid);
        foreach (int width in new[] { 1, 65536 })
            await Check(binary with { Width = width, Stats = new() { Max = new byte[width] } });
        await Check(binary with { Width = 65537 }, ParquetPruneError.UnsupportedProfile);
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
