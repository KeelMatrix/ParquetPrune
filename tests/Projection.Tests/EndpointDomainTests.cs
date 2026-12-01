using System.Numerics;
using EngineeredWood.Parquet;
using EngineeredWood.Parquet.Metadata;
using KeelMatrix.ParquetPrune;

internal static partial class FooterAdmissionTests
{
    private static async Task CheckEndpointDomains(FooterCase basis)
    {
        await CheckTextEndpoints(basis);
        await CheckDecimalEndpoints(basis);
        await CheckTemporalEndpoints(basis);
        await Check(basis with { Type = PhysicalType.Boolean, Stats = new() { Min = [0xfe], Max = [0], DistinctCount = 1 } });
        await Check(basis with { Type = PhysicalType.Boolean, Stats = new() { Min = [0], Max = [0xff], DistinctCount = 2 } });
    }

    private static async Task CheckTextEndpoints(FooterCase basis)
    {
        var text = basis with { Type = PhysicalType.ByteArray, Modern = new LogicalType.StringType() };
        await CheckEndpointForms(text, "é"u8.ToArray(), [0xc3]);
        foreach (var spelling in Spellings(text with { Legacy = ConvertedType.Utf8 }))
        {
            foreach (byte[] value in new byte[][] { [], "a"u8.ToArray(), "é"u8.ToArray(), "€"u8.ToArray(),
                "😀"u8.ToArray(), "e\u0301"u8.ToArray(), "�"u8.ToArray(), [0xf4, 0x8f, 0xbf, 0xbf] })
                await CheckSingle(spelling, value);
            foreach (byte[] value in new byte[][] { [0xc3], [0x80], [0xc3, 0x20], [0xc0, 0xaf],
                [0xe0, 0x80, 0x80], [0xed, 0xa0, 0x80], [0xf4, 0x90, 0x80, 0x80] })
            {
                await CheckSingle(spelling, value, false);
                await CheckSingle(basis with { Type = PhysicalType.ByteArray }, value);
                await CheckSingle(basis with { Type = PhysicalType.FixedLenByteArray, Width = value.Length }, value);
            }
        }
        var decomposed = "e\u0301"u8.ToArray();
        var composed = "é"u8.ToArray();
        var ordered = text with { Orders = [ColumnOrder.TypeDefined, ColumnOrder.TypeDefined] };
        await Check(ordered with
        {
            Stats = new()
            {
                MinValue = decomposed,
                MaxValue = composed,
                IsMinValueExact = true,
                IsMaxValueExact = true,
                DistinctCount = 2
            }
        });
        await Check(ordered with { Stats = new() { MinValue = composed, MaxValue = decomposed } }, ParquetPruneError.InvalidFile);
        var longText = new byte[2 << 20];
        // Exercise complete multibyte scalars straddling scan boundaries and ending at the field limit.
        for (int i = 65535; i + 4 <= longText.Length; i += 65536) "😀"u8.CopyTo(longText.AsSpan(i));
        "😀"u8.CopyTo(longText.AsSpan(longText.Length - 4));
        await CheckSingle(text, longText);
        longText[^1] = 0x20;
        await CheckSingle(text, longText, false);
    }

