using EngineeredWood.Parquet;
using EngineeredWood.Parquet.Metadata;
using KeelMatrix.ParquetPrune;

internal static partial class FooterAdmissionTests
{
    private static async Task CheckWidthEvidence(FooterCase basis)
    {
        const ParquetPruneError invalid = ParquetPruneError.InvalidFile;
        var ordered = basis with { Orders = [ColumnOrder.TypeDefined, ColumnOrder.TypeDefined] };
        var date = ordered with { Type = PhysicalType.Int32, Modern = new LogicalType.DateType(), Legacy = ConvertedType.Date };
        foreach (var form in Spellings(date)) await CheckSignedStore(form, false);
        foreach (bool utc in new[] { true, false })
            foreach (var (unit, time, stamp) in new (TimeUnit, ConvertedType?, ConvertedType?)[]
            {
                (TimeUnit.Millis, ConvertedType.TimeMillis, ConvertedType.TimestampMillis),
                (TimeUnit.Micros, ConvertedType.TimeMicros, ConvertedType.TimestampMicros),
                (TimeUnit.Nanos, null, null)
            })
            {
                var clock = ordered with
                {
                    Type = unit == TimeUnit.Millis ? PhysicalType.Int32 : PhysicalType.Int64,
                    Modern = new LogicalType.TimeType(utc, unit),
                    Legacy = time
                };
                foreach (var form in Spellings(clock)) await CheckSignedStore(form, true);
                foreach (var form in Spellings(ordered with { Modern = new LogicalType.TimestampType(utc, unit), Legacy = stamp }))
                    await CheckSignedStore(form, false);
            }

        foreach (var (type, precision) in new[] { (PhysicalType.Int32, 9), (PhysicalType.Int64, 18) })
        {
            foreach (int p in new[] { 1, precision })
                foreach (int scale in new[] { 0, 1, p }.Distinct())
                {
                    var dec = ordered with
                    {
                        Type = type,
                        Modern = new LogicalType.DecimalType(scale, p),
                        Legacy = ConvertedType.Decimal,
                        Precision = p,
                        Scale = scale
                    };
                    foreach (var form in Spellings(dec))
                    {
                        await CheckSignedStore(form, false);
                        if (p == 1) await CheckCapacity(form with { Width = 8 }, 19);
                    }
                    if (p == 1)
                        foreach (int n in new[] { -10, -9, 9, 10 })
                            await Check(dec with { Width = 8, Stats = new() { Max = Number(type, n) } }, Math.Abs(n) == 10 ? invalid : null);
                }

            var unsigned = ordered with { Type = type, Modern = new LogicalType.IntType(type == PhysicalType.Int32 ? 32 : 64, false), Rows = 3 };
            byte[] last = Number(type, -1), zero = Number(type, 0);
            foreach (int n in new[] { 2, 3 })
                await Check(unsigned with { Stats = new() { Min = last, Max = zero, MinValue = zero, MaxValue = last, DistinctCount = n } },
                    n == 2 ? null : invalid);
            await Check(unsigned with { Stats = new() { Min = last, Max = zero, MinValue = Number(type, 1) } }, invalid);
            await Check(unsigned with { Stats = new() { Min = zero, MaxValue = last, IsMaxValueExact = true } }, invalid);
        }

        var raw = ordered with { Type = PhysicalType.ByteArray, Width = 8 };
        var text = raw with { Modern = new LogicalType.StringType() };
        foreach (var field in new[] { date, ordered with { Type = PhysicalType.Int32, Legacy = ConvertedType.TimeMillis },
            ordered with { Legacy = ConvertedType.TimeMicros }, ordered with { Legacy = ConvertedType.TimestampMicros },
            ordered with { Type = PhysicalType.Int32, Modern = new LogicalType.DecimalType(0, 9) },
            ordered with { Modern = new LogicalType.DecimalType(0, 18) } })
        {
            bool clock = field.Legacy is ConvertedType.TimeMillis or ConvertedType.TimeMicros;
            await CheckEndpoints(field with { Width = 3 }, Number(field.Type, 0), Number(field.Type, 3),
                Number(field.Type, 100), clock ? null : Number(field.Type, -5));
        }
        await CheckEndpoints(raw, [0], [127], [255, 254], null);
        await CheckEndpoints(text, [0], [127], [194, 128], null);
        foreach (var field in new[] { raw, text, raw with { Modern = new LogicalType.DecimalType(0, 2) },
            date with { Width = 3 }, ordered with { Type = PhysicalType.Int32, Legacy = ConvertedType.TimeMillis, Width = 3 } })
            await CheckCounts(field);
        await CheckLargeIntervals(raw, text);
    }

    private static byte[] Number(PhysicalType type, int n) =>
        type == PhysicalType.Int32 ? BitConverter.GetBytes(n) : BitConverter.GetBytes((long)n);

    private static async Task CheckSignedStore(FooterCase field, bool clock)
    {
        const ParquetPruneError invalid = ParquetPruneError.InvalidFile;
        int bits = field.Type == PhysicalType.Int32 ? 32 : 64;
        foreach (int? width in new int?[] { null, 1, bits, 0, -1, bits + 1 })
            await Check(field with { Width = width }, width <= 0 || width > bits ? invalid : null);
        var narrow = field with { Width = 3 };
        byte[] Value(int n) => Number(field.Type, n);
        int low = clock ? 0 : -4;
        await Check(narrow with { Stats = new() { Min = Value(low), Max = Value(3) } });
        await Check(narrow with { Stats = new() { Min = Value(low - 1) } }, invalid);
        await Check(narrow with { Stats = new() { Max = Value(4) } }, invalid);
        await CheckCapacity(narrow, clock ? 4 : 8);
        if (clock)
        {
            await Check(narrow with { Rows = 9, Stats = new() { DistinctCount = 9 } }, invalid);
            await Check(field with { Width = 1, Stats = new() { Max = Value(0) } });
            await Check(field with { Width = 1, Stats = new() { Max = Value(1) } }, invalid);
        }
        foreach (int n in new[] { 2, 3 })
            await Check(narrow with { Rows = 3, Stats = new() { MinValue = Value(2), MaxValue = Value(9), DistinctCount = n } },
                n == 2 ? null : invalid);
    }

