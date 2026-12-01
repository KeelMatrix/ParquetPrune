using EngineeredWood.Parquet;
using EngineeredWood.Parquet.Metadata;
using KeelMatrix.ParquetPrune;

internal static partial class FooterAdmissionTests
{
    private static async Task CheckScalarBounds(FooterCase basis)
    {
        const ParquetPruneError invalid = ParquetPruneError.InvalidFile;
        var ordered = basis with { Orders = [ColumnOrder.TypeDefined, ColumnOrder.TypeDefined] };
        foreach (var (field, a, b) in new (FooterCase, byte[], byte[])[]
        {
            (ordered with { Type = PhysicalType.Float }, BitConverter.GetBytes(1.25f), BitConverter.GetBytes(2.25f)),
            (ordered with { Type = PhysicalType.Double }, BitConverter.GetBytes(1.25), BitConverter.GetBytes(2.25)),
            (ordered with { Type = PhysicalType.Boolean }, [0], [1]),
            (ordered with { Type = PhysicalType.ByteArray }, [65], [66]),
            (ordered with { Type = PhysicalType.ByteArray, Modern = new LogicalType.StringType() }, "pA"u8.ToArray(), "pB"u8.ToArray()),
            (ordered with { Type = PhysicalType.FixedLenByteArray, Width = 2 }, [255, 1], [255, 2]),
            (ordered with { Type = PhysicalType.Int32, Modern = new LogicalType.DateType() }, BitConverter.GetBytes(-1), BitConverter.GetBytes(2))
        })
        {
            foreach (var (old, current) in new[] { (a, b), (b, a), (a, a) })
            {
                var singleton = new Statistics
                {
                    Min = old,
                    Max = old,
                    MinValue = current,
                    MaxValue = current,
                    IsMinValueExact = true,
                    IsMaxValueExact = true,
                    DistinctCount = 1
                };
                await Check(field with { Stats = singleton }, old == current ? null : invalid);
                await Check(field with { Orders = null, Stats = singleton });
            }
            foreach (bool? exact in new bool?[] { null, false, true })
            {
                await Check(field with { Stats = new() { Min = a, MinValue = b, IsMinValueExact = exact } }, invalid);
                await Check(field with { Stats = new() { Max = b, MaxValue = a, IsMaxValueExact = exact } }, invalid);
                await Check(field with { Stats = new() { Min = b, MinValue = a, IsMinValueExact = exact } }, exact == true ? invalid : null);
                await Check(field with { Stats = new() { Max = a, MaxValue = b, IsMaxValueExact = exact } }, exact == true ? invalid : null);
                await Check(field with { Stats = new() { Min = a, MinValue = a, IsMinValueExact = exact } });
                await Check(field with { Stats = new() { Max = b, MaxValue = b, IsMaxValueExact = exact } });
            }
            await Check(field with { Stats = new() { Min = a, Max = b, DistinctCount = 1 } }, invalid);
            await Check(field with { Stats = new() { Min = a, Max = b, DistinctCount = 2 } });
            await Check(field with { Stats = new() { Min = a, Max = b, NullCount = 1 } }, invalid);
            await Check(field with { Stats = new() { Min = a, Max = b, NullCount = 0 } });
            await Check(field with { Stats = new() { Min = a, MinValue = a, MaxValue = b, IsMaxValueExact = false } });
            await Check(field with { Stats = new() { MaxValue = b, IsMinValueExact = true } }, invalid);
            await Check(field with { Stats = new() { MinValue = a, IsMaxValueExact = true } }, invalid);
            foreach (bool? minExact in new bool?[] { true, false, null })
                foreach (bool? maxExact in new bool?[] { true, false, null })
                {
                    var bounds = new Statistics
                    {
                        MinValue = a,
                        MaxValue = b,
                        IsMinValueExact = minExact,
                        IsMaxValueExact = maxExact,
                        DistinctCount = 1
                    };
                    await Check(field with { Stats = bounds }, minExact == true && maxExact == true ? invalid : null);
                }
        }
        // Signed legacy bytes and unsigned TYPE_ORDER can choose different extrema.
        var binary = ordered with { Type = PhysicalType.ByteArray };
        await Check(binary with
        {
            Stats = new()
            {
                Min = [255],
                Max = [0],
                MinValue = [0],
                MaxValue = [255],
                IsMinValueExact = true,
                IsMaxValueExact = true,
                DistinctCount = 2
            }
        });
        await Check(binary with
        {
            Stats = new()
            {
                Min = [65, 1],
                Max = [65, 1],
                MinValue = [65],
                MaxValue = [66],
                IsMinValueExact = false,
                IsMaxValueExact = false,
                DistinctCount = 1
            }
        });
        // Redundant sign extension has no effect on the represented DECIMAL value.
        var dec = binary with { Modern = new LogicalType.DecimalType(0, 6) };
        await Check(dec with
        {
            Stats = new()
            {
                Min = [255],
                Max = [255],
                MinValue = [255, 255],
                MaxValue = [255],
                IsMinValueExact = true,
                IsMaxValueExact = true,
                DistinctCount = 1
            }
        });
        await Check(dec with { Stats = new() { Min = [255], MinValue = [0] } }, invalid);
        await Check(ordered with
        {
            Type = PhysicalType.Int96,
            Stats = new()
            {
                Min = new byte[12],
                MinValue = Enumerable.Repeat((byte)1, 12).ToArray(),
                IsMinValueExact = true,
                DistinctCount = 1
            }
        });
        foreach (bool single in new[] { true, false })
        {
            byte[] Bytes(double value) => single ? BitConverter.GetBytes((float)value) : BitConverter.GetBytes(value);
            var field = ordered with { Type = single ? PhysicalType.Float : PhysicalType.Double };
            var one = Bytes(1.25);
            await Check(field with { Stats = new() { Min = Bytes(-1), Max = one, MinValue = Bytes(2), MaxValue = Bytes(3) } }, invalid);
            await Check(field with { Stats = new() { Min = Bytes(-1), Max = one, MinValue = Bytes(-2), MaxValue = Bytes(3) } });
            await Check(field with { Stats = new() { Min = one, MaxValue = one, NanCount = 0, DistinctCount = 2 } }, invalid);
            await Check(field with { Stats = new() { Min = one, MaxValue = one, NanCount = 0, DistinctCount = 1 } });
            await Check(field with { Stats = new() { NanCount = 1, DistinctCount = 0 } }, invalid);
            await Check(field with { Stats = new() { NanCount = 1, DistinctCount = 1 } });
            foreach (bool legacy in new[] { false, true })
                foreach (long? count in new long?[] { null, 1, 2 })
                    foreach (var repetition in new[] { FieldRepetitionType.Optional, FieldRepetitionType.Required })
                    {
                        var stats = new Statistics
                        {
                            Min = legacy ? one : null,
                            Max = legacy ? one : null,
                            MinValue = one,
                            MaxValue = one,
                            IsMinValueExact = true,
                            IsMaxValueExact = true,
                            DistinctCount = count,
                            NullCount = 0,
                            NanCount = 0
                        };
                        await Check(field with { Repetition = repetition, Stats = stats }, count == 2 ? invalid : null);
                    }
            foreach (long? nans in new long?[] { null, 0, 1 })
            {
                await Check(field with { Stats = new() { Min = one, Max = one, DistinctCount = 2, NanCount = nans } },
                    nans == 0 ? invalid : null);
                foreach (double low in new[] { -0.0, 0.0 })
                    foreach (double high in new[] { -0.0, 0.0 })
                        await Check(field with
                        {
                            Stats = new()
                            {
                                MinValue = Bytes(low),
                                MaxValue = Bytes(high),
                                IsMinValueExact = true,
                                IsMaxValueExact = true,
                                DistinctCount = 2,
                                NanCount = nans
                            }
                        });
            }
            await Check(field with { Stats = new() { Max = Bytes(double.PositiveInfinity), Min = one, NanCount = 1 } }, invalid);
            await Check(field with { Rows = 3, Stats = new() { Max = Bytes(double.PositiveInfinity), Min = one, NanCount = 1 } });
            await Check(field with { Stats = new() { Min = one, NanCount = 2 } }, invalid);
            await Check(field with { Stats = new() { NanCount = 2 } });
            await Check(field with { Stats = new() { Min = Bytes(double.NaN), MaxValue = one, IsMaxValueExact = true, DistinctCount = 1 } });
            await Check(field with { Stats = new() { Max = Bytes(double.PositiveInfinity), MaxValue = one } }, invalid);
            await Check(field with { Stats = new() { Min = one, MaxValue = Bytes(double.PositiveInfinity) } });
        }
    }
}