    private static async Task CheckDecimalEndpoints(FooterCase basis)
    {
        foreach (var type in new[] { PhysicalType.Int32, PhysicalType.Int64, PhysicalType.ByteArray, PhysicalType.FixedLenByteArray })
        {
            int precision = type == PhysicalType.Int64 ? 10 : 2;
            var field = basis with { Type = type, Width = type == PhysicalType.FixedLenByteArray ? 2 : null };
            byte[] Encode(BigInteger value)
            {
                if (type == PhysicalType.Int32) return BitConverter.GetBytes((int)value);
                if (type == PhysicalType.Int64) return BitConverter.GetBytes((long)value);
                if (type == PhysicalType.FixedLenByteArray) return [(byte)((int)value >> 8), (byte)(int)value];
                return value.ToByteArray(isBigEndian: true);
            }
            var limit = BigInteger.Pow(10, precision);
            foreach (int scale in new[] { 0, 1, precision })
            {
                var dec = field with
                {
                    Legacy = ConvertedType.Decimal,
                    Modern = new LogicalType.DecimalType(scale, precision),
                    Scale = scale,
                    Precision = precision
                };
                foreach (var spelling in Spellings(dec))
                    foreach (int sign in new[] { -1, 1 })
                    {
                        await CheckSingle(spelling, Encode(sign * (limit - 1)));
                        await CheckSingle(spelling, Encode(sign * limit), false);
                    }
                if (scale == 0) await CheckEndpointForms(dec, Encode(limit - 1), Encode(limit));
            }
            var smallest = field with { Modern = new LogicalType.DecimalType(0, 1) };
            await CheckSingle(smallest, Encode(0));
            await CheckSingle(smallest, Encode(-1));
            if (type is PhysicalType.Int32 or PhysicalType.Int64)
            {
                int ceiling = type == PhysicalType.Int32 ? 9 : 18;
                var widest = field with { Modern = new LogicalType.DecimalType(0, ceiling) };
                var ten = BigInteger.Pow(10, ceiling);
                foreach (int sign in new[] { -1, 1 })
                {
                    await CheckSingle(widest, Encode(sign * (ten - 1)));
                    await CheckSingle(widest, Encode(sign * ten), false);
                }
                await CheckSingle(widest, Encode(type == PhysicalType.Int32 ? int.MinValue : long.MinValue), false);
            }
        }
        var binary = basis with { Type = PhysicalType.ByteArray };
        foreach (var field in new[] { binary, binary with { Type = PhysicalType.FixedLenByteArray, Width = 18 } })
        {
            var dec = field with { Modern = new LogicalType.DecimalType(6, 40) };
            var ten = BigInteger.Pow(10, 40);
            foreach (var coefficient in new[] { -ten, 1 - ten, ten - 1, ten })
            {
                var bytes = coefficient.ToByteArray(isBigEndian: true);
                if (field.Width is int width)
                    bytes = [.. Enumerable.Repeat(coefficient.Sign < 0 ? (byte)255 : (byte)0, width - bytes.Length), .. bytes];
                await CheckSingle(dec, bytes, BigInteger.Abs(coefficient) < ten);
            }
        }
        var variable = binary with { Modern = new LogicalType.DecimalType(0, 3) };
        foreach (byte[] bytes in new byte[][] { [0], [0, 0], [255], [255, 255], [0, 128], [255, 127] })
            await CheckSingle(variable, bytes);
        await CheckSingle(variable, [], false);
        await CheckSingle(variable, Enumerable.Repeat((byte)255, 2 << 20).ToArray());
        await CheckSingle(variable with { Modern = new LogicalType.DecimalType(0, int.MaxValue) }, [1]);
        foreach (int width in new[] { 1, 65536 })
        {
            var fixedField = basis with { Type = PhysicalType.FixedLenByteArray, Width = width };
            foreach (var field in new[] { fixedField, fixedField with { Modern = new LogicalType.DecimalType(0, 2) } })
                foreach (int size in new[] { width - 1, width, width + 1 })
                    await CheckSingle(field, new byte[size], size == width);
        }
    }