    private static async Task CheckEndpoints(FooterCase field, byte[] a, byte[] b, byte[] above, byte[]? below)
    {
        const ParquetPruneError invalid = ParquetPruneError.InvalidFile;
        bool?[] flags = [null, false, true];
        foreach (var sample in new[] { field, field with { Orders = null } })
        {
            bool ordered = sample.Orders != null;
            foreach (bool lower in new[] { true, false })
                foreach (var value in new[] { b, above, below })
                {
                    if (value == null) continue;
                    bool outside = value != b;
                    var old = lower ? new Statistics { Min = value } : new Statistics { Max = value };
                    await Check(sample with { Stats = old }, outside ? invalid : null);
                    foreach (var exact in flags)
                    {
                        var stats = lower ? new Statistics { MinValue = value, IsMinValueExact = exact }
                            : new Statistics { MaxValue = value, IsMaxValueExact = exact };
                        bool disjoint = lower ? value == above : value == below;
                        await Check(sample with { Stats = stats }, (outside && exact == true) || (ordered && disjoint) ? invalid : null);
                    }
                }
            await Check(sample with { Stats = new() { IsMinValueExact = true } }, invalid);
            await Check(sample with { Stats = new() { IsMaxValueExact = true } }, invalid);
            await Check(sample with { Stats = new() { MinValue = b, MaxValue = a } }, ordered ? invalid : null);
            await Check(sample with { Stats = new() { Min = a, MinValue = b } }, ordered ? invalid : null);
            await Check(sample with { Stats = new() { Min = a, Max = b, MinValue = a, MaxValue = b } });
            if (field.Type != PhysicalType.ByteArray)
            {
                await Check(sample with { Stats = new() { MaxValue = [0] } }, invalid);
                await Check(sample with { Stats = new() { MinValue = Number(field.Type, 90), MaxValue = above } }, ordered ? invalid : null);
            }
        }
        foreach (var left in flags)
            foreach (var right in flags)
                foreach (byte[] max in new[] { a, b })
                    foreach (int n in new[] { 1, 2 })
                    {
                        var stats = new Statistics
                        {
                            MinValue = a,
                            MaxValue = max,
                            IsMinValueExact = left,
                            IsMaxValueExact = right,
                            DistinctCount = n
                        };
                        bool impossible = max == a ? n > 1 : left == true && right == true && n == 1;
                        await Check(field with { Stats = stats }, impossible ? invalid : null);
                    }
        await Check(field with { Rows = 1, Stats = new() { Min = a, Max = b } }, invalid);
        await Check(field with { Rows = 1, Stats = new() { MinValue = a, MaxValue = b } });
    }

    private static async Task CheckCounts(FooterCase field)
    {
        const ParquetPruneError invalid = ParquetPruneError.InvalidFile;
        foreach (var repetition in new[] { FieldRepetitionType.Optional, FieldRepetitionType.Required })
            foreach (int rows in new[] { 0, 1, 2 })
            {
                var sample = field with { Repetition = repetition, Rows = rows };
                await Check(sample);
                await Check(sample with
                {
                    Stats = new()
                    {
                        NullCount = rows,
                        Max = field.Type == PhysicalType.ByteArray ? [0] : Number(field.Type, 0)
                    }
                }, invalid);
                foreach (long? nulls in new long?[] { null, -1, 0, 1, rows, rows + 1 }.Distinct())
                    foreach (long? count in new long?[] { null, -1, 0, 1, 2, 3 })
                    {
                        bool required = repetition == FieldRepetitionType.Required;
                        long slots = rows - (nulls ?? 0);
                        bool impossible = nulls < 0 || slots < 0 || (required && nulls > 0) || count < 0 || count > slots ||
                            ((required || nulls.HasValue) && slots > 0 && count == 0);
                        await Check(sample with { Stats = new() { NullCount = nulls, DistinctCount = count } }, impossible ? invalid : null);
                    }
            }
    }

    private static async Task CheckLargeIntervals(FooterCase raw, FooterCase text)
    {
        const ParquetPruneError invalid = ParquetPruneError.InvalidFile;
        foreach (var field in new[] { raw, text, raw with { Modern = new LogicalType.DecimalType(0, int.MaxValue) } })
        {
            var huge = field with { Rows = long.MaxValue, LastOrdinal = 0, Width = int.MaxValue };
            await Check(huge with { Stats = new() { DistinctCount = long.MaxValue, MinValue = [1] } });
            await Check(huge with { Width = 56, Stats = new() { DistinctCount = long.MaxValue } }, invalid);
        }
        foreach (var field in new[] { raw, text })
        {
            var lower = new byte[2 << 20];
            "😀"u8.CopyTo(lower.AsSpan(65535));
            lower[^1] = 97;
            var upper = (byte[])lower.Clone();
            upper[^1] = 98;
            var limited = field with { Width = 8 * lower.Length, Rows = 3 };
            foreach (int n in new[] { 2, 3 })
                await Check(limited with { Stats = new() { MinValue = lower, MaxValue = upper, DistinctCount = n } },
                    n == 2 ? null : invalid);
        }
    }
}