    private static async Task CheckTemporalEndpoints(FooterCase basis)
    {
        foreach (var (unit, day, legacy) in new[] { (TimeUnit.Millis, 86400000L, (ConvertedType?)ConvertedType.TimeMillis),
            (TimeUnit.Micros, 86400000000L, ConvertedType.TimeMicros), (TimeUnit.Nanos, 86400000000000L, null) })
        {
            bool millis = unit == TimeUnit.Millis;
            byte[] Ticks(long n) => millis ? BitConverter.GetBytes((int)n) : BitConverter.GetBytes(n);
            foreach (bool adjusted in new[] { true, false })
            {
                var clock = basis with
                {
                    Type = millis ? PhysicalType.Int32 : PhysicalType.Int64,
                    Modern = new LogicalType.TimeType(adjusted, unit),
                    Legacy = legacy
                };
                foreach (var spelling in Spellings(clock))
                    foreach (long n in new[] { -1, 0, day - 1, day })
                        await CheckSingle(spelling, Ticks(n), n >= 0 && n < day);
                if (adjusted) await CheckEndpointForms(clock, Ticks(day - 1), Ticks(day));
                ConvertedType? stamp = unit switch
                {
                    TimeUnit.Millis => ConvertedType.TimestampMillis,
                    TimeUnit.Micros => ConvertedType.TimestampMicros,
                    _ => null
                };
                foreach (var field in Spellings(basis with { Modern = new LogicalType.TimestampType(adjusted, unit), Legacy = stamp }))
                {
                    foreach (long n in new[] { long.MinValue, -1L, 0L, day, long.MaxValue })
                        await CheckSingle(field, BitConverter.GetBytes(n));
                    await CheckSingle(field, new byte[7], false);
                }
            }
        }
        foreach (var date in Spellings(basis with { Type = PhysicalType.Int32, Modern = new LogicalType.DateType(), Legacy = ConvertedType.Date }))
        {
            foreach (int n in new[] { int.MinValue, -1, 0, int.MaxValue }) await CheckSingle(date, BitConverter.GetBytes(n));
            await CheckSingle(date, new byte[3], false);
        }
    }

    private static IEnumerable<FooterCase> Spellings(FooterCase field)
    {
        yield return field;
        if (field.Legacy is null) yield break;
        yield return field with { Modern = null };
        yield return field with { Legacy = null };
    }

    private static Task CheckSingle(FooterCase field, byte[] bytes, bool valid = true) =>
        Check(field with { Stats = new() { MinValue = bytes, IsMinValueExact = false } }, valid ? null : ParquetPruneError.InvalidFile);

    private static async Task CheckEndpointForms(FooterCase field, byte[] good, byte[] bad)
    {
        foreach (var order in new ColumnOrder[]?[] { null, [ColumnOrder.TypeDefined, ColumnOrder.TypeDefined] })
        {
            var subject = field with { Orders = order };
            foreach (var a in new[] { good, bad })
            {
                var refusal = a == bad ? ParquetPruneError.InvalidFile : (ParquetPruneError?)null;
                await Check(subject with { Stats = new() { Min = a } }, refusal);
                await Check(subject with { Stats = new() { Max = a } }, refusal);
                foreach (bool? exact in new bool?[] { true, false, null })
                {
                    await Check(subject with { Stats = new() { MinValue = a, IsMinValueExact = exact } }, refusal);
                    await Check(subject with { Stats = new() { MaxValue = a, IsMaxValueExact = exact } }, refusal);
                }
                foreach (var b in new[] { good, bad })
                {
                    var either = a == bad || b == bad ? ParquetPruneError.InvalidFile : (ParquetPruneError?)null;
                    await Check(subject with { Stats = new() { Min = a, Max = b } }, either);
                    await Check(subject with { Stats = new() { Min = a, Max = b, MinValue = good, MaxValue = good } }, either);
                    await Check(subject with { Stats = new() { Min = good, Max = good, MinValue = a, MaxValue = b } }, either);
                    foreach (bool? lower in new bool?[] { true, false, null })
                        foreach (bool? upper in new bool?[] { true, false, null })
                            await Check(subject with
                            {
                                Stats = new()
                                {
                                    MinValue = a,
                                    MaxValue = b,
                                    IsMinValueExact = lower,
                                    IsMaxValueExact = upper
                                }
                            }, either);
                }
            }
        }
    }
}
